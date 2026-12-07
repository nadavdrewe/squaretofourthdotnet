using System;
using System.Linq;
using System.Text;
using domain.pipeline.fourth.com.Services.Square;
using NUnit.Framework;
using Shouldly;
using Square;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareSalesDetailReconciliationTests
    {
        [TestCase(null, null)]
        [TestCase("item", "CsvSalesItemMismatch")]
        [TestCase("discount", "CsvDiscountMismatch")]
        [TestCase("charge", "CsvServiceChargeMismatch")]
        [TestCase("close", "CsvTabTotalsMismatch")]
        [TestCase("source-tax", "SquareTaxBreakdownMismatch")]
        [TestCase("apportioned", "ApportionedServiceChargeUnverified")]
        [TestCase("unbalanced", "CsvCheckTenderBalanceMismatch")]
        [TestCase("untipped", null)]
        [TestCase("source-order-total", "CsvSquareOrderTotalMismatch")]
        [TestCase("tip-in-order", null)]
        [TestCase("wrong-tipped-order-total", "CsvSquareOrderTotalMismatch")]
        [TestCase("missing-order-total", "SquareOrderTotalUnverified")]
        [TestCase("source-tip-total", "SquareTipBreakdownMismatch")]
        public void ChecksActualCsvAgainstSource(string fault, string expected)
        {
            var untipped = fault is "source-order-total" or "untipped";
            var order = new Order
            {
                Id = "order", LocationId = "loc", State = OrderState.Completed, TotalTaxMoney = Money(fault == "source-tax" ? 171 : 170),
                TotalMoney = fault == "missing-order-total" ? null : Money(fault switch
                { "source-order-total" => 1019, "tip-in-order" => 1070, "wrong-tipped-order-total" => 1069, _ => 1020 }),
                TotalTipMoney = Money(untipped ? 0 : fault == "source-tip-total" ? 49 : 50),
                LineItems = new[]
                {
                    new OrderLineItem
                    {
                        Uid = "line", Quantity = "1", BasePriceMoney = Money(1000), TotalMoney = Money(900),
                        TotalServiceChargeMoney = fault == "apportioned" ? Money(120) : null,
                        TotalTaxMoney = Money(150), TotalDiscountMoney = Money(100),
                        AppliedDiscounts = new[] { new OrderLineItemAppliedDiscount { DiscountUid = "d", AppliedMoney = Money(100) } }
                    }
                },
                ServiceCharges = new[]
                {
                    new OrderServiceCharge { Uid = "svc", CatalogObjectId = "service-code", TotalMoney = Money(120), TotalTaxMoney = Money(20) }
                },
                Tenders = new[]
                {
                    new Tender { Type = TenderType.Card, PaymentId = "payment-one", AmountMoney = Money(untipped ? 750 : 800), TipMoney = Money(untipped ? 0 : 50) },
                    new Tender { Type = TenderType.Cash, PaymentId = "payment-two", AmountMoney = Money(fault == "unbalanced" ? 269 : 270) }
                }
            };
            var lines = new[]
            {
                "TransactionTypeCode,CheckCode,SalesItemGUID,SalesItemDesc,Currency,Qty,ListPrice,PricePaid,Tax,Deduction,TenderAmount,SalesItemPLU",
                "TAB_OPEN,order,,,,1,0,0,0,0,0,",
                "SALES_ITEM,order,line,Item,GBP,1,10,9," + (fault == "item" ? "1.49" : "1.50") + ",1,0,item-code",
                "DISC_ITEM,order,line,Item,GBP,1,0,0,0," + (fault == "discount" ? "1.01" : "1") + ",0,item-code",
                "SERVICE_CHARGE,order,svc,Charge,GBP,1,0,0,0,0," + (fault == "charge" ? "1.19" : "1.20") + ",service-code",
                "SERVICE_CHARGE,order,payment-one,Tip,GBP,1,0,0,0,0,0.50,TIP",
                "TAB_CLOSE,order,,,GBP,1,9,9," + (fault == "close" ? "1.70" : "1.50") + ",0,9,"
            };
            var report = SquareSalesDetailReconciliation.CheckCsv(
                new[] { new SquareLocationSalesDataset { orders = new[] { order } } },
                Encoding.UTF8.GetBytes(string.Join("\n", untipped ? lines.Where(x => !x.EndsWith(",TIP")) : lines)));
            if (expected == null) report.Passed.ShouldBeTrue();
            else report.Sample.Select(x => x.Code).ShouldBe(fault == "charge"
                ? new[] { expected, "CsvCheckTenderBalanceMismatch", "CsvSquareOrderTotalMismatch" } : new[] { expected });
        }

        private static Money Money(long cents) => new() { Amount = cents, Currency = Currency.Gbp };
    }
}
