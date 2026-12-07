using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;

namespace domain.pipeline.fourth.com.Services.Square.SquareToFourthTimesheetsApi
{
    public sealed record AttendancePollResult(bool Advanced, DateTime StartUtc, DateTime EndUtc,
        int Observed, int NewRevisions, int Ready, int Open, int Blocked, int Deleted = 0, int RefreshesProcessed = 0,
        int RefreshesDeferred = 0, int OtherStoreHolds = 0, int RereadsNotFound = 0, int PendingLocationHolds = 0);

    /// <summary>Persists source intake only; checkpoint and revisions commit together.</summary>
    public sealed class SquareAttendancePoller(FourthPipelineContext db, SquareAttendanceIntake intake, TimeProvider timeProvider = null)
    {
        public const string TransferHoldReason = "Square timecard was observed at more than one store; reconcile both stores before export.";

        public async Task<AttendancePollResult> PollAsync(int brandId, int storeIntegrationId, string squareLocationId,
            string zone, DateTime initialStartUtc, DateTime targetEndUtc, TimeSpan lookback, CancellationToken ct = default,
            string merchantId = null, int? oauthApplicationId = null, string squareEnvironment = null)
        {
            if (initialStartUtc.Kind != DateTimeKind.Utc || targetEndUtc.Kind != DateTimeKind.Utc ||
                initialStartUtc >= targetEndUtc || initialStartUtc < DateTime.UnixEpoch ||
                lookback < TimeSpan.Zero || lookback > TimeSpan.FromDays(31) ||
                squareEnvironment is not (null or SquareOAuthEnvironment.Production or SquareOAuthEnvironment.Sandbox) ||
                (squareEnvironment != null && (oauthApplicationId is not > 0 || string.IsNullOrWhiteSpace(merchantId))) ||
                string.IsNullOrWhiteSpace(squareLocationId) || string.IsNullOrWhiteSpace(zone))
                throw new ArgumentException("Attendance polling requires a scoped location and valid UTC bounds.");
            var owners = await db.StoreIntegrations.Where(s => s.Active &&
                s.Store.BrandId == brandId && s.SquareStoreConfigs.Any(c => c.Active && c.LocationId == squareLocationId))
                .Select(s => s.Id).Take(2).ToArrayAsync(ct);
            if (owners.Length != 1 || owners[0] != storeIntegrationId)
                throw new InvalidOperationException("Attendance polling is not scoped to an active mapped store.");

            var checkpoint = await db.SquareAttendanceCheckpoints.SingleOrDefaultAsync(x => x.StoreIntegrationId == storeIntegrationId, ct);
            if (checkpoint != null && (checkpoint.SquareLocationId != squareLocationId || checkpoint.LocationTimezone != zone))
                throw new InvalidOperationException("Attendance location or timezone changed. Reconcile its checkpoint before continuing.");
            if (checkpoint?.SquareMerchantId != null && checkpoint.SquareMerchantId != merchantId)
                throw new InvalidOperationException("Attendance merchant changed. Reconcile its checkpoint before continuing.");
            if (checkpoint != null && (checkpoint.SquareOAuthApplicationId != oauthApplicationId ||
                checkpoint.SquareEnvironment != squareEnvironment))
                throw new InvalidOperationException("Attendance Square application or environment changed, or the checkpoint has no recorded grant. Reconcile it before continuing.");
            var startUtc = checkpoint == null ? initialStartUtc : DateTime.SpecifyKind(checkpoint.CompletedThroughUtc, DateTimeKind.Utc);
            var advance = startUtc < targetEndUtc;
            var endUtc = !advance ? startUtc : (startUtc.AddDays(7) < targetEndUtc ? startUtc.AddDays(7) : targetEndUtc);
            var revisions = db.SquareAttendanceRevisions.Where(x => x.CheckpointId == checkpoint.Id);
            var latest = revisions.Where(x => !revisions.Any(y => y.TimecardId == x.TimecardId && y.RevisionNumber > x.RevisionNumber));
            var inbox = db.SquareAttendanceDeletions.AsNoTracking().Where(x => x.BrandId == brandId &&
                x.MerchantId == merchantId && x.OAuthApplicationId == oauthApplicationId);
            var knownDeleted = new List<AttendanceObservation>();
            if (checkpoint != null && !string.IsNullOrWhiteSpace(merchantId))
            {
                var candidates = await latest.AsNoTracking().Where(x => x.Readiness != "Deleted" &&
                    inbox.Any(d => d.TimecardId == x.TimecardId)).ToListAsync(ct);
                var knownIds = candidates.Select(x => x.TimecardId).ToArray();
                if (knownIds.Length > 0)
                {
                    var events = await inbox.Where(x => knownIds.Contains(x.TimecardId)).ToListAsync(ct);
                    foreach (var old in candidates)
                    {
                        var deletion = events.Where(x => x.TimecardId == old.TimecardId).MaxBy(x => x.OccurredAtUtc);
                        if (deletion != null && IsDeletionCurrent(deletion, old.SourceUpdatedAt))
                            knownDeleted.Add(Deleted(deletion));
                    }
                }
            }
            var hasInbox = !string.IsNullOrWhiteSpace(merchantId) && oauthApplicationId.HasValue;
            var dueAt = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            var scopedQueue = db.SquareAttendanceRefreshRequests.Where(x => x.BrandId == brandId &&
                x.MerchantId == merchantId && x.OAuthApplicationId == oauthApplicationId &&
                x.SquareLocationId == squareLocationId && x.ProcessedAtUtc == null);
            var pending = !hasInbox
                ? new List<SquareAttendanceRefreshRequest>()
                : await scopedQueue.Where(x => x.NextAttemptAtUtc == null || x.NextAttemptAtUtc <= dueAt)
                    .OrderBy(x => x.NextAttemptAtUtc).ThenBy(x => x.Id).Take(100).ToListAsync(ct);
            var pendingIds = pending.Select(x => x.TimecardId).Distinct(StringComparer.Ordinal).ToArray();
            if (checkpoint != null && pendingIds.Length > 0)
            {
                var alreadyDeleted = await latest.AsNoTracking().Where(x =>
                    x.Readiness == "Deleted" && pendingIds.Contains(x.TimecardId)).ToListAsync(ct);
                knownDeleted.AddRange(alreadyDeleted.Select(x => new AttendanceObservation(x.TimecardId,
                    AttendanceReadiness.Deleted, "Square confirmed deletion.", SourceUpdatedAt: x.SourceUpdatedAt)));
            }
            if (!advance && knownDeleted.Count == 0 && pending.Count == 0)
                return new AttendancePollResult(false, startUtc, startUtc, 0, 0, 0, 0, 0);

            var tracked = checkpoint == null || !advance ? Array.Empty<string>() : await latest
                .Where(x => x.Readiness == "Open" || x.Readiness == "Blocked")
                .Select(x => x.TimecardId).ToArrayAsync(ct);
            var mappings = await db.SquareEmployeeMappings.AsNoTracking().Where(x =>
                x.StoreIntegrationId == storeIntegrationId && x.Active)
                .ToDictionaryAsync(x => x.SquareTeamMemberId, x => x.FourthEmployeeNumber, StringComparer.Ordinal, ct);

            var tombstones = knownDeleted.ToDictionary(x => x.TimecardId, StringComparer.Ordinal);
            var deferred = new HashSet<string>(StringComparer.Ordinal);
            var notFound = new HashSet<string>(StringComparer.Ordinal);
            var rows = (await intake.ReadAsync(squareLocationId, zone, startUtc, endUtc, lookback,
                tracked.Concat(pendingIds).Where(x => !tombstones.ContainsKey(x)), mappings, ct,
                searchWindows: advance, deferrableIds: pendingIds.Except(tracked, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal),
                deferred: deferred, notFound: notFound)).ToList();
            if (rows.Any(x => string.IsNullOrWhiteSpace(x.TimecardId)))
                throw new InvalidOperationException("Attendance source returned a record without an ID; the checkpoint was not advanced.");
            var keys = rows.Select(x => x.TimecardId).ToArray();
            if (keys.Length > 0 && !string.IsNullOrWhiteSpace(merchantId))
            {
                var events = await inbox.Where(x => keys.Contains(x.TimecardId)).ToListAsync(ct);
                for (var i = 0; i < rows.Count; i++)
                {
                    var row = rows[i];
                    var deletion = events.Where(x => x.TimecardId == row.TimecardId).MaxBy(x => x.OccurredAtUtc);
                    if (deletion != null && IsDeletionCurrent(deletion, row.SourceUpdatedAt))
                        rows[i] = Deleted(deletion);
                    tombstones.Remove(row.TimecardId);
                }
            }
            rows.AddRange(tombstones.Values);
            keys = rows.Select(x => x.TimecardId).ToArray();
            // Serialize the short persistence phase across this brand's stores, not Square reads.
            // Otherwise two locations can both decide they are the first to observe a card.
            await using var transaction = !string.IsNullOrWhiteSpace(merchantId) && (rows.Count > 0 || pending.Count > 0)
                ? await db.Database.BeginTransactionAsync(ct) : null;
            if (transaction != null && db.Database.IsSqlServer())
                await SquareSqlTransactionLock.AcquireAsync(db, transaction,
                    "SquareAttendanceBrand:" + brandId.ToString(CultureInfo.InvariantCulture), ct);

            var refreshed = rows.ToDictionary(x => x.TimecardId, StringComparer.Ordinal);
            var attemptedIds = pending.Select(x => x.Id).ToArray();
            // The targeted batch limits Square API calls, not the set of signed updates that
            // a window observation must satisfy. Include cooldown and out-of-batch events.
            var relevant = hasInbox && (keys.Length != 0 || attemptedIds.Length != 0)
                ? await scopedQueue.Where(x => keys.Contains(x.TimecardId) || attemptedIds.Contains(x.Id)).ToListAsync(ct)
                : new List<SquareAttendanceRefreshRequest>();
            var processed = new List<SquareAttendanceRefreshRequest>();
            var heldIds = new HashSet<string>(StringComparer.Ordinal);
            var pendingLocationHolds = 0;
            // A signed update routed to another location may be a transfer. Do not
            // promote the old location's window observation or consume the new store's queue.
            if (hasInbox && keys.Length != 0)
            {
                var inboundTransfers = await db.SquareAttendanceRefreshRequests.AsNoTracking().Where(x =>
                    x.BrandId == brandId && x.MerchantId == merchantId && x.OAuthApplicationId == oauthApplicationId &&
                    x.SquareLocationId != squareLocationId && x.ProcessedAtUtc == null && keys.Contains(x.TimecardId))
                    .Select(x => x.TimecardId).Distinct().ToArrayAsync(ct);
                heldIds.UnionWith(inboundTransfers);
                pendingLocationHolds = rows.Count(x => x.Readiness != AttendanceReadiness.Deleted && heldIds.Contains(x.TimecardId));
            }
            var attempted = attemptedIds.ToHashSet();
            foreach (var group in relevant.GroupBy(x => x.TimecardId, StringComparer.Ordinal))
            {
                if (!deferred.Contains(group.Key) && refreshed.TryGetValue(group.Key, out var row) &&
                    (!heldIds.Contains(group.Key) || row.Readiness == AttendanceReadiness.Deleted) &&
                    group.All(request => row.Readiness == AttendanceReadiness.Deleted
                        ? !request.SourceUpdatedAt.HasValue || row.SourceUpdatedAt >= request.SourceUpdatedAt
                        : CoversRefresh(row, request)))
                    processed.AddRange(group);
                else
                {
                    heldIds.Add(group.Key);
                    foreach (var request in group.Where(x => attempted.Contains(x.Id)))
                    {
                        request.AttemptCount = Math.Clamp(request.AttemptCount, 0, 999_999) + 1;
                        var delayMinutes = Math.Min(360, 15 * (1 << Math.Min(request.AttemptCount - 1, 5)));
                        request.NextAttemptAtUtc = dueAt.AddMinutes(delayMinutes);
                    }
                }
            }
            rows.RemoveAll(x => heldIds.Contains(x.TimecardId) && x.Readiness != AttendanceReadiness.Deleted);

            var previous = checkpoint == null ? new Dictionary<string, SquareAttendanceRevision>(StringComparer.Ordinal) :
                await latest.AsNoTracking().Where(x => keys.Contains(x.TimecardId))
                    .ToDictionaryAsync(x => x.TimecardId, StringComparer.Ordinal, ct);
            var otherStoreHolds = 0;
            var crossStoreCards = new HashSet<string>(StringComparer.Ordinal);
            if (transaction != null)
            {
                var liveKeys = rows.Where(x => x.Readiness != AttendanceReadiness.Deleted).Select(x => x.TimecardId).ToArray();
                if (liveKeys.Length > 0)
                {
                    var otherStoreHistory = db.SquareAttendanceRevisions.AsNoTracking().Where(x =>
                        x.Checkpoint.StoreIntegrationId != storeIntegrationId &&
                        x.Checkpoint.StoreIntegration.Store.BrandId == brandId &&
                        x.Checkpoint.SquareMerchantId == merchantId &&
                        x.Checkpoint.SquareOAuthApplicationId == oauthApplicationId &&
                        x.Checkpoint.SquareEnvironment == squareEnvironment && liveKeys.Contains(x.TimecardId));
                    var otherLatest = await otherStoreHistory.Where(x => !otherStoreHistory.Any(newer =>
                        newer.CheckpointId == x.CheckpointId && newer.TimecardId == x.TimecardId &&
                        newer.RevisionNumber > x.RevisionNumber)).Select(x => new SquareAttendanceRevision
                        {
                            CheckpointId = x.CheckpointId, TimecardId = x.TimecardId, RevisionNumber = x.RevisionNumber,
                            Readiness = x.Readiness, SourceVersion = x.SourceVersion, SourceUpdatedAt = x.SourceUpdatedAt,
                            SourceHash = x.SourceHash, RevisionConflict = x.RevisionConflict, PayloadSha256 = x.PayloadSha256
                        }).ToListAsync(ct);
                    foreach (var sibling in otherLatest)
                    {
                        crossStoreCards.Add(sibling.TimecardId);
                        if (sibling.Readiness == "Deleted") continue; // Retain the better evidence on the originating store.
                        var hold = TransferHold(sibling.TimecardId, sibling.SourceVersion, sibling.SourceUpdatedAt,
                            sibling.SourceHash, sibling.RevisionConflict);
                        if (AppendRevision(hold, sibling, checkpoint: null, sibling.CheckpointId)) otherStoreHolds++;
                    }
                }
            }

            if (checkpoint == null)
            {
                checkpoint = new SquareAttendanceCheckpoint
                {
                    StoreIntegrationId = storeIntegrationId, SquareLocationId = squareLocationId, LocationTimezone = zone
                };
                db.SquareAttendanceCheckpoints.Add(checkpoint);
            }
            checkpoint.SquareMerchantId = merchantId;
            checkpoint.SquareOAuthApplicationId = oauthApplicationId;
            checkpoint.SquareEnvironment = squareEnvironment;

            var added = 0;
            var readiness = new List<AttendanceReadiness>();
            foreach (var observed in rows)
            {
                var row = observed;
                previous.TryGetValue(row.TimecardId, out var old);
                if (old?.Readiness == "Deleted") continue;
                if (old != null &&
                    (row.Readiness == AttendanceReadiness.Deleted
                        ? row.SourceUpdatedAt < old.SourceUpdatedAt
                        : IsOlder(row, old)))
                {
                    if (row.Readiness == AttendanceReadiness.Deleted || !crossStoreCards.Contains(row.TimecardId)) continue;
                    row = TransferHold(old.TimecardId, old.SourceVersion, old.SourceUpdatedAt, old.SourceHash, old.RevisionConflict);
                }
                else if (old != null && row.Readiness != AttendanceReadiness.Deleted &&
                    row.SourceVersion == old.SourceVersion && row.SourceUpdatedAt == old.SourceUpdatedAt &&
                    (old.RevisionConflict || row.RevisionConflict ||
                     (old.SourceHash != null && row.SourceHash != null && old.SourceHash != row.SourceHash)))
                    row = new AttendanceObservation(row.TimecardId, AttendanceReadiness.Blocked,
                        "Conflicting data for the same Square revision.", SourceVersion: old.SourceVersion,
                        SourceUpdatedAt: old.SourceUpdatedAt, RevisionConflict: true);
                if (row.Readiness != AttendanceReadiness.Deleted && crossStoreCards.Contains(row.TimecardId))
                    row = TransferHold(row.TimecardId, row.SourceVersion, row.SourceUpdatedAt, row.SourceHash, row.RevisionConflict);
                readiness.Add(row.Readiness);
                if (AppendRevision(row, old, checkpoint)) added++;
            }
            checkpoint.CompletedThroughUtc = endUtc;
            checkpoint.RevisionToken = Guid.NewGuid();
            foreach (var request in processed)
            {
                request.ProcessedAtUtc = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
                request.NextAttemptAtUtc = null;
            }
            await db.SaveChangesAsync(ct);
            if (transaction != null) await transaction.CommitAsync(ct);
            return new AttendancePollResult(advance, startUtc, endUtc, rows.Count, added,
                readiness.Count(x => x == AttendanceReadiness.Ready), readiness.Count(x => x == AttendanceReadiness.Open),
                readiness.Count(x => x == AttendanceReadiness.Blocked),
                readiness.Count(x => x == AttendanceReadiness.Deleted), processed.Count, relevant.Count - processed.Count,
                otherStoreHolds, notFound.Count, pendingLocationHolds);
        }

