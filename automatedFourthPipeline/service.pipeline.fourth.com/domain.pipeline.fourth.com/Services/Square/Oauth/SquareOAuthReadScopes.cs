using System;
using System.Collections.Generic;
using System.Linq;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    public enum SquareAttendanceReadMode { Disabled, MissingTimecardConsent, LegacyPreview, Normalized }

    public static class SquareOAuthReadScopes
    {
        private const string Timecards = "TIMECARDS_READ";
        public const string Inventory = "INVENTORY_READ";
        private static readonly string[] Sales =
            ["MERCHANT_PROFILE_READ", "ORDERS_READ", "PAYMENTS_READ", "ITEMS_READ", "EMPLOYEES_READ"];

        public static string[] ForConsent(bool includeAttendance, bool includeInventory = false) => (includeAttendance, includeInventory) switch
        {
            (true, true) => [.. Sales, Timecards, Inventory],
            (true, false) => [.. Sales, Timecards],
            (false, true) => [.. Sales, Inventory],
            _ => [.. Sales]
        };

        public static bool HasInventory(IEnumerable<string> scopes) => scopes?.Contains(Inventory, StringComparer.Ordinal) == true;

        internal static string[] ExpectedFrom(IEnumerable<string> selected) =>
            ForConsent(selected?.Contains(Timecards, StringComparer.Ordinal) == true, HasInventory(selected));

        public static string[] MissingSalesScopes(IEnumerable<string> granted)
        {
            var scopes = new HashSet<string>(granted ?? Array.Empty<string>(), StringComparer.Ordinal);
            return Sales.Where(x => !scopes.Contains(x)).ToArray();
        }

        public static SquareAttendanceReadMode AttendanceMode(bool normalizedEnabled, bool legacyPreviewEnabled,
            SquareOAuthTokenMetadata metadata)
        {
            if (!normalizedEnabled && !legacyPreviewEnabled) return SquareAttendanceReadMode.Disabled;
            // Stored consent metadata describes the last requested permissions; it
            // cannot replace Square's enforcement of the actual token's permissions.
            if (metadata?.SquareScopes?.Contains(Timecards, StringComparer.Ordinal) != true)
                return SquareAttendanceReadMode.MissingTimecardConsent;
            return normalizedEnabled ? SquareAttendanceReadMode.Normalized : SquareAttendanceReadMode.LegacyPreview;
        }
    }
}
