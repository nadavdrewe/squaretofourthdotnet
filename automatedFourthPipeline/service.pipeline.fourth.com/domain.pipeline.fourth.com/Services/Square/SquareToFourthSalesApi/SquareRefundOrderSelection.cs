using System;
using System.Linq;
using Square;

namespace domain.pipeline.fourth.com.Services.Square
{
    public static class SquareRefundOrderSelection
    {
        public static bool IsSeparateAmountRefund(Order order, ILookup<string, PaymentRefund> byRefundOrder, ILookup<string, Payment> byPayment)
        {
            // Square emits a separate completed order for an amount-only refund. Its
            // negative movement is represented by the linked Refunds API record, not
            // a second sale/check. Never hide itemised returns, exchanges, or an
            // unmatched/completed sale merely because it has no tender.
            if (order.State != OrderState.Completed || string.IsNullOrWhiteSpace(order.Id) ||
                (order.LineItems?.Any() ?? false) || (order.Tenders?.Any() ?? false) ||
                (order.TotalMoney?.Amount ?? 0) != 0 || order.Returns?.Count() != 1)
                return false;
            var returned = order.Returns.Single();
            var line = returned.ReturnLineItems?.Count() == 1 ? returned.ReturnLineItems.Single() : null;
            if (line?.ItemType?.Value != "CUSTOM_AMOUNT" || !string.IsNullOrEmpty(line.SourceLineItemUid) ||
                !string.IsNullOrEmpty(line.CatalogObjectId) || (line.TotalTaxMoney?.Amount ?? 0) != 0 ||
                (line.TotalDiscountMoney?.Amount ?? 0) != 0)
                return false;
            var linked = byRefundOrder[order.Id].Take(2).ToArray();
            if (!(linked.Length == 1 && linked[0].Status == "COMPLETED" && linked[0].Unlinked != true &&
                !string.IsNullOrWhiteSpace(linked[0].Id) && !string.IsNullOrWhiteSpace(linked[0].PaymentId) &&
                linked[0].AmountMoney?.Amount is > 0 &&
                (string.IsNullOrEmpty(linked[0].LocationId) || linked[0].LocationId == order.LocationId))) return false;
            var original = byPayment[linked[0].PaymentId].Take(2).ToArray();
            return original.Length == 1 && original[0].Status == "COMPLETED" && original[0].LocationId == order.LocationId &&
                !string.IsNullOrWhiteSpace(original[0].OrderId) && returned.SourceOrderId == original[0].OrderId &&
                (line.TotalMoney?.Amount == null || (line.TotalMoney.Amount == linked[0].AmountMoney.Amount &&
                    line.TotalMoney.Currency == linked[0].AmountMoney.Currency));
        }
    }
}
