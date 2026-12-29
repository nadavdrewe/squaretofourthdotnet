using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using web.pipeline.fourth.com.Services;

namespace web.pipeline.fourth.com.Controllers
{
    [AllowAnonymous]
    [Route("square/connect")]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public sealed class SquareConnectController(FourthPipelineContext db, SquareOAuthConfigurationService configuration,
        SquareOAuthSecretStorage storage) : Controller
    {
        private const string SuccessCookie = "__Host-SquareConnectComplete";

        [HttpGet("")]
        public IActionResult Index() => View();

        [HttpPost("")]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting("public-onboarding")]
        public async Task<IActionResult> Index([FromForm] string code)
        {
            Response.Headers["Referrer-Policy"] = "no-referrer";
            var ct = HttpContext.RequestAborted;
            var hash = SquareConnectionInvites.CodeHash(code);
            if (hash == null) return CodeError("Enter the 32-character Square connection code. Copy only the code, not the page address.");
            var now = DateTime.UtcNow;
            var invite = await db.SquareConnectionInvites.AsNoTracking()
                .Where(x => x.CodeHash == hash)
                .Select(x => new { x.Id, x.ApplicationId, x.ExpiresAtUtc, x.RedeemedAtUtc, x.RevokedAtUtc, x.CompletedAtUtc }).SingleOrDefaultAsync(ct);
            if (invite == null) return CodeError("That code was not recognised. Copy the code from the latest Square connection invitation.");
            if (invite.CompletedAtUtc.HasValue) return CodeError("This code was already used to connect Square. No further sign-in is needed.");
            if (invite.RevokedAtUtc.HasValue) return CodeError("This code was replaced or cancelled. Use the latest invitation, not an earlier one.");
            if (invite.ExpiresAtUtc <= now) return CodeError("This code has expired. Ask your administrator to generate a new Square connection invitation.");
            if (invite.RedeemedAtUtc is DateTime started && started > now.Subtract(SquareConnectionInvites.AttemptLifetime))
            {
                var remaining = (int)Math.Ceiling((started.Add(SquareConnectionInvites.AttemptLifetime) - now).TotalMinutes);
                return CodeError($"This code has already started a Square sign-in. Continue in the original Square tab, or try the same code again in {remaining} minute(s) if the tab was lost.");
            }
            var app = await configuration.GetApplicationAsync(invite.ApplicationId);
            if (!configuration.TryValidate(app, out var settings, out _)) return StatusCode(503, "Square onboarding is unavailable. Your code has not been used. Contact your integration administrator.");
            try { storage.RequireActiveKey(); }
            catch (InvalidOperationException) { return StatusCode(503, "Square connection storage is unavailable. Contact your integration administrator."); }

            var binding = SquareConnectionInvites.NewBrowserBinding();
            var (credential, pending) = await SquareConnectionInvites.RedeemAsync(db, invite.Id, hash, app, binding, now, ct);
            if (credential == null) return CodeError("This invitation cannot start a connection right now. If another tab just continued to Square, wait for that attempt to finish or time out. If you already approved access, ask your administrator to check the connection.");
            Response.Cookies.Append(SquareConnectionInvites.CookieName(credential.Id), binding, new CookieOptions
            {
                HttpOnly = true, Secure = true, Path = "/", SameSite = SameSiteMode.Lax, MaxAge = SquareConnectionInvites.AttemptLifetime
            });
            var parameters = QueryString.Create(new[]
            {
                new KeyValuePair<string, string>("client_id", settings.ClientId),
                new KeyValuePair<string, string>("scope", string.Join(" ", pending.Scopes)),
                new KeyValuePair<string, string>("state", $"{credential.Id}_{pending.Nonce}")
            });
            if (pending.Environment == SquareOAuthEnvironment.Production) parameters = parameters.Add("session", "false");
            return Redirect($"{SquareOAuthEnvironment.GetBaseUrl(pending.Environment)}/oauth2/authorize{parameters}");
        }

        [HttpGet("complete")]
        public IActionResult Complete()
        {
            if (Request.Cookies[SuccessCookie] != "1") return RedirectToAction(nameof(Index));
            Response.Cookies.Delete(SuccessCookie, CompletionCookie());
            return View();
        }

        internal static void SetCompletionCookie(HttpResponse response) => response.Cookies.Append(SuccessCookie, "1", CompletionCookie());

        private static CookieOptions CompletionCookie() => new()
        {
            HttpOnly = true, Secure = true, Path = "/", SameSite = SameSiteMode.Lax, MaxAge = TimeSpan.FromMinutes(2)
        };

        private IActionResult CodeError(string message)
        {
            ModelState.AddModelError(string.Empty, message);
            return View(nameof(Index));
        }
    }
}
