using System;
using System.Linq;
using System.Net.Mail;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace web.pipeline.fourth.com.Controllers;

[Authorize(Roles = "Administrator")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class BlankSkuRecipientsController(FourthPipelineContext db) : Controller
{
    public record Page(Brand[] Brands, Brand Selected, BlankSkuRecipient[] Recipients);

    [HttpGet]
    public async Task<IActionResult> Index(int? brandId)
    {
        var brands = await db.Brands.AsNoTracking().OrderBy(b => b.Name).ToArrayAsync();
        var selected = brands.FirstOrDefault(b => b.Id == brandId);
        if (brandId.HasValue && selected == null) return NotFound();
        BlankSkuRecipient[] rows = selected == null ? [] : await db.BlankSkuRecipients.AsNoTracking()
            .Where(r => r.BrandId == selected.Id).OrderBy(r => r.Email).ToArrayAsync();
        return View(new Page(brands, selected, rows));
    }

    private IActionResult Return(int brandId, string message, bool error = false)
    {
        TempData[error ? "SkuError" : "SkuSuccess"] = message;
        return RedirectToAction(nameof(Index), new { brandId });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(int brandId, int? recipientId, string email, string originalEmail)
    {
        if (!ModelState.IsValid || !await db.Brands.AnyAsync(b => b.Id == brandId)) return BadRequest();
        email = email?.Trim();
        if (string.IsNullOrEmpty(email) || email.Length > 254 || email.Any(char.IsControl) ||
            !MailAddress.TryCreate(email, out var parsed) || parsed.Address != email || !parsed.Host.Contains('.'))
            return Return(brandId, "Enter a single email address, without a display name.", true);
        const string duplicate = "That address is already on this brand’s list.";
        if (await db.BlankSkuRecipients.AnyAsync(r => r.BrandId == brandId && r.Id != recipientId &&
            r.Email.ToUpper() == email.ToUpper())) return Return(brandId, duplicate, true);
        try
        {
            if (recipientId == null)
            {
                db.BlankSkuRecipients.Add(new() { BrandId = brandId, Email = email, Enabled = false });
                await db.SaveChangesAsync();
                return Return(brandId, "Recipient added. Enable the address when you’re ready.");
            }
            if (email == originalEmail) return Return(brandId, "No changes made.");
            var changed = await db.BlankSkuRecipients
                .Where(r => r.BrandId == brandId && r.Id == recipientId && r.Email == originalEmail)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Email, email).SetProperty(r => r.Enabled, false));
            if (changed != 1) return Return(brandId, "Recipient changed or unavailable. Check the list and try again.", true);
            return Return(brandId, "Address updated. Review it before enabling alerts.");
        }
        catch (Exception ex) when ((ex.GetBaseException() as Microsoft.Data.SqlClient.SqlException)?.Number is 2601 or 2627)
        {
            return Return(brandId, duplicate, true);
        }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetEnabled(int brandId, int recipientId, string originalEmail, bool? enabled)
    {
        if (!ModelState.IsValid || enabled == null || string.IsNullOrWhiteSpace(originalEmail)) return BadRequest();
        var value = enabled.Value;
        var changed = await db.BlankSkuRecipients
            .Where(r => r.BrandId == brandId && r.Id == recipientId && r.Email == originalEmail && (!value || r.Brand.Active))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Enabled, value));
        if (changed != 1) return Return(brandId, "Recipient changed or brand inactive. Check the list and try again.", true);
        return Return(brandId, value ? "Recipient enabled." : "Recipient disabled.");
    }
}
