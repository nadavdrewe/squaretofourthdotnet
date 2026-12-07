using System.Linq;
using Square;

namespace domain.pipeline.fourth.com.Services.Square
{
    internal static class SquareZeroValuePayment
    {
        // A free order can be closed by a zero-value payment with no order tender.
        // It is still a payment record, but there is no missing financial tender.
        internal static bool IsTenderlessFreeCheck(Payment payment, Order order, string locationId) =>
            !string.IsNullOrWhiteSpace(locationId) &&
            !string.IsNullOrWhiteSpace(payment.Id) &&
            !string.IsNullOrWhiteSpace(order.Id) &&
            payment.Status == "COMPLETED" &&
            payment.OrderId == order.Id &&
            payment.LocationId == locationId &&
            order.LocationId == locationId &&
            order.State == OrderState.Completed &&
            order.TotalMoney is { Amount: 0, Currency: not null } &&
            payment.TotalMoney is { Amount: 0 } && payment.TotalMoney.Currency == order.TotalMoney.Currency &&
            payment.AmountMoney is { Amount: 0 } && payment.AmountMoney.Currency == order.TotalMoney.Currency &&
            (payment.TipMoney == null || (payment.TipMoney.Amount == 0 && payment.TipMoney.Currency == order.TotalMoney.Currency)) &&
            order.Tenders?.Any() != true && order.Returns?.Any() != true;
    }
}
