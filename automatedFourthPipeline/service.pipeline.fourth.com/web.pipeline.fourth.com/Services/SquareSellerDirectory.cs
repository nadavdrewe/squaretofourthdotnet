using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Square;

namespace web.pipeline.fourth.com.Services;

public sealed class SquareSellerDirectory(FourthPipelineContext db, SquareOAuthSecretStorage storage, IMemoryCache cache)
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false });
    public async Task<string> NameAsync(int brandId, string environment, string merchantId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(merchantId) || environment is not ("Production" or "Sandbox")) return null;
        var saved = await db.SquareSellerProfiles.FindAsync(new object[]{brandId,environment,merchantId}, ct);
        if (saved?.VerifiedUtc > DateTime.UtcNow.AddDays(-1)) return saved.BusinessName;
        var retry = ("seller-name-retry", brandId, environment, merchantId);
        if (cache.TryGetValue(retry, out _)) return saved?.BusinessName;
        var credentials = await SquareWorkerOAuthProbe.BrandCredentials(db, brandId).AsNoTracking().ToListAsync(ct);
        var current = credentials.FirstOrDefault(c => {
            var m = SquareOAuthTokenMetadata.FromStoredValue(c.SupplimentalData2);
            return m?.SquareEnvironment == environment && m.SquareMerchantId == merchantId &&
                m.SquareOAuthApplicationId > 0 && c.LatestAccessToken?.StartsWith("sqenc:v1:", StringComparison.Ordinal) == true;
        });
        if (current == null) return saved?.BusinessName;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var sdk = new SquareClient(storage.ReadAccessToken(current), new ClientOptions {
                BaseUrl = SquareOAuthEnvironment.GetBaseUrl(environment), HttpClient = Http });
            var result = await sdk.Merchants.GetAsync(new Square.Merchants.GetMerchantsRequest { MerchantId = "me" }, cancellationToken: deadline.Token);
            var name = result.Merchant?.BusinessName?.Trim();
            if (result.Errors?.Any() == true || result.Merchant?.Id != merchantId || string.IsNullOrEmpty(name) || name.Length > 512)
                throw new InvalidOperationException();
            var profile = saved ?? new SquareSellerProfile { BrandId=brandId, Environment=environment, MerchantId=merchantId };
            profile.BusinessName = name; profile.VerifiedUtc = DateTime.UtcNow;
            if (saved == null) db.SquareSellerProfiles.Add(profile);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { db.Entry(profile).State = EntityState.Detached; }
            return name;
        }
        catch (Exception ex) when (ex is SquareException or HttpRequestException or InvalidOperationException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            cache.Set(retry, true, TimeSpan.FromMinutes(2));
            return saved?.BusinessName;
        }
    }
}
