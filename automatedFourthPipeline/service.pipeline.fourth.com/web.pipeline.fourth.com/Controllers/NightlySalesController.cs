using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;
using domain.pipeline.fourth.com.Services.Square;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using web.pipeline.fourth.com.Models;
using web.pipeline.fourth.com.Services;

namespace web.pipeline.fourth.com.Controllers;

[Authorize(AuthenticationSchemes = DashboardSquareAccess.PolicyScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class NightlySalesController(FourthPipelineContext db, DashboardSquareAccess access) : Controller
{
    private async Task<IQueryable<Brand>> Brands(CancellationToken ct)
    {
        var brands = db.Brands.AsNoTracking();
        if (User.Identity?.AuthenticationType == "Cookies" && User.IsInRole("Administrator")) return brands;
        if (User.Identity?.AuthenticationType != DashboardSquareAccess.Scheme || User.FindFirstValue("viewer:app") != access.AppId ||
            !await access.ConfiguredAsync(ct) ||
            !int.TryParse(User.FindFirstValue(DashboardSquareAccess.BrandClaim), NumberStyles.None, CultureInfo.InvariantCulture, out var brand) ||
            await access.BrandAsync(User.FindFirstValue(DashboardSquareAccess.MerchantClaim), ct) != brand)
            return brands.Where(x => false);
        return brands.Where(x => x.Id == brand && x.Active);
    }

    [HttpGet]
    public async Task<IActionResult> Index(int? brandId, int? storeId, DateOnly? until, CancellationToken ct, int page = 1, DateOnly? from = null)
    {
        if (!ModelState.IsValid || !ValidPage(page)) return BadRequest();
        var end = until ?? NightLabels.Today.AddDays(-1);
        if (end.Year < 2000 || end > NightLabels.Today) return BadRequest("Choose an end date from 2000 to today.");
        var start = from ?? DateOnly.FromDayNumber(Math.Max(new DateOnly(2000,1,1).DayNumber,end.DayNumber-6));
        if (start.Year < 2000 || start > end || end.DayNumber-start.DayNumber >= 31)
            return BadRequest("Choose one to 31 trading days in date order.");
        var brands = await (await Brands(ct)).OrderBy(x => x.Name).ThenBy(x => x.Id).Select(x => new SalesChoice(x.Id,x.Name)).ToArrayAsync(ct);
        var brand = brandId == null ? brands.FirstOrDefault() : brands.FirstOrDefault(x => x.Id == brandId);
        if (brand == null) return NotFound();
        var stores = await db.Stores.AsNoTracking().Where(x => x.BrandId == brand.Id).OrderBy(x => x.Name).ThenBy(x => x.Id)
            .Select(x => new SalesChoice(x.Id,x.Name)).ToArrayAsync(ct);
        if (storeId != null && !stores.Any(x => x.Id == storeId)) return NotFound();
        var selected = stores.Where(x => storeId == null || x.Id == storeId).ToArray();
        var pages = Math.Max(1, (selected.Length + 9) / 10);
        if (page > pages) return NotFound();
        var ids = selected.Select(x => x.Id).ToArray();
        var nights = await History(brand.Id, selected, ids, start, end, ct);
        return View(new NightlyOverview(brands,brand,stores,storeId,end,page,pages,nights,start,await Totals(brand.Id,nights,ct)));
    }

    [HttpGet]
    public async Task<IActionResult> Night(int storeId, DateOnly day, CancellationToken ct, [FromQuery] SalesHistoryFilter history)
    {
        if (!ModelState.IsValid || day.Year < 2000 || day > NightLabels.Today) return BadRequest();
        var brands = await Brands(ct);
        var store = await db.Stores.AsNoTracking().Where(x => x.Id == storeId && brands.Any(b => b.Id == x.BrandId))
            .Select(x => new { Store = new SalesChoice(x.Id,x.Name), Brand = new SalesChoice(x.BrandId,x.Brand.Name) }).SingleOrDefaultAsync(ct);
        if (store == null) return NotFound();
        var night = (await History(store.Brand.Id,[store.Store],[storeId],day,day,ct)).Single();
        return View(new NightlyDay(store.Brand,night,await Totals(store.Brand.Id,[night],ct),history));
    }

    private IQueryable<NightReceipt> Receipts(IQueryable<PosSalesSubmission> q) => q.Select(x =>
        new NightReceipt(x.Id,x.StoreIntegration.StoreId,x.TradingDate,x.Status,x.RowCount,x.ClaimedAtUtc,x.OutcomeAtUtc,
            x.FileName,x.FourthSiteCode,x.HttpStatusCode,db.PosSalesReviews.Where(r => r.SubmissionId == x.Id)
                .OrderByDescending(r => r.Revision).Select(r => (PosSalesReviewDecision?)r.Decision).FirstOrDefault()));

    private async Task<SalesNight[]> History(int brand, SalesChoice[] stores, int[] ids, DateOnly first, DateOnly last, CancellationToken ct)
    {
        var receipts = await Receipts(db.PosSalesSubmissions.AsNoTracking().Where(x => x.BrandId == brand && x.StoreIntegration.Store.BrandId == brand &&
                ids.Contains(x.StoreIntegration.StoreId) && x.TradingDate >= first && x.TradingDate <= last)
            .OrderByDescending(x => x.ClaimedAtUtc)).ToListAsync(ct);
        var start = first.ToDateTime(TimeOnly.MinValue);
        var end = last.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var runs = await (from x in db.PipelineRunRecords.AsNoTracking()
            join i in db.StoreIntegrations on x.StoreIntegrationId equals i.Id
            where x.BrandId == brand && i.Store.BrandId == brand && ids.Contains(i.StoreId) &&
                (x.StoreId == null || x.StoreId == i.StoreId) && x.SourceSystem == "Square" && x.TargetSystem == "Fourth" &&
                x.DataType == "SalesCsv" && x.TransactionDate >= start && x.TransactionDate < end
            orderby x.WhenCreatedUTC descending, x.Id descending
            select new NightRun(x.Id,i.Id,i.StoreId,x.TransactionDate,x.Status,x.RowCount,x.WhenCreatedUTC)).ToListAsync(ct);
        var byDay = receipts.ToLookup(x => (x.Store,x.Day));
        var attempts = runs.ToLookup(x => (x.Store,DateOnly.FromDateTime(x.Day)));
        return (from n in Enumerable.Range(0,last.DayNumber-first.DayNumber+1) let day=last.AddDays(-n)
                from s in stores select new SalesNight(s,day,byDay[(s.Id,day)].ToArray(),attempts[(s.Id,day)].ToArray())).ToArray();
    }

    [HttpGet]
    public async Task<IActionResult> Dispatch(int id, CancellationToken ct, [FromQuery] SalesHistoryFilter history, string check = null, string search = null, int page = 1, int checkPage = 1)
    {
        if (!ModelState.IsValid || !ValidPage(page) || !ValidPage(checkPage) || search?.Length > 255 || check?.Length > 255) return BadRequest();
        var brands = await Brands(ct);
        var scope = db.PosSalesSubmissions.AsNoTracking().Where(x => x.Id == id && x.StoreIntegration.Store.BrandId == x.BrandId &&
            brands.Any(b => b.Id == x.BrandId));
        var record = await scope.Select(x => new { Ledger = x, Store = new SalesChoice(x.StoreIntegration.StoreId,x.StoreIntegration.Store.Name),
            Brand = new SalesChoice(x.BrandId,x.StoreIntegration.Store.Brand.Name) }).SingleOrDefaultAsync(ct);
        if (record == null) return NotFound();
        var r = record.Ledger;
        var summary = await Receipts(scope).SingleAsync(ct);
        search = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var file = await ExactFile(r,record.Store.Id,ct,check,search,page,checkPage);
        var saved = file == null ? await db.PosSalesSubmissionTotals.AsNoTracking()
            .SingleOrDefaultAsync(x => x.SubmissionId == id && x.BrandId == r.BrandId && x.StoreId == record.Store.Id,ct) : null;
        return View(new NightlyFile(record.Brand,record.Store,summary,r.PayloadSha256,r.PeriodStartUtc,r.PeriodEndUtc,file,check,search,checkPage,history,
            PosSalesTotals.Restore(saved,r,record.Store.Id)));
    }

    private async Task<SalesBreakdown> Totals(int brand, SalesNight[] nights, CancellationToken ct)
    {
        var totals = new SalesBreakdown
        {
            Nights = nights.Length,
            NoSales = nights.Count(n => n.CheckedEmpty),
            Delivered = nights.Count(n => n.Receipts.Any(r => NightLabels.Tone(r) is "received" or "accepted"))
        };
        var byReceipt = nights.SelectMany(n => n.Receipts.Where(r => NightLabels.Tone(r) is "received" or "accepted")
            .Select(r => (r.Id, Night:n))).ToDictionary(x => x.Id,x => x.Night);
        var ids = byReceipt.Keys.ToArray();
        if (ids.Length == 0) return totals;
        var saved = await db.PosSalesSubmissionTotals.AsNoTracking()
            .Where(x => x.BrandId == brand && ids.Contains(x.SubmissionId)).ToDictionaryAsync(x => x.SubmissionId,ct);
        var files = await db.PosSalesSubmissions.AsNoTracking()
            .Where(x => ids.Contains(x.Id) && x.BrandId == brand && x.StoreIntegration.Store.BrandId == brand)
            .Select(x => new { Receipt=x, Store=x.StoreIntegration.StoreId }).ToListAsync(ct);
        foreach (var missing in ids.Except(files.Select(f => f.Receipt.Id)))
        {
            byReceipt[missing].Figures.Missing++;
            totals.Missing++;
        }
        long budget = 64L * 1024 * 1024;
        foreach (var group in files.GroupBy(x => (x.Store,x.Receipt.TradingDate,x.Receipt.PayloadSha256)))
        {
            var entry = group.First();
            var receipt = entry.Receipt;
            var night = byReceipt[receipt.Id];
            SalesBreakdown figures = null;
            if (night.Store.Id == entry.Store && night.Day == receipt.TradingDate &&
                receipt.PayloadBytes > 0)
            {
                if (saved.TryGetValue(receipt.Id,out var row))
                    figures = PosSalesTotals.Restore(row,receipt,entry.Store);
                if (figures == null && receipt.PayloadBytes <= budget)
                {
                    budget -= receipt.PayloadBytes;
                    figures = (await ExactFile(receipt,entry.Store,ct))?.Breakdown;
                }
            }
            if (figures == null) { totals.Missing++; night.Figures.Missing++; }
            else { totals.Add(figures); night.Figures.Add(figures); }
        }
        return totals;
    }

    private async Task<CheckedFile> ExactFile(PosSalesSubmission r, int store, CancellationToken ct,
        string check = null, string search = null, int page = 1, int checkPage = 1)
    {
        var candidates = PosSalesTotals.Candidates(db, r, store);
        CheckedFile file = null;
        if (r.PayloadBytes is > 0 and < global::com.fourth.pipeline.pos.Services.SalesApi.FourthPosGatewayClient.MaxCsvBytesExclusive)
            await foreach (var candidate in candidates.AsAsyncEnumerable().WithCancellation(ct))
                if ((file = NightlyPayloadReader.Read(candidate,r,check,search,page,checkPage)) != null) break;
        return file;
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(DashboardSquareAccess.Scheme);
        return RedirectToAction("Login", "DashboardAccess");
    }
    private static bool ValidPage(int page) => page is >= 1 and <= 1_000_000;
}
