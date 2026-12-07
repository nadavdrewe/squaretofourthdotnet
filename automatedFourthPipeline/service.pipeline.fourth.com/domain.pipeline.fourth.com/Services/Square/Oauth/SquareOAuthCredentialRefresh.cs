using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;
using shared.pipeline.fouth.com.Enums;
using Square;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    public static class SquareOAuthCredentialRefresh
    {
        public static async Task<string> GetAccessTokenAsync(
            FourthPipelineContext db, BaseCredential credential, Func<BaseCredential, string> getOrigin,
            Func<BaseCredential, string, bool, Task<ObtainTokenResponse>> validateAndMaybeRefresh,
            TimeSpan refreshAhead = default, CancellationToken cancellationToken = default, bool forceRefresh = false,
            SquareOAuthSecretStorage storage = null,
            Func<string, string, CancellationToken, Task<RetrieveTokenStatusResponse>> readStatus = null)
        {
            storage ??= SquareOAuthSecretStorage.FromEnvironment();
            EnsureActiveSquareCredential(credential);
            var origin = getOrigin(credential);
            if (!forceRefresh && !SquareOAuthTokenService.IsRefreshDue(credential, DateTime.UtcNow.Add(refreshAhead)))
            {
                await validateAndMaybeRefresh(credential, origin, false);
                return RequireToken(credential, storage);
            }

            // Both hosts must share the DB and lock name. Compare-and-set alone does
            // not prevent a losing caller from sending a refresh request to Square.
            if (!db.Database.IsSqlServer() || credential.Id <= 0)
                throw new InvalidOperationException("Square token refresh requires a persisted SQL Server credential.");
            var brandId = credential.BrandId;
            var storeId = credential.StoreId;
            var clientId = credential.ClientId;
            var originalUpdate = credential.WhenUpdatedUTC;
            var binding = SquareOAuthTokenMetadata.FromStoredValue(credential.SupplimentalData2);
            var id = credential.Id;
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await SquareSqlTransactionLock.AcquireAsync(db, transaction,
                "SquareOAuthRefresh:" + id.ToString(CultureInfo.InvariantCulture), cancellationToken);

            var entry = db.Entry(credential);
            BaseCredential current;
            if (entry.State == EntityState.Detached)
                current = await db.CredentialsPool.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
            else
            {
                await entry.ReloadAsync(cancellationToken);
                current = entry.State == EntityState.Detached ? null : credential;
            }
            EnsureActiveSquareCredential(current);
            var currentBinding = SquareOAuthTokenMetadata.FromStoredValue(current.SupplimentalData2);
            if (current.BrandId != brandId || current.StoreId != storeId || getOrigin(current) != origin ||
                current.ClientId != clientId || currentBinding?.SquareOAuthApplicationId != binding?.SquareOAuthApplicationId ||
                (!string.IsNullOrWhiteSpace(binding?.SquareMerchantId) && currentBinding?.SquareMerchantId != binding.SquareMerchantId))
                throw new InvalidOperationException("Square connection changed during refresh. Retry with the current connection.");

            var due = (forceRefresh && originalUpdate == current.WhenUpdatedUTC) ||
                SquareOAuthTokenService.IsRefreshDue(current, DateTime.UtcNow.Add(refreshAhead));
            if (due && string.IsNullOrWhiteSpace(current.RefreshToken))
                throw new InvalidOperationException("The Square connection has no refresh token.");
            if (due)
                storage.RequireWritable(current.LatestAccessToken, current.RefreshToken);
            var response = await validateAndMaybeRefresh(current, origin, due);
            if (due)
                await SquareOAuthGrantValidator.ValidateRefreshedGrantAsync(current, response, origin, cancellationToken, readStatus);
            if (due && !await SquareOAuthRefreshPersistence.TryApplyAsync(db, current, response, origin, storage))
                throw new InvalidOperationException("Square connection changed during refresh. Retry with the current connection.");

            var accessToken = RequireToken(current, storage);
            await transaction.CommitAsync();
            return accessToken;
        }

        private static void EnsureActiveSquareCredential(BaseCredential credential)
        {
            if (credential == null || !credential.Active || credential.CredentialType != CredentialTypes.SquareApi)
                throw new InvalidOperationException("An active Square credential is required.");
        }

        private static string RequireToken(BaseCredential credential, SquareOAuthSecretStorage storage) =>
            !string.IsNullOrWhiteSpace(credential.LatestAccessToken)
                ? storage.ReadAccessToken(credential)
                : throw new InvalidOperationException("Square credential does not have a usable access token.");
    }
}
