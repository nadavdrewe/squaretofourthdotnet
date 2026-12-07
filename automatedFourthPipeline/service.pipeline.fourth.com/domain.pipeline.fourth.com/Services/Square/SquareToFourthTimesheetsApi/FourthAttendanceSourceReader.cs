using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;
using shared.pipeline.fourth.com;

namespace domain.pipeline.fourth.com.Services.Square.SquareToFourthTimesheetsApi
{
    public enum FourthAttendanceSourceStatus
    {
        NotFound, SquareBindingChanged, StaleRevision, SourceHeld, PendingSquareChange,
        WorkforceMappingRequired, EmployeeMappingChanged, ReadyForRouteValidation
    }

    public sealed record FourthAttendanceSourceInput(long StoredRevisionId, int RevisionNumber, string PayloadSha256,
        string FourthLocationCode, AttendanceObservation Observation);

    public sealed record FourthAttendanceSourceResult(FourthAttendanceSourceStatus Status, FourthAttendanceSourceInput Input = null);

    public sealed record FourthAttendanceSourceRequest(int BrandId, int StoreIntegrationId, long StoredRevisionId)
    {
        public const string Command = "--check-fourth-attendance-source";

        public static bool TryParse(string[] args, out FourthAttendanceSourceRequest request)
        {
            request = null;
            if (args?.Length != 4 || args[0] != Command ||
                !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var brand) || brand <= 0 ||
                !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var store) || store <= 0 ||
                !long.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out var revision) || revision <= 0)
                return false;
            request = new(brand, store, revision);
            return true;
        }
    }

    /// <summary>Shared source preflight for Fourth actual-hours routes. Never claims, serializes a Fourth payload or sends anything.</summary>
    public static class FourthAttendanceSourceReader
    {
        public static async Task<FourthAttendanceSourceResult> ReadStoredRevisionAsync(FourthPipelineContext db,
            FourthAttendanceSourceRequest request, CancellationToken ct = default)
        {
            if (request.BrandId <= 0 || request.StoreIntegrationId <= 0 || request.StoredRevisionId <= 0)
                throw new ArgumentException("An explicit brand, store and stored source revision are required.");

            // Do not resolve the Square timecard ID or expose status for another store.
            var exact = await db.SquareAttendanceRevisions.AsNoTracking()
                .Where(x => x.Id == request.StoredRevisionId && x.Checkpoint.StoreIntegrationId == request.StoreIntegrationId &&
                    x.Checkpoint.StoreIntegration.Store.BrandId == request.BrandId)
                .Select(x => new { x.TimecardId, x.RevisionNumber }).SingleOrDefaultAsync(ct);
            if (exact == null) return new(FourthAttendanceSourceStatus.NotFound);
            var result = await ReadAsync(db, request.BrandId, request.StoreIntegrationId, exact.TimecardId, exact.RevisionNumber, ct);
            return result.Input != null && result.Input.StoredRevisionId != request.StoredRevisionId
                ? new(FourthAttendanceSourceStatus.StaleRevision) : result;
        }

        public static async Task<FourthAttendanceSourceResult> ReadAsync(FourthPipelineContext db, int brandId,
            int storeIntegrationId, string timecardId, int expectedRevision, CancellationToken ct = default)
        {
            if (brandId <= 0 || storeIntegrationId <= 0 || expectedRevision <= 0 || string.IsNullOrWhiteSpace(timecardId))
                throw new ArgumentException("An explicit brand, store, timecard and source revision are required.");

            var checkpoint = await db.SquareAttendanceCheckpoints.AsNoTracking().SingleOrDefaultAsync(x =>
                x.StoreIntegrationId == storeIntegrationId && x.StoreIntegration.Active &&
                x.StoreIntegration.IntegrationType == IntegrationTypes.SquareToFourthPosSales &&
                x.StoreIntegration.Store.Active && x.StoreIntegration.Store.BrandId == brandId &&
                x.StoreIntegration.Store.Brand.Active, ct);
            if (checkpoint == null) return new(FourthAttendanceSourceStatus.NotFound);

            var locations = await db.SquareStoreConfigs.AsNoTracking().Where(x =>
                x.Active && x.StoreIntegrationId == storeIntegrationId).Select(x => x.LocationId).Take(2).ToArrayAsync(ct);
            var metadata = await SquareWorkerOAuthProbe.BrandCredentials(db, brandId).AsNoTracking()
                .Select(x => x.SupplimentalData2).FirstOrDefaultAsync(ct);
            var binding = SquareOAuthTokenMetadata.FromStoredValue(metadata);
            if (locations.Length != 1 || locations[0] != checkpoint.SquareLocationId ||
                binding?.SquareOAuthApplicationId is not > 0 || string.IsNullOrWhiteSpace(checkpoint.SquareMerchantId) ||
                binding.SquareMerchantId != checkpoint.SquareMerchantId ||
                checkpoint.SquareOAuthApplicationId != binding.SquareOAuthApplicationId ||
                checkpoint.SquareEnvironment is not (SquareOAuthEnvironment.Production or SquareOAuthEnvironment.Sandbox) ||
                checkpoint.SquareEnvironment != binding.SquareEnvironment)
                return new(FourthAttendanceSourceStatus.SquareBindingChanged);

            var latest = await db.SquareAttendanceRevisions.AsNoTracking()
                .Where(x => x.CheckpointId == checkpoint.Id && x.TimecardId == timecardId)
                .OrderByDescending(x => x.RevisionNumber).FirstOrDefaultAsync(ct);
            if (latest == null) return new(FourthAttendanceSourceStatus.NotFound);
            if (latest.RevisionNumber != expectedRevision) return new(FourthAttendanceSourceStatus.StaleRevision);
            if (latest.RevisionConflict || latest.Readiness != nameof(AttendanceReadiness.Ready))
                return new(FourthAttendanceSourceStatus.SourceHeld);

            // Include all locations: a pending signed move makes the old store's latest row unsafe, too.
            var hasPending = await db.SquareAttendanceRefreshRequests.AsNoTracking().AnyAsync(x =>
                x.BrandId == brandId && x.MerchantId == checkpoint.SquareMerchantId &&
                x.OAuthApplicationId == binding.SquareOAuthApplicationId && x.TimecardId == timecardId &&
                x.ProcessedAtUtc == null, ct);
            var revisionTime = latest.SourceUpdatedAt?.UtcDateTime;
            var hasDeletion = await db.SquareAttendanceDeletions.AsNoTracking().AnyAsync(x =>
                x.BrandId == brandId && x.MerchantId == checkpoint.SquareMerchantId &&
                x.OAuthApplicationId == binding.SquareOAuthApplicationId && x.TimecardId == timecardId &&
                (revisionTime == null || x.OccurredAtUtc >= revisionTime), ct);
            if (hasPending || hasDeletion) return new(FourthAttendanceSourceStatus.PendingSquareChange);

            AttendanceObservation observation;
            try
            {
                var bytes = Encoding.UTF8.GetBytes(latest.ObservationJson);
                if (Convert.ToHexString(SHA256.HashData(bytes)) != latest.PayloadSha256)
                    return new(FourthAttendanceSourceStatus.SourceHeld);
                observation = JsonSerializer.Deserialize<AttendanceObservation>(bytes);
            }
            catch (JsonException) { return new(FourthAttendanceSourceStatus.SourceHeld); }
            if (observation == null || observation.Readiness != AttendanceReadiness.Ready ||
                observation.TimecardId != timecardId || observation.SquareLocationId != checkpoint.SquareLocationId ||
                observation.LocationTimezone != checkpoint.LocationTimezone || !observation.ClockIn.HasValue ||
                !observation.ClockOut.HasValue || observation.ClockOut < observation.ClockIn ||
                observation.SourceVersion != latest.SourceVersion || observation.SourceUpdatedAt != latest.SourceUpdatedAt ||
                string.IsNullOrWhiteSpace(latest.SourceHash) || observation.SourceHash != latest.SourceHash ||
                string.IsNullOrWhiteSpace(observation.SquareTeamMemberId))
                return new(FourthAttendanceSourceStatus.SourceHeld);

            var workforce = await db.FourthWorkforceStoreConfigs.AsNoTracking().Where(x =>
                x.StoreIntegrationId == storeIntegrationId && x.Active).Select(x => x.LocationCode).SingleOrDefaultAsync(ct);
            if (string.IsNullOrWhiteSpace(workforce)) return new(FourthAttendanceSourceStatus.WorkforceMappingRequired);
            var employee = await db.SquareEmployeeMappings.AsNoTracking().Where(x => x.StoreIntegrationId == storeIntegrationId &&
                x.Active && x.SquareTeamMemberId == observation.SquareTeamMemberId)
                .Select(x => x.FourthEmployeeNumber).SingleOrDefaultAsync(ct);
            if (string.IsNullOrWhiteSpace(employee) || employee != observation.FourthEmployeeNumber)
                return new(FourthAttendanceSourceStatus.EmployeeMappingChanged);
            return new(FourthAttendanceSourceStatus.ReadyForRouteValidation,
                new(latest.Id, latest.RevisionNumber, latest.PayloadSha256, workforce, observation));
        }
    }
}
