using System;
using System.Collections.Generic;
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
                .Select(x => new { x.Id, x.Status, x.RowCount }).FirstOrDefaultAsync(ct);
            if (run?.Status != "Preview" || string.IsNullOrWhiteSpace(mappingHash) || string.IsNullOrWhiteSpace(payloadHash)) return false;
            var evidence = db.PipelineEventLogs.AsNoTracking().Where(x => x.PipelineRunRecordId == run.Id && x.BrandId == brandId &&
                x.StoreIntegrationId == storeIntegrationId && x.DataType == Kind && x.SquareLocationId == location &&
                x.PeriodStartUtc == startUtc && x.PeriodEndUtc == endUtc);
            var snapshots = await evidence.Where(x => x.EventType == SnapshotEvent)
                .Select(x => x.DetailsJson).Take(2).ToListAsync(ct);
            if (snapshots.Count != 1 || snapshots[0] == null) return false;
            return IsMatchingApiSnapshot(snapshots[0], run.RowCount, mappingHash, payloadHash);
        }

        public static bool IsMatchingApiSnapshot(string json, int rows, string mappingHash, string payloadHash)
        {
            if (string.IsNullOrWhiteSpace(json) || string.IsNullOrWhiteSpace(mappingHash) ||
                string.IsNullOrWhiteSpace(payloadHash) || rows <= 0) return false;
            try
            {
                using var saved = JsonDocument.Parse(json);
                return Text(saved.RootElement, "Environment") == "Production" && Bool(saved.RootElement, "Provisional", false) &&
                    Text(saved.RootElement, "MappingSha256") == mappingHash && Text(saved.RootElement, "PayloadSha256") == payloadHash &&
                    saved.RootElement.TryGetProperty("Holds", out var holds) && holds.ValueKind == JsonValueKind.Array && holds.GetArrayLength() == 0 &&
                    saved.RootElement.TryGetProperty("Evidence", out var evidence) &&
                    evidence.ValueKind == JsonValueKind.Object && HasZeroIssueCounts(evidence) &&
                    evidence.TryGetProperty("Examples", out var examples) && examples.ValueKind == JsonValueKind.Array &&
                    examples.GetArrayLength() == 0 && HasMatchingMeasures(evidence);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
        }
        private static bool HasZeroIssueCounts(JsonElement evidence) =>
            new[] { "RawIssueCount", "CsvRefundIssueCount" }.All(name =>
                evidence.TryGetProperty(name, out var count) && count.ValueKind == JsonValueKind.Number &&
                count.TryGetInt32(out var n) && n == 0);

        // Check the persisted contract directly: neither an absent amount nor a legacy
        // dashboard/manual review can act as evidence of an exact API-to-CSV match.
        private static bool HasMatchingMeasures(JsonElement evidence)
        {
            if (!evidence.TryGetProperty("Measures", out var measures) || measures.ValueKind != JsonValueKind.Array)
                return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var compared = new HashSet<string>(StringComparer.Ordinal);
            foreach (var measure in measures.EnumerateArray())
            {
                if (measure.ValueKind != JsonValueKind.Object) return false;
                var key = Text(measure, "Key");
                if (string.IsNullOrWhiteSpace(key) || !seen.Add(key) ||
                    !measure.TryGetProperty("Square", out var square) || square.ValueKind != JsonValueKind.Number ||
                    !square.TryGetDecimal(out var source) || !measure.TryGetProperty("Fourth", out var fourth)) return false;
                if (fourth.ValueKind == JsonValueKind.Null) continue; // Some totals use a different clock.
                if (fourth.ValueKind != JsonValueKind.Number || !fourth.TryGetDecimal(out var csv) ||
                    csv != source || (key == "checks" && source <= 0)) return false;
                compared.Add(key);
            }
            string[] required = ["checks", "gross", "discounts", "net-items", "item-tax", "check-total", "tips",
                "service-charges", "tender-count", "tenders", "refund-count", "refunds", "net-tenders"];
            return compared.IsSupersetOf(required);
        }
        private static string Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        private static bool Bool(JsonElement e, string name, bool expected) =>
            e.TryGetProperty(name, out var value) && value.ValueKind == (expected ? JsonValueKind.True : JsonValueKind.False);
    }
}
