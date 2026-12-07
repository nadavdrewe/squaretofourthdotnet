using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using data.pipeline.fourth.com.Models.Configs.Store;
using domain.pipeline.fourth.com.Models;
using Microsoft.AspNetCore.Authorization;
using web.pipeline.fourth.com.Services;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Fourth;
using data.pipeline.fourth.com.Models;

namespace web.pipeline.fourth.com.Controllers.Configs
{

    [Authorize]
    public class FourthSalesApiStoreConfigsController : Controller
    {
        private readonly FourthPipelineContext _context;
        private readonly ClientAccessService _access;

        public FourthSalesApiStoreConfigsController(FourthPipelineContext context, ClientAccessService access)
        {
            _context = context;
            _access = access;
        }

        // GET: FourthSalesApiStoreConfigs
        public async Task<IActionResult> Index()
        {
            var fourthPipelineContext = (await AccessibleConfigsAsync()).Include(f => f.StoreIntegration.Store);
            return View(await fourthPipelineContext.ToListAsync());
        }

        // GET: FourthSalesApiStoreConfigs/Details/5
        public async Task<IActionResult> Details(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var fourthSalesApiStoreConfig = await (await AccessibleConfigsAsync())
                .Include(f => f.StoreIntegration)
                .FirstOrDefaultAsync(m => m.Id == id);
            if (fourthSalesApiStoreConfig == null)
            {
                return NotFound();
            }

            return View(fourthSalesApiStoreConfig);
        }

        // GET: FourthSalesApiStoreConfigs/Create
        public async Task<IActionResult> Create()
        {
            await PopulateIntegrationsAsync();
            return View();
        }

        // POST: FourthSalesApiStoreConfigs/Create
        // To protect from overposting attacks, please enable the specific properties you want to bind to, for 
        // more details see http://go.microsoft.com/fwlink/?LinkId=317598.
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create([Bind("UnitId,SiteLocationCode,RevenueCenter,RevenueCenterDescription,MappingsConfirmed,RevenueCenterMappingType,StoreIntegrationId,Active")] FourthSalesApiStoreConfig fourthSalesApiStoreConfig)
        {
            if (!await (await AccessibleIntegrationsAsync()).AnyAsync(x => x.Id == fourthSalesApiStoreConfig.StoreIntegrationId)) return Forbid();
            await ValidateSalesMappingAsync(fourthSalesApiStoreConfig);
            if (ModelState.IsValid)
            {
                fourthSalesApiStoreConfig.WhenCreatedUTC = DateTime.UtcNow;
                fourthSalesApiStoreConfig.WhenUpdatedUTC = fourthSalesApiStoreConfig.WhenCreatedUTC;
                _context.Add(fourthSalesApiStoreConfig);
                await _context.SaveChangesAsync();
                return RedirectToAction(nameof(Index));
            }
            await PopulateIntegrationsAsync(fourthSalesApiStoreConfig.StoreIntegrationId);
            return View(fourthSalesApiStoreConfig);
        }

        // GET: FourthSalesApiStoreConfigs/Edit/5
        public async Task<IActionResult> Edit(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var fourthSalesApiStoreConfig = (await AccessibleConfigsAsync())
                .Include(x => x.StoreIntegration.Store.Brand)
                .FirstOrDefault(x => x.Id == id);
            if (fourthSalesApiStoreConfig == null)
            {
                return NotFound();
            }
            await PopulateIntegrationsAsync(fourthSalesApiStoreConfig.StoreIntegrationId);
            return View(fourthSalesApiStoreConfig);
        }

        // POST: FourthSalesApiStoreConfigs/Edit/5
        // To protect from overposting attacks, please enable the specific properties you want to bind to, for 
        // more details see http://go.microsoft.com/fwlink/?LinkId=317598.
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(int id, [Bind("Id,UnitId,SiteLocationCode,RevenueCenter,RevenueCenterDescription,MappingsConfirmed,RevenueCenterMappingType,StoreIntegrationId,Active")] FourthSalesApiStoreConfig fourthSalesApiStoreConfig)
        {
            if (id != fourthSalesApiStoreConfig.Id)
            {
                return NotFound();
            }

            var existing = await (await AccessibleConfigsAsync()).AsNoTracking().SingleOrDefaultAsync(x => x.Id == id);
            if (existing == null) return NotFound();
            if (existing.StoreIntegrationId != fourthSalesApiStoreConfig.StoreIntegrationId) return Forbid();
            await ValidateSalesMappingAsync(fourthSalesApiStoreConfig);
            if (ModelState.IsValid)
            {
                try
                {
                    fourthSalesApiStoreConfig.WhenCreatedUTC = existing.WhenCreatedUTC;
                    fourthSalesApiStoreConfig.WhenUpdatedUTC = DateTime.UtcNow;
                    _context.Update(fourthSalesApiStoreConfig);
                    await _context.SaveChangesAsync();
                }
                catch (DbUpdateConcurrencyException)
                {
                    if (!FourthSalesApiStoreConfigExists(fourthSalesApiStoreConfig.Id))
                    {
                        return NotFound();
                    }
                    else
                    {
                        throw;
                    }
                }
                return RedirectToAction(nameof(Index));
            }
            await PopulateIntegrationsAsync(fourthSalesApiStoreConfig.StoreIntegrationId);
            return View(fourthSalesApiStoreConfig);
        }

