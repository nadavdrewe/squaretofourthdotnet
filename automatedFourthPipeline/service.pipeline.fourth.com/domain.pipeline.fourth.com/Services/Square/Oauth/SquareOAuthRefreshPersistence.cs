using System;
using System.Linq;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;
using shared.pipeline.fouth.com.Enums;
using Square;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    public static class SquareOAuthRefreshPersistence
    {
        // The portal and worker may both refresh. A response from an old
        // credential generation must never overwrite a reconnect or a newer write.
        public static async Task<bool> TryApplyAsync(FourthPipelineContext db, BaseCredential credential, ObtainTokenResponse response, string origin,
            SquareOAuthSecretStorage storage = null)
        {
            storage ??= SquareOAuthSecretStorage.FromEnvironment();
            var revised = new BaseCredential
            {
                Id = credential.Id,
                BrandId = credential.BrandId,
                StoreId = credential.StoreId,
                RefreshToken = storage.ReadRefreshToken(credential),
                SupplimentalData2 = credential.SupplimentalData2
            };
            SquareOAuthTokenService.ApplyTokenResponse(revised, response,
                environment: SquareOAuthEnvironment.GetEnvironmentFromBaseUrl(SquareOAuthTokenService.ValidateSquareOrigin(origin)));
            storage.ProtectTokens(revised, credential);
            await using var transaction = db.Database.CurrentTransaction == null
                ? await db.Database.BeginTransactionAsync()
                : null;
            var changed = await db.CredentialsPool.Where(x => x.Id == credential.Id && x.Active &&
                    x.CredentialType == CredentialTypes.SquareApi && x.BrandId == credential.BrandId && x.StoreId == credential.StoreId &&
                    x.WhenUpdatedUTC == credential.WhenUpdatedUTC && x.ClientId == credential.ClientId && x.ClientSecret == credential.ClientSecret &&
                    x.BaseEndpoint == credential.BaseEndpoint && x.SupplimentalData2 == credential.SupplimentalData2 &&
                    x.RefreshToken == credential.RefreshToken && x.LatestAccessToken == credential.LatestAccessToken)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.LatestAccessToken, revised.LatestAccessToken)
                    .SetProperty(x => x.RefreshToken, revised.RefreshToken)
                    .SetProperty(x => x.SupplimentalData2, revised.SupplimentalData2)
                    .SetProperty(x => x.WhenUpdatedUTC, revised.WhenUpdatedUTC));
            if (changed == 1)
            {
                var backup = await db.BackupCredentials.AsNoTracking().SingleOrDefaultAsync(x => x.CredentialId == credential.Id);
                if (backup != null)
                {
                    var binding = SquareOAuthTokenMetadata.FromStoredValue(revised.SupplimentalData2);
                    if (binding == null || backup.BrandId != credential.BrandId || backup.SquareOAuthApplicationId != binding.SquareOAuthApplicationId ||
                        backup.Environment != binding.SquareEnvironment || backup.MerchantId != binding.SquareMerchantId ||
                        (backup.SquareClientId != null && backup.SquareClientId != credential.ClientId) ||
                        backup.IncludesInventory != SquareOAuthReadScopes.HasInventory(binding.SquareScopes) ||
                        (backup.IncludesAttendance.HasValue && (binding.SquareScopes == null ||
                            backup.IncludesAttendance.Value != binding.SquareScopes.Contains("TIMECARDS_READ", StringComparer.Ordinal))))
                        throw new InvalidOperationException("The Square credential backup does not match its active grant.");
                    storage.WriteBackupTokens(backup, storage.ReadAccessToken(revised), storage.ReadRefreshToken(revised));
                    var backedUp = await db.BackupCredentials.Where(x => x.CredentialId == backup.CredentialId &&
                            x.BrandId == backup.BrandId && x.SquareOAuthApplicationId == backup.SquareOAuthApplicationId &&
                            x.Environment == backup.Environment && x.MerchantId == backup.MerchantId &&
                            x.SquareClientId == backup.SquareClientId && x.IncludesAttendance == backup.IncludesAttendance &&
                            x.IncludesInventory == backup.IncludesInventory)
                        .ExecuteUpdateAsync(set => set.SetProperty(x => x.EncryptedAccessToken, backup.EncryptedAccessToken)
                            .SetProperty(x => x.EncryptedRefreshToken, backup.EncryptedRefreshToken)
                            .SetProperty(x => x.AccessTokenExpiresAt, response.ExpiresAt)
                            .SetProperty(x => x.BackedUpAtUtc, revised.WhenUpdatedUTC));
                    if (backedUp != 1)
                        throw new InvalidOperationException("The Square credential backup changed during refresh.");
                }
            }
            if (transaction != null) await transaction.CommitAsync();

            // Synchronize the caller's tracked snapshot without a second write.
            var entry = db.Entry(credential);
            if (entry.State != EntityState.Detached)
            {
                await entry.ReloadAsync();
                if (entry.State == EntityState.Detached) throw new InvalidOperationException("Square credential was removed.");
            }
            else if (changed == 1)
            {
                credential.LatestAccessToken = revised.LatestAccessToken;
                credential.RefreshToken = revised.RefreshToken;
                credential.SupplimentalData2 = revised.SupplimentalData2;
                credential.WhenUpdatedUTC = revised.WhenUpdatedUTC;
            }
            return changed == 1;
        }
    }
}
