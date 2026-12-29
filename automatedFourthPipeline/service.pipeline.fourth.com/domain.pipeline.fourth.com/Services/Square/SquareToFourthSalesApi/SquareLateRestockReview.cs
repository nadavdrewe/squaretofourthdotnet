using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;

namespace domain.pipeline.fourth.com.Services.Square;

// Alert only: never claim, mutate or replay a previously delivered day.
public static class SquareLateRestockReview
{
    public static async Task<IReadOnlyList<DateOnly>> CheckAsync(FourthPipelineContext db, int brandId, int storeId,
        string location, DateOnly day, ISquareNightlyRefundSource source, CancellationToken ct)
    {
        var from = day.AddDays(-7);
        var receipts = await db.PosSalesSubmissions.AsNoTracking().Where(s => s.BrandId == brandId &&
            s.StoreIntegrationId == storeId && s.SquareLocationId == location && s.TradingDate >= from &&
            s.TradingDate < day && (s.Status == "FileReceived" || s.Status == "Imported" || s.Status == "Uploaded"))
            .Select(s => new { s.TradingDate, s.PayloadSha256, s.FourthSiteCode, s.ClaimedAtUtc }).Distinct().ToListAsync(ct);
        var changed = new SortedSet<DateOnly>();
        foreach (var receipt in receipts)
        {
            var date = receipt.TradingDate.ToDateTime(TimeOnly.MinValue);
            // A later portal preview may produce identical bytes but is not the evidence
            // that authorised this submission. Only use the worker's pre-claim snapshot.
            var snapshot = await db.PipelineEventLogs.AsNoTracking().Where(e => e.BrandId == brandId &&
                e.StoreIntegrationId == storeId && e.SquareLocationId == location && e.TransactionDate == date &&
                e.FourthLocationCode == receipt.FourthSiteCode && e.DataType == SquareDailySalesDispatchReview.Kind &&
                e.EventType == SquareDailySalesDispatchReview.SnapshotEvent && e.Status == "Preview" &&
                e.WhenCreatedUTC <= receipt.ClaimedAtUtc && e.DetailsJson.Contains("\"InferredSkips\"") &&
                e.DetailsJson.Contains(receipt.PayloadSha256))
                .OrderByDescending(e => e.Id).Select(e => e.DetailsJson).FirstOrDefaultAsync(ct);
            if (snapshot == null) continue; // Legacy/manual submissions have no inferred skips.
            using var doc = JsonDocument.Parse(snapshot);
            var root = doc.RootElement;
            if (root.GetProperty("PayloadSha256").GetString() != receipt.PayloadSha256 ||
                !root.TryGetProperty("InferredSkips", out var element) || element.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Invalid archived stock decision.");
            foreach (var group in element.Deserialize<SquareInferredSkip[]>().GroupBy(s => s.RefundId))
            {
                var refund = await source.ReadRefundAsync(group.Key, ct);
                if (refund?.Id != group.Key || refund.LocationId != location || refund.Status != "COMPLETED" ||
                    group.Any(s => s.ReturnOrderId != refund.OrderId))
                {
                    changed.Add(receipt.TradingDate);
                    continue;
                }
                var order = await source.ReadOrderAsync(refund.OrderId, ct);
                var movements = await source.ReadStockAsync(refund, order, ct);
                foreach (var skip in group)
                {
                    var now = movements.Where(m => m.VariationId == skip.VariationId).ToArray();
                    if (now.Length != 1 || now[0].AdjustmentId != skip.AdjustmentId || now[0].Quantity != skip.Quantity ||
                        now[0].FromState != "SOLD" || now[0].ToState != "RETURNED_BY_CUSTOMER" ||
                        now[0].RefundId != skip.RefundId || now[0].LocationId != location)
                        changed.Add(receipt.TradingDate);
                }
            }
        }
        return changed.ToArray();
    }
}
