using System;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Square;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    public interface ISquareStoreLocationVerifier
    {
        Task<int> VerifyAsync(int brandId, string locationId, CancellationToken ct);
    }

    public sealed class SquareStoreLocationVerifier(FourthPipelineContext db) : ISquareStoreLocationVerifier
    {
        public Task<int> VerifyAsync(int brandId, string locationId, CancellationToken ct) =>
            VerifyAsync(brandId, locationId, ct, SquareWorkerOAuthProbe.RetrieveLocationAsync);

        public async Task<int> VerifyAsync(int brandId, string locationId, CancellationToken ct,
            Func<string, string, string, CancellationToken, Task<Location>> readLocation)
        {
            var credential = await SquareWorkerOAuthProbe.BrandCredentials(db, brandId)
                .AsNoTracking().FirstOrDefaultAsync(ct);
            var metadata = SquareOAuthTokenMetadata.FromStoredValue(credential?.SupplimentalData2);
            if (metadata?.SquareOAuthApplicationId is not > 0 || string.IsNullOrWhiteSpace(metadata.SquareMerchantId))
                throw new SquareWorkerProbeRejectedException("Connect Square for this client before activating a store mapping.");
            var origin = SquareOAuthTokenService.GetCredentialBaseUrl(credential);
            await SquareStoredOAuthApplication.ValidateAndRefreshAsync(db, credential, origin, false, ct);
            var token = SquareOAuthSecretStorage.FromEnvironment().ReadAccessToken(credential);
            if (string.IsNullOrWhiteSpace(token))
                throw new SquareWorkerProbeRejectedException("The Square connection has no stored access token.");
            var location = await readLocation(origin, token, locationId, ct);
            if (!IsActiveSellerLocation(location, locationId, metadata.SquareMerchantId))
                throw new SquareWorkerProbeRejectedException("The active Square location could not be confirmed for this seller.");
            if (origin == SquareOAuthEnvironment.ProductionBaseUrl &&
                (location.Country?.ToString() != "GB" || location.Currency?.ToString() != "GBP"))
                throw new SquareWorkerProbeRejectedException("Only UK locations using GBP can be mapped for production.");
            return credential.Id;
        }

        public static bool IsActiveSellerLocation(Location location, string expectedLocationId, string expectedMerchantId) =>
            !string.IsNullOrWhiteSpace(expectedLocationId) && !string.IsNullOrWhiteSpace(expectedMerchantId) &&
            location?.Id == expectedLocationId && location.MerchantId == expectedMerchantId &&
            location.Status == LocationStatus.Active;

        public static Task LockBrandForMappingAsync(FourthPipelineContext db, IDbContextTransaction transaction,
            int brandId, CancellationToken ct) => SquareOAuthAuthorizationPersistence.LockBrandAsync(db, transaction, brandId, ct);
    }
}
