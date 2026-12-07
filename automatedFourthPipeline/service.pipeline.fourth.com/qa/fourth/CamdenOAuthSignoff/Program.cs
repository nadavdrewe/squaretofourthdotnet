using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;
using Square;

// QA-only. The dated Camden refund fixture has one explicitly invoked Fourth Test
// action; all evidence modes remain isolated from Fourth and cannot start the scheduler.
const int brandId = 6, applicationId = 2, previousSalesCredential = 10;
const string sellerId = "MLQEAGBFY878C", locationId = "LCHAV2HR43WPG";
const string callback = "https://squaretofourth.store/oauthredirect/accept";
const string environment = SquareOAuthEnvironment.Production;
var refundTest = args is ["--camden-refund-test-preflight"] or ["--camden-refund-test-submit", CamdenFourthRefundTest.Digest];
if (!refundTest && args is not ["--pre-consent"] and not ["--read-only"] and not ["--refresh"] and not ["--retail-returns-20261204"])
{
    Console.Error.WriteLine("Usage: CamdenOAuthSignoff --pre-consent | --read-only | --refresh | --retail-returns-20261204 | --camden-refund-test-preflight | --camden-refund-test-submit <pinned SHA-256>");
    return 2;
}

var refresh = args[0] == "--refresh";
var pendingConsent = args[0] == "--pre-consent";
var stage = "prepare the protected evidence process";
try
{
    Need(!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ConnectionStrings__FourthSalesPipelineContext")));
    var storage = SquareOAuthSecretStorage.FromEnvironment();
    storage.RequireActiveKey();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(70));
    var ct = deadline.Token;
    await using var db = new FourthPipelineContext();
    var scopes = SquareOAuthReadScopes.ForConsent(includeAttendance: false, includeInventory: !pendingConsent);
    stage = "verify the Camden production binding and encrypted token pair";
    var brand = await db.Brands.AsNoTracking().SingleAsync(b => b.Id == brandId && b.Active, ct);
    Need(brand.Name.StartsWith("Square Production OAuth Test - Pipeline.London", StringComparison.Ordinal));
    var app = await db.SquareOAuthApplications.AsNoTracking().SingleAsync(a => a.Id == applicationId && a.Active, ct);
    Need(app.Environment == environment && app.RedirectUri == callback);
    var before = await Snapshot();
    if (refundTest)
    {
        stage = "check the pinned Camden Fourth Test file and one-off submission ledger";
        return await CamdenFourthRefundTest.RunAsync(db, storage, args[0] == "--camden-refund-test-submit", ct);
    }
    if (pendingConsent)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { CamdenOnly = true, AwaitingInventoryConsent = true,
            EncryptedSalesPrimaryAndBackupMatch = true, CredentialId = before.Credential.Id, SquareCalls = 0, FourthCalls = 0 }));
        return 0;
    }

    var grant = new SquareOAuthGrantValidator();
    await VerifyAtSquare(before.Access, before.Refresh);
    if (args[0] == "--retail-returns-20261204")
    {
        stage = "read the exact Camden cash-return evidence";
        return await CamdenRetailReturnEvidence.ReadAsync(before.Access, locationId, ct);
    }
    var after = before;
    var didRefresh = false;
    if (refresh)
    {
        stage = "refresh the isolated Camden credential under the production lock";
        var tokens = new SquareOAuthTokenService();
        var observed = await SquareOAuthCredentialRefresh.GetAccessTokenAsync(db, before.Credential,
            SquareOAuthTokenService.GetCredentialBaseUrl, async (current, origin, due) =>
            {
                if (!due) return null;
                Need(current.Id == before.Credential.Id && current.ClientId == app.ApplicationId &&
                    current.WhenUpdatedUTC == before.Credential.WhenUpdatedUTC && current.LatestAccessToken == before.Credential.LatestAccessToken &&
                    origin == SquareOAuthEnvironment.ProductionBaseUrl);
                var result = await tokens.RefreshSquareToken(app.ApplicationId, storage.ReadAppSecret(app),
                    storage.ReadRefreshToken(current), baseUrl: origin, cancellationToken: ct);
                didRefresh = true;
                return result;
            }, cancellationToken: ct, forceRefresh: true, storage: storage, readStatus: grant.ReadTokenStatusAsync);
        stage = "check the renewed grant and matching backup";
        after = await Snapshot();
        Need(didRefresh && after.Credential.Id == before.Credential.Id && after.Consent == before.Consent &&
            after.BackedUp > before.BackedUp && after.Credential.WhenUpdatedUTC > before.Credential.WhenUpdatedUTC &&
            Same(observed, after.Access));
        await VerifyAtSquare(after.Access, after.Refresh);
    }

    stage = "recheck the active credential did not change during the final read";
    var checkedAgain = await Snapshot();
    Need(checkedAgain.Credential.Id == after.Credential.Id && checkedAgain.Credential.WhenUpdatedUTC == after.Credential.WhenUpdatedUTC &&
        checkedAgain.BackedUp == after.BackedUp && Same(checkedAgain.Access, after.Access) && Same(checkedAgain.Refresh, after.Refresh));
    Console.WriteLine(JsonSerializer.Serialize(new { CamdenOnly = true, LiveExactScopesVerified = scopes,
        CamdenInventoryReadPassed = true, RefreshedInThisRun = didRefresh, EncryptedPrimaryAndBackupMatch = true,
        CredentialId = after.Credential.Id, ConsentStartedUtc = after.Consent, BackupUpdatedUtc = after.BackedUp,
        FourthCalls = 0, InventoryWrites = 0 }));
    return 0;

    async Task VerifyAtSquare(string access, string refreshToken)
    {
        stage = "verify the seller, production app and exact scopes with Square";
        await grant.CheckAsync(environment, app.ApplicationId,
            new ObtainTokenResponse { AccessToken = access, RefreshToken = refreshToken, MerchantId = sellerId },
            scopes, ct, requiredLocationId: locationId);
        stage = "read inventory at the verified Camden location";
        await grant.RequireInventoryReadAsync(access, locationId, ct);
    }

    async Task<SnapshotResult> Snapshot()
    {
        var row = await SquareWorkerOAuthProbe.BrandCredentials(db, brandId).AsNoTracking().SingleAsync(ct);
        var binding = SquareOAuthTokenMetadata.FromStoredValue(row.SupplimentalData2);
        Need((pendingConsent ? row.Id == previousSalesCredential : row.Id > previousSalesCredential) && row.ClientId == app.ApplicationId &&
            row.BaseEndpoint == SquareOAuthEnvironment.ProductionBaseUrl && binding != null &&
            binding.SquareMerchantId == sellerId && binding.SquareEnvironment == environment && binding.SquareOAuthApplicationId == applicationId &&
            binding.SquareScopes?.Length == scopes.Length && new HashSet<string>(scopes, StringComparer.Ordinal).SetEquals(binding.SquareScopes));
        var backup = await db.BackupCredentials.AsNoTracking().SingleAsync(x => x.BrandId == brandId && x.CredentialId == row.Id, ct);
        Need(backup.IncludesInventory == !pendingConsent && backup.IncludesAttendance == false && backup.MerchantId == sellerId &&
            backup.SquareOAuthApplicationId == applicationId && backup.SquareClientId == row.ClientId && backup.Environment == environment &&
            backup.AccessTokenExpiresAt == binding.SquareAccessTokenExpiresAt &&
            Encrypted(row.LatestAccessToken) && Encrypted(row.RefreshToken) && Encrypted(backup.EncryptedAccessToken) &&
            Encrypted(backup.EncryptedRefreshToken));
        var access = storage.ReadAccessToken(row);
        var refreshToken = storage.ReadRefreshToken(row);
        Need(Same(access, storage.ReadBackupAccessToken(backup)) && Same(refreshToken, storage.ReadBackupRefreshToken(backup)));
        return new(row, access, refreshToken, backup.ConsentStartedAtUtc, backup.BackedUpAtUtc);
    }
}
catch (CamdenFourthRefundTest.HoldException ex)
{
    Console.Error.WriteLine($"Camden Fourth Test held: {ex.Message}.");
    return 4;
}
catch (CamdenRetailReturnEvidence.EvidenceException ex)
{
    Console.Error.WriteLine($"Camden native return evidence held: {ex.Message}.");
    return 4;
}
catch (Exception ex)
{
    // Never report token strings, scopes returned for a mismatched seller, SQL details, or API bodies.
    Console.Error.WriteLine($"Camden sign-off stopped during {stage} ({ex.GetType().Name}).");
    return 1;
}

static void Need([DoesNotReturnIf(false)] bool condition)
{
    if (!condition) throw new InvalidOperationException("Camden evidence did not match the required pilot binding.");
}

static bool Encrypted(string? value) => value?.StartsWith("sqenc:v1:", StringComparison.Ordinal) == true;

static bool Same(string? left, string? right)
{
    if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
    var a = Encoding.UTF8.GetBytes(left);
    var b = Encoding.UTF8.GetBytes(right);
    try { return CryptographicOperations.FixedTimeEquals(a, b); }
    finally { CryptographicOperations.ZeroMemory(a); CryptographicOperations.ZeroMemory(b); }
}

sealed record SnapshotResult(data.pipeline.fourth.com.Models.Credentials.BaseCredential Credential,
    string Access, string Refresh, DateTime Consent, DateTime BackedUp);
