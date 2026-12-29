using System.Collections.Generic;
using System.Linq;
using domain.pipeline.fourth.com.Services.Fourth;
using domain.pipeline.fourth.com.Services.Square;

namespace squareservice.pipeline.fourth.com.Services
{
    public sealed record SalesAlertNotice(string Status, string Summary);

    public static class SalesAlertPolicy
    {
        public static string MissingProducts(IEnumerable<string> descriptions)
        {
            var names = descriptions.Select(SquarePosCsvStructure.ProductLabel).Distinct().Take(11).ToArray();
            return names.Length == 0 ? "" : " Missing product codes: " + string.Join("; ", names.Take(10)) +
                (names.Length > 10 ? "; more in the held file." : ".") +
                " Confirm the codes for the original sale before rerunning the full store/day.";
        }

        public static bool AlertOnZero(string storeSetting, string defaultSetting) =>
            bool.TryParse(storeSetting, out var store) ? store : !bool.TryParse(defaultSetting, out var global) || global;

        public static bool AlertOnWindow(bool recovery, bool overridden, bool production, bool verified, bool uploadRequested) =>
            !recovery && !overridden && production && (verified || uploadRequested);

        public static SalesAlertNotice EmptySource(int unmatchedCompletedPayments, bool alertOnZero) =>
            unmatchedCompletedPayments > 0
                ? new("CompletedPaymentsWithoutSalesRows", "Square has completed payments without eligible sales rows. No file was sent.")
                : alertOnZero ? new("NoSales", "Square returned no eligible sales for the closed trading day. No file was sent.") : null;

        public static SalesAlertNotice ZeroNet(decimal? netTenders, bool alertOnZero) =>
            alertOnZero && netTenders == 0
                ? new("ZeroNetTenders", "The closed-day CSV has zero net tenders. Review whether this is expected.") : null;

        public static SalesAlertNotice Preview(bool reconciled, bool refundsHeld, bool approvalMissing,
            decimal? netTenders, bool alertOnZero)
        {
            if (refundsHeld) return new("RefundEvidenceHeld", "Refund evidence is incomplete or still needs review. No file was sent.");
            if (!reconciled) return new("ReconciliationMismatch", "Square and CSV totals or row-level details do not match. No file was sent.");
            if (approvalMissing) return new("DeliveryNotApproved", "Delivery was requested but no valid approved route was found. No file was sent.");
            return ZeroNet(netTenders, alertOnZero);
        }

        public static SalesAlertNotice DispatchHold(PosSalesClaim claim) =>
            claim.ExistingStatus == "FileReceived" && claim.Evidence?.Comparison == "ExactPayloadReplay" &&
                claim.Evidence.DestinationChanged == false
                ? null // The duplicate guard is doing its job.
                : new("DispatchHeld", "An earlier or conflicting submission prevents sending. Review the ledger; do not resend blindly.");
    }
}
