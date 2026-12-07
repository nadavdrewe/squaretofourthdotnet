using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using domain.pipeline.fourth.com.Services.Square;

// Dated QA evidence, invoked only after the active production grant and encrypted copies
// have been verified for the isolated Camden test seller. POSTs below are inventory reads.
internal static class CamdenRetailReturnEvidence
{
    private const string Start = "2026-12-04T04:00:00Z", End = "2026-12-05T04:00:00Z", Sku = "375672C";

    internal static async Task<int> ReadAsync(string accessToken, string location, CancellationToken ct)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        { BaseAddress = new Uri("https://connect.squareup.com"), Timeout = TimeSpan.FromSeconds(12) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        http.DefaultRequestHeaders.Add("Square-Version", "2026-11-18");

        var refunds = await Pages("refunds", cursor => Read(
            $"/v2/refunds?location_id={Esc(location)}&begin_time={Esc(Start)}&end_time={Esc(End)}&limit=100" +
            (cursor is null ? "" : "&cursor=" + Esc(cursor))));
        var candidates = refunds.Where(r => Str(r, "location_id") == location && IsTimeInRange(Str(r, "created_at")) &&
            IsPound(r, "amount_money") && !string.IsNullOrWhiteSpace(Str(r, "payment_id"))).ToArray();
        Require(candidates.Length is > 0 and <= 20, "unexpected number of Camden £1 refund candidates");
        var cases = new List<ReturnCase>();
        foreach (var r in candidates)
        {
            var payment = F(await Read("/v2/payments/" + Esc(Str(r, "payment_id")!)), "payment");
            var receipt = Str(payment, "receipt_number");
            if (receipt is not ("aw6w" or "SkAz")) continue;
            Require(Str(r, "status") == "COMPLETED" && Str(payment, "status") == "COMPLETED" &&
                Str(payment, "location_id") == location && Str(payment, "source_type") == "CASH" &&
                Str(payment, "id") == Str(r, "payment_id") && !string.IsNullOrWhiteSpace(Str(r, "id")) &&
                IsPound(payment, "total_money") && Arr(payment, "refund_ids").Any(x => x.GetString() == Str(r, "id")),
                "receipt did not bind to a completed £1 cash payment and its refund");
            var sale = await Order(Str(payment, "order_id"));
            var ret = await Order(Str(r, "order_id"));
            var retGroup = Arr(ret, "returns").Single();
            Require(Str(retGroup, "source_order_id") == Str(sale, "id") && Str(sale, "state") == "COMPLETED",
                "return is not linked to the original closed sale");
            var line = Arr(retGroup, "return_line_items").Single();
            var item = Arr(sale, "line_items").Single(l => Str(l, "uid") == Str(line, "source_line_item_uid"));
            var variant = Str(line, "catalog_object_id");
            Require(!string.IsNullOrWhiteSpace(variant) && Str(item, "catalog_object_id") == variant &&
                Str(line, "item_type") == "ITEM" && Quantity(line) == 1 && Quantity(item) == 1,
                "return is not one unit of the original item variation");
            var variation = F(await Read("/v2/catalog/object/" + Esc(variant!)), "object");
            Require(Str(variation, "id") == variant && Str(F(variation, "item_variation_data"), "sku") == Sku,
                "return is not for the dedicated Camden QA SKU");
            var refundId = Str(r, "id")!;
            // Require the documented composite match before allowing a legacy Orders refund ID.
            var legacyIds = Arr(ret, "refunds").Where(x => !string.IsNullOrWhiteSpace(Str(x, "id")) &&
                Str(x, "tender_id") + "_" + Str(x, "id") == refundId).Select(x => Str(x, "id")!).Distinct().ToArray();
            cases.Add(new(receipt, refundId, legacyIds, Str(payment, "id")!, Str(sale, "id")!, Str(ret, "id")!,
                variant!, Str(r, "created_at")!, Str(r, "updated_at")!, Str(ret, "closed_at")));
        }
        Require(cases.Count == 2 && cases.Select(c => c.Receipt).Distinct().Count() == 2 &&
            cases.Select(c => c.VariationId).Distinct().Count() == 1, "both exact receipts and shared SKU are required");
        var itemId = cases[0].VariationId;
        var changes = await Pages("changes", cursor => Read("/v2/inventory/changes/batch-retrieve", new
        { catalog_object_ids = new[] { itemId }, location_ids = new[] { location },
            updated_after = Start, updated_before = End, types = new[] { "ADJUSTMENT" }, cursor, limit = 100 }));
        var adjustments = changes.Select(c => F(c, "adjustment")).ToArray();
        Require(adjustments.All(a => Str(a, "id") != null && Str(a, "catalog_object_id") == itemId &&
            (Str(a, "from_location_id") == location || Str(a, "to_location_id") == location)) &&
            adjustments.Select(a => Str(a, "id")).Distinct().Count() == adjustments.Length,
            "inventory page contained unexpected or duplicate adjustments");
        var counts = await Pages("counts", cursor => Read("/v2/inventory/counts/batch-retrieve", new
        { catalog_object_ids = new[] { itemId }, location_ids = new[] { location }, states = new[] { "IN_STOCK" }, cursor }));
        Require(counts.Length == 1 && Str(counts[0], "location_id") == location &&
            Str(counts[0], "catalog_object_id") == itemId && Str(counts[0], "state") == "IN_STOCK", "stock count was not unique");

        var evidence = cases.Select(c =>
        {
            var linked = adjustments.Where(a => Str(a, "refund_id") == c.RefundId ||
                c.LegacyRefundIds.Contains(Str(a, "refund_id"))).ToArray();
            return new { Case = c, Adjustments = linked.Select(Summarize),
                ExactStockIn = linked.Count(a => Str(a, "to_state") == "IN_STOCK" &&
                    Str(a, "from_state") is "SOLD" or "RETURNED_BY_CUSTOMER" &&
                    Str(a, "from_location_id") == location && Str(a, "to_location_id") == location && Quantity(a) == 1),
                StockInCount = linked.Count(a => Str(a, "to_state") == "IN_STOCK") };
        }).ToArray();
        var restocked = evidence.Single(e => e.Case.Receipt == "aw6w");
        var skip = evidence.Single(e => e.Case.Receipt == "SkAz");
        // For this dedicated SKU, also ensure there is no second, unattributed stock-in
        // adjustment near the returns making the negative skip observation inconclusive.
        var stockInSinceSale = adjustments.Count(a => Str(a, "to_state") == "IN_STOCK" &&
            DateTimeOffset.TryParse(Str(a, "occurred_at"), out var occurred) &&
            occurred >= DateTimeOffset.Parse(restocked.Case.Created, CultureInfo.InvariantCulture).AddMinutes(-1));
        var matched = restocked.ExactStockIn == 1 && restocked.StockInCount == 1 && skip.StockInCount == 0 &&
            stockInSinceSale == 1 && Quantity(counts[0]) == 4;
        var nightlyReader = new List<object>();
        if (matched)
        {
            using var actualReader = new SquareNightlyRefundReadSource(accessToken, location, inventoryConsented: true);
            foreach (var independentlyRead in evidence)
            {
                var c = independentlyRead.Case;
                var refund = await actualReader.ReadRefundAsync(c.RefundId, ct);
                var order = await actualReader.ReadOrderAsync(c.ReturnOrderId, ct);
                var moves = await actualReader.ReadStockAsync(refund, order, ct);
                var actualIds = moves.Select(m => m.AdjustmentId).OrderBy(id => id, StringComparer.Ordinal);
                var independentIds = adjustments.Where(a => Str(a, "refund_id") == c.RefundId ||
                    c.LegacyRefundIds.Contains(Str(a, "refund_id"))).Select(a => Str(a, "id"))
                    .OrderBy(id => id, StringComparer.Ordinal);
                Require(moves.All(m => m.RefundId == c.RefundId && m.LocationId == location &&
                    m.VariationId == itemId && m.Quantity == 1) && actualIds.SequenceEqual(independentIds) &&
                    moves.Count(m => m.ToState == "IN_STOCK") == independentlyRead.ExactStockIn,
                    "nightly stock reader did not match the independent Square evidence");
                nightlyReader.Add(new { c.Receipt, Adjustments = moves.Count, StockIn = independentlyRead.ExactStockIn });
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { CamdenOnly = true, Sku, Cases = evidence,
            CurrentInStock = Quantity(counts[0]), MatchedOperatorEvidence = matched,
            NightlyReader = nightlyReader, AdjustmentJournal = adjustments.Select(Summarize), SquareWrites = 0, FourthCalls = 0 }));
        return matched ? 0 : 4;

        async Task<JsonElement> Order(string? id)
        {
            Require(!string.IsNullOrWhiteSpace(id), "no Square order ID");
            var order = F(await Read("/v2/orders/" + Esc(id!)), "order");
            Require(Str(order, "id") == id && Str(order, "location_id") == location, "order is outside Camden");
            return order;
        }
        async Task<JsonElement> Read(string path, object? query = null)
        {
            using var request = new HttpRequestMessage(query is null ? HttpMethod.Get : HttpMethod.Post, path);
            if (query is not null) request.Content = JsonContent.Create(query);
            using var response = await http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var root = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            Require(root.ValueKind == JsonValueKind.Object && !Arr(root, "errors").Any(), "Square reported an API error");
            return root;
        }
    }

