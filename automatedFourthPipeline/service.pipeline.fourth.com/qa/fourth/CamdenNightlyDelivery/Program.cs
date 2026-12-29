using System.Data;
using System.Text.Json;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;

if (args.Length != 1 || args[0] is not ("--check-camden" or "--enable-camden" or "--rollback-camden")) return 2;
const int brand = 5, store = 3;
const string location = "L5G96FAQ3PSC1", site = "CAMDEN";
const string applicationMapping = "66FFBAF0E62360119453549F400E3A75DC5EB8F9FED432FFD23D2BDD59446518";
const string receiptHash = "0264AACE22082DB572B09AA78EC4B01331689FAE2C2B30325C41159D6AFE8D71";
const string approval = "2026-12-12 operator confirmed 8 Dec import; B Bagel Camden pilot only, Square trading days 9 Dec onwards, no 8 Dec resend.";
var action = args[0];
var phase = "database";
try
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    var ct = timeout.Token;
    await using var db = new FourthPipelineContext();
    await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
    phase = "only staged Camden production connection";
    var row = await db.PosGatewayConnections.Include(x => x.StoreIntegration.Store.Brand).SingleAsync(x =>
        x.StoreIntegrationId == store && x.Environment == PosGatewayConnections.Production, ct);
    var exactScope = row.StoreIntegration.Store.BrandId == brand && row.StoreIntegration.Store.Brand.Name == "B Bagel" &&
        row.StoreIntegration.Store.Name == "Camden" && row.SiteLocationCode == site;
    Need(exactScope);
    if (action == "--rollback-camden")
    {
        if (row.Enabled && row.ApprovalReference == approval && row.ApprovedMappingSha256 == applicationMapping)
        {
            row.Enabled = false;
            row.ApprovalReference = null;
            row.ApprovedAtUtc = null;
            row.ApprovedMappingSha256 = null;
            PosGatewayConnections.PersistApprovalReset(db, row);
            await db.SaveChangesAsync(ct);
        }
        else Need(!row.Enabled && row.ApprovedAtUtc == null && row.ApprovalReference == null);
        await transaction.CommitAsync(ct);
        Console.WriteLine("Camden production delivery is disabled; no receipt or credentials changed.");
        return 0;
    }
    Need(row.StoreIntegration.Active && row.StoreIntegration.Store.Active && row.StoreIntegration.Store.Brand.Active);
    Need(!await db.PosGatewayConnections.AsNoTracking().AnyAsync(x => x.Enabled && x.Id != row.Id, ct));
    phase = "mapping and exact prior receipt";
    var mapping = await PosGatewayConnections.ReadMappingAsync(db, brand, store, ct);
    Need(mapping?.Sha256 == applicationMapping && mapping.Destination.SquareLocationId == location &&
        mapping.Destination.SiteLocationCode == site && mapping.Destination.RevenueCentreCode == site &&
        string.IsNullOrWhiteSpace(mapping.Destination.UnitId));
    var original = await db.PosSalesSubmissions.AsNoTracking().SingleAsync(x => x.Id == 1 && x.BrandId == brand &&
        x.StoreIntegrationId == store && x.TradingDate == new DateOnly(2026, 12, 8), ct);
    Need(original.Status == "FileReceived" && original.HttpStatusCode == 200 && original.SquareLocationId == location &&
        original.FourthSiteCode == site && original.PayloadSha256 == receiptHash && original.RowCount == 52 &&
        original.PayloadBytes == 29_444 && original.OutcomeAtUtc.HasValue);
    phase = "staged endpoint and encrypted credential check";
    Need(PosGatewayConnections.CreateClient(row).Origin == original.GatewayOrigin &&
        !string.IsNullOrWhiteSpace(SquareOAuthSecretStorage.FromEnvironment().OpenPosGatewayPassword(brand, row)));
    if (action == "--enable-camden" && !row.Enabled)
    {
        phase = "approve this store only";
        Need(row.ApprovalReference == null && row.ApprovedAtUtc == null && row.ApprovedMappingSha256 == null);
        row.Enabled = true;
        row.ApprovalReference = approval;
        row.ApprovedAtUtc = DateTime.UtcNow;
        row.ApprovedMappingSha256 = mapping.Sha256;
        await db.SaveChangesAsync(ct);
    }
    if (row.Enabled)
    {
        phase = "verify the worker can resolve exactly the approved connection";
        Need(row.ApprovalReference == approval && await PosGatewayConnections.IsSameScheduledConnectionAsync(
            db, brand, store, mapping.Destination, row, ct));
    }
    await transaction.CommitAsync(ct);
    Console.WriteLine(JsonSerializer.Serialize(new { Brand = "B Bagel", Store = "Camden", row.Enabled, row.ApprovedAtUtc,
        mapping.Sha256, OriginalReceipt = original.Id, GatewayRequests = 0 }));
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { Phase = phase, Error = ex.GetType().Name, GatewayRequests = 0 }));
    return 1;
}

static void Need(bool value) { if (!value) throw new InvalidOperationException(); }