        private bool AppendRevision(AttendanceObservation row, SquareAttendanceRevision old, SquareAttendanceCheckpoint checkpoint,
            int checkpointId = 0)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(row);
            var digest = Convert.ToHexString(SHA256.HashData(bytes));
            if (old?.PayloadSha256 == digest) return false;
            db.SquareAttendanceRevisions.Add(new SquareAttendanceRevision
            {
                Checkpoint = checkpoint, CheckpointId = checkpointId, TimecardId = row.TimecardId,
                RevisionNumber = (old?.RevisionNumber ?? 0) + 1, SourceVersion = row.SourceVersion,
                SourceUpdatedAt = row.SourceUpdatedAt, Readiness = row.Readiness.ToString(),
                SourceHash = row.SourceHash, RevisionConflict = row.RevisionConflict,
                PayloadSha256 = digest, ObservationJson = System.Text.Encoding.UTF8.GetString(bytes), ObservedAtUtc = DateTime.UtcNow
            });
            return true;
        }

        private static AttendanceObservation TransferHold(string id, int? version, DateTimeOffset? updated, string hash, bool conflict) =>
            new(id, AttendanceReadiness.Blocked, TransferHoldReason, SourceVersion: version, SourceUpdatedAt: updated,
                SourceHash: hash, RevisionConflict: conflict);

