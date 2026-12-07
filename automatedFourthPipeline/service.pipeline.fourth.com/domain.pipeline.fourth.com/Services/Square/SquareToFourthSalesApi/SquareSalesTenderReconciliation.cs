using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using com.fourth.pipeline.pos;
using com.fourth.pipeline.pos.Model;
using CsvHelper;
using Square;

namespace domain.pipeline.fourth.com.Services.Square
{
    public sealed record SquareTenderIssue(string OrderId, string Code, string PaymentId = null,
        decimal? ExpectedAmount = null, decimal? ActualAmount = null);
    public sealed record SquareTenderReport(int CompletedOrders, int LinkedPayments, int LegacyTenders, int RefundTenders, int IssueCount,
        IReadOnlyList<SquareTenderIssue> Sample)
    {
        public bool Passed => IssueCount == 0;
    }

    public static class SquareSalesTenderReconciliation
    {
        private sealed record TenderValue(decimal Amount, string Currency, string Type);

        public static SquareTenderReport CheckCsv(IEnumerable<SquareLocationSalesDataset> datasets, byte[] payload)
        {
            using var stream = new MemoryStream(payload, writable: false);
            using var reader = new StreamReader(stream);
            using var csv = new CsvReader(reader, CultureInfo.InvariantCulture);
            var tenders = new List<TransactionDatasetRow>();
            if (!csv.Read()) throw new InvalidOperationException("Generated sales CSV has no header.");
            csv.ReadHeader();
            // Read just the required columns from the actual bytes offered to Fourth.
            foreach (var field in new[] { "TransactionTypeCode", "CheckCode", "TenderAmount", "Currency", "TenderTypeCode" })
                if (csv.HeaderRecord.Count(x => string.Equals(x, field, StringComparison.Ordinal)) != 1)
                    throw new InvalidOperationException("Generated sales CSV has a missing or duplicate tender reconciliation column.");
            while (csv.Read())
                if (csv.GetField("TransactionTypeCode") == TransactionTypeCodes.TENDER)
                    tenders.Add(new TransactionDatasetRow
                    {
                        TransactionTypeCode = TransactionTypeCodes.TENDER, CheckCode = csv.GetField("CheckCode"),
                        TenderAmount = csv.GetField<decimal>("TenderAmount"), Currency = csv.GetField("Currency"),
                        TenderTypeCode = csv.GetField("TenderTypeCode")
                    });
            return Check(datasets, tenders);
        }

