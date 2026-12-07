using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using shared.pipeline.fouth.com.Enums;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    public static class SquareOAuthRevocationPersistence
    {
        public const string RevokedState = "square-oauth-revoked-at-square";

        internal static Task LockApplicationAsync(FourthPipelineContext db, IDbContextTransaction transaction, int applicationId, CancellationToken ct) =>
            db.Database.IsSqlServer()
                ? SquareSqlTransactionLock.AcquireAsync(db, transaction,
                    "SquareOAuthApplication:" + applicationId.ToString(CultureInfo.InvariantCulture), ct)
                : Task.CompletedTask;

        private static string Key(string merchant) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(merchant)));

        internal static Task<bool> WasRevokedSinceAsync(FourthPipelineContext db, int applicationId, string environment,
            string merchant, DateTime consentStartedUtc, CancellationToken ct)
        {
            var key = Key(merchant);
            return db.SquareOAuthRevocations.AnyAsync(x => x.OAuthApplicationId == applicationId && x.Environment == environment &&
                x.MerchantKey == key && x.RevokedAtUtc >= consentStartedUtc, ct);
        }

        public static async Task<bool> ApplyAsync(FourthPipelineContext db, int applicationId, string environment,
            string merchant, DateTime revokedAtUtc, CancellationToken ct)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await LockApplicationAsync(db, transaction, applicationId, ct);
            var application = await db.SquareOAuthApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == applicationId, ct);
            if (application == null || application.Environment != environment) return false;

            var key = Key(merchant);
            var watermark = await db.SquareOAuthRevocations.SingleOrDefaultAsync(x => x.OAuthApplicationId == applicationId &&
                x.Environment == environment && x.MerchantKey == key, ct);
            if (watermark != null && watermark.RevokedAtUtc >= revokedAtUtc) return true;
            if (watermark == null)
            {
                watermark = new SquareOAuthRevocation { OAuthApplicationId = applicationId, Environment = environment, MerchantKey = key };
                db.SquareOAuthRevocations.Add(watermark);
            }
            watermark.RevokedAtUtc = revokedAtUtc;

            var origin = SquareOAuthEnvironment.GetBaseUrl(environment);
            var candidates = db.CredentialsPool.Where(x => x.CredentialType == CredentialTypes.SquareApi &&
                x.ClientId == application.ApplicationId && x.BaseEndpoint == origin && x.WhenCreatedUTC <= revokedAtUtc &&
                (x.Active || x.LatestAccessToken != null || x.RefreshToken != null));
            var rows = await candidates.Select(x => new { x.Id, x.SupplimentalData2 }).ToListAsync(ct);
            var affected = rows.Where(x =>
            {
                var binding = SquareOAuthTokenMetadata.FromStoredValue(x.SupplimentalData2);
                return binding?.SquareOAuthApplicationId == applicationId && binding.SquareEnvironment == environment &&
                    binding.SquareMerchantId == merchant;
            }).Select(x => x.Id).ToArray();
            if (affected.Length != 0)
                await candidates.Where(x => affected.Contains(x.Id)).ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Active, false)
                    .SetProperty(x => x.SupplimentalData1, RevokedState)
                    .SetProperty(x => x.LatestAccessToken, (string)null)
                    .SetProperty(x => x.RefreshToken, (string)null)
                    .SetProperty(x => x.WhenUpdatedUTC, DateTime.UtcNow), ct);

            await db.BackupCredentials.Where(x => x.SquareOAuthApplicationId == applicationId &&
                x.Environment == environment && x.MerchantId == merchant && x.ConsentStartedAtUtc <= revokedAtUtc)
                .ExecuteDeleteAsync(ct);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        }
    }
}
