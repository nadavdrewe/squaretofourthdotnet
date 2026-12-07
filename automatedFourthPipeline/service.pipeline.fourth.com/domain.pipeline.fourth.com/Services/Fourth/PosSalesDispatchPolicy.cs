namespace domain.pipeline.fourth.com.Services.Fourth
{
    public static class PosSalesDispatchPolicy
    {
        // A null result only makes the scheduled run eligible for further
        // reconciliation and dispatch checks. It is not a delivery approval.
        public static string PreviewStatus(bool recoveryPreview, string overrideStartUtc,
            string overrideEndUtc, bool uploadsEnabled, bool storeEnabled, bool refundReviewHeld = false)
        {
            if (recoveryPreview) return "RecoveryPreview";
            if (!string.IsNullOrWhiteSpace(overrideStartUtc) || !string.IsNullOrWhiteSpace(overrideEndUtc))
                return "OverridePreview";
            if (refundReviewHeld) return "Held";
            return uploadsEnabled && storeEnabled ? null : "Generated";
        }
    }
}
