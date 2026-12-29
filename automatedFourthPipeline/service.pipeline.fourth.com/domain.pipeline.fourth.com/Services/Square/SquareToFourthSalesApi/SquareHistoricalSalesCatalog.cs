using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Square;

namespace domain.pipeline.fourth.com.Services.Square
{
    internal sealed record SquareSaleProduct(CatalogObjectItemVariation Variation, string Group);

    internal sealed class SquareHistoricalSalesCatalog(string token, string origin, HttpClient http = null)
    {
        private static readonly HttpClient SquareHttp = new(new HttpClientHandler { AllowAutoRedirect = false });
        private const int MaxHistoricalKeys = 256;
        private readonly Dictionary<(string Id, long Version), JsonElement> _verifiedObjects = new();
        private readonly Dictionary<(string Id, long Version), SquareSaleProduct> _products = new();
        internal static readonly SquareSaleProduct Unclassified = new(null, SquareSalesCategory.Unclassified);

        internal async Task PrepareAsync(SquareLocationSalesDataset location, SquareBrandSalesDataset current, CancellationToken ct)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            var attempts = 0;
            foreach (var line in location.orders.SelectMany(o => o.LineItems ?? Array.Empty<OrderLineItem>()))
            {
                ct.ThrowIfCancellationRequested();
                if (line?.CatalogVersion is not > 0 || string.IsNullOrWhiteSpace(line.CatalogObjectId))
                    continue;
                var key = (line.CatalogObjectId, line.CatalogVersion.Value);
                if (location.SaleProducts.ContainsKey(key))
                    continue;
                if (_products.TryGetValue(key, out var cached))
                {
                    location.SaleProducts[key] = cached;
                    continue;
                }
                var present = FindCurrent(line, current, requireHistoricalProof: true);
                if (present != null && !string.IsNullOrWhiteSpace(present.Variation.ItemVariationData.Sku))
                {
                    location.SaleProducts[key] = present;
                    continue;
                }
                if (attempts >= MaxHistoricalKeys || limit.IsCancellationRequested)
                    continue; // A missing versioned result renders unclassified and holds the file.
                attempts++;
                try
                {
                    // A list response can omit SKU. Only fill that one field from the
                    // identical sold variation revision, never from today's replacement.
                    if (present != null)
                    {
                        var variation = await ReadAsync(key.Item1, key.Item2, "ITEM_VARIATION", limit.Token);
                        var data = Object(variation, "item_variation_data");
                        var original = present.Variation.ItemVariationData;
                        var sku = String(data, "sku");
                        if (!string.IsNullOrWhiteSpace(sku) && String(data, "item_id") == original.ItemId &&
                            variation.GetProperty("version").GetInt64() == key.Item2)
                            present = present with { Variation = present.Variation with
                                { ItemVariationData = original with { Sku = sku } } };
                        location.SaleProducts[key] = present;
                        continue;
                    }
                    var correction = current?.CategoryCorrection;
                    if (correction == null || string.IsNullOrWhiteSpace(correction.MerchantId) ||
                        string.IsNullOrWhiteSpace(correction.LocationId) || correction.MerchantId != location.Location?.MerchantId ||
                        correction.LocationId != location.Location?.Id || correction.VariationId != key.Item1 || correction.Version != key.Item2)
                        correction = null;
                    var restored = await RestoreAsync(key.Item1, key.Item2, correction, limit.Token);
                    location.SaleProducts[key] = restored;
                    if (restored != Unclassified && correction == null)
                        _products[key] = restored;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException or OperationCanceledException)
                {
                    ct.ThrowIfCancellationRequested();
                    location.SaleProducts[key] = present ?? Unclassified;
                }
            }
        }

