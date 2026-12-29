using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using com.fourth.pipeline.pos;
using com.fourth.pipeline.pos.Model;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;
using Square;

namespace domain.pipeline.fourth.com.Services.Square
{
    public interface ISquareNightlyRefundSource
    {
        Task<PaymentRefund> ReadRefundAsync(string id, CancellationToken ct);
        Task<Payment> ReadPaymentAsync(string id, CancellationToken ct);
        Task<Order> ReadOrderAsync(string id, CancellationToken ct);
        Task<IReadOnlyList<SquareRefundStockMovement>> ReadStockAsync(PaymentRefund refund, Order returned, CancellationToken ct);
    }

    public sealed record SquareInferredSkip(string RefundId, string ReturnOrderId, string VariationId,
        string AdjustmentId, decimal Quantity);
    public sealed record SquareRefundStockProof(string ReturnOrderId, string OriginalLineUid,
        SquareRefundStockMovement Movement);
    public sealed record SquareNightlyRefundIssue(string RefundId, string Code)
    {
        public string MissingProduct { get; init; }
    }
    public sealed record SquareRefundPreviewItem(string Plu, string Description, string MajorGroup, string FamilyGroup, decimal UnitListPrice);
    public sealed record SquareRefundDayPreview(DateOnly TradingDate, IReadOnlyList<SquareFourthRefundPreview> Plans,
        IReadOnlyList<SquareNightlyRefundIssue> Issues, byte[] Csv, int Rows)
    {
        internal IReadOnlyList<TransactionDatasetRow> VerifiedRows { get; init; } = [];
        internal IReadOnlyList<PaymentRefund> VerifiedRefunds { get; init; } = [];
        internal IReadOnlyList<SquareInferredSkip> InferredSkips { get; init; } = [];
        internal IReadOnlyList<SquareRefundStockProof> StockProof { get; init; } = [];
    }
    public sealed record SquareNightlyRefundResult(bool SourceComplete, bool HoldSalesDispatch, IReadOnlyList<SquareRefundDayPreview> Days);

    /// <summary>Nightly review only. These bytes cannot be dispatched as a sales submission.</summary>
    public static class SquareNightlyRefundPreview
    {
        private const int MaxRefunds = 100;
        public const string RunType = "SalesRefundPreview";
        public const string DispatchHold = "NightlyRefundReviewRequired";

