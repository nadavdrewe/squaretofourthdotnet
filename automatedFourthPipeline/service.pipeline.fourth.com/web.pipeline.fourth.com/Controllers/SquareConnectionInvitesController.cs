using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Enums;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using shared.pipeline.fourth.com;
using web.pipeline.fourth.com.Services;

namespace web.pipeline.fourth.com.Controllers
{
    [Authorize(Roles = "Administrator")]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public sealed class SquareConnectionInvitesController(FourthPipelineContext db, SquareOAuthConfigurationService configuration,
        UserManager<IdentityUser> users) : Controller
    {
        [HttpGet]
        public IActionResult CreateClient() => View(new SquareConnectionClientInput());

        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> CreateClient(SquareConnectionClientInput input)
        {
            if (!ModelState.IsValid) return View(input);
            var ct = HttpContext.RequestAborted;
            var name = input.Name.Trim();
            var email = input.OwnerEmail.Trim().ToLowerInvariant();
            if (await db.Brands.AnyAsync(x => x.Name == name && x.ContactEmail == email, ct))
            {
                ModelState.AddModelError(string.Empty, "An integration with this name and owner contact already exists. Open it from Client Setup.");
                return View(input);
            }
            var owner = await users.FindByEmailAsync(email);
            var now = DateTime.UtcNow;
            var brand = new Brand
            {
                Name = name, ContactEmail = email, Active = true, WhenCreatedUTC = now, WhenUpdatedUTC = now,
                Region = Regions.UK, Currency = CurrencyType.GBP,
                InitalSetupSytemType = shared.pipeline.fouth.com.Enums.CredentialTypes.SquareApi,
                BrandIntegrations = [new BrandIntegration { IntegrationType = IntegrationTypes.SquareToFourthPosSales, Active = true }]
            };
            if (owner?.EmailConfirmed == true)
                brand.ClientAccesses = [new ClientAccess
                {
                    Email = email, UserId = owner.Id, IsOwner = true, Active = true,
                    WhenCreatedUTC = now, WhenUpdatedUTC = now
                }];

            db.Brands.Add(brand);
            await db.SaveChangesAsync(ct);
            TempData["InviteSetup"] = owner?.EmailConfirmed == true
                ? "Integration created and assigned to the existing portal owner."
                : "Integration created. The owner email is recorded as a contact only; no portal account was created. This does not affect the merchant connection.";
            return RedirectToAction(nameof(Manage), new { brandId = brand.Id });
        }

        [HttpGet]
        public Task<IActionResult> Manage(int brandId) => FormAsync(new SquareConnectionInviteInput { BrandId = brandId });

        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> Issue(SquareConnectionInviteInput input)
        {
            var merchant = string.IsNullOrWhiteSpace(input.ExpectedMerchantId) ? null : input.ExpectedMerchantId.Trim();
            if (input.IncludeAttendance == null)
                ModelState.AddModelError(nameof(input.IncludeAttendance), "Choose the permissions before generating a code.");
            if (!ModelState.IsValid) return await FormAsync(input);
            var attendance = input.IncludeAttendance.Value;
            if (!attendance && await db.FourthWorkforceStoreConfigs.AnyAsync(x => x.Active && x.StoreIntegration.Active &&
                x.StoreIntegration.Store.Active && x.StoreIntegration.Store.BrandId == input.BrandId, HttpContext.RequestAborted))
            {
                ModelState.AddModelError(nameof(input.IncludeAttendance), "This integration has workforce mappings. Choose POS sales and worked hours.");
                return await FormAsync(input);
            }
            var application = await configuration.GetApplicationAsync(input.ApplicationId);
            if (!configuration.TryValidate(application, out _, out var error))
            {
                ModelState.AddModelError(string.Empty, error);
                return await FormAsync(input);
            }
            if (application.RedirectUri.Length > 500)
            {
                ModelState.AddModelError(string.Empty, "The callback URL is too long for connection invitations.");
                return await FormAsync(input);
            }
            var now = DateTime.UtcNow;
            var inventory = application.Environment == SquareOAuthEnvironment.Production;
            var code = await SquareConnectionInvites.IssueAsync(db, input.BrandId, application,
                attendance, merchant, now, HttpContext.RequestAborted, includeInventory: inventory);
            if (code == null)
            {
                ModelState.AddModelError(string.Empty, "This integration or application is unavailable, or the integration is already bound to a Square merchant.");
                return await FormAsync(input);
            }
            Response.Headers["Referrer-Policy"] = "no-referrer";
            return View("Issued", new SquareConnectionInviteIssued(input.BrandId, code, application.Environment,
                attendance, CustomerInvitationLifetime.EarliestExpiry(now),
                new Uri(new Uri(application.RedirectUri), "/square/connect").AbsoluteUri, inventory));
        }

        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> IssueInventoryUpgrade(int brandId)
        {
            var ct = HttpContext.RequestAborted;
            var credential = await FindUpgradeableAsync(brandId);
            var binding = SquareOAuthTokenMetadata.FromStoredValue(credential?.SupplimentalData2);
            var application = credential == null ? null : await configuration.GetApplicationAsync(binding.SquareOAuthApplicationId.Value);
            if (credential == null || !configuration.TryValidate(application, out _, out _) || application.RedirectUri.Length > 500)
            {
                ModelState.AddModelError(string.Empty, "There is no eligible Production Square connection to upgrade.");
                return await FormAsync(new SquareConnectionInviteInput { BrandId = brandId });
            }
            var attendance = binding.SquareScopes.Contains(SquareOAuthReadScopes.Timecards, StringComparer.Ordinal);
            var now = DateTime.UtcNow;
            var code = await SquareConnectionInvites.IssueAsync(db, brandId, application, attendance, binding.SquareMerchantId, now, ct,
                includeInventory: true, replacesCredentialId: credential.Id);
            if (code == null)
            {
                ModelState.AddModelError(string.Empty, "The existing Square connection changed. Reload the integration before issuing a code.");
                return await FormAsync(new SquareConnectionInviteInput { BrandId = brandId });
            }
            Response.Headers["Referrer-Policy"] = "no-referrer";
            return View("Issued", new SquareConnectionInviteIssued(brandId, code, application.Environment, attendance,
                CustomerInvitationLifetime.EarliestExpiry(now), new Uri(new Uri(application.RedirectUri), "/square/connect").AbsoluteUri, true, true));
        }

        private async Task<data.pipeline.fourth.com.Models.Credentials.BaseCredential> FindUpgradeableAsync(int brandId)
        {
            var active = await SquareWorkerOAuthProbe.BrandCredentials(db, brandId).AsNoTracking()
                .Where(x => x.Active).Take(2).ToListAsync(HttpContext.RequestAborted);
            if (active.Count != 1 || active[0].BaseEndpoint != SquareOAuthEnvironment.ProductionBaseUrl) return null;
            var binding = SquareOAuthTokenMetadata.FromStoredValue(active[0].SupplimentalData2);
            return binding?.SquareOAuthApplicationId is > 0 && binding.SquareEnvironment == SquareOAuthEnvironment.Production &&
                !string.IsNullOrWhiteSpace(binding.SquareMerchantId) && binding.SquareScopes is { Length: > 0 } &&
                !SquareOAuthReadScopes.HasInventory(binding.SquareScopes) ? active[0] : null;
        }

        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> Revoke(int brandId, int inviteId)
        {
            await SquareConnectionInvites.RevokeAsync(db, brandId, inviteId, DateTime.UtcNow, HttpContext.RequestAborted);
            return RedirectToAction(nameof(Manage), new { brandId });
        }

        private async Task<IActionResult> FormAsync(SquareConnectionInviteInput input)
        {
            var brand = await db.Brands.AsNoTracking().Where(x => x.Id == input.BrandId)
                .Select(x => new { x.Name, x.Active, x.ContactEmail }).SingleOrDefaultAsync();
            if (brand == null) return NotFound();
            ViewData["BrandName"] = brand.Name;
            ViewData["OwnerContact"] = brand.ContactEmail;
            ViewData["BrandActive"] = brand.Active;
            ViewData["CanUpgradeInventory"] = brand.Active && await FindUpgradeableAsync(input.BrandId) != null;
            var applications = await db.SquareOAuthApplications.AsNoTracking().Where(x => x.Active)
                .OrderBy(x => x.Environment == SquareOAuthEnvironment.Production ? 0 : 1).ThenBy(x => x.Name)
                .Select(x => new { x.Id, Name = x.Name + " – " + x.Environment }).ToListAsync();
            if (input.ApplicationId == 0 && applications.Count != 0) input.ApplicationId = applications[0].Id;
            ViewData["Applications"] = new SelectList(applications, "Id", "Name", input.ApplicationId);
            ViewData["Invites"] = await db.SquareConnectionInvites.AsNoTracking().Where(x => x.BrandId == input.BrandId)
                .OrderByDescending(x => x.Id).Take(10)
                .Select(x => new SquareConnectionInviteSummary(x.Id, x.ExpiresAtUtc, x.RedeemedAtUtc, x.RevokedAtUtc, x.CompletedAtUtc))
                .ToListAsync();
            return View("Manage", input);
        }
    }

    public sealed class SquareConnectionInviteInput
    {
        [Range(1, int.MaxValue)] public int BrandId { get; set; }
        [Range(1, int.MaxValue)] public int ApplicationId { get; set; }
        public bool? IncludeAttendance { get; set; }
        [StringLength(191)] public string ExpectedMerchantId { get; set; }
    }

    public sealed class SquareConnectionClientInput
    {
        [Required, StringLength(200)] public string Name { get; set; }
        [Required, EmailAddress, StringLength(256)] public string OwnerEmail { get; set; }
    }

    public sealed record SquareConnectionInviteIssued(int BrandId, string Code, string Environment,
        bool IncludeAttendance, DateTime ExpiresAtUtc, string PublicUrl, bool IncludeInventory = false, bool IsUpgrade = false);
    public sealed record SquareConnectionInviteSummary(int Id, DateTime ExpiresAtUtc, DateTime? RedeemedAtUtc, DateTime? RevokedAtUtc, DateTime? CompletedAtUtc = null);
}