        private static bool CoversRefresh(AttendanceObservation row, SquareAttendanceRefreshRequest request)
        {
            if (request.SourceVersion.HasValue)
            {
                if (!row.SourceVersion.HasValue || row.SourceVersion < request.SourceVersion) return false;
                if (row.SourceVersion > request.SourceVersion) return true;
            }
            return !request.SourceUpdatedAt.HasValue ||
                (row.SourceUpdatedAt.HasValue && row.SourceUpdatedAt >= request.SourceUpdatedAt);
        }

        private static bool IsDeletionCurrent(SquareAttendanceDeletion deletion, DateTimeOffset? updated) =>
            !updated.HasValue || deletion.OccurredAtUtc >= updated.Value.UtcDateTime;

        private static AttendanceObservation Deleted(SquareAttendanceDeletion deletion) =>
            new(deletion.TimecardId, AttendanceReadiness.Deleted, "Square confirmed deletion.",
                SourceUpdatedAt: new DateTimeOffset(DateTime.SpecifyKind(deletion.OccurredAtUtc, DateTimeKind.Utc)));

        private static bool IsOlder(AttendanceObservation row, SquareAttendanceRevision previous)
        {
            var comparison = Nullable.Compare(row.SourceVersion, previous.SourceVersion);
            return comparison < 0 || (comparison == 0 && row.SourceUpdatedAt < previous.SourceUpdatedAt);
        }
    }
}