        public static async Task<SquareNightlyRefundResult> BuildAsync(FourthPipelineContext db, int brandId,
            int storeIntegrationId, string merchantId, FourthSalesExportContext destination,
            SquareSalesTradingClock clock, DateOnly day, DateTimeOffset checkedAt,
            ISquareNightlyRefundSource source, bool inventoryConsented,
            Func<OrderLineItem, SquareRefundPreviewItem> classifyItem, CancellationToken ct,
            Func<Order, CancellationToken, Task> prepare = null)
        {
            var (start, end) = clock.Window(day);
            var checkpoint = await db.SquareRefundCheckpoints.AsNoTracking().SingleOrDefaultAsync(c =>
                c.StoreIntegrationId == storeIntegrationId && c.BrandId == brandId &&
                c.SquareMerchantId == merchantId && c.SquareLocationId == destination.SquareLocationId &&
                c.StoreIntegration.Active && c.StoreIntegration.Store.Active && c.StoreIntegration.Store.BrandId == brandId &&
                c.StoreIntegration.SquareStoreConfigs.Count(s => s.Active) == 1 &&
                c.StoreIntegration.SquareStoreConfigs.Any(s => s.Active && s.LocationId == destination.SquareLocationId), ct);
            if (checkpoint == null || checkpoint.CompletedThroughUtc < end || checkedAt.UtcDateTime < end)
                return new(false, true, []);
            var selected = await db.SquareRefundObservations.AsNoTracking().Where(r =>
                r.StoreIntegrationId == storeIntegrationId && r.SquareCreatedAtUtc < end &&
                (r.Status == "COMPLETED" || r.Status == "PENDING" || r.Conflict) &&
                (r.SquareCreatedAtUtc >= start ||
                    (r.SquareUpdatedAtUtc >= start && r.SquareUpdatedAtUtc < end) ||
                    (r.FirstCompletionObservedAtUtc >= start && r.FirstCompletionObservedAtUtc <= checkedAt.UtcDateTime)))
                .OrderBy(r => r.SquareCreatedAtUtc).ThenBy(r => r.RefundId)
                .Take(MaxRefunds + 1).ToArrayAsync(ct);
            // Conflicting identity, incomplete pagination/checkpoint, or a large batch must
            // not silently approve sales or result in a partial daily refund preview.
            if (selected.Length > MaxRefunds) return new(false, true, []);

            var results = new List<SquareRefundDayPreview>();
            foreach (var group in selected.GroupBy(r => clock.TradingDate(DateTime.SpecifyKind(r.SquareCreatedAtUtc, DateTimeKind.Utc))))
            {
                var plans = new List<SquareFourthRefundPreview>();
                var verified = new List<PaymentRefund>();
                var inferred = new List<SquareInferredSkip>();
                var proof = new Dictionary<string, SquareRefundStockProof>(StringComparer.Ordinal);
                var issues = new List<SquareNightlyRefundIssue>();
                var rows = new List<TransactionDatasetRow>();
                foreach (var observation in group)
                {
                    ct.ThrowIfCancellationRequested();
                    if (observation.Conflict || observation.Status != "COMPLETED")
                    {
                        issues.Add(new(observation.RefundId, observation.Conflict ? "ConflictingRefund" : "RefundStillPending"));
                        continue;
                    }

                    var step = "RefundSnapshotChangedOrUnavailable";
                    try
                    {
                        if (string.IsNullOrWhiteSpace(observation.PaymentId) || string.IsNullOrWhiteSpace(observation.OrderId))
                        {
                            issues.Add(new(observation.RefundId, "ReturnOrderOrPaymentNotLinked"));
                            continue;
                        }
                        var refund = await source.ReadRefundAsync(observation.RefundId, ct);
                        if (!Matches(observation, refund, destination.SquareLocationId))
                        {
                            issues.Add(new(observation.RefundId, step));
                            continue;
                        }
                        step = "OriginalSaleOrReturnUnavailable";
                        var payment = await source.ReadPaymentAsync(refund.PaymentId, ct);
                        if (payment?.Id != refund.PaymentId || payment.LocationId != destination.SquareLocationId ||
                            payment.Status != "COMPLETED" || string.IsNullOrWhiteSpace(payment.OrderId))
                            throw new InvalidOperationException();
                        var returned = await source.ReadOrderAsync(refund.OrderId, ct);
                        var original = await source.ReadOrderAsync(payment.OrderId, ct);
                        if (returned?.Id != refund.OrderId || returned.LocationId != destination.SquareLocationId ||
                            original?.Id != payment.OrderId || original.LocationId != destination.SquareLocationId)
                            throw new InvalidOperationException();
                        var itemised = (returned.Returns ?? []).SelectMany(r => r.ReturnLineItems ?? [])
                            .Any(r => r.ItemType?.Value == "ITEM");
                        if (itemised && !inventoryConsented)
                        {
                            issues.Add(new(observation.RefundId, "InventoryConsentRequired"));
                            continue;
                        }
                        step = "InventoryEvidenceUnavailable";
                        var inventory = itemised ? await source.ReadStockAsync(refund, returned, ct) : [];
                        var confirmation = itemised ? await source.ReadStockAsync(refund, returned, ct) : [];
                        step = "UnverifiedRefundMoneyItemsOrStock";
                        var skips = itemised ? SquareFourthRefundPlan.ConfirmStock(
                            refund, original, returned, checkedAt, inventory, confirmation) : [];
                        var plan = SquareFourthRefundPlan.Build(destination.SquareLocationId, clock, refund, payment,
                            original, returned, inventory, skips);
                        if (plan.RefundTradingDate != group.Key) throw new InvalidOperationException();
                        foreach (var movement in inventory)
                        {
                            var line = original.LineItems.Single(l => l.CatalogObjectId == movement.VariationId);
                            if (!proof.TryAdd(movement.AdjustmentId, new(returned.Id, line.Uid, movement)))
                                throw new InvalidOperationException("An inventory adjustment was attributed to two refunds.");
                        }
                        plans.Add(plan);
                        step = "RefundTenderUnverifiedOrUnsupported";
                        var tenderType = VerifiedTenderType(refund, payment, original);
                        step = "RefundCatalogueIdentityUnavailable";
                        if (prepare != null) await prepare(original, ct);
                        foreach (var skip in skips)
                        {
                            var variation = original.LineItems.Single(l => l.Uid == skip.OriginalLineUid).CatalogObjectId;
                            var evidence = inventory.Single(m => m.VariationId == variation);
                            inferred.Add(new(refund.Id, returned.Id, variation, evidence.AdjustmentId, evidence.Quantity));
                        }
                        verified.Add(refund);
                        rows.AddRange(ComposeRows(plan, original, destination, clock, classifyItem, tenderType, issues));
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && ex is
                        (InvalidOperationException or ArgumentException or OverflowException or System.Net.Http.HttpRequestException
                            or SquareApiException or System.Text.Json.JsonException or TaskCanceledException))
                    {
                        // Never persist raw provider responses, tokens, or payment details.
                        issues.Add(new(observation.RefundId, step));
                    }
                }
                byte[] csv = null;
                if (issues.Count == 0 && rows.Count > 0)
                {
                    using var buffer = new MemoryStream();
                    SquarePosSalesPreview.WriteCsv(buffer, rows);
                    var bytes = buffer.ToArray();
                    if (SquarePosCsvStructure.CheckRefundOnly(bytes).Count == 0) csv = bytes;
                    else issues.Add(new(null, "RefundCsvStructure"));
                }
                results.Add(new(group.Key, plans, issues, csv, csv == null ? 0 : rows.Count)
                {
                    VerifiedRows = csv == null ? [] : rows,
                    VerifiedRefunds = csv == null ? [] : verified,
                    InferredSkips = csv == null ? [] : inferred,
                    StockProof = csv == null ? [] : proof.Values.OrderBy(p => p.Movement.AdjustmentId, StringComparer.Ordinal).ToArray()
                });
            }
            // A prior-day correction is held in its own report. Only same-day refund
            // evidence holds today's sales here; the independent legacy refund gate stays.
            return new(true, results.Any(group => group.TradingDate == day), results);
        }

