using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;

if (args is not ["--read-only"]) return 2;
try
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    await using var db = new FourthPipelineContext();
    var ct = timeout.Token;
    var source = await db.SquareStoreConfigs.AsNoTracking().Where(x => x.StoreIntegration.Store.BrandId == 5 &&
        x.StoreIntegration.Store.Brand.Name == "B Bagel" && x.LocationId == "L5G96FAQ3PSC1")
        .Select(x => new { x.StoreIntegrationId, x.Active, IntegrationActive = x.StoreIntegration.Active }).SingleAsync(ct);
    var route = await db.FourthSalesApiStoreConfig.AsNoTracking().Where(x => x.StoreIntegrationId == source.StoreIntegrationId)
        .Select(x => new { x.Active, x.MappingsConfirmed }).SingleAsync(ct);
    var connections = await db.PosGatewayConnections.AsNoTracking().Where(x => x.StoreIntegrationId == source.StoreIntegrationId)
        .Select(x => new { x.Environment, x.Enabled, Approved = x.ApprovedAtUtc != null }).ToArrayAsync(ct);
    Console.WriteLine(JsonSerializer.Serialize(new { Store = "B Bagel Camden", SquareActive = source.Active,
        source.IntegrationActive, Route = route, Connections = connections }));
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("Could not verify Camden connection status: " + ex.GetType().Name);
    return 1;
}
