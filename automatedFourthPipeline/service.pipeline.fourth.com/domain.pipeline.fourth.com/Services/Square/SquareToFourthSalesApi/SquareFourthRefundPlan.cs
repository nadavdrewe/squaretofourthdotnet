using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Square;

namespace domain.pipeline.fourth.com.Services.Square
{
    // Trusted evidence from a scoped inventory read or an explicitly reviewed POS return,
    // not a timestamp match or an inference from a missing adjustment.
    public sealed record SquareRefundStockMovement(string AdjustmentId, string RefundId, string LocationId,
        string VariationId, string FromState, string ToState, decimal Quantity, string CreatedAt = null,
        string Reason = null, string SourceRefundId = null);
    public sealed record SquareRefundSkipRestockEvidence(string RefundId, string LocationId, string OriginalLineUid);
    public sealed record SquareFourthRefundLine(string OriginalLineUid, string TransactionTypeCode, decimal Quantity,
        long PaidPence, long? TaxPence);
    public sealed record SquareFourthRefundPreview(string RefundId, string OriginalOrderId, DateOnly OriginalTradingDate,
        DateOnly RefundTradingDate, DateTimeOffset IssuedAt, DateTimeOffset UpdatedAt, bool UpdatedOnLaterTradingDay,
        long RefundedPence, IReadOnlyList<SquareFourthRefundLine> Lines);

    /// <summary>
    /// Converts verified Square refund evidence into signed Fourth void lines for review.
    /// Does not assign a tender, guess VAT, mutate the original sale or authorize dispatch.
    /// </summary>
    public static class SquareFourthRefundPlan
    {
        // Square Retail does not supply a Skip Restock flag. A positive, settled return
        // adjustment is required; a missing adjustment or an unchanged count proves nothing.
        internal static IReadOnlyList<SquareRefundSkipRestockEvidence> ConfirmStock(
            PaymentRefund refund, Order original, Order returned, DateTimeOffset checkedAt,
            IReadOnlyList<SquareRefundStockMovement> first, IReadOnlyList<SquareRefundStockMovement> second)
        {
            var items = returned.Returns.SelectMany(r => r.ReturnLineItems ?? []).ToArray();
            Require(first is { Count: > 0 } && second != null && second.All(m => m != null) &&
                first.All(m => m != null && !string.IsNullOrWhiteSpace(m.AdjustmentId) &&
                    m.RefundId == refund.Id && m.LocationId == refund.LocationId &&
                    (m.Reason == null || m.Reason == "RETURNED" && m.ToState == "IN_STOCK") &&
                    items.Count(i => i.CatalogObjectId == m.VariationId) == 1) &&
                first.Select(m => m.AdjustmentId).Distinct(StringComparer.Ordinal).Count() == first.Count &&
                first.OrderBy(m => m.AdjustmentId, StringComparer.Ordinal).SequenceEqual(
                    second.OrderBy(m => m.AdjustmentId, StringComparer.Ordinal)),
                "Inventory evidence is missing, duplicated, out of scope or changed between reads.");

            var skips = new List<SquareRefundSkipRestockEvidence>();
            foreach (var item in items)
            {
                var id = item.CatalogObjectId;
                var quantity = Quantity(item.Quantity);
                var moves = first.Where(m => m.VariationId == id).ToArray();
                Require(!string.IsNullOrWhiteSpace(id) && (original.LineItems ?? []).Count(l => l.CatalogObjectId == id) == 1 &&
                    moves.Length is 1 or 2 && moves.All(m => m.Quantity == quantity),
                    "Inventory quantity or variation is ambiguous.");
                var returnedUnits = moves.Where(m => m.FromState == "SOLD" && m.ToState == "RETURNED_BY_CUSTOMER").ToArray();
                var stockIn = moves.Where(m => m.ToState == "IN_STOCK").ToArray();
                if (stockIn.Length == 1)
                {
                    Require(moves.Length == 1 || returnedUnits.Length == 1 && stockIn[0].FromState == "RETURNED_BY_CUSTOMER",
                        "Stock-in conflicts with another adjustment.");
                    continue; // Build also validates the positive stock-in and the original line.
                }
                var settledBefore = checkedAt.AddMinutes(-30);
                Require(moves.Length == 1 && returnedUnits.Length == 1 &&
                    Instant(refund.UpdatedAt) <= settledBefore &&
                    SquareDailySalesAudit.TrySquareInstant(returnedUnits[0].CreatedAt, out var received) &&
                    received >= Instant(refund.CreatedAt).AddDays(-1) && received <= settledBefore,
                    "A unique settled customer return is required to infer no restock.");
                skips.Add(new(refund.Id, refund.LocationId, item.SourceLineItemUid));
            }
            return skips;
        }

