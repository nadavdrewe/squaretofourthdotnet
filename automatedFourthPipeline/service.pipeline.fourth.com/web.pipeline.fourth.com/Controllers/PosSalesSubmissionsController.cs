using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using web.pipeline.fourth.com.Services;

namespace web.pipeline.fourth.com.Controllers
{
    [Authorize]
    public class PosSalesSubmissionsController(FourthPipelineContext db, ClientAccessService access) : Controller
    {
        [HttpGet]
        public async Task<IActionResult> Index(CancellationToken ct)
        {
            var brands = await access.AccessibleBrandsAsync(User);
            var records = await db.PosSalesSubmissions.AsNoTracking()
                .Where(x => brands.Any(b => b.Id == x.BrandId))
                .OrderByDescending(x => x.ClaimedAtUtc).ThenByDescending(x => x.Id)
                .Select(x => new PosSalesListItem(x.Id, x.FourthSiteCode, x.TradingDate, x.Status,
                    db.PosSalesReviews.Where(r => r.SubmissionId == x.Id).OrderByDescending(r => r.Revision)
                        .Select(r => (PosSalesReviewDecision?)r.Decision).FirstOrDefault()))
                .Take(100).ToListAsync(ct);
            return View(records);
        }

        [HttpGet]
        public async Task<IActionResult> Details(int id, CancellationToken ct)
        {
            var brands = await access.AccessibleBrandsAsync(User);
            var submission = await db.PosSalesSubmissions.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == id && brands.Any(b => b.Id == x.BrandId), ct);
            if (submission == null) return NotFound();
            var reviews = await db.PosSalesReviews.AsNoTracking().Where(x => x.SubmissionId == id)
                .OrderByDescending(x => x.Revision).ToListAsync(ct);
            return View(new PosSalesSubmissionDetails(submission, reviews,
                access.IsPlatformAdmin(User) &&
                (submission.Status != PosSalesSubmissionLedger.DispatchClaimed ||
                 DateTime.UtcNow - submission.ClaimedAtUtc >= TimeSpan.FromMinutes(15))));
        }

        [HttpPost]
        [Authorize(Roles = "Administrator")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Review(int id, int expectedRevision, PosSalesReviewDecision decision,
            string fourthReference, string note, CancellationToken ct)
        {
            if (!access.IsPlatformAdmin(User)) return Forbid();
            if (!ModelState.IsValid) return BadRequest("Invalid reconciliation form.");
            var actor = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.Identity?.Name;
            try
            {
                await new PosSalesSubmissionLedger(db).AppendReviewAsync(id, expectedRevision, decision, actor, fourthReference, note, ct);
                return RedirectToAction(nameof(Details), new { id });
            }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
            catch (InvalidOperationException ex) { return Conflict(ex.Message); }
        }
    }

    public sealed record PosSalesListItem(int Id, string Site, DateOnly TradingDate, string Status, PosSalesReviewDecision? LatestDecision);
    public sealed record PosSalesSubmissionDetails(PosSalesSubmission Submission, IReadOnlyList<PosSalesReview> Reviews, bool CanReview);
}
