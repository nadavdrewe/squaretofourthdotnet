using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using square.pipeline.fourth.com.Services;
using Square;

namespace domain.pipeline.fourth.com.Services.Square.SquareToFourthTimesheetsApi
{
    public enum AttendanceReadiness { Ready, Open, Blocked, Deleted }
    public sealed record AttendanceBreak(string Id, DateTimeOffset Start, DateTimeOffset? End, bool IsPaid);
    public sealed record AttendanceObservation(string TimecardId, AttendanceReadiness Readiness, string Reason,
        string SquareLocationId = null, string SquareTeamMemberId = null, string FourthEmployeeNumber = null,
        string SquareJobId = null, string LocationTimezone = null, int? SourceVersion = null,
        DateTimeOffset? SourceUpdatedAt = null, DateTimeOffset? ClockIn = null, DateTimeOffset? ClockOut = null,
        IReadOnlyList<AttendanceBreak> Breaks = null, TimeSpan? Elapsed = null, TimeSpan? UnpaidBreakTime = null,
        string SourceHash = null, bool RevisionConflict = false)
    {
        // Derive from persisted breaks so this does not change hashes of prior observations.
        [JsonIgnore]
        public TimeSpan? PaidBreakTime => ClockOut.HasValue && Breaks != null && Breaks.All(x => x.End.HasValue)
            ? TimeSpan.FromTicks(Breaks.Where(x => x.IsPaid).Sum(x => (x.End.Value - x.Start).Ticks))
            : null;
    }

    /// <summary>Square reads and validation only. Produces no Fourth request or payroll calculation.</summary>
    public sealed class SquareAttendanceIntake(ISquareTimecardSource source)
    {
        public const string MissingEmployeeMappingReason = "No confirmed Fourth employee number for the Square team member.";