        public static SquareFourthRefundPreview Build(string locationId, SquareSalesTradingClock clock, PaymentRefund refund,
            Payment payment, Order original, Order returned, IReadOnlyList<SquareRefundStockMovement> movements,
            IReadOnlyList<SquareRefundSkipRestockEvidence> skipRestock)
        {
            Require(!string.IsNullOrWhiteSpace(locationId) && clock != null && movements != null && skipRestock != null,
                "Missing refund evidence scope.");
            Require(refund?.Status == "COMPLETED" && refund.Unlinked != true && !string.IsNullOrWhiteSpace(refund.Id) &&
                refund.LocationId == locationId && payment?.LocationId == locationId && original?.LocationId == locationId &&
                returned?.LocationId == locationId && !string.IsNullOrWhiteSpace(payment.Id) &&
                refund.PaymentId == payment.Id && payment.Status == "COMPLETED" &&
                !string.IsNullOrWhiteSpace(original.Id) && original.Id == payment.OrderId &&
                !string.IsNullOrWhiteSpace(returned.Id) && returned.Id == refund.OrderId && returned.Id != original.Id &&
                original.State == OrderState.Completed && returned.State == OrderState.Completed,
                "Refund and original paid check are not verified at the same location.");
            var refundPence = ReadMoney(refund.AmountMoney);
            Require(refundPence > 0 && refundPence <= ReadMoney(payment.TotalMoney), "Refund amount exceeds the linked payment.");
            var issued = Instant(refund.CreatedAt);
            var updated = Instant(refund.UpdatedAt);
            var closed = Instant(original.ClosedAt);
            Require(closed <= issued && issued <= updated, "Invalid refund event timing.");
            var day = clock.TradingDate(issued);

            var sale = (original.LineItems ?? []).ToArray();
            Require(sale.Length > 0 && sale.All(line => !string.IsNullOrWhiteSpace(line.Uid)) &&
                sale.Select(line => line.Uid).Distinct(StringComparer.Ordinal).Count() == sale.Length,
                "Original check items are missing or ambiguous.");
            var source = sale.ToDictionary(line => line.Uid, StringComparer.Ordinal);
            var returns = (returned.Returns ?? []).ToArray();
            Require(returns.Length == 1 && returns[0].SourceOrderId == original.Id &&
                !(returned.LineItems?.Any() ?? false) && !(returns[0].ReturnServiceCharges?.Any() ?? false) &&
                !(returns[0].ReturnTips?.Any() ?? false), "Return is unlinked, an exchange, or contains non-item money.");
            var items = (returns[0].ReturnLineItems ?? []).ToArray();
            Require(items.Length > 0, "Refund has no identifiable return lines.");

            var result = items is [{ ItemType.Value: "CUSTOM_AMOUNT" }]
                ? AmountOnly()
                : Itemised();
            Require(result.Sum(line => line.PaidPence) == -refundPence, "Refund lines do not match the Square refund.");
            return new(refund.Id, original.Id, clock.TradingDate(closed), day, issued, updated,
                clock.TradingDate(updated) > day, refundPence, result);

            SquareFourthRefundLine[] AmountOnly()
            {
                var custom = items[0];
                Require(string.IsNullOrEmpty(custom.SourceLineItemUid) && string.IsNullOrEmpty(custom.CatalogObjectId) &&
                    ReadMoney(custom.TotalMoney) == refundPence && skipRestock.Count == 0 &&
                    !movements.Any(m => m.RefundId == refund.Id),
                    "Custom amount has contradictory refund or stock evidence.");
                // This simple paid-check profile must prove every penny is item money. Do
                // not spread tips, service charges or unresolved modifiers back across items.
                Require(!(original.ServiceCharges?.Any() ?? false) && sale.All(SupportedSaleItem),
                    "Amount-only allocation has unsupported check components.");
                var tenders = (original.Tenders ?? []).ToArray();
                Require(tenders.Length == 1 && tenders[0].PaymentId == payment.Id &&
                    ReadMoney(tenders[0].AmountMoney) == ReadMoney(payment.TotalMoney),
                    "Amount-only allocation requires the original linked tender.");
                var weights = sale.Select(x => ReadMoney(x.TotalMoney)).ToArray();
                var total = weights.Sum();
                Require(total == ReadMoney(original.TotalMoney) && total == ReadMoney(payment.TotalMoney),
                    "Amount-only allocation requires a fully attributed, single paid item check.");
                var allocations = weights.Select(w =>
                {
                    var share = BigInteger.DivRem((BigInteger)refundPence * w, total, out var remainder);
                    return (Pence: (long)share, remainder);
                }).ToArray();
                var amounts = allocations.Select(s => s.Pence).ToArray();
                var order = Enumerable.Range(0, sale.Length).OrderByDescending(i => allocations[i].remainder)
                    .ThenBy(i => sale[i].Uid, StringComparer.Ordinal);
                foreach (var i in order.Take(checked((int)(refundPence - amounts.Sum())))) amounts[i]++;
                Require(amounts.Zip(weights).All(pair => pair.Second == 0 ? pair.First == 0 :
                    pair.First > 0 && pair.First <= pair.Second), "Refund cannot allocate a negative penny to every paid item.");
                // Reverse the VAT actually included in each paid line. Round the aggregate
                // once, then allocate residual pennies deterministically across taxable lines.
                var shares = sale.Select((line, i) =>
                {
                    var tax = ReadMoney(line.TotalTaxMoney);
                    Require(tax <= weights[i], "Original VAT exceeds the paid amount.");
                    return weights[i] == 0 ? 0m : (decimal)tax * amounts[i] / weights[i];
                }).ToArray();
                var taxes = shares.Select(x => (long)decimal.Floor(x)).ToArray();
                var pennies = (int)(decimal.Round(shares.Sum(), 0, MidpointRounding.AwayFromZero) - taxes.Sum());
                foreach (var i in Enumerable.Range(0, sale.Length).OrderByDescending(i => shares[i] - taxes[i])
                    .ThenBy(i => sale[i].Uid, StringComparer.Ordinal).Take(pennies)) taxes[i]++;
                return Enumerable.Range(0, sale.Length).Where(i => amounts[i] > 0)
                    .Select(i => new SquareFourthRefundLine(sale[i].Uid, "VOID_ERROR", 0, -amounts[i], -taxes[i])).ToArray();
            }

            SquareFourthRefundLine[] Itemised()
            {
                Require(items.All(x => x.ItemType?.Value == "ITEM" && !string.IsNullOrWhiteSpace(x.SourceLineItemUid)) &&
                    items.Select(x => x.SourceLineItemUid).Distinct(StringComparer.Ordinal).Count() == items.Length,
                    "Return lines do not identify unique original items.");
                var stockIn = movements.Where(m => m.RefundId == refund.Id && m.ToState == "IN_STOCK").ToArray();
                Require(stockIn.All(m => m.LocationId == locationId && !string.IsNullOrWhiteSpace(m.AdjustmentId)) &&
                    stockIn.Select(m => m.AdjustmentId).Distinct(StringComparer.Ordinal).Count() == stockIn.Length,
                    "Stock adjustments are duplicate or belong to another location.");
                var matchedAdjustmentIds = new HashSet<string>(StringComparer.Ordinal);
                var explicitSkip = skipRestock.Where(x => x.RefundId == refund.Id).ToArray();
                Require(explicitSkip.Length == skipRestock.Count && explicitSkip.All(x => x.LocationId == locationId &&
                    items.Any(i => i.SourceLineItemUid == x.OriginalLineUid)) &&
                    explicitSkip.Select(x => x.OriginalLineUid).Distinct(StringComparer.Ordinal).Count() == explicitSkip.Length,
                    "Skip-restock evidence is duplicate or belongs to a different return.");
                var lines = new List<SquareFourthRefundLine>(items.Length);
                foreach (var item in items)
                {
                    Require(source.TryGetValue(item.SourceLineItemUid, out var originalLine) && SupportedSaleItem(originalLine)
                        && originalLine.CatalogObjectId == item.CatalogObjectId && !(item.ReturnModifiers?.Any() ?? false),
                        "Returned item is missing, unsupported or different from the original item.");
                    var qty = Quantity(item.Quantity);
                    Require(qty <= Quantity(originalLine.Quantity), "Return quantity exceeds sale quantity.");
                    var total = ReadMoney(item.TotalMoney);
                    var tax = ReadMoney(item.TotalTaxMoney);
                    Require(total > 0 && total <= ReadMoney(originalLine.TotalMoney) && tax <= total &&
                        tax <= ReadMoney(originalLine.TotalTaxMoney) &&
                        (item.TotalServiceChargeMoney == null || ReadMoney(item.TotalServiceChargeMoney) == 0),
                        "Returned item money does not reconcile to the original item.");
                    var linked = stockIn.Where(m => m.VariationId == item.CatalogObjectId).ToArray();
                    var skip = explicitSkip.Any(x => x.OriginalLineUid == item.SourceLineItemUid);
                    var restock = !skip && !string.IsNullOrWhiteSpace(item.CatalogObjectId) &&
                        sale.Count(x => x.CatalogObjectId == item.CatalogObjectId) == 1 &&
                        linked is [{ FromState: "SOLD" or "RETURNED_BY_CUSTOMER" }] &&
                        linked[0].LocationId == locationId && linked[0].Quantity == qty &&
                        !string.IsNullOrWhiteSpace(linked[0].AdjustmentId) && matchedAdjustmentIds.Add(linked[0].AdjustmentId);
                    Require(restock || (skip && linked.Length == 0), "Stock disposition is unproved or conflicting.");
                    lines.Add(new(item.SourceLineItemUid, restock ? "VOID_ITEM" : "VOID_ERROR", restock ? -qty : 0, -total, -tax));
                }
                Require(stockIn.Length == matchedAdjustmentIds.Count, "An in-stock movement could not be attributed.");
                return lines.ToArray();
            }
        }

        private static bool SupportedSaleItem(OrderLineItem line) =>
            (line.ItemType == null || line.ItemType.Value == "ITEM") && !(line.Modifiers?.Any() ?? false);

        private static long ReadMoney(Money value) =>
            value?.Currency == Currency.Gbp && value.Amount is >= 0
                ? value.Amount.Value : throw new InvalidOperationException("Missing or invalid GBP money in refund evidence.");

        private static decimal Quantity(string value) =>
            decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var quantity) && quantity > 0
                ? quantity : throw new InvalidOperationException("Missing or invalid refund item quantity.");

        private static DateTimeOffset Instant(string value) =>
            value != null && (value.EndsWith('Z') || (value.Length > 6 && value[^6] is '+' or '-' && value[^3] == ':')) &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed : throw new InvalidOperationException("Square timestamp requires an explicit offset.");

        private static void Require(bool condition, string reason)
        {
            if (!condition) throw new InvalidOperationException(reason);
        }
    }
}
