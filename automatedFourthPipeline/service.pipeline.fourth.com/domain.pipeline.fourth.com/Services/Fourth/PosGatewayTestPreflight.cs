using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using com.fourth.pipeline.pos;
using com.fourth.pipeline.pos.Services.SalesApi;
using CsvHelper;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;

namespace domain.pipeline.fourth.com.Services.Fourth
{
    public sealed record PosGatewayTestRequest(int BrandId, int StoreIntegrationId, string CsvPath, string ExpectedSha256 = null,
        string ReviewedMappingSha256 = null, DateOnly? ReviewedDate = null)
    {
        public const string Command = "--check-pos-gateway-test-config";

        public static bool TryParse(string[] args, out PosGatewayTestRequest request)
        {
            request = null;
            if (args.Length is not (3 or 4 or 6 or 9) || args[0] != Command ||
                !int.TryParse(args[1], out var brand) || brand <= 0 ||
                !int.TryParse(args[2], out var store) || store <= 0 ||
                (args.Length >= 4 && string.IsNullOrWhiteSpace(args[3])) ||
                (args.Length >= 6 && (args[4] != "--expected-sha256" || !IsSha256(args[5]))))
                return false;
            DateOnly? reviewedDate = null;
            if (args.Length == 9)
            {
                if (args[6] != "--reviewed-scope" || !IsSha256(args[7]) ||
                    !DateOnly.TryParseExact(args[8], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    return false;
                reviewedDate = date;
            }
            request = new(brand, store, args.Length >= 4 ? args[3] : null, args.Length >= 6 ? args[5] : null,
                args.Length == 9 ? args[7] : null, reviewedDate);
            return true;
        }

        internal static bool IsSha256(string value) => value?.Length == 64 && value.All(char.IsAsciiHexDigit);
    }

    public sealed record PosGatewayTestPreflightResult(string PayloadSha256 = null, DateOnly? TradingDate = null,
        bool ReviewedScopeMatched = false);

    /// <summary>Local validation only: no scheduler, provider requests, or database writes.</summary>
    public static class PosGatewayTestPreflight
    {
        public static async Task<PosGatewayTestPreflightResult> CheckAsync(FourthPipelineContext db, PosGatewayTestRequest request,
            SquareOAuthSecretStorage secrets, CancellationToken ct = default)
        {
            if (request.ExpectedSha256 != null && (string.IsNullOrWhiteSpace(request.CsvPath) ||
                !PosGatewayTestRequest.IsSha256(request.ExpectedSha256)))
                throw new ArgumentException("An expected SHA-256 requires a CSV and exactly 64 hexadecimal digits.");
            if ((request.ReviewedMappingSha256 != null || request.ReviewedDate.HasValue) &&
                (request.ExpectedSha256 == null || !PosGatewayTestRequest.IsSha256(request.ReviewedMappingSha256) || !request.ReviewedDate.HasValue))
                throw new ArgumentException("Reviewed scope requires a file digest, mapping digest and trading date.");
            var scoped = PosGatewayConnections.ScopedStores(db).Where(x => x.Id == request.StoreIntegrationId &&
                x.Store.BrandId == request.BrandId && x.Active && x.Store.Active && x.Store.Brand.Active);
            var row = await db.PosGatewayConnections.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Environment == PosGatewayConnections.Test && scoped.Any(s => s.Id == x.StoreIntegrationId), ct);
            var mapping = row == null ? null : await PosGatewayConnections.ReadMappingAsync(db, request.BrandId,
                request.StoreIntegrationId, ct);
            if (mapping == null || mapping.Destination.SiteLocationCode != row.SiteLocationCode)
                throw new SquareWorkerProbeRejectedException("No staged Test connection matches the active store and confirmed Fourth mapping.");
            if (request.ReviewedMappingSha256 != null &&
                !mapping.Sha256.Equals(request.ReviewedMappingSha256, StringComparison.OrdinalIgnoreCase))
                throw new SquareWorkerProbeRejectedException("The current store mapping does not match the reviewed preview mapping.");
            if (row.Enabled || row.ApprovalReference != null || row.ApprovedAtUtc != null || row.ApprovedMappingSha256 != null)
                throw new SquareWorkerProbeRejectedException("Restage the Test connection with no scheduled delivery approval.");

            _ = PosGatewayConnections.CreateClient(row);
            if (string.IsNullOrWhiteSpace(row.Username) ||
                string.IsNullOrWhiteSpace(secrets.OpenPosGatewayPassword(request.BrandId, row)))
                throw new SquareWorkerProbeRejectedException("The Test connection credentials are incomplete.");
            if (request.CsvPath == null) return new();

            await using var file = new FileStream(request.CsvPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length <= 0 || file.Length >= FourthPosGatewayClient.MaxCsvBytesExclusive)
                throw new SquareWorkerProbeRejectedException("The test CSV must be non-empty and below the gateway size limit.");
            var exact = new byte[(int)file.Length];
            await file.ReadExactlyAsync(exact, ct);
            if (file.ReadByte() != -1)
                throw new SquareWorkerProbeRejectedException("The test CSV changed while being read.");
            var hash = Convert.ToHexString(SHA256.HashData(exact));
            if (request.ExpectedSha256 != null && !hash.Equals(request.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new SquareWorkerProbeRejectedException("The test CSV does not match the reviewed preview SHA-256.");
            var date = ValidatePayload(exact, mapping.Destination);
            if (request.ReviewedDate.HasValue && date != request.ReviewedDate.Value)
                throw new SquareWorkerProbeRejectedException("The test CSV does not match the reviewed trading date.");
            return new(hash, date, request.ReviewedDate.HasValue);
        }

        private static DateOnly ValidatePayload(byte[] bytes, FourthSalesExportContext target)
        {
            if (bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble))
                throw new SquareWorkerProbeRejectedException("The test CSV must use UTF-8 without a BOM.");
            var text = new UTF8Encoding(false, true).GetString(bytes);
            using var groupReader = new StringReader(text);
            var groups = PosGatewayGroupManifest.Read(groupReader);
            if (groups.SiteCode != target.SiteLocationCode ||
                !groups.RevenueCentreCodes.SequenceEqual(new[] { target.RevenueCentreCode }, StringComparer.Ordinal) ||
                groups.UnclassifiedRows != 0 || groups.Groups.Count == 0)
                throw new SquareWorkerProbeRejectedException("The test CSV has a destination mismatch or unresolved groups.");

            using var csv = new CsvReader(new StringReader(text), CultureInfo.InvariantCulture);
            csv.Read();
            csv.ReadHeader();
            foreach (var name in new[] { "UnitId", "TenderTypeCode", "TenderAmount", "PricePaid", "Currency" })
                if (csv.HeaderRecord.Count(x => x == name) != 1)
                    throw new SquareWorkerProbeRejectedException("The test CSV is missing required routing or money fields.");
            var checks = new Dictionary<string, (decimal Items, decimal Charges, decimal Tenders, decimal ClosePaid, decimal CloseTender)>(StringComparer.Ordinal);
            while (csv.Read())
            {
                var type = csv.GetField("TransactionTypeCode");
                if (csv.GetField("UnitId") != target.UnitId)
                    throw new SquareWorkerProbeRejectedException("The test CSV Unit ID does not match the selected store.");
                if (type != TransactionTypeCodes.TAB_OPEN && csv.GetField("Currency") != "GBP")
                    throw new SquareWorkerProbeRejectedException("Fourth sales testing is UK-only and requires GBP rows.");
                if (type == TransactionTypeCodes.VOID_ITEM || type == TransactionTypeCodes.VOID_ERROR ||
                    (type == TransactionTypeCodes.TENDER &&
                    (csv.GetField("TenderTypeCode").EndsWith("_REFUND", StringComparison.OrdinalIgnoreCase) ||
                        csv.GetField<decimal>("TenderAmount") < 0)))
                    throw new SquareWorkerProbeRejectedException("The test CSV contains unapproved refund rows.");
                var checkId = csv.GetField("CheckCode");
                checks.TryGetValue(checkId, out var check);
                if (type == TransactionTypeCodes.SALES_ITEM || type == TransactionTypeCodes.MODIFIER_ITEM)
                    check.Items += csv.GetField<decimal>("PricePaid");
                else if (type == TransactionTypeCodes.SERVICE_CHARGE)
                    check.Charges += csv.GetField<decimal>("TenderAmount");
                else if (type == TransactionTypeCodes.TENDER)
                    check.Tenders += csv.GetField<decimal>("TenderAmount");
                else if (type == TransactionTypeCodes.TAB_CLOSE)
                {
                    check.ClosePaid = csv.GetField<decimal>("PricePaid");
                    check.CloseTender = csv.GetField<decimal>("TenderAmount");
                }
                checks[checkId] = check;
            }
            if (SquarePosCsvStructure.Check(bytes).Count > 0)
                throw new SquareWorkerProbeRejectedException("The test CSV does not pass the transaction identity and check structure checks.");
            // Our Square feed includes tips and service charges in collected tenders;
            // Fourth also supports a different convention, which this feed does not use.
            if (checks.Values.Any(x => x.ClosePaid != x.Items || x.CloseTender != x.ClosePaid || x.Tenders != x.ClosePaid + x.Charges))
                throw new SquareWorkerProbeRejectedException("The test CSV does not balance item, closing, charge and tender totals for every check.");
            return groups.TradingDate;
        }
    }
}
