using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Shouldly;
using Square;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareDailySalesAuditTests
    {
        private static readonly DateTime Start = new(2026, 11, 18, 4, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime End = Start.AddDays(1);

        [TestCase("match", true)]
        [TestCase("wrong-file", false)]
        [TestCase("wrong-mapping", false)]
        [TestCase("open", false)]
        [TestCase("sandbox", false)]
        [TestCase("no-sales", false)]
        [TestCase("penny-off", false)]
        [TestCase("unclassified", false)]
        [TestCase("source-anomaly", false)]
        [TestCase("missing-source-zero", false)]
        [TestCase("missing-csv-zero", false)]
        [TestCase("missing-issue-count", false)]
        public void ApiOnlyDispatchEvidenceStillRequiresExactClosedReconciliation(string scenario, bool expected)
        {
            string[] keys = ["checks", "gross", "discounts", "net-items", "item-tax", "check-total", "tips",
                "service-charges", "tender-count", "tenders", "refund-count", "refunds", "net-tenders"];
            var metrics = keys.Select(key => new SquareDailyMeasure(key, key, key == "refunds" ? 0m : 7m,
                key == "refunds" ? 0m : scenario == "penny-off" && key == "net-tenders" ? 6.99m : 7m)).ToArray();
            var snapshot = JsonSerializer.Serialize(new
            {
                Environment = scenario == "sandbox" ? "Sandbox" : "Production",
                Provisional = scenario == "open",
                MappingSha256 = scenario == "wrong-mapping" ? "old-map" : "map",
                PayloadSha256 = scenario == "wrong-file" ? "old-file" : "file",
                Holds = scenario == "unclassified" ? new[] { "GroupClassification" } : Array.Empty<string>(),
                Evidence = new SquareDailySalesEvidence(metrics, [], scenario == "source-anomaly" ? 1 : 0, 0)
            });
            var json = JsonNode.Parse(snapshot);
            var evidence = json["Evidence"];
            if (scenario == "missing-issue-count") evidence.AsObject().Remove("RawIssueCount");
            if (scenario is "missing-source-zero" or "missing-csv-zero")
            {
                var refunds = evidence["Measures"].AsArray().Single(m => m["Key"].GetValue<string>() == "refunds").AsObject();
                refunds.Remove(scenario == "missing-source-zero" ? "Square" : "Fourth");
            }
            SquareDailySalesDispatchReview.IsMatchingApiSnapshot(json.ToJsonString(), scenario == "no-sales" ? 0 : 52, "map", "file")
                .ShouldBe(expected);
        }

        [TestCase("match", SquareDailyCsvStatus.Reconciled)]
        [TestCase("penny", SquareDailyCsvStatus.NeedsReview)]
        [TestCase("hold", SquareDailyCsvStatus.NeedsReview)]
        [TestCase("missing", SquareDailyCsvStatus.NeedsReview)]
        [TestCase("duplicate", SquareDailyCsvStatus.NeedsReview)]
        [TestCase("source-issue", SquareDailyCsvStatus.NeedsReview)]
        [TestCase("open", SquareDailyCsvStatus.OpenDay)]
        [TestCase("empty", SquareDailyCsvStatus.NoSales)]
        [TestCase("empty-with-sales", SquareDailyCsvStatus.NeedsReview)]
        public void CsvStatusNeverShowsGreenWithoutCompleteClosedDayEvidence(string scenario, SquareDailyCsvStatus expected)
        {
            string[] keys = ["checks", "gross", "discounts", "net-items", "item-tax", "check-total", "tips",
                "service-charges", "tender-count", "tenders", "refund-count", "refunds", "net-tenders"];
            var amount = scenario == "empty" ? 0m : 7m;
            var measures = keys.Select(key => new SquareDailyMeasure(key, key, amount, amount)).ToList();
            if (scenario == "penny") measures[3] = measures[3] with { Fourth = amount - 0.01m };
            if (scenario == "missing") measures[3] = measures[3] with { Fourth = null };
            if (scenario == "duplicate") measures.Add(measures[3]);
            string[] holds = scenario switch
            {
                "hold" => ["GroupClassification"],
                "open" => ["TradingDayOpen"],
                "empty" or "empty-with-sales" => ["NoCsvRows"],
                _ => []
            };
            var evidence = new SquareDailySalesEvidence(measures, [], scenario == "source-issue" ? 1 : 0, 0);
            evidence.CsvStatus(scenario == "open", scenario.StartsWith("empty", StringComparison.Ordinal) ? 0 : 52, holds)
                .ShouldBe(expected);
        }

        [Test]
        public void ExcludesOnlyVerifiedAmountRefundPlaceholdersFromSalesChecks()
        {
            var placeholder = new Order { Id = "refund-order", LocationId = "location", State = OrderState.Completed,
                Returns = [new OrderReturn { SourceOrderId = "original", ReturnLineItems =
                    [new OrderReturnLineItem { Quantity = "1", ItemType = OrderLineItemItemType.CustomAmount }] }] };
            var refund = new PaymentRefund { Id = "refund", OrderId = placeholder.Id, PaymentId = "original-tender",
                LocationId = "location", AmountMoney = new Money { Amount = 150, Currency = Currency.Gbp }, Status = "COMPLETED" };
            var verified = new[] { refund }.ToLookup(x => x.OrderId);
            var payments = new[] { new Payment { Id = "original-tender", OrderId = "original", Status = "COMPLETED", LocationId = "location" } }
                .ToLookup(x => x.Id);
            SquareRefundOrderSelection.IsSeparateAmountRefund(placeholder, verified, payments).ShouldBeTrue();
            SquareRefundOrderSelection.IsSeparateAmountRefund(placeholder with { LineItems = [new OrderLineItem { Quantity = "1" }] },
                verified, payments).ShouldBeFalse();
            SquareRefundOrderSelection.IsSeparateAmountRefund(placeholder with
                { Returns = [new OrderReturn { ReturnLineItems = [new OrderReturnLineItem { Quantity = "1" }] }] }, verified, payments).ShouldBeFalse();
            SquareRefundOrderSelection.IsSeparateAmountRefund(placeholder, new[] { refund with { PaymentId = null } }.ToLookup(x => x.OrderId), payments)
                .ShouldBeFalse();
            SquareRefundOrderSelection.IsSeparateAmountRefund(placeholder, new[] { refund with { Status = "PENDING" } }.ToLookup(x => x.OrderId), payments)
                .ShouldBeFalse();
        }

        [TestCase("-1.50", false, 0)]
        [TestCase("-1.49", false, 0)]
        [TestCase("-1.50", true, 1)]
        public void SubtractsRefundFromTheRightBasisAndReportsAnUnlinkedPaidOrder(string refundCsv, bool openPickup, int anomalies)
        {
            var moment = Start.AddHours(6).ToString("O");
            static Money M(long amount) => new() { Amount = amount, Currency = Currency.Gbp };
            var tender = new Tender { Id = "leg", PaymentId = "paid", AmountMoney = M(580), TipMoney = M(100), Type = TenderType.Cash };
            var payment = new Payment { Id = "paid", OrderId = "order", LocationId = "location", CreatedAt = moment,
                Status = "COMPLETED", SourceType = "CASH", TotalMoney = M(580), TipMoney = M(100) };
            var dataset = new SquareLocationSalesDataset
            {
                Location = new Location { Id = "location" },
                orders = [new Order { Id = "order", State = OrderState.Completed, LocationId = "location", ClosedAt = moment, Tenders = [tender],
                    LineItems = [new OrderLineItem { Quantity = "1", TotalMoney = M(480), TotalTaxMoney = M(80), TotalDiscountMoney = M(20) }] }],
                paymentsForOrders = openPickup ? [payment, payment with { Id = "pickup-leg", OrderId = "still-open" }] : [payment],
                refundsForOrders = [new PaymentRefund { Id = "refund", PaymentId = "paid", LocationId = "location", Status = "COMPLETED",
                    AmountMoney = M(150), UpdatedAt = moment }]
            };
            var key = "R-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("location:refund")))[..46];
            var payload = Encoding.UTF8.GetBytes("TransactionTypeCode,PricePaid,Tax,Deduction,TenderAmount,SalesItemPLU,TenderTypeCode,TransactionId,CheckCode,Currency\r\n" +
                "SALES_ITEM,4.80,0.80,0.20,0,,,,order,GBP\r\nDISC_ITEM,0,0,0.20,0,,,,order,GBP\r\nTAB_CLOSE,4.80,0.80,0,4.80,,,,order,GBP\r\n" +
                "SERVICE_CHARGE,0,0,0,1.00,TIP,,,order,GBP\r\nTENDER,0,0,0,5.80,,CASH,,order,GBP\r\nTENDER,0,0,0," +
                refundCsv + ",,CASH_REFUND," + key + ",order,GBP\r\n");
            var result = SquareDailySalesAudit.Compare([dataset], payload, Start, End,
                new(1, 1, 0, 1, 0, []), new(1, 0, []));
            result.RawIssueCount.ShouldBe(anomalies);
            result.CsvRefundIssueCount.ShouldBe(refundCsv == "-1.50" ? 0 : 1);
            result.Measures.Single(x => x.Key == "checks").Difference.ShouldBe(0);
            result.Measures.Single(x => x.Key == "tips").Difference.ShouldBe(0);
            result.Measures.Single(x => x.Key == "gross").Square.ShouldBe(4.20m);
            result.Measures.Single(x => x.Key == "net-tenders").Square.ShouldBe(4.30m);
            result.Measures.Single(x => x.Key == "net-tenders").Difference.ShouldBe(refundCsv == "-1.50" ? 0m : .01m);
            if (openPickup)
            {
                result.Examples.Single().SourceId.ShouldBe("pickup-leg");
                result.TimingEntries.Single().ShouldBe(new SquareDailyTimingEntry("still-open", "pickup-leg", moment, 5.80m, false));
                result.UnexplainedNet(10.10m).ShouldBe(0m);
                result.UnexplainedNet(10.11m).ShouldBe(0.01m);
            }
        }

        [TestCase(0, false, 0)]
        [TestCase(1, false, 1)]
        [TestCase(0, true, 2)]
        public void TenderlessFreeCheckDoesNotInventATenderOrHideUnlinkedMoney(int paymentPence, bool duplicate, int expectedAnomalies)
        {
            var moment = Start.AddHours(6).ToString("O");
            var zero = new Money { Currency = Currency.Gbp, Amount = 0 };
            var payment = new Payment { Id = "zero-payment", OrderId = "check", LocationId = "location",
                Status = "COMPLETED", CreatedAt = moment, AmountMoney = zero with { Amount = paymentPence },
                TotalMoney = zero with { Amount = paymentPence } };
            var dataset = new SquareLocationSalesDataset
            {
                Location = new Location { Id = "location" },
                orders = [new Order { Id = "check", State = OrderState.Completed, LocationId = "location", ClosedAt = moment, TotalMoney = zero }],
                paymentsForOrders = duplicate ? [payment, payment with { Id = "second" }] : [payment]
            };
            var csv = Encoding.UTF8.GetBytes("TransactionTypeCode,PricePaid,Tax,Deduction,TenderAmount,SalesItemPLU,TenderTypeCode,TransactionId,CheckCode,Currency\r\n" +
                "TAB_CLOSE,0,0,0,0,,,,check,GBP\r\n");
            var tender = SquareSalesTenderReconciliation.CheckCsv([dataset], csv);
            tender.IssueCount.ShouldBe(expectedAnomalies);
            var audit = SquareDailySalesAudit.Compare([dataset], csv, Start, End, tender, new(1, 0, []));
            audit.RawIssueCount.ShouldBe(expectedAnomalies);
            audit.Measures.Single(x => x.Key == "payments").Square.ShouldBe(duplicate ? 2 : 1);
            audit.Measures.Single(x => x.Key == "captured").Square.ShouldBe(paymentPence / 100m);
            audit.Measures.Single(x => x.Key == "tender-count").Fourth.ShouldBe(0m);
        }

        [TestCase(null)]
        [TestCase("not-a-date")]
        [TestCase("2026-11-18T12:00:00")]
        public void CompletedPaymentWithUnknownCaptureTimeHoldsTheDay(string createdAt)
        {
            var dataset = new SquareLocationSalesDataset { Location = new Location { Id = "loc" },
                paymentsForOrders = [new Payment { Id = "capture", LocationId = "loc", Status = "COMPLETED",
                    TotalMoney = new Money { Amount = 100, Currency = Currency.Gbp }, CreatedAt = createdAt }] };
            var csv = Encoding.UTF8.GetBytes("TransactionTypeCode,PricePaid,Tax,Deduction,TenderAmount,SalesItemPLU,TenderTypeCode,TransactionId,CheckCode,Currency\r\n");
            var result = SquareDailySalesAudit.Compare([dataset], csv, Start, End, new(0, 0, 0, 0, 0, []), new(0, 0, []));
            result.Examples.Single().Code.ShouldBe("CompletedPaymentMissingOrInvalidCreatedAt");
            result.RawIssueCount.ShouldBe(1);
        }

        [Test]
        public async Task DispatchUsesTheExactClosedApiSnapshotWithoutDashboardOrManualEvidence()
        {
            await using var sql = new SqliteConnection("Data Source=:memory:");
            await sql.OpenAsync();
            using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(sql).Options);
            await db.Database.EnsureCreatedAsync();
            var run = new PipelineRunRecord
            {
                DataType = SquareDailySalesDispatchReview.Kind, BrandId = 1, StoreIntegrationId = 2, SquareLocationId = "loc",
                FourthLocationCode = "site", PeriodStartUtc = Start, PeriodEndUtc = End, Status = "Preview", RowCount = 52
            };
            db.PipelineRunRecords.Add(run);
            await db.SaveChangesAsync();
            async Task Add(string kind, object data)
            {
                db.PipelineEventLogs.Add(new PipelineEventLog { PipelineRunRecordId = run.Id, BrandId = 1, StoreIntegrationId = 2,
                    SquareLocationId = "loc", PeriodStartUtc = Start, PeriodEndUtc = End, EventType = kind,
                    DataType = SquareDailySalesDispatchReview.Kind, DetailsJson = JsonSerializer.Serialize(data) });
                await db.SaveChangesAsync();
            }
            Task<bool> Check(string hash = "csv-hash", int brand = 1) =>
                SquareDailySalesDispatchReview.HasMatchingReviewAsync(db, brand, 2, "loc", "site", Start, End, "mapping-hash", hash);
            string[] keys = ["checks", "gross", "discounts", "net-items", "item-tax", "check-total", "tips",
                "service-charges", "tender-count", "tenders", "refund-count", "refunds", "net-tenders"];
            var measures = keys.Select(key => new SquareDailyMeasure(key, key, 5m, 5m)).ToArray();
            var snapshot = new { Environment = "Production", Provisional = false,
                PayloadSha256 = "csv-hash", MappingSha256 = "mapping-hash", Holds = Array.Empty<string>(),
                Evidence = new SquareDailySalesEvidence(measures, [], 0, 0) };
            (await Check()).ShouldBeFalse();
            await Add(SquareDailySalesDispatchReview.ComparisonEvent, new { Matches = true, PayloadSha256 = "csv-hash" });
            (await Check()).ShouldBeFalse(); // A manual entry cannot replace API evidence.
            await Add(SquareDailySalesDispatchReview.SnapshotEvent, snapshot);
            (await Check()).ShouldBeTrue();
            (await Check("different-file")).ShouldBeFalse();
            (await Check(brand: 3)).ShouldBeFalse();
            await Add(SquareDailySalesDispatchReview.ComparisonEvent, new { Matches = false, PayloadSha256 = "csv-hash" });
            await Add(SquareDailySalesDispatchReview.DashboardEvent, new { PayloadSha256 = "csv-hash", Failure = "Unreadable export" });
            (await Check()).ShouldBeTrue(); // Dashboard history is not a dispatch dependency.
            await Add(SquareDailySalesDispatchReview.SnapshotEvent, snapshot);
            (await Check()).ShouldBeFalse(); // A duplicate snapshot is ambiguous, even when its contents agree.
        }
    }
}