        // GET: FourthSalesApiStoreConfigs/Delete/5
        public async Task<IActionResult> Delete(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var fourthSalesApiStoreConfig = await (await AccessibleConfigsAsync())
                .Include(f => f.StoreIntegration)
                .FirstOrDefaultAsync(m => m.Id == id);
            if (fourthSalesApiStoreConfig == null)
            {
                return NotFound();
            }

            return View(fourthSalesApiStoreConfig);
        }

        // POST: FourthSalesApiStoreConfigs/Delete/5
        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            var fourthSalesApiStoreConfig = await (await AccessibleConfigsAsync()).SingleOrDefaultAsync(x => x.Id == id);
            if (fourthSalesApiStoreConfig == null) return NotFound();
            _context.FourthSalesApiStoreConfig.Remove(fourthSalesApiStoreConfig);
            await _context.SaveChangesAsync();
            return RedirectToAction(nameof(Index));
        }

        [HttpGet]
        public async Task<IActionResult> Workforce(int storeIntegrationId)
        {
            if (!await (await AccessibleIntegrationsAsync()).AnyAsync(x => x.Id == storeIntegrationId)) return NotFound();
            var config = await _context.FourthWorkforceStoreConfigs.SingleOrDefaultAsync(x => x.StoreIntegrationId == storeIntegrationId);
            return View(config ?? new FourthWorkforceStoreConfig { StoreIntegrationId = storeIntegrationId });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Workforce([Bind("StoreIntegrationId,LocationCode,Active")] FourthWorkforceStoreConfig config)
        {
            if (!await (await AccessibleIntegrationsAsync()).AnyAsync(x => x.Id == config.StoreIntegrationId)) return Forbid();
            if (config.Active)
            {
                try { FourthExportLocationResolver.WorkforceLocation(config, config.StoreIntegrationId); }
                catch (InvalidOperationException ex) { ModelState.AddModelError(nameof(config.LocationCode), ex.Message); }
            }
            if (!ModelState.IsValid) return View(config);

            var stored = await _context.FourthWorkforceStoreConfigs.SingleOrDefaultAsync(x => x.StoreIntegrationId == config.StoreIntegrationId);
            if (stored == null)
            {
                stored = new FourthWorkforceStoreConfig { StoreIntegrationId = config.StoreIntegrationId, WhenCreatedUTC = DateTime.UtcNow };
                _context.FourthWorkforceStoreConfigs.Add(stored);
            }
            stored.LocationCode = config.LocationCode?.Trim();
            stored.Active = config.Active;
            stored.WhenUpdatedUTC = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            TempData["Success"] = "Workforce location mapping saved. This does not validate the T&A API contract or enable uploads.";
            return RedirectToAction(nameof(Workforce), new { storeIntegrationId = config.StoreIntegrationId });
        }

        private async Task<IQueryable<StoreIntegration>> AccessibleIntegrationsAsync()
        {
            var brands = await _access.AccessibleBrandsAsync(User);
            return _context.StoreIntegrations.Where(x => brands.Any(b => b.Id == x.Store.BrandId));
        }

        private async Task<IQueryable<FourthSalesApiStoreConfig>> AccessibleConfigsAsync()
        {
            var integrations = await AccessibleIntegrationsAsync();
            return _context.FourthSalesApiStoreConfig.Where(x => integrations.Any(i => i.Id == x.StoreIntegrationId));
        }

        private async Task PopulateIntegrationsAsync(int? selected = null)
        {
            var choices = await (await AccessibleIntegrationsAsync()).Select(x => new { x.Id, Name = x.Store.Brand.Name + " / " + x.Store.Name + " (#" + x.Id + ")" }).ToListAsync();
            ViewData["StoreIntegrationId"] = new SelectList(choices, "Id", "Name", selected);
        }

        private async Task ValidateSalesMappingAsync(FourthSalesApiStoreConfig config)
        {
            if (config.Active && await _context.FourthSalesApiStoreConfig.AnyAsync(x => x.Id != config.Id && x.StoreIntegrationId == config.StoreIntegrationId && x.Active))
                ModelState.AddModelError(nameof(config.Active), "Only one sales mapping may be active for this store integration.");
            if (!config.Active || !config.MappingsConfirmed) return;
            try { _ = new FourthSalesExportContext("configuration-validation", config); }
            catch (InvalidOperationException ex) { ModelState.AddModelError("", ex.Message); }
        }

        private bool FourthSalesApiStoreConfigExists(int id)
        {
            return _context.FourthSalesApiStoreConfig.Any(e => e.Id == id);
        }
    }
}
