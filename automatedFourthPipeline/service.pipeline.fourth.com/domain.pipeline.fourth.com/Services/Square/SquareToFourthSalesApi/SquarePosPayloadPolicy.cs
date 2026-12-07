using System;
using System.Collections.Generic;
using System.Linq;
using com.fourth.pipeline.pos.Services.SalesApi;

namespace domain.pipeline.fourth.com.Services.Square
{
    // An empty list is local payload readiness only, never vendor acceptance.
    public static class SquarePosPayloadPolicy
    {
        public static IReadOnlyList<string> Review(SquareTenderReport tenders, SquareSalesDetailReport details,
            PosGatewayGroupManifest groups, long payloadBytes, FourthSalesExportContext destination, DateOnly day,
            IReadOnlyList<string> structuralHolds, bool isUkPoundPayload)
        {
            var holds = new List<string>();
            if (!tenders.Passed) holds.Add("TenderReconciliation");
            if (!details.Passed) holds.Add("DetailReconciliation");
            if (tenders.RefundTenders > 0) holds.Add("RefundFormatNotApproved");
            if (payloadBytes <= 0 || payloadBytes >= FourthPosGatewayClient.MaxCsvBytesExclusive)
                holds.Add("FileSize");
            if (groups == null || groups.SiteCode != destination.SiteLocationCode || groups.TradingDate != day ||
                !groups.RevenueCentreCodes.SequenceEqual(new[] { destination.RevenueCentreCode }, StringComparer.Ordinal))
                holds.Add("PayloadScope");
            if (groups != null && (groups.UnclassifiedRows > 0 || groups.Groups.Count == 0))
                holds.Add("GroupClassification");
            if (!isUkPoundPayload) holds.Add("UkCurrencyScope");
            holds.AddRange(structuralHolds);
            return holds;
        }
    }
}
