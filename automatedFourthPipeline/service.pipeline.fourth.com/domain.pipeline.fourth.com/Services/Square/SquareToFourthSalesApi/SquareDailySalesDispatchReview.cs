using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;

namespace domain.pipeline.fourth.com.Services.Square
{
    public static class SquareDailySalesDispatchReview
    {
        public const string Kind = "SquareDailyReconciliation";
        public const string SnapshotEvent = "DailySalesSnapshot";
        public const string ComparisonEvent = "IndependentSquareComparison";
        public const string DashboardEvent = "DashboardTransactionsComparison";

        public static async Task<bool> HasMatchingReviewAsync(FourthPipelineContext db, int brandId, int storeIntegrationId,
            string location, string fourthSite, DateTime startUtc, DateTime endUtc, string mappingHash, string payloadHash,
            CancellationToken ct = default)
        {
            var run = await db.PipelineRunRecords.AsNoTracking().Where(x => x.DataType == Kind && x.BrandId == brandId &&
                x.StoreIntegrationId == storeIntegrationId && x.SquareLocationId == location && x.FourthLocationCode == fourthSite &&
                x.PeriodStartUtc == startUtc && x.PeriodEndUtc == endUtc).OrderByDescending(x => x.Id)
                .Select(x => new { x.Id, x.Status }).FirstOrDefaultAsync(ct);
            if (run?.Status != "Preview" || string.IsNullOrWhiteSpace(mappingHash) || string.IsNullOrWhiteSpace(payloadHash)) return false;
            var evidence = db.PipelineEventLogs.AsNoTracking().Where(x => x.PipelineRunRecordId == run.Id && x.BrandId == brandId &&
                x.StoreIntegrationId == storeIntegrationId && x.DataType == Kind && x.SquareLocationId == location &&
                x.PeriodStartUtc == startUtc && x.PeriodEndUtc == endUtc);
            var snapshots = await evidence.Where(x => x.EventType == SnapshotEvent)
                .Select(x => x.DetailsJson).Take(2).ToListAsync(ct);
            if (snapshots.Count != 1 || snapshots[0] == null) return false;
            var comparison = await evidence.Where(x => x.EventType == ComparisonEvent).OrderByDescending(x => x.Id)
                .Select(x => x.DetailsJson).FirstOrDefaultAsync(ct);
            if (comparison == null) return false;
            var dashboard = await evidence.Where(x => x.EventType == DashboardEvent).OrderByDescending(x => x.Id)
                .Select(x => new { x.DetailsJson }).FirstOrDefaultAsync(ct);
            try
            {
                using var saved = JsonDocument.Parse(snapshots[0]);
                using var review = JsonDocument.Parse(comparison);
                return Text(saved.RootElement, "Environment") == "Production" && Bool(saved.RootElement, "Provisional", false) &&
                    Text(saved.RootElement, "MappingSha256") == mappingHash && Text(saved.RootElement, "PayloadSha256") == payloadHash &&
                    saved.RootElement.TryGetProperty("Holds", out var holds) && holds.ValueKind == JsonValueKind.Array && holds.GetArrayLength() == 0 &&
                    Bool(review.RootElement, "Matches", true) && Text(review.RootElement, "PayloadSha256") == payloadHash &&
                    MeasuresMatch(saved.RootElement, review.RootElement) &&
                    (dashboard == null || DashboardMatches(dashboard.DetailsJson, payloadHash));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
        }

        private static bool DashboardMatches(string json, string payloadHash)
        {
            if (string.IsNullOrWhiteSpace(json)) return false;
            using var result = JsonDocument.Parse(json);
            var root = result.RootElement;
            return Text(root, "PayloadSha256") == payloadHash && string.IsNullOrWhiteSpace(Text(root, "Failure")) &&
                Amount(root, "UnexplainedNet", out var residual) && residual == 0 &&
                root.TryGetProperty("Comparison", out var comparison) && comparison.ValueKind == JsonValueKind.Object && Bool(comparison, "Matched", true) &&
                Amount(comparison, "MismatchCount", out var mismatches) && mismatches == 0;
        }

        private static bool MeasuresMatch(JsonElement snapshot, JsonElement review)
        {
            if (!snapshot.TryGetProperty("Evidence", out var evidence) || !evidence.TryGetProperty("Measures", out var source) ||
                source.ValueKind != JsonValueKind.Array || !review.TryGetProperty("Measures", out var report) ||
                report.ValueKind != JsonValueKind.Array || report.GetArrayLength() != 4) return false;
            foreach (var key in new[] { "checks", "tenders", "refunds", "captured" })
            {
                var saved = source.EnumerateArray().Where(x => Text(x, "Key") == key).Take(2).ToArray();
                var independent = report.EnumerateArray().Where(x => Text(x, "Key") == key).Take(2).ToArray();
                if (saved.Length != 1 || independent.Length != 1 ||
                    !Amount(saved[0], "Square", out var expected) || !Amount(independent[0], "SquareReport", out var actual) ||
                    !Amount(independent[0], "Pulled", out var pulled) || pulled != expected || actual != expected) return false;
            }
            return true;
        }
        private static bool Amount(JsonElement e, string name, out decimal amount)
        {
            amount = default;
            return e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out amount);
        }
        private static string Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        private static bool Bool(JsonElement e, string name, bool expected) =>
            e.TryGetProperty(name, out var value) && value.ValueKind == (expected ? JsonValueKind.True : JsonValueKind.False);
    }
}
