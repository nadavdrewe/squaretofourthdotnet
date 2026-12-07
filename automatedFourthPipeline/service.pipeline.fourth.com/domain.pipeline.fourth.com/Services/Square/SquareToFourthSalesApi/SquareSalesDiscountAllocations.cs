using System;
using System.Collections.Generic;
using System.Linq;
using Square;

namespace domain.pipeline.fourth.com.Services.Square
{
    internal static class SquareSalesDiscountAllocations
    {
        public static IReadOnlyDictionary<OrderLineItem, List<(OrderLineItemDiscount Discount, Money Amount)>> Read(Order order)
        {
            var definitions = (order.Discounts ?? Array.Empty<OrderLineItemDiscount>()).ToDictionary(x => x.Uid, StringComparer.Ordinal);
            var result = new Dictionary<OrderLineItem, List<(OrderLineItemDiscount Discount, Money Amount)>>(ReferenceEqualityComparer.Instance);
            var appliedByDiscount = new Dictionary<string, decimal>(StringComparer.Ordinal);
            var orderTotal = 0M;
            foreach (var item in order.LineItems ?? Array.Empty<OrderLineItem>())
            {
                var entries = new List<(OrderLineItemDiscount Discount, Money Amount)>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var lineTotal = 0M;
                foreach (var applied in item.AppliedDiscounts ?? Array.Empty<OrderLineItemAppliedDiscount>())
                {
                    if (string.IsNullOrWhiteSpace(applied.DiscountUid) || !seen.Add(applied.DiscountUid) ||
                        !definitions.TryGetValue(applied.DiscountUid, out var discount) ||
                        applied.AppliedMoney?.Amount is not long amount || amount < 0)
                        throw new InvalidOperationException("Square did not provide an unambiguous discount allocation for a sales line.");
                    CheckCurrency(applied.AppliedMoney, discount.AppliedMoney);
                    CheckCurrency(applied.AppliedMoney, item.TotalDiscountMoney);
                    CheckCurrency(applied.AppliedMoney, order.TotalDiscountMoney);
                    entries.Add((discount, applied.AppliedMoney));
                    lineTotal += amount;
                    appliedByDiscount[discount.Uid] = appliedByDiscount.GetValueOrDefault(discount.Uid) + amount;
                }
                if (item.TotalDiscountMoney?.Amount is long reportedLine && reportedLine != lineTotal)
                    throw new InvalidOperationException("Square discount allocations do not reconcile to the sales line total.");
                orderTotal += lineTotal;
                result.Add(item, entries);
            }

            foreach (var discount in definitions.Values)
                if (discount.AppliedMoney?.Amount is long reported && reported != appliedByDiscount.GetValueOrDefault(discount.Uid))
                    throw new InvalidOperationException("Square discount allocations do not reconcile to the discount total.");
            if (order.TotalDiscountMoney?.Amount is long reportedOrder && reportedOrder != orderTotal)
                throw new InvalidOperationException("Square discount allocations do not reconcile to the order total.");
            return result;
        }

        private static void CheckCurrency(Money allocated, Money total)
        {
            if (allocated.Currency != null && total?.Currency != null &&
                !string.Equals(allocated.Currency.ToString(), total.Currency.ToString(), StringComparison.Ordinal))
                throw new InvalidOperationException("Square discount allocation currency does not match the reported total.");
        }
    }
}
