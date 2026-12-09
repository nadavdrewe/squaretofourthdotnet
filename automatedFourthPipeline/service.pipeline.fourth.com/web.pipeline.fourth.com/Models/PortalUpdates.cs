using System;
using System.Collections.Generic;

namespace web.pipeline.fourth.com.Models;

/// <summary>Public-facing release notes. Add the newest entries first; keep client and operational details out.</summary>
public static class PortalUpdates
{
    public sealed record Entry(DateOnly Date, string Area, string Title, string Description);

    public static IReadOnlyList<Entry> Latest { get; } = Array.AsReadOnly(new[]
    {
        new Entry(new DateOnly(2026, 12, 9), "Reconciliation", "See what matches at a glance",
            "Compare Square sales with the exact Fourth CSV. A green result means they match; a red result shows what needs checking. An open trading day is marked as provisional."),
        new Entry(new DateOnly(2026, 12, 9), "CSV safeguards", "Held files are clearly marked",
            "A file that needs review shows HOLD on the download button and in its filename. A failed Square report check stays red until a new check passes."),
        new Entry(new DateOnly(2026, 12, 9), "Sales exports", "VAT on paid modifiers",
            "When Square confirms a single standard VAT rate and the split can be verified, the export allocates VAT across the item and paid modifiers without changing Square’s total."),
        new Entry(new DateOnly(2026, 12, 7), "Refund previews", "Refunds don’t resend the original sale",
            "A later-day refund gets its own check on the refund date. The preview records the reversal against the original payment method without including the original sale again."),
        new Entry(new DateOnly(2026, 12, 7), "Trading days", "Sales follow each store’s trading hours",
            "Set a trading-day cutover per store so late-night sales land on the right day. The portal uses UK local time, including clock changes.")
    });
}
