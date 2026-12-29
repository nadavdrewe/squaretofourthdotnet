using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using com.fourth.pipeline.pos;
using CsvHelper;
using Square;

namespace domain.pipeline.fourth.com.Services.Square
{
    public sealed record SquareSalesDetailIssue(string OrderId, string Code, string LineId = null, string Explanation = null);
    public sealed record SquareSalesDetailReport(int CheckedOrders, int IssueCount, IReadOnlyList<SquareSalesDetailIssue> Sample)
    {
        public bool Passed => IssueCount == 0;
    }

    public static class SquareSalesDetailReconciliation
    {
        private sealed record Row(string Type, string Order, string Line, string Description, string Currency, string Qty,
            decimal List, decimal Paid, decimal Tax, decimal Discount, decimal Amount, string Plu,
            string DiscountCode, string DiscountDescription);
        private sealed record Charge(string SourceId, string Plu, string Currency, decimal Amount);

        public static SquareSalesDetailReport CheckCsv(IEnumerable<SquareLocationSalesDataset> datasets, byte[] payload)
        {
            using var stream = new MemoryStream(payload, writable: false);
            using var reader = new StreamReader(stream);
            using var csv = new CsvReader(reader, CultureInfo.InvariantCulture);
            if (!csv.Read()) throw new InvalidOperationException("Generated sales CSV has no header.");
            csv.ReadHeader();
            foreach (var field in new[] { "TransactionTypeCode", "CheckCode", "SalesItemGUID", "SalesItemDesc", "Currency",
                         "Qty", "ListPrice", "PricePaid", "Tax", "Deduction", "TenderAmount", "SalesItemPLU" })
                if (csv.HeaderRecord.Count(x => x == field) != 1)
                    throw new InvalidOperationException("Generated sales CSV has a missing or duplicate financial reconciliation column.");
            var hasDiscountIdentity = csv.HeaderRecord.Count(x => x == "DeductionCode") == 1 &&
                csv.HeaderRecord.Count(x => x == "DeductionDesc") == 1;

            var rows = new List<Row>();
            while (csv.Read())
            {
                var type = csv.GetField("TransactionTypeCode");
                if (type != TransactionTypeCodes.TENDER)
                    rows.Add(new Row(type, csv.GetField("CheckCode"), csv.GetField("SalesItemGUID"), csv.GetField("SalesItemDesc"),
                        csv.GetField("Currency"), csv.GetField("Qty"), csv.GetField<decimal>("ListPrice"),
                        csv.GetField<decimal>("PricePaid"), csv.GetField<decimal>("Tax"), csv.GetField<decimal>("Deduction"),
                        csv.GetField<decimal>("TenderAmount"), csv.GetField("SalesItemPLU"),
                        hasDiscountIdentity ? csv.GetField("DeductionCode") : null,
                        hasDiscountIdentity ? csv.GetField("DeductionDesc") : null));
            }

            var issues = new List<SquareSalesDetailIssue>();
            var count = 0;
            void Flag(string order, string code, string lineId = null, string explanation = null)
            {
                count++;
                if (issues.Count < 50) issues.Add(new(order, code, lineId, explanation));
            }
            foreach (var row in rows.Where(r => SquarePosCsvStructure.NeedsCode(r.Type) && string.IsNullOrWhiteSpace(r.Plu)))
                Flag(row.Order, SquarePosCsvStructure.MissingProductCode, row.Line,
                    $"Missing Fourth product code on {row.Type}: {SquarePosCsvStructure.ProductLabel(row.Description)}");
            var byOrder = rows.ToLookup(x => x.Order, StringComparer.Ordinal);
            var checkedOrders = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dataset in datasets)
            {
                var payments = (dataset.paymentsForOrders ?? Array.Empty<Payment>())
                    .Where(x => !string.IsNullOrWhiteSpace(x.Id)).ToLookup(x => x.Id, StringComparer.Ordinal);
                foreach (var order in (dataset.orders ?? Array.Empty<Order>()).Where(x => x.State == OrderState.Completed))
                {
                    if (string.IsNullOrWhiteSpace(order.Id) || !checkedOrders.Add(order.Id))
                    {
                        Flag(null, "MissingOrDuplicateOrder");
                        continue;
                    }
                    var check = byOrder[order.Id].ToLookup(x => x.Type, StringComparer.Ordinal);
                    if (check.Any(x => x.Key != TransactionTypeCodes.SALES_ITEM && x.Key != TransactionTypeCodes.SERVICE_CHARGE &&
                        x.Key != TransactionTypeCodes.MODIFIER_ITEM && x.Key != TransactionTypeCodes.DISC_ITEM &&
                        x.Key != TransactionTypeCodes.TAB_OPEN && x.Key != TransactionTypeCodes.TAB_CLOSE))
                        Flag(order.Id, "UnverifiedCsvRowType");
                    var itemRows = check[TransactionTypeCodes.SALES_ITEM].ToLookup(x => x.Line, StringComparer.Ordinal);
                    var modifierRows = check[TransactionTypeCodes.MODIFIER_ITEM].ToLookup(x => x.Line, StringComparer.Ordinal);
                    var discountRows = check[TransactionTypeCodes.DISC_ITEM].ToLookup(x => x.Line, StringComparer.Ordinal);
                    var discountDefinitions = (order.Discounts ?? []).ToLookup(x => x.Uid, StringComparer.Ordinal);
                    var lineIds = new HashSet<string>(StringComparer.Ordinal);
                    var lines = order.LineItems ?? Array.Empty<OrderLineItem>();
                    var itemPaid = lines.Sum(x => Pounds(x.TotalMoney));
                    var itemTax = lines.Sum(x => Pounds(x.TotalTaxMoney));
                    var charges = order.ServiceCharges ?? Array.Empty<OrderServiceCharge>();
                    // Square includes apportioned charges in line totals. Emitting those totals
                    // unchanged and emitting the charge separately would count it twice.
                    if (lines.Any(x => (x.TotalServiceChargeMoney?.Amount ?? 0) != 0 ||
                            (x.AppliedServiceCharges?.Any() ?? false)) ||
                        charges.Any(x => x.TreatmentType?.Value == "APPORTIONED_TREATMENT" ||
                            x.CalculationPhase?.Value is "APPORTIONED_AMOUNT_PHASE" or "APPORTIONED_PERCENTAGE_PHASE"))
                        Flag(order.Id, "ApportionedServiceChargeUnverified");
                    foreach (var line in lines)
                    {
                        if (string.IsNullOrWhiteSpace(line.Uid) || !lineIds.Add(line.Uid))
                        {
                            Flag(order.Id, "MissingOrDuplicateLineId", line.Uid);
                            continue;
                        }
                        var modifierAmounts = SquareSalesModifierAmounts.Project(line, order.Taxes);
                        var item = itemRows[line.Uid].Take(2).ToArray();
                        if (item.Length != 1 || line.BasePriceMoney?.Amount == null || line.TotalMoney?.Amount == null ||
                            !SameQuantity(item[0].Qty, line.Quantity) || string.IsNullOrEmpty(item[0].Currency) ||
                            item[0].Currency != CurrencyOf(line.BasePriceMoney) ||
                            item[0].List != Pounds(line.BasePriceMoney) ||
                            item[0].Paid != Pounds(line.TotalMoney) - (modifierAmounts.Verified ? modifierAmounts.Paid : 0) ||
                            item[0].Tax != Pounds(line.TotalTaxMoney) - (modifierAmounts.Verified ? modifierAmounts.Modifiers.Sum(x => x.Tax) : 0) || item[0].Discount !=
                                (modifierAmounts.FullComp ? modifierAmounts.ParentDiscount : Pounds(line.TotalDiscountMoney)))
                            Flag(order.Id, "CsvSalesItemMismatch", line.Uid);

                        var expectedDiscounts = (line.AppliedDiscounts ?? Array.Empty<OrderLineItemAppliedDiscount>())
                            .Select(x => (CurrencyOf(x.AppliedMoney), Pounds(x.AppliedMoney)));
                        var actualDiscounts = discountRows[line.Uid].Select(x => (x.Currency, x.Discount));
                        if (modifierAmounts.FullComp)
                        {
                            var applied = line.AppliedDiscounts.Single(); // A verified comp has precisely one nonempty reference.
                            var definitions = discountDefinitions[applied.DiscountUid].Take(2).ToArray();
                            if (!hasDiscountIdentity || definitions.Length != 1 || string.IsNullOrWhiteSpace(definitions[0].Name) ||
                                discountRows[line.Uid].Any(x => x.DiscountCode != (definitions[0].CatalogObjectId ?? "") ||
                                    x.DiscountDescription != definitions[0].Name))
                                Flag(order.Id, "CsvCompDiscountIdentityMismatch", line.Uid,
                                    "The CSV deduction code or name does not match the linked Square discount definition.");
                            var parentPlu = item.Length == 1 ? item[0].Plu : null;
                            var expectedParts = modifierAmounts.Modifiers.Where(x => x.Discount > 0)
                                .Select(x => (x.Plu, x.Currency, x.Discount, Description: x.Source.Name)).ToList();
                            if (modifierAmounts.ParentDiscount > 0)
                                expectedParts.Add((parentPlu, CurrencyOf(line.TotalDiscountMoney), modifierAmounts.ParentDiscount, item.Length == 1 ? item[0].Description : null));
                            var actualParts = discountRows[line.Uid].Where(x => SameQuantity(x.Qty, "1"))
                                .Select(x => (x.Plu, x.Currency, x.Discount, x.Description));
                            if (expectedParts.Any(x => string.IsNullOrWhiteSpace(x.Plu) || string.IsNullOrWhiteSpace(x.Description)) ||
                                discountRows[line.Uid].Any(x => !SameQuantity(x.Qty, "1")) ||
                                (modifierAmounts.ParentDiscount > 0 && modifierAmounts.Modifiers.Any(x => x.Plu == parentPlu)) ||
                                !expectedParts.Order().SequenceEqual(actualParts.Order()))
                                Flag(order.Id, "CsvCompDiscountAttributionMismatch", line.Uid);
                        }
                        else if (!expectedDiscounts.Order().SequenceEqual(actualDiscounts.Order()))
                            Flag(order.Id, "CsvDiscountMismatch", line.Uid);

                        var csvModifiers = modifierRows[line.Uid].ToArray();
                        if (!modifierAmounts.Verified)
                            Flag(order.Id, "ChargedModifierAllocationUnverified", line.Uid, modifierAmounts.HoldReason);
                        else
                        {
                            if (modifierAmounts.Modifiers.Any(x => string.IsNullOrWhiteSpace(x.Plu)))
                                Flag(order.Id, "ModifierPluUnverified", line.Uid);
                            var expectedModifiers = modifierAmounts.Modifiers.Select(x =>
                                (x.Source.Name ?? "", x.Plu, x.Currency, x.UnitPrice, x.Paid, x.Tax, Quantity: (decimal?)x.Quantity));
                            var actualModifiers = csvModifiers.Select(x =>
                                (x.Description, x.Plu, x.Currency, x.List, x.Paid, x.Tax, Quantity: ParseQuantity(x.Qty)));
                            if (!expectedModifiers.Order().SequenceEqual(actualModifiers.Order()) ||
                                csvModifiers.Any(x => x.Discount != 0))
                                Flag(order.Id, "CsvModifierMismatch", line.Uid);
                        }
                    }
                    if (itemRows.Concat(modifierRows).Concat(discountRows).Any(x => !lineIds.Contains(x.Key)))
                        Flag(order.Id, "UnexpectedCsvLine");

                    var chargeValues = new List<Charge>();
                    foreach (var charge in charges)
                    {
                        var money = charge.TotalMoney ?? charge.AppliedMoney;
                        if (money?.Amount is not long value || value < 0 ||
                            (value > 0 && (string.IsNullOrEmpty(charge.Uid) || money.Currency == null)))
                            Flag(order.Id, "UnverifiedSquareServiceCharge");
                        AddCharge(chargeValues, charge.Uid, charge.CatalogObjectId, money);
                    }
                    decimal tenderTips = 0;
                    foreach (var tender in order.Tenders ?? Array.Empty<Tender>())
                    {
                        var payment = !string.IsNullOrWhiteSpace(tender.PaymentId) ? payments[tender.PaymentId].FirstOrDefault() : null;
                        var tip = tender.TipMoney ?? payment?.TipMoney;
                        if (tip != null && (tip.Amount is not long amount || amount < 0 || (amount > 0 && tip.Currency == null)))
                            Flag(order.Id, "UnverifiedSquareTip");
                        tenderTips += Pounds(tip);
                        AddCharge(chargeValues, tender.PaymentId, "TIP", tip);
                    }
                    var csvCharges = check[TransactionTypeCodes.SERVICE_CHARGE].ToArray();
                    if (!SortCharges(chargeValues).SequenceEqual(SortCharges(csvCharges.Select(x => new Charge(x.Line, x.Plu, x.Currency, x.Amount)))) ||
                        csvCharges.Any(x => x.Paid != 0 || x.List != 0 || x.Tax != 0))
                        Flag(order.Id, "CsvServiceChargeMismatch");
                    if (order.TotalTaxMoney?.Amount != null && Pounds(order.TotalTaxMoney) != itemTax + charges.Sum(x => Pounds(x.TotalTaxMoney)))
                        Flag(order.Id, "SquareTaxBreakdownMismatch");
                    var close = check[TransactionTypeCodes.TAB_CLOSE].Take(2).ToArray();
                    if (check[TransactionTypeCodes.TAB_OPEN].Count() != 1 || close.Length != 1 ||
                        close[0].Paid != itemPaid || close[0].Amount != itemPaid || close[0].Tax != itemTax)
                        Flag(order.Id, "CsvTabTotalsMismatch");
                    // Tender amounts are gross of tips, which are emitted as separate charge rows.
                    // Refunds are not part of the original check's collected total.
                    if (close.Length == 1 && close[0].Amount + csvCharges.Sum(x => x.Amount) !=
                        (order.Tenders ?? Array.Empty<Tender>()).Sum(x => Pounds(x.AmountMoney)))
                        Flag(order.Id, "CsvCheckTenderBalanceMismatch");
                    if (order.TotalTipMoney?.Amount is long && Pounds(order.TotalTipMoney) != tenderTips)
                        Flag(order.Id, "SquareTipBreakdownMismatch");
                    if (order.TotalMoney?.Amount is not long orderTotal || orderTotal < 0 || order.TotalMoney.Currency == null)
                        Flag(order.Id, "SquareOrderTotalUnverified");
                    else if (close.Length == 1)
                    {
                        // Some tips are collected at payment time. The order must still
                        // reconcile either to the collected amount or to that amount
                        // before independently verified tips. Never skip tipped orders.
                        var collected = close[0].Amount + csvCharges.Sum(x => x.Amount);
                        var orderAmount = Pounds(order.TotalMoney);
                        if (orderAmount != collected && orderAmount != collected - tenderTips)
                            Flag(order.Id, "CsvSquareOrderTotalMismatch");
                    }
                }
            }
            foreach (var unexpected in byOrder.Where(x => !checkedOrders.Contains(x.Key))) Flag(unexpected.Key, "UnexpectedCsvCheck");
            return new(checkedOrders.Count, count, issues);
        }

        private static decimal Pounds(Money value) => (value?.Amount ?? 0) / 100M;
        private static string CurrencyOf(Money value) => value?.Currency?.ToString() ?? "";
        private static bool SameQuantity(string left, string right) =>
            decimal.TryParse(left, NumberStyles.Number, CultureInfo.InvariantCulture, out var a) &&
            decimal.TryParse(right, NumberStyles.Number, CultureInfo.InvariantCulture, out var b) && a == b;
        private static decimal? ParseQuantity(string value) =>
            decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        private static void AddCharge(List<Charge> charges, string id, string plu, Money money)
        {
            if (money?.Amount > 0) charges.Add(new(id ?? "", plu ?? "", CurrencyOf(money), Pounds(money)));
        }
        private static IEnumerable<Charge> SortCharges(IEnumerable<Charge> charges) => charges.OrderBy(x => x.SourceId, StringComparer.Ordinal)
            .ThenBy(x => x.Plu, StringComparer.Ordinal).ThenBy(x => x.Currency, StringComparer.Ordinal).ThenBy(x => x.Amount);
    }
}
