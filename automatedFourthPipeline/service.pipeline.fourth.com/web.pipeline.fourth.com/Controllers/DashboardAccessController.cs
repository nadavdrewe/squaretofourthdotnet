using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using web.pipeline.fourth.com.Services;

namespace web.pipeline.fourth.com.Controllers;

public interface IDashboardSquareLogin
{
    Task<string> VerifyCodeAsync(DashboardSquareAccess app, string code, CancellationToken ct);
}

public sealed class DashboardSquareLogin(SquareOAuthTokenService tokens) : IDashboardSquareLogin
{
    public async Task<string> VerifyCodeAsync(DashboardSquareAccess app, string code, CancellationToken ct)
    {
        var grant = await tokens.GetSquareOauthAccessToken(app.AppId, app.Secret, code, app.RedirectUri, SquareOAuthEnvironment.Production, ct);
        var status = await SquareOAuthGrantValidator.RetrieveStatusAsync(SquareOAuthEnvironment.ProductionBaseUrl, grant.AccessToken, ct);
        return DashboardSquareAccess.Verified(app.AppId, grant.MerchantId, status, DateTimeOffset.UtcNow) ? grant.MerchantId : null;
    }
}

[AllowAnonymous, EnableRateLimiting("square-oauth"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("dashboard-access")]
public sealed class DashboardAccessController(DashboardSquareAccess app, DashboardLoginStates states, IDashboardSquareLogin square) : Controller
{
    private const string Correlation = "__Host-SquareToFourth.ViewerStart";
    private static CookieOptions Options() => new() { Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/", IsEssential = true };
    [HttpGet("")]
    public IActionResult Login() => View("Login");

    [HttpPost("start"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Start(CancellationToken ct)
    {
        if (!await app.ConfiguredAsync(ct)) return Message("Dashboard sign-in is not configured yet. Your sales connection is unaffected.", 503);
        await HttpContext.SignOutAsync(DashboardSquareAccess.Scheme);
        var attempt = states.Create();
        var options = Options();
        options.MaxAge = TimeSpan.FromMinutes(10);
        Response.Cookies.Append(Correlation, attempt.Browser, options);
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return Redirect(SquareOAuthEnvironment.ProductionBaseUrl + "/oauth2/authorize?client_id=" + Uri.EscapeDataString(app.AppId) +
            "&scope=" + DashboardSquareAccess.Scope + "&session=false&state=" + attempt.State);
    }

    [HttpGet("callback")]
    public async Task<IActionResult> Callback(CancellationToken ct)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        var q = Request.Query;
        if (q["state"].Count != 1 || !states.Consume(q["state"][0], Request.Cookies[Correlation]))
            return Message("This sign-in has expired or belongs to a different browser. Start again below.", 400);
        Response.Cookies.Delete(Correlation, Options());
        if (q.ContainsKey("error") || q.ContainsKey("error_description") || q["code"].Count != 1 || string.IsNullOrWhiteSpace(q["code"][0]))
            return Message("Square sign-in was not completed. You can try again.", 400);
        if (!await app.ConfiguredAsync(ct)) return Message("Dashboard sign-in is unavailable.", 503);
        string seller;
        try { seller = await square.VerifyCodeAsync(app, q["code"][0], ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return Message("Square could not verify this sign-in. Please try again.", 502); }
        var brand = await app.BrandAsync(seller, ct);
        if (brand == null) return Message("This Square business does not have a verified dashboard connection. Check which business you signed in to.", 403);
        var identity = new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "square-viewer:" + seller), new Claim(DashboardSquareAccess.MerchantClaim, seller),
            new Claim(DashboardSquareAccess.BrandClaim, brand.Value.ToString(CultureInfo.InvariantCulture)),
            new Claim("viewer:app", app.AppId) }, DashboardSquareAccess.Scheme);
        await HttpContext.SignInAsync(DashboardSquareAccess.Scheme, new ClaimsPrincipal(identity),
            new AuthenticationProperties { IsPersistent = false, AllowRefresh = false, ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(30) });
        return RedirectToAction("Index", "NightlySales");
    }

    private IActionResult Message(string message, int status)
    {
        Response.StatusCode = status;
        ViewData["Notice"] = message;
        return View("Login");
    }
}