        public static SquareTenderReport Check(IEnumerable<SquareLocationSalesDataset> datasets, IEnumerable<TransactionDatasetRow> output)
        {
            var issues = new List<SquareTenderIssue>();
            var errors = 0;
            void Flag(string order, string code, string paymentId = null, decimal? expected = null, decimal? actual = null)
            {
                errors++;
                if (issues.Count < 50) issues.Add(new SquareTenderIssue(order, code, paymentId, expected, actual));
            }

            var tenderRows = output.Where(x => x.TransactionTypeCode == TransactionTypeCodes.TENDER).ToArray();
            bool Refund(TransactionDatasetRow row) => row.TenderTypeCode?.EndsWith("_REFUND", StringComparison.Ordinal) ?? false;
            foreach (var row in tenderRows.Where(x => Refund(x) && x.TenderAmount >= 0))
                Flag(row.CheckCode, "NonNegativeRefundTender");
            var rows = tenderRows.Where(x => !Refund(x)).ToLookup(x => x.CheckCode, StringComparer.Ordinal);
            var seenOrders = new HashSet<string>(StringComparer.Ordinal);
            var seenPayments = new HashSet<string>(StringComparer.Ordinal);
            var orders = 0;
            var linked = 0;
            var legacy = 0;
            foreach (var dataset in datasets)
            {
                var sourcePayments = (dataset.paymentsForOrders ?? Array.Empty<Payment>()).ToArray();
                var payments = sourcePayments.ToLookup(x => x.Id, StringComparer.Ordinal);
                var completedByOrder = sourcePayments.Where(x => x.Status == "COMPLETED")
                    .ToLookup(x => x.OrderId, StringComparer.Ordinal);
                foreach (var order in (dataset.orders ?? Array.Empty<Order>()).Where(x => x.State == OrderState.Completed))
                {
                    orders++;
                    if (string.IsNullOrWhiteSpace(order.Id) || !seenOrders.Add(order.Id))
                    {
                        Flag(null, "MissingOrDuplicateOrder");
                        continue;
                    }
                    if (order.LocationId != dataset.Location?.Id) Flag(order.Id, "OrderLocationMismatch");
                    var expected = new List<TenderValue>();
                    var tenders = order.Tenders ?? Array.Empty<Tender>();
                    if (!tenders.Any() && order.TotalMoney?.Amount != 0)
                        Flag(order.Id, "MissingTender");
                    var tenderIds = new HashSet<string>(StringComparer.Ordinal);
                    var orderPaymentIds = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var tender in tenders)
                    {
                        if (string.IsNullOrWhiteSpace(tender.Id) || !tenderIds.Add(tender.Id))
                            Flag(order.Id, "MissingOrDuplicateTender");
                        var data = tender.AmountMoney;
                        var method = tender.Type.Value;
                        if (!string.IsNullOrWhiteSpace(tender.PaymentId))
                        {
                            linked++;
                            orderPaymentIds.Add(tender.PaymentId);
                            if (!seenPayments.Add(tender.PaymentId)) Flag(order.Id, "DuplicatePaymentLink", tender.PaymentId);
                            var matches = payments[tender.PaymentId].Take(2).ToArray();
                            if (matches.Length != 1)
                                Flag(order.Id, "MissingOrAmbiguousPayment", tender.PaymentId);
                            else
                            {
                                var payment = matches[0];
                                if (payment.Status != "COMPLETED") Flag(order.Id, "PaymentNotCompleted", tender.PaymentId);
                                if (payment.OrderId != order.Id || payment.LocationId != dataset.Location?.Id)
                                    Flag(order.Id, "PaymentScopeMismatch", tender.PaymentId);
                                if (payment.TotalMoney?.Amount == null || data?.Amount != payment.TotalMoney.Amount ||
                                    data?.Currency?.ToString() != payment.TotalMoney.Currency?.ToString())
                                    Flag(order.Id, "PaymentTotalMismatch", tender.PaymentId, payment.TotalMoney?.Amount / 100m, data?.Amount / 100m);
                                if (tender.TipMoney?.Amount is long tip && tip != (payment.TipMoney?.Amount ?? 0))
                                    Flag(order.Id, "PaymentTipMismatch", tender.PaymentId, (payment.TipMoney?.Amount ?? 0) / 100m, tip / 100m);
                                method = payment.SourceType ?? method;
                            }
                        }
                        else legacy++;

                        if (!string.IsNullOrWhiteSpace(tender.LocationId) && tender.LocationId != dataset.Location?.Id)
                            Flag(order.Id, "TenderLocationMismatch");
                        if (data?.Amount is not long amount || amount < 0 || data.Currency == null || string.IsNullOrWhiteSpace(method))
                            Flag(order.Id, "TenderMoneyIncomplete");
                        else
                            expected.Add(new TenderValue(amount / 100M, data.Currency.ToString(), method));
                    }

                    // Check both directions. Matching the CSV to the listed tenders is not
                    // sufficient if Square Payments shows an additional completed charge.
                    // Do not infer a legacy tender link from amount, method or timestamps.
                    foreach (var payment in completedByOrder[order.Id])
                        if ((string.IsNullOrWhiteSpace(payment.Id) || !orderPaymentIds.Contains(payment.Id)) &&
                            !(completedByOrder[order.Id].Take(2).Count() == 1 &&
                              payments[payment.Id].Take(2).Count() == 1 &&
                              SquareZeroValuePayment.IsTenderlessFreeCheck(payment, order, dataset.Location?.Id)))
                            Flag(order.Id, "UnlinkedCompletedPayment");

                    var actual = rows[order.Id].Select(x => new TenderValue(x.TenderAmount, x.Currency, x.TenderTypeCode)).ToArray();
                    if (!Bag(expected).SequenceEqual(Bag(actual)))
                        Flag(order.Id, "CsvTenderMismatch", orderPaymentIds.Count == 1 ? orderPaymentIds.Single() : null,
                            expected.Sum(x => x.Amount), actual.Sum(x => x.Amount));
                }
            }
            foreach (var unmatched in rows.Where(x => !seenOrders.Contains(x.Key))) Flag(unmatched.Key, "UnexpectedCsvTender");
            return new SquareTenderReport(orders, linked, legacy, tenderRows.Count(Refund), errors, issues);
        }

        private static IEnumerable<TenderValue> Bag(IEnumerable<TenderValue> values) => values
            .OrderBy(x => x.Currency, StringComparer.Ordinal).ThenBy(x => x.Type, StringComparer.Ordinal).ThenBy(x => x.Amount);
    }
}
