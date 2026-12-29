using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Configs.Store;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Shouldly;
using squareservice.pipeline.fourth.com;
using squareservice.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales;

public sealed class SquareSalesNightlyPilotTests
{
    [Test]
    public void AnAbsentPilotKeepsTheExistingScheduleUnscoped()
    {
        SquareSalesNightlyPilot.FromConfiguration(new ConfigurationBuilder().Build()).ShouldBeNull();
    }

    [TestCase("BrandId", "0")]
    [TestCase("StoreIntegrationId", "")]
    [TestCase("SquareLocationId", "camden other")]
    [TestCase("FirstTradingDate", "12/11/2026")]
    public void PartialOrInvalidScopeCannotSilentlyRunEveryStore(string key, string invalid)
    {
        Should.Throw<InvalidOperationException>(() => Read(key, invalid));
    }

    [Test]
    public void ChecksTheClosedLondonTradingDateAndNeverIncludesThePreviouslySentDay()
    {
        var pilot = Read();
        var clock = SquareSalesTradingClock.ForSales("Europe/London", "04:00", null);
        var beforeFirstClose = clock.LastClosedWindow(new DateTimeOffset(2026, 12, 12, 3, 59, 59, TimeSpan.Zero));
        var atFirstClose = clock.LastClosedWindow(new DateTimeOffset(2026, 12, 12, 4, 0, 0, TimeSpan.Zero));
        pilot.Includes(new DateOnly(2026, 12, 8)).ShouldBeFalse();
        pilot.Includes(clock.TradingDate(beforeFirstClose.StartUtc)).ShouldBeFalse();
        pilot.Includes(clock.TradingDate(atFirstClose.StartUtc)).ShouldBeTrue();
    }

    [Test]
    public async Task SqlScopeExcludesOtherStoresAndTenantsAndHoldsChangedMappings()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.Brands.AddRange(new Brand { Id = 5, Active = true }, new Brand { Id = 6, Active = true });
        for (var id = 3; id <= 5; id++)
        {
            db.Stores.Add(new Store { Id = id, BrandId = id == 5 ? 6 : 5, Active = true });
            db.StoreIntegrations.Add(new StoreIntegration { Id = id, StoreId = id, Active = true });
            db.SquareStoreConfigs.Add(new SquareStoreConfig { Id = id, StoreIntegrationId = id, Active = true,
                LocationId = id == 4 ? "other-store" : "camden" });
        }
        await db.SaveChangesAsync();
        var pilot = Read();
        (await pilot.ScopeBrands(db.Brands).Select(x => x.Id).ToArrayAsync()).ShouldBe(new[] { 5 });
        (await pilot.ScopeStores(db.StoreIntegrations).Select(x => x.Id).ToArrayAsync()).ShouldBe(new[] { 3 });
        (await (pilot with { StoreIntegrationId = 5 }).ScopeStores(db.StoreIntegrations).AnyAsync()).ShouldBeFalse();
        (await (pilot with { SquareLocationId = "replaced" }).ScopeStores(db.StoreIntegrations).AnyAsync()).ShouldBeFalse();

