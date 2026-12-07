using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;
using square.pipeline.fourth.com.Services;
using domain.pipeline.fourth.com.Services.Square;
using data.pipeline.fourth.com.Models.Configs.Store;
using com.fourth.pipeline.pos.Enum;
using domain.pipeline.fourth.com.Enums;

const string seller = "MLQEAGBFY878C";
const string testName = "Square Production OAuth Test";
const string production = SquareOAuthEnvironment.Production;
const int appId = 2;

var captureSales = args.Length == 5 && args[3] == "--capture-closed-sales";
var closedPreview = captureSales || (args.Length == 5 && args[3] == "--closed-sales-preview");
if (args.Length < 3 || (!closedPreview && (args.Length > 4 || (args.Length == 4 && args[3] != "--provisional-read"))) ||
    !int.TryParse(args[0], out var brandId) || brandId <= 0 ||
    !int.TryParse(args[1], out var expectedCredentialId) || expectedCredentialId <= 0 ||
    !DateOnly.TryParseExact(args[2], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
{
    Console.Error.WriteLine("Usage: OAuthEvidence <test-brand-id> <expected-credential-id> <trading-date> [--provisional-read | --closed-sales-preview <new-csv-path> | --capture-closed-sales <empty-private-folder>]");
    return 2;
}

var start = day.ToDateTime(new TimeOnly(4, 0));
var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
var startUtc = TimeZoneInfo.ConvertTimeToUtc(start, zone);
var endUtc = TimeZoneInfo.ConvertTimeToUtc(start.AddDays(1), zone);
var now = DateTime.UtcNow;
var provisional = now < endUtc;
if (now <= startUtc || (provisional && (closedPreview || args.Length != 4)))
{
    Console.Error.WriteLine("The requested 04:00 Europe/London trading window has not closed.");
    return 2;
}
// A provisional sales read never certifies the requested trading day as closed.
var observedEndUtc = provisional ? now : endUtc;

try
{
    Require(!closedPreview || (brandId == 6 && expectedCredentialId == 10 && day == new DateOnly(2026, 11, 18)),
        "The isolated sales reconciliation QA binding and closed trading day are required.");
    var connection = Environment.GetEnvironmentVariable("ConnectionStrings__FourthSalesPipelineContext");
    Require(!string.IsNullOrWhiteSpace(connection), "Database configuration is missing.");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(closedPreview ? 180 : 75));
    await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>()
        .UseSqlServer(connection!).Options);
    var ct = deadline.Token;
    var brand = await db.Brands.AsNoTracking().SingleOrDefaultAsync(b => b.Id == brandId, ct);
    Require(brand is { Active: true } && brand.Name.StartsWith(testName, StringComparison.Ordinal),
        "Refusing a client outside the named production QA integration.");
    var credential = await SquareWorkerOAuthProbe.BrandCredentials(db, brandId).AsNoTracking().SingleAsync(ct);
    var metadata = SquareOAuthTokenMetadata.FromStoredValue(credential.SupplimentalData2);
    Require(credential.Id == expectedCredentialId && metadata?.SquareMerchantId == seller &&
        metadata.SquareOAuthApplicationId == appId && metadata.SquareEnvironment == production,
        "The credential no longer matches the expected client, seller and production application.");
    var backup = await db.BackupCredentials.AsNoTracking()
        .SingleAsync(x => x.BrandId == brandId && x.CredentialId == expectedCredentialId, ct);
    var salesScopes = SquareOAuthReadScopes.ForConsent(false);
    Require(backup.IncludesAttendance == false &&
        new HashSet<string>(metadata!.SquareScopes ?? [], StringComparer.Ordinal).SetEquals(salesScopes),
        "The stored consent is not exactly the sales-only grant expected by this pilot.");
    var invitation = await db.SquareConnectionInvites.AsNoTracking()
        .Where(x => x.BrandId == brandId && x.ApplicationId == appId && x.Environment == production)
        .OrderByDescending(x => x.Id).FirstOrDefaultAsync(ct);
    Require(invitation != null && invitation.RevokedAtUtc == null && !invitation.IncludeAttendance &&
        invitation.ExpectedMerchantId == seller && invitation.ApplicationClientId == credential.ClientId &&
        invitation.RedeemedAtUtc == backup.ConsentStartedAtUtc,
        "The verified credential is not bound to the latest seller-specific sales invitation.");
    Require(backup.MerchantId == seller && backup.Environment == production &&
        backup.SquareOAuthApplicationId == appId && backup.SquareClientId == credential.ClientId &&
        backup.AccessTokenExpiresAt == metadata!.SquareAccessTokenExpiresAt,
        "The backup does not match the original consent binding.");
    Require(Encrypted(credential.LatestAccessToken) && Encrypted(credential.RefreshToken) &&
        Encrypted(backup.EncryptedAccessToken) && Encrypted(backup.EncryptedRefreshToken),
        "Both credential copies must be encrypted.");

    var storage = SquareOAuthSecretStorage.FromEnvironment();
    var access = storage.ReadAccessToken(credential);
    var refresh = storage.ReadRefreshToken(credential);
    Require(SameSecret(access, storage.ReadBackupAccessToken(backup)) &&
        SameSecret(refresh, storage.ReadBackupRefreshToken(backup)),
        "The decrypted primary and backup token pairs do not agree.");
    var verified = await SquareWorkerOAuthProbe.VerifyAsync(db,
        new SquareWorkerProbeRequest(brandId, 0, production, Refresh: false, GrantOnly: true), ct);
    Require(verified == SquareWorkerProbeOutcome.GrantVerified, "Live Square did not verify the grant.");

    // No Fourth destination, scheduler, refresh call, token export, or database write.
    using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(20) };
    using var capture = captureSales ? new SalesReadCapture() : null;
    using var captureHttp = capture == null ? null : new HttpClient(capture, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
    var origin = SquareOAuthEnvironment.GetBaseUrl(production);
    var orders = new OrdersService(access, origin, http);
    var payments = new PaymentsService(access, origin, http);
    var refunds = new RefundsService(access, origin, http);
    var output = new List<object>();
    foreach (var locationId in closedPreview ? new[] { "LCHAV2HR43WPG" } : new[] { "LCHAV2HR43WPG", "LDGBZJHYEGD1J" })
    {
        var locationCredential = await new SquareStoreLocationVerifier(db).VerifyAsync(brandId, locationId, ct);
        Require(locationCredential == expectedCredentialId, "The approved credential changed mid-check.");
        var foundOrders = (await orders.GetOrdersForLocationByDateTimeUTC(locationId, startUtc, observedEndUtc).WaitAsync(ct)).ToArray();
        var foundPayments = (await payments.GetPaymentsForLocationByDateTimeUTC(locationId, startUtc, observedEndUtc).WaitAsync(ct))
            .Where(x => x.Status == "COMPLETED").ToArray();
        var foundRefunds = (await refunds.GetRefundsForLocationByDateTimeUTC(locationId, startUtc, observedEndUtc).WaitAsync(ct)).ToArray();
        Require(foundOrders.Length > 0 && foundPayments.Length > 0, "No completed production sales were returned.");
        output.Add(new { LocationId = locationId, SourceCompletedOrders = foundOrders.Length,
            CompletedPayments = foundPayments.Length, CompletedRefunds = foundRefunds.Length,
            CapturedPence = foundPayments.Sum(p => p.TotalMoney?.Amount ?? 0),
            RefundedPence = foundRefunds.Sum(r => r.AmountMoney?.Amount ?? 0) });
        if (closedPreview)
        {
            var client = new Square.SquareClient(access, new Square.ClientOptions { BaseUrl = origin, HttpClient = http });
            var location = (await client.Locations.ListAsync(null, ct)).Locations!.Single(x => x.Id == locationId &&
                    x.MerchantId == seller && x.Name == "Pipeline.London" && x.Country == Square.Country.Gb &&
                    x.Currency == Square.Currency.Gbp && x.Status == Square.LocationStatus.Active);
            var clock = new SquareSalesTradingClock(location.Timezone, new TimeOnly(4, 0));
            Require(clock.Window(day) == (startUtc, endUtc), "The verified location clock did not match the selected window.");
            var generator = new SquareToFourthCSVGenerator(access, origin, captureHttp ?? http);
            await generator.GatherDataForBrand().WaitAsync(ct);
            var gathered = await generator.GatherDataForLocation(startUtc, endUtc, location, clock).WaitAsync(ct);
            Require(gathered.DataGatherResult == DataGatherResult.Complete, "The connector could not gather a complete sales dataset.");
            var dataset = generator._squareLocationDatasets.Single();
            var destination = new FourthSalesExportContext(locationId, new FourthSalesApiStoreConfig
            {
                Active = true, MappingsConfirmed = true, SiteLocationCode = "PREVIEW-ONLY", RevenueCenter = "QA",
                RevenueCenterDescription = "Unsent QA", RevenueCenterMappingType = FourthSalesRevenueCenterMappingType.ByStore
            });
            var rows = generator.CreateSalesRows(destination).ToList();
            Require(rows.Count > 0, "The connector did not emit sales rows.");
            using var csv = new MemoryStream();
            SquarePosSalesPreview.WriteCsv(csv, rows);
            var bytes = csv.ToArray();
            var tender = SquareSalesTenderReconciliation.CheckCsv(generator._squareLocationDatasets, bytes);
            var detail = SquareSalesDetailReconciliation.CheckCsv(generator._squareLocationDatasets, bytes);
            var audit = SquareDailySalesAudit.Compare(generator._squareLocationDatasets, bytes, startUtc, endUtc, tender, detail);
            var holdOrders = detail.Sample.Where(x => x.Code == "ChargedModifierAllocationUnverified")
                .Select(x => x.OrderId).ToHashSet(StringComparer.Ordinal);
            var unlinked = audit.Examples.Where(x => x.Stage == "Square source" && x.Code == "CompletedPaymentNotInClosedChecks")
                .Select(x => x.SourceId).ToHashSet(StringComparer.Ordinal);
            var sourceOrderStatus = new List<object>();
            foreach (var payment in foundPayments.Where(p => p.Id != null && unlinked.Contains(p.Id) && !string.IsNullOrEmpty(p.OrderId)))
            {
                var order = (await client.Orders.GetAsync(new Square.Orders.GetOrdersRequest { OrderId = payment.OrderId! }, null, ct)).Order;
                Require(order?.Id == payment.OrderId && order?.LocationId == locationId, "Payment order fell outside the selected location.");
                sourceOrderStatus.Add(new { PaymentId = payment.Id, payment.OrderId, Pence = payment.TotalMoney?.Amount,
                    State = order!.State?.ToString(), order.ClosedAt, TenderCount = order.Tenders?.Count() ?? 0,
                    ReturnCount = order.Returns?.Count() ?? 0, OrderPence = order.TotalMoney?.Amount });
            }
            if (!captureSales)
            {
                await using var csvFile = new FileStream(args[4], FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await csvFile.WriteAsync(bytes, ct);
            }
            output.Add(new
            {
                PreviewOnly = true, Rows = rows.Count, PayloadSha256 = Convert.ToHexString(SHA256.HashData(bytes)),
                Audit = audit, TenderIssueCount = tender.IssueCount, DetailIssueCount = detail.IssueCount,
                Payments = foundPayments.Select(p => new { p.Id, p.OrderId, p.CreatedAt, Pence = p.TotalMoney?.Amount, p.SourceType }),
                Refunds = foundRefunds.Select(r => new { r.Id, r.PaymentId, r.OrderId, r.CreatedAt, r.UpdatedAt, Pence = r.AmountMoney?.Amount }),
                Checks = dataset.orders.Select(o => new { o.Id, o.ClosedAt, Pence = o.TotalMoney?.Amount,
                    PaymentIds = o.Tenders?.Select(t => t.PaymentId) }),
                LinkedPayments = dataset.paymentsForOrders.Select(p => new { p.Id, p.OrderId, p.CreatedAt, p.Status, Pence = p.TotalMoney?.Amount }),
                SourceOrderStatus = sourceOrderStatus,
                ModifierInputs = dataset.orders.SelectMany(o =>
                    (o.LineItems ?? []).Where(l => l.Modifiers?.Any() == true && ((o.Id != null && holdOrders.Contains(o.Id)) ||
                        (l.TotalMoney?.Amount == 0 && l.TotalDiscountMoney?.Amount > 0))).Select(l => new
                    {
                        OrderId = o.Id, l.Uid, l.Quantity, l.BasePriceMoney, l.VariationTotalPriceMoney, l.GrossSalesMoney,
                        l.TotalMoney, l.TotalTaxMoney, l.TotalDiscountMoney, l.TotalServiceChargeMoney,
                        l.AppliedDiscounts, l.AppliedTaxes, l.AppliedServiceCharges,
                        Modifiers = l.Modifiers!.Select(m => new { m.CatalogObjectId, m.Quantity, m.BasePriceMoney, m.TotalPriceMoney })
                    }))
            });
        }
    }
    var stillCurrent = await SquareWorkerOAuthProbe.BrandCredentials(db, brandId).AsNoTracking().SingleAsync(ct);
    Require(stillCurrent.Id == expectedCredentialId && stillCurrent.WhenUpdatedUTC == credential.WhenUpdatedUTC &&
        stillCurrent.LatestAccessToken == credential.LatestAccessToken,
        "The primary credential changed during the probe; rerun against the new version.");
    var captureHashes = capture == null ? null : await capture.SaveAsync(args[4], ct);
    Console.WriteLine(JsonSerializer.Serialize(new { BrandId = brandId, CredentialId = expectedCredentialId,
        ApplicationId = appId, MerchantId = seller, EncryptedPrimaryAndBackupMatch = true,
        Grant = verified.ToString(), metadata!.RefreshedAtUtc, backup.ConsentStartedAtUtc, backup.BackedUpAtUtc,
        StartUtc = startUtc, ObservedEndUtc = observedEndUtc, ScheduledCloseUtc = endUtc, Provisional = provisional, Sites = output, CaptureHashes = captureHashes }));
    return 0;
}
catch (EvidenceRejected ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
catch (Exception)
{
    Console.Error.WriteLine("Production OAuth evidence failed. No credentials or request bodies were printed.");
    return 1;
}

static bool Encrypted(string? token) => token?.StartsWith("sqenc:v1:", StringComparison.Ordinal) == true;
static bool SameSecret(string left, string right)
{
    if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
    var a = Encoding.UTF8.GetBytes(left);
    var b = Encoding.UTF8.GetBytes(right);
    try { return CryptographicOperations.FixedTimeEquals(a, b); }
    finally { CryptographicOperations.ZeroMemory(a); CryptographicOperations.ZeroMemory(b); }
}
static void Require(bool condition, string message)
{
    if (!condition) throw new EvidenceRejected(message);
}
sealed class EvidenceRejected(string message) : Exception(message);
