using System.Text.Json;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using web.pipeline.fourth.com.Controllers;
using web.pipeline.fourth.com.Models;
using web.pipeline.fourth.com.Services;

var qa = args is ["--read-only-pipeline-inventory"];
if (!qa && args is not ["--read-only-bbagel-inventory-readiness"]) return 2;
var brandId = qa ? 6 : 5;
var storeId = qa ? 2 : 3;
const string env = SquareOAuthEnvironment.Production;
var phase = "Confirm existing seller and app binding";
try
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    var ct = deadline.Token;
    await using var db = new FourthPipelineContext();
    var brand = await db.Brands.AsNoTracking().SingleAsync(x => x.Id == brandId && x.Active, ct);
    Need(qa ? brand.Name.StartsWith("Square Production OAuth Test - Pipeline.London", StringComparison.Ordinal) : brand.Name == "B Bagel");
    var credential = await SquareWorkerOAuthProbe.BrandCredentials(db, brandId).AsNoTracking().SingleAsync(ct);
    var binding = SquareOAuthTokenMetadata.FromStoredValue(credential.SupplimentalData2);
    var config = new SquareOAuthConfigurationService(Options.Create(new SquareOAuthOptions()), db);
    Need(binding?.SquareOAuthApplicationId is > 0 && binding.SquareEnvironment == env);
    var app = await config.GetApplicationAsync(binding.SquareOAuthApplicationId!.Value);
    Need(SquareMerchantStatusPolicy.IsBound(credential, binding, app) && config.TryValidate(app, out _, out _) &&
        new Uri(app.RedirectUri).AbsoluteUri == "https://squaretofourth.store/oauthredirect/accept");

    phase = "Check the encrypted sales pair and matching backup";
    if (qa) Need(binding.SquareMerchantId == "MLQEAGBFY878C" && app.Id == 2);
    var scopes = SquareOAuthReadScopes.ForConsent(false, qa);
    var expected = SquareOAuthReadScopes.ForConsent(false, true);
    Need(new HashSet<string>(binding.SquareScopes, StringComparer.Ordinal).SetEquals(scopes));
    var backup = await db.BackupCredentials.AsNoTracking().SingleAsync(x => x.CredentialId == credential.Id, ct);
    var secrets = SquareOAuthSecretStorage.FromEnvironment();
    var inspection = SquareMerchantStatusPolicy.Inspect(credential, backup, binding, secrets);
    Need(inspection.Access == "Encrypted · readable" && inspection.Refresh == "Encrypted · readable" &&
        inspection.Backup == "Encrypted · matches current pair" && backup.IncludesAttendance == false && backup.IncludesInventory == qa);

    phase = "Verify the live Square token and exact current scopes without refreshing";
    var status = await SquareOAuthGrantValidator.RetrieveStatusAsync(SquareOAuthEnvironment.ProductionBaseUrl,
        secrets.ReadAccessToken(credential), ct);
    Need(status != null && status.Errors?.Any() != true && status.ClientId == credential.ClientId &&
        status.MerchantId == binding.SquareMerchantId && new HashSet<string>(status.Scopes, StringComparer.Ordinal).SetEquals(scopes));
    if (qa)
    {
        phase = "Verify the Pipeline.London test merchant's exact Camden location and inventory read";
        const string qaLocation = "LCHAV2HR43WPG";
        var validator = new SquareOAuthGrantValidator();
        var oauth = new Square.ObtainTokenResponse { MerchantId = binding.SquareMerchantId,
            AccessToken = secrets.ReadAccessToken(credential), RefreshToken = secrets.ReadRefreshToken(credential) };
        await validator.CheckAsync(env, app.ApplicationId, oauth, scopes, ct, qaLocation);
        await validator.RequireInventoryReadAsync(oauth.AccessToken, qaLocation, ct);
        Need(!db.ChangeTracker.HasChanges());
        Console.WriteLine(JsonSerializer.Serialize(new { TestMerchant = "Pipeline.London", Location = "Camden QA",
            CurrentScopes = scopes, InventoryReadPassed = true, EncryptedPairMatchesBackup = true,
            backup.ConsentStartedAtUtc, InvitesIssued = 0, Refreshes = 0, InventoryWrites = 0, FourthRequests = 0 }));
        return 0;
    }
    phase = "Verify the active Camden Square location";
    var location = await SquareWorkerOAuthProbe.VerifyAsync(db, new(brandId, storeId, env, false, true), ct);
    Need(location == SquareWorkerProbeOutcome.ScopedReadPassed);

    phase = "Check portal upgrade eligibility without issuing a code";
    var adminForm = new SquareConnectionInvitesController(db, config, null)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestAborted = ct } }
    };
    adminForm.ViewData = new ViewDataDictionary(new EmptyModelMetadataProvider(), adminForm.ModelState);
    var result = await adminForm.Manage(brandId) as ViewResult;
    Need(result?.ViewData["CanUpgradeInventory"] is true && !db.ChangeTracker.HasChanges());
    Console.WriteLine(JsonSerializer.Serialize(new { CurrentScopes = scopes, ScopeAdded = expected.Except(scopes),
        SquareLocationRead = location.ToString(), Callback = app.RedirectUri, EncryptedPairMatchesBackup = true,
        UpgradeEligible = true, InvitesIssued = 0, Refreshes = 0, FourthRequests = 0 }));
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { Stage = phase, ErrorType = ex.GetType().Name,
        InvitesIssued = 0, Refreshes = 0, FourthRequests = 0 }));
    return 1;
}

static void Need(bool condition) { if (!condition) throw new InvalidOperationException(); }
