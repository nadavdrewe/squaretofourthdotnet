using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace squareservice.pipeline.fourth.com.Services;

public sealed record StoreLaunch(int Brand, int Integration, string Location, DateOnly Date)
{
    public bool Due(DateTimeOffset now)
    {
        var uk = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(now, "Europe/London");
        return uk.DateTime >= Date.ToDateTime(new TimeOnly(8,0));
    }

    public PipelineFailureAlert Notice(string brand, string store, DateOnly? received)
    {
        var key = FormattableString.Invariant($"store-launch/{Brand}/{Integration}/{Location}/{Date:yyyyMMdd}/{received.HasValue}");
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0,16));
        return new()
        {
            LaunchEventId=id, CorrelationId=id.ToString("N"), Scope="Store", BrandName=brand, StoreName=store,
            Status=received.HasValue ? "First sales file received by Fourth" : "Scheduled go-live",
            Summary=received.HasValue
                ? $"Fourth acknowledged the first sales file for trading date {received:yyyy-MM-dd} on or after the planned launch ({Date:yyyy-MM-dd}). This confirms receipt, not import."
                : $"Planned Square launch: {Date:yyyy-MM-dd}. Check store activation, permissions and the Fourth mapping before trading. This is a reminder, not confirmation of sales or delivery."
        };
    }
}

// Only the Windows service has the durable, single-reader email outbox.
public sealed class StoreLaunchMonitor(IServiceScopeFactory scopes, IConfiguration config,
    IPipelineAlertService mail, ILogger<StoreLaunchMonitor> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!SmtpPipelineAlertTransport.IsWindowsService) return;
        var path = Path.Combine(AppContext.BaseDirectory, "store-launches.json");
        string loaded = null;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try
            {
                if (!File.Exists(path) || !config.GetValue<bool>("PipelineAlerts:Enabled")) continue;
                var json = await File.ReadAllTextAsync(path, ct);
                var plan = JsonSerializer.Deserialize<StoreLaunch[]>(json);
                if (plan == null || plan.Any(x=>x == null || x.Brand <= 0 || x.Integration <= 0 ||
                    string.IsNullOrWhiteSpace(x.Location) || x.Date == default) ||
                    plan.Select(x=>(x.Brand,x.Integration)).Distinct().Count() != plan.Length)
                    throw new InvalidDataException();
                if (loaded != json)
                {
                    log.LogInformation("Store launch notifications loaded: {Count} stores, {Due} due at startup or reload.",
                        plan.Length, plan.Count(x=>x.Due(DateTimeOffset.UtcNow)));
                    loaded = json;
                }
                foreach (var launch in plan.Where(x => x.Due(DateTimeOffset.UtcNow)))
                {
                    try
                    {
                        var sent = launch.Notice("", "", launch.Date).LaunchEventId.Value;
                        if (File.Exists(Path.Combine(SmtpPipelineAlertTransport.WorkerSecretDirectory,
                            "AlertOutbox", sent.ToString("N") + ".sent"))) continue;
                        using var scope = scopes.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<FourthPipelineContext>();
                        await CheckAsync(db, launch, ct);
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested)
                    {
                        log.LogWarning("Launch check failed for store {Store}: {Type}",launch.Integration,e.GetType().Name);
                    }
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Store launch plan unavailable: {Type}",e.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    private async Task CheckAsync(FourthPipelineContext db, StoreLaunch launch, CancellationToken ct)
    {
        var store = await db.SquareStoreConfigs.AsNoTracking()
            .Where(x => x.StoreIntegrationId == launch.Integration && x.LocationId == launch.Location &&
                x.StoreIntegration.Store.BrandId == launch.Brand)
            .Select(x => new { x.StoreIntegration.Store.Name, Brand=x.StoreIntegration.Store.Brand.Name })
            .SingleAsync(ct);
        await mail.NotifyFailureAsync(launch.Notice(store.Brand,store.Name,null));
        var date = await FirstReceiptAsync(db, launch, ct);
        if (date.HasValue) await mail.NotifyFailureAsync(launch.Notice(store.Brand,store.Name,date));
    }

    public static Task<DateOnly?> FirstReceiptAsync(FourthPipelineContext db, StoreLaunch launch, CancellationToken ct) =>
        db.PosSalesSubmissions.AsNoTracking()
            .Where(x => x.BrandId == launch.Brand && x.StoreIntegrationId == launch.Integration &&
                x.SquareLocationId == launch.Location && x.TradingDate >= launch.Date &&
                x.Status == "FileReceived" && x.OutcomeAtUtc != null && x.RowCount > 0 &&
                db.PosGatewayConnections.Any(g => g.StoreIntegrationId == launch.Integration &&
                    g.Environment == "Production" && g.SiteLocationCode == x.FourthSiteCode &&
                    x.GatewayOrigin != "" && g.FilesUrl.StartsWith(x.GatewayOrigin + "/")))
            .OrderBy(x=>x.OutcomeAtUtc).Select(x=>(DateOnly?)x.TradingDate).FirstOrDefaultAsync(ct);
}