        private static bool Matches(SquareRefundObservation observation, PaymentRefund refund, string location) =>
            refund?.Id == observation.RefundId && refund.LocationId == location &&
            refund.Status == "COMPLETED" && refund.Unlinked != true &&
            refund.AmountMoney?.Currency == Currency.Gbp && observation.Currency == "GBP" &&
            refund.AmountMoney.Amount == observation.MinorUnits && refund.PaymentId == observation.PaymentId &&
            refund.OrderId == observation.OrderId &&
            SquareDailySalesAudit.TrySquareInstant(refund.CreatedAt, out var created) && created.UtcDateTime == observation.SquareCreatedAtUtc &&
            SquareDailySalesAudit.TrySquareInstant(refund.UpdatedAt, out var updated) && updated.UtcDateTime == observation.SquareUpdatedAtUtc;

        private static string VerifiedTenderType(PaymentRefund refund, Payment payment, Order original)
        {
            // The Camden Test format reverses the original method, not an inferred or
            // alternate destination. Never guess a missing or conflicting tender leg.
            var tenders = (original.Tenders ?? []).Where(t => t.PaymentId == payment.Id).ToArray();
            if (payment.SourceType is not ("CASH" or "CARD") ||
                (!string.IsNullOrEmpty(refund.DestinationType) && refund.DestinationType != payment.SourceType) ||
                tenders.Length != 1 || tenders[0].Type.Value != payment.SourceType ||
                tenders[0].AmountMoney?.Currency != Currency.Gbp ||
                tenders[0].AmountMoney.Amount != payment.TotalMoney.Amount)
                throw new InvalidOperationException("No supported original tender leg matches the refund.");
            return payment.SourceType;
        }