        public async Task<IReadOnlyList<AttendanceObservation>> ReadAsync(string locationId, string locationTimezone,
            DateTimeOffset start, DateTimeOffset end, TimeSpan correctionLookback, IEnumerable<string> trackedIds,
            IReadOnlyDictionary<string, string> employeeNumbers, CancellationToken ct = default, bool searchWindows = true,
            ISet<string> deferrableIds = null, ISet<string> deferred = null, ISet<string> notFound = null)
        {
            if (string.IsNullOrWhiteSpace(locationId) || string.IsNullOrWhiteSpace(locationTimezone) ||
                (searchWindows && start >= end) || correctionLookback < TimeSpan.Zero)
                throw new ArgumentException("Attendance needs a location, time zone and valid lookback window.");
            var zone = TimeZoneInfo.FindSystemTimeZoneById(locationTimezone);
            var lower = start - correctionLookback;
            // Square combines start/end predicates with AND. Read separately and union.
            var observations = new List<(Timecard Card, bool InScope)>();
            if (searchWindows)
            {
                var starts = await source.SearchAsync(locationId, lower, end, false, ct);
                var ends = await source.SearchAsync(locationId, lower, end, true, ct);
                observations.AddRange(starts.Select(card => (card, InWindowOrInvalid(card?.StartAt))));
                observations.AddRange(ends.Select(card => (card,
                    !(card?.Status?.Value == "OPEN" && string.IsNullOrEmpty(card.EndAt)) && InWindowOrInvalid(card?.EndAt))));
            }
            foreach (var id in (trackedIds ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal))
            {
                // A failed/missing retrieval does not imply a deletion.
                try
                {
                    var card = await source.RetrieveAsync(id, ct);
                    if (card == null || card.Id != id) throw new InvalidOperationException("Tracked Square timecard could not be verified.");
                    observations.Add((card, true));
                }
                catch (SquareApiException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound &&
                    !ct.IsCancellationRequested && notFound != null)
                {
                    // A direct 404 is neither a verified deletion nor proof that a
                    // stale search copy can be used. Leave the last evidence intact.
                    notFound.Add(id);
                    deferred?.Add(id);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested &&
                    deferrableIds?.Contains(id) == true && deferred != null)
                {
                    deferred.Add(id);
                }
            }

            var output = new List<AttendanceObservation>();
            foreach (var group in observations.GroupBy(x => x.Card?.Id, StringComparer.Ordinal))
            {
                if (group.Key != null && notFound?.Contains(group.Key) == true) continue;
                if (string.IsNullOrWhiteSpace(group.Key))
                {
                    output.Add(new AttendanceObservation(null, AttendanceReadiness.Blocked, "Square timecard has no ID."));
                    continue;
                }
                var revisions = group.OrderByDescending(x => x.Card.Version).ThenByDescending(x => Parse(x.Card.UpdatedAt)).ToList();
                var latest = revisions[0].Card;
                var updated = Parse(latest.UpdatedAt);
                var sameRevision = revisions.TakeWhile(x => x.Card.Version == latest.Version &&
                    Parse(x.Card.UpdatedAt) == updated).ToArray();
                // Search boundaries apply to the newest revision, not to an older
                // copy returned by the other query. Targeted reads are independent.
                if (!sameRevision.Any(x => x.InScope)) continue;
                var conflicting = sameRevision.Skip(1).Any(x => Fingerprint(x.Card) != Fingerprint(latest));
                output.Add(conflicting
                    ? new AttendanceObservation(group.Key, AttendanceReadiness.Blocked, "Conflicting data for the same Square revision.",
                        SourceVersion: latest.Version, SourceUpdatedAt: Parse(latest.UpdatedAt), RevisionConflict: true)
                    : Normalize(latest, locationId, zone, employeeNumbers) with
                    {
                        SourceHash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Fingerprint(latest))))
                    });
            }
            return output;

            bool InWindowOrInvalid(string timestamp)
            {
                var instant = Parse(timestamp);
                // Keep invalid source timestamps visible to validation. Do not
                // silently turn missing/malformed evidence into an empty scan.
                return !instant.HasValue || (instant.Value >= lower && instant.Value < end);
            }
        }

        private static AttendanceObservation Normalize(Timecard card, string locationId, TimeZoneInfo zone,
            IReadOnlyDictionary<string, string> numbers)
        {
            AttendanceObservation Block(string reason) => new(card.Id, AttendanceReadiness.Blocked, reason,
                SourceVersion: card.Version, SourceUpdatedAt: Parse(card.UpdatedAt));
            if (!string.Equals(card.LocationId, locationId, StringComparison.Ordinal))
                return Block("Timecard moved or belongs to another Square location; reconcile before export.");
            var start = Parse(card.StartAt);
            var end = Parse(card.EndAt);
            var updated = Parse(card.UpdatedAt);
            if (!start.HasValue || (!string.IsNullOrEmpty(card.EndAt) && !end.HasValue) ||
                (!string.IsNullOrEmpty(card.UpdatedAt) && !updated.HasValue) || end < start)
                return Block("Invalid or out-of-order Square timestamp.");
            var status = card.Status?.Value;
            if ((status != "OPEN" && status != "CLOSED") || (status == "CLOSED") != end.HasValue)
                return Block("Square timecard status disagrees with its clock-out.");

            var breaks = new List<AttendanceBreak>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in card.Breaks ?? Array.Empty<Break>())
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Id) || !ids.Add(item.Id))
                    return Block("Missing or duplicate Square break ID.");
                var from = Parse(item.StartAt);
                var to = Parse(item.EndAt);
                if (!from.HasValue || from < start || from > end || to < from || to > end ||
                    (!to.HasValue && (end.HasValue || !string.IsNullOrEmpty(item.EndAt))))
                    return Block("Square break is outside the shift, incomplete or invalid.");
                breaks.Add(new AttendanceBreak(item.Id, from.Value, to, item.IsPaid));
            }
            breaks.Sort((a, b) => a.Start.CompareTo(b.Start));
            for (var i = 1; i < breaks.Count; i++)
                if (!breaks[i - 1].End.HasValue || breaks[i - 1].End > breaks[i].Start)
                    return Block("Square breaks overlap.");

            var unpaid = end.HasValue
                ? TimeSpan.FromTicks(breaks.Where(x => !x.IsPaid).Sum(x => (x.End.Value - x.Start).Ticks))
                : (TimeSpan?)null;
            // Destination mapping is independent of source normalization. Retain the
            // validated source facts under a hold, but do not synthesize a target ID.
            string number = null;
            var mapped = !string.IsNullOrWhiteSpace(card.TeamMemberId) && numbers != null &&
                numbers.TryGetValue(card.TeamMemberId, out number) && !string.IsNullOrWhiteSpace(number);
            var readiness = !mapped ? AttendanceReadiness.Blocked :
                end.HasValue ? AttendanceReadiness.Ready : AttendanceReadiness.Open;
            return new AttendanceObservation(card.Id, readiness, mapped ? null : MissingEmployeeMappingReason,
                locationId, card.TeamMemberId, mapped ? number : null, card.Wage?.JobId, zone.Id,
                card.Version, updated, start, end, breaks.AsReadOnly(), end - start, unpaid);
        }

        private static DateTimeOffset? Parse(string value) =>
            value != null && Regex.IsMatch(value, @"T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$",
                RegexOptions.CultureInvariant) &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;

        private static string Fingerprint(Timecard card) => JsonSerializer.Serialize(new
        {
            card.StartAt, card.EndAt, Status = card.Status?.Value, card.TeamMemberId, card.LocationId, Job = card.Wage?.JobId,
            Breaks = card.Breaks?.Where(x => x != null).OrderBy(x => x.Id, StringComparer.Ordinal)
                .Select(x => new { x.Id, x.StartAt, x.EndAt, x.IsPaid })
        });
    }
}
