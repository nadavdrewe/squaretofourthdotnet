using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using shared.pipeline.fourth.com;
using shared.pipeline.fouth.com.Enums;
using Square;
using web.pipeline.fourth.com.Models;
using web.pipeline.fourth.com.Services;

namespace web.pipeline.fourth.com.Controllers
{
    [Authorize(Roles = "Administrator")]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public sealed class SquareMerchantStatusController(FourthPipelineContext db, SquareOAuthSecretStorage storage,
        IMemoryCache cache, SquareOAuthGrantValidator square) : Controller
    {
        [HttpGet]
        public async Task<IActionResult> Index()
        {
            var ct = HttpContext.RequestAborted;
            var now = DateTime.UtcNow;
            var source = await db.Brands.AsNoTracking().Where(b =>
                b.InitalSetupSytemType == CredentialTypes.SquareApi ||
                b.BrandIntegrations.Any(x => x.IntegrationType == IntegrationTypes.SquareToFourthPosSales) ||
                db.SquareConnectionInvites.Any(x => x.BrandId == b.Id) ||
                db.CredentialsPool.Any(x => x.BrandId == b.Id && x.StoreId == null && x.CredentialType == CredentialTypes.SquareApi))
                .OrderBy(b => b.Name).ThenBy(b => b.Id)
                .Select(b => new
                {
                    b.Id, b.Name, b.ContactEmail, b.Active,
                    Locations = db.SquareStoreConfigs.Count(x => x.Active && x.LocationId != null && x.LocationId != "" &&
                        x.StoreIntegration.Active && x.StoreIntegration.Store.Active && x.StoreIntegration.Store.BrandId == b.Id),
                    Sales = db.FourthSalesApiStoreConfig.Count(x => x.Active && x.MappingsConfirmed &&
                        x.StoreIntegration.Active && x.StoreIntegration.Store.Active && x.StoreIntegration.Store.BrandId == b.Id),
                    Workforce = db.FourthWorkforceStoreConfigs.Count(x => x.Active && x.StoreIntegration.Active &&
                        x.StoreIntegration.Store.Active && x.StoreIntegration.Store.BrandId == b.Id)
                }).ToListAsync(ct);
            var brandIds = source.Select(x => x.Id).ToArray();
            var allCredentials = db.CredentialsPool.AsNoTracking().Where(x => x.BrandId.HasValue && brandIds.Contains(x.BrandId.Value) &&
                x.StoreId == null && x.CredentialType == CredentialTypes.SquareApi);
            var current = (await allCredentials.Where(x => x.Active).OrderByDescending(x => x.Id).ToListAsync(ct))
                .ToLookup(x => x.BrandId.Value);
            var latestIds = allCredentials.GroupBy(x => x.BrandId).Select(g => g.Max(x => x.Id));
            var latest = await allCredentials.Where(x => latestIds.Contains(x.Id))
                .Select(x => new BaseCredential { BrandId = x.BrandId, SupplimentalData1 = x.SupplimentalData1 })
                .ToDictionaryAsync(x => x.BrandId.Value, ct);
            var latestInviteIds = db.SquareConnectionInvites.Where(x => brandIds.Contains(x.BrandId))
                .GroupBy(x => x.BrandId).Select(g => g.Max(x => x.Id));
            var invites = await db.SquareConnectionInvites.AsNoTracking().Where(x => latestInviteIds.Contains(x.Id))
                .Select(x => new SquareConnectionInvite { BrandId = x.BrandId, ApplicationId = x.ApplicationId,
                    ExpiresAtUtc = x.ExpiresAtUtc, RedeemedAtUtc = x.RedeemedAtUtc, RevokedAtUtc = x.RevokedAtUtc,
                    IncludeAttendance = x.IncludeAttendance })
                .ToDictionaryAsync(x => x.BrandId, ct);
            var currentIds = current.SelectMany(x => x).Select(x => x.Id).ToArray();
            var brandsWithoutPrimary = source.Where(x => !current.Contains(x.Id)).Select(x => x.Id).ToArray();
            var savedBackups = await db.BackupCredentials.AsNoTracking()
                .Where(x => currentIds.Contains(x.CredentialId) || brandsWithoutPrimary.Contains(x.BrandId)).ToListAsync(ct);
            var backups = savedBackups.ToDictionary(x => x.CredentialId);
            var orphanBackups = savedBackups.GroupBy(x => x.BrandId)
                .ToDictionary(x => x.Key, x => x.OrderByDescending(b => b.BackedUpAtUtc).First());
            var apps = await db.SquareOAuthApplications.AsNoTracking().Select(x => new SquareOAuthApplication
                { Id = x.Id, Name = x.Name, Environment = x.Environment, ApplicationId = x.ApplicationId, Active = x.Active })
                .ToDictionaryAsync(x => x.Id, ct);
            var rows = source.Select(x =>
            {
                var credential = current[x.Id].FirstOrDefault();
                var credentialCount = current[x.Id].Count();
                var invite = invites.GetValueOrDefault(x.Id);
                var metadata = SquareOAuthTokenMetadata.FromStoredValue(credential?.SupplimentalData2);
                var app = apps.GetValueOrDefault(metadata?.SquareOAuthApplicationId ?? invite?.ApplicationId ?? 0);
                var bound = SquareMerchantStatusPolicy.IsBound(credential, metadata, app);
                var evidence = bound && metadata.SquareScopes?.Length > 0;
                var attendance = x.Workforce > 0 || (credential == null && invite?.IncludeAttendance == true) ||
                    metadata?.SquareScopes?.Contains("TIMECARDS_READ", StringComparer.Ordinal) == true;
                var inventory = SquareOAuthReadScopes.HasInventory(metadata?.SquareScopes);
                var backup = credential == null ? orphanBackups.GetValueOrDefault(x.Id) : backups.GetValueOrDefault(credential.Id);
                var (access, refresh, backupState) = SquareMerchantStatusPolicy.Inspect(credential, backup, metadata, storage);
                var expiry = DateTimeOffset.TryParse(metadata?.SquareAccessTokenExpiresAt, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var parsed) ? (DateTimeOffset?)parsed : null;
                var lastCheck = credential != null ? cache.Get<SquareMerchantLiveCheck>(Key(credential, x.Workforce > 0)) : null;
                return new SquareMerchantStatusRow(x.Id, x.Name, x.ContactEmail, x.Active,
                    SquareMerchantStatusPolicy.Stage(x.Active, bound, credentialCount, latest.GetValueOrDefault(x.Id), invite, now),
                    metadata?.SquareMerchantId, metadata?.SquareEnvironment ?? app?.Environment ??
                        (credential == null ? null : SquareOAuthEnvironment.GetEnvironmentFromBaseUrl(credential.BaseEndpoint)), app?.Name, access, refresh,
                    backupState, evidence ? SquareMerchantStatusPolicy.MissingScopes(metadata.SquareScopes, attendance, inventory) : [],
                    attendance, evidence, expiry, metadata?.RefreshedAtUtc, backup?.BackedUpAtUtc,
                    x.Locations, x.Sales, x.Workforce, bound && x.Active && credentialCount == 1 &&
                    access == "Encrypted · readable", lastCheck, bound ? credential.WhenCreatedUTC : null, inventory);
            }).ToList();
            return View(rows);
        }

        [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("square-oauth")]
        public async Task<IActionResult> Verify(int brandId)
        {
            var ct = HttpContext.RequestAborted;
            if (!await db.Brands.AnyAsync(x => x.Id == brandId && x.Active, ct)) return NotFound();
            var credentials = await SquareWorkerOAuthProbe.BrandCredentials(db, brandId).AsNoTracking().Take(2).ToListAsync(ct);
            if (credentials.Count != 1) return Conflict("Exactly one active Square credential is required.");
            var credential = credentials[0];
            var metadata = SquareOAuthTokenMetadata.FromStoredValue(credential.SupplimentalData2);
            if (metadata?.SquareOAuthApplicationId is not int appId)
                return Conflict("There is no bound Square grant to verify.");
            var app = await db.SquareOAuthApplications.AsNoTracking().FirstOrDefaultAsync(x => x.Id == appId, ct);
            if (!SquareMerchantStatusPolicy.IsBound(credential, metadata, app) ||
                credential.LatestAccessToken?.StartsWith("sqenc:v1:", StringComparison.Ordinal) != true)
                return Conflict("There is no encrypted, bound Square access token to verify.");
            var workforce = await db.FourthWorkforceStoreConfigs.AnyAsync(x => x.Active && x.StoreIntegration.Active &&
                x.StoreIntegration.Store.Active && x.StoreIntegration.Store.BrandId == brandId, ct);
            var attendance = workforce || metadata.SquareScopes?.Contains("TIMECARDS_READ", StringComparer.Ordinal) == true;
            var live = await CheckAsync(credential, metadata, attendance, ct);
            cache.Set(Key(credential, workforce), live, TimeSpan.FromMinutes(15));
            return RedirectToAction(nameof(Index), null, null, "merchant-" + brandId);
        }

        private async Task<SquareMerchantLiveCheck> CheckAsync(BaseCredential credential, SquareOAuthTokenMetadata metadata,
            bool attendance, CancellationToken ct)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(12));
            var checkedAt = DateTime.UtcNow;
            SquareMerchantLiveCheck Result(string text, string[] scopes = null, string[] missing = null) =>
                new(checkedAt, text, scopes, missing);
            try
            {
                var token = storage.ReadAccessToken(credential);
                if (string.IsNullOrWhiteSpace(token)) return Result("Stored token could not be read");
                var sandbox = metadata.SquareEnvironment == SquareOAuthEnvironment.Sandbox;
                var origin = SquareOAuthTokenService.GetCredentialBaseUrl(credential);
                string[] granted = null;
                string[] missing = null;
                if (!sandbox)
                {
                    var inventory = SquareOAuthReadScopes.HasInventory(metadata.SquareScopes);
                    var status = await square.ReadTokenStatusAsync(origin, token, limit.Token);
                    if (status == null || status.Errors?.Any() == true || status.ClientId != credential.ClientId ||
                        status.MerchantId != metadata.SquareMerchantId)
                        return Result("Square did not confirm the expected app and merchant");
                    granted = status.Scopes?.Order(StringComparer.Ordinal).Distinct().ToArray() ?? [];
                    missing = SquareMerchantStatusPolicy.MissingScopes(granted, attendance, inventory);
                    if (missing.Length != 0) return Result("Required Square permissions missing", granted, missing);
                    if (granted.Except(SquareOAuthReadScopes.ForConsent(attendance, inventory), StringComparer.Ordinal).Any())
                        return Result("Unexpected permissions — review grant", granted, missing);
                }
                var response = await square.ReadLocationsAsync(origin, token, limit.Token);
                if (response?.Errors?.Any() == true || response?.Locations?.Any(x => x != null && x.MerchantId == metadata.SquareMerchantId &&
                    !string.IsNullOrWhiteSpace(x.Id) && x.Status?.ToString() == "ACTIVE" &&
                    (sandbox || (x.Country?.ToString() == "GB" && x.Currency?.ToString() == "GBP"))) != true)
                    return Result(sandbox ? "No active Sandbox locations confirmed" : "No active UK/GBP locations confirmed", granted, missing);
                return Result(sandbox ? "Sandbox location read passed; scopes not queried" : "Square verified app, seller, permissions and UK/GBP location", granted, missing);
            }
            catch (SquareApiException ex) when (ex.StatusCode is 401 or 403)
            {
                return Result("Square rejected the token or access — check the grant");
            }
            catch (Exception ex) when (ex is SquareException or HttpRequestException or InvalidOperationException ||
                ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                return Result("Could not verify with Square; try again");
            }
        }

        private static string Key(BaseCredential c, bool workforce) =>
            $"square-merchant-status:{c.BrandId}:{c.Id}:{c.WhenUpdatedUTC.Ticks}:{workforce}";
    }
}
