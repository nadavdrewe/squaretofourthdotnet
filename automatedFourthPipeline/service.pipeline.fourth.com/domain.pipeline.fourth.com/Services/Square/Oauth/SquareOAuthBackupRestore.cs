using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;
using shared.pipeline.fouth.com.Enums;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    public enum SquareBackupRestoreReason { MissingPrimaryRecord = 1, DatabaseRecovery = 2 }

    public sealed class SquareBackupRestoreResult(int credentialId, int applicationId, string merchantId, int auditId,
        string accessToken)
    {
        private string _accessToken = accessToken;
        public int CredentialId { get; } = credentialId;
        public int ApplicationId { get; } = applicationId;
        public string MerchantId { get; } = merchantId;
        public int AuditId { get; } = auditId;
        // Not a property or record component: never serializes or appears in ToString().
        public string TakeAccessToken() => Interlocked.Exchange(ref _accessToken, null);
    }

    public sealed class SquareOAuthBackupRestore(FourthPipelineContext db, SquareOAuthSecretStorage storage,
        SquareOAuthTokenService tokens, SquareOAuthGrantValidator validator)
    {
        public async Task<SquareBackupRestoreResult> RestoreAsync(int brandId, int backupId, SquareBackupRestoreReason reason,
            string actor, CancellationToken ct = default)
        {
            if (brandId <= 0 || backupId <= 0 || !Enum.IsDefined(reason) || string.IsNullOrWhiteSpace(actor) || actor.Length > 256)
                throw new ArgumentException("An explicit client, backup, restore reason and operator are required.");

            storage.RequireActiveKey();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // Serialize restores and key rotation for this one credential. Do not
            // take the broader application or brand locks until Square has responded.
            if (db.Database.IsSqlServer())
                await SquareSqlTransactionLock.AcquireAsync(db, tx,
                    "SquareOAuthRefresh:" + backupId.ToString(CultureInfo.InvariantCulture), ct);
            var backup = await db.BackupCredentials.AsNoTracking().SingleOrDefaultAsync(
                x => x.BrandId == brandId && x.CredentialId == backupId, ct);
            if (backup?.IncludesAttendance == null || string.IsNullOrWhiteSpace(backup.SquareClientId) ||
                backup.Environment is not (SquareOAuthEnvironment.Production or SquareOAuthEnvironment.Sandbox))
                throw Reconnect();
            var application = await LoadApplication(backup, ct);
            if (application == null) throw Reconnect();
            await RequireEligible(backup, ct);

            // Confirm the refresh token is still accepted
            // by the same Square application and belongs to the original seller.
            var refresh = storage.ReadBackupRefreshToken(backup);
            var refreshed = await tokens.RefreshSquareToken(application.ApplicationId, storage.ReadAppSecret(application),
                refresh, baseUrl: SquareOAuthEnvironment.GetBaseUrl(backup.Environment), cancellationToken: ct);
            if (refreshed.MerchantId != backup.MerchantId) throw Reconnect();
            var scopes = await validator.CheckAsync(backup.Environment, application.ApplicationId, refreshed,
                SquareOAuthReadScopes.ForConsent(backup.IncludesAttendance.Value, backup.IncludesInventory), ct);

            await SquareOAuthRevocationPersistence.LockApplicationAsync(db, tx, application.Id, ct);
            await SquareOAuthAuthorizationPersistence.LockBrandAsync(db, tx, brandId, ct);
            await RequireEligible(backup, ct);
            if (!await db.BackupCredentials.AnyAsync(x => x.BrandId == brandId && x.CredentialId == backupId &&
                    x.SquareOAuthApplicationId == backup.SquareOAuthApplicationId && x.SquareClientId == backup.SquareClientId &&
                    x.Environment == backup.Environment && x.MerchantId == backup.MerchantId &&
                    x.IncludesAttendance == backup.IncludesAttendance && x.IncludesInventory == backup.IncludesInventory &&
                    x.ConsentStartedAtUtc == backup.ConsentStartedAtUtc &&
                    x.EncryptedAccessToken == backup.EncryptedAccessToken && x.EncryptedRefreshToken == backup.EncryptedRefreshToken, ct) ||
                !await db.SquareOAuthApplications.AnyAsync(x => x.Id == application.Id && x.Active &&
                    x.Environment == application.Environment && x.ApplicationId == application.ApplicationId &&
                    x.ClientSecret == application.ClientSecret, ct))
                throw new InvalidOperationException("The Square backup or app changed. Reload before retrying.");

            var credential = new BaseCredential
            {
                BrandId = brandId, Active = true, CredentialType = CredentialTypes.SquareApi, ClientId = application.ApplicationId,
                BaseEndpoint = SquareOAuthEnvironment.GetBaseUrl(backup.Environment), WhenCreatedUTC = backup.ConsentStartedAtUtc
            };
            // Reserve the ID so both encryption contexts bind to the actual persisted key.
            db.CredentialsPool.Add(credential);
            await db.SaveChangesAsync(ct);
            SquareOAuthTokenService.ApplyTokenResponse(credential, refreshed, requireRefreshToken: true,
                environment: backup.Environment, scopes: scopes, squareOAuthApplicationId: application.Id);
            var replacement = new BackupCredential
            {
                CredentialId = credential.Id, BrandId = brandId, SquareOAuthApplicationId = application.Id,
                SquareClientId = application.ApplicationId, IncludesAttendance = backup.IncludesAttendance,
                IncludesInventory = backup.IncludesInventory,
                MerchantId = backup.MerchantId, Environment = backup.Environment, AccessTokenExpiresAt = refreshed.ExpiresAt,
                ConsentStartedAtUtc = backup.ConsentStartedAtUtc, BackedUpAtUtc = credential.WhenUpdatedUTC
            };
            storage.WriteBackupTokens(replacement, refreshed.AccessToken, refreshed.RefreshToken);
            storage.ProtectTokens(credential);
            db.BackupCredentials.Add(replacement);
            var now = DateTime.UtcNow;
            var audit = new PipelineEventLog
            {
                BrandId = brandId, DataType = "SquareOAuth", Stage = "Admin", EventType = "BackupRestored",
                Status = "Succeeded", Message = "An administrator restored a verified Square connection from backup.",
                DetailsJson = JsonSerializer.Serialize(new { actor, reason = reason.ToString(), backupId,
                    credentialId = credential.Id, applicationId = application.Id, environment = backup.Environment }),
                WhenCreatedUTC = now, WhenUpdatedUTC = now
            };
            db.PipelineEventLogs.Add(audit);
            await db.SaveChangesAsync(ct);
            await db.BackupCredentials.Where(x => x.BrandId == brandId && x.CredentialId == backupId).ExecuteDeleteAsync(ct);
            await tx.CommitAsync(ct);
            return new(credential.Id, application.Id, backup.MerchantId, audit.Id, refreshed.AccessToken);
        }

        private Task<SquareOAuthApplication> LoadApplication(BackupCredential b, CancellationToken ct) =>
            db.SquareOAuthApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == b.SquareOAuthApplicationId &&
                x.Active && x.ApplicationId == b.SquareClientId && x.Environment == b.Environment, ct);

        private async Task RequireEligible(BackupCredential b, CancellationToken ct)
        {
            if (!await db.Brands.AnyAsync(x => x.Id == b.BrandId && x.Active, ct) ||
                await SquareOAuthRevocationPersistence.WasRevokedSinceAsync(db, b.SquareOAuthApplicationId, b.Environment,
                    b.MerchantId, b.ConsentStartedAtUtc, ct))
                throw Reconnect();
            if (await SquareWorkerOAuthProbe.BrandCredentials(db, b.BrandId).AnyAsync(ct))
                throw new InvalidOperationException("This client already has an active Square connection. Restore will not replace it.");
            if (await db.CredentialsPool.AnyAsync(x => x.Id == b.CredentialId ||
                    (x.BrandId == b.BrandId && x.StoreId == null && x.CredentialType == CredentialTypes.SquareApi &&
                        x.WhenCreatedUTC >= b.ConsentStartedAtUtc && x.SupplimentalData2 != null), ct))
                throw new InvalidOperationException("The backup is not for a missing current credential. Reconnect the seller instead.");
        }

        private static InvalidOperationException Reconnect() =>
            new("The backup is unavailable or cannot be verified for this seller and app. Ask the seller to reconnect.");
    }
}
