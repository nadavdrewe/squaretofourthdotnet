using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using com.fourth.pipeline.pos;
using CsvHelper;
using CsvHelper.Configuration;

namespace domain.pipeline.fourth.com.Services.Square
{
    /// <summary>Validate structural invariants on the emitted CSV, independently of Square money reconciliation.</summary>
    public static class SquarePosCsvStructure
    {
        public const string MissingProductCode = "MissingProductCode";

        public static string ProductLabel(string description) => string.IsNullOrWhiteSpace(description)
            ? "(unnamed item)"
            : new string(description.Take(100).Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();

        public static bool NeedsCode(string type) => type == TransactionTypeCodes.SALES_ITEM ||
            type == TransactionTypeCodes.DISC_ITEM || type == TransactionTypeCodes.MODIFIER_ITEM ||
            type == TransactionTypeCodes.VOID_ITEM || type == TransactionTypeCodes.VOID_ERROR;

        public static IReadOnlyList<string> Check(byte[] bytes) => Check(bytes, refundOnly: false);

        public static IReadOnlyList<string> CheckRefundOnly(byte[] bytes) => Check(bytes, refundOnly: true);

        private static IReadOnlyList<string> Check(byte[] bytes, bool refundOnly)
        {
            if (bytes == null || bytes.Length == 0 || bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble))
                return new[] { "CsvEncodingOrEmpty" };
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                using var text = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
                using var csv = new CsvReader(text, new CsvConfiguration(CultureInfo.InvariantCulture)
                {
                    DetectColumnCountChanges = true,
                    ExceptionMessagesContainRawData = false
                });
                if (!csv.Read()) return new[] { "CsvEncodingOrEmpty" };
                csv.ReadHeader();
                var headers = csv.HeaderRecord;
                if (headers.Distinct(StringComparer.Ordinal).Count() != headers.Length ||
                    new[] { "TransactionId", "CheckCode", "Time", "RecordActivityCode", "TransactionTypeCode",
                        "TransactionStartEnd", "TenderTypeCode" }.Any(h => !headers.Contains(h, StringComparer.Ordinal)))
                    return new[] { "CsvHeaders" };
                if (refundOnly && new[] { "TenderAmount", "PrevTransactionCode" }.Any(h => !headers.Contains(h, StringComparer.Ordinal)))
                    return new[] { "CsvHeaders" };

                var holds = new SortedSet<string>(StringComparer.Ordinal);
                var hasPlu = headers.Contains("SalesItemPLU", StringComparer.Ordinal);
                var ids = new HashSet<string>(StringComparer.Ordinal);
                var checks = new Dictionary<string, (int LastActivity, bool Closed)>(StringComparer.Ordinal);
                var refunds = new Dictionary<string, (int Voids, int Tenders)>(StringComparer.Ordinal);
                var rows = 0;
                while (csv.Read())
                {
                    rows++;
                    var id = csv.GetField("TransactionId");
                    if (string.IsNullOrWhiteSpace(id) || !ids.Add(id)) holds.Add("TransactionIdentity");
                    if (csv.Parser.Record.Any(field => field.Length > 255)) holds.Add("CsvFieldLength");
                    if (!TimeOnly.TryParseExact(csv.GetField("Time"), "HH:mm:ss", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out _)) holds.Add("RowTime");

                    var type = csv.GetField("TransactionTypeCode");
                    if (NeedsCode(type) && (!hasPlu || string.IsNullOrWhiteSpace(csv.GetField("SalesItemPLU"))))
                        holds.Add(MissingProductCode);
                    var check = csv.GetField("CheckCode");
                    if (string.IsNullOrWhiteSpace(check)) { holds.Add("CheckStructure"); continue; }
                    if (refundOnly)
                    {
                        var counts = refunds.GetValueOrDefault(check);
                        if (type == TransactionTypeCodes.VOID_ITEM || type == TransactionTypeCodes.VOID_ERROR)
                            counts.Voids++;
                        else if (type == TransactionTypeCodes.TENDER)
                        {
                            counts.Tenders++;
                            if (csv.GetField("TenderTypeCode") is not ("CASH" or "CARD") ||
                                !decimal.TryParse(csv.GetField("TenderAmount"), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) ||
                                amount >= 0)
                                holds.Add("RefundOnlyTender");
                        }
                        else if (type != TransactionTypeCodes.TAB_OPEN && type != TransactionTypeCodes.TAB_CLOSE)
                            holds.Add("RefundOnlyUnexpectedRow");
                        if (!string.IsNullOrEmpty(csv.GetField("PrevTransactionCode")))
                            holds.Add("RefundOnlyOriginalCheckReference");
                        refunds[check] = counts;
                    }
                    // Legacy refund tenders are excluded only from general sales-file sequence checks.
                    else if (type == TransactionTypeCodes.TENDER && csv.GetField("TenderTypeCode").EndsWith("_REFUND", StringComparison.Ordinal))
                        continue;

                    if (!int.TryParse(csv.GetField("RecordActivityCode"), NumberStyles.None, CultureInfo.InvariantCulture,
                        out var activity) || activity <= 0) { holds.Add("CheckSequence"); continue; }
                    var starts = type == TransactionTypeCodes.TAB_OPEN;
                    var closes = type == TransactionTypeCodes.TAB_CLOSE;
                    var marker = csv.GetField("TransactionStartEnd");
                    var exists = checks.TryGetValue(check, out var previous);
                    if (marker != (starts ? TransactionStartEndCodes.Start :
                        closes ? TransactionStartEndCodes.End : TransactionStartEndCodes.None) ||
                        starts == exists || previous.Closed) holds.Add("CheckStructure");
                    if (activity != (long)previous.LastActivity + 1) holds.Add("CheckSequence");
                    checks[check] = (activity, closes || previous.Closed);
                }
                if (rows == 0) holds.Add("CsvEncodingOrEmpty");
                if (checks.Values.Any(x => !x.Closed)) holds.Add("CheckStructure");
                if (refunds.Values.Any(x => x.Voids == 0 || x.Tenders != 1)) holds.Add("RefundOnlyCheck");
                return holds.ToArray();
            }
            catch (DecoderFallbackException) { return new[] { "CsvEncodingOrEmpty" }; }
            catch (CsvHelperException) { return new[] { "CsvMalformed" }; }
        }
    }
}
