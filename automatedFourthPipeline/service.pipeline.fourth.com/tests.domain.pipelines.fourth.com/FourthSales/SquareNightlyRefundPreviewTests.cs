using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using com.fourth.pipeline.pos.Enum;
using com.fourth.pipeline.pos.Model;
using CsvHelper;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Configs.Store;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Shouldly;
using Square;
using web.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareNightlyRefundPreviewTests
    {
        private static readonly DateOnly Day = new(2026, 12, 2);
        private static readonly SquareSalesTradingClock Clock = new("Europe/London");
        private static readonly DateTime Start = Clock.Window(Day).StartUtc;
        private static readonly DateTime End = Clock.Window(Day).EndUtc;
        private static readonly DateTime Now = End.AddHours(1);

        [TestCase("CASH")]
        [TestCase("CARD")]
        public async Task AmountOnlyReconcilesExactNightlyBytesButCannotDispatch(string method)
        {
            await using var fixture = await Database();
            var refund = Refund("amount");
            await Add(fixture.Db, refund);
            var source = new Source(refund, method: method);
            var result = await Build(fixture.Db, source);
            result.SourceComplete.ShouldBeTrue();
            result.HoldSalesDispatch.ShouldBeTrue();
            PosSalesDispatchPolicy.PreviewStatus(false, null, null, true, true, result.HoldSalesDispatch).ShouldBe("Held");
            var preview = result.Days.Single();
            preview.Plans.Single().OriginalOrderId.ShouldBe("sale");
            preview.Issues.ShouldBeEmpty();
            preview.Rows.ShouldBe(6);
            source.Calls.ShouldBe(["refund:amount", "payment:pay", "order:return-amount", "order:sale"]);
            SquarePosCsvStructure.Check(preview.Csv).ShouldBeEmpty();
            SquarePosCsvStructure.CheckRefundOnly(preview.Csv).ShouldBeEmpty();
            var rows = Parse(preview.Csv);
            rows.ShouldAllBe(r => r.TradingDate == "2026-12-02" && r.RevenueCentreCode == "CAMDEN" &&
                r.SiteLocationCode == "CAMDEN" && r.UnitId == "");
            rows.Select(r => r.TransactionTypeCode).ShouldBe(["TAB_OPEN", "VOID_ERROR", "VOID_ERROR", "VOID_ERROR", "TENDER", "TAB_CLOSE"]);
            rows.Skip(1).Take(3).Select(r => r.PricePaid).ShouldBe([-2.06m, -1.05m, -1.90m]);
            rows.Skip(1).Take(3).Select(r => r.ListPrice).ShouldBe([-7.55m, -3.85m, -6.95m]);
            rows.Skip(1).Take(3).ShouldAllBe(x => x.ListPriceConv == x.ListPrice && x.TenderAmount == 0);
            rows.Skip(1).Take(3).ShouldAllBe(x => x.Qty == "0" && x.PricePaidConv == x.PricePaid);
            rows.Skip(1).Take(3).Select(x => x.Tax).ShouldBe([-0.34m, -0.18m, 0m]);
            rows[^1].Tax.ShouldBe(-0.52m);
            var tender = rows[^2];
            tender.TenderTypeCode.ShouldBe(method);
            tender.TenderTypeDesc.ShouldBe(method);
            tender.TenderAmount.ShouldBe(-5.01m);
            tender.TenderAmountConv.ShouldBe(tender.TenderAmount);
            tender.PricePaid.ShouldBe(0);
            tender.Tax.ShouldBe(0);
            tender.ListPrice.ShouldBe(0);
            rows[^1].PricePaid.ShouldBe(-5.01m);
            rows[^1].TenderAmount.ShouldBe(-5.01m);
            rows[^1].TenderTypeCode.ShouldBeEmpty();
            (await Build(fixture.Db, new Source(refund, method: method))).Days.Single().Csv.ShouldBe(preview.Csv);
            (await fixture.Db.PosSalesSubmissions.CountAsync()).ShouldBe(0);
        }

        [TestCase("checkpoint")]
        [TestCase("revision")]
        [TestCase("stock")]
        [TestCase("bytes")]
        [TestCase("mapping")]
        public async Task ManualReconciliationFailsClosedBeforeSavingAConflictingReview(string change)
        {
            await using var fixture = await Database();
            var db = fixture.Db;
            var checkpoint = await db.SquareRefundCheckpoints.SingleAsync(c => c.StoreIntegrationId == 1);
            if (change == "checkpoint") checkpoint.CompletedThroughUtc = End.AddSeconds(-1);
            await db.SaveChangesAsync();
            var first = new SquarePosSalesPreviewResult([1,2], new("CAMDEN", Day, ["CAMDEN"], [], 0),
                5, 0, 0, 1, [], "map", new([], [], 0, 0), "loc", "Europe/London", Start, End, false);
            var calls = 0;
            async Task<SquarePosSalesPreviewResult> Read(CancellationToken ct)
            {
                if (++calls == 1) return first;
                if (change == "revision") { checkpoint.RevisionToken = Guid.NewGuid(); await db.SaveChangesAsync(ct); }
                return change switch
                {
                    "stock" => first with { StockProof = [new("return", "item", new("adjust", "id", "loc", "var", "SOLD", "IN_STOCK", 1, "time"))] },
                    "bytes" => first with { Payload = [2,1] },
                    "mapping" => first with { MappingSha256 = "other" },
                    _ => first
                };
            }
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                PortalSalesReconciliation.ReadCombinedAsync(db, 1, 1, "loc", Day, Clock, Read, default));
            calls.ShouldBe(change == "checkpoint" ? 0 : 2);
            (await db.PipelineRunRecords.AnyAsync()).ShouldBeFalse();
            (await db.PosSalesSubmissions.AnyAsync()).ShouldBeFalse();
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task DailyFileIsAtomicAndNeverReplaysEarlierSales(bool withSale)
        {
            await using var fixture = await Database();
            var refund = Refund("amount");
            await Add(fixture.Db, refund);
            var source = new Source(refund);
            var review = await Build(fixture.Db, source);
            var payment = await source.ReadPaymentAsync("pay", default);
            var data = new SquareLocationSalesDataset
            {
                Location = new Location { Id = "loc" }, orders = [], SeparateAmountRefundOrders = 1,
                paymentsForOrders = [payment with { CreatedAt = Start.AddDays(-2).ToString("O") }],
                refundsForOrders = [refund]
            };
            data.AmountRefundOrderIds.Add("wrong-return");
            Should.Throw<InvalidDataException>(() => SquareDailyRefunds.Match(data, review, [refund], Clock, Day));
            data.AmountRefundOrderIds[0] = refund.OrderId;
            Should.Throw<InvalidDataException>(() => SquareDailyRefunds.Match(data, review, [], Clock, Day));
            Should.Throw<InvalidDataException>(() => SquareDailyRefunds.Match(data, review, [refund, Refund("extra")], Clock, Day));
            Should.Throw<InvalidDataException>(() => SquareDailyRefunds.Match(data, review, [refund with { Status = "PENDING" }], Clock, Day));
            Should.Throw<InvalidDataException>(() => SquareDailyRefunds.Match(data, review with { SourceComplete = false }, [refund], Clock, Day));
            data.refundsForOrders.Single().Id.ShouldBe("amount");
            if (withSale)
            {
                var at = Start.AddHours(3).ToString("O");
                data.orders = [new Order { Id = "today", LocationId = "loc", State = OrderState.Completed,
                    CreatedAt = at, ClosedAt = at, TotalMoney = Money(1000), TotalTaxMoney = Money(0),
                    LineItems = [new OrderLineItem { Uid = "b1", CatalogObjectId = "bagel", Name = "Bagel", Quantity = "1",
                        TotalMoney = Money(1000), BasePriceMoney = Money(1000), TotalTaxMoney = Money(0), TotalDiscountMoney = Money(0) }],
                    Tenders = [new Tender { Id = "today-leg", Type = TenderType.Cash, PaymentId = "cash", AmountMoney = Money(1000) }] }];
                data.paymentsForOrders = data.paymentsForOrders.Append(new Payment { Id = "cash", OrderId = "today",
                    CreatedAt = at, LocationId = "loc", TotalMoney = Money(1000), SourceType = "CASH", Status = "COMPLETED" }).ToArray();
            }
            data.TradingClock = Clock;
            var batch = SquareDailyRefunds.Match(data, review, [refund], Clock, Day);
            var generator = new SquareToFourthCSVGenerator("unused")
            {
                _squareBrandSalesDataset = new SquareBrandSalesDataset
                {
                    allProductVariations = [new CatalogObjectItemVariation { Id = "bagel",
                        ItemVariationData = new CatalogItemVariation { Sku = "B1", ItemId = "i1" } }],
                    allItems = [new CatalogObjectItem { Id = "i1", ItemData = new CatalogItem { CategoryId = "food" } }],
                    allCategories = [new CatalogObjectCategory { Id = "food", CategoryData = new CatalogCategory { Name = "Food" } }]
                }
            };
            generator._squareLocationDatasets.Add(data);
            var destination = new FourthSalesExportContext("loc", new FourthSalesApiStoreConfig
            {
                Active = true, MappingsConfirmed = true, SiteLocationCode = "CAMDEN",
                RevenueCenter = "CAMDEN", RevenueCenterDescription = "Camden", RevenueCenterMappingType = FourthSalesRevenueCenterMappingType.ByStore
            });
            var rows = generator.CreateSalesRows(destination).ToList();
            rows.AddRange(batch.Rows);
            using var stream = new MemoryStream();
            SquarePosSalesPreview.WriteCsv(stream, rows);
            var payload = stream.ToArray();
            SquarePosCsvStructure.Check(payload).ShouldBeEmpty();
            Parse(payload).Length.ShouldBe(withSale ? 10 : 6);
            var prefix = batch.SalesPrefix(payload);
            Parse(prefix).Length.ShouldBe(withSale ? 4 : 0);
            {
                var tender = SquareSalesTenderReconciliation.CheckCsv([data], prefix);
                var detail = SquareSalesDetailReconciliation.CheckCsv([data], prefix);
                var result = batch.Include(SquareDailySalesAudit.Compare([data], prefix, Start, End, tender, detail));
                result.Measures.Single(x => x.Key == "net-tenders").Fourth.ShouldBe(withSale ? 4.99m : -5.01m);
                var groups = PosGatewayGroupManifest.Read(new StringReader(Encoding.UTF8.GetString(payload)));
                SquarePosPayloadPolicy.Review(tender, detail, groups, payload.Length, destination, Day,
                    SquarePosCsvStructure.Check(payload), true).ShouldBeEmpty();
                result.CsvStatus(false, rows.Count, []).ShouldBe(SquareDailyCsvStatus.Reconciled);
                // The portal must accept the exact nightly CSV (including later-day
                // refunds when there are no new sales) and retain the issue-day IDs.
                await Add(fixture.Db, Refund("foreign"), integration: 2);
                await Add(fixture.Db, Refund("yesterday", Start.AddHours(-2), Start.AddHours(2)));
                var read = new SquarePosSalesPreviewResult(payload, groups, rows.Count, 0, 0, 1, [], "map",
                    result, "loc", "Europe/London", Start, End, false, new("Camden", [], [], 0));
                var reads = 0;
                var portal = await PortalSalesReconciliation.ReadCombinedAsync(fixture.Db, 1, 1, "loc", Day, Clock,
                    _ => { reads++; return Task.FromResult(read); }, default);
                reads.ShouldBe(2);
                portal.Payload.ShouldBe(payload);
                portal.Evidence.ShouldBe(result);
                portal.DashboardBasis.Refunds.Single().ShouldBe(new SquareDashboardRefund("return-amount", "pay", 501));
                (await fixture.Db.PosSalesSubmissions.AnyAsync()).ShouldBeFalse();
            }
            payload[^10] ^= 1;
            Should.Throw<InvalidDataException>(() => batch.SalesPrefix(payload));
        }

        [Test]
        public async Task MissingRefundCodeBlocksDailyFileBeforeAnyPartialRefundCanEscape()
        {
            await using var fixture = await Database();
            var refund = Refund("amount");
            await Add(fixture.Db, refund);
            var destination = new FourthSalesExportContext("loc", new FourthSalesApiStoreConfig
            {
                Active = true, MappingsConfirmed = true, SiteLocationCode = "CAMDEN",
                RevenueCenter = "CAMDEN", RevenueCenterDescription = "Camden", RevenueCenterMappingType = FourthSalesRevenueCenterMappingType.ByStore
            });
            var review = await SquareNightlyRefundPreview.BuildAsync(fixture.Db, 1, 1, "seller", destination,
                Clock, Day, Now, new Source(refund), false,
                line => new(line.Uid == "a" ? " " : "valid", "Item " + line.Uid, "Bakery", "Bakery", 1m), default);
            var day = review.Days.Single();
            day.Issues.Single().Code.ShouldBe("MissingProductCode");
            day.Issues.Single().MissingProduct.ShouldBe("Item a");
            day.Csv.ShouldBeNull();
            day.Rows.ShouldBe(0);
            Should.Throw<InvalidDataException>(() => SquareDailyRefunds.Match(
                new SquareLocationSalesDataset(), review, [refund], Clock, Day)).Message.ShouldBe("MissingProductCode");
        }

        [TestCase("sale", "RefundOnlyUnexpectedRow")]
        [TestCase("positive-tender", "RefundOnlyTender")]
        [TestCase("original-reference", "RefundOnlyOriginalCheckReference")]
        public async Task RefundOnlyValidatorRejectsResentSalesAndOtherUnsafeRows(string change, string hold)
        {
            await using var fixture = await Database();
            var refund = Refund("amount");
            await Add(fixture.Db, refund);
            var result = await Build(fixture.Db, new Source(refund));
            var rows = Parse(result.Days.Single().Csv);
            switch (change)
            {
                case "sale": rows[1].TransactionTypeCode = "SALES_ITEM"; break;
                case "positive-tender": rows[^2].TenderAmount = 5.01m; break;
                case "original-reference": rows[1].PrevTransactionCode = "sale"; break;
            }
            using var output = new MemoryStream();
            SquarePosSalesPreview.WriteCsv(output, rows);
            var changed = output.ToArray();
            SquarePosCsvStructure.Check(changed).ShouldBeEmpty();
            SquarePosCsvStructure.CheckRefundOnly(changed).ShouldContain(hold);
        }

        [TestCase("CARD", "CASH", null)]
        [TestCase("CASH", "CASH", "EXTERNAL")]
        [TestCase(null, "CASH", null)]
        [TestCase("EXTERNAL", "OTHER", null)]
        public async Task MissingOrConflictingTenderDoesNotProduceRefundCsv(string method, string tenderMethod, string destination)
        {
            await using var fixture = await Database();
            var refund = Refund("amount") with { DestinationType = destination };
            await Add(fixture.Db, refund);
            var result = await Build(fixture.Db, new Source(refund, method: method, tenderMethod: tenderMethod));
            result.HoldSalesDispatch.ShouldBeTrue();
            result.Days.Single().Issues.Single().Code.ShouldBe("RefundTenderUnverifiedOrUnsupported");
            result.Days.Single().Csv.ShouldBeNull();
            (await fixture.Db.PosSalesSubmissions.CountAsync()).ShouldBe(0);
        }

        [Test]
        public async Task LateCompletionStaysOnTheOriginalRefundDayWithoutCreatingACurrentDayRefund()
        {
            await using var fixture = await Database();
            // Issued just before the cut-off and discovered much later by the pending recheck.
            var refund = Refund("late", Start.AddSeconds(-2), Start.AddSeconds(-1));
            await Add(fixture.Db, refund);
            var result = await Build(fixture.Db, new Source(refund));
            result.SourceComplete.ShouldBeTrue();
            result.HoldSalesDispatch.ShouldBeFalse();
            var group = result.Days.Single();
            group.TradingDate.ShouldBe(Day.AddDays(-1));
            var rows = Parse(group.Csv);
            rows.ShouldAllBe(r => r.TradingDate == "2026-12-01" && r.Time == "03:59:58" && r.CheckCode != "sale");
        }

        [Test]
        public async Task MissingConsentAndAbsentStockNeverProduceANoRestockGuess()
        {
            await using var fixture = await Database();
            var refund = Refund("item", pence: 755);
            await Add(fixture.Db, refund);
            var denied = new Source(refund, itemised: true);
            var missing = await Build(fixture.Db, denied);
            missing.HoldSalesDispatch.ShouldBeTrue();
            missing.Days.Single().Issues.Single().Code.ShouldBe("InventoryConsentRequired");
            denied.Calls.ShouldNotContain("inventory");

            var unresolved = await Build(fixture.Db, new Source(refund, itemised: true), inventory: true);
            unresolved.Days.Single().Issues.Single().Code.ShouldBe("UnverifiedRefundMoneyItemsOrStock");
            unresolved.Days.Single().Csv.ShouldBeNull();

            var restocked = await Build(fixture.Db, new Source(refund, itemised: true)
            {
                Movement = new("a", refund.Id, "loc", "var-a", "RETURNED_BY_CUSTOMER", "IN_STOCK", 1)
            }, inventory: true);
            var rows = Parse(restocked.Days.Single().Csv);
            var line = rows[1];
            line.TransactionTypeCode.ShouldBe("VOID_ITEM");
            line.Qty.ShouldBe("-1");
            line.PricePaid.ShouldBe(-7.55m);
            line.Tax.ShouldBe(-1.26m);
            rows[^2].TenderTypeCode.ShouldBe("CASH");
            rows[^2].TenderAmount.ShouldBe(-7.55m);
            restocked.HoldSalesDispatch.ShouldBeTrue();
        }

        [Test]
        public async Task SettledReturnRequiresTwoCompleteMatchingReadsForSkip()
        {
            await using var fixture = await Database();
            var refund = Refund("item", pence: 755);
            await Add(fixture.Db, refund);
            var move = new SquareRefundStockMovement("a", refund.Id, "loc", "var-a", "SOLD",
                "RETURNED_BY_CUSTOMER", 1, Now.AddMinutes(-30).ToString("O"));
            var source = new Source(refund, itemised: true) { Movement = move };
            var result = await Build(fixture.Db, source, inventory: true);
            source.Calls.Count(c => c == "inventory").ShouldBe(2);
            var line = Parse(result.Days.Single().Csv)[1];
            line.TransactionTypeCode.ShouldBe("VOID_ERROR");
            line.Qty.ShouldBe("0");

            var stock = move with { AdjustmentId = "b", FromState = "RETURNED_BY_CUSTOMER", ToState = "IN_STOCK" };
            foreach (var bad in new SquareRefundStockMovement[][]
            {
                [], [move, move], [move, stock], [move with { AdjustmentId = "other" }]
            })
            {
                var changed = new Source(refund, itemised: true) { Movement = move, SecondRead = bad };
                (await Build(fixture.Db, changed, inventory: true)).Days.Single().Csv.ShouldBeNull();
            }
            foreach (var invalid in new[]
            {
                move with { CreatedAt = null }, move with { CreatedAt = Now.AddMinutes(-29).ToString("O") },
                move with { RefundId = "other" }, move with { LocationId = "other" }, move with { VariationId = "other" },
                move with { Quantity = 2 }, move with { FromState = "IN_STOCK" }, move with { AdjustmentId = "" }
            })
            {
                var held = await Build(fixture.Db, new Source(refund, itemised: true) { Movement = invalid }, inventory: true);
                held.Days.Single().Csv.ShouldBeNull();
                held.HoldSalesDispatch.ShouldBeTrue();
            }
        }

        [Test]
        public async Task MixedReturnMatchesByVariationNotPageOrderAndHoldsEveryRowOnConflict()
        {
            await using var fixture = await Database();
            var refund = Refund("mixed", pence: 1140);
            await Add(fixture.Db, refund);
            var a = new SquareRefundStockMovement("a", refund.Id, "loc", "var-a", "SOLD",
                "RETURNED_BY_CUSTOMER", 1, refund.UpdatedAt);
            var aStock = a with { AdjustmentId = "stock", FromState = "RETURNED_BY_CUSTOMER",
                ToState = "IN_STOCK", Reason = "RETURNED" };
            var b = a with { AdjustmentId = "b", VariationId = "var-b" };
            Task<SquareNightlyRefundResult> Run(params SquareRefundStockMovement[] moves) =>
                Build(fixture.Db, new Source(refund, itemised: true)
                    { Mixed = true, FirstRead = moves, SecondRead = moves.Reverse().ToArray() }, inventory: true);
            var rows = Parse((await Run(aStock, b, a)).Days.Single().Csv);
            var restocked = rows.Single(x => x.TransactionTypeCode == "VOID_ITEM");
            restocked.SalesItemPLU.ShouldBe("PLU-a");
            restocked.Qty.ShouldBe("-1");
            restocked.PricePaid.ShouldBe(-7.55m);
            var skipped = rows.Single(x => x.TransactionTypeCode == "VOID_ERROR");
            skipped.SalesItemPLU.ShouldBe("PLU-b");
            skipped.Qty.ShouldBe("0");
            skipped.PricePaid.ShouldBe(-3.85m);
            rows.Single(x => x.TransactionTypeCode == "TENDER").TenderAmount.ShouldBe(-11.40m);
            foreach (var invalid in new[] { b with { Reason = "RETURNED" }, b with { AdjustmentId = a.AdjustmentId },
                b with { Quantity = 0.5m }, b with { CreatedAt = "missing" }, b with { VariationId = "var-c" } })
                (await Run(a, aStock, invalid)).Days.Single().Csv.ShouldBeNull();
            (await Run(a, aStock)).Days.Single().Csv.ShouldBeNull();
            (await Run(a, aStock with { Reason = "RECOUNT" }, b)).Days.Single().Csv.ShouldBeNull();
        }

        [Test]
        public async Task LateStockInFlagsOnlyTheDeliveredDayWithoutChangingIt()
        {
            await using var fixture = await Database();
            var db = fixture.Db;
            var refund = Refund("item", pence: 755);
            await Add(db, refund);
            var move = new SquareRefundStockMovement("a", refund.Id, "loc", "var-a", "SOLD",
                "RETURNED_BY_CUSTOMER", 1, Start.AddHours(9).ToString("O"));
            var stable = new Source(refund, itemised: true) { Movement = move };
            var result = await Build(db, stable, inventory: true);
            var day = result.Days.Single();
            day.Csv.ShouldNotBeNull();
            var hash = new string('A', 64);
            var submission = new PosSalesSubmission
            {
                BrandId = 1, StoreIntegrationId = 1, SquareLocationId = "loc", FourthSiteCode = "CAMDEN",
                TradingDate = Day, Status = "HeldBeforeSend", PayloadSha256 = hash, ClaimedAtUtc = Now,
                GatewayOrigin = "https://example.invalid", FileName = "never-send.csv", RowCount = 8
            };
            db.PosSalesSubmissions.Add(submission);
            db.PipelineEventLogs.Add(new PipelineEventLog
            {
                BrandId = 1, StoreIntegrationId = 1, SquareLocationId = "loc", FourthLocationCode = "CAMDEN",
                DataType = SquareDailySalesDispatchReview.Kind, EventType = SquareDailySalesDispatchReview.SnapshotEvent,
                Status = "Preview", TransactionDate = Day.ToDateTime(TimeOnly.MinValue),
                WhenCreatedUTC = Now.AddMinutes(-1),
                DetailsJson = JsonSerializer.Serialize(new { PayloadSha256 = hash,
                    InferredSkips = new[] { new SquareInferredSkip(refund.Id, refund.OrderId, "var-a", "a", 1) } })
            });
            await db.SaveChangesAsync();
            var changed = new Source(refund, itemised: true) { Movement = move with { ToState = "IN_STOCK" } };
            Task<IReadOnlyList<DateOnly>> Check(Source source, int days = 1, int brand = 1) =>
                SquareLateRestockReview.CheckAsync(db, brand, 1, "loc", Day.AddDays(days), source, default);
            (await Check(changed)).ShouldBeEmpty();
            submission.Status = "FileReceived";
            db.PipelineEventLogs.Add(new PipelineEventLog
            {
                BrandId = 1, StoreIntegrationId = 1, SquareLocationId = "loc", FourthLocationCode = "CAMDEN",
                DataType = SquareDailySalesDispatchReview.Kind, EventType = SquareDailySalesDispatchReview.SnapshotEvent,
                Status = "Preview", TransactionDate = Day.ToDateTime(TimeOnly.MinValue), WhenCreatedUTC = Now.AddMinutes(1),
                DetailsJson = JsonSerializer.Serialize(new { PayloadSha256 = hash, InferredSkips = Array.Empty<SquareInferredSkip>() })
            });
            await db.SaveChangesAsync();
            (await Check(changed, brand: 2)).ShouldBeEmpty();
            (await Check(changed, days: 8)).ShouldBeEmpty();
            changed.Calls.ShouldBeEmpty();
            (await Check(stable)).ShouldBeEmpty();
            (await Check(changed, days: 7)).Single().ShouldBe(Day);
            db.ChangeTracker.HasChanges().ShouldBeFalse();
            (await db.PosSalesSubmissions.AsNoTracking().SingleAsync()).Status.ShouldBe("FileReceived");
        }

        [Test]
        public async Task WrongStoreDoesNotReadSquareAndEmptyVerifiedDayDoesNotHoldSales()
        {
            await using var fixture = await Database();
            var refund = Refund("other");
            await Add(fixture.Db, refund, integration: 2);
            var source = new Source(refund);
            (await Build(fixture.Db, source, merchant: "other-merchant")).SourceComplete.ShouldBeFalse();
            var result = await Build(fixture.Db, source);
            result.SourceComplete.ShouldBeTrue();
            result.HoldSalesDispatch.ShouldBeFalse();
            result.Days.ShouldBeEmpty();
            source.Calls.ShouldBeEmpty();
        }

        [Test]
        public async Task ChangedRefundOrPendingSiblingCannotYieldAPartialRefundPayload()
        {
            await using var fixture = await Database();
            var refund = Refund("cleared");
            await Add(fixture.Db, refund);
            await Add(fixture.Db, Refund("pending") with { Status = "PENDING" });
            var sourceChanged = await Build(fixture.Db, new Source(refund with { AmountMoney = Money(600) }));
            sourceChanged.Days.Single().Issues.Select(x => x.Code).ShouldBe(["RefundSnapshotChangedOrUnavailable", "RefundStillPending"]);
            var partial = await Build(fixture.Db, new Source(refund));
            partial.Days.Single().Plans.Count.ShouldBe(1);
            partial.Days.Single().Csv.ShouldBeNull();
            partial.HoldSalesDispatch.ShouldBeTrue();
        }

        [Test]
        public async Task IncompleteCheckpointHoldsBeforeAnyVendorRead()
        {
            await using var fixture = await Database();
            var refund = Refund("uncertain");
            await Add(fixture.Db, refund);
            var checkpoint = await fixture.Db.SquareRefundCheckpoints.SingleAsync(x => x.StoreIntegrationId == 1);
            checkpoint.CompletedThroughUtc = End.AddSeconds(-1);
            await fixture.Db.SaveChangesAsync();
            var source = new Source(refund);
            var result = await Build(fixture.Db, source);
            result.SourceComplete.ShouldBeFalse();
            result.HoldSalesDispatch.ShouldBeTrue();
            source.Calls.ShouldBeEmpty();
        }

        [TestCase("modern", false)]
        [TestCase("repeated-cursor", true)]
        [TestCase("cross-location", true)]
        [TestCase("legacy", true)]
        public async Task InventoryTransportUsesScopedReadAndRequiresThePinnedSquareSchema(string mode, bool reject)
        {
            var refund = Refund("item", pence: 755);
            var handler = new InventoryEndpoint(mode);
            using var source = new SquareNightlyRefundReadSource("fixture-access", "loc", true, handler);
            var returned = await new Source(refund, itemised: true).ReadOrderAsync(refund.OrderId, default);
            if (reject)
                await Should.ThrowAsync<InvalidOperationException>(() => source.ReadStockAsync(refund, returned, default));
            else
            {
                var moves = await source.ReadStockAsync(refund, returned, default);
                moves.Single().ShouldBe(new SquareRefundStockMovement("adj", "item", "loc", "var-a", "SOLD", "IN_STOCK", 1,
                    SourceRefundId: "item"));
            }
            handler.Requests.ShouldBe(2);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task CamdenRetailReplayLinksShortRefundIdAndKeepsStockDispositionStrict(bool restock)
        {
            var refund = Refund("pay_native-refund", pence: 755);
            var orderFixtures = new Source(refund, itemised: true);
            var returned = (await orderFixtures.ReadOrderAsync(refund.OrderId, default)) with
            {
                Refunds = [OrderRefund("pay")]
            };
            // Both live Camden cases had a returned-item movement. Only one had the
            // additional matching stock-in movement, which arrived on a later page.
            var returnedMovement = StockAdjustment("returned", "native-refund", "SOLD", "RETURNED_BY_CUSTOMER");
            var unrelatedMovement = StockAdjustment("unrelated", "other-native-refund", "RETURNED_BY_CUSTOMER", "IN_STOCK");
            var stockIn = StockAdjustment("restocked", "native-refund", "RETURNED_BY_CUSTOMER", "IN_STOCK");
            var handler = new InventoryEndpoint("fixture", [returnedMovement],
                restock ? [unrelatedMovement, stockIn] : [unrelatedMovement]);
            using var source = new SquareNightlyRefundReadSource("fixture-access", "loc", true, handler);
            var movements = await source.ReadStockAsync(refund, returned, default);
            handler.Requests.ShouldBe(2);
            movements.Select(m => m.AdjustmentId).ShouldBe(restock ? ["returned", "restocked"] : ["returned"]);
            movements.ShouldAllBe(m => m.RefundId == refund.Id);

            var payment = await orderFixtures.ReadPaymentAsync(refund.PaymentId, default);
            var original = await orderFixtures.ReadOrderAsync(payment.OrderId, default);
            if (!restock)
                Should.Throw<InvalidOperationException>(() => SquareFourthRefundPlan.Build("loc", Clock,
                    refund, payment, original, returned, movements, []));
            var plan = SquareFourthRefundPlan.Build("loc", Clock, refund, payment, original, returned, movements,
                restock ? [] : [new SquareRefundSkipRestockEvidence(refund.Id, "loc", "a")]);
            plan.Lines.Single().TransactionTypeCode.ShouldBe(restock ? "VOID_ITEM" : "VOID_ERROR");
            plan.Lines.Single().Quantity.ShouldBe(restock ? -1m : 0m);
            plan.Lines.Single().PaidPence.ShouldBe(-755);
        }

        [TestCase(null)]
        [TestCase("short")]
        public async Task UnattributedStockInOnLastPagePreventsAutomaticSkip(string reference)
        {
            var refund = Refund("item_short", pence: 755);
            var returned = await new Source(refund, itemised: true).ReadOrderAsync(refund.OrderId, default);
            var handler = new InventoryEndpoint("fixture",
                [StockAdjustment("return", refund.Id, "SOLD", "RETURNED_BY_CUSTOMER")],
                [StockAdjustment("stock", reference, "RETURNED_BY_CUSTOMER", "IN_STOCK")]);
            using var source = new SquareNightlyRefundReadSource("fixture-access", "loc", true, handler);
            await Should.ThrowAsync<InvalidOperationException>(() => source.ReadStockAsync(refund, returned, default));
            handler.Requests.ShouldBe(2);
        }

        [TestCase("RETURNED", false)]
        [TestCase("RECOUNT", true)]
        [TestCase("CUSTOM", true)]
        [TestCase("SALE", true)]
        public async Task InventoryReasonMayContradictButNeverReplaceLinkedEvidence(string reason, bool reject)
        {
            var refund = Refund("item", pence: 755);
            var returned = await new Source(refund, itemised: true).ReadOrderAsync(refund.OrderId, default);
            var adjustment = StockAdjustment("stock", refund.Id, "RETURNED_BY_CUSTOMER", "IN_STOCK")
                .Replace("\"quantity\":", "\"reason_id\":{\"type\":\"" + reason + "\"},\"quantity\":");
            var handler = new InventoryEndpoint("fixture", [], [adjustment]);
            using var source = new SquareNightlyRefundReadSource("fixture-access", "loc", true, handler);
            if (reject)
                await Should.ThrowAsync<InvalidOperationException>(() => source.ReadStockAsync(refund, returned, default));
            else
                (await source.ReadStockAsync(refund, returned, default)).Single().Reason.ShouldBe("RETURNED");
        }

        [TestCase("missing-reference", false)]
        [TestCase("wrong-tender", true)]
        [TestCase("wrong-refund-location", true)]
        [TestCase("wrong-refund-amount", true)]
        [TestCase("ambiguous-reference", true)]
        [TestCase("matched-alias-wrong-location", true)]
        public async Task InventoryRejectsUnprovedOrConflictingRefundAliases(string mode, bool reject)
        {
            var refund = Refund("pay_native-refund", pence: 755);
            var returned = (await new Source(refund, itemised: true).ReadOrderAsync(refund.OrderId, default)) with
            {
                Refunds = mode switch
                {
                    "missing-reference" => [],
                    "wrong-tender" => [OrderRefund("other-pay")],
                    "wrong-refund-location" => [OrderRefund("pay") with { LocationId = "other" }],
                    "wrong-refund-amount" => [OrderRefund("pay") with { AmountMoney = Money(754) }],
                    "ambiguous-reference" => [OrderRefund("pay"), OrderRefund("other-pay")],
                    _ => [OrderRefund("pay")]
                }
            };
            var unlinked = StockAdjustment("unlinked", null, "RETURNED_BY_CUSTOMER", "IN_STOCK");
            var shortId = StockAdjustment("adjustment", "native-refund", "RETURNED_BY_CUSTOMER", "IN_STOCK",
                mode == "matched-alias-wrong-location" ? "elsewhere" : "loc");
            var handler = new InventoryEndpoint("fixture", [], [unlinked, shortId]);
            using var source = new SquareNightlyRefundReadSource("fixture-access", "loc", true, handler);
            if (reject)
                await Should.ThrowAsync<InvalidOperationException>(() => source.ReadStockAsync(refund, returned, default));
            else
                (await source.ReadStockAsync(refund, returned, default)).ShouldBeEmpty();
            handler.Requests.ShouldBe(mode == "missing-reference" || mode == "matched-alias-wrong-location" ? 2 : 0);
        }

        private static Refund OrderRefund(string tender) => new()
        { Id = "native-refund", TenderId = tender, LocationId = "loc", Reason = "QA", AmountMoney = Money(755),
            Status = RefundStatus.FromCustom("APPROVED") };

        private static string StockAdjustment(string id, string refundId, string from, string to, string location = "loc") =>
            JsonSerializer.Serialize(new { type = "ADJUSTMENT", adjustment = new { id, refund_id = refundId,
                from_location_id = "loc", to_location_id = location, catalog_object_id = "var-a",
                from_state = from, to_state = to, quantity = "1" } });

        private sealed class InventoryEndpoint(string mode, string[] firstPage = null, string[] secondPage = null) : HttpMessageHandler
        {
            public int Requests { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Requests++;
                request.Method.ShouldBe(HttpMethod.Post);
                request.RequestUri.AbsoluteUri.ShouldBe("https://connect.squareup.com/v2/inventory/changes/batch-retrieve");
                request.Headers.Authorization.Parameter.ShouldBe("fixture-access");
                request.Headers.GetValues("Square-Version").Single().ShouldBe("2026-11-18");
                using var doc = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                doc.RootElement.GetProperty("location_ids")[0].GetString().ShouldBe("loc");
                doc.RootElement.GetProperty("catalog_object_ids")[0].GetString().ShouldBe("var-a");
                doc.RootElement.GetProperty("types")[0].GetString().ShouldBe("ADJUSTMENT");
                doc.RootElement.TryGetProperty("updated_before", out _).ShouldBeFalse();
                doc.RootElement.GetProperty("limit").GetInt32().ShouldBe(1000);
                if (Requests == 2) doc.RootElement.GetProperty("cursor").GetString().ShouldBe("next");
                var adjustment = """{"type":"ADJUSTMENT","adjustment":{"id":"adj","refund_id":"item","from_location_id":"loc","to_location_id":"loc","catalog_object_id":"var-a","from_state":"SOLD","to_state":"IN_STOCK","quantity":"1"}}""";
                var extraTransfer = """{"type":"ADJUSTMENT","adjustment":{"id":"other","from_location_id":"loc","to_location_id":"elsewhere","catalog_object_id":"var-a","from_state":"IN_STOCK","to_state":"IN_STOCK","quantity":"1"}}""";
                var body = (Requests, mode) switch
                {
                    (1, "fixture") => "{\"changes\":[" + string.Join(',', firstPage) + "],\"cursor\":\"next\"}",
                    (_, "fixture") => "{\"changes\":[" + string.Join(',', secondPage) + "]}",
                    (1, _) or (_, "repeated-cursor") => """{"changes":[],"cursor":"next"}""",
                    (_, "cross-location") => "{\"changes\":[" + adjustment.Replace("\"to_location_id\":\"loc\"", "\"to_location_id\":\"elsewhere\"") + "]}",
                    (_, "legacy") => "{\"changes\":[" + adjustment.Replace("\"from_location_id\":\"loc\",\"to_location_id\":\"loc\"", "\"location_id\":\"loc\"") + "]}",
                    _ => "{\"changes\":[" + extraTransfer + "," + adjustment + "]}"
                };
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }
        }

        private static Task<SquareNightlyRefundResult> Build(FourthPipelineContext db, Source source,
            string merchant = "seller", bool inventory = false) => SquareNightlyRefundPreview.BuildAsync(db, 1, 1, merchant,
            new FourthSalesExportContext("loc", new FourthSalesApiStoreConfig
            {
                Active = true, MappingsConfirmed = true, SiteLocationCode = "CAMDEN",
                RevenueCenter = "CAMDEN", RevenueCenterDescription = "Camden", RevenueCenterMappingType = FourthSalesRevenueCenterMappingType.ByStore
            }), Clock, Day, Now, source, inventory,
            line => new("PLU-" + line.Uid, "Item " + line.Uid, "Bakery", "Bakery", line.BasePriceMoney.Amount.Value / 100m), default);

        private static TransactionDatasetRow[] Parse(byte[] bytes)
        {
            using var csv = new CsvReader(new StringReader(Encoding.UTF8.GetString(bytes)), CultureInfo.InvariantCulture);
            return csv.GetRecords<TransactionDatasetRow>().ToArray();
        }

        private static async Task<Fixture> Database()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            db.Brands.AddRange(new Brand { Id = 1, Active = true }, new Brand { Id = 2, Active = true });
            db.Stores.AddRange(new Store { Id = 1, BrandId = 1, Active = true }, new Store { Id = 2, BrandId = 2, Active = true });
            db.StoreIntegrations.AddRange(new StoreIntegration { Id = 1, StoreId = 1, Active = true },
                new StoreIntegration { Id = 2, StoreId = 2, Active = true });
            db.SquareStoreConfigs.Add(new SquareStoreConfig { StoreIntegrationId = 1, LocationId = "loc", Active = true });
            db.SquareRefundCheckpoints.AddRange(
                new SquareRefundCheckpoint { StoreIntegrationId = 1, BrandId = 1, SquareMerchantId = "seller",
                    SquareLocationId = "loc", CompletedThroughUtc = End },
                new SquareRefundCheckpoint { StoreIntegrationId = 2, BrandId = 2, SquareMerchantId = "other-seller",
                    SquareLocationId = "other-location", CompletedThroughUtc = End });
            await db.SaveChangesAsync();
            return new(connection, db);
        }

        private sealed record Fixture(SqliteConnection Connection, FourthPipelineContext Db) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync() { await Db.DisposeAsync(); await Connection.DisposeAsync(); }
        }

        private static async Task Add(FourthPipelineContext db, PaymentRefund refund, int integration = 1)
        {
            db.SquareRefundObservations.Add(new SquareRefundObservation
            {
                StoreIntegrationId = integration, RefundId = refund.Id, OrderId = refund.OrderId, PaymentId = refund.PaymentId,
                MinorUnits = refund.AmountMoney.Amount.Value, Currency = "GBP", Status = refund.Status,
                SquareCreatedAtUtc = DateTimeOffset.Parse(refund.CreatedAt).UtcDateTime,
                SquareUpdatedAtUtc = DateTimeOffset.Parse(refund.UpdatedAt).UtcDateTime, LastCheckedAtUtc = Now,
                FirstCompletionObservedAtUtc = refund.Status == "COMPLETED" ? Now : null
            });
            await db.SaveChangesAsync();
        }

        private static PaymentRefund Refund(string id, DateTime? created = null, DateTime? updated = null, long pence = 501) => new()
        {
            Id = id, Status = "COMPLETED", LocationId = "loc", PaymentId = "pay", OrderId = "return-" + id,
            AmountMoney = Money(pence), CreatedAt = (created ?? Start.AddHours(8)).ToString("O"),
            UpdatedAt = (updated ?? Start.AddHours(9)).ToString("O")
        };

        private static Money Money(long pence) => new() { Currency = Currency.Gbp, Amount = pence };

        private sealed class Source(PaymentRefund refund, bool itemised = false, string method = "CASH", string tenderMethod = null) : ISquareNightlyRefundSource
        {
            public List<string> Calls { get; } = [];
            public SquareRefundStockMovement Movement { get; init; }
            public bool Mixed { get; init; }
            public SquareRefundStockMovement[] FirstRead { get; init; }
            public SquareRefundStockMovement[] SecondRead { get; init; }
            public Task<PaymentRefund> ReadRefundAsync(string id, CancellationToken ct)
            { Calls.Add("refund:" + id); return Task.FromResult(refund); }
            public Task<Payment> ReadPaymentAsync(string id, CancellationToken ct)
            {
                Calls.Add("payment:" + id);
                return Task.FromResult(new Payment { Id = "pay", OrderId = "sale", LocationId = "loc", Status = "COMPLETED",
                    SourceType = method, TotalMoney = Money(1835) });
            }
            public Task<Order> ReadOrderAsync(string id, CancellationToken ct)
            {
                Calls.Add("order:" + id);
                if (id == "sale")
                    return Task.FromResult(new Order
                    {
                        Id = id, LocationId = "loc", State = OrderState.Completed, ClosedAt = Start.AddDays(-2).ToString("O"),
                        TotalMoney = Money(1835), Tenders = [new Tender { Type = TenderType.FromCustom(tenderMethod ?? method ?? "OTHER"),
                            PaymentId = "pay", AmountMoney = Money(1835) }],
                        LineItems = [Item("a", 755, 126), Item("b", 385, 64), Item("c", 695, 0)]
                    });
                return Task.FromResult(new Order
                {
                    Id = id, LocationId = "loc", State = OrderState.Completed, Returns = [new OrderReturn { SourceOrderId = "sale",
                        ReturnLineItems = Mixed
                            ? [new() { ItemType = OrderLineItemItemType.Item, CatalogObjectId = "var-a", SourceLineItemUid = "a",
                                Quantity = "1", TotalMoney = Money(755), TotalTaxMoney = Money(126) },
                               new() { ItemType = OrderLineItemItemType.Item, CatalogObjectId = "var-b", SourceLineItemUid = "b",
                                Quantity = "1", TotalMoney = Money(385), TotalTaxMoney = Money(64) }]
                            : itemised
                            ? [new() { ItemType = OrderLineItemItemType.Item, CatalogObjectId = "var-a", SourceLineItemUid = "a",
                                Quantity = "1", TotalMoney = Money(755), TotalTaxMoney = Money(126) }]
                            : [new() { ItemType = OrderLineItemItemType.CustomAmount, Quantity = "1", TotalMoney = Money(501) }] }]
                });
            }
            public Task<IReadOnlyList<SquareRefundStockMovement>> ReadStockAsync(PaymentRefund current, Order returned, CancellationToken ct)
            {
                Calls.Add("inventory");
                return Task.FromResult<IReadOnlyList<SquareRefundStockMovement>>(
                    Calls.Count(c => c == "inventory") > 1 && SecondRead != null ? SecondRead : FirstRead ?? (Movement == null ? [] : [Movement]));
            }
            private static OrderLineItem Item(string uid, long pence, long tax) => new()
            {
                Uid = uid, Quantity = "1", CatalogObjectId = "var-" + uid, TotalMoney = Money(pence),
                BasePriceMoney = Money(pence), TotalTaxMoney = Money(tax)
            };
        }
    }
}
