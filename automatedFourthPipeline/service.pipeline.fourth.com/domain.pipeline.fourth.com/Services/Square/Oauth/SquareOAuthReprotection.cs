using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;
using shared.pipeline.fouth.com.Enums;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    public sealed record SquareOAuthProtectionRequest(int? BrandId, int Id, string Environment, bool Apply, bool Backup = false)
    {
        public static bool TryParse(string[] args, out SquareOAuthProtectionRequest request)
        {
            request = null;
            if (args.Length < 4 || args[0] != "--protect-square-oauth") return false;
            int? brand = null;
            var index = 2;
            var backup = args[1] == "backup";
            if (args[1] == "credential" || backup)
            {
                if (!int.TryParse(args[index++], out var brandId) || brandId <= 0) return false;
                brand = brandId;
            }
            else if (args[1] != "application") return false;
            if (args.Length is < 4 or > 6 || args.Length < index + 2 ||
                !int.TryParse(args[index++], out var id) || id <= 0 ||
                args[index] is not (SquareOAuthEnvironment.Sandbox or SquareOAuthEnvironment.Production))
                return false;
            var environment = args[index++];
            var apply = args.Length == index + 1 && args[index] == "--apply";
            if (args.Length != index && !apply) return false;
            request = new(brand, id, environment, apply, backup);
            return true;
        }
    }

    public enum SquareOAuthProtectionOutcome { NoSecrets, AlreadyProtected, WouldProtect, Protected }

    public sealed class SquareOAuthReprotection(FourthPipelineContext db, SquareOAuthSecretStorage storage)
    {
        public async Task<SquareOAuthProtectionOutcome> RunAsync(SquareOAuthProtectionRequest request, CancellationToken ct = default)
        {
            if (request.Id <= 0 || request.BrandId is <= 0 || (request.Backup && !request.BrandId.HasValue) ||
                request.Environment is not (SquareOAuthEnvironment.Sandbox or SquareOAuthEnvironment.Production))
                throw new ArgumentException("Choose an explicit Square row and environment.");
            storage.RequireActiveKey();
            await using var tx = request.Apply ? await db.Database.BeginTransactionAsync(ct) : null;
            if (tx != null && db.Database.IsSqlServer())
            {
                var scope = request.BrandId.HasValue ? "SquareOAuthRefresh:" : "SquareOAuthApplication:";
                await SquareSqlTransactionLock.AcquireAsync(db, tx, scope + request.Id.ToString(CultureInfo.InvariantCulture), ct);
            }
            var result = request.Backup ? await ProtectBackupAsync(request, ct)
                : request.BrandId.HasValue ? await ProtectCredentialAsync(request, ct) : await ProtectApplicationAsync(request, ct);
            if (tx != null) await tx.CommitAsync(ct);
            return result;
        }

        private async Task<SquareOAuthProtectionOutcome> ProtectBackupAsync(SquareOAuthProtectionRequest request, CancellationToken ct)
        {
            var scope = db.BackupCredentials.Where(x => x.CredentialId == request.Id && x.BrandId == request.BrandId &&
                x.Environment == request.Environment);
            var row = await scope.AsNoTracking().SingleOrDefaultAsync(ct)
                ?? throw new InvalidOperationException("No Square credential backup matches that brand, row and environment.");
            var access = storage.ReadBackupAccessToken(row);
            var refresh = storage.ReadBackupRefreshToken(row);
            if (storage.IsOnActiveKey(row.EncryptedAccessToken) && storage.IsOnActiveKey(row.EncryptedRefreshToken))
                return SquareOAuthProtectionOutcome.AlreadyProtected;
            if (!request.Apply) return SquareOAuthProtectionOutcome.WouldProtect;

            var oldAccess = row.EncryptedAccessToken;
            var oldRefresh = row.EncryptedRefreshToken;
            storage.WriteBackupTokens(row, access, refresh);
            var count = await scope.Where(x => x.SquareOAuthApplicationId == row.SquareOAuthApplicationId &&
                    x.MerchantId == row.MerchantId && x.ConsentStartedAtUtc == row.ConsentStartedAtUtc &&
                    x.BackedUpAtUtc == row.BackedUpAtUtc &&
                    x.EncryptedAccessToken == oldAccess && x.EncryptedRefreshToken == oldRefresh)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.EncryptedAccessToken, row.EncryptedAccessToken)
                    .SetProperty(x => x.EncryptedRefreshToken, row.EncryptedRefreshToken), ct);
            return RequireChange(count);
        }

        private async Task<SquareOAuthProtectionOutcome> ProtectCredentialAsync(SquareOAuthProtectionRequest request, CancellationToken ct)
        {
            var scope = db.CredentialsPool.Where(x => x.Id == request.Id && x.BrandId == request.BrandId &&
                x.StoreId == null && x.CredentialType == CredentialTypes.SquareApi);
            var row = await scope.AsNoTracking().SingleOrDefaultAsync(ct)
                ?? throw new InvalidOperationException("No Square credential matches that brand and row.");
            var metadata = SquareOAuthTokenMetadata.FromStoredValue(row.SupplimentalData2);
            if ((string.IsNullOrWhiteSpace(row.BaseEndpoint) && metadata?.SquareEnvironment is not
                    (SquareOAuthEnvironment.Sandbox or SquareOAuthEnvironment.Production)) ||
                SquareOAuthTokenService.GetCredentialBaseUrl(row) != SquareOAuthEnvironment.GetBaseUrl(request.Environment))
                throw new InvalidOperationException("Square credential does not match the requested environment.");

            var revised = new BaseCredential
            {
                Id = row.Id, BrandId = row.BrandId, StoreId = row.StoreId,
                LatestAccessToken = storage.ReadAccessToken(row), RefreshToken = storage.ReadRefreshToken(row),
                ClientSecret = storage.ReadCredentialClientSecret(row)
            };
            if (string.IsNullOrEmpty(revised.LatestAccessToken) && string.IsNullOrEmpty(revised.RefreshToken) &&
                string.IsNullOrEmpty(revised.ClientSecret)) return SquareOAuthProtectionOutcome.NoSecrets;
            if (storage.IsOnActiveKey(row.LatestAccessToken) && storage.IsOnActiveKey(row.RefreshToken) &&
                storage.IsOnActiveKey(row.ClientSecret)) return SquareOAuthProtectionOutcome.AlreadyProtected;
            if (!request.Apply) return SquareOAuthProtectionOutcome.WouldProtect;

            storage.ProtectTokens(revised, row);
            revised.ClientSecret = storage.WriteCredentialClientSecret(revised, revised.ClientSecret);
            var changed = await scope.Where(x => x.WhenUpdatedUTC == row.WhenUpdatedUTC && x.BaseEndpoint == row.BaseEndpoint &&
                    x.Active == row.Active && x.SupplimentalData2 == row.SupplimentalData2 &&
                    x.LatestAccessToken == row.LatestAccessToken && x.RefreshToken == row.RefreshToken && x.ClientSecret == row.ClientSecret)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LatestAccessToken, revised.LatestAccessToken)
                    .SetProperty(x => x.RefreshToken, revised.RefreshToken).SetProperty(x => x.ClientSecret, revised.ClientSecret)
                    .SetProperty(x => x.WhenUpdatedUTC, DateTime.UtcNow), ct);
            return RequireChange(changed);
        }

        private async Task<SquareOAuthProtectionOutcome> ProtectApplicationAsync(SquareOAuthProtectionRequest request, CancellationToken ct)
        {
            var scope = db.SquareOAuthApplications.Where(x => x.Id == request.Id && x.Environment == request.Environment);
            var app = await scope.AsNoTracking().SingleOrDefaultAsync(ct)
                ?? throw new InvalidOperationException("No Square application matches the requested row and environment.");
            if (app.Environment != request.Environment) throw new InvalidOperationException("Square environment did not match.");
            var secret = storage.ReadAppSecret(app);
            if (string.IsNullOrEmpty(secret)) return SquareOAuthProtectionOutcome.NoSecrets;
            if (storage.IsOnActiveKey(app.ClientSecret)) return SquareOAuthProtectionOutcome.AlreadyProtected;
            var protectedValue = storage.WriteAppSecret(app, secret);
            if (protectedValue.Length > 1024) throw new InvalidOperationException("The protected application secret is too long.");
            if (!request.Apply) return SquareOAuthProtectionOutcome.WouldProtect;
            var changed = await scope.Where(x => x.WhenUpdatedUTC == app.WhenUpdatedUTC && x.ApplicationId == app.ApplicationId &&
                    x.ClientSecret == app.ClientSecret)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ClientSecret, protectedValue)
                    .SetProperty(x => x.WhenUpdatedUTC, DateTime.UtcNow), ct);
            return RequireChange(changed);
        }

        private static SquareOAuthProtectionOutcome RequireChange(int count) => count == 1
            ? SquareOAuthProtectionOutcome.Protected
            : throw new InvalidOperationException("Square credential changed after it was read. Run the check again.");
    }
}
