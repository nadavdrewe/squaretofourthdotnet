using System;
using System.Net.Http;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using web.pipeline.fourth.com.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Square;
using web.pipeline.fourth.com.Models;

namespace web.pipeline.fourth.com.Controllers
{
    [AllowAnonymous]
    [EnableRateLimiting("square-oauth")]
    [Route("oauthredirect")]
    [ApiController]
    public class OauthRedirectController : ControllerBase
    {
        private readonly FourthPipelineContext _context;
        private readonly SquareOAuthTokenService _squareOAuthTokenService;
        private readonly SquareOAuthConfigurationService _squareOAuthConfigurationService;
        private readonly SquareOAuthSecretStorage _secretStorage;
        private readonly SquareOAuthGrantValidator _grantValidator;

        public OauthRedirectController(
            FourthPipelineContext context,
            SquareOAuthTokenService squareOAuthTokenService,
            SquareOAuthConfigurationService squareOAuthConfigurationService,
            SquareOAuthSecretStorage secretStorage,
            SquareOAuthGrantValidator grantValidator)
        {
            _squareOAuthTokenService = squareOAuthTokenService;
            _context = context;
            _squareOAuthConfigurationService = squareOAuthConfigurationService;
            _secretStorage = secretStorage;
            _grantValidator = grantValidator;
        }

        [HttpGet]
        [Route("accept")]
        public async Task<IActionResult> Accept(string code, string response_type, string state, string error)
        {
            Response.Headers.CacheControl = "no-store";
            Response.Headers["Referrer-Policy"] = "no-referrer";
            if (Request.Query["code"].Count > 1 || Request.Query["state"].Count > 1 ||
                Request.Query["error"].Count > 1)
                return BadRequest("Square returned an ambiguous authorization callback. Start the authorization again.");

            if (!string.IsNullOrEmpty(error))
            {
                return BadRequest("Square authorization was cancelled or failed. If you used a connection code, return to /square/connect and retry with the same unexpired code after 10 minutes from the start of your last attempt.");
            }

            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state))
            {
                return BadRequest("Square did not return an authorization code and state parameter.");
            }

            var parts = state.Split('_', 2);
            if (parts.Length != 2 || !int.TryParse(parts[0], out var credentialId))
            {
                return BadRequest("Invalid state parameter.");
            }

            var credential = await _context.CredentialsPool.AsNoTracking().FirstOrDefaultAsync(x => x.Id == credentialId);
            if (!SquareOAuthAuthorizationPersistence.MatchesPending(credential, parts[1], DateTime.UtcNow, out var pendingAuthorization))
                return BadRequest("Square authorization state is invalid, expired, or already used. Start it again.");
            var cookieName = SquareConnectionInvites.CookieName(credentialId);
            if (!SquareConnectionInvites.MatchesBrowser(pendingAuthorization, Request.Cookies[cookieName]))
                return BadRequest("Open the Square callback in the same browser that started the connection.");

            var applicationId = pendingAuthorization.SquareOAuthApplicationId.Value;
            var environment = pendingAuthorization.Environment;
            var application = await _squareOAuthConfigurationService.GetApplicationAsync(applicationId);
            if (!_squareOAuthConfigurationService.TryValidate(application, out var settings, out _) ||
                application.Environment != environment || settings.ClientId != credential.ClientId)
                return BadRequest("The selected Square OAuth application changed or is no longer available. Start authorization again.");
            var inventory = SquareOAuthReadScopes.HasInventory(pendingAuthorization.Scopes);
            if (inventory && environment != SquareOAuthEnvironment.Production)
                return BadRequest("Square inventory authorization requires a Production connection.");
            if (inventory && !pendingAuthorization.InviteId.HasValue)
            {
                var pilot = _squareOAuthConfigurationService.GetInventoryReadPilot(credential.BrandId.Value);
                if (environment != SquareOAuthEnvironment.Production || pilot == null ||
                    pilot.MerchantId != pendingAuthorization.ExpectedMerchantId || pilot.LocationId != pendingAuthorization.InventoryLocationId)
                    return BadRequest("This Square inventory authorization is no longer available. The existing connection was not changed.");
            }

            try
            {
                _secretStorage.RequireActiveKey();
            }
            catch (InvalidOperationException)
            {
                return StatusCode(503, "Square connection storage is unavailable. Contact your integration administrator.");
            }
            if (!await SquareOAuthAuthorizationPersistence.TryClaimAsync(_context, credential, parts[1], DateTime.UtcNow))
                return BadRequest("Square authorization is expired, already used, or no longer available. Start it again.");
            if (pendingAuthorization.InviteId.HasValue)
                Response.Cookies.Delete(cookieName, new CookieOptions { Secure = true, HttpOnly = true, Path = "/", SameSite = SameSiteMode.Lax });

            ObtainTokenResponse result;
            string[] verifiedScopes;
            try
            {
                result = await _squareOAuthTokenService.GetSquareOauthAccessToken(
                    settings.ClientId,
                    settings.ClientSecret,
                    code,
                    settings.RedirectUri,
                    environment,
                    HttpContext.RequestAborted);

                if (pendingAuthorization.ExpectedMerchantId is string expected &&
                    !string.Equals(expected, result?.MerchantId, StringComparison.Ordinal))
                    return Conflict("The selected Square merchant does not match this authorization. The existing connection was not changed.");
                var inventoryLocation = pendingAuthorization.InventoryLocationId;
                if (inventory && pendingAuthorization.InviteId.HasValue)
                    inventoryLocation = await _grantValidator.ResolveInventoryLocationAsync(result, HttpContext.RequestAborted);
                verifiedScopes = await _grantValidator.CheckAsync(environment, settings.ClientId, result,
                    pendingAuthorization.Scopes, HttpContext.RequestAborted, inventory ? inventoryLocation : null);
                if (inventory)
                    await _grantValidator.RequireInventoryReadAsync(result.AccessToken, inventoryLocation, HttpContext.RequestAborted);
            }
            catch (SquareWorkerProbeRejectedException ex)
            {
                return StatusCode(502, ex.Message + " The existing connection was not changed.");
            }
            catch (InvalidOperationException)
            {
                return StatusCode(502, "Square rejected the authorization code. Start the authorization again.");
            }
            catch (Exception ex) when (ex is SquareException or HttpRequestException or TaskCanceledException)
            {
                return StatusCode(502, "Square issued a token, but the connection test failed. Start the authorization again.");
            }

            var activation = await SquareOAuthAuthorizationPersistence.ActivateAsync(_context, credential.Id,
                credential.BrandId.Value, applicationId, settings.ClientId, environment, verifiedScopes, result,
                storage: _secretStorage, connectionInviteId: pendingAuthorization.InviteId);
            if (activation == SquareOAuthActivationOutcome.DifferentSellerOrEnvironment)
                return Conflict("This brand already belongs to a different Square seller or environment. The existing connection was not changed.");
            if (activation != SquareOAuthActivationOutcome.Connected)
                return Conflict("A newer connection was saved or this authorization is no longer available. Start it again if needed.");
            if (pendingAuthorization.InviteId.HasValue)
            {
                SquareConnectController.SetCompletionCookie(Response);
                return RedirectToAction("Complete", "SquareConnect");
            }
            return RedirectToAction("Index", "ClientSetup", new { oauth = "connected", brandId = credential.BrandId });
        }
    }
}
