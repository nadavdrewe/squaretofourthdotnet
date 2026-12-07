using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using CsvHelper;
using CsvHelper.Configuration;

namespace domain.pipeline.fourth.com.Services.Square
{
    public sealed record SquareDashboardPayment(string OrderId, long Pence, IReadOnlyList<string> PaymentLegIds = null);
    public sealed record SquareDashboardRefund(string OrderId, string PaymentId, long Pence);
    public sealed record SquareDashboardBasis(string LocationName, IReadOnlyList<SquareDashboardPayment> Payments,
        IReadOnlyList<SquareDashboardRefund> Refunds, int PaymentLegs);
    public sealed record SquareDashboardMismatch(string Event, string TransactionId, string Reason,
        decimal? ApiAmount, decimal? ReportAmount, string ApiPaymentId = null, string ReportPaymentId = null,
        IReadOnlyList<string> ApiPaymentLegIds = null);
    public sealed record SquareDashboardComparison(int PaymentEvents, int RefundEvents, int ApiPaymentLegs,
        decimal CollectedBeforeRefunds, decimal Refunded, int OutsideWindow, IReadOnlyList<string> Issues,
        IReadOnlyList<SquareDashboardMismatch> Mismatches = null, int MismatchCount = 0)
    {
        public bool Matched => Issues.Count == 0;
    }

    public static class SquareDashboardTransactions
    {
        public static SquareDashboardBasis Capture(IEnumerable<SquareLocationSalesDataset> source,
            string locationName, DateTime startUtc, DateTime endUtc)
        {
            var datasets = source.ToArray();
            if (datasets.Length != 1 || string.IsNullOrWhiteSpace(datasets[0].Location?.Id)) return null;
            var locationId = datasets[0].Location.Id;
            var completedPayments = datasets.SelectMany(x => x.paymentsForOrders ?? []).Where(x => x.Status == "COMPLETED").ToArray();
            if (completedPayments.Any(x => !SquareDailySalesAudit.TrySquareInstant(x.CreatedAt, out _))) return null;
            var payments = completedPayments.Where(x => SquareDailySalesAudit.TrySquareInstant(x.CreatedAt, out var at) &&
                at.UtcDateTime >= startUtc && at.UtcDateTime < endUtc).ToArray();
            var refunds = datasets.SelectMany(x => x.refundsForOrders ?? []).Where(x => x.Status == "COMPLETED").ToArray();
            if (string.IsNullOrWhiteSpace(locationName) || payments.Any(p => string.IsNullOrWhiteSpace(p.Id) ||
                string.IsNullOrWhiteSpace(p.OrderId) || p.LocationId != locationId || p.TotalMoney?.Currency != global::Square.Currency.Gbp ||
                p.TotalMoney?.Amount is null or < 0) ||
                payments.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != payments.Length ||
                refunds.Any(r => !SquareDailySalesAudit.TrySquareInstant(r.UpdatedAt, out var when) ||
                    when.UtcDateTime < startUtc || when.UtcDateTime >= endUtc ||
                    r.LocationId != locationId || string.IsNullOrWhiteSpace(r.Id) || string.IsNullOrWhiteSpace(r.OrderId) ||
                    string.IsNullOrWhiteSpace(r.PaymentId) || r.AmountMoney?.Currency != global::Square.Currency.Gbp ||
                    r.AmountMoney?.Amount is null or <= 0) ||
                refunds.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != refunds.Length ||
                refunds.Select(r => r.OrderId).Distinct(StringComparer.Ordinal).Count() != refunds.Length)
                return null;
            return new(locationName, payments.GroupBy(p => p.OrderId, StringComparer.Ordinal)
                .Select(g => new SquareDashboardPayment(g.Key, g.Sum(p => p.TotalMoney.Amount.Value), g.Select(p => p.Id).ToArray())).ToArray(),
                refunds.Select(r => new SquareDashboardRefund(r.OrderId, r.PaymentId, r.AmountMoney.Amount.Value)).ToArray(),
                payments.Length);
        }

