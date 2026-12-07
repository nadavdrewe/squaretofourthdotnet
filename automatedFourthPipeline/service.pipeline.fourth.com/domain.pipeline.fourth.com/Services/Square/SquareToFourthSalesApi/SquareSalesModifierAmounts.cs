using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Square;

namespace domain.pipeline.fourth.com.Services.Square
{
    internal sealed record SquareModifierAmount(OrderLineItemModifier Source, decimal Quantity, decimal UnitPrice,
        decimal Paid, string Plu, string Currency, decimal Discount = 0);
    internal sealed record SquareModifierProjection(bool Verified, IReadOnlyList<SquareModifierAmount> Modifiers, decimal Paid,
        string HoldReason = null, bool FullComp = false, decimal ParentDiscount = 0);

    internal static class SquareSalesModifierAmounts
    {
        public static SquareModifierProjection Project(OrderLineItem item)
        {
            var source = (item.Modifiers ?? Array.Empty<OrderLineItemModifier>()).ToArray();
            if (source.Length == 0) return new(true, Array.Empty<SquareModifierAmount>(), 0);
            var entries = new List<SquareModifierAmount>();
            var currency = item.BasePriceMoney?.Currency?.ToString();
            var verified = !string.IsNullOrEmpty(currency) && Quantity(item.Quantity) is > 0;
            var parentQuantity = Quantity(item.Quantity) ?? 0M;
            var charged = false;
            foreach (var modifier in source)
            {
                var selected = modifier.Quantity == null ? 1M : Quantity(modifier.Quantity);
                var unit = modifier.BasePriceMoney?.Amount;
                var total = modifier.TotalPriceMoney?.Amount;
                if (!selected.HasValue || selected < 0 || !unit.HasValue || unit < 0 ||
                    (total.HasValue && total < 0) ||
                    modifier.BasePriceMoney?.Currency?.ToString() != currency ||
                    (modifier.TotalPriceMoney != null && modifier.TotalPriceMoney.Currency?.ToString() != currency))
                    verified = false;

                var units = parentQuantity * (selected ?? 0M);
                var indicatedCharge = total.GetValueOrDefault() != 0 || (units != 0 && unit.GetValueOrDefault() != 0);
                if (indicatedCharge && (!total.HasValue || unit * units != total)) verified = false;
                if (units == 0M) continue; // Square uses zero to indicate removal of a modifier.
                charged |= indicatedCharge;
                entries.Add(new(modifier, units, unit.GetValueOrDefault() / 100M,
                    total.GetValueOrDefault() / 100M, modifier.CatalogObjectId ?? "", currency ?? ""));
            }
            var modifierPaid = entries.Sum(x => x.Paid);
            if (!verified) return new(false, entries, modifierPaid, "Square modifier quantity, price or currency is inconsistent.");
            if (!charged) return new(true, entries, modifierPaid);

            // With nonnegative component prices, zero paid and zero VAT, a single
            // discount proven to cover the whole gross line must cover each component in full.
            if (currency == "GBP" && item.BasePriceMoney?.Amount is >= 0 and var basePence &&
                item.TotalMoney?.Amount == 0 && item.TotalMoney.Currency == global::Square.Currency.Gbp &&
                item.TotalTaxMoney?.Amount == 0 && item.TotalTaxMoney.Currency == global::Square.Currency.Gbp &&
                (item.AppliedTaxes?.All(x => x.AppliedMoney?.Amount == 0) ?? true) &&
                (item.TotalServiceChargeMoney?.Amount ?? 0) == 0 && item.AppliedServiceCharges?.Any() != true &&
                item.TotalDiscountMoney?.Amount is > 0 and var discountPence && item.TotalDiscountMoney.Currency == global::Square.Currency.Gbp &&
                item.AppliedDiscounts?.ToArray() is [var applied] && !string.IsNullOrWhiteSpace(applied.DiscountUid) &&
                applied.AppliedMoney?.Amount == discountPence && applied.AppliedMoney.Currency == global::Square.Currency.Gbp &&
                basePence * parentQuantity + modifierPaid * 100m == discountPence &&
                decimal.Truncate(basePence * parentQuantity) == basePence * parentQuantity)
                return new(true, entries.Select(x => x with { Discount = x.Paid, Paid = 0 }).ToArray(), 0,
                    FullComp: true, ParentDiscount: basePence * parentQuantity / 100m);

            // A balanced line does not prove who received its VAT or discount. In particular,
            // putting an untaxed partial discount entirely on the base item can silently inflate
            // modifier revenue while leaving both the check and daily totals unchanged.
            var missing = new List<string>();
            if (item.TotalTaxMoney?.Amount != 0) missing.Add("VAT");
            if (item.TotalDiscountMoney?.Amount != 0) missing.Add("discount");
            if ((item.TotalServiceChargeMoney?.Amount ?? 0) != 0) missing.Add("service-charge");
            if (missing.Count != 0)
                return new(false, entries, modifierPaid, $"Square does not prove the item/modifier {string.Join(", ", missing)} split.");
            if (item.BasePriceMoney?.Amount is not long parentUnit || parentUnit < 0 ||
                item.TotalMoney?.Amount != parentUnit * parentQuantity + modifierPaid * 100M ||
                item.TotalMoney?.Currency?.ToString() != currency)
                return new(false, entries, modifierPaid, "Square item and modifier prices do not add up to the source line total.");
            return new(true, entries, modifierPaid);
        }

        private static decimal? Quantity(string input) =>
            decimal.TryParse(input, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ? value : null;
    }
}
