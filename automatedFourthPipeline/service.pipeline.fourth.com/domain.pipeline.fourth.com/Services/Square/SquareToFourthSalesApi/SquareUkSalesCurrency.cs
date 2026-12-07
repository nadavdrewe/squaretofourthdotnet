using System;
using System.Collections.Generic;
using System.Linq;
using Square;

namespace domain.pipeline.fourth.com.Services.Square
{
    /// <summary>Boundary for this UK-only sales rollout. The mapper converts pence to pounds.</summary>
    public static class SquareUkSalesCurrency
    {
        public static bool IsUkPoundPayload(IEnumerable<SquareLocationSalesDataset> data)
        {
            var datasets = data.ToArray();
            return datasets.Length > 0 && datasets.All(IsUkPoundLocation);
        }

        private static bool IsUkPoundLocation(SquareLocationSalesDataset dataset)
        {
            if (dataset.Location?.Country?.ToString() != "GB" || dataset.Location?.Currency?.ToString() != "GBP")
                return false;
            var relevantPayments = new HashSet<string>(StringComparer.Ordinal);
            foreach (var order in (dataset.orders ?? Array.Empty<Order>()).Where(x => x.State == OrderState.Completed))
            {
                if (!Pounds(order.TotalMoney, order.TotalTaxMoney, order.TotalDiscountMoney, order.TotalServiceChargeMoney,
                    order.TotalTipMoney)) return false;
                foreach (var line in order.LineItems ?? Array.Empty<OrderLineItem>())
                {
                    if (!Pounds(line.BasePriceMoney, line.TotalMoney, line.TotalTaxMoney, line.TotalDiscountMoney,
                        line.TotalServiceChargeMoney)) return false;
                    if (line.Modifiers?.Any(x => !Pounds(x.BasePriceMoney, x.TotalPriceMoney)) == true ||
                        line.AppliedDiscounts?.Any(x => !Pounds(x.AppliedMoney)) == true) return false;
                }
                if (order.ServiceCharges?.Any(x => !Pounds(x.TotalMoney, x.AppliedMoney, x.TotalTaxMoney)) == true)
                    return false;
                foreach (var tender in order.Tenders ?? Array.Empty<Tender>())
                {
                    if (!Pounds(tender.AmountMoney, tender.TipMoney)) return false;
                    if (!string.IsNullOrEmpty(tender.PaymentId)) relevantPayments.Add(tender.PaymentId);
                }
            }
            foreach (var refund in (dataset.refundsForOrders ?? Array.Empty<PaymentRefund>())
                .Where(x => x.Status == "COMPLETED" && x.AmountMoney?.Amount > 0))
            {
                if (!Pounds(refund.AmountMoney)) return false;
                if (!string.IsNullOrEmpty(refund.PaymentId)) relevantPayments.Add(refund.PaymentId);
            }
            return !(dataset.paymentsForOrders?.Any(x => relevantPayments.Contains(x.Id) &&
                !Pounds(x.AmountMoney, x.TotalMoney, x.TipMoney)) ?? false);
        }

        private static bool Pounds(params Money[] values) =>
            values.All(x => x?.Amount == null || x.Currency?.ToString() == "GBP");
    }
}
