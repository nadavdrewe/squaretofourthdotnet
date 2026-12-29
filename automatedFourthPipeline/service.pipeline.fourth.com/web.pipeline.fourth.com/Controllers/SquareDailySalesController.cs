using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using shared.pipeline.fourth.com;
using Square;
using web.pipeline.fourth.com.Services;

namespace web.pipeline.fourth.com.Controllers
{
    [Authorize(Roles = "Administrator")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public sealed class SquareDailySalesController(FourthPipelineContext db, IConfiguration config) : Controller
    {
        internal const string Kind = SquareDailySalesDispatchReview.Kind;
        private const string SnapshotEvent = SquareDailySalesDispatchReview.SnapshotEvent;
        private const string ComparisonEvent = SquareDailySalesDispatchReview.ComparisonEvent;
        private const int MaxEvidenceBytes = 30_000_000;
        private const string DashboardEvent = SquareDailySalesDispatchReview.DashboardEvent;
        private const int MaxDashboardBytes = 12_000_000;

        [HttpGet]
        public Task<IActionResult> Index(CancellationToken ct) =>
            IndexView(new SquareDailySalesInput { TradingDay = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1), Environment = "Production" }, ct);

        [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("square-oauth")]
        [RequestSizeLimit(MaxDashboardBytes + 64_000)]
        [RequestFormLimits(MultipartBodyLengthLimit = MaxDashboardBytes)]
        public async Task<IActionResult> Preview(SquareDailySalesInput input, CancellationToken ct,
            IFormFile transactions = null, bool confirmScope = false)
        {
            if (!ModelState.IsValid) return await IndexView(input, ct);
            var store = await StoreChoices(input.StoreIntegrationId).SingleOrDefaultAsync(ct);
            if (store == null)
            {
                ModelState.AddModelError(string.Empty, "Choose an active sales store with Square and Fourth location mappings.");
                return await IndexView(input, ct);
            }
            var now = DateTimeOffset.UtcNow;
            var combined = false;
            try
            {
                var clock = SquareSalesTradingClock.ForSales("Europe/London",
                    config[$"SquareToFourthSales:StoreTradingDayCutovers:{store.Id}"], config["SquareToFourthSales:TradingDayCutover"]);
                var day = input.TradingDay.Value;
                combined = PortalSalesReconciliation.CombinedDay(config, store.BrandId, store.Id, store.LocationId,
                    input.Environment, day, clock, now);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(combined ? 2 : 1));
                Task<SquarePosSalesPreviewResult> Read(CancellationToken token) =>
                    SquarePosSalesPreview.BuildAsync(db, store.BrandId, store.Id, input.Environment,
                        day, clock.Cutover, now, token, allowOpenDay: true, captureDashboardBasis: true,
                        includeDailyRefunds: combined);
                var result = combined
                    ? await PortalSalesReconciliation.ReadCombinedAsync(db, store.BrandId, store.Id, store.LocationId,
                        day, clock, Read, timeout.Token)
                    : await Read(timeout.Token);
                if (result.Payload.Length >= MaxEvidenceBytes) throw new InvalidDataException("CSV exceeds the preview storage limit.");
                var digest = Convert.ToHexString(SHA256.HashData(result.Payload));
                var snapshot = new SquareDailySnapshot(input.Environment, result.TimeZone, clock.Cutover.ToString("HH:mm", CultureInfo.InvariantCulture),
                    result.Provisional, digest, result.MappingSha256, result.Holds, result.Evidence, result.DashboardBasis,
                    combined, result.InferredSkips);
                var snapshotJson = JsonSerializer.Serialize(snapshot);
                if (combined && result.Rows > 0 && result.Holds.Count == 0 &&
                    !SquareDailySalesDispatchReview.IsMatchingApiSnapshot(snapshotJson, result.Rows, result.MappingSha256, digest))
                    throw new SquareWorkerProbeRejectedException("HOLD: the preview did not pass all nightly reconciliation checks.");
                if (Encoding.UTF8.GetByteCount(snapshotJson) > MaxEvidenceBytes)
                    throw new InvalidDataException("Reconciliation evidence exceeds the preview storage limit.");
                var record = new PipelineRunRecord
                {
                    BrandId = store.BrandId, BrandName = store.BrandName, StoreId = store.StoreId, StoreName = store.Name, StoreIntegrationId = store.Id,
                    SquareLocationId = result.LocationId, FourthLocationCode = result.Groups.SiteCode, SourceSystem = "Square", TargetSystem = "Fourth",
                    DataType = combined ? PortalSalesReconciliation.PreviewKind : Kind,
                    Status = result.Holds.Count == 0 ? "Preview" : "HeldPreview", RowCount = result.Rows,
                    PeriodStartUtc = result.StartUtc, PeriodEndUtc = result.EndUtc, TransactionDate = input.TradingDay.Value.ToDateTime(TimeOnly.MinValue),
                    PayloadFormat = "csv", Payload = Encoding.UTF8.GetString(result.Payload),
                    OutputFileName = $"fourth-reconciliation-{store.Id}-{input.TradingDay.Value:yyyy-MM-dd}.csv",
                    WhenCreatedUTC = now.UtcDateTime, WhenUpdatedUTC = now.UtcDateTime
                };
                var report = transactions == null ? null : await CheckDashboard(snapshot, record, transactions, confirmScope, ct);
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                db.PipelineRunRecords.Add(record);
                await db.SaveChangesAsync(ct);
                db.PipelineEventLogs.Add(Event(record, SnapshotEvent, record.Status, snapshotJson));
                if (report != null) SaveDashboard(record, report);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return RedirectToAction(nameof(Details), new { id = record.Id });
            }
            catch (SquareWorkerProbeRejectedException ex) { ModelState.AddModelError(string.Empty, ex.Message); }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or SquareException or HttpRequestException
                or TimeZoneNotFoundException or InvalidTimeZoneException or CsvHelper.CsvHelperException ||
                ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                ModelState.AddModelError(string.Empty, combined
                    ? "HOLD: Square sales, refunds and inventory could not be verified together. Check the refund review and Square connection. No partial CSV was saved or sent."
                    : "Could not assemble this Square/CSV preview. Check the Square grant, mapping, date and configured cutover. Nothing was sent.");
            }
            return await IndexView(input, ct);
        }

        [HttpGet]
        public async Task<IActionResult> Details(int id, CancellationToken ct)
        {
            var record = await Runs().Where(x => x.Id == id).Select(x => new SquareDailyRunSummary(x.Id, x.BrandName,
                x.StoreName, x.SquareLocationId, x.TransactionDate, x.PeriodStartUtc, x.PeriodEndUtc, x.Status,
                x.WhenCreatedUTC, x.RowCount)).SingleOrDefaultAsync(ct);
            if (record == null) return NotFound();
            var snapshot = await ReadSnapshot(id, ct);
            if (snapshot == null || !DigestMatches(await Runs().Where(x => x.Id == id).Select(x => x.Payload).SingleOrDefaultAsync(ct), snapshot))
                return Conflict("The saved CSV does not match its evidence. Generate a new preview.");
            return View(await ReadDetails(record, snapshot, ct));
        }

        private async Task<SquareDailyRunDetails> ReadDetails(SquareDailyRunSummary record, SquareDailySnapshot snapshot, CancellationToken ct)
        {
            var events = ReviewEvents(record.Id);
            var entries = await events.Where(x => x.EventType == ComparisonEvent)
                .OrderByDescending(x => x.Id).Take(10).Select(x => x.DetailsJson).ToListAsync(ct);
            var latestDashboard = Read<SquareDailyDashboardResult>(await events.Where(x => x.EventType == DashboardEvent)
                .OrderByDescending(x => x.Id).Select(x => x.DetailsJson).FirstOrDefaultAsync(ct));
            return new SquareDailyRunDetails(record, snapshot, entries.Select(x => Read<SquareDailyIndependentResult>(x))
                .Where(x => x != null && x.PayloadSha256 == snapshot.PayloadSha256).ToArray(),
                latestDashboard?.PayloadSha256 == snapshot.PayloadSha256 ? latestDashboard : null);
        }

        [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("square-oauth")]
        [RequestSizeLimit(MaxDashboardBytes + 64_000)]
        [RequestFormLimits(MultipartBodyLengthLimit = MaxDashboardBytes)]
        public async Task<IActionResult> VerifyDashboard(int id, IFormFile transactions, bool confirmScope, CancellationToken ct)
        {
            var record = await Runs().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (record == null) return NotFound();
            var snapshot = await ReadSnapshot(id, ct);
            if (snapshot == null || !DigestMatches(record.Payload, snapshot)) return Conflict("The saved CSV does not match its evidence.");
            var comparison = await CheckDashboard(snapshot, record, transactions, confirmScope, ct);
            SaveDashboard(record, comparison);
            await db.SaveChangesAsync(ct);
            return RedirectToAction(nameof(Details), new { id });
        }

        private void SaveDashboard(PipelineRunRecord run, SquareDailyDashboardResult report) =>
            db.PipelineEventLogs.Add(Event(run, DashboardEvent, report.Failure != null ? "Failed" :
                report.Passed ? "Matched" : "Mismatch", JsonSerializer.Serialize(report)));

        private async Task<SquareDailyDashboardResult> CheckDashboard(SquareDailySnapshot snapshot, PipelineRunRecord record,
            IFormFile transactions, bool confirmScope, CancellationToken ct)
        {
            var actor = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.Identity?.Name;
            SquareDailyDashboardResult Failed(string reason) =>
                new(actor, DateTime.UtcNow, snapshot.PayloadSha256, null, null, Failure: reason);
            if (string.IsNullOrWhiteSpace(actor)) return Failed("Sign in again before checking the export.");
            if (snapshot.Provisional || snapshot.DashboardBasis == null)
                return Failed("Generate a closed-day preview with comparable Square API evidence.");
            if (!confirmScope || transactions == null || transactions.Length is <= 0 or > MaxDashboardBytes)
                return Failed("Confirm the scope and select a Square Transactions CSV up to 12 MB.");
            try
            {
                using var input = transactions.OpenReadStream();
                using var buffer = new MemoryStream();
                await input.CopyToAsync(buffer, ct);
                var bytes = buffer.ToArray();
                var result = SquareDashboardTransactions.Compare(new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'),
                    snapshot.DashboardBasis, snapshot.TimeZone, record.PeriodStartUtc, record.PeriodEndUtc);
                return new SquareDailyDashboardResult(actor, DateTime.UtcNow, snapshot.PayloadSha256,
                    Convert.ToHexString(SHA256.HashData(bytes)), result,
                    snapshot.Evidence.UnexplainedNet(result.CollectedBeforeRefunds - result.Refunded));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or DecoderFallbackException or CsvHelper.CsvHelperException
                or TimeZoneNotFoundException or InvalidTimeZoneException or OverflowException)
            {
                // Persist a safe reason, not the uploaded report or raw input.
                return Failed(ex is InvalidDataException ? ex.Message : "Could not read this Square Transactions export. Check the file and filters.");
            }
        }

        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> CompareReport(int id, SquareDailyIndependentInput input, CancellationToken ct)
        {
            var record = await Runs().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (record == null) return NotFound();
            var snapshot = await ReadSnapshot(id, ct);
            if (snapshot == null || !DigestMatches(record.Payload, snapshot)) return Conflict("The saved CSV does not match its evidence.");
            if (snapshot.Provisional) return Conflict("Wait for the trading day to close and generate a new preview.");
            if (!ModelState.IsValid || input.ConfirmMatchingWindow != true || string.IsNullOrWhiteSpace(input.Reference) ||
                input.Checks is not >= 0 || input.Tenders is not >= 0 || input.Refunds is not >= 0 ||
                input.Captured is not >= 0 || input.Captured.Value != decimal.Round(input.Captured.Value, 2) ||
                input.Tenders.Value != decimal.Round(input.Tenders.Value, 2) || input.Refunds.Value != decimal.Round(input.Refunds.Value, 2))
                return BadRequest("Provide a reference, confirm the exact location and window, and enter non-negative GBP totals to the penny.");
            var actor = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.Identity?.Name;
            if (string.IsNullOrWhiteSpace(actor)) return Forbid();
            var checks = new[] { ("checks", (decimal)input.Checks.Value), ("tenders", input.Tenders.Value), ("refunds", input.Refunds.Value),
                ("captured", input.Captured.Value) };
            var amounts = checks.Select(pair =>
            {
                var metric = snapshot.Evidence.Measures.Single(x => x.Key == pair.Item1);
                if (metric.Key == "checks" && snapshot.Evidence.Measures.Any(m => m.Key == "refund-vat"))
                    return new SquareDailyIndependentMeasure("Completed sale checks", false, pair.Item2,
                        metric.Square - snapshot.Evidence.Measures.Single(m => m.Key == "refund-count").Square, metric.Key);
                return new SquareDailyIndependentMeasure(metric.Label, metric.Money, pair.Item2, metric.Square, metric.Key);
            }).ToArray();
            var outcome = new SquareDailyIndependentResult(input.Reference.Trim(), actor, DateTime.UtcNow, snapshot.PayloadSha256,
                amounts, amounts.All(x => x.SquareReport == x.Pulled));
            db.PipelineEventLogs.Add(Event(record, ComparisonEvent, outcome.Matches ? "Matched" : "Mismatch", JsonSerializer.Serialize(outcome)));
            await db.SaveChangesAsync(ct);
            return RedirectToAction(nameof(Details), new { id });
        }

        [HttpGet]
        public async Task<IActionResult> Download(int id, CancellationToken ct)
        {
            var record = await Runs().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (record == null) return NotFound();
            var snapshot = await ReadSnapshot(id, ct);
            if (snapshot == null || !DigestMatches(record.Payload, snapshot)) return Conflict("The saved CSV does not match its evidence.");
            var details = await ReadDetails(new SquareDailyRunSummary(record.Id, record.BrandName, record.StoreName,
                record.SquareLocationId, record.TransactionDate, record.PeriodStartUtc, record.PeriodEndUtc,
                record.Status, record.WhenCreatedUTC, record.RowCount), snapshot, ct);
            var filename = record.OutputFileName ?? $"fourth-reconciliation-{record.Id}.csv";
            if (details.HoldDownload) filename = Path.GetFileNameWithoutExtension(filename) + "-HOLD.csv";
            return File(Encoding.UTF8.GetBytes(record.Payload), "text/csv", filename);
        }

        private static bool DigestMatches(string csv, SquareDailySnapshot snapshot) => csv != null &&
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(csv))) == snapshot.PayloadSha256;

        private IQueryable<PipelineRunRecord> Runs() => db.PipelineRunRecords.AsNoTracking()
            .Where(x => x.DataType == Kind || x.DataType == PortalSalesReconciliation.PreviewKind);
        private IQueryable<PipelineEventLog> ReviewEvents(int id) => db.PipelineEventLogs.AsNoTracking()
            .Where(x => x.PipelineRunRecordId == id && (x.DataType == Kind || x.DataType == PortalSalesReconciliation.PreviewKind));
        private async Task<SquareDailySnapshot> ReadSnapshot(int id, CancellationToken ct) =>
            Read<SquareDailySnapshot>(await ReviewEvents(id).Where(x => x.EventType == SnapshotEvent)
                .Select(x => x.DetailsJson).SingleOrDefaultAsync(ct));
        private static T Read<T>(string json) where T : class => string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<T>(json);
        private static PipelineEventLog Event(PipelineRunRecord record, string name, string status, string json) => new()
        {
            PipelineRunRecordId = record.Id, BrandId = record.BrandId, StoreId = record.StoreId, StoreIntegrationId = record.StoreIntegrationId,
            SquareLocationId = record.SquareLocationId, TransactionDate = record.TransactionDate, PeriodStartUtc = record.PeriodStartUtc,
            PeriodEndUtc = record.PeriodEndUtc, SourceSystem = "Square", TargetSystem = "Fourth", DataType = record.DataType, Stage = "Reconciliation",
            EventType = name, Status = status, DetailsJson = json, WhenCreatedUTC = DateTime.UtcNow, WhenUpdatedUTC = DateTime.UtcNow
        };

        private IQueryable<SquareDailyStoreChoice> StoreChoices(int? integrationId = null) =>
            db.StoreIntegrations.AsNoTracking().Where(x => x.Active && x.IntegrationType == IntegrationTypes.SquareToFourthPosSales &&
                (!integrationId.HasValue || x.Id == integrationId.Value) &&
                x.Store.Active && x.Store.Brand.Active && x.SquareStoreConfigs.Count(c => c.Active) == 1 &&
                x.FourthSalesApiStoreConfigs.Count(c => c.Active) == 1 && x.FourthSalesApiStoreConfigs.Any(c => c.Active && c.MappingsConfirmed))
            .Select(x => new SquareDailyStoreChoice(x.Id, x.StoreId, x.Store.BrandId, x.Store.Brand.Name, x.Store.Name,
                x.SquareStoreConfigs.Where(c => c.Active).Select(c => c.LocationId).First()));

        private async Task<IActionResult> IndexView(SquareDailySalesInput input, CancellationToken ct)
        {
            var choices = (await StoreChoices().ToListAsync(ct)).OrderBy(x => x.BrandName).ThenBy(x => x.Name)
                .Select(x => new { x.Id, Text = x.BrandName + " / " + x.Name }).ToArray();
            ViewData["Stores"] = new SelectList(choices, "Id", "Text", input.StoreIntegrationId);
            var recent = await Runs().OrderByDescending(x => x.Id).Take(75).Select(x => new SquareDailyRunSummary(x.Id, x.BrandName,
                x.StoreName, x.SquareLocationId, x.TransactionDate, x.PeriodStartUtc, x.PeriodEndUtc, x.Status,
                x.WhenCreatedUTC, x.RowCount)).ToListAsync(ct);
            return View(nameof(Index), new SquareDailySalesPage(input, recent, choices.Length));
        }
    }

    public sealed class SquareDailySalesInput
    {
        [Range(1, int.MaxValue)] public int StoreIntegrationId { get; set; }
        [Required] public DateOnly? TradingDay { get; set; }
        [Required, RegularExpression("Production|Sandbox")] public string Environment { get; set; }
    }
    public sealed class SquareDailyIndependentInput
    {
        [Required, StringLength(240)] public string Reference { get; set; }
        [Required, Range(0, 100000000)] public int? Checks { get; set; }
        [Required, Range(typeof(decimal), "0", "1000000000")] public decimal? Tenders { get; set; }
        [Required, Range(typeof(decimal), "0", "1000000000")] public decimal? Refunds { get; set; }
        [Required, Range(typeof(decimal), "0", "1000000000")] public decimal? Captured { get; set; }
        public bool ConfirmMatchingWindow { get; set; }
    }
    public sealed record SquareDailyStoreChoice(int Id, int StoreId, int BrandId, string BrandName, string Name, string LocationId);
    public sealed record SquareDailyRunSummary(int Id, string Brand, string Store, string Location, DateTime Day,
        DateTime StartUtc, DateTime EndUtc, string Status, DateTime CreatedAtUtc, int Rows);
    public sealed record SquareDailySnapshot(string Environment, string TimeZone, string Cutover, bool Provisional, string PayloadSha256,
        string MappingSha256, IReadOnlyList<string> Holds, SquareDailySalesEvidence Evidence, SquareDashboardBasis DashboardBasis = null,
        bool IncludesDailyRefunds = false, IReadOnlyList<SquareInferredSkip> InferredSkips = null);
    public sealed record SquareDailyIndependentMeasure(string Label, bool Money, decimal SquareReport, decimal Pulled, string Key = null);
    public sealed record SquareDailyIndependentResult(string Reference, string Operator, DateTime AtUtc, string PayloadSha256,
        IReadOnlyList<SquareDailyIndependentMeasure> Measures, bool Matches);
    public sealed record SquareDailySalesPage(SquareDailySalesInput Input, IReadOnlyList<SquareDailyRunSummary> Recent, int Stores);
    public sealed record SquareDailyDashboardResult(string Operator, DateTime AtUtc, string PayloadSha256,
        string ReportSha256, SquareDashboardComparison Comparison, decimal? UnexplainedNet = null, string Failure = null)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public bool Passed => Failure == null && Comparison is { Matched: true, MismatchCount: 0 } && UnexplainedNet == 0;
    }
    public sealed record SquareDailyRunDetails(SquareDailyRunSummary Run, SquareDailySnapshot Snapshot,
        IReadOnlyList<SquareDailyIndependentResult> Comparisons, SquareDailyDashboardResult Dashboard = null)
    {
        public SquareDailyCsvStatus CsvStatus => Snapshot.Evidence.CsvStatus(Snapshot.Provisional, Run.Rows, Snapshot.Holds);
        public bool IndependentMismatch => (Dashboard != null && !Dashboard.Passed) || Comparisons.FirstOrDefault()?.Matches == false;
        public bool HoldDownload => CsvStatus != SquareDailyCsvStatus.Reconciled || IndependentMismatch;
    }
}
