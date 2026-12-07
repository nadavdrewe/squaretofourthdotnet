using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using web.pipeline.fourth.com.Models;

namespace web.pipeline.fourth.com.Controllers
{
    [Authorize]
    public class ClientSetupController : Controller
    {
        private readonly FourthPipelineContext _context;
        private readonly web.pipeline.fourth.com.Services.ClientAccessService _access;

        public ClientSetupController(FourthPipelineContext context, web.pipeline.fourth.com.Services.ClientAccessService access)
        {
            _context = context;
            _access = access;
        }

        public async Task<IActionResult> Index(string oauth, int? brandId, bool includeArchived = false)
        {
            var isAdmin = _access.IsPlatformAdmin(User);
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var ownedBrands = isAdmin || userId == null ? Array.Empty<int>() :
                await _context.ClientAccesses.Where(x => x.Active && x.IsOwner && x.UserId == userId)
                    .Select(x => x.BrandId).ToArrayAsync();
            ViewData["IncludeArchived"] = isAdmin && includeArchived;
            var brands = await (await _access.AccessibleBrandsAsync(User))
                .Where(x => x.Active || (isAdmin && includeArchived))
                .AsNoTracking()
                .Include(x => x.Stores)
                .Include(x => x.BrandIntegrations)
                .Include(x => x.BrandCredentials)
                .OrderBy(x => x.Name)
                .ToListAsync();

            var model = new ClientSetupDashboardViewModel
            {
                IsPlatformAdmin = isAdmin,
                Clients = brands.Select(brand => new ClientSetupClientViewModel
                {
                    BrandId = brand.Id,
                    BrandName = brand.Name,
                    PortalContact = brand.ContactEmail,
                    Active = brand.Active,
                    CanManageSquareConnection = isAdmin || ownedBrands.Contains(brand.Id),
                    StoreCount = brand.Stores.Count,
                    IntegrationCount = brand.BrandIntegrations.Count(x => x.Active),
                    SquareConnections = brand.BrandCredentials
                        .Where(x => x.StoreId == null && x.CredentialType == shared.pipeline.fouth.com.Enums.CredentialTypes.SquareApi)
                        .OrderByDescending(x => x.Active)
                        .ThenByDescending(x => x.Id)
                        .Select(x =>
                        {
                            var metadata = SquareOAuthTokenMetadata.FromStoredValue(x.SupplimentalData2);
                            return new ClientSetupSquareConnectionViewModel
                            {
                                CredentialId = x.Id,
                                ConsentStartedUtc = x.WhenCreatedUTC,
                                Environment = metadata?.GetEnvironment(x.BaseEndpoint) ?? SquareOAuthEnvironment.GetEnvironmentFromBaseUrl(x.BaseEndpoint),
                                Active = x.Active,
                                Status = x.Active ?
                                    (DateTimeOffset.TryParse(metadata?.SquareAccessTokenExpiresAt, out var expiry) && expiry <= DateTimeOffset.UtcNow
                                        ? "Stored token expired" : string.IsNullOrWhiteSpace(metadata?.SquareMerchantId) ? "Seller not verified" : "Linked") :
                                    x.SupplimentalData1 == SquareOAuthAuthorizationPersistence.DisconnectedState
                                        ? "Disconnected locally" : x.SupplimentalData1 == SquareOAuthRevocationPersistence.RevokedState
                                            ? "Revoked at Square" : "Inactive",
                                MerchantId = metadata?.SquareMerchantId,
                                LastUpdatedUtc = x.WhenUpdatedUTC,
                                ExpiresAt = metadata?.SquareAccessTokenExpiresAt
                            };
                        })
                        .ToList()
                }).ToList()
            };

            ViewData["OAuthStatus"] = oauth == "connected" && brandId.HasValue
                ? "Square connection saved and verified."
                : null;
            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DisconnectSquare(int brandId, int credentialId)
        {
            if (!await _access.CanManageBrandConnectionAsync(User, brandId)) return Forbid();
            if (!await SquareOAuthAuthorizationPersistence.DisconnectLocallyAsync(_context, brandId, credentialId))
                return Conflict("The connection changed. Reload Client Setup before disconnecting.");
            TempData["Success"] = "Square disconnected locally. To revoke the app's authorisation at Square, manage connected apps in Square.";
            return RedirectToAction(nameof(Index));
        }
    }
}
