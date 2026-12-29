using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using domain.pipeline.fourth.com.Services.Square;

namespace squareservice.pipeline.fourth.com.Services;

// Advisory only. The last emailed catalogue is never a list of permitted groups,
// a source for CSV fields, or evidence of Fourth's mapping.
public sealed record SquareGroupSnapshot(Guid ScopeId, string[] Groups, int MissingGroups, int MissingSkus)
{
    public string[] MissingSkuExamples { get; init; } = [];
    public string MissingSkuFingerprint { get; init; }

    public static SquareGroupSnapshot Capture(int brand, int integration, string seller, string location,
        SquareBrandSalesDataset catalog)
    {
        if (catalog == null || catalog.HistoricalLookupOnly || catalog.allItems == null || catalog.allCategories == null ||
            string.IsNullOrWhiteSpace(seller) || string.IsNullOrWhiteSpace(location)) return null;

        bool Present(bool? all, IEnumerable<string> present, IEnumerable<string> absent) =>
            all == false ? present?.Contains(location) == true : absent?.Contains(location) != true;

        var names = new SortedSet<string>(StringComparer.Ordinal);
        var noSku = new List<(string Id, string Label)>();
        int missing = 0;
        foreach (var item in catalog.allItems)
        {
            if (item.IsDeleted == true || item.ItemData?.IsArchived == true ||
                !Present(item.PresentAtAllLocations, item.PresentAtLocationIds, item.AbsentAtLocationIds)) continue;
            var name = SquareSalesCategory.Resolve(item.ItemData, catalog.allCategories);
            foreach (var entry in item.ItemData?.Variations ?? [])
            {
                if (!entry.IsItemVariation) continue;
                var v = entry.AsItemVariation();
                if (v.IsDeleted == true || v.ItemVariationData?.Sellable == false ||
                    !Present(v.PresentAtAllLocations, v.PresentAtLocationIds, v.AbsentAtLocationIds)) continue;
                if (name == SquareSalesCategory.Unclassified) missing++;
                else names.Add(name);
                if (string.IsNullOrWhiteSpace(v.ItemVariationData?.Sku))
                    noSku.Add((v.Id, SquarePosCsvStructure.ProductLabel(
                        $"{item.ItemData.Name} - {v.ItemVariationData?.Name}".Trim(' ', '-'))));
            }
        }
        var key = JsonSerializer.SerializeToUtf8Bytes(new { scope = "square-groups", brand, integration, seller, location });
        var gaps = noSku.OrderBy(x => x.Label, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal)
            .Select(x => new { x.Id, x.Label }).ToArray();
        return new(new Guid(SHA256.HashData(key).AsSpan(0, 16)), names.ToArray(), missing, gaps.Length)
        {
            MissingSkuExamples = gaps.Take(20).Select(x => x.Label).ToArray(),
            MissingSkuFingerprint = gaps.Length == 0 ? null :
                Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(gaps)))
        };
    }

    public bool Matches(SquareGroupSnapshot prior) => prior != null && ScopeId == prior.ScopeId &&
        MissingGroups == prior.MissingGroups && MissingSkus == prior.MissingSkus &&
        MissingSkuFingerprint == prior.MissingSkuFingerprint && Groups.SequenceEqual(prior.Groups, StringComparer.Ordinal);

    public string AlertTitle => MissingSkus > 0
        ? $"Blank Square SKUs: {MissingSkus} affected" : "Square catalogue update";

    public string Describe(SquareGroupSnapshot prior)
    {
        var lines = new StringBuilder();
        void List(string title, IEnumerable<string> values)
        {
            var names = values.ToArray();
            if (names.Length == 0) return;
            lines.AppendLine($"{title} ({names.Length}):");
            foreach (var name in names)
                lines.AppendLine(" - " + new string(name.Select(c => char.IsControl(c) ? ' ' : c).ToArray()));
        }
        if (MissingSkus > 0)
        {
            lines.AppendLine($"Please check {MissingSkus} sellable variation(s) with blank SKUs. Ask the store to confirm the correct SKUs in Square.");
            List("Missing Square SKUs", MissingSkuExamples);
            if (MissingSkus > MissingSkuExamples.Length)
                lines.AppendLine($"Additional variations without a SKU: {MissingSkus - MissingSkuExamples.Length}.");
            lines.AppendLine();
        }
        if (prior == null) List("Initial Square major groups", Groups);
        else
        {
            List("Added in Square", Groups.Except(prior.Groups, StringComparer.Ordinal));
            List("No longer in the active Square catalogue", prior.Groups.Except(Groups, StringComparer.Ordinal));
        }
        lines.AppendLine($"Sellable variations without a resolved group: {MissingGroups}. Without a SKU: {MissingSkus}.");
        lines.Append("Advisory only. Fourth and the customer own mappings. Notify Fourth of changes. This notice does not change delivery or confirm import.");
        return lines.ToString();
    }
}