        public static SquareDashboardComparison Compare(string export, SquareDashboardBasis basis, string timeZone,
            DateTime startUtc, DateTime endUtc)
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
            if (zone.Id is not ("Europe/London" or "GMT Standard Time") || startUtc >= endUtc)
                throw new InvalidDataException("This comparison requires a UK trading window.");
            var required = new[] { "Date", "Time", "Time Zone", "Total Collected", "Transaction ID", "Payment ID",
                "Event Type", "Location", "Transaction Status" };
            using var reader = new StringReader(export);
            using var csv = new CsvReader(reader, new CsvConfiguration(CultureInfo.InvariantCulture)
            {
                DetectDelimiter = true, DetectDelimiterValues = new[] { "\t", "," }, DetectColumnCountChanges = true,
                ExceptionMessagesContainRawData = false
            });
            if (!csv.Read()) throw new InvalidDataException("The export is empty.");
            csv.ReadHeader();
            var header = csv.HeaderRecord ?? [];
            if (required.Any(name => header.Count(x => x == name) != 1))
                throw new InvalidDataException("Use the Square Dashboard Transactions export.");
            var payments = basis.Payments.ToDictionary(x => x.OrderId, StringComparer.Ordinal);
            var refunds = basis.Refunds.ToDictionary(x => x.OrderId, StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var issues = new HashSet<string>(StringComparer.Ordinal);
            var mismatches = new List<SquareDashboardMismatch>();
            var mismatchCount = 0;
            void Flag(SquareDashboardMismatch mismatch)
            {
                mismatchCount++;
                if (mismatches.Count < 500) mismatches.Add(mismatch);
            }
            var paymentCount = 0;
            var refundCount = 0;
            var outside = 0;
            decimal collected = 0, refunded = 0;
            while (csv.Read())
            {
                string Read(string field) => csv.GetField(field);
                if (Read("Location") != basis.LocationName || Read("Transaction Status") != "Complete" ||
                    Read("Time Zone") is not ("London" or "Europe/London"))
                    throw new InvalidDataException($"Export record {csv.Parser.Row} is not a completed London transaction for the selected location.");
                if (!DateTime.TryParseExact(Read("Date") + " " + Read("Time"), "yyyy-MM-dd HH:mm:ss",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) ||
                    zone.IsAmbiguousTime(local) || zone.IsInvalidTime(local))
                    throw new InvalidDataException($"Export record {csv.Parser.Row} does not have an unambiguous UK timestamp.");
                var utc = TimeZoneInfo.ConvertTimeToUtc(local, zone);
                if (utc < startUtc || utc >= endUtc) { outside++; continue; }
                var id = Read("Transaction ID");
                var eventType = Read("Event Type");
                var reportPaymentId = Read("Payment ID");
                // Bound user-supplied diagnostic values; only IDs, not raw rows, are retained.
                if (id?.Length > 128 || reportPaymentId?.Length > 128 || eventType?.Length > 32)
                    throw new InvalidDataException("A report field exceeds the expected identifier length.");
                if (string.IsNullOrWhiteSpace(id) ||
                    !decimal.TryParse(Read("Total Collected"), NumberStyles.Currency,
                        CultureInfo.GetCultureInfo("en-GB"), out var amount) ||
                    !Read("Total Collected").Contains('£') || amount != decimal.Round(amount, 2))
                {
                    Flag(new("Report row", id, $"Missing transaction ID or invalid GBP amount (record {csv.Parser.Row}).", null, null));
                    continue;
                }
                if (!seen.Add(id))
                {
                    Flag(new("Report row", id, $"Duplicate transaction ID (record {csv.Parser.Row}).", null, amount));
                    continue;
                }
                switch (eventType)
                {
                    case "Payment":
                        paymentCount++;
                        collected += amount;
                        if (!payments.Remove(id, out var payment))
                            Flag(new("Payment", id, "Only in dashboard export", null, amount, ReportPaymentId: reportPaymentId));
                        else if (payment.Pence != amount * 100)
                            Flag(new("Payment", id, "Amount differs", payment.Pence / 100m, amount,
                                ReportPaymentId: reportPaymentId, ApiPaymentLegIds: payment.PaymentLegIds));
                        break;
                    case "Refund":
                        refundCount++;
                        refunded -= amount;
                        if (!refunds.Remove(id, out var refund))
                            Flag(new("Refund", id, "Only in dashboard export", null, amount, ReportPaymentId: reportPaymentId));
                        else if (refund.Pence != -amount * 100 || refund.PaymentId != reportPaymentId)
                            Flag(new("Refund", id, "Amount or original payment differs", -refund.Pence / 100m, amount,
                                refund.PaymentId, reportPaymentId));
                        break;
                    default:
                        Flag(new("Report row", id, $"Unsupported transaction type (record {csv.Parser.Row}).", null, amount,
                            ReportPaymentId: reportPaymentId));
                        break;
                }
            }
            if (paymentCount + refundCount == 0) issues.Add("No dashboard transactions found in this trading window.");
            foreach (var payment in payments.Values)
                Flag(new("Payment", payment.OrderId, "Only in Square API", payment.Pence / 100m, null, ApiPaymentLegIds: payment.PaymentLegIds));
            foreach (var refund in refunds.Values)
                Flag(new("Refund", refund.OrderId, "Only in Square API", -refund.Pence / 100m, null, refund.PaymentId));
            if (mismatchCount != 0) issues.Add("One or more transactions did not match exactly.");
            return new(paymentCount, refundCount, basis.PaymentLegs, collected, refunded, outside, issues.ToArray(), mismatches, mismatchCount);
        }
    }
}
