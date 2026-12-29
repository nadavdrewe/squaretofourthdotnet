using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using com.fourth.pipeline.pos.Model;
using CsvHelper;
using CsvHelper.Configuration;
using domain.pipeline.fourth.com.Enums;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Square;

namespace domain.pipeline.fourth.com.Services.Square
{
    public sealed record SquarePosSalesPreviewResult(byte[] Payload, PosGatewayGroupManifest Groups, int Rows,
        int TenderIssues, int DetailIssues, int RefundTenders, IReadOnlyList<string> Holds, string MappingSha256,
        SquareDailySalesEvidence Evidence, string LocationId, string TimeZone, DateTime StartUtc, DateTime EndUtc,
        bool Provisional, SquareDashboardBasis DashboardBasis = null)
    {
        public IReadOnlyList<SquareInferredSkip> InferredSkips { get; init; } = [];
        public IReadOnlyList<SquareRefundStockProof> StockProof { get; init; } = [];
    }

    public static class SquarePosSalesPreview
    {
        public static async Task<SquarePosSalesPreviewResult> BuildAsync(FourthPipelineContext db, int brandId,
            int storeId, string environment, DateOnly day, TimeOnly cutover, DateTimeOffset now, CancellationToken ct,
            Func<string, string, string, CancellationToken, Task<Location>> readLocation = null,
            Func<string, string, Location, SquareSalesTradingClock, DateTime, DateTime, CancellationToken,
                Task<SquareToFourthCSVGenerator>> gatherSales = null, bool allowOpenDay = false, bool captureDashboardBasis = false,
            bool includeDailyRefunds = false)
        {
            var mapping = await PosGatewayConnections.ReadMappingAsync(db, brandId, storeId, ct);
            if (mapping == null)
                throw new SquareWorkerProbeRejectedException("The selected store needs exactly one active Square mapping and one confirmed Fourth sales mapping.");

            var scope = await SquareWorkerOAuthProbe.ResolveAsync(db, new(brandId, storeId, environment, false), ct, readLocation);
            var destination = mapping.Destination;
            if (scope.Location.Id != destination.SquareLocationId)
                throw new SquareWorkerProbeRejectedException("The Square mapping changed before the store could be read.");
            var clock = new SquareSalesTradingClock(scope.Location.Timezone, cutover);
            var (startUtc, endUtc) = clock.Window(day);
            var provisional = endUtc > now.UtcDateTime;
            if (provisional && (!allowOpenDay || startUtc >= now.UtcDateTime))
                throw new SquareWorkerProbeRejectedException("Choose a fully closed store-local trading day.");
            if (provisional)
            {
                endUtc = now.UtcDateTime.AddTicks(-(now.UtcTicks % TimeSpan.TicksPerSecond));
                if (endUtc <= startUtc) throw new SquareWorkerProbeRejectedException("The selected trading day has just opened. Try again shortly.");
            }

            var generator = await (gatherSales ?? GatherAsync)(scope.Origin, scope.Token, scope.Location, clock, startUtc, endUtc, ct);
            var refunds = includeDailyRefunds ? await SquareDailyRefunds.PrepareAsync(db, brandId, storeId, scope.Token,
                scope.Origin, destination, clock, day, generator, ct) : null;
            var rows = generator.CreateSalesRows(destination).ToList();
            if (refunds != null) rows.AddRange(refunds.Rows);
            if (rows.Count == 0 && !allowOpenDay)
                throw new SquareWorkerProbeRejectedException("This day has no eligible Fourth sales rows.");
            using var memory = new MemoryStream();
            if (rows.Count == 0)
            {
                using var writer = new StreamWriter(memory, new UTF8Encoding(false), leaveOpen: true);
                using var csv = new CsvWriter(writer, CultureInfo.InvariantCulture);
                csv.WriteHeader<TransactionDatasetRow>();
                csv.NextRecord();
            }
            else WriteCsv(memory, rows);
            var bytes = memory.ToArray();
            using var reader = new StringReader(Encoding.UTF8.GetString(bytes));
            var groups = rows.Count == 0
                ? new PosGatewayGroupManifest(destination.SiteLocationCode, day, [destination.RevenueCentreCode], [], 0)
                : PosGatewayGroupManifest.Read(reader);
            var salesBytes = refunds?.SalesPrefix(bytes) ?? bytes;
            var tender = SquareSalesTenderReconciliation.CheckCsv(generator._squareLocationDatasets, salesBytes);
            var detail = SquareSalesDetailReconciliation.CheckCsv(generator._squareLocationDatasets, salesBytes);
            var evidence = SquareDailySalesAudit.Compare(generator._squareLocationDatasets, salesBytes, startUtc, endUtc, tender, detail);
            if (refunds != null) evidence = refunds.Include(evidence);
            var payloadHolds = rows.Count == 0 ? new[] { "NoCsvRows" } :
                SquarePosPayloadPolicy.Review(tender, detail, groups, bytes.LongLength, destination, day,
                    SquarePosCsvStructure.Check(bytes), SquareUkSalesCurrency.IsUkPoundPayload(generator._squareLocationDatasets));
            var holds = payloadHolds
                .Concat(evidence.RawIssueCount > 0 ? ["SquareSourceAnomalies"] : Array.Empty<string>())
                .Concat(evidence.CsvRefundIssueCount > 0 ? ["RefundIdentityOrTenderMismatch"] : Array.Empty<string>())
                .Concat(evidence.Measures.Any(x => x.Difference is decimal delta && delta != 0) ? ["DailyTotalsMismatch"] : Array.Empty<string>())
                .Concat(provisional ? ["TradingDayOpen"] : Array.Empty<string>()).ToArray();
            if (holds.Contains("PayloadScope"))
                throw new InvalidDataException("The generated CSV does not match the selected sales destination and day.");
            if ((await PosGatewayConnections.ReadMappingAsync(db, brandId, storeId, ct))?.Sha256 != mapping.Sha256)
                throw new SquareWorkerProbeRejectedException("The store mapping changed during preview; generate the report again.");
            return new(bytes, groups, rows.Count, tender.IssueCount, detail.IssueCount, tender.RefundTenders + (refunds?.Count ?? 0), holds, mapping.Sha256,
                evidence, scope.Location.Id, clock.Zone.Id, startUtc, endUtc, provisional,
                captureDashboardBasis && !provisional
                    ? SquareDashboardTransactions.Capture(generator._squareLocationDatasets, scope.Location.Name, startUtc, endUtc)
                    : null) { InferredSkips = refunds?.InferredSkips ?? [], StockProof = refunds?.StockProof ?? [] };
        }

        public static void WriteCsv(Stream output, IEnumerable<TransactionDatasetRow> rows)
        {
            using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
            using var csv = new CsvWriter(writer, new CsvConfiguration(CultureInfo.InvariantCulture) { ShouldQuote = _ => true });
            csv.WriteRecords(rows);
        }

        private static async Task<SquareToFourthCSVGenerator> GatherAsync(string origin, string token, Location location,
            SquareSalesTradingClock clock, DateTime start, DateTime end, CancellationToken ct)
        {
            var generator = new SquareToFourthCSVGenerator(token, origin);
            await generator.GatherDataForBrand(allowHistoricalFallback: true).WaitAsync(ct);
            var result = await generator.GatherDataForLocation(start, end, location, clock, keepEmptyForAudit: true, ct).WaitAsync(ct);
            if (result.DataGatherResult is not (DataGatherResult.Complete or DataGatherResult.OrderEmpty))
                throw new SquareWorkerProbeRejectedException("Square did not return an eligible sales dataset for the selected store/day.");
            return generator;
        }
    }
}
