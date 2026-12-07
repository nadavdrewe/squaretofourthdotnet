using Square;
using Square.Labor;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace square.pipeline.fourth.com.Services
{
    public interface ISquareTimecardSource
    {
        Task<IReadOnlyList<Timecard>> SearchAsync(string locationId, DateTimeOffset start,
            DateTimeOffset end, bool byClockOut, CancellationToken ct);
        Task<Timecard> RetrieveAsync(string id, CancellationToken ct);
    }

    public class LaborService : BaseService, ISquareTimecardSource
    {
        public LaborService(string apiToken, string baseUrl = null) : base(apiToken, baseUrl) { }

        public async Task<IEnumerable<Timecard>> GetTimecardsForLocationByDateTimeUTC(
            string locationId, DateTime startTimeUTC, DateTime endTimeUTC) =>
            await SearchAsync(locationId, Utc(startTimeUTC), Utc(endTimeUTC), false, CancellationToken.None);

        public async Task<IReadOnlyList<Timecard>> SearchAsync(string locationId, DateTimeOffset start,
            DateTimeOffset end, bool byClockOut, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(locationId) || start >= end)
                throw new ArgumentException("Timecard reads require a location and a non-empty time window.");
            var range = new TimeRange
            {
                StartAt = start.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                EndAt = end.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
            };
            var query = new TimecardQuery
            {
                Filter = new TimecardFilter
                {
                    LocationIds = new List<string> { locationId },
                    Start = byClockOut ? null : range,
                    End = byClockOut ? range : null
                },
                Sort = byClockOut ? null : new TimecardSort
                {
                    Field = TimecardSortField.StartAt,
                    Order = SortOrder.Asc
                }
            };
            var results = new List<Timecard>();
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string cursor = null;
            do
            {
                ct.ThrowIfCancellationRequested();
                var page = await _client.Labor.SearchTimecardsAsync(
                    new SearchTimecardsRequest { Query = query, Limit = 100, Cursor = cursor },
                    new RequestOptions { MaxRetries = 2 }, cancellationToken: ct);
                if (page.Errors?.Any() == true)
                    throw new InvalidOperationException("Square reported errors in a timecard search page.");
                if (page.Timecards != null) results.AddRange(page.Timecards);
                cursor = page.Cursor;
                if (!string.IsNullOrEmpty(cursor) && !cursors.Add(cursor))
                    throw new InvalidOperationException("Square returned a repeated timecard cursor.");
            } while (!string.IsNullOrEmpty(cursor));
            return results;
        }

        public async Task<Timecard> RetrieveAsync(string id, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A timecard ID is required.", nameof(id));
            var response = await _client.Labor.RetrieveTimecardAsync(new RetrieveTimecardRequest { Id = id },
                new RequestOptions { MaxRetries = 2 }, cancellationToken: ct);
            if (response.Errors?.Any() == true || response.Timecard == null || response.Timecard.Id != id)
                throw new InvalidOperationException("Square did not return the requested timecard.");
            return response.Timecard;
        }

        private static DateTimeOffset Utc(DateTime value) =>
            value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
    }
}
