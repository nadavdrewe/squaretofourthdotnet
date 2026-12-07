using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Configs.Store;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using shared.pipeline.fourth.com;
using Square;
using web.pipeline.fourth.com.Services;

namespace web.pipeline.fourth.com.Controllers.Configs
{
    [Authorize]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class SquareStoreConfigsController(FourthPipelineContext db, ClientAccessService access,
        ISquareStoreLocationVerifier verifier) : Controller
    {
        public async Task<IActionResult> Index() =>
            View(await Mappings().AsNoTracking().Include(x => x.StoreIntegration.Store.Brand)
                .OrderBy(x => x.StoreIntegration.Store.Brand.Name).ThenBy(x => x.StoreIntegration.Store.Name).ToListAsync());

        public Task<IActionResult> Details(int? id) => ReadAsync(id, "Details");
        public Task<IActionResult> Edit(int? id) => ReadAsync(id, "Edit");
        public Task<IActionResult> Delete(int? id) => ReadAsync(id, "Delete");

        public async Task<IActionResult> Create()
        {
            await PopulateStoresAsync(null);
            return View();
        }

        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> Create([Bind("StoreIntegrationId,LocationId,Active")] SquareStoreConfig mapping,
            CancellationToken ct = default)
        {
            var store = await Stores().Include(x => x.Store.Brand).SingleOrDefaultAsync(x => x.Id == mapping.StoreIntegrationId, ct);
            if (store == null) return NotFound();
            if (await SaveAsync(store, mapping, existing: null, ct)) return RedirectToAction(nameof(Index));
            await PopulateStoresAsync(mapping.StoreIntegrationId);
            return View(mapping);
        }

        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(int id, [Bind("Id,StoreIntegrationId,LocationId,Active")] SquareStoreConfig mapping,
            CancellationToken ct = default)
        {
            if (id != mapping.Id) return NotFound();
            var existing = await Mappings().Include(x => x.StoreIntegration.Store.Brand).SingleOrDefaultAsync(x => x.Id == id, ct);
            if (existing == null) return NotFound();
            if (mapping.StoreIntegrationId != existing.StoreIntegrationId) return Forbid();
            if (await SaveAsync(existing.StoreIntegration, mapping, existing, ct)) return RedirectToAction(nameof(Index));
            mapping.StoreIntegration = existing.StoreIntegration;
            return View(mapping);
        }

        [HttpPost, ActionName("Delete"), ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            var mapping = await Mappings().SingleOrDefaultAsync(x => x.Id == id);
            if (mapping == null) return NotFound();
            db.SquareStoreConfigs.Remove(mapping);
            await db.SaveChangesAsync();
            return RedirectToAction(nameof(Index));
        }

        private async Task<IActionResult> ReadAsync(int? id, string view)
        {
            if (id == null) return NotFound();
            var mapping = await Mappings().AsNoTracking().Include(x => x.StoreIntegration.Store.Brand)
                .SingleOrDefaultAsync(x => x.Id == id);
            return mapping == null ? NotFound() : View(view, mapping);
        }

        private IQueryable<StoreIntegration> Stores()
        {
            var allowed = access.ManageableConnectionBrands(User);
            return db.StoreIntegrations.Where(x => x.IntegrationType == IntegrationTypes.SquareToFourthPosSales &&
                allowed.Any(b => b.Id == x.Store.BrandId));
        }

        private IQueryable<SquareStoreConfig> Mappings()
        {
            var stores = Stores();
            return db.SquareStoreConfigs.Where(x => stores.Any(s => s.Id == x.StoreIntegrationId));
        }

        private async Task PopulateStoresAsync(int? selected)
        {
            var stores = await Stores().AsNoTracking().OrderBy(x => x.Store.Brand.Name).ThenBy(x => x.Store.Name)
                .Select(x => new { x.Id, Label = x.Store.Brand.Name + " / " + x.Store.Name }).ToArrayAsync();
            ViewData["StoreIntegrationId"] = new SelectList(stores, "Id", "Label", selected);
        }

        private async Task<bool> SaveAsync(StoreIntegration store, SquareStoreConfig form, SquareStoreConfig existing,
            CancellationToken ct)
        {
            var brandId = store.Store.BrandId;
            var id = form.LocationId?.Trim();
            if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
                ModelState.AddModelError(nameof(form.LocationId), "Enter a valid Square location ID.");
            if (!ModelState.IsValid) return false;

            var credentialId = 0;
            if (form.Active)
            {
                try { credentialId = await verifier.VerifyAsync(brandId, id, ct); }
                catch (SquareWorkerProbeRejectedException ex)
                {
                    ModelState.AddModelError(nameof(form.LocationId), ex.Message);
                    return false;
                }
                catch (Exception ex) when (ex is SquareException or InvalidOperationException or HttpRequestException or TaskCanceledException)
                {
                    ModelState.AddModelError(nameof(form.LocationId), "Could not verify this Square location. Check the connection and try again.");
                    return false;
                }
            }

            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await SquareStoreLocationVerifier.LockBrandForMappingAsync(db, transaction, brandId, ct);
            if (form.Active)
            {
                if (!await Stores().AnyAsync(x => x.Id == store.Id && x.Active && x.Store.Active && x.Store.Brand.Active, ct) ||
                    await SquareWorkerOAuthProbe.BrandCredentials(db, brandId).Select(x => (int?)x.Id).FirstOrDefaultAsync(ct) != credentialId)
                {
                    ModelState.AddModelError("", "The store or Square connection changed. Check the current connection before saving.");
                    return false;
                }

                var existingId = existing?.Id ?? 0;
                if (await db.SquareStoreConfigs.AnyAsync(x => x.Active && x.Id != existingId &&
                    (x.StoreIntegrationId == store.Id || (x.StoreIntegration.Store.BrandId == brandId && x.LocationId == id)), ct))
                {
                    ModelState.AddModelError(nameof(form.LocationId), "Keep one active mapping per store and map each Square location once per client.");
                    return false;
                }
            }

            var mapping = existing ?? new SquareStoreConfig { StoreIntegrationId = store.Id, WhenCreatedUTC = DateTime.UtcNow };
            mapping.LocationId = id;
            mapping.Active = form.Active;
            mapping.WhenUpdatedUTC = DateTime.UtcNow;
            if (existing == null) db.SquareStoreConfigs.Add(mapping);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        }
    }
}
