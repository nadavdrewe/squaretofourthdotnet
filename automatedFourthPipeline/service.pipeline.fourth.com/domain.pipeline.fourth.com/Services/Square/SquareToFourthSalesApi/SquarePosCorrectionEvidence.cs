using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using com.fourth.pipeline.pos;
using com.fourth.pipeline.pos.Services.SalesApi;
using CsvHelper;

namespace domain.pipeline.fourth.com.Services.Square
{
    public sealed record PosCorrectionRowDifference(string TransactionId, string Difference);
    public sealed record PosCorrectionEvidence(string PriorSha256, string CandidateSha256, DateOnly TradingDate,
        int Unchanged, int Added, int Missing, int Changed, int IdentityReview, IReadOnlyList<PosCorrectionRowDifference> Sample);

    public static class SquarePosCorrectionEvidence
    {
        private sealed record Snapshot(PosGatewayGroupManifest Scope, string Unit, string[] Headers, Dictionary<string, Row> Rows);
        private sealed record Row(string[] Fields, string Identity, string Centre);

        public static PosCorrectionEvidence Compare(string expectedPriorSha256, byte[] prior, byte[] candidate)
        {
            if (prior == null || candidate == null || prior.Length >= FourthPosGatewayClient.MaxCsvBytesExclusive ||
                candidate.Length >= FourthPosGatewayClient.MaxCsvBytesExclusive)
                throw new InvalidDataException("Comparison requires two non-empty, bounded POS CSVs.");
            var priorHash = Convert.ToHexString(SHA256.HashData(prior));
            if (!string.Equals(priorHash, expectedPriorSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The prior CSV does not match the recorded dispatch hash.");
            var candidateHash = Convert.ToHexString(SHA256.HashData(candidate));
            var before = Read(prior);
            var after = Read(candidate);
            if (!before.Headers.SequenceEqual(after.Headers, StringComparer.Ordinal) ||
                before.Scope.SiteCode != after.Scope.SiteCode || before.Scope.TradingDate != after.Scope.TradingDate ||
                before.Unit != after.Unit || !before.Scope.RevenueCentreCodes.SequenceEqual(after.Scope.RevenueCentreCodes, StringComparer.Ordinal))
                throw new InvalidDataException("Correction comparison requires the same schema, site, Unit ID, revenue centres and trading date.");

            var oldIdsByIdentity = before.Rows.Where(x => x.Value.Identity != null)
                .ToLookup(x => x.Value.Identity, x => x.Key, StringComparer.Ordinal);
            var newIdsByIdentity = after.Rows.Where(x => x.Value.Identity != null)
                .ToLookup(x => x.Value.Identity, x => x.Key, StringComparer.Ordinal);
            var unchanged = 0;
            var added = 0;
            var missing = 0;
            var changed = 0;
            var review = 0;
            var sample = new List<PosCorrectionRowDifference>();
            foreach (var id in before.Rows.Keys.Union(after.Rows.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                before.Rows.TryGetValue(id, out var old);
                after.Rows.TryGetValue(id, out var next);
                string difference;
                if (next == null) { missing++; difference = "Missing"; }
                else if (old == null)
                {
                    added++;
                    var possiblyMoved = next.Identity != null && oldIdsByIdentity.Contains(next.Identity);
                    if (possiblyMoved) review++;
                    difference = possiblyMoved ? "AddedWithPriorIdentity" : "Added";
                }
                else if (old.Fields.SequenceEqual(next.Fields, StringComparer.Ordinal)) { unchanged++; continue; }
                else
                {
                    changed++;
                    var sourceUnproven = old.Identity == null || old.Identity != next.Identity || old.Centre != next.Centre ||
                        oldIdsByIdentity[old.Identity].Count() != 1 || newIdsByIdentity[next.Identity].Count() != 1;
                    if (sourceUnproven) review++;
                    difference = sourceUnproven ? "ChangedIdentityUnproven" : "Changed";
                }
                if (sample.Count < 50) sample.Add(new(id, difference));
            }
            return new(priorHash, candidateHash, before.Scope.TradingDate, unchanged, added, missing, changed, review, sample);
        }

        private static Snapshot Read(byte[] payload)
        {
            if (SquarePosCsvStructure.Check(payload).Count > 0)
                throw new InvalidDataException("A POS CSV has incomplete or conflicting check structure.");
            var text = Encoding.UTF8.GetString(payload);
            using var groups = new StringReader(text);
            var scope = PosGatewayGroupManifest.Read(groups);
            using var csv = new CsvReader(new StringReader(text), CultureInfo.InvariantCulture);
            csv.Read();
            csv.ReadHeader();
            var header = csv.HeaderRecord;
            foreach (var field in new[] { "UnitId", "SalesItemGUID", "SalesItemPLU", "DeductionCode" })
                if (!header.Contains(field, StringComparer.Ordinal))
                    throw new InvalidDataException("A POS CSV lacks fields required to compare transaction identity.");
            var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
            string unit = null;
            while (csv.Read())
            {
                var rowUnit = csv.GetField("UnitId");
                if (unit != null && rowUnit != unit)
                    throw new InvalidDataException("A POS CSV contains multiple Unit IDs.");
                unit = rowUnit;
                var check = csv.GetField("CheckCode");
                var type = csv.GetField("TransactionTypeCode");
                var line = csv.GetField("SalesItemGUID");
                // Checkout tender rows do not carry a payment ID. Do not assume a
                // changed tender at the same ordinal is the same source payment.
                var identity = type == TransactionTypeCodes.TAB_OPEN || type == TransactionTypeCodes.TAB_CLOSE
                    ? System.Text.Json.JsonSerializer.Serialize(new[] { check, type })
                    : type == TransactionTypeCodes.TENDER || string.IsNullOrWhiteSpace(line) ? null :
                        System.Text.Json.JsonSerializer.Serialize(new[] { check, type, line, csv.GetField("SalesItemPLU"),
                            csv.GetField("DeductionCode") });
                rows.Add(csv.GetField("TransactionId"), new(csv.Parser.Record.ToArray(), identity, csv.GetField("RevenueCentreCode")));
            }
            return new(scope, unit, header, rows);
        }
    }
}
