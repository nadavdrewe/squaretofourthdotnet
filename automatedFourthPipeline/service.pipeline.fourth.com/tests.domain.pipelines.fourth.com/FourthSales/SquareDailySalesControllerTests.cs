using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Shouldly;
using web.pipeline.fourth.com.Controllers;
using web.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales;

public sealed class SquareDailySalesControllerTests
{
    [Test]
    public void DailyRefundsUseOnlyTheClosedProductionPilotWindow()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        const string sales = "SquareToFourthSales:";
        const string pilot = sales + "NightlyPilot:";
        var clock = new SquareSalesTradingClock("Europe/London");
        var day = new DateOnly(2027, 3, 27); // crosses UK spring clock change
        var close = new DateTimeOffset(2027, 3, 28, 3, 0, 0, TimeSpan.Zero);
        bool Enabled(string environment = "Production", int store = 3, int brand = 5, string location = "loc") =>
            PortalSalesReconciliation.CombinedDay(config, brand, store, location, environment, day, clock, close);
        Enabled().ShouldBeFalse();
        config[pilot + "StoreIntegrationId"] = "3";
        config[pilot + "BrandId"] = "5";
        config[pilot + "SquareLocationId"] = "loc";
        config[pilot + "FirstTradingDate"] = "2027-03-28";
        config[sales + "RefundTracking:3:IncludeConfirmedInDailyFile"] = "true";
        Enabled().ShouldBeFalse();
        config[pilot + "FirstTradingDate"] = "2027-03-27";
        Enabled().ShouldBeTrue();
        Enabled("Sandbox").ShouldBeFalse();
        Enabled(store: 4).ShouldBeFalse();
        PortalSalesReconciliation.CombinedDay(config, 5, 3, "loc", "Production", day, clock, close.AddTicks(-1)).ShouldBeFalse();
        Should.Throw<SquareWorkerProbeRejectedException>(() => Enabled(brand: 6));
        Should.Throw<SquareWorkerProbeRejectedException>(() => Enabled(location: "elsewhere"));
        config[sales + "RefundTracking:3:IncludeConfirmedInDailyFile"] = "false";
        Enabled().ShouldBeFalse();
    }

    [Test]
    public async Task PreviewTranslatesSelectedStoreFilterBeforeProjectingItsViewModel()
    {
        await using var sql = new SqliteConnection("Data Source=:memory:");
        await sql.OpenAsync();
        await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(sql).Options);
        await db.Database.EnsureCreatedAsync();
        using var controller = new SquareDailySalesController(db, new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.ViewData = new ViewDataDictionary(new EmptyModelMetadataProvider(), controller.ModelState);
        var result = await controller.Preview(new SquareDailySalesInput
        {
            StoreIntegrationId = 99, Environment = "Production", TradingDay = new DateOnly(2026, 12, 8)
        }, default);
        result.ShouldBeOfType<ViewResult>().ViewName.ShouldBe("Index");
        controller.ModelState[string.Empty].Errors.Single().ErrorMessage.ShouldContain("Choose an active sales store");
        (await db.PipelineRunRecords.CountAsync()).ShouldBe(0);
    }

    [TestCase(false)]
    [TestCase(true)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task DashboardFailureSurvivesRefreshAndMarksExactDownloadUntilSuccessfulRecheck(bool blockedByCsv, bool separate = false)
    {
        await using var sql = new SqliteConnection("Data Source=:memory:");
        await sql.OpenAsync();
        var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(sql).Options;
        await using var db = new FourthPipelineContext(options);
        await db.Database.EnsureCreatedAsync();
        var start = new DateTime(2026, 12, 8, 4, 0, 0, DateTimeKind.Utc);
        const string filename = "fourth-reconciliation-test.csv";
        const string csv = "exact saved preview bytes";
        var bytes = Encoding.UTF8.GetBytes(csv);
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        var run = new PipelineRunRecord { DataType = separate ? PortalSalesReconciliation.PreviewKind : SquareDailySalesDispatchReview.Kind,
            Status = blockedByCsv ? "HeldPreview" : "Preview",
            Payload = csv, OutputFileName = filename, RowCount = 4, PeriodStartUtc = start, PeriodEndUtc = start.AddDays(1),
            TransactionDate = start.Date };
        db.PipelineRunRecords.Add(run);
        await db.SaveChangesAsync();
        string[] keys = ["checks", "gross", "discounts", "net-items", "item-tax", "check-total", "tips",
            "service-charges", "tender-count", "tenders", "refund-count", "refunds", "net-tenders", "capture-no-check", "check-other-window"];
        var evidence = new SquareDailySalesEvidence(keys.Select(k => k switch
        {
            "checks" or "tender-count" => new SquareDailyMeasure(k, k, 1, 1, false),
            "net-tenders" or "tenders" => new SquareDailyMeasure(k, k, 5, 5),
            _ => new SquareDailyMeasure(k, k, 0, 0)
        }).ToArray(), [], 0, 0);
        db.PipelineEventLogs.Add(new PipelineEventLog { PipelineRunRecordId = run.Id, DataType = run.DataType,
            EventType = SquareDailySalesDispatchReview.SnapshotEvent, DetailsJson = JsonSerializer.Serialize(new SquareDailySnapshot(
                "Production", "Europe/London", "04:00", false, digest, "mapping", blockedByCsv ? ["GroupClassification"] : [], evidence,
                new SquareDashboardBasis("Camden QA", [new SquareDashboardPayment("order", 500, ["pay"])], [], 1))) });
        await db.SaveChangesAsync();

        static SquareDailySalesController Controller(FourthPipelineContext context) => new(context, new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
            { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "qa-operator")], "test")) } }
        };
        async Task AssertRefresh(bool hold, bool dashboardFailed)
        {
            await using var freshContext = new FourthPipelineContext(options);
            using var controller = Controller(freshContext);
            var page = (await controller.Details(run.Id, default)).ShouldBeOfType<ViewResult>();
            var model = page.Model.ShouldBeOfType<SquareDailyRunDetails>();
            (model.Dashboard?.Failure != null).ShouldBe(dashboardFailed);
            model.IndependentMismatch.ShouldBe(dashboardFailed);
            model.HoldDownload.ShouldBe(hold);
            var download = (await controller.Download(run.Id, default)).ShouldBeOfType<FileContentResult>();
            download.FileDownloadName.ShouldBe(hold ? "fourth-reconciliation-test-HOLD.csv" : filename);
            download.FileContents.ShouldBe(bytes);
        }
        async Task CheckDashboard(string body)
        {
            await using var context = new FourthPipelineContext(options);
            using var controller = Controller(context);
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(body));
            var upload = new FormFile(stream, 0, stream.Length, "transactions", "square.csv");
            (await controller.VerifyDashboard(run.Id, upload, true, default)).ShouldBeOfType<RedirectToActionResult>();
        }

        const string goodReport = "Date,Time,Time Zone,Total Collected,Transaction ID,Payment ID,Event Type,Location,Transaction Status\r\n" +
            "2026-12-08,09:00:00,London,£5.00,order,pay,Payment,Camden QA,Complete\r\n";
        await CheckDashboard(goodReport);
        await AssertRefresh(blockedByCsv, false);
        await CheckDashboard("unreadable report");
        await AssertRefresh(true, true);
        (await db.PipelineEventLogs.AsNoTracking().Where(x => x.EventType == SquareDailySalesDispatchReview.DashboardEvent)
            .OrderByDescending(x => x.Id).Select(x => x.Status).FirstAsync()).ShouldBe("Failed");
        await CheckDashboard(goodReport);
        await AssertRefresh(blockedByCsv, false);
    }
}
