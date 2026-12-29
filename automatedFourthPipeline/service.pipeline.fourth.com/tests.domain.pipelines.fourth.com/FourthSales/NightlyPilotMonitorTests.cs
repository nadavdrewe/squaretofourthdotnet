using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Quartz;
using Shouldly;
using squareservice.pipeline.fourth.com;
using squareservice.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales;

public class NightlyPilotMonitorTests
{
    [Test]
    public void RestartRemembersOnlySuccessfulAlertsAndDoesNotHideNewOrReopenedGaps()
    {
        var scratch = Directory.CreateTempSubdirectory("gap-test-");
        try
        {
            var now = DateTimeOffset.UtcNow;
            var a = new DateOnly(2026,12,14);
            var b = a.AddDays(1);
            PipelineAlertOutbox Restart() => new(Path.Combine(scratch.FullName,"queue"));
            PendingPipelineAlert Gap(int store, params DateOnly[] days) => PendingPipelineAlert.New(
                new() { Status="NightlySalesGap", Gap=new(5,store,days), CorrelationId=Guid.NewGuid().ToString() }, now);
            var box = Restart();
            var first = Gap(3,a);
            box.Save(first);
            box.Save(first.AfterFailure(now));
            box = Restart();
            box.Save(Gap(3,a));
            box.ReadDue(now, AssertMalformed).ShouldBeEmpty();
            var retry = box.ReadDue(now.AddMinutes(2), AssertMalformed).Single();
            retry.Failures.ShouldBe(1);
            box.Complete(retry,true);
            box = Restart();
            box.Save(Gap(3,a));
            box.ReadDue(now, AssertMalformed).ShouldBeEmpty();
            box.Save(Gap(3,a,b));
            box.Complete(box.ReadDue(now, AssertMalformed).Single(),true);
            box.Save(Gap(3,b));
            box.ReadDue(now, AssertMalformed).ShouldBeEmpty();
            box.Save(Gap(4,b));
            box.ReadDue(now, AssertMalformed).Single().Alert.Gap.StoreIntegrationId.ShouldBe(4);
            box.Save(Gap(4));
            box.Save(Gap(3));
            box.ReadDue(now, AssertMalformed).ShouldBeEmpty();
            box = Restart();
            box.Save(Gap(3,b));
            box.ReadDue(now, AssertMalformed).Single().Alert.Gap.StoreIntegrationId.ShouldBe(3);
        }
        finally { scratch.Delete(true); }
        static void AssertMalformed() => Assert.Fail("unexpected malformed entry");
    }

    private const string Cron = "0 30 4 * * ?";
    private static readonly SquareSalesTradingClock Clock = new("Europe/London");

    [TestCase(3,27)]
    [TestCase(10,30)]
    public void GracePeriodAndRestartAcrossUkClockChanges(int month,int date)
    {
        var day = new DateOnly(2027,month,date);
        var cutoff = new DateTimeOffset(Clock.Window(day).EndUtc);
        var expr = new CronExpression(Cron) { TimeZone = Clock.Zone };
        DateOnly[] Check(DateTimeOffset t) => NightlyPilotMonitor.DueDays(Clock,expr,day.AddDays(-5),cutoff.UtcDateTime,t);
        Check(cutoff.AddMinutes(89)).ShouldBeEmpty();
        Check(cutoff.AddMinutes(90)).ShouldBe(new[] { day });
        Check(cutoff.AddDays(2).AddMinutes(91)).ShouldBe(new[] { day, day.AddDays(1), day.AddDays(2) });
        Check(cutoff.AddDays(24).AddHours(4)).Length.ShouldBe(7);
        Should.Throw<InvalidOperationException>(() => NightlyPilotMonitor.DueDays(Clock,
            new CronExpression("0 0 2 * * ?") { TimeZone = Clock.Zone },day,cutoff.UtcDateTime,cutoff.AddHours(2)));
    }

