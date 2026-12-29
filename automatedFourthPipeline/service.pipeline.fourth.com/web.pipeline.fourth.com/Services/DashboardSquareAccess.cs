using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using shared.pipeline.fouth.com.Enums;
using Square;

namespace web.pipeline.fourth.com.Services;

public sealed class DashboardLoginStates(IMemoryCache cache)
{
    private sealed class Attempt { public int Used; public string Browser; }
    public (string State, string Browser) Create()
    {
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var browser = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        cache.Set("viewer-login:" + state, new Attempt { Browser = browser }, TimeSpan.FromMinutes(10));
        return (state, browser);
    }
    public bool Consume(string state, string browser)
    {
        if (state?.Length != 64 || browser?.Length != 64 ||
            !cache.TryGetValue<Attempt>("viewer-login:" + state, out var attempt) ||
            !string.Equals(browser, attempt.Browser, StringComparison.Ordinal) ||
            Interlocked.Exchange(ref attempt.Used, 1) != 0) return false;
        cache.Remove("viewer-login:" + state);
        return true;
    }
}

public sealed class DashboardSquareAccess(FourthPipelineContext db, IConfiguration config)
{
    public const string Scheme = "SquareDashboardViewer", PolicyScheme = "NightlySalesAccess";
    public const string CookieName = "__Host-SquareToFourth.Viewer", MerchantClaim = "viewer:seller", BrandClaim = "viewer:brand";
    public const string Callback = "/dashboard-access/callback", Scope = "MERCHANT_PROFILE_READ";
    public string AppId => config["DashboardSquare:ClientId"];
    public string Secret => config["DashboardSquare:ClientSecret"];
    public string RedirectUri => config["DashboardSquare:RedirectUri"];

    public async Task<bool> ConfiguredAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(AppId) || string.IsNullOrWhiteSpace(Secret) ||
            !Uri.TryCreate(RedirectUri, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" || uri.AbsolutePath != Callback ||
            AppId == config["SquareOAuth:Production:ClientId"] || AppId == config["SquareOAuth:Sandbox:ClientId"]) return false;
        return !await db.SquareOAuthApplications.AnyAsync(x => x.ApplicationId == AppId, ct) &&
               !await db.CredentialsPool.AnyAsync(x => x.CredentialType == CredentialTypes.SquareApi && x.ClientId == AppId, ct);
    }

    public static bool Verified(string app, string seller, RetrieveTokenStatusResponse status, DateTimeOffset now) =>
        !string.IsNullOrWhiteSpace(app) && !string.IsNullOrWhiteSpace(seller) && status != null &&
        status.Errors?.Any() != true && status.ClientId == app && status.MerchantId == seller &&
        status.Scopes?.SequenceEqual(new[] { Scope }, StringComparer.Ordinal) == true &&
        DateTimeOffset.TryParse(status.ExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expiry) && expiry > now;

    public async Task<int?> BrandAsync(string seller, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(seller)) return null;
        // Select binding metadata ONLY. Do not open sales access/refresh tokens or app secrets.
        var candidates = await db.CredentialsPool.AsNoTracking().Where(x => x.Active && x.StoreId == null &&
            x.BrandId != null && x.Brand.Active && x.CredentialType == CredentialTypes.SquareApi &&
            x.BaseEndpoint == SquareOAuthEnvironment.ProductionBaseUrl)
            .Select(x => new { x.BrandId, x.ClientId, x.SupplimentalData2 }).ToListAsync(ct);
        var apps = await db.SquareOAuthApplications.AsNoTracking().Where(x => x.Active && x.Environment == SquareOAuthEnvironment.Production)
            .Select(x => new { x.Id, x.ApplicationId }).ToDictionaryAsync(x => x.Id, ct);
        var matches = candidates.Where(x => {
            var m = SquareOAuthTokenMetadata.FromStoredValue(x.SupplimentalData2);
            return m?.SquareMerchantId == seller && m.SquareEnvironment == SquareOAuthEnvironment.Production &&
                m.SquareOAuthApplicationId is int id && apps.TryGetValue(id, out var app) && x.ClientId == app.ApplicationId && x.ClientId != AppId;
        }).ToArray();
        return matches.Length == 1 && candidates.Count(x => x.BrandId == matches[0].BrandId) == 1 ? matches[0].BrandId : null;
    }
}
