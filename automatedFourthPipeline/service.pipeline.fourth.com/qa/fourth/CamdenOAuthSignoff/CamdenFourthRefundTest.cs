using System.Security.Cryptography;
using System.Text.Json;
using com.fourth.pipeline.pos.Services.SalesApi;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;

// Dated, one-off Test only. Not a general refund uploader. It cannot submit a
// different file, select a customer, enable the scheduler or target Production.
internal static class CamdenFourthRefundTest
{
    internal const string Digest = "CA256F00F57DF59AD718C20F1B6EF9AB4ED14E8140B66B4CC49945EAC7424183";
    private const string Filename = "CAMDEN-2026-12-02-REFUND-TEST-200GBP-TENDERS-HOLD.csv";
    private const string Site = "CAMDEN", Location = "LCHAV2HR43WPG", Day = "2026-12-02";
    private const string PriorDigest = "656FC941B170C917AFBEB534133779073FADB79DDA40BDE6B0C647E5BF546DA9";
    private const int Brand = 6, Store = 2, TestConnection = 1, Length = 39633;
    private static readonly DateOnly TradingDate = new(2026, 12, 2);

    internal static async Task<int> RunAsync(FourthPipelineContext db, SquareOAuthSecretStorage storage, bool submit, CancellationToken ct)
    {
        var ledger = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "SquareToFourth", "fourth-test-submissions");
        Require(Directory.Exists(ledger) && (File.GetAttributes(ledger) & FileAttributes.ReparsePoint) == 0,
            "the one-off Test ledger is unavailable");
        var claimPath = Path.Combine(ledger, "CAMDEN-2026-12-02-test-once.claim.json");
        var resultPath = Path.Combine(ledger, "CAMDEN-2026-12-02-test-once.result.json");
        Require(!Directory.EnumerateFiles(ledger, "CAMDEN-2026-12-02*").Any(),
            "a Camden Test record already exists for this date; check the ledger before any retry");
        using var priorClaim = JsonDocument.Parse(await File.ReadAllBytesAsync(
            Path.Combine(ledger, "CAMDEN-2026-12-01-test-once.claim.json"), ct));
        using var priorResult = JsonDocument.Parse(await File.ReadAllBytesAsync(
            Path.Combine(ledger, "CAMDEN-2026-12-01-test-once.result.json"), ct));
        Require(priorClaim.RootElement.GetProperty("PayloadSha256").GetString() == PriorDigest &&
            priorResult.RootElement.GetProperty("Outcome").GetString() == "FileReceived" &&
            priorResult.RootElement.GetProperty("ReceiptSize").GetInt64() == 1512267,
            "the earlier Camden sales Test receipt does not match the original-check baseline");

        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", Filename));
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Require(input.Length == Length, "the Camden file length does not match the reviewed fixture");
        var bytes = new byte[Length];
        await input.ReadExactlyAsync(bytes, ct);
        Require(input.ReadByte() == -1 && Convert.ToHexString(SHA256.HashData(bytes)) == Digest &&
            SquarePosCsvStructure.Check(bytes).Count == 0, "the Camden file does not match the reviewed fixture");

        await PosGatewayTestPreflight.CheckAsync(db, new(Brand, Store, null), storage, ct);
        var mapping = await PosGatewayConnections.ReadMappingAsync(db, Brand, Store, ct);
        var destination = mapping?.Destination;
        Require(destination != null && destination.SquareLocationId == Location && destination.SiteLocationCode == Site &&
            destination.RevenueCentreCode == Site && destination.UnitId == "", "the Camden Test mapping changed");
        var row = await db.PosGatewayConnections.AsNoTracking().SingleOrDefaultAsync(g => g.Id == TestConnection &&
            g.StoreIntegrationId == Store && g.StoreIntegration!.Store.BrandId == Brand && g.Environment == PosGatewayConnections.Test, ct);
        var expectedTestUser = Environment.GetEnvironmentVariable("FOURTH_QA_EXPECTED_TEST_USER");
        Require(row != null && !row.Enabled && row.ApprovalReference == null && row.ApprovedAtUtc == null &&
            row.ApprovedMappingSha256 == null && row.SiteLocationCode == Site &&
            !string.IsNullOrWhiteSpace(expectedTestUser) && row.Username == expectedTestUser &&
            row.TokenUrl == "https://api.fourth.com/api/eposgateway/Token" &&
            row.FilesUrl == "https://api.fourth.com/api/eposgateway/api/files", "the provisioned Fourth Test account or endpoint changed");
        Require(!await db.PosSalesSubmissions.AsNoTracking().AnyAsync(s => s.BrandId == Brand &&
            s.StoreIntegrationId == Store && s.TradingDate == TradingDate, ct), "a scheduled submission already exists for Camden on that date");

        var claim = new { Environment = "Test", Site, RevenueCentre = Site, TradingDate = Day, Filename,
            Bytes = Length, PayloadSha256 = Digest, MappingSha256 = mapping!.Sha256, Refunds = 8,
            RefundedPence = 20_000, ClaimedAtUtc = submit ? DateTimeOffset.UtcNow : (DateTimeOffset?)null };
        if (!submit)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { Status = "PreflightPassed", claim, FourthCalls = 0 }));
            return 0;
        }

        var client = PosGatewayConnections.CreateClient(row!);
        var password = storage.OpenPosGatewayPassword(Brand, row!);
        ct.ThrowIfCancellationRequested();
        // CreateNew and a durable flush before the first network call prevent a second POST
        // even if the caller disconnects or Fourth's response cannot be confirmed.
        WriteNew(claimPath, claim);
        var result = await client.UploadAsync(row!.Username, password, Filename, bytes, ct);
        var receipt = new { claim, Outcome = result.Outcome.ToString(), result.StatusCode, result.ReceiptSize,
            CompletedAtUtc = DateTimeOffset.UtcNow, ProductionDeliveryChanged = false, ImportVerified = false };
        WriteNew(resultPath, receipt);
        Console.WriteLine(JsonSerializer.Serialize(receipt));
        return result.Outcome == PosUploadOutcome.FileReceived ? 0 : 4;
    }

    private static void WriteNew(string path, object value)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        JsonSerializer.Serialize(file, value);
        file.Flush(flushToDisk: true);
    }

    private static void Require(bool condition, string reason) { if (!condition) throw new HoldException(reason); }
    internal sealed class HoldException(string reason) : Exception(reason);
}
