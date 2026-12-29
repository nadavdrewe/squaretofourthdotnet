using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using Microsoft.EntityFrameworkCore;

// A read-only production check of the deployed worker assembly. This program
// never stages a delivery claim or constructs a Fourth Gateway upload client.
if (args is not ["--read-only-camden-proof"]) return 2;
const int brand = 5, store = 3, referenceRun = 4101;
const string location = "L5G96FAQ3PSC1", site = "CAMDEN";
const string digest = "0264AACE22082DB572B09AA78EC4B01331689FAE2C2B30325C41159D6AFE8D71";
const string mapping = "66FFBAF0E62360119453549F400E3A75DC5EB8F9FED432FFD23D2BDD59446518";
var day = new DateOnly(2026, 12, 8);
var clock = new SquareSalesTradingClock("Europe/London", new TimeOnly(4, 0));
var (start, end) = clock.Window(day);
var step = "check only existing Camden delivery receipt";
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(70));
var ct = deadline.Token;
try
{
    await using var db = new FourthPipelineContext();
    var receipt = await Receipt();
    step = "verify production API-only evidence";
    var run = await db.PipelineRunRecords.AsNoTracking().SingleAsync(x => x.Id == referenceRun && x.BrandId == brand &&
        x.StoreIntegrationId == store && x.SquareLocationId == location && x.FourthLocationCode == site && x.RowCount == 52 &&
        x.PeriodStartUtc == start && x.PeriodEndUtc == end && x.Status == "Preview", ct);
    var savedBytes = Encoding.UTF8.GetBytes(run.Payload);
    Require(Hash(savedBytes) == digest, "Stored CSV changed");
    var externalEvents = await db.PipelineEventLogs.AsNoTracking().CountAsync(x => x.PipelineRunRecordId == referenceRun &&
        (x.EventType == SquareDailySalesDispatchReview.ComparisonEvent || x.EventType == SquareDailySalesDispatchReview.DashboardEvent), ct);
    Require(externalEvents == 0, "This run is no longer a zero-report API-only example");
    Require(await Gate(mapping, digest) && !await Gate(mapping, new string('0', 64)) &&
        !await Gate(new string('0', 64), digest), "API-only gate did not accept and reject the expected evidence");

    step = "reproduce the CSV with the candidate worker assembly without sending";
    var fresh = await SquarePosSalesPreview.BuildAsync(db, brand, store, "Production", day,
        clock.Cutover, DateTimeOffset.UtcNow, ct);
    var net = fresh.Evidence.Measures.Single(x => x.Key == "net-tenders");
    var checks = fresh.Evidence.Measures.Single(x => x.Key == "checks");
    Require(fresh.LocationId == location && fresh.StartUtc == start && fresh.EndUtc == end &&
        fresh.Rows == 52 && fresh.Groups.UnclassifiedRows == 0 && fresh.MappingSha256 == mapping &&
        fresh.Holds.Count == 0 && !fresh.Provisional && net.Square == 16.60m && net.Fourth == 16.60m &&
        checks.Square == 7 && checks.Fourth == 7 && fresh.Payload.AsSpan().SequenceEqual(savedBytes), "Live Square replay changed");
    step = "check receipt again";
    Require(await Receipt() == receipt, "Receipt changed during the proof");
    Console.WriteLine(JsonSerializer.Serialize(new { ApiOnlyGate = "Passed", ReviewEvents = externalEvents,
        WrongDigestAndMappingRejected = true, WindowStartUtc = start, WindowEndUtc = end, Rows = fresh.Rows,
        ExpectedChecks = 7, SquareGBP = net.Square, CsvGBP = net.Fourth, SHA256 = digest,
        receipt.Id, receipt.Status, receipt.HttpStatusCode, receipt.OutcomeAtUtc, FourthRequests = 0 }));
    return 0;

    Task<bool> Gate(string map, string sha) =>
        SquareDailySalesDispatchReview.HasMatchingReviewAsync(db, brand, store, location, site, start, end, map, sha, ct);
    async Task<ReceiptFingerprint> Receipt()
    {
        Require(!await db.PosGatewayConnections.AsNoTracking().AnyAsync(x => x.Enabled, ct), "Found an enabled Fourth route");
        Require(await db.PosGatewayConnections.AsNoTracking().AnyAsync(x => x.StoreIntegrationId == store &&
            x.StoreIntegration.Store.BrandId == brand && x.Environment == "Production" && x.SiteLocationCode == site &&
            !x.Enabled && x.ApprovedAtUtc == null, ct), "Camden route no longer disabled and staged");
        var row = await db.PosSalesSubmissions.AsNoTracking().Where(x => x.BrandId == brand && x.StoreIntegrationId == store)
            .Select(x => new { x.Id, x.TradingDate, x.PeriodStartUtc, x.PeriodEndUtc, x.SquareLocationId, x.FourthSiteCode,
                x.FileName, x.PayloadSha256, x.PayloadBytes, x.RowCount, x.Status, x.HttpStatusCode, x.OutcomeAtUtc }).SingleAsync(ct);
        Require(row.Id == 1 && row.TradingDate == day && row.PeriodStartUtc == start && row.PeriodEndUtc == end &&
            row.SquareLocationId == location && row.FourthSiteCode == site && row.PayloadSha256 == digest &&
            row.FileName == "BBAGEL-CAMDEN-2026-12-08.csv" && row.PayloadBytes == 29_444 && row.RowCount == 52 &&
            row.Status == "FileReceived" && row.HttpStatusCode == 200 && row.OutcomeAtUtc.HasValue, "Unexpected Camden receipt");
        return new(row.Id, row.Status, row.HttpStatusCode, row.OutcomeAtUtc);
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { Step = step,
        Error = ex is ProofFailure ? ex.Message : ex.GetType().Name, FourthRequests = 0 }));
    return 1;
}

static void Require(bool condition, string error) { if (!condition) throw new ProofFailure(error); }
static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
file sealed class ProofFailure(string message) : Exception(message);
file sealed record ReceiptFingerprint(int Id, string Status, int? HttpStatusCode, DateTime? OutcomeAtUtc);
