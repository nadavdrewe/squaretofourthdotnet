using System;
using System.Collections.Generic;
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
    public enum SquareOAuthRenewalOutcome { NotEligible, NotDue, Checked, Failed, Overdue }

    public static class SquareOAuthRenewalSweep
    {
        private static readonly TimeSpan RenewalLead = TimeSpan.FromHours(12);

        public static async Task RunAsync(FourthPipelineContext db, IEnumerable<int> brandIds, string environment,
            Action<int, SquareOAuthRenewalOutcome> report, CancellationToken cancellationToken,
            Func<BaseCredential, CancellationToken, Task> renew = null,
            TimeProvider clock = null)
        {
            if (environment != SquareOAuthEnvironment.Production && environment != SquareOAuthEnvironment.Sandbox)
                throw new ArgumentException("Square renewal requires an explicit Production or Sandbox environment.", nameof(environment));

            var ids = brandIds.Distinct().Order().ToArray();
            if (ids.Length == 0 || ids.Any(id => id <= 0))
                throw new ArgumentException("Square renewal requires an explicit allowlist of positive brand IDs.", nameof(brandIds));

            var expectedOrigin = SquareOAuthEnvironment.GetBaseUrl(environment);
            var asOf = (clock ?? TimeProvider.System).GetUtcNow();
            foreach (var brandId in ids)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var outcome = SquareOAuthRenewalOutcome.Failed;
                BaseCredential credential = null;
                var eligible = false;
                try
                {
                    credential = await CurrentCredentialAsync(db, brandId, cancellationToken);
                    eligible = IsEligible(credential, environment, expectedOrigin);
                    if (!eligible)
                        outcome = SquareOAuthRenewalOutcome.NotEligible;
                    else if (!NeedsUrgentAttention(credential, asOf) &&
                        !SquareOAuthTokenService.IsRefreshDue(credential, asOf.UtcDateTime.Add(RenewalLead)))
                        outcome = SquareOAuthRenewalOutcome.NotDue;
                    else
                    {
                        if (renew == null)
                            await RenewAsync(db, credential, brandId, environment, expectedOrigin, cancellationToken);
                        else
                            await renew(credential, cancellationToken);
                        outcome = SquareOAuthRenewalOutcome.Checked;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception)
                {
                    // Do not include vendor exception bodies or credential values in the job's report.
                    if (eligible && NeedsUrgentAttention(credential, asOf))
                        outcome = SquareOAuthRenewalOutcome.Overdue;
                }
                report(brandId, outcome);
            }
        }

        private static bool NeedsUrgentAttention(BaseCredential credential, DateTimeOffset asOf)
        {
            var metadata = SquareOAuthTokenMetadata.FromStoredValue(credential.SupplimentalData2);
            return string.IsNullOrWhiteSpace(credential.LatestAccessToken) || metadata == null ||
                metadata.RefreshedAtUtc <= asOf.UtcDateTime.AddDays(-8) ||
                !DateTimeOffset.TryParse(metadata.SquareAccessTokenExpiresAt, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var expires) || expires <= asOf;
        }

        private static Task<BaseCredential> CurrentCredentialAsync(FourthPipelineContext db, int brandId, CancellationToken ct) =>
            db.CredentialsPool.AsNoTracking().Where(c => c.Active && c.BrandId == brandId && c.StoreId == null &&
                c.CredentialType == CredentialTypes.SquareApi && db.Brands.Any(b => b.Id == brandId && b.Active))
                .OrderByDescending(c => c.Id).FirstOrDefaultAsync(ct);

        private static bool IsEligible(BaseCredential credential, string environment, string origin)
        {
            if (credential == null || credential.StoreId.HasValue || string.IsNullOrWhiteSpace(credential.ClientId) ||
                string.IsNullOrWhiteSpace(credential.RefreshToken)) return false;
            var metadata = SquareOAuthTokenMetadata.FromStoredValue(credential.SupplimentalData2);
            return metadata?.SquareOAuthApplicationId > 0 && !string.IsNullOrWhiteSpace(metadata.SquareMerchantId) &&
                metadata.SquareEnvironment == environment && SquareOAuthTokenService.GetCredentialBaseUrl(credential) == origin;
        }

        private static Task<string> RenewAsync(FourthPipelineContext db, BaseCredential credential, int brandId,
            string environment, string expectedOrigin, CancellationToken ct) =>
            SquareOAuthCredentialRefresh.GetAccessTokenAsync(db, credential, SquareOAuthTokenService.GetCredentialBaseUrl,
                async (current, origin, due) =>
                {
                    if (due && (!IsEligible(current, environment, expectedOrigin) ||
                        (await CurrentCredentialAsync(db, brandId, ct))?.Id != current.Id))
                        throw new InvalidOperationException("Square renewal candidate is no longer eligible.");
                    return await SquareStoredOAuthApplication.ValidateAndRefreshAsync(db, current, origin, due, ct);
                }, RenewalLead, ct, forceRefresh: NeedsUrgentAttention(credential, DateTimeOffset.UtcNow));
    }
}
