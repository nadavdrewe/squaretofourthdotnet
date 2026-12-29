using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using com.fourth.pipeline.pos.Services.SalesApi;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;

namespace domain.pipeline.fourth.com.Services.Fourth
{
    public sealed record PosSalesClaim(bool Acquired, string ExistingStatus, PosSalesHoldEvidence Evidence = null);
    public sealed record PosSalesHoldEvidence(int? PriorSubmissionId, int? HistoricalRunId, string Reason, string Comparison,
        string CandidateSha256, string PriorSha256, int CandidateRows, int? PriorRows, bool? DestinationChanged);

    public sealed class PosSalesSubmissionLedger(FourthPipelineContext db)
    {
        public const string DispatchClaimed = "DispatchClaimed";
        public const string OverlappingDispatch = "OverlappingDispatch";
        public const string TradingWindowChanged = "TradingWindowChanged";
        public const string HeldBeforeSend = "HeldBeforeSend";

        public const string ArchiveKind = "PosDispatchArchive";
        public Task<PosSalesClaim> TryClaimAsync(PosSalesSubmission submission, SquareSalesTradingClock clock,
            CancellationToken ct = default) => ClaimAsync(submission, clock, null, ct);

        public Task<PosSalesClaim> TryClaimWithPayloadAsync(PosSalesSubmission submission, SquareSalesTradingClock clock,
            byte[] bytes, CancellationToken ct = default)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length >= FourthPosGatewayClient.MaxCsvBytesExclusive ||
                bytes.LongLength != submission.PayloadBytes ||
                !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), submission.PayloadSha256, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Archive must match the exact dispatch bytes.", nameof(bytes));
            return ClaimAsync(submission, clock, new UTF8Encoding(false, true).GetString(bytes), ct);
        }

        private async Task<PosSalesClaim> ClaimAsync(PosSalesSubmission submission, SquareSalesTradingClock clock,
            string archivedPayload, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(clock);
            if (submission.PeriodStartUtc.Kind != DateTimeKind.Utc || submission.PeriodEndUtc.Kind != DateTimeKind.Utc ||
                submission.PeriodStartUtc >= submission.PeriodEndUtc)
                throw new ArgumentException("POS dispatch requires a non-empty UTC trading window.", nameof(submission));
            var storeId = await ResolveStoreAsync(submission, ct);
            var totals = archivedPayload == null ? null : PosSalesTotals.Capture(submission, storeId, archivedPayload);

            // The unique indexes still protect a matching date. Changing the cutover,
            // timezone or integration can evade that key but must not evade the UTC hold.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            if (db.Database.IsSqlServer())
                await SquareSqlTransactionLock.AcquireAsync(db, transaction,
                    "FourthPosDispatchBrand:" + submission.BrandId.ToString(CultureInfo.InvariantCulture), ct);
            var existing = await FindHoldAsync(submission, storeId, ct);
            if (existing != null) return new PosSalesClaim(false, existing.Reason, existing);
            if (!MatchesWindow(clock, submission))
                throw new ArgumentException("POS dispatch requires exactly one full store-local trading day.", nameof(submission));

            // Compare both sides when known. Reconstruct the nearest observed trading dates using
            // the candidate clock, so ordinary DST and untraded/missing dates don't look like a cutover change.
            var scope = ScopedDispatches(submission, storeId);
            var previous = await scope.Where(x => x.TradingDate < submission.TradingDate)
                .OrderByDescending(x => x.TradingDate).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
            var next = await scope.Where(x => x.TradingDate > submission.TradingDate)
                .OrderBy(x => x.TradingDate).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
            var changed = previous != null && !MatchesWindow(clock, previous) ? previous :
                next != null && !MatchesWindow(clock, next) ? next : null;
            if (changed != null)
            {
                var sameBrand = changed.BrandId == submission.BrandId;
                return new PosSalesClaim(false, TradingWindowChanged, new PosSalesHoldEvidence(
                    sameBrand ? changed.Id : null, null, TradingWindowChanged, "DifferentWindow",
                    submission.PayloadSha256, sameBrand ? changed.PayloadSha256 : null, submission.RowCount,
                    sameBrand ? changed.RowCount : null, null));
            }

            submission.Status = DispatchClaimed;
            submission.ClaimedAtUtc = DateTime.UtcNow;
            db.PosSalesSubmissions.Add(submission);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                db.Entry(submission).State = EntityState.Detached;
                // Unique constraints arbitrate simultaneous claims. Any other
                // persistence failure must stop dispatch rather than allow a send.
                existing = await FindHoldAsync(submission, storeId, ct);
                if (existing == null) throw;
                return new PosSalesClaim(false, existing.Reason, existing);
            }
            // Write in the same transaction as the claim, before any network request.
            // A subsequent crash or uncertain response cannot erase the file evidence.
            if (archivedPayload != null)
            {
                var archive = new PipelineRunRecord {
                    BrandId = submission.BrandId, StoreId = storeId, StoreIntegrationId = submission.StoreIntegrationId,
                    SquareLocationId = submission.SquareLocationId, FourthLocationCode = submission.FourthSiteCode,
                    SourceSystem = "Square", TargetSystem = "Fourth", DataType = ArchiveKind, Status = "ArchivedBeforeSend",
                    PeriodStartUtc = submission.PeriodStartUtc, PeriodEndUtc = submission.PeriodEndUtc,
                    TransactionDate = submission.TradingDate.ToDateTime(TimeOnly.MinValue), RowCount = submission.RowCount,
                    OutputFileName = submission.FileName, PayloadFormat = "csv", Payload = archivedPayload,
                    WhenCreatedUTC = submission.ClaimedAtUtc, WhenUpdatedUTC = submission.ClaimedAtUtc
                };
                totals.SubmissionId = submission.Id;
                db.PosSalesSubmissionTotals.Add(totals);
                db.PipelineRunRecords.Add(archive);
                try { await db.SaveChangesAsync(ct); }
                catch
                {
                    // The worker may reuse the context to log the failure. Do not
                    // leave an orphaned archive pending after transaction rollback.
                    db.Entry(archive).State = EntityState.Detached;
                    db.Entry(totals).State = EntityState.Detached;
                    db.Entry(submission).State = EntityState.Detached;
                    throw;
                }
            }
            await transaction.CommitAsync(ct);
            return new PosSalesClaim(true, null);
        }

        public async Task<PosSalesHoldEvidence> InspectPriorDispatchAsync(PosSalesSubmission candidate, CancellationToken ct = default) =>
            await FindHoldAsync(candidate, await ResolveStoreAsync(candidate, ct), ct);

        private async Task<int> ResolveStoreAsync(PosSalesSubmission submission, CancellationToken ct) =>
            await db.StoreIntegrations.AsNoTracking().Where(x =>
                x.Id == submission.StoreIntegrationId && x.Store.BrandId == submission.BrandId)
                .Select(x => (int?)x.StoreId).SingleOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("POS dispatch store does not belong to the claiming brand.");

        private async Task<PosSalesHoldEvidence> FindHoldAsync(PosSalesSubmission submission, int storeId, CancellationToken ct)
        {
            var scope = ScopedDispatches(submission, storeId);
            var prior = await scope.Where(x => x.TradingDate == submission.TradingDate ||
                    (x.PeriodStartUtc < submission.PeriodEndUtc && x.PeriodEndUtc > submission.PeriodStartUtc))
                .OrderByDescending(x => x.TradingDate == submission.TradingDate).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
            if (prior != null)
            {
                if (prior.BrandId != submission.BrandId)
                    return new PosSalesHoldEvidence(null, null, "PriorStoreDispatch", "PriorBytesUnverified",
                        submission.PayloadSha256, null, submission.RowCount, null, null);
                var samePeriod = prior.TradingDate == submission.TradingDate &&
                    prior.PeriodStartUtc == submission.PeriodStartUtc && prior.PeriodEndUtc == submission.PeriodEndUtc;
                var comparison = !samePeriod ? "DifferentWindow" :
                    string.Equals(prior.PayloadSha256, submission.PayloadSha256, StringComparison.OrdinalIgnoreCase)
                        ? "ExactPayloadReplay" : "ChangedPayload";
                bool? changed = !string.Equals(prior.FourthSiteCode, submission.FourthSiteCode, StringComparison.Ordinal) ? true :
                    string.IsNullOrWhiteSpace(submission.GatewayOrigin) ? null :
                        !string.Equals(prior.GatewayOrigin, submission.GatewayOrigin, StringComparison.OrdinalIgnoreCase);
                return new PosSalesHoldEvidence(prior.Id, null, prior.TradingDate == submission.TradingDate ? prior.Status : OverlappingDispatch,
                    comparison, submission.PayloadSha256, prior.PayloadSha256, submission.RowCount, prior.RowCount, changed);
            }

            // Legacy receipts prevent replay but do not prove the exact transmitted bytes.
            var historical = await db.PipelineRunRecords.AsNoTracking().Where(x => x.DataType == "SalesCsv" &&
                    (x.StoreIntegrationId == submission.StoreIntegrationId ||
                     (x.BrandId == submission.BrandId && x.SquareLocationId == submission.SquareLocationId) ||
                     db.StoreIntegrations.Any(s => s.Id == x.StoreIntegrationId && s.StoreId == storeId)) &&
                    x.PeriodStartUtc < submission.PeriodEndUtc && x.PeriodEndUtc > submission.PeriodStartUtc &&
                    (x.Status == "Uploaded" || x.Status == "FileReceived" || x.Status == "UnknownOutcome"))
                .OrderBy(x => x.Id).Select(x => new { x.Id, x.BrandId, x.RowCount }).FirstOrDefaultAsync(ct);
            return historical == null ? null : new PosSalesHoldEvidence(null,
                historical.BrandId == submission.BrandId ? historical.Id : null, "HistoricalDispatch",
                "PriorBytesUnverified", submission.PayloadSha256, null, submission.RowCount,
                historical.BrandId == submission.BrandId ? historical.RowCount : null, null);
        }

        private IQueryable<PosSalesSubmission> ScopedDispatches(PosSalesSubmission submission, int storeId) =>
            db.PosSalesSubmissions.AsNoTracking().Where(x =>
                x.StoreIntegrationId == submission.StoreIntegrationId ||
                (x.BrandId == submission.BrandId && x.SquareLocationId == submission.SquareLocationId) ||
                x.StoreIntegration.StoreId == storeId);

        private static bool MatchesWindow(SquareSalesTradingClock clock, PosSalesSubmission submission)
        {
            var expected = clock.Window(submission.TradingDate);
            return expected.StartUtc == submission.PeriodStartUtc && expected.EndUtc == submission.PeriodEndUtc;
        }

        public Task RecordOutcomeAsync(PosSalesSubmission submission, PosUploadResult result, CancellationToken ct = default) =>
            CompleteClaimAsync(submission, OutcomeStatus(result.Outcome), result.StatusCode, ct);

        public Task RecordHoldBeforeSendAsync(PosSalesSubmission submission, CancellationToken ct = default) =>
            CompleteClaimAsync(submission, HeldBeforeSend, null, ct);

        private async Task CompleteClaimAsync(PosSalesSubmission submission, string status, int? httpStatusCode, CancellationToken ct)
        {
            if (submission.Id <= 0 || db.Entry(submission).State == EntityState.Detached || submission.Status != DispatchClaimed)
                throw new InvalidOperationException("Cannot record a POS Gateway result without an active dispatch claim.");
            var now = DateTime.UtcNow;
            // Write only the outcome for this exact pending claim. Never leave a staged
            // outcome behind for a later event log SaveChanges to commit accidentally.
            var changed = await db.PosSalesSubmissions.Where(x => x.Id == submission.Id && x.Status == DispatchClaimed &&
                    x.BrandId == submission.BrandId && x.StoreIntegrationId == submission.StoreIntegrationId &&
                    x.ClaimedAtUtc == submission.ClaimedAtUtc && x.PayloadSha256 == submission.PayloadSha256)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.Status, status)
                    .SetProperty(x => x.HttpStatusCode, httpStatusCode).SetProperty(x => x.OutcomeAtUtc, now), ct);
            if (changed != 1)
                throw new InvalidOperationException("The POS Gateway dispatch claim no longer matches. Reconcile the existing outcome without resending.");
            db.Entry(submission).State = EntityState.Detached;
            submission.Status = status;
            submission.HttpStatusCode = httpStatusCode;
            submission.OutcomeAtUtc = now;
        }

        public static string OutcomeStatus(PosUploadOutcome outcome) => outcome switch
        {
            PosUploadOutcome.FileReceived => "FileReceived",
            PosUploadOutcome.Rejected => "Rejected",
            PosUploadOutcome.AuthenticationFailed => "AuthenticationFailed",
            _ => "UnknownOutcome"
        };

        public async Task<PosSalesReview> AppendReviewAsync(int submissionId, int expectedRevision,
            PosSalesReviewDecision decision, string actor, string reference, string note, CancellationToken ct = default)
        {
            if (!Enum.IsDefined(decision)) throw new ArgumentOutOfRangeException(nameof(decision));
            actor = Required(actor, 256, "Operator identity");
            reference = Required(reference, 255, "Fourth case or receipt reference");
            note = Required(note, 1000, "Reconciliation evidence");
            var submission = await db.PosSalesSubmissions.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == submissionId, ct)
                ?? throw new InvalidOperationException("POS submission does not exist.");
            var now = DateTime.UtcNow;
            if (submission.Status == DispatchClaimed && now - submission.ClaimedAtUtc < TimeSpan.FromMinutes(15))
                throw new InvalidOperationException("Dispatch may still be active. Wait before recording a review.");

            var latest = await db.PosSalesReviews.AsNoTracking().Where(x => x.SubmissionId == submissionId)
                .Select(x => (int?)x.Revision).MaxAsync(ct) ?? 0;
            if (expectedRevision != latest)
                throw new InvalidOperationException("Review history changed. Reload before recording a decision.");
            var review = new PosSalesReview
            {
                SubmissionId = submissionId, Revision = latest + 1, Decision = decision,
                ActorId = actor, FourthReference = reference, ChangelogNote = note, RecordedAtUtc = now
            };
            db.PosSalesReviews.Add(review);
            try
            {
                await db.SaveChangesAsync(ct);
                return review;
            }
            catch (DbUpdateException)
            {
                db.Entry(review).State = EntityState.Detached;
                if (await db.PosSalesReviews.AnyAsync(x => x.SubmissionId == submissionId && x.Revision == review.Revision, ct))
                    throw new InvalidOperationException("Review history changed. Reload before recording a decision.");
                throw;
            }
        }

        private static string Required(string value, int maxLength, string field)
        {
            var trimmed = value?.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.Length > maxLength)
                throw new ArgumentException($"{field} is required and must be at most {maxLength} characters.");
            return trimmed;
        }
    }
}
