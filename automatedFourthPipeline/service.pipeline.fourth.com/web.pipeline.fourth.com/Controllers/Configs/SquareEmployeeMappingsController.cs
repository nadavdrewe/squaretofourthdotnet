using data.pipeline.fourth.com.Models.Mappings;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using System;
using System.Linq;
using System.Threading.Tasks;
using shared.pipeline.fourth.com;
using web.pipeline.fourth.com.Services;

namespace web.pipeline.fourth.com.Controllers.Configs
{
    [Authorize]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class SquareEmployeeMappingsController : Controller
    {
        private readonly FourthPipelineContext _context;
        private readonly ClientAccessService _access;

        public SquareEmployeeMappingsController(FourthPipelineContext context, ClientAccessService access)
        {
            _context = context;
            _access = access;
        }

        public async Task<IActionResult> Index()
        {
            var mappings = ScopedMappings().AsNoTracking()
                .Include(x => x.StoreIntegration)
                .ThenInclude(x => x.Store)
                .ThenInclude(x => x.Brand)
                .OrderBy(x => x.StoreIntegration.Store.Brand.Name)
                .ThenBy(x => x.StoreIntegration.Store.Name)
                .ThenBy(x => x.SquareDisplayName)
                .ThenBy(x => x.SquareTeamMemberId);

            return View(await mappings.ToListAsync());
        }

        public async Task<IActionResult> Details(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var mapping = await ScopedMappings().AsNoTracking()
                .Include(x => x.StoreIntegration)
                .ThenInclude(x => x.Store)
                .ThenInclude(x => x.Brand)
                .FirstOrDefaultAsync(x => x.Id == id);

            if (mapping == null)
            {
                return NotFound();
            }

            return View(mapping);
        }

        public async Task<IActionResult> Create(int? storeIntegrationId)
        {
            if (storeIntegrationId.HasValue && !await ScopedIntegrations().AnyAsync(x => x.Id == storeIntegrationId.Value))
                return NotFound();
            await PopulateStoreIntegrationListAsync(storeIntegrationId);
            return View(new SquareEmployeeMapping
            {
                StoreIntegrationId = storeIntegrationId ?? 0,
                Active = true
            });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create(
            [Bind("StoreIntegrationId,SquareTeamMemberId,SquareDisplayName,FourthEmployeeNumber,Active")] SquareEmployeeMapping mapping)
        {
            if (!await ScopedIntegrations().AnyAsync(x => x.Id == mapping.StoreIntegrationId))
                return NotFound();
            await ValidateMappingAsync(mapping);
            if (ModelState.IsValid)
            {
                mapping.WhenCreatedUTC = DateTime.UtcNow;
                mapping.WhenUpdatedUTC = mapping.WhenCreatedUTC;
                _context.Add(mapping);
                if (await SaveMappingAsync(mapping)) return RedirectToAction(nameof(Index));
            }

            await PopulateStoreIntegrationListAsync(mapping.StoreIntegrationId);
            return View(mapping);
        }

        public async Task<IActionResult> Edit(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var mapping = await ScopedMappings().AsNoTracking().Include(x => x.StoreIntegration.Store.Brand)
                .SingleOrDefaultAsync(x => x.Id == id);
            if (mapping == null)
            {
                return NotFound();
            }

            return View(mapping);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(
            int id,
            [Bind("Id,StoreIntegrationId,SquareTeamMemberId,SquareDisplayName,FourthEmployeeNumber,Active")] SquareEmployeeMapping mapping)
        {
            if (id != mapping.Id)
            {
                return NotFound();
            }

            var existing = await ScopedMappings().Include(x => x.StoreIntegration.Store.Brand)
                .SingleOrDefaultAsync(x => x.Id == id);
            if (existing == null) return NotFound();
            if (mapping.StoreIntegrationId != existing.StoreIntegrationId) return Forbid();

            await ValidateMappingAsync(mapping);
            if (ModelState.IsValid)
            {
                try
                {
                    existing.SquareTeamMemberId = mapping.SquareTeamMemberId;
                    existing.SquareDisplayName = mapping.SquareDisplayName;
                    existing.FourthEmployeeNumber = mapping.FourthEmployeeNumber;
                    existing.Active = mapping.Active;
                    existing.WhenUpdatedUTC = DateTime.UtcNow;
                    if (await SaveMappingAsync(existing)) return RedirectToAction(nameof(Index));
                }
                catch (DbUpdateConcurrencyException)
                {
                    if (!await ScopedMappings().AnyAsync(x => x.Id == id))
                    {
                        return NotFound();
                    }

                    throw;
                }

            }

            mapping.StoreIntegration = existing.StoreIntegration;
            return View(mapping);
        }

        public async Task<IActionResult> Delete(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var mapping = await ScopedMappings().AsNoTracking()
                .Include(x => x.StoreIntegration)
                .ThenInclude(x => x.Store)
                .ThenInclude(x => x.Brand)
                .FirstOrDefaultAsync(x => x.Id == id);

            if (mapping == null)
            {
                return NotFound();
            }

            return View(mapping);
        }

        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            var mapping = await ScopedMappings().SingleOrDefaultAsync(x => x.Id == id);
            if (mapping == null) return NotFound();
            _context.SquareEmployeeMappings.Remove(mapping);
            await _context.SaveChangesAsync();

            return RedirectToAction(nameof(Index));
        }

        private async Task PopulateStoreIntegrationListAsync(int? selectedId = null)
        {
            var storeIntegrations = await ScopedIntegrations().AsNoTracking()
                .OrderBy(x => x.Store.Brand.Name)
                .ThenBy(x => x.Store.Name)
                .Select(x => new
                {
                    x.Id,
                    Label = $"{x.Store.Brand.Name} / {x.Store.Name} / Integration {x.Id}"
                })
                .ToListAsync();

            ViewData["StoreIntegrationId"] = new SelectList(storeIntegrations, "Id", "Label", selectedId);
        }

        private IQueryable<StoreIntegration> ScopedIntegrations()
        {
            var brands = _access.ManageableConnectionBrands(User);
            return _context.StoreIntegrations.Where(x => x.IntegrationType == IntegrationTypes.SquareToFourthPosSales &&
                brands.Any(b => b.Id == x.Store.BrandId));
        }

        private IQueryable<SquareEmployeeMapping> ScopedMappings()
        {
            var integrations = ScopedIntegrations();
            return _context.SquareEmployeeMappings.Where(x => integrations.Any(i => i.Id == x.StoreIntegrationId));
        }

        private Task<bool> HasActiveDuplicateAsync(SquareEmployeeMapping mapping) =>
            ScopedMappings().AnyAsync(x => x.StoreIntegrationId == mapping.StoreIntegrationId &&
                x.Id != mapping.Id && x.Active && x.SquareTeamMemberId == mapping.SquareTeamMemberId);

        private async Task ValidateMappingAsync(SquareEmployeeMapping mapping)
        {
            if (string.IsNullOrWhiteSpace(mapping.SquareTeamMemberId) || mapping.SquareTeamMemberId != mapping.SquareTeamMemberId.Trim())
                ModelState.AddModelError(nameof(mapping.SquareTeamMemberId), "Enter the exact Square team member ID without surrounding spaces.");
            if (string.IsNullOrWhiteSpace(mapping.FourthEmployeeNumber) || mapping.FourthEmployeeNumber != mapping.FourthEmployeeNumber.Trim())
                ModelState.AddModelError(nameof(mapping.FourthEmployeeNumber), "Enter the exact Fourth employee number without surrounding spaces.");
            if (ModelState.IsValid && mapping.Active && await HasActiveDuplicateAsync(mapping)) AddDuplicateError();
        }

        private async Task<bool> SaveMappingAsync(SquareEmployeeMapping mapping)
        {
            try
            {
                await _context.SaveChangesAsync();
                return true;
            }
            catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException && mapping.Active)
            {
                // The database unique index arbitrates concurrent activation.
                if (!await HasActiveDuplicateAsync(mapping)) throw;
                _context.Entry(mapping).State = EntityState.Detached;
                AddDuplicateError();
                return false;
            }
        }

        private void AddDuplicateError() =>
            ModelState.AddModelError(nameof(SquareEmployeeMapping.SquareTeamMemberId),
                "This Square team member already has an active mapping for this store.");
    }
}