    [Test]
    public async Task ExactSkipOrReceiptOnlyAndNeverModifyEvidence()
    {
        await using var sql = new SqliteConnection("Data Source=:memory:");
        await sql.OpenAsync();
        await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(sql).Options);
        await db.Database.EnsureCreatedAsync();
        var day = new DateOnly(2026,12,12);
        var (start,end) = Clock.Window(day);
        var pilot = new SquareSalesNightlyPilot(1,2,"location",day);
        db.Brands.Add(new Brand { Id=1,Active=true,Name="Brand" });
        db.Stores.Add(new Store { Id=10,BrandId=1,Name="Store",Active=true });
        db.StoreIntegrations.Add(new StoreIntegration { Id=2,StoreId=10,Active=true });
        db.PosGatewayConnections.Add(new PosGatewayConnection { StoreIntegrationId=2,Environment="Production", SiteLocationCode="SITE",
            Enabled=true,ApprovedAtUtc=start,Username="unused",EncryptedPassword="unused",TokenUrl="unused",FilesUrl="unused" });
        var run = new PipelineRunRecord { BrandId=1, StoreIntegrationId=2, SourceSystem="Square",TargetSystem="Fourth",
            DataType="SalesCsv",TransactionDate=start.Date,PeriodStartUtc=start,PeriodEndUtc=end,
            FourthLocationCode="SITE",SquareLocationId="wrong",Status="SkippedNoData",WhenCreatedUTC=end.AddMinutes(30) };
        db.PipelineRunRecords.Add(run);
        async Task<int> Missing()
        {
            await db.SaveChangesAsync();
            var result = await NightlyPilotMonitor.CheckAsync(db,pilot,Clock,Cron,new DateTimeOffset(end.AddHours(2)),default);
            db.ChangeTracker.HasChanges().ShouldBeFalse();
            result.Checked.ShouldBe(1);
            return result.Missing.Length;
        }
        (await Missing()).ShouldBe(1);
        run.SquareLocationId="location"; run.Status="Preview";
        (await Missing()).ShouldBe(1);
        run.Status="SkippedNoData"; (await Missing()).ShouldBe(0);
        var claim = new PosSalesSubmission { BrandId=1,StoreIntegrationId=2,TradingDate=day,SquareLocationId="location",
            Status="DispatchClaimed",PeriodStartUtc=start,PeriodEndUtc=end,GatewayOrigin="test",FourthSiteCode="SITE",
            PayloadSha256=new string('A',64),FileName="fixture.csv",RowCount=1 };
        db.PosSalesSubmissions.Add(claim); (await Missing()).ShouldBe(1);
        claim.Status="UnknownOutcome"; claim.OutcomeAtUtc=end.AddHours(1); (await Missing()).ShouldBe(1);
        claim.Status="FileReceived"; (await Missing()).ShouldBe(0);
        var launch = new StoreLaunch(1,2,"location",day);
        Task<DateOnly?> Receipt(StoreLaunch match) => StoreLaunchMonitor.FirstReceiptAsync(db,match,default);
        var route = await db.PosGatewayConnections.SingleAsync();
        route.FilesUrl="https://gateway.example/files";
        await db.SaveChangesAsync();
        (await Receipt(launch)).ShouldBeNull();
        claim.GatewayOrigin="https://gateway.example";
        await db.SaveChangesAsync();
        (await Receipt(launch)).ShouldBe(day);
        (await Receipt(launch with {Date=day.AddDays(1)})).ShouldBeNull();
        (await Receipt(launch with {Brand=3})).ShouldBeNull();
        (await Receipt(launch with {Location="other"})).ShouldBeNull();
        route.Environment="Test";
        await db.SaveChangesAsync();
        (await Receipt(launch)).ShouldBeNull();
        route.Environment="Production";
        claim.FourthSiteCode="OTHER"; (await Missing()).ShouldBe(1);
        (await db.PosSalesSubmissions.CountAsync()).ShouldBe(1);
        (await db.PipelineRunRecords.CountAsync()).ShouldBe(1);
    }
}
