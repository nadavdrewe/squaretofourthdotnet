using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using com.fourth.pipeline.pos.Services.SalesApi;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;

// Restricted to the first B Bagel Camden file. Do not use for corrections or nightly delivery.
var send = args is ["--send-camden-dec08-once"];
var audit = args is ["--audit-camden-dec08-receipt"];
if (!send && !audit && args is not ["--verify-camden-dec08"]) return 2;
const int brand = 5, store = 3, reviewedRun = 4101;
const string site = "CAMDEN", location = "L5G96FAQ3PSC1";
const string digest = "0264AACE22082DB572B09AA78EC4B01331689FAE2C2B30325C41159D6AFE8D71";
const string name = "BBAGEL-CAMDEN-2026-12-08.csv";
var day = new DateOnly(2026, 12, 8);
var clock = new SquareSalesTradingClock("Europe/London", new TimeOnly(4, 0));
var (start, end) = clock.Window(day);
var stage = "Verify saved file";
var uploadStarted = false;
int? claimId = null;
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
var ct = deadline.Token;
await using var db = new FourthPipelineContext();
try
{
    var run = await db.PipelineRunRecords.AsNoTracking().SingleAsync(x => x.Id == reviewedRun && x.BrandId == brand &&
        x.StoreIntegrationId == store && x.SquareLocationId == location && x.FourthLocationCode == site &&
        x.PeriodStartUtc == start && x.PeriodEndUtc == end && x.Status == "Preview" && x.RowCount == 52 &&
        x.DataType == "SquareDailyReconciliation", ct);
    var bytes = Encoding.UTF8.GetBytes(run.Payload);
    Need(Hash(bytes) == digest && SquarePosCsvStructure.Check(bytes).Count == 0, "Saved file changed");
    stage = "Verify mapping and staged live gateway";
    var connection = await ReadConnection();
    var mapping = await PosGatewayConnections.ReadMappingAsync(db, brand, store, ct);
    Need(mapping?.Destination is { SquareLocationId: location, SiteLocationCode: site, RevenueCentreCode: site, UnitId: "" },
        "Camden mapping changed");
    var gateway = PosGatewayConnections.CreateClient(connection);
    var password = SquareOAuthSecretStorage.FromEnvironment().OpenPosGatewayPassword(brand, connection);
    Need(!string.IsNullOrWhiteSpace(password), "Staged password unavailable");
    var candidate = new PosSalesSubmission { BrandId = brand, StoreIntegrationId = store, SquareLocationId = location,
        FourthSiteCode = site, GatewayOrigin = gateway.Origin, TradingDate = day, PeriodStartUtc = start,
        PeriodEndUtc = end, PayloadSha256 = digest, FileName = name, RowCount = 52, PayloadBytes = bytes.LongLength };
    var ledger = new PosSalesSubmissionLedger(db);
    stage = "Check for prior delivery";
    var prior = await ledger.InspectPriorDispatchAsync(candidate, ct);
    PosSalesSubmission receipt = null;
    if (audit)
    {
        var entries = await db.PosSalesSubmissions.AsNoTracking().Where(x => x.BrandId == brand &&
            x.StoreIntegrationId == store && (x.TradingDate == day || (x.PeriodStartUtc < end && x.PeriodEndUtc > start)))
            .Take(2).ToArrayAsync(ct);
        Need(entries.Length == 1, "Missing or duplicate receipt");
        receipt = entries[0];
        Need(prior is { Reason: "FileReceived", Comparison: "ExactPayloadReplay", DestinationChanged: false } &&
            prior.PriorSubmissionId == receipt.Id && receipt.SquareLocationId == location &&
            receipt.FourthSiteCode == site && receipt.FileName == name && receipt.HttpStatusCode == 200 &&
            receipt.RowCount == 52 && receipt.PayloadBytes == bytes.LongLength && receipt.OutcomeAtUtc >= receipt.ClaimedAtUtc,
            "Stored receipt does not identify the exact reviewed file");
    }
    else
        Need(prior == null, prior?.Reason ?? "Prior delivery");
    stage = "Reconcile fresh Square API data to the exact CSV";
    var fresh = await SquarePosSalesPreview.BuildAsync(db, brand, store, PosGatewayConnections.Production,
        day, clock.Cutover, DateTimeOffset.UtcNow, ct);
    Need(fresh.LocationId == location && fresh.StartUtc == start && fresh.EndUtc == end &&
        fresh.MappingSha256 == mapping!.Sha256 && fresh.Rows == 52 && fresh.Groups.UnclassifiedRows == 0 &&
        fresh.Groups.SiteCode == site && fresh.Groups.RevenueCentreCodes.SequenceEqual([site]) &&
        fresh.Evidence.CsvStatus(fresh.Provisional, fresh.Rows, fresh.Holds) == SquareDailyCsvStatus.Reconciled &&
        fresh.Payload.AsSpan().SequenceEqual(bytes), "API replay did not reproduce the reviewed file");
    Match("checks", 7);
    Match("tenders", 16.60m);
    Match("net-tenders", 16.60m);
    Match("item-tax", 2.77m);
    Match("refunds", 0);
    Match("captured", 16.60m, false);
    Need(fresh.Evidence.TimingEntryCount == 0, "Unexpected payment timing");
    var proof = new { ReviewedRun = reviewedRun, StartUtc = start, EndUtc = end, PayloadSha256 = digest,
        MappingSha256 = mapping.Sha256, File = name, Rows = fresh.Rows, Checks = 7, Square = 16.60m, Csv = 16.60m,
        Vat = 2.77m, Refunds = 0, NightlyEnabled = false };
    if (!send)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { Verified = true, proof, FourthFileRequests = 0,
            Receipt = receipt == null ? null : new { receipt.Id, receipt.Status, receipt.HttpStatusCode, receipt.PayloadBytes,
                receipt.OutcomeAtUtc, DuplicateGuard = prior.Reason } }));
        return 0;
    }
    stage = "Claim one-off submission";
    var claim = await ledger.TryClaimWithPayloadAsync(candidate, clock, bytes, ct);
    Need(claim.Acquired, claim.ExistingStatus ?? "Claim not acquired");
    claimId = candidate.Id;
    stage = "Recheck exact staged gateway and mapping after claim";
    try
    {
        var current = await ReadConnection();
        Need(current.Id == connection.Id && current.StagedAtUtc == connection.StagedAtUtc &&
            current.Username == connection.Username && current.EncryptedPassword == connection.EncryptedPassword &&
            (await PosGatewayConnections.ReadMappingAsync(db, brand, store, ct))?.Sha256 == fresh.MappingSha256,
            "Gateway credentials or mapping changed");
    }
    catch
    {
        await ledger.RecordHoldBeforeSendAsync(candidate);
        throw;
    }
    stage = "Send once and record Fourth response";
    uploadStarted = true;
    using var uploadDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    var result = await gateway.UploadAsync(connection.Username, password, name, bytes, uploadDeadline.Token);
    await ledger.RecordOutcomeAsync(candidate, result);
    Console.WriteLine(JsonSerializer.Serialize(new { proof, SubmissionId = candidate.Id, Outcome = candidate.Status,
        result.StatusCode, result.ReceiptSize, ImportVerified = false }));
    return result.Outcome == PosUploadOutcome.FileReceived ? 0 : 4;

    async Task<PosGatewayConnection> ReadConnection()
    {
        var row = await db.PosGatewayConnections.AsNoTracking().SingleAsync(x => x.StoreIntegrationId == store &&
            x.StoreIntegration.Active && x.StoreIntegration.Store.Active && x.StoreIntegration.Store.Brand.Active &&
            x.StoreIntegration.Store.BrandId == brand && x.StoreIntegration.Store.Brand.Name == "B Bagel" &&
            x.StoreIntegration.Store.Name == "Camden" && x.Environment == "Production", ct);
        Need(!row.Enabled && row.SiteLocationCode == site && row.ApprovedAtUtc == null &&
            row.ApprovalReference == null && row.ApprovedMappingSha256 == null &&
            row.TokenUrl == "https://api.fourth.com/api/eposgateway/Token" &&
            row.FilesUrl == "https://api.fourth.com/api/eposgateway/api/files", "Production gateway is not the expected disabled route");
        return row;
    }
    void Match(string key, decimal value, bool requireCsv = true)
    {
        var metric = fresh.Evidence.Measures.Single(x => x.Key == key);
        Need(metric.Square == value && (!requireCsv || metric.Fourth == value), "Unexpected " + key);
    }
}
catch (Exception e)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { Stage = stage, Error = e is PilotHold ? e.Message : e.GetType().Name,
        SubmissionId = claimId, UploadStarted = uploadStarted }));
    return 1;
}

static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
static void Need(bool ok, string reason) { if (!ok) throw new PilotHold(reason); }
file sealed class PilotHold(string reason) : Exception(reason);
