using System;
using System.Net;
using System.Net.Mail;
using System.Text;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace squareservice.pipeline.fourth.com.Services;

public static class BlankSkuEmail
{
    public static async Task ApplyAsync(MailMessage message, PipelineFailureAlert alert, FourthPipelineContext db, CancellationToken ct = default)
    {
        if (alert.DataType != "Catalogue" || alert.Catalogue is not { MissingSkus: > 0 } snapshot) return;
        static string H(string value) => WebUtility.HtmlEncode(value);
        var rows = new StringBuilder();
        foreach (var label in snapshot.MissingSkuExamples)
            rows.Append($"<div style='border-bottom:1px solid #dae1ea;padding:12px 0'>{H(label)}</div>");
        var extra = snapshot.MissingSkus - snapshot.MissingSkuExamples.Length;
        if (extra > 0) rows.Append($"<p>Plus {extra} more variations.</p>");
        var summary = (alert.Summary ?? snapshot.Describe(null)).ReplaceLineEndings("\n");
        var split = summary.IndexOf("\n\n", StringComparison.Ordinal);
        var details = split < 0 ? summary : summary[(split + 2)..];
        var html = $"""
            <div style="background:#f1f5fa;padding:16px;font:16px/1.5 Arial,sans-serif;color:#16253b">
            <div style="max-width:560px;margin:auto;background:white;border-radius:14px;overflow-wrap:anywhere">
            <div style="padding:18px 24px;background:#122640;color:white;border-radius:14px 14px 0 0"><b>Square → Fourth</b> &nbsp; / &nbsp; Catalogue check</div>
            <div style="padding:24px">
            <b style="color:#2159a8">{H(alert.BrandName)} &nbsp; / &nbsp; {H(alert.StoreName)}</b>
            <h1 style="font-size:26px;line-height:1.2;margin:14px 0">Missing SKUs <span style="color:#984200">({snapshot.MissingSkus})</span></h1>
            <p style="background:#fff4db;padding:14px;border-radius:8px">Open the Square Item Library and add the correct SKU to each variation below. Check with the store if a code is unclear.</p>
            <b>Product and variation</b>{rows}
            <h2 style="font-size:17px;margin-top:24px">Catalogue notes</h2>
            <div style="color:#475971;font-size:14px">{H(details).Replace("\n", "<br>")}</div>
            </div></div></div>
            """;
        message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(html, Encoding.UTF8, "text/html"));
        if (alert.BrandId is not > 0 || db == null) return;
        var emails = await db.BlankSkuRecipients.Where(r => r.BrandId == alert.BrandId && r.Enabled && r.Brand.Active)
            .Select(r => r.Email).ToListAsync(ct);
        foreach (var email in emails)
            if (MailAddress.TryCreate(email, out var address) && !message.To.Contains(address) && !message.Bcc.Contains(address))
                message.Bcc.Add(address);
    }
}
