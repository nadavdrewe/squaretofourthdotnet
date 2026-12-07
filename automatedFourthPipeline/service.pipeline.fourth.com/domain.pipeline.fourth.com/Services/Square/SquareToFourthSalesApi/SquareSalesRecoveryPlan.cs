using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;
using Microsoft.EntityFrameworkCore;

namespace domain.pipeline.fourth.com.Services.Square
{
    public sealed record SquareSalesRecoveryWindow(DateOnly TradingDate, DateTime StartUtc, DateTime EndUtc);

    public static class SquareSalesRecoveryPlan
    {
        public static async Task<IReadOnlyList<SquareSalesRecoveryWindow>> FindPreviewWindowsAsync(FourthPipelineContext db,
            int brandId, int storeIntegrationId, string locationId, SquareSalesTradingClock clock, DateOnly lastClosedTradingDate,
            int lookbackDays, int previewLimit, CancellationToken ct = default)
        {
            if (lookbackDays is < 1 or > 31 || previewLimit is < 1 or > 7 || string.IsNullOrWhiteSpace(locationId))
                throw new ArgumentException("Sales recovery needs a location, 1–31 previous days, and a 1–7 window preview limit.");
            var scoped = await db.StoreIntegrations.AsNoTracking().AnyAsync(x => x.Id == storeIntegrationId && x.Active &&
                x.Store.BrandId == brandId && x.SquareStoreConfigs.Any(c => c.Active && c.LocationId == locationId), ct);
            if (!scoped) throw new InvalidOperationException("Sales recovery does not match the store's active Square location.");

            var lower = clock.Window(lastClosedTradingDate.AddDays(-lookbackDays)).StartUtc;
            var upper = clock.Window(lastClosedTradingDate).StartUtc;
            var acquired = await db.PipelineRunRecords.AsNoTracking().Where(x => x.BrandId == brandId &&
                x.StoreIntegrationId == storeIntegrationId && x.SquareLocationId == locationId && x.DataType == "SalesCsv" &&
                x.PeriodStartUtc >= lower && x.PeriodEndUtc <= upper &&
                (x.Status == "Generated" || x.Status == "RecoveryPreview" || x.Status == "Held" ||
                 x.Status == "SkippedNoData" || x.Status == "SkippedNoRows" || x.Status == "FileReceived" || x.Status == "Uploaded" ||
                 x.Status == "RecoveryPreviewFailed"))
                .Select(x => new { x.PeriodStartUtc, x.PeriodEndUtc, x.Status, x.WhenCreatedUTC }).ToListAsync(ct);
            var covered = acquired.Where(x => x.Status != "RecoveryPreviewFailed")
                .Select(x => (x.PeriodStartUtc, x.PeriodEndUtc)).ToHashSet();
            var retries = acquired.Where(x => x.Status == "RecoveryPreviewFailed")
                .GroupBy(x => (x.PeriodStartUtc, x.PeriodEndUtc)).ToDictionary(x => x.Key, x => x.Max(r => r.WhenCreatedUTC));
            var windows = Enumerable.Range(1, lookbackDays).Select(delta => lastClosedTradingDate.AddDays(-delta))
                .Select(date =>
                {
                    var window = clock.Window(date);
                    return new SquareSalesRecoveryWindow(date, window.StartUtc, window.EndUtc);
                })
                .Where(x => !covered.Contains((x.StartUtc, x.EndUtc)))
                .OrderBy(x => retries.GetValueOrDefault((x.StartUtc, x.EndUtc))).ThenBy(x => x.TradingDate);
            var candidates = new List<SquareSalesRecoveryWindow>();
            var ledger = new PosSalesSubmissionLedger(db);
            foreach (var window in windows)
            {
                if (candidates.Count == previewLimit) break;
                // A dispatch reservation or historical overlapping receipt always wins;
                // do not automatically regenerate it through the outage recovery path.
                var hold = await ledger.InspectPriorDispatchAsync(new PosSalesSubmission
                {
                    BrandId = brandId, StoreIntegrationId = storeIntegrationId, SquareLocationId = locationId, TradingDate = window.TradingDate,
                    PeriodStartUtc = window.StartUtc, PeriodEndUtc = window.EndUtc
                }, ct);
                if (hold == null) candidates.Add(window);
            }
            return candidates;
        }
    }
}
