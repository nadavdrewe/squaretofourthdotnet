using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;

namespace squareservice.pipeline.fourth.com.Services;

public static class NightlySalesReconciliation
{
    private const int StorageLimit = 30_000_000;

    public static async Task<bool> SaveMatchAsync(FourthPipelineContext db, SquareSalesNightlyPilot pilot,
        PosSalesSubmission candidate, string mappingHash, TimeOnly cutover, DateTimeOffset asOf,
        string brandName, int storeId, string storeName,
        SquarePosSalesPreviewResult preview, CancellationToken ct,
        IReadOnlyList<SquareRefundStockProof> firstStockProof = null)
    {
        // The same money and CSV can result from a different adjustment or return line.
        // Compare the canonical underlying evidence before writing the dispatch gate.
        if (!(firstStockProof ?? []).SequenceEqual(preview.StockProof)) return false;
        if (candidate.BrandId != pilot.BrandId || candidate.StoreIntegrationId != pilot.StoreIntegrationId ||
            !pilot.Includes(candidate.TradingDate) || candidate.SquareLocationId != pilot.SquareLocationId ||
            preview.LocationId != pilot.SquareLocationId || preview.Groups?.SiteCode != candidate.FourthSiteCode ||
            preview.Groups?.TradingDate != candidate.TradingDate || preview.Provisional ||
            preview.StartUtc != candidate.PeriodStartUtc || preview.EndUtc != candidate.PeriodEndUtc ||
            preview.EndUtc > asOf.UtcDateTime || preview.Rows != candidate.RowCount ||
            preview.Payload.Length >= StorageLimit || preview.Payload.LongLength != candidate.PayloadBytes)
            return false;

        var digest = Convert.ToHexString(SHA256.HashData(preview.Payload));
        var snapshot = JsonSerializer.Serialize(new
        {
            Environment = "Production", preview.Provisional, preview.TimeZone,
            Cutover = cutover.ToString("HH:mm", CultureInfo.InvariantCulture), PayloadSha256 = digest,
            preview.MappingSha256, preview.Holds, preview.Evidence, preview.InferredSkips
        });
        if (Encoding.UTF8.GetByteCount(snapshot) > StorageLimit ||
            !SquareDailySalesDispatchReview.IsMatchingApiSnapshot(snapshot, preview.Rows, mappingHash, candidate.PayloadSha256))
            return false;

        var record = new PipelineRunRecord
        {
            BrandId = candidate.BrandId, BrandName = brandName, StoreId = storeId, StoreName = storeName,
            StoreIntegrationId = candidate.StoreIntegrationId,
            SquareLocationId = preview.LocationId, FourthLocationCode = candidate.FourthSiteCode,
            PeriodStartUtc = preview.StartUtc, PeriodEndUtc = preview.EndUtc,
            TransactionDate = candidate.TradingDate.ToDateTime(TimeOnly.MinValue),
            DataType = SquareDailySalesDispatchReview.Kind, Status = "Preview", RowCount = preview.Rows,
            SourceSystem = "Square", TargetSystem = "Fourth", PayloadFormat = "csv",
            OutputFileName = candidate.FileName, Payload = Encoding.UTF8.GetString(preview.Payload),
            WhenCreatedUTC = asOf.UtcDateTime, WhenUpdatedUTC = asOf.UtcDateTime
        };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.PipelineRunRecords.Add(record);
        await db.SaveChangesAsync(ct);
        db.PipelineEventLogs.Add(new PipelineEventLog
        {
            PipelineRunRecordId = record.Id, BrandId = record.BrandId, BrandName = record.BrandName, StoreId = record.StoreId,
            StoreName = record.StoreName, StoreIntegrationId = record.StoreIntegrationId,
            SquareLocationId = record.SquareLocationId, FourthLocationCode = record.FourthLocationCode,
            PeriodStartUtc = record.PeriodStartUtc, PeriodEndUtc = record.PeriodEndUtc, TransactionDate = record.TransactionDate,
            SourceSystem = "Square", TargetSystem = "Fourth", DataType = record.DataType, Stage = "Reconciliation",
            EventType = SquareDailySalesDispatchReview.SnapshotEvent, Status = "Preview", DetailsJson = snapshot,
            WhenCreatedUTC = record.WhenCreatedUTC, WhenUpdatedUTC = record.WhenUpdatedUTC
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
