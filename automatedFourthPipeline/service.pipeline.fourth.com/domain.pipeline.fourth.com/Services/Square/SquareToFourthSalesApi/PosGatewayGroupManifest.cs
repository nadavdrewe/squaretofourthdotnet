using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using com.fourth.pipeline.pos;
using CsvHelper;
using CsvHelper.Configuration;

namespace domain.pipeline.fourth.com.Services.Square
{
    public sealed record PosGatewayGroup(string MajorGroup, string FamilyGroup);
    public sealed record PosGatewayGroupManifest(string SiteCode, DateOnly TradingDate,
        IReadOnlyList<string> RevenueCentreCodes, IReadOnlyList<PosGatewayGroup> Groups, int UnclassifiedRows)
    {
        public static PosGatewayGroupManifest Read(TextReader reader)
        {
            using var csv = new CsvReader(reader, new CsvConfiguration(CultureInfo.InvariantCulture)
            {
                DetectColumnCountChanges = true,
                ExceptionMessagesContainRawData = false
            }, leaveOpen: true);
            if (!csv.Read()) throw new InvalidDataException("Sales CSV has no header.");
            csv.ReadHeader();
            foreach (var field in new[] { "SiteLocationCode", "TradingDate", "RevenueCentreCode",
                         "TransactionTypeCode", "MajorGroupDesc", "FamilyGroupDesc" })
                if (csv.HeaderRecord.Count(x => x == field) != 1)
                    throw new InvalidDataException("Sales CSV has a missing or duplicate group report column.");

            string site = null;
            DateOnly day = default;
            var centres = new SortedSet<string>(StringComparer.Ordinal);
            var groups = new HashSet<PosGatewayGroup>();
            var unclassified = 0;
            while (csv.Read())
            {
                var rowSite = csv.GetField("SiteLocationCode");
                var centre = csv.GetField("RevenueCentreCode");
                if (string.IsNullOrWhiteSpace(rowSite) || string.IsNullOrWhiteSpace(centre) ||
                    !DateOnly.TryParseExact(csv.GetField("TradingDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var rowDay) || (site != null && (rowSite != site || rowDay != day)))
                    throw new InvalidDataException("Group report requires one site and one trading date, with explicit revenue centre codes.");
                site = rowSite;
                day = rowDay;
                centres.Add(centre);

                var type = csv.GetField("TransactionTypeCode");
                if (type != TransactionTypeCodes.SALES_ITEM && type != TransactionTypeCodes.MODIFIER_ITEM &&
                    type != TransactionTypeCodes.DISC_ITEM && type != TransactionTypeCodes.SERVICE_CHARGE &&
                    type is not ("VOID_ITEM" or "VOID_ERROR")) continue;
                var major = csv.GetField("MajorGroupDesc");
                var family = csv.GetField("FamilyGroupDesc");
                if (string.IsNullOrWhiteSpace(major) || string.IsNullOrWhiteSpace(family) ||
                    major == SquareSalesCategory.Unclassified || family == SquareSalesCategory.Unclassified)
                {
                    unclassified++;
                    continue;
                }
                groups.Add(new PosGatewayGroup(major, family));
            }
            if (site == null) throw new InvalidDataException("Sales CSV has no transaction rows.");
            return new PosGatewayGroupManifest(site, day, centres.ToArray(),
                groups.OrderBy(x => x.MajorGroup, StringComparer.Ordinal).ThenBy(x => x.FamilyGroup, StringComparer.Ordinal).ToArray(),
                unclassified);
        }
    }
}
