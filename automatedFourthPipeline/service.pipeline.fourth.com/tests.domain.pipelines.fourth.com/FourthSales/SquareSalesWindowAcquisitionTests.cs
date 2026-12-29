using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using com.fourth.pipeline.pos;
using domain.pipeline.fourth.com.Enums;
using domain.pipeline.fourth.com.Services.Square;
using NUnit.Framework;
using Shouldly;
using Square;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    [TestFixture]
    public class SquareSalesWindowAcquisitionTests
    {
        [TestCase(null)]
        [TestCase("missing")]
        [TestCase("future-category")]
        [TestCase("corrected")]
        [TestCase("wrong-sku")]
        [TestCase("wrong-store")]
        [TestCase("wrong-seller")]
        [TestCase("wrong-parent")]
        [TestCase("wrong-version")]
        [TestCase("ambiguous")]
        [TestCase("temporary-failure")]
        [TestCase("batch-recovered")]
        [TestCase("batch-future")]
        [TestCase("batch-wrong-id")]
        [TestCase("batch-ambiguous")]
        [TestCase("batch-deleted")]
        [TestCase("batch-errors")]
        [TestCase("forbidden")]
        [TestCase("throttled")]
        [TestCase("list-down")]
        public async Task ClosedSalesResolveCatalogueByVersionOrHoldWithoutChangingTender(string fault)
        {
            var day = new DateOnly(2026, 12, 8);
            var clock = new SquareSalesTradingClock("Europe/London");
            var window = clock.Window(day);
            const string time = "2026-12-08T09:00:00Z";
            object M(int amount) => new { amount, currency = "GBP" };
            object Variation(long version, string sku) => new { id = "variation", version, type = "ITEM_VARIATION",
                item_variation_data = new { item_id = "parent", sku } };
            object Parent(long version, string category) => new { id = "parent", version, type = "ITEM",
                item_data = new { reporting_category = new { id = category } } };
            object Category(string id, long version, string name) => new { id, version, type = "CATEGORY",
                category_data = new { name } };
            object Line(string uid, long version) => new { uid, name = "Same product", quantity = "1",
                catalog_object_id = "variation", catalog_version = version, total_money = M(100),
                total_tax_money = M(0), base_price_money = M(100), total_discount_money = M(0) };
            var order = new { id="test-check", location_id="store", state="COMPLETED", created_at=time, closed_at=time,
                total_money=M(300), total_tax_money=M(0), total_tip_money=M(0), total_discount_money=M(0),
                tenders=new[] { new { id="tender", payment_id="payment", type="CASH", amount_money=M(300) } },
                line_items=new[] { Line("one", 100), Line("two", 200), Line("three", 100) } };
            var pay = new { id="payment", order_id="test-check", location_id="store", status="COMPLETED",
                created_at=time, amount_money=M(300), total_money=M(300), tip_money=M(0), source_type="CASH" };
            bool missingGroup = fault is "corrected" or "ambiguous" || fault?.StartsWith("wrong-") == true;
            var history = new List<string>();
            using var http = new HttpClient(new SquareStub(request =>
            {
                var path = request.RequestUri.AbsolutePath;
                if (path == "/v2/team-members/search") return Task.FromResult(Json(new { team_members = Array.Empty<object>() }));
                if (path == "/v2/catalog/list") return Task.FromException<HttpResponseMessage>(new HttpRequestException("lost list"));
                if (path == "/v2/orders/search") return Task.FromResult(Json(new {orders=new[] { order }}));
                if (path == "/v2/payments") return Task.FromResult(Json(new { payments=new[] { pay }}));
                if (path == "/v2/refunds") return Task.FromResult(Json(new { refunds=Array.Empty<object>() }));
                request.RequestUri.Host.ShouldBe("connect.squareup.com");
                request.Headers.Authorization?.Parameter.ShouldBe("fixture");
                if (path == "/v2/catalog/batch-retrieve")
                {
                    history.Add("batch");
                    request.Method.ShouldBe(HttpMethod.Post);
                    using var body=JsonDocument.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                    body.RootElement.GetProperty("object_ids").EnumerateArray().Single().GetString().ShouldBe("old-cat");
                    body.RootElement.GetProperty("catalog_version").GetInt64().ShouldBe(100);
                    var good = Category("old-cat", 90, "Food Extra");
                    return Task.FromResult(fault switch
                    {
                        "batch-recovered" => Json(new { objects = new[] { good } }),
                        "batch-future" => Json(new { objects = new[] { Category("old-cat", 101, "Future") } }),
                        "batch-wrong-id" => Json(new { objects = new[] { Category("other", 90, "Wrong") } }),
                        "batch-ambiguous" => Json(new { objects = new[] { good, good } }),
                        "batch-deleted" => Json(new { objects = new [] { new { type="CATEGORY", id="old-cat", version=90, is_deleted=true, category_data=new { name="Food" } } } }),
                        "batch-errors" => Json(new { objects = new[] { good }, errors = new[] { new { code = "INTERNAL_SERVER_ERROR" } } }),
                        _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    });
                }
                var old = request.RequestUri.Query.Contains("catalog_version=100");
                history.Add(path + (old ? "-100" : "-200"));
                if (path.EndsWith("/variation"))
                {
                    var version = old ? 100 : 200;
                    return Task.FromResult(Json(new { @object=Variation(version, old ? "old-sku" : "new-sku"),
                        related_objects = new object[] { old && missingGroup
                            ? new { id="parent", version, type="ITEM", item_data=new { categories = fault == "ambiguous"
                                ? new[] { new { id="one" }, new { id="two" } } : [] } }
                            : Parent(version, old ? "old-cat" : "new-cat") } }));
                }
                if (path.EndsWith("/old-cat") && fault != null && fault != "list-down")
                    return Task.FromResult(fault == "future-category"
                        ? Json(new { @object = Category("old-cat", 101, "Future group") })
                        : new HttpResponseMessage(fault switch {
                            "missing" => HttpStatusCode.NotFound, "forbidden" => HttpStatusCode.Forbidden,
                            "throttled" => HttpStatusCode.TooManyRequests, _ => HttpStatusCode.ServiceUnavailable }));
                return Task.FromResult(Json(new { @object=old ? Category("old-cat",90,"Hot Drinks") : Category("new-cat",190,"Cold Drinks") }));
            }));
            var generator=new SquareToFourthCSVGenerator("fixture","https://connect.squareup.com",http)
            {
                _squareBrandSalesDataset=new SquareBrandSalesDataset { allProductVariations = [
                    new CatalogObjectItemVariation { Id="variation", Version=300, ItemVariationData=new CatalogItemVariation { ItemId="present", Sku="current-sku" } }],
                    allItems=[new CatalogObjectItem { Id="present", Version=300, ItemData=new CatalogItem { CategoryId="present-cat" } }],
                    allCategories=[new CatalogObjectCategory { Id="present-cat", Version=300, CategoryData=new CatalogCategory { Name="Current group" } }],
                    allEmployees=[] }
            };
            if (fault == "list-down")
            {
                await generator.GatherDataForBrand(allowHistoricalFallback: true);
                generator._squareBrandSalesDataset.HistoricalLookupOnly.ShouldBeTrue();
                generator._squareBrandSalesDataset.allItems.ShouldBeEmpty();
            }
            generator._squareBrandSalesDataset.CategoryCorrection = new(
                fault == "wrong-seller" ? "other" : "seller", fault == "wrong-store" ? "other" : "store",
                fault == "wrong-parent" ? "other" : "parent", "variation", fault == "wrong-version" ? 99 : 100,
                fault == "wrong-sku" ? "other" : "old-sku", "Reviewed");
            var result=await generator.GatherDataForLocation(window.StartUtc,window.EndUtc,
                new Location {Id="store", MerchantId="seller", Timezone="Europe/London"},clock);
            result.DataGatherResult.ShouldBe(DataGatherResult.Complete, result.Exception?.ToString());
            var mapping=SquareExportTestMapping.For(generator,"UNIT");
            var rows=generator.CreateSalesRows(mapping).ToArray();
            var sales=rows.Where(x=>x.TransactionTypeCode==TransactionTypeCodes.SALES_ITEM).ToArray();
            var expected = fault switch {
                null or "list-down" => "Hot Drinks", "corrected" => "Reviewed", "batch-recovered" => "Food Extra",
                _ => SquareSalesCategory.Unclassified };
            sales.Select(x=>x.MajorGroupDesc).ShouldBe(new[] { expected, "Cold Drinks", expected });
            sales[1].SalesItemPLU.ShouldBe("new-sku");
            if (fault==null) sales[0].SalesItemPLU.ShouldBe("old-sku");
            rows.Single(x=>x.TransactionTypeCode==TransactionTypeCodes.TENDER).TenderAmount.ShouldBe(3m);
            history.Count(x=>x.EndsWith("/variation-100")).ShouldBe(1);
            history.Count(x => x != "batch").ShouldBe(missingGroup ? 3 : 4);
            history.Count(x => x == "batch").ShouldBe(fault == "temporary-failure" || fault?.StartsWith("batch-") == true ? 1 : 0);
            using var csv=new MemoryStream();
            SquarePosSalesPreview.WriteCsv(csv,rows);
            var bytes=csv.ToArray();
            using var reader=new StringReader(System.Text.Encoding.UTF8.GetString(bytes));
            var groups=PosGatewayGroupManifest.Read(reader);
            groups.UnclassifiedRows.ShouldBe(expected == SquareSalesCategory.Unclassified ? 2 : 0);
            var holds=SquarePosPayloadPolicy.Review(
                SquareSalesTenderReconciliation.CheckCsv(generator._squareLocationDatasets,bytes),
                SquareSalesDetailReconciliation.CheckCsv(generator._squareLocationDatasets,bytes),
                groups,bytes.Length,mapping,day,SquarePosCsvStructure.Check(bytes),true);
            holds.Contains("GroupClassification").ShouldBe(expected == SquareSalesCategory.Unclassified);
            if (fault is "batch-recovered" or "list-down") holds.ShouldBeEmpty();
        }

        [Test, Explicit("Requires the privately saved Square Production order response and matching historical preview CSV.")]
        public async Task ReplaysActualPipelineLondonFullCompThroughTheCsvWriter()
        {
            const string orderId = "dKVI2XAeKxsbb1GEGNORCFhPv9OZY", lineId = "pgYAmGdfAY52myJ4ZgOnPB",
                locationId = "LCHAV2HR43WPG", modifierId = "WTWMVT2NHH3TQEUJRPSKJDCV";
            var orderPath = Environment.GetEnvironmentVariable("FOURTH_QA_COMP_ORDER_RESPONSE");
            var csvPath = Environment.GetEnvironmentVariable("FOURTH_QA_HISTORICAL_PREVIEW");
            if (string.IsNullOrEmpty(orderPath) || string.IsNullOrEmpty(csvPath))
                Assert.Ignore("Supply FOURTH_QA_COMP_ORDER_RESPONSE and FOURTH_QA_HISTORICAL_PREVIEW.");
            var orderBytes = await File.ReadAllBytesAsync(orderPath);
            Convert.ToHexString(SHA256.HashData(orderBytes)).ShouldBe("9C890B5D3B090AFEEFA3662AB28CF3CB4FD5FE8F63110CEEEE23B1C70BC0C0CD");
            var historical = await File.ReadAllBytesAsync(csvPath);
            Convert.ToHexString(SHA256.HashData(historical)).ShouldBe("7970B10AEA88558A1F8219A9382167BE601D03833D25DF6EF083F3946EFCCBA6");
            using var source = JsonDocument.Parse(orderBytes);
            var raw = source.RootElement.GetProperty("order");
            raw.GetProperty("id").GetString().ShouldBe(orderId);
            raw.GetProperty("location_id").GetString().ShouldBe(locationId);
            var itemMappings = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var input = new StreamReader(new MemoryStream(historical)))
            using (var parser = new CsvHelper.CsvReader(input, CultureInfo.InvariantCulture))
            {
                parser.Read().ShouldBeTrue();
                parser.ReadHeader();
                while (parser.Read())
                    if (parser.GetField("CheckCode") == orderId && parser.GetField("TransactionTypeCode") == TransactionTypeCodes.SALES_ITEM)
                        itemMappings.Add(parser.GetField("SalesItemGUID"), parser.GetField("SalesItemPLU"));
            }
            var replaySkus = raw.GetProperty("line_items").EnumerateArray()
                .Where(l => l.TryGetProperty("catalog_version", out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt64() > 0)
                .GroupBy(l => (Id: l.GetProperty("catalog_object_id").GetString(), Version: l.GetProperty("catalog_version").GetInt64()))
                .ToDictionary(g => g.Key, g => itemMappings[g.First().GetProperty("uid").GetString()]);
            HttpResponseMessage CatalogFixture(Uri uri)
            {
                var version = long.Parse(uri.Query.Split('&').Single(p => p.StartsWith("catalog_version=", StringComparison.Ordinal))
                    .Substring("catalog_version=".Length), CultureInfo.InvariantCulture);
                var id = Uri.UnescapeDataString(uri.Segments.Last());
                if (id == "replay-category")
                    return Json(new { @object = new { id, version, type = "CATEGORY", category_data = new { name = "Replay fixture group" } } });
                return Json(new { @object = new { id, version, type = "ITEM_VARIATION",
                        item_variation_data = new { item_id = "replay-parent", sku = replaySkus[(id, version)] } },
                    related_objects = new[] { new { id = "replay-parent", version, type = "ITEM",
                        item_data = new { reporting_category = new { id = "replay-category" } } } } });
            }
            using var http = new HttpClient(new SquareStub(request => Task.FromResult(request.RequestUri.AbsolutePath switch
            {
                "/v2/orders/search" => Json(new { orders = new[] { raw } }),
                "/v2/payments" => Json(new { payments = Array.Empty<object>() }),
                "/v2/refunds" => Json(new { refunds = Array.Empty<object>() }),
                var path when path.StartsWith("/v2/catalog/object/", StringComparison.Ordinal) => CatalogFixture(request.RequestUri),
                _ => throw new InvalidOperationException("Unexpected replay request.")
            })));
            var clock = new SquareSalesTradingClock("Europe/London");
            var (start, end) = clock.Window(new DateOnly(2026, 11, 18));
            var generator = new SquareToFourthCSVGenerator("fixture-token", "https://connect.squareup.com", http)
            {
                _squareBrandSalesDataset = new SquareBrandSalesDataset
                {
                    allItems = [], allEmployees = [], allCategories = [],
                    allProductVariations = raw.GetProperty("line_items").EnumerateArray().Select(l => new CatalogObjectItemVariation
                    {
                        Id = l.GetProperty("catalog_object_id").GetString(),
                        ItemVariationData = new CatalogItemVariation { Sku = itemMappings[l.GetProperty("uid").GetString()] }
                    }).ToArray()
                }
            };
            var gathered = await generator.GatherDataForLocation(start, end, new Location { Id = locationId, Timezone = "Europe/London" }, clock);
            gathered.DataGatherResult.ShouldBe(DataGatherResult.Complete, gathered.Exception?.ToString());
            var rows = generator.CreateSalesRows(SquareExportTestMapping.For(generator, "UNIT")).ToArray();
            var comp = rows.Where(r => r.SalesItemGUID == lineId && r.TransactionTypeCode == TransactionTypeCodes.DISC_ITEM).ToArray();
            comp.Select(r => (r.SalesItemPLU, r.Deduction)).ShouldBe(new[] { (itemMappings[lineId], 7.25m), (modifierId, 1.25m) });
            comp.All(r => r.DeductionDesc == "QA19 100% comp").ShouldBeTrue();
            rows.Where(r => r.TransactionTypeCode == TransactionTypeCodes.TENDER).ShouldBeEmpty();
            using var csv = new MemoryStream();
            SquarePosSalesPreview.WriteCsv(csv, rows);
            var payload = csv.ToArray();
            SquarePosCsvStructure.Check(payload).ShouldBeEmpty();
            var tender = SquareSalesTenderReconciliation.CheckCsv(generator._squareLocationDatasets, payload);
            var detail = SquareSalesDetailReconciliation.CheckCsv(generator._squareLocationDatasets, payload);
            tender.Passed.ShouldBeTrue();
            detail.IssueCount.ShouldBe(0, string.Join(", ", detail.Sample.Select(x => x.Code)));
            var audit = SquareDailySalesAudit.Compare(generator._squareLocationDatasets, payload, start, end, tender, detail);
            audit.Measures.Single(x => x.Key == "discounts").Fourth.ShouldBe(18.40m);
            audit.Measures.Single(x => x.Key == "net-tenders").Fourth.ShouldBe(0m);
        }

        [TestCase("listed", "B1")]
        [TestCase("recovered", "B1")]
        [TestCase("absent", "")]
        [TestCase("older", "")]
        [TestCase("other-parent", "")]
        public async Task PaymentCapturedBeforeCutoffExportsOnceWhenCheckClosesInLaterWindow(string mode, string expectedCode)
        {
            var clock = new SquareSalesTradingClock("Europe/London");
            var day = new DateOnly(2026, 11, 18);
            var preClose = clock.Window(day);
            var closeDay = clock.Window(day.AddDays(1));
            var nextDay = clock.Window(day.AddDays(2));
            const string paid = "2026-11-19T03:59:00Z";
            const string opened = "2026-11-19T03:58:00Z";
            const string closed = "2026-11-19T04:06:00Z";
            var money = new { amount = 330, currency = "GBP" };
            var zero = new { amount = 0, currency = "GBP" };
            var payment = new { id = "old-payment", order_id = "late-check", location_id = "store", status = "COMPLETED",
                created_at = paid, total_money = money, amount_money = money, tip_money = zero, source_type = "CASH" };
            var order = new { id = "late-check", location_id = "store", state = "COMPLETED", created_at = opened, closed_at = closed,
                total_money = money, total_tax_money = zero, total_discount_money = zero, total_tip_money = zero,
                tenders = new[] { new { id = "tender", payment_id = "old-payment", location_id = "store", amount_money = money, type = "CASH" } },
                line_items = new[] { new { uid = "line", name = "Test sale", catalog_object_id = "test-var", catalog_version = 100,
                    quantity = "1", base_price_money = money, total_money = money,
                    total_tax_money = zero, total_discount_money = zero } } };
            var windowStart = DateTime.MinValue;
            var linkedReads = 0;
            using var http = new HttpClient(new SquareStub(async request =>
            {
                switch (request.RequestUri.AbsolutePath)
                {
                    case "/v2/catalog/object/test-var":
                        mode.ShouldNotBe("listed");
                        request.RequestUri.Query.ShouldContain("catalog_version=100");
                        return Json(new { @object = new { id = "test-var", type = "ITEM_VARIATION",
                            version = mode == "older" ? 90 : 100,
                            item_variation_data = new { item_id = mode == "other-parent" ? "other" : "test-item",
                                sku = mode == "absent" ? null : "B1" } } });
                    case "/v2/orders/search":
                        using (var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync()))
                            windowStart = body.RootElement.GetProperty("query").GetProperty("filter").GetProperty("date_time_filter")
                                .GetProperty("closed_at").GetProperty("start_at").GetDateTimeOffset().UtcDateTime;
                        return Json(new { orders = windowStart == closeDay.StartUtc ? new[] { order } : [] });
                    case "/v2/payments":
                        return Json(new { payments = windowStart == preClose.StartUtc ? new[] { payment } : [] });
                    case "/v2/payments/old-payment":
                        windowStart.ShouldBe(closeDay.StartUtc);
                        linkedReads++;
                        return Json(new { payment });
                    case "/v2/refunds":
                        return Json(new { refunds = Array.Empty<object>() });
                    default: throw new InvalidOperationException("Unexpected Square path " + request.RequestUri.AbsolutePath);
                }
            }));
            async Task<(SquareToFourthCSVGenerator Generator, DataGatherResultAndException Result)> Gather((DateTime StartUtc, DateTime EndUtc) window)
            {
                var generator = new SquareToFourthCSVGenerator("fixture-token", "https://connect.squareup.com", http)
                {
                    _squareBrandSalesDataset = new SquareBrandSalesDataset
                    {
                        allProductVariations = [new CatalogObjectItemVariation { Id = "test-var", Version = 100,
                            ItemVariationData = new CatalogItemVariation { ItemId = "test-item", Sku = mode == "listed" ? "B1" : null } }],
                        allItems = [new CatalogObjectItem { Id = "test-item", Version = 90, ItemData = new CatalogItem { CategoryId = "food" } }],
                        allCategories = [new CatalogObjectCategory { Id = "food", Version = 80, CategoryData = new CatalogCategory { Name = "Food" } }],
                        allEmployees = []
                    }
                };
                return (generator, await generator.GatherDataForLocation(window.StartUtc, window.EndUtc,
                    new Location { Id = "store", Timezone = "Europe/London" }, clock, keepEmptyForAudit: true));
            }
            var (earlier, earlierResult) = await Gather(preClose);
            earlierResult.DataGatherResult.ShouldBe(DataGatherResult.OrderEmpty);
            earlierResult.CompletedPaymentsWithoutSalesRows.ShouldBe(1);
            earlier.CreateSalesRows(SquareExportTestMapping.For(earlier, "UNIT")).ShouldBeEmpty();

            var (later, laterResult) = await Gather(closeDay);
            laterResult.DataGatherResult.ShouldBe(DataGatherResult.Complete, laterResult.Exception?.ToString());
            var rows = later.CreateSalesRows(SquareExportTestMapping.For(later, "UNIT")).ToList();
            rows.Select(r => r.TradingDate).Distinct().ShouldBe(new[] { "2026-11-19" });
            var tender = rows.Single(r => r.TransactionTypeCode == TransactionTypeCodes.TENDER);
            tender.CheckCode.ShouldBe("late-check");
            tender.TenderAmount.ShouldBe(3.30m);
            linkedReads.ShouldBe(1);
            using var csv = new MemoryStream();
            SquarePosSalesPreview.WriteCsv(csv, rows);
            var payload = csv.ToArray();
            var structural = SquarePosCsvStructure.Check(payload);
            rows.Single(r => r.TransactionTypeCode == "SALES_ITEM").SalesItemPLU.ShouldBe(expectedCode);
            if (mode != "listed") later._squareBrandSalesDataset.allProductVariations.Single().ItemVariationData.Sku.ShouldBeNull();
            var tenders = SquareSalesTenderReconciliation.CheckCsv(later._squareLocationDatasets, payload);
            var detail = SquareSalesDetailReconciliation.CheckCsv(later._squareLocationDatasets, payload);
            tenders.Passed.ShouldBeTrue();
            if (expectedCode == "")
            {
                structural.ShouldContain("MissingProductCode");
                var issue = detail.Sample.Single();
                issue.Code.ShouldBe("MissingProductCode");
                issue.OrderId.ShouldBe("late-check");
                issue.LineId.ShouldBe("line");
                issue.Explanation.ShouldContain("Test sale");
            }
            else
            {
                structural.ShouldBeEmpty();
                detail.Passed.ShouldBeTrue();
            }
            var audit = SquareDailySalesAudit.Compare(later._squareLocationDatasets, payload, closeDay.StartUtc, closeDay.EndUtc, tenders, detail);
            audit.RawIssueCount.ShouldBe(0);
            audit.UnexplainedNet(0m).ShouldBe(0m);
            audit.TimingEntries.Single().ShouldBe(new SquareDailyTimingEntry("late-check", "old-payment", paid, 3.30m, true));

            var (following, followingResult) = await Gather(nextDay);
            followingResult.DataGatherResult.ShouldBe(DataGatherResult.OrderEmpty);
            followingResult.CompletedPaymentsWithoutSalesRows.ShouldBe(0);
            following.CreateSalesRows(SquareExportTestMapping.For(following, "UNIT")).ShouldBeEmpty();
            linkedReads.ShouldBe(1);
        }

        [TestCase(3, 28, 23)]
        [TestCase(10, 24, 25)]
        public async Task InclusiveSquareResultsArePartitionedAtTheLondonCutover(int month, int day, int hours)
        {
            var clock = new SquareSalesTradingClock("Europe/London");
            var date = new DateOnly(2026, month, day);
            var first = clock.Window(date);
            var second = clock.Window(date.AddDays(1));
            (first.EndUtc - first.StartUtc).TotalHours.ShouldBe(hours);
            var edge = first.EndUtc.ToString("O", CultureInfo.InvariantCulture);
            var before = first.EndUtc.AddMilliseconds(-1).ToString("O", CultureInfo.InvariantCulture);
            var queried = new List<(DateTimeOffset Start, DateTimeOffset End)>();
            var location = new Location { Id = "store", Timezone = "Europe/London" };

            using var http = new HttpClient(new SquareStub(async request =>
            {
                switch (request.RequestUri.AbsolutePath)
                {
                    case "/v2/orders/search":
                        using (var document = JsonDocument.Parse(await request.Content.ReadAsStringAsync()))
                        {
                            var root = document.RootElement;
                            var range = root.GetProperty("query").GetProperty("filter")
                                .GetProperty("date_time_filter").GetProperty("closed_at");
                            if (!root.TryGetProperty("cursor", out _))
                            {
                                queried.Add((range.GetProperty("start_at").GetDateTimeOffset(),
                                    range.GetProperty("end_at").GetDateTimeOffset()));
                                return Json(new { cursor = "page-2" });
                            }
                            return Json(new { orders = new[] {
                                new { id = "before", location_id = "store", state = "COMPLETED", closed_at = before },
                                new { id = "at", location_id = "store", state = "COMPLETED", closed_at = edge }
                            } });
                        }
                    case "/v2/payments":
                        return Json(new { payments = Array.Empty<object>() });
                    case "/v2/refunds":
                        return Json(new { refunds = new[] { new {
                            id = "edge-refund", payment_id = "old-payment", status = "COMPLETED", updated_at = edge,
                            location_id = "store", amount_money = new { amount = 250, currency = "GBP" }
                        } } });
                    case "/v2/payments/old-payment":
                        return Json(new { payment = new { id = "old-payment", order_id = "old-sale", location_id = "store", source_type = "CARD" } });
                    default: throw new InvalidOperationException("Unexpected Square path " + request.RequestUri.AbsolutePath);
                }
            }));

            async Task<SquareLocationSalesDataset> Gather((DateTime StartUtc, DateTime EndUtc) window)
            {
                var generator = new SquareToFourthCSVGenerator("fixture-token", "https://square.example", http);
                var result = await generator.GatherDataForLocation(window.StartUtc, window.EndUtc, location, clock);
                result.DataGatherResult.ShouldBe(DataGatherResult.Complete, result.Exception?.ToString());
                return generator._squareLocationDatasets.Single();
            }
            var earlier = await Gather(first);
            var later = await Gather(second);
            earlier.orders.Select(x => x.Id).ShouldBe(new[] { "before" });
            earlier.refundsForOrders.ShouldBeEmpty();
            later.orders.Select(x => x.Id).ShouldBe(new[] { "at" });
            later.refundsForOrders.Single().Id.ShouldBe("edge-refund");
            later.paymentsForOrders.Single().Id.ShouldBe("old-payment");
            queried.ShouldBe(new[] { ((DateTimeOffset)first.StartUtc, (DateTimeOffset)first.EndUtc),
                ((DateTimeOffset)second.StartUtc, (DateTimeOffset)second.EndUtc) });
        }

        [Test]
        public async Task ErrorOnAnyOrderPageCannotProduceAPartialSalesDataset()
        {
            using var http = new HttpClient(new SquareStub(async request =>
            {
                request.RequestUri.AbsolutePath.ShouldBe("/v2/orders/search");
                using var document = JsonDocument.Parse(await request.Content.ReadAsStringAsync());
                return !document.RootElement.TryGetProperty("cursor", out _)
                    ? Json(new { cursor = "page-2", orders = new[] {
                        new { id = "valid", location_id = "store", state = "COMPLETED", closed_at = "2026-11-17T11:00:00Z" }
                    } })
                    : Json(new { errors = new[] { new { category = "API_ERROR", code = "INTERNAL_SERVER_ERROR" } } });
            }));
            var generator = new SquareToFourthCSVGenerator("fixture-token", "https://square.example", http);
            var clock = new SquareSalesTradingClock("Europe/London");
            var window = clock.Window(new DateOnly(2026, 11, 17));
            var result = await generator.GatherDataForLocation(window.StartUtc, window.EndUtc,
                new Location { Id = "store", Timezone = "Europe/London" }, clock);
            result.DataGatherResult.ShouldBe(DataGatherResult.Error);
            result.Exception.GetBaseException().Message.ShouldContain("unsuccessful order search page");
            generator._squareLocationDatasets.ShouldBeEmpty();
        }

        private static HttpResponseMessage Json<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

        private sealed class SquareStub(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => reply(request);
        }
    }
}
