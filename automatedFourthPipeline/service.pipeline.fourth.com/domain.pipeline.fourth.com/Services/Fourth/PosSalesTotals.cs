using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using Microsoft.EntityFrameworkCore;

namespace domain.pipeline.fourth.com.Services.Fourth;

public static class PosSalesTotals
{
    public static IQueryable<string> Candidates(FourthPipelineContext db, PosSalesSubmission r, int store)
    {
        // Includes one-off submissions sourced from reviewed reconciliation snapshots. Never trust filename or newest preview.
        return db.PipelineRunRecords.AsNoTracking().Where(x => x.BrandId == r.BrandId && x.StoreIntegrationId == r.StoreIntegrationId &&
            (x.StoreId == null || x.StoreId == store) && x.SquareLocationId == r.SquareLocationId && x.FourthLocationCode == r.FourthSiteCode &&
            x.SourceSystem == "Square" && x.TargetSystem == "Fourth" && (x.DataType == PosSalesSubmissionLedger.ArchiveKind ||
                x.DataType == "SalesCsv" || x.DataType == SquareDailySalesDispatchReview.Kind) &&
            x.PeriodStartUtc == r.PeriodStartUtc && x.PeriodEndUtc == r.PeriodEndUtc && x.PayloadFormat == "csv" &&
            x.RowCount == r.RowCount && x.Payload != null && x.Payload.Length <= r.PayloadBytes)
            .OrderByDescending(x => x.DataType == PosSalesSubmissionLedger.ArchiveKind)
            .ThenByDescending(x => x.DataType == "SalesCsv" && x.Status == "FileReceived").ThenByDescending(x => x.Id).Select(x => x.Payload);
    }

    public static PosSalesSubmissionTotal Capture(PosSalesSubmission receipt, int store, string csv)
    {
        var file = NightlyPayloadReader.Read(csv,receipt,null,null,1,1)
            ?? throw new InvalidDataException("Cannot verify dispatch totals against the submission.");
        var b = file.Breakdown;
        var row = new PosSalesSubmissionTotal {
            SubmissionId=receipt.Id, BrandId=receipt.BrandId, StoreIntegrationId=receipt.StoreIntegrationId,
            StoreId=store, TradingDate=receipt.TradingDate, CapturedUtc=DateTime.UtcNow,
            PayloadSha256=receipt.PayloadSha256, FourthSiteCode=receipt.FourthSiteCode, SquareLocationId=receipt.SquareLocationId,
            Checks=file.Checks, Orders=b.Orders, Payments=b.Payments, Refunds=b.Refunds, Items=b.Items,
            ItemPaid=b.ItemPaid, ItemTax=b.ItemTax, Discounts=b.Discounts, VoidTax=b.VoidTax,
            Tips=b.Tips, Charges=b.Charges, Collected=b.Collected, Returned=b.Returned,
            PaymentMethodsJson=JsonSerializer.Serialize(b.Methods)
        };
        if (Restore(row,receipt,store) == null)
            throw new InvalidDataException("Dispatch totals cannot be stored exactly.");
        return row;
    }

    public static SalesBreakdown Restore(PosSalesSubmissionTotal row, PosSalesSubmission receipt, int store)
    {
        if (row == null || row.SubmissionId != receipt.Id || row.BrandId != receipt.BrandId ||
            row.StoreIntegrationId != receipt.StoreIntegrationId || row.StoreId != store ||
            row.TradingDate != receipt.TradingDate || row.FourthSiteCode != receipt.FourthSiteCode ||
            row.SquareLocationId != receipt.SquareLocationId || row.PayloadSha256 != receipt.PayloadSha256 ||
            row.Checks <= 0 || row.Orders < 0 || row.Orders > row.Checks || row.Payments < 0 || row.Refunds < 0 ||
            row.Collected < 0 || row.Returned < 0 || decimal.Round(row.Items,9) != row.Items ||
            string.IsNullOrWhiteSpace(row.PaymentMethodsJson)) return null;
        try
        {
            var methods = JsonSerializer.Deserialize<Dictionary<string,decimal>>(row.PaymentMethodsJson);
            if (methods == null || methods.Values.Sum() != row.Collected - row.Returned) return null;
            decimal[] values = [row.ItemPaid,row.ItemTax,row.Discounts,row.VoidTax,row.Tips,row.Charges,row.Collected,row.Returned];
            if (values.Concat(methods.Values).Any(x => decimal.Round(x,2) != x || Math.Abs(x) >= 100000000000000000m)) return null;
            var b = new SalesBreakdown {
                Files=1, Orders=row.Orders, Payments=row.Payments, Refunds=row.Refunds, Items=row.Items,
                ItemPaid=row.ItemPaid, ItemTax=row.ItemTax, Discounts=row.Discounts, VoidTax=row.VoidTax,
                Tips=row.Tips, Charges=row.Charges, Collected=row.Collected, Returned=row.Returned
            };
            foreach (var pair in methods) b.Methods.Add(pair.Key,pair.Value);
            return b;
        }
        catch (Exception ex) when (ex is JsonException or OverflowException) { return null; }
    }
}
