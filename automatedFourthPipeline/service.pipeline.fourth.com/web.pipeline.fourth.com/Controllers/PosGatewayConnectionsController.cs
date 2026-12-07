using System;
using System.Linq;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using web.pipeline.fourth.com.Services;

namespace web.pipeline.fourth.com.Controllers
{
    [Authorize]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public sealed class PosGatewayConnectionsController(FourthPipelineContext db, ClientAccessService access) : Controller
    {
        [HttpGet]
        public async Task<IActionResult> Index(int storeIntegrationId)
        {
            var brands = access.ManageableConnectionBrands(User);
            var store = await PosGatewayConnections.ScopedStores(db).Where(x => x.Id == storeIntegrationId &&
                brands.Any(b => b.Id == x.Store.BrandId)).Select(x => new { x.Store.Name, x.Store.BrandId }).SingleOrDefaultAsync();
            if (store == null) return NotFound();
            var admin = access.IsPlatformAdmin(User);
            var mapping = await PosGatewayConnections.ReadMappingAsync(db, store.BrandId, storeIntegrationId);
            var mappingSha = mapping?.Sha256;
            var rows = await db.PosGatewayConnections.AsNoTracking().Where(x => x.StoreIntegrationId == storeIntegrationId)
                .OrderBy(x => x.Environment).Select(x => new PosConnectionSummary(x.Environment, x.SiteLocationCode, x.Enabled,
                    admin ? x.TokenUrl : null, admin ? x.FilesUrl : null, admin ? x.Username : null, x.StagedAtUtc,
                    admin ? x.ApprovalReference : null,
                    mappingSha != null && x.ApprovedMappingSha256 == mappingSha && x.ApprovedAtUtc != null &&
                    x.ApprovalReference != null && x.ApprovalReference != "")).ToArrayAsync();
            return View(new PosConnectionPage(storeIntegrationId, store.Name, admin, rows,
                admin ? mapping : null));
        }

        [HttpPost, ValidateAntiForgeryToken, Authorize(Roles = "Administrator")]
        public async Task<IActionResult> Stage(int storeIntegrationId, string environment, string tokenUrl, string filesUrl,
            string username, string password)
        {
            if (!access.IsPlatformAdmin(User)) return Forbid();
            var brand = await PosGatewayConnections.ScopedStores(db).Where(x => x.Id == storeIntegrationId)
                .Select(x => (int?)x.Store.BrandId).SingleOrDefaultAsync();
            if (brand == null) return NotFound();
            var site = (await PosGatewayConnections.ReadMappingAsync(db, brand.Value, storeIntegrationId))?.Destination.SiteLocationCode;
            if (site == null || environment is not (PosGatewayConnections.Test or PosGatewayConnections.Production))
                return BadRequest("Choose Test or Production and confirm the store's sales mapping first.");
            var existing = await db.PosGatewayConnections.SingleOrDefaultAsync(x =>
                x.StoreIntegrationId == storeIntegrationId && x.Environment == environment);
            var row = existing ?? new PosGatewayConnection { StoreIntegrationId = storeIntegrationId, Environment = environment };
            try
            {
                PosGatewayConnections.Stage(row, brand.Value, site, tokenUrl, filesUrl, username, password,
                    SquareOAuthSecretStorage.FromEnvironment());
                if (existing == null) db.PosGatewayConnections.Add(row);
                else PosGatewayConnections.PersistApprovalReset(db, row);
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException) { return Conflict("The connection could not be saved. Reload before retrying."); }
            catch (ArgumentException) { return BadRequest("Check the POS Gateway endpoints and credential fields."); }
            catch (InvalidOperationException) { return BadRequest("The POS Gateway credential could not be protected. Check the server key ring."); }
            return RedirectToAction(nameof(Index), new { storeIntegrationId });
        }

        [HttpPost, ValidateAntiForgeryToken, Authorize(Roles = "Administrator")]
        public async Task<IActionResult> SetProductionState(int storeIntegrationId, bool enabled, string approvalReference,
            long? expectedStagedTicks = null, string expectedMappingSha256 = null)
        {
            if (!access.IsPlatformAdmin(User)) return Forbid();
            var row = await db.PosGatewayConnections.Include(x => x.StoreIntegration.Store.Brand)
                .SingleOrDefaultAsync(x => x.StoreIntegrationId == storeIntegrationId && x.Environment == PosGatewayConnections.Production);
            if (row == null) return NotFound();
            PosGatewayMapping mapping = null;
            if (enabled)
            {
                mapping = await PosGatewayConnections.ReadMappingAsync(db, row.StoreIntegration.Store.BrandId, storeIntegrationId);
                if (expectedStagedTicks != row.StagedAtUtc.Ticks || mapping == null ||
                    !string.Equals(mapping.Sha256, expectedMappingSha256, StringComparison.Ordinal))
                    return Conflict("The staged connection or its mappings changed. Reload and review before enabling.");
                approvalReference = approvalReference?.Trim();
                if (string.IsNullOrEmpty(approvalReference) || approvalReference.Length > 255 ||
                    mapping.Destination.SiteLocationCode != row.SiteLocationCode ||
                    !row.StoreIntegration.Active || !row.StoreIntegration.Store.Active || !row.StoreIntegration.Store.Brand.Active)
                    return BadRequest("Enabling production requires a matching site mapping and a recorded pilot approval reference.");
                try { _ = SquareOAuthSecretStorage.FromEnvironment().OpenPosGatewayPassword(row.StoreIntegration.Store.BrandId, row); }
                catch (InvalidOperationException) { return BadRequest("The encrypted POS Gateway credential is not readable."); }
            }
            row.Enabled = enabled;
            row.ApprovalReference = enabled ? approvalReference : null;
            row.ApprovedAtUtc = enabled ? DateTime.UtcNow : null;
            row.ApprovedMappingSha256 = enabled ? mapping.Sha256 : null;
            if (!enabled) PosGatewayConnections.PersistApprovalReset(db, row);
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException) { return Conflict("The connection changed. Reload before retrying."); }
            return RedirectToAction(nameof(Index), new { storeIntegrationId });
        }

    }

    public sealed record PosConnectionSummary(string Environment, string SiteCode, bool Enabled, string TokenUrl,
        string FilesUrl, string Username, DateTime StagedAtUtc, string ApprovalReference, bool ApprovalCurrent);
    public sealed record PosConnectionPage(int StoreIntegrationId, string StoreName, bool CanManage,
        PosConnectionSummary[] Connections, PosGatewayMapping Mapping);
}