        db.SquareStoreConfigs.Add(new SquareStoreConfig { StoreIntegrationId = 3, Active = true, LocationId = "added-later" });
        await db.SaveChangesAsync();
        (await pilot.ScopeStores(db.StoreIntegrations).AnyAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task OnlyAnExactSecondClosedApiReadCanCreateMatchingNightlyEvidence()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var pilot = Read();
        var cutover = new TimeOnly(4, 0);
        var clock = SquareSalesTradingClock.ForSales("Europe/London", "04:00", null);
        var date = pilot.FirstTradingDate;
        var (start, end) = clock.Window(date);
        var bytes = Encoding.UTF8.GetBytes("exact-worker-csv");
        var candidate = new PosSalesSubmission
        {
            BrandId = 5, StoreIntegrationId = 3, SquareLocationId = "camden", FourthSiteCode = "CAMDEN",
            TradingDate = date, PeriodStartUtc = start, PeriodEndUtc = end, RowCount = 52,
            FileName = "nightly.csv", PayloadBytes = bytes.Length, PayloadSha256 = Convert.ToHexString(SHA256.HashData(bytes))
        };
        string[] keys = ["checks", "gross", "discounts", "net-items", "item-tax", "check-total", "tips",
            "service-charges", "tender-count", "tenders", "refund-count", "refunds", "net-tenders"];
        var measures = keys.Select(key => new SquareDailyMeasure(key, key, 7m, 7m)).ToArray();
        var preview = new SquarePosSalesPreviewResult(bytes, new("CAMDEN", date, ["CAMDEN"], [], 0),
            52, 0, 0, 0, [], "approved-map", new(measures, [], 0, 0), "camden", "Europe/London", start, end, false);
        Task<bool> Save(SquarePosSalesPreviewResult result) => NightlySalesReconciliation.SaveMatchAsync(db, pilot, candidate,
            "approved-map", cutover, end.AddHours(7), "B Bagel", 8, "Camden", result, default);
        (await Save(preview with { Provisional = true })).ShouldBeFalse();
        (await Save(preview with { StartUtc = start.AddMinutes(1) })).ShouldBeFalse();
        (await Save(preview with { MappingSha256 = "other-map" })).ShouldBeFalse();
        (await Save(preview with { Holds = ["MissingGroup"] })).ShouldBeFalse();
        var movement = new SquareRefundStockMovement("a", "refund", "camden", "variation",
            "SOLD", "RETURNED_BY_CUSTOMER", 1, "2026-12-11T12:00:00Z");
        var stock = new SquareRefundStockProof("return", "line", movement);
        var other = preview with { StockProof = [stock] };
        (await Save(other)).ShouldBeFalse();
        foreach (var changed in new[] { stock with { OriginalLineUid = "different" },
            stock with { Movement = movement with { AdjustmentId = "different" } },
            stock with { Movement = movement with { Quantity = 2 } } })
            (await NightlySalesReconciliation.SaveMatchAsync(db, pilot, candidate, "approved-map", cutover,
                end.AddHours(7), "B Bagel", 8, "Camden", other, default, [changed])).ShouldBeFalse();
        (await Save(preview with { Payload = Encoding.UTF8.GetBytes("other-worker-csv") })).ShouldBeFalse();
        var changedMeasures = measures.Select(m => m.Key == "tenders" ? m with { Fourth = 8m } : m).ToArray();
        (await Save(preview with { Evidence = new(changedMeasures, [], 0, 0) })).ShouldBeFalse();
        (await db.PipelineRunRecords.AnyAsync()).ShouldBeFalse();
        (await db.PosSalesSubmissions.AnyAsync()).ShouldBeFalse();
        (await Save(preview)).ShouldBeTrue();
        (await db.PipelineRunRecords.SingleAsync()).StoreName.ShouldBe("Camden");
        (await SquareDailySalesDispatchReview.HasMatchingReviewAsync(db, 5, 3, "camden", "CAMDEN", start, end,
            "approved-map", candidate.PayloadSha256)).ShouldBeTrue();
        (await db.PosSalesSubmissions.AnyAsync()).ShouldBeFalse();
    }

    private static SquareSalesNightlyPilot Read(string invalidKey = null, string invalid = null)
    {
        const string key = "SquareToFourthSales:NightlyPilot:";
        var settings = new Dictionary<string, string>
        {
            [key + "BrandId"] = "5", [key + "StoreIntegrationId"] = "3", [key + "SquareLocationId"] = "camden",
            [key + "FirstTradingDate"] = "2026-12-11"
        };
        if (invalidKey != null) settings[key + invalidKey] = invalid;
        return SquareSalesNightlyPilot.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    }
}
