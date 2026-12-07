using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using domain.pipeline.fourth.com.Services.Square.SquareToFourthTimesheetsApi;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using web.pipeline.fourth.com.Services;

namespace web.pipeline.fourth.com.Controllers
{
    [Authorize]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public sealed class SquareAttendanceReviewController(FourthPipelineContext db, ClientAccessService access) : Controller
    {
        [HttpGet]
        public async Task<IActionResult> Index(int? brandId, CancellationToken ct)
        {
            var scope = Checkpoints();
            if (brandId.HasValue) scope = scope.Where(x => x.StoreIntegration.Store.BrandId == brandId.Value);
            return View(await scope.OrderByDescending(x => x.CompletedThroughUtc).ThenBy(x => x.Id).Take(100)
                .Select(x => new AttendanceCheckpointItem(x.Id, x.StoreIntegration.Store.BrandId,
                    x.StoreIntegration.Store.Brand.Name, x.StoreIntegration.Store.Name, x.SquareLocationId,
                    x.LocationTimezone, x.CompletedThroughUtc)).ToListAsync(ct));
        }

        [HttpGet]
        public async Task<IActionResult> Details(int id, CancellationToken ct)
        {
            var scope = await Checkpoints().Where(x => x.Id == id).Select(x => new
            {
                Checkpoint = new AttendanceCheckpointItem(x.Id, x.StoreIntegration.Store.BrandId,
                    x.StoreIntegration.Store.Brand.Name, x.StoreIntegration.Store.Name, x.SquareLocationId,
                    x.LocationTimezone, x.CompletedThroughUtc),
                MerchantId = x.SquareMerchantId,
                x.SquareOAuthApplicationId,
                x.SquareEnvironment
            }).SingleOrDefaultAsync(ct);
            if (scope == null) return NotFound();
            var checkpoint = scope.Checkpoint;

            var revisions = db.SquareAttendanceRevisions.AsNoTracking().Where(x => x.CheckpointId == id);
            var latest = revisions.Where(x => !revisions.Any(newer =>
                newer.TimecardId == x.TimecardId && newer.RevisionNumber > x.RevisionNumber));
            var counts = await latest.GroupBy(x => x.Readiness)
                .Select(x => new AttendanceReviewCount(x.Key, x.Count())).ToListAsync(ct);
            var recent = await latest.OrderByDescending(x => x.ObservedAtUtc).ThenByDescending(x => x.Id)
                .Take(10).Select(x => new AttendanceRevisionItem(x.Id, x.Readiness, x.ObservedAtUtc)).ToListAsync(ct);
            var candidates = await latest.Where(x => x.Readiness == "Blocked")
                .OrderByDescending(x => x.ObservedAtUtc).ThenByDescending(x => x.Id)
                .Take(50).Select(x => new { x.TimecardId, x.ObservedAtUtc, x.ObservationJson, x.RevisionConflict }).ToListAsync(ct);
            var blocked = candidates.Select(x => new AttendanceBlockedItem(x.TimecardId, x.ObservedAtUtc,
                SafeReason(x.ObservationJson, x.RevisionConflict))).ToList();

            // Refresh retries are keyed by seller, application and Square location, not just by brand.
            var bindingJson = await SquareWorkerOAuthProbe.BrandCredentials(db, checkpoint.BrandId).AsNoTracking()
                .Select(x => x.SupplimentalData2).FirstOrDefaultAsync(ct);
            var binding = SquareOAuthTokenMetadata.FromStoredValue(bindingJson);
            var canScopeQueue = binding?.SquareOAuthApplicationId is > 0 &&
                !string.IsNullOrWhiteSpace(scope.MerchantId) && binding.SquareMerchantId == scope.MerchantId &&
                binding.SquareOAuthApplicationId == scope.SquareOAuthApplicationId &&
                scope.SquareEnvironment is SquareOAuthEnvironment.Sandbox or SquareOAuthEnvironment.Production &&
                binding.SquareEnvironment == scope.SquareEnvironment;
            var pending = new List<AttendancePendingItem>();
            var pendingCount = 0;
            if (canScopeQueue)
            {
                var queue = db.SquareAttendanceRefreshRequests.AsNoTracking()
                    .Where(x => x.BrandId == checkpoint.BrandId && x.MerchantId == scope.MerchantId &&
                        x.OAuthApplicationId == binding.SquareOAuthApplicationId && x.SquareLocationId == checkpoint.LocationId &&
                        x.ProcessedAtUtc == null);
                pendingCount = await queue.CountAsync(ct);
                pending = await queue.OrderBy(x => x.OccurredAtUtc).ThenBy(x => x.Id).Take(50)
                    .Select(x => new AttendancePendingItem(x.TimecardId, x.OccurredAtUtc, x.SourceVersion,
                        x.AttemptCount, x.NextAttemptAtUtc)).ToListAsync(ct);
            }
            return View(new AttendanceReviewDetails(checkpoint, counts, blocked, canScopeQueue, pendingCount, pending, recent));
        }

        [HttpGet]
        public async Task<IActionResult> CheckSource(int id, long revisionId, CancellationToken ct)
        {
            if (id <= 0 || revisionId <= 0) return NotFound();
            var scope = await Checkpoints().Where(x => x.Id == id &&
                    db.SquareAttendanceRevisions.Any(r => r.Id == revisionId && r.CheckpointId == id))
                .Select(x => new { BrandId = x.StoreIntegration.Store.BrandId, x.StoreIntegrationId }).SingleOrDefaultAsync(ct);
            if (scope == null) return NotFound();
            var result = await FourthAttendanceSourceReader.ReadStoredRevisionAsync(db,
                new(scope.BrandId, scope.StoreIntegrationId, revisionId), ct);
            if (result.Status == FourthAttendanceSourceStatus.NotFound) return NotFound();
            return View(new AttendanceSourceCheck(id, revisionId, result.Status));
        }

        private IQueryable<SquareAttendanceCheckpoint> Checkpoints()
        {
            var ownedBrands = access.ManageableConnectionBrands(User);
            return db.SquareAttendanceCheckpoints.AsNoTracking()
                .Where(x => ownedBrands.Any(b => b.Id == x.StoreIntegration.Store.BrandId));
        }

        private static string SafeReason(string json, bool conflict)
        {
            if (conflict) return "Conflicting Square revisions";
            try
            {
                using var payload = JsonDocument.Parse(json ?? "");
                if (payload.RootElement.ValueKind == JsonValueKind.Object && payload.RootElement.TryGetProperty("Reason", out var reason) &&
                    reason.ValueKind == JsonValueKind.String)
                    return reason.GetString() switch
                    {
                        "Timecard moved or belongs to another Square location; reconcile before export." => "Location mismatch",
                        SquareAttendancePoller.TransferHoldReason => "Timecard seen at multiple stores",
                        SquareAttendanceIntake.MissingEmployeeMappingReason => "Missing Fourth employee mapping",
                        "Invalid or out-of-order Square timestamp." => "Invalid timestamp",
                        "Square timecard status disagrees with its clock-out." => "Clock-out and status disagree",
                        "Missing or duplicate Square break ID." or "Square break is outside the shift, incomplete or invalid."
                            or "Square breaks overlap." => "Invalid break data",
                        _ => "Needs investigation"
                    };
            }
            catch (JsonException) { }
            return "Needs investigation";
        }
    }

    public sealed record AttendanceCheckpointItem(int Id, int BrandId, string Brand, string Store, string LocationId,
        string Timezone, DateTime CompletedThroughUtc);
    public sealed record AttendanceReviewCount(string Readiness, int Count);
    public sealed record AttendanceBlockedItem(string TimecardId, DateTime ObservedAtUtc, string Reason);
    public sealed record AttendancePendingItem(string TimecardId, DateTime ReceivedAtUtc, int? SourceVersion,
        int FailedAttempts, DateTime? NextAttemptAtUtc);
    public sealed record AttendanceRevisionItem(long Id, string Readiness, DateTime ObservedAtUtc);
    public sealed record AttendanceSourceCheck(int CheckpointId, long RevisionId, FourthAttendanceSourceStatus Status);
    public sealed record AttendanceReviewDetails(AttendanceCheckpointItem Checkpoint, IReadOnlyList<AttendanceReviewCount> Counts,
        IReadOnlyList<AttendanceBlockedItem> Blocked, bool CanScopeQueue, int PendingCount,
        IReadOnlyList<AttendancePendingItem> Pending, IReadOnlyList<AttendanceRevisionItem> Recent);
}
