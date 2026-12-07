using System;
using System.Linq;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Configs.Store;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Shouldly;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareSalesRecoveryPlanTests
    {
        [Test]
        public async Task RecoveryUsesLocalWindowsSkipsPriorDispatchAndDoesNotClaimMissingDays()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Brands.AddRange(new Brand { Id = 1 }, new Brand { Id = 2 });
            db.Stores.AddRange(new Store { Id = 1, BrandId = 1 }, new Store { Id = 2, BrandId = 2 });
            db.StoreIntegrations.AddRange(new StoreIntegration { Id = 1, StoreId = 1, Active = true },
                new StoreIntegration { Id = 2, StoreId = 2, Active = true });
            db.SquareStoreConfigs.Add(new SquareStoreConfig { StoreIntegrationId = 1, LocationId = "loc", Active = true });
            var clock = new SquareSalesTradingClock("Europe/London");
            var latest = new DateOnly(2026, 10, 28);
            var generated = clock.Window(latest.AddDays(-5));
            var dst = clock.Window(latest.AddDays(-4));
            var claimed = clock.Window(latest.AddDays(-3));
            var partial = clock.Window(latest.AddDays(-2));
            var legacy = clock.Window(latest.AddDays(-1));
            db.PipelineRunRecords.AddRange(
                Run(1, 1, generated.StartUtc, generated.EndUtc, "SkippedNoRows"),
                Run(2, 2, dst.StartUtc, dst.EndUtc, "Generated"),
                Run(1, 1, partial.StartUtc.AddHours(1), partial.EndUtc, "Generated"),
                Run(1, 1, legacy.StartUtc.AddMinutes(10), legacy.EndUtc, "Uploaded"));
            db.PosSalesSubmissions.Add(new PosSalesSubmission
            {
                BrandId = 1, StoreIntegrationId = 1, SquareLocationId = "loc", FourthSiteCode = "site",
                GatewayOrigin = "https://example.invalid", TradingDate = latest.AddDays(-3),
                PeriodStartUtc = claimed.StartUtc, PeriodEndUtc = claimed.EndUtc, FileName = "claimed.csv",
                PayloadSha256 = new string('A', 64), Status = "DispatchClaimed"
            });
            await db.SaveChangesAsync();

            var previews = await SquareSalesRecoveryPlan.FindPreviewWindowsAsync(db, 1, 1, "loc", clock, latest, 5, 2);
            previews.Select(x => x.TradingDate).ShouldBe(new[] { latest.AddDays(-4), latest.AddDays(-2) });
            (previews[0].EndUtc - previews[0].StartUtc).TotalHours.ShouldBe(25);
            (await db.PosSalesSubmissions.CountAsync()).ShouldBe(1);
            await Should.ThrowAsync<InvalidOperationException>(() =>
                SquareSalesRecoveryPlan.FindPreviewWindowsAsync(db, 2, 1, "loc", clock, latest, 5, 2));

            db.PipelineRunRecords.Add(Run(1, 1, dst.StartUtc, dst.EndUtc, "RecoveryPreviewFailed"));
            await db.SaveChangesAsync();
            (await SquareSalesRecoveryPlan.FindPreviewWindowsAsync(db, 1, 1, "loc", clock, latest, 5, 1))
                .Single().TradingDate.ShouldBe(latest.AddDays(-2));
            db.PipelineRunRecords.Add(Run(1, 1, dst.StartUtc, dst.EndUtc, "RecoveryPreview"));
            await db.SaveChangesAsync();
            (await SquareSalesRecoveryPlan.FindPreviewWindowsAsync(db, 1, 1, "loc", clock, latest, 5, 1))
                .Single().TradingDate.ShouldBe(latest.AddDays(-2));
        }

        private static PipelineRunRecord Run(int brand, int store, DateTime start, DateTime end, string status) => new()
        {
            BrandId = brand, StoreIntegrationId = store, SquareLocationId = "loc", DataType = "SalesCsv",
            Status = status, PeriodStartUtc = start, PeriodEndUtc = end, WhenCreatedUTC = DateTime.UtcNow
        };
    }
}
