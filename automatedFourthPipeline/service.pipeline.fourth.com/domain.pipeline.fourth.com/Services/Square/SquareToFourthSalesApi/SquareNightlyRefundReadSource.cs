using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Square;
using Square.Orders;
using Square.Payments;
using Square.Refunds;

namespace domain.pipeline.fourth.com.Services.Square
{
    /// <summary>Read-only transport using the worker's verified production grant.</summary>
    public sealed class SquareNightlyRefundReadSource : ISquareNightlyRefundSource, IDisposable
    {
        private readonly string _location;
        private readonly string _accessToken;
        private readonly bool _inventoryConsented;
        private readonly HttpClient _http;
        private readonly SquareClient _client;

        public SquareNightlyRefundReadSource(string accessToken, string location, bool inventoryConsented, HttpMessageHandler handler = null)
        {
            if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(location))
                throw new ArgumentException("A verified Square grant and location are required.");
            _location = location;
            _accessToken = accessToken;
            _inventoryConsented = inventoryConsented;
            _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
            _client = new SquareClient(accessToken, new ClientOptions
            {
                BaseUrl = SquareOAuthEnvironment.ProductionBaseUrl,
                HttpClient = _http
            });
        }

        internal async Task<List<PaymentRefund>> IssuedAsync(DateTime start, DateTime end, CancellationToken ct)
        {
            var page = await _client.Refunds.ListAsync(new ListRefundsRequest
            {
                BeginTime = start.ToString("O", CultureInfo.InvariantCulture),
                EndTime = end.ToString("O", CultureInfo.InvariantCulture),
                LocationId = _location, Limit = 100
            }, cancellationToken: ct);
            var result = new List<PaymentRefund>();
            await foreach (var refund in page)
            {
                ct.ThrowIfCancellationRequested();
                if (!SquareDailySalesAudit.TrySquareInstant(refund.CreatedAt, out var issued) || refund.LocationId != _location)
                    throw new InvalidOperationException("Refund scope unclear.");
                if (issued.UtcDateTime >= start && issued.UtcDateTime < end && refund.Status is not ("FAILED" or "REJECTED"))
                    result.Add(refund);
            }
            return result;
        }

        public async Task<PaymentRefund> ReadRefundAsync(string id, CancellationToken ct)
        {
            var response = await _client.Refunds.GetAsync(new GetRefundsRequest { RefundId = id }, cancellationToken: ct);
            if (response?.Refund == null || response.Errors?.Any() == true) throw new InvalidOperationException();
            return response.Refund;
        }

        public async Task<Payment> ReadPaymentAsync(string id, CancellationToken ct)
        {
            var response = await _client.Payments.GetAsync(new GetPaymentsRequest { PaymentId = id }, cancellationToken: ct);
            if (response?.Payment == null || response.Errors?.Any() == true) throw new InvalidOperationException();
            return response.Payment;
        }

        public async Task<Order> ReadOrderAsync(string id, CancellationToken ct)
        {
            var response = await _client.Orders.GetAsync(new GetOrdersRequest { OrderId = id }, cancellationToken: ct);
            if (response?.Order == null || response.Errors?.Any() == true) throw new InvalidOperationException();
            return response.Order;
        }