        internal static SquareSaleProduct FromPrepared(OrderLineItem line, SquareLocationSalesDataset location, SquareBrandSalesDataset current)
        {
            if (line?.CatalogVersion is > 0 && !string.IsNullOrWhiteSpace(line.CatalogObjectId))
                return location.SaleProducts.TryGetValue((line.CatalogObjectId, line.CatalogVersion.Value), out var product)
                    ? product : FindCurrent(line, current, requireHistoricalProof: true) ?? Unclassified;
            return FindCurrent(line, current, requireHistoricalProof: false) ?? Unclassified;
        }

        private static SquareSaleProduct FindCurrent(OrderLineItem line, SquareBrandSalesDataset current, bool requireHistoricalProof)
        {
            if (string.IsNullOrWhiteSpace(line?.CatalogObjectId)) return null;
            var variation = One(current?.allProductVariations, v => v.Id == line.CatalogObjectId && v.IsDeleted != true);
            var parentId = variation?.ItemVariationData?.ItemId;
            if (string.IsNullOrWhiteSpace(parentId))
                return requireHistoricalProof ? null : new(variation, SquareSalesCategory.Unclassified);
            var parent = One(current?.allItems, i => i.Id == parentId && i.IsDeleted != true);
            var id = SquareSalesCategory.CategoryId(parent?.ItemData);
            if (string.IsNullOrWhiteSpace(id))
                return requireHistoricalProof ? null : new(variation, SquareSalesCategory.Unclassified);
            var category = One(current?.allCategories, c => c.Id == id && c.IsDeleted != true);
            if (requireHistoricalProof && (variation.Version != line.CatalogVersion ||
                parent?.Version is not > 0 || parent.Version > line.CatalogVersion ||
                category?.Version is not > 0 || category.Version > line.CatalogVersion))
                return null;
            var group = SquareSalesCategory.Resolve(parent?.ItemData, current?.allCategories);
            return requireHistoricalProof && group == SquareSalesCategory.Unclassified ? null : new(variation, group);
        }

