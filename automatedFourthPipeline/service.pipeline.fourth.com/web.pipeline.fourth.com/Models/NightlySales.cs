using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;

namespace web.pipeline.fourth.com.Models;

public sealed record SalesChoice(int Id, string Name);
public sealed record NightRun(int Id, int Integration, int Store, DateTime Day, string Status, int Rows, DateTime At);
public sealed record NightReceipt(int Id, int Store, DateOnly Day, string Status, int Rows, DateTime Claimed, DateTime? Outcome,
    string Name, string Site, int? Http, PosSalesReviewDecision? Review);
public sealed record SalesNight(SalesChoice Store, DateOnly Day, NightReceipt[] Receipts, NightRun[] Runs)
{
    public bool CheckedEmpty => Receipts.Length == 0 && Runs.FirstOrDefault()?.Status == "SkippedNoData";
    public SalesBreakdown Figures { get; } = new();
    public bool CanShowFigures => CheckedEmpty || (Figures.Files > 0 && Figures.Missing == 0);
    public bool OrdersWithoutPayments => CanShowFigures && Figures.Orders > 0 && Figures.Payments == 0;
    public string HistoryStatus => Figures.Missing > 0 || Tone == "attention" ? "attention" :
        Tone is "accepted" or "received" ? "received" : CheckedEmpty ? "empty" :
        Runs.Length == 0 ? "missing" : "other";
    public string Summary => Receipts.Length > 1 ? $"{Receipts.Length} dispatch records" + (Tone == "attention" ? " · review needed" : "") :
        Receipts.Length == 1 ? NightLabels.Receipt(Receipts[0]) : Runs.Length == 0 ? "No run recorded" : NightLabels.Run(Runs[0].Status);
    public DateTime? At => Receipts.Select(x => (DateTime?)(x.Outcome ?? x.Claimed)).Concat(Runs.Select(x => (DateTime?)x.At)).Max();
    public string Tone => Receipts.Length > 0 ?
        (Receipts.Any(r => NightLabels.Tone(r) == "attention") ? "attention" :
            Receipts.All(r => NightLabels.Tone(r) == "accepted") ? "accepted" : "received") :
        Runs.FirstOrDefault()?.Status is "Held" or "Failed" or "RecoveryPreviewFailed" or "UnknownOutcome" ? "attention" : "";
}
public sealed record NightlyOverview(SalesChoice[] Brands, SalesChoice Brand, SalesChoice[] Stores, int? StoreId,
    DateOnly End, int Page, int StorePages, SalesNight[] Nights, DateOnly Start, SalesBreakdown Breakdown)
{
    // Aggregate the same verified nights as the cards, before store pagination.
    public SalesPoint[] ByDay => Nights.GroupBy(n => n.Day).OrderBy(g => g.Key)
        .Select(g => SalesPoint.Create(g.Key.ToString("dd MMM", CultureInfo.InvariantCulture), g)).ToArray();
    public SalesPoint[] ByStore => Nights.GroupBy(n => n.Store.Id)
        .Select(g => SalesPoint.Create(g.First().Store.Name, g)).ToArray();

    public IEnumerable<NightHighlight> Highlights()
    {
        // Keep incomplete file evidence out of rankings, just as for the main totals.
        if (Breakdown.Missing > 0) yield break;
        var verified = Nights.Where(n => n.CanShowFigures && !n.CheckedEmpty)
            .OrderByDescending(n => n.Day).ThenBy(n => n.Store.Id).ToArray();
        if (verified.MaxBy(n => n.Figures.Orders) is { Figures.Orders: > 0 } busiest)
            yield return new("Most orders", OrderCount(busiest), busiest);
        if (verified.MaxBy(n => n.Figures.Discounts) is { Figures.Discounts: > 0 } discounts)
            yield return new("Largest discounts", NightLabels.Money(discounts.Figures.Discounts), discounts);
        if (verified.MaxBy(n => n.Figures.Returned) is { Figures.Returned: > 0 } refunds)
            yield return new("Most refunded", NightLabels.Money(refunds.Figures.Returned), refunds);
        if (verified.FirstOrDefault(n => n.OrdersWithoutPayments) is {} free)
            yield return new("Latest orders without payment", OrderCount(free), free);

        static string OrderCount(SalesNight n) => n.Figures.Orders == 1 ? "1 order" : $"{n.Figures.Orders:N0} orders";
    }

    public IEnumerable<SalesNight> VisibleNights
    {
        get
        {
            if (StorePages == 1) return Nights;
            var ids = Stores.Skip((Page - 1) * 10).Take(10).Select(s => s.Id).ToHashSet();
            return Nights.Where(n => ids.Contains(n.Store.Id));
        }
    }
}
public sealed record NightHighlight(string Label, string Value, SalesNight Night);
public sealed record SalesPoint(string Label, DateOnly Day, int StoreId, int Known, int Nights,
    int Attention, int Empty, SalesBreakdown Values)
{
    public static SalesPoint Create(string label, IEnumerable<SalesNight> group)
    {
        var nights = group.ToArray();
        var known = nights.Where(n => n.CanShowFigures).ToArray();
        SalesBreakdown values = null;
        if (known.Length > 0 && !nights.Any(n => n.Figures.Missing > 0))
        {
            values = new();
            foreach (var night in known.Where(n => !n.CheckedEmpty)) values.Add(night.Figures);
        }
        return new(label,nights[0].Day,nights[0].Store.Id,known.Length,nights.Length,
            nights.Count(n => n.HistoryStatus == "attention"),nights.Count(n => n.CheckedEmpty),values);
    }
}
// Navigation context only. Never select a tenant or store from a return URL.
public sealed class SalesHistoryFilter
{
    public DateOnly? From { get; set; }
    public DateOnly? Until { get; set; }
    public int StorePage { get; set; } = 1;
    public bool AllStores { get; set; }
    public Dictionary<string,string> Routes => new()
    {
        ["from"] = From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["until"] = Until?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["storePage"] = StorePage.ToString(CultureInfo.InvariantCulture),
        ["allStores"] = AllStores ? "true" : "false"
    };
}
public sealed record NightlyDay(SalesChoice Brand, SalesNight Night, SalesBreakdown Breakdown, SalesHistoryFilter History);
public sealed record NightlyFile(SalesChoice Brand, SalesChoice Store, NightReceipt Receipt, string Hash,
    DateTime StartUtc, DateTime EndUtc, CheckedFile File, string Check, string Search, int CheckPage, SalesHistoryFilter History,
    SalesBreakdown SavedTotals);

