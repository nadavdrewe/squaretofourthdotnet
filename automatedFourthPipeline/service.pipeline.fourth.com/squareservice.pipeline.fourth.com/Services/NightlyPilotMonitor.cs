using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using ILArmyLogistics.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Quartz;
using squareservice.pipeline.fourth.com.Job;

namespace squareservice.pipeline.fourth.com.Services;

// Independent of the sales trigger. A restarted RAM scheduler has no history of
// missed firings. This service reads local evidence only; it cannot send a file.
public sealed class NightlyPilotMonitor(
    IConfiguration configuration, IEnumerable<Schedule> schedules, IServiceScopeFactory scopes,
    IPipelineAlertService alerts, ILogger<NightlyPilotMonitor> logger) : BackgroundService
{
    public sealed record Result(string Brand, string Store, DateOnly Through, int Checked, DateOnly[] Missing);

    public static async Task<Result> CheckAsync(FourthPipelineContext db, SquareSalesNightlyPilot pilot,
        SquareSalesTradingClock clock, string cron, DateTimeOffset now, CancellationToken ct)
    {
        var route = await db.PosGatewayConnections.AsNoTracking().Where(x => x.StoreIntegrationId == pilot.StoreIntegrationId &&
            x.StoreIntegration.Store.BrandId == pilot.BrandId && x.Environment == "Production" && x.Enabled &&
            x.StoreIntegration.Active && x.StoreIntegration.Store.Active && x.StoreIntegration.Store.Brand.Active)
            .Select(x => new { Brand = x.StoreIntegration.Store.Brand.Name, Store = x.StoreIntegration.Store.Name,
                x.ApprovedAtUtc, x.SiteLocationCode }).SingleOrDefaultAsync(ct);
        if (route?.ApprovedAtUtc == null)
            throw new InvalidOperationException("The scoped nightly production route is not active and approved.");

        var expression = new CronExpression(cron) { TimeZone = clock.Zone };
        var due = DueDays(clock, expression, pilot.FirstTradingDate, route.ApprovedAtUtc.Value, now);
        if (due.Length == 0) return new(route.Brand,route.Store,default,0,[]);
        var first = due[0];
        var last = due[^1];
        var start = first.ToDateTime(TimeOnly.MinValue);
        var end = last.AddDays(1).ToDateTime(TimeOnly.MinValue);
        // A manual reconciliation, a preview, an empty header or a missing row is
        // not evidence of an empty store. A claim always wins over an older skip.
        var empty = await db.PipelineRunRecords.AsNoTracking().Where(x => x.BrandId == pilot.BrandId &&
            x.StoreIntegrationId == pilot.StoreIntegrationId && x.SquareLocationId == pilot.SquareLocationId &&
            x.FourthLocationCode == route.SiteLocationCode && x.SourceSystem == "Square" && x.TargetSystem == "Fourth" &&
            x.DataType == "SalesCsv" && x.TransactionDate >= start && x.TransactionDate < end)
            .OrderByDescending(x=>x.Id).Select(x => new { x.TransactionDate,x.PeriodStartUtc,x.PeriodEndUtc,
                x.Status,x.RowCount,x.WhenCreatedUTC }).ToListAsync(ct);
        var claims = await db.PosSalesSubmissions.AsNoTracking().Where(x => x.BrandId == pilot.BrandId &&
            x.StoreIntegrationId == pilot.StoreIntegrationId && x.TradingDate >= first && x.TradingDate <= last)
            .Select(x => new { x.TradingDate,x.PeriodStartUtc,x.PeriodEndUtc,x.SquareLocationId,x.FourthSiteCode,
                x.Status,x.OutcomeAtUtc,x.RowCount,
                Review = db.PosSalesReviews.Where(r => r.SubmissionId == x.Id).OrderByDescending(r => r.Revision)
                    .Select(r => (PosSalesReviewDecision?)r.Decision).FirstOrDefault() }).ToListAsync(ct);
        bool Covered(DateOnly day)
        {
            var w = clock.Window(day);
            var claim = claims.SingleOrDefault(x=>x.TradingDate == day);
            if (claim != null)
                return claim.SquareLocationId == pilot.SquareLocationId && claim.FourthSiteCode == route.SiteLocationCode &&
                    claim.PeriodStartUtc == w.StartUtc && claim.PeriodEndUtc == w.EndUtc && claim.RowCount > 0 &&
                    (claim.Review == PosSalesReviewDecision.ImportConfirmed ||
                        (claim.Review == null && claim.Status == "FileReceived" && claim.OutcomeAtUtc.HasValue));
            var run = empty.FirstOrDefault(x => DateOnly.FromDateTime(x.TransactionDate) == day &&
                x.PeriodStartUtc == w.StartUtc && x.PeriodEndUtc == w.EndUtc && x.WhenCreatedUTC >= w.EndUtc);
            return run is { Status: "SkippedNoData", RowCount: 0 };
        }
        return new(route.Brand,route.Store,last,due.Length,due.Where(x=>!Covered(x)).ToArray());
    }

    public static DateOnly[] DueDays(SquareSalesTradingClock clock, CronExpression cron, DateOnly firstDay,
        DateTime approvedUtc, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, clock.Zone).DateTime);
        var due = new List<DateOnly>();
        for (var day = today.AddDays(-7); day < today; day = day.AddDays(1))
        {
            if (day < firstDay) continue;
            var close = new DateTimeOffset(clock.Window(day).EndUtc);
            var slot = cron.GetNextValidTimeAfter(close.AddSeconds(-1));
            if (slot == null || DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(slot.Value,clock.Zone).DateTime) != day.AddDays(1))
                throw new InvalidOperationException("No nightly run after trading cutoff.");
            if (slot.Value.UtcDateTime >= approvedUtc && slot.Value.AddHours(1) <= now) due.Add(day);
        }
        return due.ToArray();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A failed check or failed notification must never stop the sales worker.
        string lastResult = null;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        do
        {
            try
            {
                var pilot = SquareSalesNightlyPilot.FromConfiguration(configuration);
                if (pilot == null || !configuration.GetValue<bool>("SquareToFourthSales:UploadToFourth") ||
                    !configuration.GetValue("SquareToFourthSales:ScheduleEnabled", true)) continue;
                var schedule = schedules.Single(x=>x.JobType == typeof(PushNightlyDataToSquareUSTimeZoneJob));
                var clock = SquareSalesTradingClock.ForSales("Europe/London",
                    configuration[$"SquareToFourthSales:StoreTradingDayCutovers:{pilot.StoreIntegrationId}"],
                    configuration["SquareToFourthSales:TradingDayCutover"]);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(35));
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<FourthPipelineContext>();
                var r = await CheckAsync(db,pilot,clock,schedule.CronExpression,DateTimeOffset.UtcNow,timeout.Token);
                var missing = string.Join(", ",r.Missing.Select(x=>x.ToString("yyyy-MM-dd")));
                var key = $"{pilot.StoreIntegrationId}/{r.Through}/{missing}";
                if (key == lastResult) continue;
                lastResult = key;
                logger.LogInformation("Nightly pilot monitor brand {BrandId} store {StoreIntegrationId}: checked {CheckedDays} nights through {LastDay}; unresolved {Gaps}.",
                    pilot.BrandId,pilot.StoreIntegrationId,r.Checked,r.Checked == 0 ? "none" : r.Through.ToString("yyyy-MM-dd"),r.Missing.Length);
                if (r.Missing.Length != 0)
                    logger.LogWarning("Unresolved nightly sales dates: {Dates}. No replay attempted.", missing);
                await alerts.NotifySafelyAsync(new PipelineFailureAlert
                {
                    Gap=new NightlyGapSnapshot(pilot.BrandId,pilot.StoreIntegrationId,r.Missing),
                    Scope="Store", BrandName=r.Brand, StoreName=r.Store, DataType="SalesCsv", Status="NightlySalesGap",
                    Summary=$"No verified empty-day result or successful delivery for: {missing}. Check runs and receipts before taking action. The monitor has not resent any files.",
                    CorrelationId=Guid.NewGuid().ToString("N")
                },logger);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                var key = "error/" + DateTime.UtcNow.ToString("yyyy-MM-dd");
                if (key == lastResult) continue;
                lastResult = key;
                logger.LogError("Nightly pilot monitor unavailable ({FailureType}). Sales scheduling unchanged.",ex.GetType().Name);
                await alerts.NotifySafelyAsync(new PipelineFailureAlert
                {
                    Scope="Job", DataType="SalesCsv", Status="NightlyMonitorUnavailable",
                    Summary="Could not check the scheduled store. Check database access, pilot approval and the nightly cutoff. This does not stop delivery.",
                    FailureType=ex.GetType().Name, CorrelationId=Guid.NewGuid().ToString("N")
                },logger);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
