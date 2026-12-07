using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using web.pipeline.fourth.com.Services;

namespace web.pipeline.fourth.com.Controllers
{
    [Authorize]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public sealed class SquareRefundReviewController(FourthPipelineContext db, ClientAccessService access) : Controller
    {
        private const int PageSize = 50;

        [HttpGet]
        public async Task<IActionResult> Index(int? brandId, CancellationToken ct)
        {
            var checkpoints = OwnedCheckpoints();
            if (brandId.HasValue) checkpoints = checkpoints.Where(x => x.BrandId == brandId);
            return View(await checkpoints.OrderByDescending(x => x.CompletedThroughUtc).ThenBy(x => x.StoreIntegrationId)
                .Take(100).Select(x => new RefundReviewStore(x.StoreIntegrationId, x.BrandId,
                    x.StoreIntegration.Store.Brand.Name, x.StoreIntegration.Store.Name, x.CompletedThroughUtc)).ToListAsync(ct));
        }

        [HttpGet]
        public async Task<IActionResult> Details(int id, string filter, int pageNumber = 1, CancellationToken ct = default)
        {
            var checkpoints = OwnedCheckpoints();
            var store = await checkpoints.Where(x => x.StoreIntegrationId == id)
                .Select(x => new RefundReviewStore(x.StoreIntegrationId, x.BrandId, x.StoreIntegration.Store.Brand.Name,
                    x.StoreIntegration.Store.Name, x.CompletedThroughUtc)).SingleOrDefaultAsync(ct);
            if (store == null) return NotFound();

            filter = string.IsNullOrEmpty(filter) ? "all" : filter;
            if (filter is not ("all" or "PENDING" or "COMPLETED" or "REJECTED" or "FAILED" or "conflicts") ||
                pageNumber is < 1 or > 1000)
                return BadRequest("Invalid refund review filter or page.");

            var scoped = db.SquareRefundObservations.AsNoTracking().Where(x => x.StoreIntegrationId == id &&
                checkpoints.Any(c => c.StoreIntegrationId == x.StoreIntegrationId));
            var counts = await scoped.GroupBy(x => new { x.Status, x.Conflict })
                .Select(x => new RefundReviewCount(x.Key.Status, x.Key.Conflict, x.Count())).ToListAsync(ct);
            var result = filter switch
            {
                "all" => scoped,
                "conflicts" => scoped.Where(x => x.Conflict),
                _ => scoped.Where(x => !x.Conflict && x.Status == filter)
            };
            var observations = await result.OrderByDescending(x => x.Conflict).ThenByDescending(x => x.SquareUpdatedAtUtc)
                .ThenByDescending(x => x.Id).Skip((pageNumber - 1) * PageSize).Take(PageSize + 1)
                .Select(x => new RefundReviewItem(x.RefundId, x.PaymentId, x.OrderId, x.Status, x.Currency, x.MinorUnits,
                    x.SquareUpdatedAtUtc, x.LastCheckedAtUtc, x.FirstCompletionObservedAtUtc, x.Conflict)).ToListAsync(ct);
            return View(new RefundReviewDetails(store, counts, observations.Take(PageSize).ToList(),
                filter, pageNumber, pageNumber < 1000 && observations.Count > PageSize));
        }

        private IQueryable<SquareRefundCheckpoint> OwnedCheckpoints()
        {
            var owners = access.ManageableConnectionBrands(User);
            return db.SquareRefundCheckpoints.AsNoTracking().Where(x => x.StoreIntegration.Store.BrandId == x.BrandId &&
                owners.Any(b => b.Id == x.BrandId));
        }
    }

    public sealed record RefundReviewStore(int StoreIntegrationId, int BrandId, string Brand, string Store, DateTime CompletedThroughUtc);
    public sealed record RefundReviewCount(string Status, bool Conflict, int Count);
    public sealed record RefundReviewItem(string RefundId, string PaymentId, string OrderId, string Status, string Currency,
        long MinorUnits, DateTime UpdatedAtUtc, DateTime CheckedAtUtc, DateTime? CompletionFirstSeenAtUtc, bool Conflict)
    {
        public string DisplayAmount => Currency is "GBP" or "USD" or "EUR" or "CAD" or "AUD"
            ? $"{Currency} {(MinorUnits / 100M).ToString("0.00", CultureInfo.InvariantCulture)}"
            : $"{MinorUnits.ToString(CultureInfo.InvariantCulture)} minor units ({Currency})";
    }
    public sealed record RefundReviewDetails(RefundReviewStore Store, IReadOnlyList<RefundReviewCount> Counts,
        IReadOnlyList<RefundReviewItem> Observations, string Filter, int Page, bool HasNextPage);
}
