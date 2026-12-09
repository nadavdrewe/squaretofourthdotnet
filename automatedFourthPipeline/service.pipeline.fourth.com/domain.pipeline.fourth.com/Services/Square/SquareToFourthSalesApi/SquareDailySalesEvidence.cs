using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using com.fourth.pipeline.pos;
using CsvHelper;
using Square;

namespace domain.pipeline.fourth.com.Services.Square
{
    public sealed record SquareDailyMeasure(string Key, string Label, decimal Square, decimal? Fourth, bool Money = true)
    {
        public decimal? Difference => Fourth - Square;
    }
    public sealed record SquareDailyIssue(string Stage, string Code, string SourceId, string RelatedId = null,
        decimal? ExpectedAmount = null, decimal? ActualAmount = null, string Explanation = null);
    public sealed record SquareDailyTimingEntry(string CheckId, string PaymentId, string CapturedAt,
        decimal Amount, bool CapturedOutsideWindow);
    public enum SquareDailyCsvStatus { Reconciled, NeedsReview, OpenDay, NoSales }

    public sealed record SquareDailySalesEvidence(IReadOnlyList<SquareDailyMeasure> Measures,
        IReadOnlyList<SquareDailyIssue> Examples, int RawIssueCount, int CsvRefundIssueCount,
        IReadOnlyList<SquareDailyTimingEntry> TimingEntries = null, int TimingEntryCount = 0)
    {
        public SquareDailyCsvStatus CsvStatus(bool provisional, int rows, IReadOnlyList<string> holds)
        {
            if (rows < 0 || holds == null || Measures == null ||
                RawIssueCount != 0 || CsvRefundIssueCount != 0 || Examples?.Count != 0 ||
                Measures.Any(x => x.Difference is decimal delta && delta != 0) ||
                holds.Any(x => x != "TradingDayOpen" && (rows != 0 || x != "NoCsvRows")))
                return SquareDailyCsvStatus.NeedsReview;

            if (provisional) return SquareDailyCsvStatus.OpenDay;
            if (holds.Contains("TradingDayOpen")) return SquareDailyCsvStatus.NeedsReview;
            string[] required = ["checks", "gross", "discounts", "net-items", "item-tax", "check-total", "tips",
                "service-charges", "tender-count", "tenders", "refund-count", "refunds", "net-tenders"];
            if (required.Any(key => Measures.Where(m => m.Key == key).Take(2).ToArray() is not [{ Fourth: not null }]))
                return SquareDailyCsvStatus.NeedsReview;
            if (rows == 0)
                return required.All(key => Measures.Any(m => m.Key == key && m.Square == 0))
                    ? SquareDailyCsvStatus.NoSales : SquareDailyCsvStatus.NeedsReview;
            return holds.Count == 0 && Measures.Any(m => m.Key == "checks" && m.Square > 0)
                ? SquareDailyCsvStatus.Reconciled : SquareDailyCsvStatus.NeedsReview;
        }

        public decimal? UnexplainedNet(decimal dashboardNet) => dashboardNet -
            Measures.SingleOrDefault(x => x.Key == "net-tenders")?.Fourth -
            Measures.SingleOrDefault(x => x.Key == "capture-no-check")?.Square +
            Measures.SingleOrDefault(x => x.Key == "check-other-window")?.Square;
    }

    public static class SquareDailySalesAudit
    {
        // Square timestamps must identify an instant: never use the worker's local time zone.
        internal static bool TrySquareInstant(string value, out DateTimeOffset instant)
        {
            instant = default;
            if (value == null || value.Length < 20 || value[10] != 'T' ||
                !(value.EndsWith('Z') || (value[^3] == ':' && value[^6] is '+' or '-'))) return false;
            return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out instant);
        }

