using System;
using System.Collections.Generic;
using System.Linq;
using domain.pipeline.fourth.com.Services.Square;
using NUnit.Framework;
using Shouldly;
using Square;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareFourthRefundPlanTests
    {
        private const string Location = "Camden";
        private const string RefundId = "refund";
        private static readonly SquareSalesTradingClock Clock = new("Europe/London");
        private static readonly OrderLineItem[] Check =
        [
            SaleItem("a", 755, 126), SaleItem("b", 385, 64), SaleItem("c", 695, 0)
        ];

        [Test]
        public void FullRefundCanMixRestockedAndNonRestockedItems()
        {
            OrderLineItem[] sale = [SaleItem("a", 695, 0), SaleItem("b", 400, 67)];
            var plan = Build(1095, [ReturnItem("a", 695, 0), ReturnItem("b", 400, 67)], [Move("a")],
                [NoStock("b")], sale: sale);
            plan.Lines.ShouldBe(new[]
            {
                new SquareFourthRefundLine("a", "VOID_ITEM", -1, -695, 0),
                new SquareFourthRefundLine("b", "VOID_ERROR", 0, -400, -67)
            });
            plan.Lines.Sum(x => x.PaidPence).ShouldBe(-1095L);
        }

        [Test]
        public void PartialNoRestockRefundLeavesQuantityAtZero()
        {
            var plan = Build(450, [ReturnItem("a", 450, 75)], [], [NoStock("a")]);
            plan.Lines.Single().ShouldBe(new SquareFourthRefundLine("a", "VOID_ERROR", 0, -450, -75));
            plan.OriginalOrderId.ShouldBe("original");
        }

        [Test]
        public void AmountOnlyRefundSplitsAllPaidItemsAndDoesNotGuessVat()
        {
            var plan = Build(501, [Amount(501)], [], []);
            plan.Lines.Select(x => x.PaidPence).ShouldBe(new long[] { -206, -105, -190 });
            plan.Lines.ShouldAllBe(x => x.Quantity == 0 && x.TransactionTypeCode == "VOID_ERROR" && x.TaxPence.HasValue);
            plan.Lines.Select(x => x.TaxPence).ShouldBe(new long?[] { -34, -18, 0 });
            var reversed = Build(501, [Amount(501)], [], [], sale: Check.Reverse().ToArray());
            reversed.Lines.OrderBy(x => x.OriginalLineUid).ShouldBe(plan.Lines);
            Should.Throw<InvalidOperationException>(() => Build(1, [Amount(1)], [], []));
        }

        [TestCase("2026-12-03T03:59:59Z", "2026-12-03T04:00:01Z", 12, 2)]
        [TestCase("2026-12-03T04:00:00Z", "2026-12-03T04:00:01Z", 12, 3)]
        [TestCase("2026-07-02T02:59:59Z", "2026-07-02T03:05:00Z", 7, 1)]
        [TestCase("2026-07-02T03:00:00Z", "2026-07-02T03:05:00Z", 7, 2)]
        public void LaterDayUsesIssueDateNotMostRecentUpdate(string issue, string updated, int month, int day)
        {
            var issued = DateTimeOffset.Parse(issue);
            var closed = issued.AddDays(-2);
            var plan = Build(390, [ReturnItem("b", 390, 65)], [], [NoStock("b")],
                sale: [SaleItem("a", 800, 0), SaleItem("b", 390, 65)], issue: issue, updated: updated, closed: closed.ToString("O"));
            plan.OriginalTradingDate.ShouldBe(Clock.TradingDate(closed));
            plan.RefundTradingDate.ShouldBe(new DateOnly(2026, month, day));
            plan.UpdatedOnLaterTradingDay.ShouldBe(Clock.TradingDate(DateTimeOffset.Parse(updated)) > plan.RefundTradingDate);
            plan.Lines.Single().PaidPence.ShouldBe(-390);
        }

        [Test]
        public void MissingDuplicateCrossStoreAndContradictoryStockEvidenceHold()
        {
            OrderReturnLineItem[] returned = [ReturnItem("a", 450, 75)];
            var exact = Move("a");
            Should.Throw<InvalidOperationException>(() => Build(450, returned, [], []));
            Should.Throw<InvalidOperationException>(() => Build(450, returned, [exact with { ToState = "RETURNED_BY_CUSTOMER" }], []));
            Should.Throw<InvalidOperationException>(() => Build(450, returned, [exact with { RefundId = "another" }], []));
            Should.Throw<InvalidOperationException>(() => Build(450, returned, [exact, exact], []));
            Should.Throw<InvalidOperationException>(() => Build(450, returned, [exact with { LocationId = "other" }], []));
            Should.Throw<InvalidOperationException>(() => Build(450, returned, [exact with { Quantity = 2 }], []));
            Should.Throw<InvalidOperationException>(() => Build(450, returned, [exact], [NoStock("a")]));
            Should.Throw<InvalidOperationException>(() => Build(450, returned, [], [NoStock("a") with { RefundId = "other" }]));
        }

        [Test]
        public void PendingUnlinkedMismatchedAndUnsupportedMoneyNeverBecomesRefundLines()
        {
            Should.Throw<InvalidOperationException>(() => Build(501, [Amount(501)], [], [], change: r => r with { Status = "PENDING" }));
            Should.Throw<InvalidOperationException>(() => Build(501, [Amount(501)], [], [], change: r => r with { Unlinked = true }));
            Should.Throw<InvalidOperationException>(() => Build(501, [Amount(500)], [], []));
            Should.Throw<InvalidOperationException>(() => Build(501, [Amount(501)], [Move("a")], []));
            Should.Throw<InvalidOperationException>(() => Build(451, [ReturnItem("a", 450, 75)], [], [NoStock("a")]));
            Should.Throw<InvalidOperationException>(() => Build(501, [Amount(501)], [], [],
                sale: [Check[0] with { Modifiers = [new OrderLineItemModifier()] }, Check[1]]));
        }

        private static SquareFourthRefundPreview Build(long pence, OrderReturnLineItem[] returned,
            IReadOnlyList<SquareRefundStockMovement> movements, IReadOnlyList<SquareRefundSkipRestockEvidence> skips,
            OrderLineItem[] sale = null, string issue = "2026-12-02T12:00:00Z", string updated = "2026-12-02T12:01:00Z",
            string closed = "2026-12-02T11:00:00Z", Func<PaymentRefund, PaymentRefund> change = null)
        {
            sale ??= Check;
            var originalTotal = Money(sale.Sum(x => x.TotalMoney.Amount.Value));
            var original = new Order { Id = "original", LocationId = Location, ClosedAt = closed, State = OrderState.Completed,
                LineItems = sale, TotalMoney = originalTotal,
                Tenders = [new Tender { PaymentId = "payment", AmountMoney = originalTotal, Type = TenderType.Cash }] };
            var native = new Order { Id = "return-order", LocationId = Location, State = OrderState.Completed,
                Returns = [new OrderReturn { SourceOrderId = original.Id, ReturnLineItems = returned }] };
            var payment = new Payment { Id = "payment", LocationId = Location, OrderId = original.Id, Status = "COMPLETED", TotalMoney = originalTotal };
            var refund = new PaymentRefund { Id = RefundId, LocationId = Location, PaymentId = payment.Id, OrderId = native.Id,
                AmountMoney = Money(pence), Status = "COMPLETED", CreatedAt = issue, UpdatedAt = updated };
            return SquareFourthRefundPlan.Build(Location, Clock, change == null ? refund : change(refund),
                payment, original, native, movements, skips);
        }

        private static Money Money(long pence) => new() { Amount = pence, Currency = Currency.Gbp };
        private static OrderLineItem SaleItem(string uid, long pence, long tax) => new()
            { Uid = uid, CatalogObjectId = "sku-" + uid, Quantity = "1", TotalMoney = Money(pence), TotalTaxMoney = Money(tax) };
        private static OrderReturnLineItem ReturnItem(string uid, long pence, long tax) => new()
            { SourceLineItemUid = uid, CatalogObjectId = "sku-" + uid, ItemType = OrderLineItemItemType.Item,
                Quantity = "1", TotalMoney = Money(pence), TotalTaxMoney = Money(tax) };
        private static OrderReturnLineItem Amount(long pence) => new()
            { ItemType = OrderLineItemItemType.CustomAmount, Quantity = "1", TotalMoney = Money(pence) };
        private static SquareRefundStockMovement Move(string uid) =>
            new("adjust-" + uid, RefundId, Location, "sku-" + uid, "RETURNED_BY_CUSTOMER", "IN_STOCK", 1);
        private static SquareRefundSkipRestockEvidence NoStock(string uid) => new(RefundId, Location, uid);
    }
}