public static class NightLabels
{
    private static readonly TimeZoneInfo Uk = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
    public static DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Uk));
    public static string Time(DateTime at)
    {
        if (at == default) return "Not recorded";
        var uk = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)), Uk);
        return uk.ToString("dd MMM yyyy HH:mm:ss", CultureInfo.InvariantCulture) + (uk.Offset == TimeSpan.Zero ? " GMT" : " BST");
    }
    public static string Money(decimal value) => value.ToString("C2", CultureInfo.GetCultureInfo("en-GB"));
    public static string Tone(NightReceipt r) => r.Review switch
    {
        PosSalesReviewDecision.ImportConfirmed => "accepted",
        PosSalesReviewDecision.NotImportedConfirmed or PosSalesReviewDecision.CorrectionRequired => "attention",
        _ => r.Status == "FileReceived" ? "received" : "attention"
    };
    public static string Receipt(NightReceipt r) => r.Review switch
    {
        PosSalesReviewDecision.ImportConfirmed => "Import confirmed",
        PosSalesReviewDecision.NotImportedConfirmed => "Confirmed not imported",
        PosSalesReviewDecision.CorrectionRequired => "Correction required",
        _ => r.Status switch { "FileReceived" => "File received by Fourth", "Rejected" => "Rejected by Fourth",
            "HeldBeforeSend" => "Held before send", "UnknownOutcome" => "Delivery outcome unknown",
            "DispatchClaimed" => "Dispatch claimed · no result", "AuthenticationFailed" => "Gateway sign-in failed", _ => "Unrecognised delivery status" }
    };
    public static string Run(string s) => s switch
    {
        "SkippedNoData" => "No sales found", "SkippedNoRows" => "No file rows generated",
        "Generated" or "RecoveryPreview" or "Preview" => "Preview only",
        "FileReceived" or "Uploaded" => "Historical receipt · no ledger record",
        "UnknownOutcome" => "Delivery outcome unknown", "Held" => "Held for review", _ => s
    };
}