    private static async Task<JsonElement[]> Pages(string field, Func<string?, Task<JsonElement>> read)
    {
        var seen = new HashSet<string>();
        var result = new List<JsonElement>();
        string? cursor = null;
        for (var page = 0; page < 8; page++)
        {
            var root = await read(cursor);
            Require(F(root, field).ValueKind is JsonValueKind.Array or JsonValueKind.Undefined, "invalid Square page");
            result.AddRange(Arr(root, field));
            cursor = Str(root, "cursor");
            if (string.IsNullOrWhiteSpace(cursor)) return result.ToArray();
            Require(seen.Add(cursor), "Square repeated a cursor");
        }
        throw new EvidenceException("Square result exceeded the Camden QA page bound");
    }
    private static object Summarize(JsonElement a) => new { Id = Str(a, "id"), RefundId = Str(a, "refund_id"),
        From = Str(a, "from_state"), To = Str(a, "to_state"), Quantity = Quantity(a),
        FromLocation = Str(a, "from_location_id"), ToLocation = Str(a, "to_location_id"), Occurred = Str(a, "occurred_at") };
    private static bool IsPound(JsonElement v, string k) => F(F(v, k), "amount").ValueKind == JsonValueKind.Number &&
        F(F(v, k), "amount").GetInt64() == 100 && Str(F(v, k), "currency") == "GBP";
    private static bool IsTimeInRange(string? stamp) => DateTimeOffset.TryParse(stamp, out var instant) &&
        instant >= DateTimeOffset.Parse(Start, CultureInfo.InvariantCulture) && instant < DateTimeOffset.Parse(End, CultureInfo.InvariantCulture);
    private static decimal Quantity(JsonElement v) => decimal.Parse(Str(v, "quantity") ?? "", CultureInfo.InvariantCulture);
    private static string Esc(string v) => Uri.EscapeDataString(v);
    private static string? Str(JsonElement v, string k) => F(v, k).ValueKind == JsonValueKind.String ? F(v, k).GetString() : null;
    private static JsonElement F(JsonElement v, string k) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(k, out var x) ? x : default;
    private static IEnumerable<JsonElement> Arr(JsonElement v, string k) => F(v, k).ValueKind == JsonValueKind.Array ? F(v, k).EnumerateArray() : [];
    private static void Require(bool condition, string reason) { if (!condition) throw new EvidenceException(reason); }
    internal sealed class EvidenceException(string reason) : Exception(reason);
    private sealed record ReturnCase(string Receipt, string RefundId, string[] LegacyRefundIds, string PaymentId,
        string SaleOrderId, string ReturnOrderId, string VariationId, string Created, string Updated, string? ReturnClosed);
}