        private async Task<SquareSaleProduct> RestoreAsync(string variationId, long version,
            SquareHistoricalCategoryCorrection correction, CancellationToken ct)
        {
            var variation = await ReadAsync(variationId, version, "ITEM_VARIATION", ct);
            var data = Object(variation, "item_variation_data");
            var parentId = String(data, "item_id");
            if (string.IsNullOrWhiteSpace(parentId)) return Unclassified;
            var item = await ReadAsync(parentId, version, "ITEM", ct);
            var itemData = Object(item, "item_data");
            var categoryId = String(Object(itemData, "reporting_category"), "id");
            if (string.IsNullOrWhiteSpace(categoryId)) categoryId = String(itemData, "category_id");
            if (string.IsNullOrWhiteSpace(categoryId) && itemData.ValueKind == JsonValueKind.Object &&
                itemData.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array)
            {
                var ids = categories.EnumerateArray().Select(c => String(c, "id"))
                    .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).Take(2).ToArray();
                if (ids.Length == 1) categoryId = ids[0];
            }
            string group;
            if (string.IsNullOrWhiteSpace(categoryId))
            {
                // Never substitute for a failed read, conflicting categories, a different SKU or a newer version.
                if (correction == null || correction.ItemId != parentId || string.IsNullOrWhiteSpace(correction.Sku) ||
                    correction.Sku != String(data, "sku") || variation.GetProperty("version").GetInt64() != version ||
                    itemData.ValueKind != JsonValueKind.Object || itemData.TryGetProperty("reporting_category", out _) ||
                    itemData.TryGetProperty("category_id", out _) ||
                    (itemData.TryGetProperty("categories", out var existing) &&
                        (existing.ValueKind != JsonValueKind.Array || existing.GetArrayLength() != 0))) return Unclassified;
                group = correction.Group;
            }
            else
            {
                var category = await ReadAsync(categoryId, version, "CATEGORY", ct);
                group = String(Object(category, "category_data"), "name");
            }
            if (string.IsNullOrWhiteSpace(group) || group == SquareSalesCategory.Unclassified) return Unclassified;
            return new(new CatalogObjectItemVariation { Id = variationId,
                ItemVariationData = new CatalogItemVariation { ItemId = parentId, Sku = String(data, "sku") } }, group);
        }

        // Only fail over on transport errors. Never work around permissions, throttling,
        // a missing/deleted object, or an authoritative but conflicting category.
        internal static bool Transient(Exception e) => e switch
        {
            SquareApiException api => api.StatusCode is 408 or >= 500 and <= 599,
            HttpRequestException http => http.StatusCode is null || (int)http.StatusCode is 408 or >= 500 and <= 599,
            TaskCanceledException => true,
            IOException => true,
            _ => false
        };

        private async Task<JsonElement> ReadAsync(string id, long version, string type, CancellationToken ct)
        {
            if (_verifiedObjects.TryGetValue((id, version), out var cached))
                return IsObject(cached, id, version, type) ? cached : default;
            try
            {
                using var primary = CancellationTokenSource.CreateLinkedTokenSource(ct);
                primary.CancelAfter(TimeSpan.FromSeconds(5));
                return await FetchAsync(id, version, type, false, primary.Token);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && Transient(e))
            {
                // Batch retrieve is a read, scoped to exactly the same object and sale version.
                return await FetchAsync(id, version, type, true, ct);
            }
        }

        private async Task<JsonElement> FetchAsync(string id, long version, string type, bool batch, CancellationToken ct)
        {
            var root = SquareOAuthTokenService.ValidateSquareOrigin(origin) + "/v2/catalog/";
            using var request = batch
                ? new HttpRequestMessage(HttpMethod.Post, root + "batch-retrieve")
                    { Content = JsonContent.Create(new { object_ids = new[] { id }, catalog_version = version, include_related_objects = true }) }
                : new HttpRequestMessage(HttpMethod.Get, root + "object/" + Uri.EscapeDataString(id)
                    + "?include_related_objects=true&catalog_version=" + version.ToString(CultureInfo.InvariantCulture));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("Square-Version", "2026-11-18");
            using var response = await (http ?? SquareHttp).SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
            if (body.RootElement.TryGetProperty("errors", out var errors) &&
                (errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() != 0)) return default;
            JsonElement primary;
            if (!batch) primary = Object(body.RootElement, "object");
            else
            {
                if (!body.RootElement.TryGetProperty("objects", out var objects) ||
                    objects.ValueKind != JsonValueKind.Array || objects.GetArrayLength() != 1) return default;
                primary = objects[0];
            }
            if (!IsObject(primary, id, version, type)) return default;
            var value = primary.Clone();
            _verifiedObjects[(id, version)] = value;
            if (body.RootElement.TryGetProperty("related_objects", out var related) && related.ValueKind == JsonValueKind.Array)
                foreach (var group in related.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object)
                    .GroupBy(x => String(x, "id"), StringComparer.Ordinal))
                {
                    var match = group.Take(2).ToArray();
                    if (match.Length == 1 && !string.IsNullOrWhiteSpace(group.Key) &&
                        IsObject(match[0], group.Key, version, String(match[0], "type")))
                        _verifiedObjects.TryAdd((group.Key, version), match[0].Clone());
                }
            return value;
        }

        private static bool IsObject(JsonElement value, string id, long version, string type) =>
            value.ValueKind == JsonValueKind.Object && type != null && String(value, "id") == id && String(value, "type") == type &&
            value.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Number &&
            v.TryGetInt64(out var n) && n > 0 && n <= version &&
            (!value.TryGetProperty("is_deleted", out var deleted) || deleted.ValueKind == JsonValueKind.False);

        private static T One<T>(IEnumerable<T> objects, Func<T, bool> match) where T : class
        {
            var candidates = objects?.Where(x => x != null && match(x)).Take(2).ToArray();
            return candidates?.Length == 1 ? candidates[0] : null;
        }

        private static JsonElement Object(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object &&
            value.TryGetProperty(key, out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : default;
        private static string String(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object &&
            value.TryGetProperty(key, out var nested) && nested.ValueKind == JsonValueKind.String ? nested.GetString() : null;
    }
}