        public async Task<IReadOnlyList<SquareRefundStockMovement>> ReadStockAsync(PaymentRefund refund, Order returned, CancellationToken ct)
        {
            if (!_inventoryConsented || string.IsNullOrWhiteSpace(refund?.Id) || string.IsNullOrWhiteSpace(refund.OrderId) ||
                refund.LocationId != _location || returned?.LocationId != _location || refund.OrderId != returned.Id)
                throw new InvalidOperationException("Inventory read is not in the consented refund scope.");
            // Square Retail inventory can reference the older Orders Refund ID. Only the
            // verified return order may supply that alias: tender_id + "_" + id must exactly
            // equal the PaymentRefund ID. A suffix or a matching stock timestamp is not proof.
            var references = (returned.Refunds ?? []).ToArray();
            var matches = references.Where(r => !string.IsNullOrWhiteSpace(r?.Id) && !string.IsNullOrWhiteSpace(r.TenderId) &&
                r.TenderId + "_" + r.Id == refund.Id).ToArray();
            if (matches.Length > 1 || (matches.Length == 1 && references.Count(r => r?.Id == matches[0].Id) != 1))
                throw new InvalidOperationException("The return order contains an ambiguous inventory refund reference.");
            var legacyRefundId = matches.SingleOrDefault()?.Id;
            // An alias may not override a conflicting order reference, amount or location.
            var reference = references.Length == 1 ? references[0] : null;
            if (references.Length > 0 && (reference == null ||
                (reference.Id != refund.Id && legacyRefundId == null) ||
                (!string.IsNullOrEmpty(reference.LocationId) && reference.LocationId != _location) ||
                (reference.AmountMoney != null && (reference.AmountMoney.Amount != refund.AmountMoney?.Amount ||
                    reference.AmountMoney.Currency != refund.AmountMoney?.Currency))))
                throw new InvalidOperationException("The return order conflicts with the payment refund.");
            var variations = (returned.Returns ?? []).SelectMany(r => r.ReturnLineItems ?? [])
                .Select(r => r.CatalogObjectId).Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal).ToArray();
            if (variations.Length == 0 || variations.Length > 500)
                throw new InvalidOperationException("Inventory lookup needs specific refunded variations.");
            var created = SquareSalesTradingClock.ParseInstant(refund.CreatedAt);
            var updated = SquareSalesTradingClock.ParseInstant(refund.UpdatedAt);
            if (updated < created) throw new InvalidOperationException();
            // A later stock-in can be recorded after the refund itself stops changing.
            // Exhaust all available pages up to the time of each read.
            var after = created.AddDays(-1).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            // Check errors on each response and bound pagination, including repeated empty pages.
            var result = new List<SquareRefundStockMovement>();
            var unattributedStockIns = new HashSet<string>(StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string cursor = null;
            for (var page = 0; page < 12; page++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post,
                    SquareOAuthEnvironment.ProductionBaseUrl + "/v2/inventory/changes/batch-retrieve");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
                request.Headers.Add("Square-Version", "2026-11-18");
                request.Content = JsonContent.Create(new
                {
                    location_ids = new[] { _location }, catalog_object_ids = variations, types = new[] { "ADJUSTMENT" },
                    updated_after = after, cursor, limit = 1000
                });
                using var reply = await _http.SendAsync(request, ct);
                reply.EnsureSuccessStatusCode();
                // This SDK version predates Square's 2026-07-15 removal of
                // InventoryAdjustment.location_id. Read the pinned wire schema.
                var response = await reply.Content.ReadFromJsonAsync<InventoryPage>(cancellationToken: ct);
                if (response?.Changes == null || response.Errors?.Length > 0) throw new InvalidOperationException();
                foreach (var change in response.Changes)
                {
                    var a = change?.Adjustment;
                    if (change?.Type != "ADJUSTMENT" || a == null ||
                        string.IsNullOrWhiteSpace(a.FromLocationId) || string.IsNullOrWhiteSpace(a.ToLocationId) ||
                        (a.FromLocationId != _location && a.ToLocationId != _location) ||
                        !variations.Contains(a.CatalogObjectId, StringComparer.Ordinal))
                        throw new InvalidOperationException();
                    // A suffix alone can never prove a match. It can, however, indicate
                    // an unresolved legacy stock-in, which must veto an inferred skip.
                    var unprovedAlias = legacyRefundId == null && !string.IsNullOrWhiteSpace(a.RefundId) &&
                        refund.Id.EndsWith("_" + a.RefundId, StringComparison.Ordinal);
                    if ((string.IsNullOrWhiteSpace(a.RefundId) || unprovedAlias) &&
                        a.ToState == "IN_STOCK" && (a.FromState is "RETURNED_BY_CUSTOMER" or "SOLD" || a.Reason?.Type == "RETURNED"))
                        unattributedStockIns.Add(a.CatalogObjectId);
                    if (a.RefundId != refund.Id && (legacyRefundId == null || a.RefundId != legacyRefundId)) continue;
                    if (a.FromLocationId != _location || a.ToLocationId != _location ||
                        !decimal.TryParse(a.Quantity, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var quantity) ||
                        quantity <= 0)
                        throw new InvalidOperationException();
                    // Keep the canonical ID downstream so the planner and replay keys do not change.
                    if (a.Reason != null && (a.Reason.Type != "RETURNED" || a.ToState != "IN_STOCK"))
                        throw new InvalidOperationException("The adjustment reason conflicts with the return.");
                    result.Add(new(a.Id, refund.Id, a.ToLocationId, a.CatalogObjectId, a.FromState, a.ToState,
                        quantity, a.CreatedAt, a.Reason?.Type, a.RefundId));
                }
                if (string.IsNullOrEmpty(response.Cursor))
                {
                    if (result.Any(m => m.ToState == "RETURNED_BY_CUSTOMER" && unattributedStockIns.Contains(m.VariationId) &&
                        !result.Any(other => other.VariationId == m.VariationId && other.ToState == "IN_STOCK")))
                        throw new InvalidOperationException("A possible stock-in lacks a refund reference.");
                    return result;
                }
                if (string.IsNullOrWhiteSpace(response.Cursor) || !cursors.Add(response.Cursor)) throw new InvalidOperationException();
                cursor = response.Cursor;
            }
            throw new InvalidOperationException("Inventory scope could not be exhausted.");
        }

        public void Dispose() => _http.Dispose();

        private sealed record InventoryPage(InventoryChange[] Changes, JsonElement[] Errors, string Cursor);
        private sealed record InventoryChange(string Type, InventoryAdjustment Adjustment);
        private sealed record AdjustmentReason(string Type);
        private sealed record InventoryAdjustment(string Id, string Quantity,
            [property: JsonPropertyName("reason_id")] AdjustmentReason Reason,
            [property: JsonPropertyName("refund_id")] string RefundId,
            [property: JsonPropertyName("from_location_id")] string FromLocationId,
            [property: JsonPropertyName("to_location_id")] string ToLocationId,
            [property: JsonPropertyName("catalog_object_id")] string CatalogObjectId,
            [property: JsonPropertyName("from_state")] string FromState,
            [property: JsonPropertyName("to_state")] string ToState,
            [property: JsonPropertyName("created_at")] string CreatedAt);
    }
}
