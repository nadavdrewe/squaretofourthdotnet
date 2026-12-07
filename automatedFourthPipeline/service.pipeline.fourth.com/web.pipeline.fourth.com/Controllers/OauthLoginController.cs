using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using web.pipeline.fourth.com.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace web.pipeline.fourth.com.Controllers
{
    [Authorize]
    [EnableRateLimiting("square-oauth")]
    public class OauthLoginController : Controller
    {
        private readonly FourthPipelineContext _context;
        private readonly SquareOAuthConfigurationService _squareOAuthConfigurationService;
        private readonly ClientAccessService _access;
        private readonly SquareOAuthSecretStorage _secretStorage;

        public OauthLoginController(FourthPipelineContext context, SquareOAuthConfigurationService squareOAuthConfigurationService,
            ClientAccessService access, SquareOAuthSecretStorage secretStorage)
        {
            _context = context;
            _squareOAuthConfigurationService = squareOAuthConfigurationService;
            _access = access;
            _secretStorage = secretStorage;
        }

        [HttpGet]
        public async Task<IActionResult> Authorize(int? brandId)
        {
            ViewData["brandList"] = new SelectList(await _access.ManageableConnectionBrands(User)
                .Where(x => x.Active).OrderBy(x => x.Name).ToListAsync(), "Id", "Name", brandId);
            var applications = await _context.SquareOAuthApplications
                .Where(x => x.Active)
                .OrderBy(x => x.Environment)
                .ThenBy(x => x.Name)
                .Select(x => new { x.Id, DisplayName = x.Name + " - " + x.Environment })
                .ToListAsync();
            ViewData["squareApplicationList"] = new SelectList(applications, "Id", "DisplayName");
            ViewData["hasSquareApplications"] = applications.Count > 0;
            ViewData["InventoryReadPilot"] = _access.IsPlatformAdmin(User) && brandId is int selected &&
                _squareOAuthConfigurationService.GetInventoryReadPilot(selected) != null;
            return View("TryCiprianiAuth");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Authorize(int brandId, int squareOAuthApplicationId, bool includeAttendance = false,
            bool includeInventory = false)
        {
            var application = await _squareOAuthConfigurationService.GetApplicationAsync(squareOAuthApplicationId);
            if (!await _access.CanManageBrandConnectionAsync(User, brandId)) return Forbid();
            if (!_squareOAuthConfigurationService.TryValidate(application, out var settings, out var configurationError))
            {
                TempData["Error"] = configurationError;
                return RedirectToAction(nameof(Authorize));
            }
            var normalizedEnvironment = SquareOAuthEnvironment.Normalize(application.Environment);

            var brand = await _context.Brands.FirstOrDefaultAsync(x => x.Id == brandId && x.Active);
            if (brand == null)
            {
                TempData["Error"] = "Selected brand not found.";
                return RedirectToAction(nameof(Authorize));
            }

            var ct = HttpContext.RequestAborted;
            var existing = await SquareWorkerOAuthProbe.BrandCredentials(_context, brandId).AsNoTracking().Take(2).ToListAsync(ct);
            var current = existing.Count == 1 ? existing[0] : null;
            var binding = SquareOAuthTokenMetadata.FromStoredValue(current?.SupplimentalData2);
            if (!includeInventory && existing.Any(x => SquareOAuthReadScopes.HasInventory(
                    SquareOAuthTokenMetadata.FromStoredValue(x.SupplimentalData2)?.SquareScopes)))
                return Conflict("This connection includes Square inventory access. Ask a platform administrator to reconnect it without dropping permissions.");
            var pilot = includeInventory ? _squareOAuthConfigurationService.GetInventoryReadPilot(brandId) : null;
            if (includeInventory && (!_access.IsPlatformAdmin(User) || pilot == null ||
                normalizedEnvironment != SquareOAuthEnvironment.Production || !SquareMerchantStatusPolicy.IsBound(current, binding, application) ||
                binding.SquareMerchantId != pilot.MerchantId))
                return Forbid();
            if (includeInventory)
                includeAttendance |= binding.SquareScopes?.Contains("TIMECARDS_READ", StringComparer.Ordinal) == true;

            try { _secretStorage.RequireActiveKey(); }
            catch (InvalidOperationException)
            {
                return StatusCode(503, "Square connection storage is unavailable. Contact your integration administrator.");
            }

            var nonce = Guid.NewGuid().ToString("N");
            var scopes = SquareOAuthReadScopes.ForConsent(includeAttendance, includeInventory);
            var pendingAuthorization = new SquareOAuthPendingAuthorization
            {
                Nonce = nonce,
                Environment = normalizedEnvironment,
                Scopes = scopes,
                ExpectedMerchantId = pilot?.MerchantId,
                InventoryLocationId = pilot?.LocationId,
                SquareOAuthApplicationId = application.Id,
                CreatedAtUtc = DateTime.UtcNow
            };

            var credential = new BaseCredential
            {
                Active = false,
                ClientId = settings.ClientId,
                ClientSecret = null,
                BaseEndpoint = SquareOAuthEnvironment.GetBaseUrl(normalizedEnvironment),
                BrandId = brand.Id,
                CredentialType = shared.pipeline.fouth.com.Enums.CredentialTypes.SquareApi,
                WhenCreatedUTC = DateTime.UtcNow,
                WhenUpdatedUTC = DateTime.UtcNow,
                SupplimentalData1 = JsonSerializer.Serialize(pendingAuthorization)
            };
            if (!await SquareOAuthAuthorizationPersistence.CreatePendingAsync(_context, credential, ct))
            {
                TempData["Error"] = "The selected brand is no longer available.";
                return RedirectToAction(nameof(Authorize));
            }

            var state = $"{credential.Id}_{nonce}";
            var query = QueryString.Create(new[]
            {
                new KeyValuePair<string, string>("client_id", settings.ClientId),
                new KeyValuePair<string, string>("scope", string.Join(" ", scopes)),
                new KeyValuePair<string, string>("state", state)
            });
            if (normalizedEnvironment == SquareOAuthEnvironment.Production)
            {
                query = query.Add("session", "false");
            }

            return Redirect($"{SquareOAuthEnvironment.GetBaseUrl(normalizedEnvironment)}/oauth2/authorize{query}");
        }
    }
}
