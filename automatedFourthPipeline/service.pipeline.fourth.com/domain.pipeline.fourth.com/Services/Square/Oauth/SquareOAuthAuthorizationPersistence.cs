using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using shared.pipeline.fouth.com.Enums;
using Square;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    public enum SquareOAuthActivationOutcome { Connected, NoLongerAvailable, Superseded, DifferentSellerOrEnvironment }

    public static class SquareOAuthAuthorizationPersistence
    {
        public const string DisconnectedState = "square-oauth-disconnected-locally";
        private const string CancelledState = "square-oauth-cancelled";

        public static async Task<bool> CreatePendingAsync(FourthPipelineContext db, BaseCredential credential,
            CancellationToken ct = default)
        {
            if (!credential.BrandId.HasValue) return false;
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await LockBrandAsync(db, transaction, credential.BrandId.Value, ct);
            if (!await db.Brands.AnyAsync(b => b.Id == credential.BrandId && b.Active, ct)) return false;
            db.CredentialsPool.Add(credential);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        }

        public static async Task<bool> DisconnectLocallyAsync(FourthPipelineContext db, int brandId, int expectedCredentialId,
            CancellationToken ct = default)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await LockBrandAsync(db, transaction, brandId, ct);

            var credentials = db.CredentialsPool.Where(c => c.BrandId == brandId && c.StoreId == null &&
                c.CredentialType == CredentialTypes.SquareApi);
            var currentId = await credentials.Where(c => c.Active).OrderByDescending(c => c.Id)
                .Select(c => (int?)c.Id).FirstOrDefaultAsync(ct);
            if (currentId != expectedCredentialId) return false;

            var now = DateTime.UtcNow;
            await credentials.Where(c => c.Active || c.SupplimentalData2 == null ||
                    c.LatestAccessToken != null || c.RefreshToken != null || c.ClientSecret != null)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(c => c.SupplimentalData1, c => c.Active ? DisconnectedState :
                        c.SupplimentalData2 == null ? CancelledState : c.SupplimentalData1)
                    .SetProperty(c => c.Active, false)
                    .SetProperty(c => c.LatestAccessToken, (string)null)
                    .SetProperty(c => c.RefreshToken, (string)null)
                    .SetProperty(c => c.ClientSecret, (string)null)
                    .SetProperty(c => c.WhenUpdatedUTC, now), ct);
            await db.BackupCredentials.Where(x => x.BrandId == brandId).ExecuteDeleteAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        }

        public static bool MatchesPending(BaseCredential credential, string nonce, DateTime utcNow,
            out SquareOAuthPendingAuthorization pending)
        {
            pending = SquareOAuthPendingAuthorization.FromStoredValue(credential?.SupplimentalData1);
            return pending != null && !credential.Active && credential.BrandId.HasValue && !credential.StoreId.HasValue &&
                credential.CredentialType == CredentialTypes.SquareApi && credential.SupplimentalData2 == null &&
                credential.BaseEndpoint == SquareOAuthEnvironment.GetBaseUrl(pending.Environment) &&
                pending.CreatedAtUtc > utcNow.Subtract(SquareConnectionInvites.AttemptLifetime) && pending.CreatedAtUtc <= utcNow &&
                !string.IsNullOrEmpty(nonce) && CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(pending.Nonce), Encoding.UTF8.GetBytes(nonce));
        }

        public static async Task<bool> TryClaimAsync(FourthPipelineContext db, BaseCredential credential, string nonce, DateTime utcNow,
            CancellationToken ct = default)
        {
            if (!MatchesPending(credential, nonce, utcNow, out var pending)) return false;
            if (pending.InviteId is int inviteId)
            {
                var invite = await SquareConnectionInvites.FindCompletableAsync(db, inviteId, credential.BrandId.Value,
                    pending.SquareOAuthApplicationId.Value, pending.CreatedAtUtc, ct);
                if (invite == null || !InvitationMatches(invite, pending.Scopes, pending.ExpectedMerchantId, pending.Environment) ||
                    !await SquareConnectionInvites.HasCurrentTargetAsync(db, invite, ct)) return false;
            }
            var count = await db.CredentialsPool.Where(x => x.Id == credential.Id && !x.Active && x.StoreId == null &&
                    x.CredentialType == CredentialTypes.SquareApi && x.BrandId == credential.BrandId &&
                    x.ClientId == credential.ClientId && x.BaseEndpoint == credential.BaseEndpoint &&
                    x.SupplimentalData2 == null && x.SupplimentalData1 == credential.SupplimentalData1 &&
                    db.Brands.Any(b => b.Id == x.BrandId && b.Active) &&
                    db.SquareOAuthApplications.Any(a => a.Id == pending.SquareOAuthApplicationId && a.Active &&
                        a.ApplicationId == x.ClientId && a.Environment == pending.Environment))
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.SupplimentalData1, (string)null)
                    .SetProperty(x => x.WhenUpdatedUTC, utcNow), ct);
            return count == 1;
        }

        public static async Task<SquareOAuthActivationOutcome> ActivateAsync(FourthPipelineContext db, int credentialId, int brandId,
            int applicationId, string clientId, string environment, string[] scopes, ObtainTokenResponse result,
            CancellationToken ct = default, SquareOAuthSecretStorage storage = null, int? connectionInviteId = null)
        {
            if (string.IsNullOrWhiteSpace(result?.MerchantId) || string.IsNullOrWhiteSpace(result.AccessToken) ||
                string.IsNullOrWhiteSpace(result.RefreshToken) ||
                (environment != SquareOAuthEnvironment.Production && environment != SquareOAuthEnvironment.Sandbox))
                return SquareOAuthActivationOutcome.NoLongerAvailable;

            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await SquareOAuthRevocationPersistence.LockApplicationAsync(db, transaction, applicationId, ct);
            await LockBrandAsync(db, transaction, brandId, ct);

            var brandCredentials = db.CredentialsPool.Where(x => x.BrandId == brandId && x.StoreId == null &&
                x.CredentialType == CredentialTypes.SquareApi);
            var credential = await brandCredentials.FirstOrDefaultAsync(x => x.Id == credentialId, ct);
            var origin = SquareOAuthEnvironment.GetBaseUrl(environment);
            if (credential == null || credential.Active || credential.SupplimentalData1 != null || credential.SupplimentalData2 != null ||
                credential.ClientId != clientId || credential.BaseEndpoint != origin ||
                !await db.Brands.AnyAsync(x => x.Id == brandId && x.Active, ct) ||
                !await db.SquareOAuthApplications.AnyAsync(x => x.Id == applicationId && x.Active &&
                    x.ApplicationId == clientId && x.Environment == environment, ct))
                return SquareOAuthActivationOutcome.NoLongerAvailable;
            if (await SquareOAuthRevocationPersistence.WasRevokedSinceAsync(db, applicationId, environment,
                result.MerchantId, credential.WhenCreatedUTC, ct))
                return SquareOAuthActivationOutcome.NoLongerAvailable;
            SquareConnectionInvite invite = null;
            if (connectionInviteId is int inviteId)
            {
                invite = await SquareConnectionInvites.FindCompletableAsync(db, inviteId, brandId, applicationId, credential.WhenCreatedUTC, ct);
                if (invite == null || !InvitationMatches(invite, scopes, result.MerchantId, environment) ||
                    !await SquareConnectionInvites.HasCurrentTargetAsync(db, invite, ct))
                    return SquareOAuthActivationOutcome.NoLongerAvailable;
            }

            var existing = await brandCredentials.Where(x => x.Id != credentialId && (x.Active || x.SupplimentalData2 != null))
                .OrderByDescending(x => x.Id).ToListAsync(ct);
            // Preserve seller ownership across reconnects, even if the previous token is inactive.
            var previous = existing.FirstOrDefault(x => !string.IsNullOrWhiteSpace(
                SquareOAuthTokenMetadata.FromStoredValue(x.SupplimentalData2)?.SquareMerchantId));
            if (SquareOAuthReadScopes.HasInventory(scopes) && invite == null &&
                (previous == null || !previous.Active || previous.ClientId != clientId ||
                    SquareOAuthTokenMetadata.FromStoredValue(previous.SupplimentalData2)?.SquareOAuthApplicationId != applicationId))
                return SquareOAuthActivationOutcome.NoLongerAvailable;
            if (previous != null)
            {
                if (previous.Id > credentialId) return SquareOAuthActivationOutcome.Superseded;
                var binding = SquareOAuthTokenMetadata.FromStoredValue(previous.SupplimentalData2);
                if (binding.SquareMerchantId != result.MerchantId || binding.GetEnvironment(previous.BaseEndpoint) != environment)
                    return SquareOAuthActivationOutcome.DifferentSellerOrEnvironment;
                if (previous.Active && SquareOAuthReadScopes.HasInventory(binding.SquareScopes) && !SquareOAuthReadScopes.HasInventory(scopes))
                    return SquareOAuthActivationOutcome.Superseded;
            }

            foreach (var replaced in existing.Where(x => x.Active))
            {
                replaced.Active = false;
                replaced.WhenUpdatedUTC = DateTime.UtcNow;
                replaced.LatestAccessToken = null;
                replaced.RefreshToken = null;
            }

            credential.Active = true;
            credential.ClientSecret = null;
            SquareOAuthTokenService.ApplyTokenResponse(credential, result, requireRefreshToken: true,
                environment: environment, scopes: scopes, squareOAuthApplicationId: applicationId);
            storage ??= SquareOAuthSecretStorage.FromEnvironment();
            var backup = new BackupCredential
            {
                CredentialId = credentialId, BrandId = brandId, SquareOAuthApplicationId = applicationId,
                SquareClientId = clientId,
                IncludesAttendance = scopes?.Contains("TIMECARDS_READ", StringComparer.Ordinal),
                IncludesInventory = SquareOAuthReadScopes.HasInventory(scopes),
                Environment = environment, MerchantId = result.MerchantId, AccessTokenExpiresAt = result.ExpiresAt,
                ConsentStartedAtUtc = credential.WhenCreatedUTC, BackedUpAtUtc = credential.WhenUpdatedUTC
            };
            storage.WriteBackupTokens(backup, result.AccessToken, result.RefreshToken);
            storage.ProtectTokens(credential);
            db.BackupCredentials.Add(backup);
            await db.SaveChangesAsync(ct);
            await db.BackupCredentials.Where(x => x.BrandId == brandId && x.CredentialId != credentialId).ExecuteDeleteAsync(ct);
            if (invite != null)
            {
                var completedAt = DateTime.UtcNow;
                await db.SquareConnectionInvites.Where(x => x.Id == invite.Id)
                    .ExecuteUpdateAsync(x => x.SetProperty(i => i.CompletedAtUtc, completedAt), ct);
            }
            await transaction.CommitAsync(ct);
            return SquareOAuthActivationOutcome.Connected;
        }

        private static bool InvitationMatches(SquareConnectionInvite invite, string[] scopes, string merchantId, string environment) =>
            invite.Environment == environment && (invite.ExpectedMerchantId == null || invite.ExpectedMerchantId == merchantId) &&
            scopes != null && new HashSet<string>(scopes, StringComparer.Ordinal)
                .SetEquals(SquareOAuthReadScopes.ForConsent(invite.IncludeAttendance, invite.IncludeInventory));

        internal static Task LockBrandAsync(FourthPipelineContext db, IDbContextTransaction transaction, int brandId, CancellationToken ct) =>
            db.Database.IsSqlServer()
                ? SquareSqlTransactionLock.AcquireAsync(db, transaction,
                    "SquareOAuthBrand:" + brandId.ToString(CultureInfo.InvariantCulture), ct)
                : Task.CompletedTask;
    }
}
