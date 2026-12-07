using System.Linq;
using System.Text;
using domain.pipeline.fourth.com.Services.Square;
using NUnit.Framework;
using Shouldly;
using Square;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareSalesTenderReconciliationTests
    {
        [Test]
        public void OffsetErrorsCannotPassOnCombinedDayTotal()
        {
            var dataset = Dataset();
            var report = SquareSalesTenderReconciliation.CheckCsv(new[] { dataset },
                Csv("TENDER,a,20.00,GBP,CARD", "TENDER,b,10.00,GBP,CASH"));
            report.IssueCount.ShouldBe(2);
            report.Sample.Select(x => x.Code).ShouldBe(new[] { "CsvTenderMismatch", "CsvTenderMismatch" });
        }

        [Test]
        public void SplitPaymentMustReconcileByMethodNotJustOrderTotal()
        {
            var dataset = Dataset();
            var orders = dataset.orders.ToArray();
            dataset.orders = new[] { orders[0] with { Tenders = orders.SelectMany(x => x.Tenders).ToArray() } };
            dataset.paymentsForOrders = dataset.paymentsForOrders.Select(x => x with { OrderId = "a" }).ToArray();
            var report = SquareSalesTenderReconciliation.CheckCsv(new[] { dataset },
                Csv("TENDER,a,20.00,GBP,CARD", "TENDER,a,10.00,GBP,CASH"));
            report.Sample.Single().Code.ShouldBe("CsvTenderMismatch");
        }

        [Test]
        public void CleanTenderAmountsAndRefundRowsRemainSeparate()
        {
            var report = SquareSalesTenderReconciliation.CheckCsv(new[] { Dataset() },
                Csv("TENDER,a,10.00,GBP,CARD", "TENDER,b,20.00,GBP,CASH", "TENDER,a,-1.00,GBP,CARD_REFUND"));
            report.Passed.ShouldBeTrue();
            report.LinkedPayments.ShouldBe(2);
            report.RefundTenders.ShouldBe(1);
        }

        [Test]
        public void IdenticalCsvDoesNotExcuseAPendingOrMismatchedLinkedPayment()
        {
            var dataset = Dataset();
            dataset.paymentsForOrders = dataset.paymentsForOrders.Select(x => x.Id == "pa"
                ? x with { Status = "PENDING", OrderId = "other-order", TotalMoney = Money(900) }
                : x).ToList();
            var report = SquareSalesTenderReconciliation.CheckCsv(new[] { dataset },
                Csv("TENDER,a,10.00,GBP,CARD", "TENDER,b,20.00,GBP,CASH"));
            report.Sample.Select(x => x.Code).ShouldBe(new[] { "PaymentNotCompleted", "PaymentScopeMismatch", "PaymentTotalMismatch" });
        }

        [TestCase("extra-payment")]
        [TestCase(null)]
        public void ExactCsvTendersDoNotExcuseAnUnlinkedCompletedPayment(string extraPaymentId)
        {
            var dataset = Dataset();
            dataset.paymentsForOrders = dataset.paymentsForOrders.Append(
                PaymentFor("a", 1000, "CARD") with { Id = extraPaymentId }).ToArray();
            var report = SquareSalesTenderReconciliation.CheckCsv(new[] { dataset },
                Csv("TENDER,a,10.00,GBP,CARD", "TENDER,b,20.00,GBP,CASH"));
            report.Sample.Single().ShouldBe(new SquareTenderIssue("a", "UnlinkedCompletedPayment"));
        }

        [Test]
        public void PaymentsForOlderOrdersAndUnfinishedChargesDoNotHoldAnOtherwiseMatchedExport()
        {
            var dataset = Dataset();
            dataset.paymentsForOrders = dataset.paymentsForOrders
                .Append(PaymentFor("previous-day", 500, "CARD"))
                .Append(PaymentFor("a", 1000, "CARD") with { Id = "pending-payment", Status = "PENDING" }).ToArray();
            var report = SquareSalesTenderReconciliation.CheckCsv(new[] { dataset },
                Csv("TENDER,a,10.00,GBP,CARD", "TENDER,b,20.00,GBP,CASH"));
            report.Passed.ShouldBeTrue();
        }

        private static byte[] Csv(params string[] rows) => Encoding.UTF8.GetBytes(
            "TransactionTypeCode,CheckCode,TenderAmount,Currency,TenderTypeCode\n" + string.Join("\n", rows));

        private static SquareLocationSalesDataset Dataset() => new()
        {
            Location = new Location { Id = "loc" },
            orders = new[] { OrderFor("a", 1000, TenderType.Card), OrderFor("b", 2000, TenderType.Cash) },
            paymentsForOrders = new[] { PaymentFor("a", 1000, "CARD"), PaymentFor("b", 2000, "CASH") }
        };

        private static Order OrderFor(string key, long amount, TenderType type) => new()
        {
            Id = key, State = OrderState.Completed, LocationId = "loc",
            Tenders = new[] { new Tender { Id = "t" + key, PaymentId = "p" + key, Type = type, AmountMoney = Money(amount) } }
        };

        private static Payment PaymentFor(string key, long amount, string type) => new()
        {
            Id = "p" + key, OrderId = key, LocationId = "loc", Status = "COMPLETED", SourceType = type, TotalMoney = Money(amount)
        };

        private static Money Money(long cents) => new() { Currency = Currency.Gbp, Amount = cents };
    }
}