        private static TransactionDatasetRow[] ComposeRows(SquareFourthRefundPreview plan, Order original,
            FourthSalesExportContext destination, SquareSalesTradingClock clock, Func<OrderLineItem, SquareRefundPreviewItem> classifyItem,
            string tenderType, List<SquareNightlyRefundIssue> issues)
        {
            var rows = new List<TransactionDatasetRow>();
            var id = StableId(destination.SquareLocationId, plan.RefundId, "check");
            rows.Add(Row(TransactionTypeCodes.TAB_OPEN, "open", TransactionStartEndCodes.Start, 0, 0, 0));
            foreach (var line in plan.Lines.OrderBy(l => l.OriginalLineUid, StringComparer.Ordinal))
            {
                var sourceLine = original.LineItems.Single(x => x.Uid == line.OriginalLineUid);
                var item = classifyItem(sourceLine);
                if (item != null && string.IsNullOrWhiteSpace(item.Plu))
                {
                    issues.Add(new(plan.RefundId, SquarePosCsvStructure.MissingProductCode)
                        { MissingProduct = SquarePosCsvStructure.ProductLabel(item.Description) });
                    continue; // Any issue suppresses the whole day's CSV, including otherwise valid lines.
                }
                if (item == null || new[] { item.Plu, item.Description, item.MajorGroup, item.FamilyGroup }
                    .Any(x => string.IsNullOrWhiteSpace(x) || x == SquareSalesCategory.Unclassified) || item.UnitListPrice < 0)
                    throw new InvalidOperationException();
                var row = Row(line.TransactionTypeCode, "item:" + sourceLine.Uid, TransactionStartEndCodes.None,
                    line.Quantity, line.PaidPence, line.TaxPence ?? 0);
                row.SalesItemGUID = sourceLine.Uid;
                row.SalesItemPLU = item.Plu;
                row.SalesItemDesc = item.Description;
                row.MajorGroupDesc = item.MajorGroup;
                row.FamilyGroupDesc = item.FamilyGroup;
                row.ListPrice = row.ListPriceConv = -item.UnitListPrice;
                rows.Add(row);
            }
            // Fourth confirmed separate later-day voids and an original-method negative
            // tender, with no original check reference. Closing values are totals.
            // These are check boundaries within the daily file, not a second upload.
            var tender = Row(TransactionTypeCodes.TENDER, "tender", TransactionStartEndCodes.None, 0, 0, 0);
            tender.TenderTypeCode = tender.TenderTypeDesc = tenderType;
            tender.TenderAmount = tender.TenderAmountConv = -plan.RefundedPence / 100m;
            rows.Add(tender);
            var close = Row(TransactionTypeCodes.TAB_CLOSE, "close", TransactionStartEndCodes.End,
                plan.Lines.Sum(line => line.Quantity), -plan.RefundedPence, plan.Lines.Sum(line => line.TaxPence ?? 0));
            close.ListPrice = close.ListPriceConv = close.TenderAmount = close.TenderAmountConv = close.PricePaid;
            rows.Add(close);
            return rows.ToArray();

            TransactionDatasetRow Row(string type, string key, string marker, decimal quantity, long paid, long tax)
            {
                var row = new TransactionDatasetRow
                {
                    TransactionId = StableId(destination.SquareLocationId, plan.RefundId, key),
                    CheckCode = id, ReceiptCode = id, TransactionTypeCode = type, TransactionStartEnd = marker,
                    RecordActivityCode = (rows.Count + 1).ToString(CultureInfo.InvariantCulture),
                    Qty = quantity.ToString(CultureInfo.InvariantCulture), Currency = type == TransactionTypeCodes.TAB_OPEN ? "" : "GBP",
                    PricePaid = paid / 100m, PricePaidConv = paid / 100m, Tax = tax / 100m, TaxConv = tax / 100m,
                    IsDeleted = "FALSE"
                };
                clock.Stamp(row, plan.IssuedAt, plan.IssuedAt);
                destination.ApplyDestination(row);
                return row;
            }
        }

        private static string StableId(string location, string refund, string key) =>
            "RV-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{location.Length}:{location}{refund.Length}:{refund}{key}")))[..43];
    }
}