        public static SquareDailySalesEvidence Compare(IEnumerable<SquareLocationSalesDataset> datasets, byte[] payload,
            DateTime startUtc, DateTime endUtc, SquareTenderReport tenderReport, SquareSalesDetailReport detailReport)
        {
            var source = datasets.ToArray();
            var orders = source.SelectMany(x => x.orders ?? []).Where(x => x.State == OrderState.Completed).ToArray();
            var payments = source.SelectMany(x => x.paymentsForOrders ?? []).ToArray();
            var refunds = source.SelectMany(x => x.refundsForOrders ?? []).Where(x => x.Status == "COMPLETED").ToArray();
            var lines = orders.SelectMany(x => x.LineItems ?? []).ToArray();
            var tenders = orders.SelectMany(x => x.Tenders ?? []).ToArray();
            var charges = orders.SelectMany(x => x.ServiceCharges ?? []).ToArray();
            var paymentGroups = payments.Where(x => !string.IsNullOrWhiteSpace(x.Id)).ToLookup(x => x.Id, StringComparer.Ordinal);
            var linked = tenders.Select(x => x.PaymentId).Where(x => !string.IsNullOrEmpty(x)).ToHashSet(StringComparer.Ordinal);
            var issues = new List<SquareDailyIssue>();
            var rawCount = 0;
            void Flag(string code, string id)
            {
                rawCount++;
                if (issues.Count < 50) issues.Add(new("Square source", code, id));
            }
            void CheckIds(IEnumerable<string> ids, string kind)
            {
                foreach (var group in ids.GroupBy(x => x, StringComparer.Ordinal))
                    if (string.IsNullOrWhiteSpace(group.Key) || group.Count() != 1)
                        Flag("MissingOrDuplicate" + kind + "Id", group.Key);
            }
            bool InWindow(string value) => TrySquareInstant(value, out var when) &&
                when.UtcDateTime >= startUtc && when.UtcDateTime < endUtc;

            CheckIds(orders.Select(x => x.Id), "Order");
            CheckIds(payments.Select(x => x.Id), "Payment");
            CheckIds(refunds.Select(x => x.Id), "Refund");
            foreach (var dataset in source)
            {
                var ordersById = (dataset.orders ?? []).ToLookup(x => x.Id, StringComparer.Ordinal);
                var completedByOrder = (dataset.paymentsForOrders ?? []).Where(p => p.Status == "COMPLETED")
                    .ToLookup(p => p.OrderId, StringComparer.Ordinal);
                foreach (var order in dataset.orders ?? [])
                {
                    if (order.LocationId != dataset.Location?.Id || order.State != OrderState.Completed || !InWindow(order.ClosedAt))
                        Flag("OrderOutsideSelectedLocationOrClosedWindow", order.Id);
                    if (order.Returns?.Any() == true)
                        Flag("UnverifiedReturnOrExchange", order.Id);
                }
                foreach (var p in (dataset.paymentsForOrders ?? []).Where(p => p.Status == "COMPLETED"))
                {
                    if (p.LocationId != dataset.Location?.Id || p.TotalMoney?.Currency != Currency.Gbp || p.TotalMoney?.Amount == null)
                        Flag("CompletedPaymentHasInvalidLocationOrMoney", p.Id);
                    if (!TrySquareInstant(p.CreatedAt, out _))
                        Flag("CompletedPaymentMissingOrInvalidCreatedAt", p.Id);
                    else if (InWindow(p.CreatedAt) && !linked.Contains(p.Id))
                    {
                        var candidates = ordersById[p.OrderId].Take(2).ToArray();
                        if (candidates.Length != 1 || completedByOrder[p.OrderId].Take(2).Count() != 1 ||
                            paymentGroups[p.Id].Take(2).Count() != 1 ||
                            !InWindow(candidates[0].ClosedAt) ||
                            !SquareZeroValuePayment.IsTenderlessFreeCheck(p, candidates[0], dataset.Location?.Id))
                            Flag("CompletedPaymentNotInClosedChecks", p.Id);
                    }
                }
                foreach (var r in (dataset.refundsForOrders ?? []).Where(x => x.Status == "COMPLETED"))
                {
                    var original = paymentGroups[r.PaymentId].Take(2).ToArray();
                    if (!InWindow(r.UpdatedAt) || r.LocationId != dataset.Location?.Id || r.AmountMoney?.Currency != Currency.Gbp ||
                        r.AmountMoney?.Amount is not > 0)
                        Flag("RefundOutsideWindowOrInvalidMoney", r.Id);
                    if (original.Length != 1 || original[0].LocationId != dataset.Location?.Id || original[0].Status != "COMPLETED")
                        Flag("RefundOriginalPaymentNotVerified", r.Id);
                }
            }
            foreach (var group in refunds.GroupBy(x => x.PaymentId, StringComparer.Ordinal))
            {
                var original = paymentGroups[group.Key].Take(2).ToArray();
                if (original.Length == 1 && original[0].TotalMoney?.Amount is long captured && group.Sum(r => Pounds(r.AmountMoney)) > captured / 100m)
                    Flag("WindowRefundsExceedOriginalTender", group.Key);
            }

            issues.AddRange(tenderReport.Sample.Select(x => new SquareDailyIssue("Tender", x.Code, x.OrderId, x.PaymentId, x.ExpectedAmount, x.ActualAmount)));
            issues.AddRange(detailReport.Sample.Select(x => new SquareDailyIssue("CSV detail", x.Code, x.OrderId, x.LineId, Explanation: x.Explanation)));

            var metrics = ReadCsv(payload);
            var csvRefundIssues = 0;
            void FlagRefund(string code, string id, string csvId = null, decimal? expected = null, decimal? actual = null)
            {
                csvRefundIssues++;
                if (csvRefundIssues <= 50) issues.Add(new("CSV refund", code, id, csvId, expected, actual));
            }
            var knownRefundRows = new HashSet<string>(StringComparer.Ordinal);
            var csvRefundRows = metrics.RefundRows.ToLookup(x => x.TransactionId, StringComparer.Ordinal);
            foreach (var dataset in source)
            foreach (var refund in (dataset.refundsForOrders ?? []).Where(x => x.Status == "COMPLETED"))
            {
                if (string.IsNullOrWhiteSpace(refund.Id) || string.IsNullOrWhiteSpace(dataset.Location?.Id))
                    continue;
                var key = "R-" + Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes($"{dataset.Location.Id}:{refund.Id}")))[..46];
                knownRefundRows.Add(key);
                var found = csvRefundRows[key].Take(2).ToArray();
                var payment = paymentGroups[refund.PaymentId].Take(2).ToArray();
                if (found.Length != 1 || payment.Length != 1 || found[0].Check != payment[0].OrderId ||
                    found[0].Method != payment[0].SourceType + "_REFUND" ||
                    found[0].Currency != refund.AmountMoney?.Currency?.ToString() ||
                    found[0].Amount != -Pounds(refund.AmountMoney))
                    FlagRefund("RefundCsvDoesNotMatchOriginalTender", refund.Id, key, -Pounds(refund.AmountMoney),
                        found.Length == 1 ? found[0].Amount : null);
            }
            foreach (var extra in csvRefundRows.Where(x => !knownRefundRows.Contains(x.Key)))
                FlagRefund("UnexpectedCsvRefund", extra.Key);
            var itemPaid = lines.Sum(x => Pounds(x.TotalMoney));
            var itemTax = lines.Sum(x => Pounds(x.TotalTaxMoney));
            var discounts = lines.Sum(x => Pounds(x.TotalDiscountMoney));
            var tendered = tenders.Sum(x => Pounds(x.AmountMoney));
            var refunded = refunds.Sum(x => Pounds(x.AmountMoney));
            var capturedHere = payments.Where(x => x.Status == "COMPLETED" && InWindow(x.CreatedAt)).ToArray();
            var timing = capturedHere.Where(p => !linked.Contains(p.Id) && Pounds(p.TotalMoney) != 0)
                .Select(p => new SquareDailyTimingEntry(p.OrderId, p.Id, p.CreatedAt, Pounds(p.TotalMoney), false)).ToList();
            foreach (var order in orders)
            foreach (var tender in order.Tenders ?? [])
                if (tender.PaymentId != null && paymentGroups[tender.PaymentId].Take(2).ToArray() is [var payment] &&
                    payment.Status == "COMPLETED" && TrySquareInstant(payment.CreatedAt, out _) && !InWindow(payment.CreatedAt) &&
                    Pounds(tender.AmountMoney) != 0)
                    timing.Add(new(order.Id, payment.Id, payment.CreatedAt, Pounds(tender.AmountMoney), true));
            var capturedWithoutCheck = timing.Where(x => !x.CapturedOutsideWindow).Sum(x => x.Amount);
            var earlierOrLaterCheckTenders = timing.Where(x => x.CapturedOutsideWindow).Sum(x => x.Amount);
            var tips = tenders.Sum(t => Pounds(t.TipMoney ?? (t.PaymentId == null ? null : paymentGroups[t.PaymentId].FirstOrDefault()?.TipMoney)));
            var measures = new List<SquareDailyMeasure>
            {
                new("checks", "Completed checks", orders.Length, metrics.Checks, false),
                new("refund-order-records", "Separate Square amount-refund order records (not sales)", source.Sum(x => x.SeparateAmountRefundOrders), null, false),
                new("gross", "Item gross before discounts, ex VAT", itemPaid - itemTax + discounts, metrics.ItemPaid - metrics.ItemTax + metrics.Discounts),
                new("discounts", "Item discounts", discounts, metrics.Discounts),
                new("net-items", "Item net sales after discounts, ex VAT (before refunds)", itemPaid - itemTax, metrics.ItemPaid - metrics.ItemTax),
                new("item-tax", "Item VAT (excludes VAT on service charges)", itemTax, metrics.ItemTax),
                new("check-total", "Check totals including item VAT, excluding charges and tips", itemPaid, metrics.CheckPaid),
                new("tips", "Tips from settled checks", tips, metrics.Tips),
                new("service-charges", "Service charges (including their VAT)", charges.Sum(c => Pounds(c.TotalMoney ?? c.AppliedMoney)), metrics.Charges),
                new("tender-count", "Settled check tender count", tenders.Length, metrics.Tenders, false),
                new("tenders", "Settled check tenders before refunds (includes tips and charges)", tendered, metrics.TenderMoney),
                new("refund-count", "Completed refund count", refunds.Length, metrics.Refunds, false),
                new("refunds", "Completed refunds (shown as a positive deduction)", refunded, metrics.RefundMoney),
                new("net-tenders", "Net tenders after completed refunds", tendered - refunded, metrics.TenderMoney - metrics.RefundMoney),
                new("payments", "Square completed payments created in this window (separate clock)", capturedHere.Length, null, false),
                new("captured", "Square payments collected on payment clock, before refunds", capturedHere.Sum(x => Pounds(x.TotalMoney)), null),
                new("capture-no-check", "Captured in window, not linked to a check closed in this window", capturedWithoutCheck, null),
                new("check-other-window", "Closed-check tenders linked to payments outside this window", earlierOrLaterCheckTenders, null)
            };
            var methods = tenders.Select(t => new
            {
                Method = (t.PaymentId == null ? null : paymentGroups[t.PaymentId].FirstOrDefault()?.SourceType) ?? t.Type.Value,
                Amount = Pounds(t.AmountMoney)
            }).GroupBy(x => x.Method ?? "", StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Sum(y => y.Amount), StringComparer.Ordinal);
            foreach (var method in methods.Keys.Union(metrics.ByTender.Keys).Order(StringComparer.Ordinal))
                measures.Add(new("tender-" + method, "Settled tender: " + (method.Length == 0 ? "Unknown" : method),
                    methods.GetValueOrDefault(method), metrics.ByTender.GetValueOrDefault(method)));
            return new(measures, issues, rawCount, csvRefundIssues, timing.Take(500).ToArray(), timing.Count);
        }

        private sealed record CsvRefund(string TransactionId, string Check, string Method, string Currency, decimal Amount);
        private sealed class CsvTotals
        {
            public int Checks, Tenders, Refunds;
            public decimal ItemPaid, ItemTax, Discounts, CheckPaid, Tips, Charges, TenderMoney, RefundMoney;
            public Dictionary<string, decimal> ByTender { get; } = new(StringComparer.Ordinal);
            public List<CsvRefund> RefundRows { get; } = new();
        }

        private static CsvTotals ReadCsv(byte[] payload)
        {
            using var bytes = new MemoryStream(payload, writable: false);
            using var stream = new StreamReader(bytes);
            using var csv = new CsvReader(stream, CultureInfo.InvariantCulture);
            var totals = new CsvTotals();
            if (!csv.Read()) throw new InvalidDataException("Missing CSV header.");
            csv.ReadHeader();
            while (csv.Read())
            {
                switch (csv.GetField("TransactionTypeCode"))
                {
                    case var type when type == TransactionTypeCodes.SALES_ITEM || type == TransactionTypeCodes.MODIFIER_ITEM:
                        totals.ItemPaid += csv.GetField<decimal>("PricePaid");
                        totals.ItemTax += csv.GetField<decimal>("Tax");
                        break;
                    case var type when type == TransactionTypeCodes.DISC_ITEM:
                        totals.Discounts += csv.GetField<decimal>("Deduction");
                        break;
                    case var type when type == TransactionTypeCodes.TAB_CLOSE:
                        totals.Checks++;
                        totals.CheckPaid += csv.GetField<decimal>("PricePaid");
                        break;
                    case var type when type == TransactionTypeCodes.SERVICE_CHARGE:
                        if (csv.GetField("SalesItemPLU") == "TIP") totals.Tips += csv.GetField<decimal>("TenderAmount");
                        else totals.Charges += csv.GetField<decimal>("TenderAmount");
                        break;
                    case var type when type == TransactionTypeCodes.TENDER:
                        var amount = csv.GetField<decimal>("TenderAmount");
                        var method = csv.GetField("TenderTypeCode") ?? "";
                        if (method.EndsWith("_REFUND", StringComparison.Ordinal))
                        {
                            totals.Refunds++;
                            totals.RefundMoney -= amount;
                            totals.RefundRows.Add(new(csv.GetField("TransactionId"), csv.GetField("CheckCode"), method,
                                csv.GetField("Currency"), amount));
                        }
                        else
                        {
                            totals.Tenders++;
                            totals.TenderMoney += amount;
                            totals.ByTender[method] = totals.ByTender.GetValueOrDefault(method) + amount;
                        }
                        break;
                }
            }
            return totals;
        }

        private static decimal Pounds(Money money) => (money?.Amount ?? 0) / 100m;
    }
}
