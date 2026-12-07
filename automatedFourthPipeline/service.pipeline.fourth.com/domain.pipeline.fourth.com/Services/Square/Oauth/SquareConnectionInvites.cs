using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;
using shared.pipeline.fouth.com.Enums;
using shared.pipeline.fourth.com;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    public static class SquareConnectionInvites
    {
        public static readonly TimeSpan AttemptLifetime = TimeSpan.FromMinutes(10);
        public static string NewCode() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        public static string NewBrowserBinding() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        public static string CookieName(int credentialId) => $"__Host-SquareConnect-{credentialId}";

        public static string CodeHash(string code)
        {
            if (string.IsNullOrWhiteSpace(code) || code.Length > 128) return null;
            var normalized = new string(code.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToUpperInvariant();
            return normalized.Length == 32 && normalized.All(char.IsAsciiHexDigit)
                ? Hash("square-connect-code-v1:" + normalized) : null;
        }

        private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        private static string BrowserHash(string value) => Hash("square-connect-browser-v1:" + value);

        public static bool MatchesBrowser(SquareOAuthPendingAuthorization pending, string binding) =>
            pending.InviteId is null || (binding is { Length: 64 } && pending.BrowserBindingHash is { Length: 64 } &&
                CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(pending.BrowserBindingHash),
                    Encoding.ASCII.GetBytes(BrowserHash(binding))));

        private static IQueryable<BaseCredential> BrandSquareCredentials(FourthPipelineContext db, int brandId) =>
            db.CredentialsPool.Where(x => x.BrandId == brandId && x.StoreId == null && x.CredentialType == CredentialTypes.SquareApi);

        internal static Task<bool> AlreadyBoundAsync(FourthPipelineContext db, int brandId, CancellationToken ct) =>
            BrandSquareCredentials(db, brandId).AnyAsync(x => x.Active || x.SupplimentalData2 != null, ct);

        internal static Task<bool> CanCompleteAsync(FourthPipelineContext db, int inviteId, int brandId, int applicationId,
            DateTime attemptStartedAtUtc, CancellationToken ct) =>
            db.SquareConnectionInvites.AnyAsync(x => x.Id == inviteId && x.BrandId == brandId &&
                x.ApplicationId == applicationId && x.RedeemedAtUtc == attemptStartedAtUtc && x.RevokedAtUtc == null &&
                db.SquareOAuthApplications.Any(a => a.Id == applicationId && a.Active &&
                    a.ApplicationId == x.ApplicationClientId && a.Environment == x.Environment && a.RedirectUri == x.RedirectUri), ct);

        public static async Task<string> IssueAsync(FourthPipelineContext db, int brandId, SquareOAuthApplication application,
            bool includeAttendance, string expectedMerchantId, DateTime now, CancellationToken ct = default)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await SquareOAuthAuthorizationPersistence.LockBrandAsync(db, tx, brandId, ct);
            if (!await db.Brands.AnyAsync(x => x.Id == brandId && x.Active, ct) ||
                !await db.SquareOAuthApplications.AnyAsync(x => x.Id == application.Id && x.Active &&
                    x.ApplicationId == application.ApplicationId && x.Environment == application.Environment &&
                    x.RedirectUri == application.RedirectUri, ct) ||
                await AlreadyBoundAsync(db, brandId, ct)) return null;

            await db.SquareConnectionInvites.Where(x => x.BrandId == brandId && x.RevokedAtUtc == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAtUtc, now), ct);
            var code = NewCode();
            db.SquareConnectionInvites.Add(new SquareConnectionInvite
            {
                BrandId = brandId, ApplicationId = application.Id, CodeHash = CodeHash(code),
                ApplicationClientId = application.ApplicationId, Environment = application.Environment, RedirectUri = application.RedirectUri,
                IncludeAttendance = includeAttendance, ExpectedMerchantId = expectedMerchantId,
                CreatedAtUtc = now, ExpiresAtUtc = CustomerInvitationLifetime.EarliestExpiry(now)
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return code;
        }

        public static async Task<(BaseCredential Credential, SquareOAuthPendingAuthorization Pending)> RedeemAsync(
            FourthPipelineContext db, int inviteId, string hash, SquareOAuthApplication application, string browserBinding,
            DateTime now, CancellationToken ct = default)
        {
            var invite = await db.SquareConnectionInvites.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Id == inviteId && x.CodeHash == hash && x.ApplicationId == application.Id &&
                x.ApplicationClientId == application.ApplicationId && x.Environment == application.Environment &&
                x.RedirectUri == application.RedirectUri &&
                x.ExpiresAtUtc > now && x.RevokedAtUtc == null, ct);
            if (invite == null) return default;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await SquareOAuthAuthorizationPersistence.LockBrandAsync(db, tx, invite.BrandId, ct);
            if (!await db.Brands.AnyAsync(x => x.Id == invite.BrandId && x.Active, ct) ||
                await AlreadyBoundAsync(db, invite.BrandId, ct) ||
                !await db.SquareOAuthApplications.AnyAsync(x => x.Id == application.Id && x.Active &&
                    x.ApplicationId == application.ApplicationId && x.Environment == application.Environment &&
                    x.RedirectUri == application.RedirectUri, ct)) return default;
            var retryCutoff = now.Subtract(AttemptLifetime);
            var claimed = await db.SquareConnectionInvites.Where(x => x.Id == invite.Id &&
                (x.RedeemedAtUtc == null || x.RedeemedAtUtc <= retryCutoff) &&
                x.RevokedAtUtc == null && x.ExpiresAtUtc > now).ExecuteUpdateAsync(s => s.SetProperty(x => x.RedeemedAtUtc, now), ct);
            if (claimed != 1) return default;

            var pending = new SquareOAuthPendingAuthorization
            {
                Nonce = Guid.NewGuid().ToString("N"), Environment = application.Environment, SquareOAuthApplicationId = application.Id,
                Scopes = SquareOAuthReadScopes.ForConsent(invite.IncludeAttendance), CreatedAtUtc = now,
                InviteId = invite.Id, ExpectedMerchantId = invite.ExpectedMerchantId, BrowserBindingHash = BrowserHash(browserBinding)
            };
            var credential = new BaseCredential
            {
                BrandId = invite.BrandId, ClientId = application.ApplicationId,
                BaseEndpoint = SquareOAuthEnvironment.GetBaseUrl(application.Environment), CredentialType = CredentialTypes.SquareApi,
                WhenCreatedUTC = now, WhenUpdatedUTC = now, SupplimentalData1 = JsonSerializer.Serialize(pending)
            };
            db.CredentialsPool.Add(credential);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return (credential, pending);
        }

        public static async Task RevokeAsync(FourthPipelineContext db, int brandId, int inviteId, DateTime now, CancellationToken ct = default)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await SquareOAuthAuthorizationPersistence.LockBrandAsync(db, tx, brandId, ct);
            await db.SquareConnectionInvites.Where(x => x.BrandId == brandId && x.Id == inviteId && x.RevokedAtUtc == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAtUtc, now), ct);
            await tx.CommitAsync(ct);
        }
    }
}
