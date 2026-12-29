using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace web.pipeline.fourth.com.Services;

// The portal has only the non-secret pilot settings. It never runs refund intake,
// advances a checkpoint, claims a submission or writes a nightly dispatch review.
public static class PortalSalesReconciliation
{
    public const string PreviewKind = "SquarePortalReconciliation";

    public static bool CombinedDay(IConfiguration config, int brandId, int storeId, string location,
        string environment, DateOnly day, SquareSalesTradingClock clock, DateTimeOffset now)
    {
        if (environment != "Production" || clock.Window(day).EndUtc > now.UtcDateTime) return false;
        var sales = config.GetSection("SquareToFourthSales");
        var pilot = sales.GetSection("NightlyPilot");
        if (pilot.GetValue<int?>("StoreIntegrationId") != storeId) return false;
        if (pilot.GetValue<int?>("BrandId") != brandId || string.IsNullOrWhiteSpace(location) ||
            pilot["SquareLocationId"] != location ||
            !DateOnly.TryParseExact(pilot["FirstTradingDate"], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var first) || first == DateOnly.MinValue)
            throw new SquareWorkerProbeRejectedException("HOLD: the store no longer matches the nightly pilot settings.");
        return day >= first && sales.GetValue<bool>($"RefundTracking:{storeId}:IncludeConfirmedInDailyFile");
    }

    public static async Task<SquarePosSalesPreviewResult> ReadCombinedAsync(FourthPipelineContext db,
        int brandId, int storeId, string location, DateOnly day, SquareSalesTradingClock clock,
        Func<CancellationToken, Task<SquarePosSalesPreviewResult>> read, CancellationToken ct)
    {
        var (start, end) = clock.Window(day);
        var checkpoint = db.SquareRefundCheckpoints.AsNoTracking().Where(c =>
            c.BrandId == brandId && c.StoreIntegrationId == storeId && c.SquareLocationId == location &&
            c.CompletedThroughUtc >= end);
        var revision = await checkpoint.Select(c => (Guid?)c.RevisionToken).SingleOrDefaultAsync(ct);
        if (revision == null)
            throw new SquareWorkerProbeRejectedException("HOLD: nightly refund checks have not finished for this trading day. Try again after the worker has run.");

        var first = await read(ct);
        if (first.LocationId != location || first.Groups.TradingDate != day || first.Provisional ||
            first.StartUtc != start || first.EndUtc != end)
            throw new SquareWorkerProbeRejectedException("HOLD: the Square location or trading window changed. Check the store mapping.");
        if (first.Holds.Count > 0 || first.Rows == 0) return first;

        // As in NightlySalesReconciliation, identical totals are insufficient:
        // the full CSV, mapping and underlying inventory movements must agree.
        var second = await read(ct);
        if (second.Provisional || second.LocationId != location || second.StartUtc != start || second.EndUtc != end ||
            second.Groups.TradingDate != day || second.Groups.SiteCode != first.Groups.SiteCode ||
            first.MappingSha256 != second.MappingSha256 || first.Rows != second.Rows ||
            !first.Payload.AsSpan().SequenceEqual(second.Payload) || !first.StockProof.SequenceEqual(second.StockProof))
            throw new SquareWorkerProbeRejectedException("HOLD: the two Square reads disagree on the file, mapping or stock movements. Run the check again.");

        var result = await RestoreDashboardRefundsAsync(db, storeId, second, ct);
        if (!await checkpoint.AnyAsync(c => c.RevisionToken == revision.Value, ct))
            throw new SquareWorkerProbeRejectedException("HOLD: the nightly refund evidence changed during this check. Run it again.");
        return result;
    }

    // SquareDailyRefunds.Match removes returns before the sales-only mapper runs.
    // Restore only the verified issue-day references for the optional Transactions
    // comparison, never the raw update-day refund list or the CSV itself.
    private static async Task<SquarePosSalesPreviewResult> RestoreDashboardRefundsAsync(
        FourthPipelineContext db, int storeId, SquarePosSalesPreviewResult result, CancellationToken ct)
    {
        if (result.RefundTenders == 0 || result.DashboardBasis == null) return result;
        var refunds = await db.SquareRefundObservations.AsNoTracking().Where(r =>
            r.StoreIntegrationId == storeId && r.SquareCreatedAtUtc >= result.StartUtc &&
            r.SquareCreatedAtUtc < result.EndUtc && r.Status == "COMPLETED" && !r.Conflict && r.Currency == "GBP")
            .OrderBy(r => r.RefundId)
            .Select(r => new SquareDashboardRefund(r.OrderId, r.PaymentId, r.MinorUnits)).ToListAsync(ct);
        if (refunds.Count != result.RefundTenders ||
            refunds.Any(r => string.IsNullOrWhiteSpace(r.OrderId) || string.IsNullOrWhiteSpace(r.PaymentId) || r.Pence <= 0) ||
            refunds.Select(r => r.OrderId).Distinct(StringComparer.Ordinal).Count() != refunds.Count ||
            refunds.Sum(r => r.Pence) / 100m != result.Evidence.Measures.Single(m => m.Key == "refunds").Square)
            throw new InvalidDataException("Refund details do not match the combined preview.");
        return result with { DashboardBasis = result.DashboardBasis with { Refunds = refunds } };
    }
}
