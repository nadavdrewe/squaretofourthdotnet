using System;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace web.pipeline.fourth.com.Controllers
{
    [Authorize(Roles = "Administrator")]
    [RequireHttps]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public sealed class SquareBackupRestoreController(FourthPipelineContext db, SquareOAuthBackupRestore restore) : Controller
    {
        [HttpGet]
        public async Task<IActionResult> Index(int brandId, CancellationToken ct)
        {
            if (!User.IsInRole("Administrator")) return Forbid();
            var brand = await db.Brands.AsNoTracking().Where(x => x.Id == brandId && x.Active)
                .Select(x => new { x.Id, x.Name }).SingleOrDefaultAsync(ct);
            if (brand == null) return NotFound();
            var backups = await db.BackupCredentials.AsNoTracking().Where(x => x.BrandId == brandId)
                .OrderByDescending(x => x.BackedUpAtUtc).Take(10)
                .Select(x => new SquareBackupRestoreOption(x.CredentialId, x.Environment, x.MerchantId,
                    x.SquareOAuthApplicationId, x.BackedUpAtUtc, x.SquareClientId != null && x.IncludesAttendance != null))
                .ToArrayAsync(ct);
            return View(new SquareBackupRestorePage(brandId, brand.Name, backups));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Restore(int brandId, int backupId, SquareBackupRestoreReason? reason, CancellationToken ct)
        {
            if (!User.IsInRole("Administrator")) return Forbid();
            Response.Headers.CacheControl = "no-store";
            Response.Headers.Pragma = "no-cache";
            Response.Headers["Referrer-Policy"] = "no-referrer";
            Response.Headers.XContentTypeOptions = "nosniff";
            Response.Headers["Content-Security-Policy"] = "default-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
            var actor = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.Identity?.Name;
            if (!ModelState.IsValid || reason == null || !Enum.IsDefined(reason.Value) || string.IsNullOrWhiteSpace(actor))
                return BadRequest("Select a restore reason while signed in as an administrator.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                ViewData["RestoreSellerName"] = await (from b in db.BackupCredentials
                    join p in db.SquareSellerProfiles on new { b.BrandId,b.Environment,b.MerchantId } equals new { p.BrandId,p.Environment,p.MerchantId }
                    where b.BrandId == brandId && b.CredentialId == backupId select p.BusinessName).FirstOrDefaultAsync(deadline.Token) ?? "Business name unavailable";
                var result = await restore.RestoreAsync(brandId, backupId, reason.Value, actor, deadline.Token);
                Response.Headers["Content-Security-Policy"] += $"; script-src 'nonce-{nonce}'";
                ViewData["RevealNonce"] = nonce;
                return View("Restored", result);
            }
            catch (Exception)
            {
                return Conflict("Restore did not complete. Check whether the backup still exists, whether the client already has an active connection, and whether Square still accepts the grant. If revoked, ask the seller to reconnect.");
            }
        }
    }

    public sealed record SquareBackupRestoreOption(int Id, string Environment, string MerchantId, int ApplicationId,
        DateTime BackedUpAtUtc, bool HasGrantBinding);
    public sealed record SquareBackupRestorePage(int BrandId, string BrandName, SquareBackupRestoreOption[] Backups);
}
