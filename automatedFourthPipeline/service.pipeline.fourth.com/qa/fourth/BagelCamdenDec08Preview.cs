using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using data.pipeline.fourth.com.Models.Configs.Store;
using com.fourth.pipeline.pos.Enum;
using domain.pipeline.fourth.com.Enums;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Fourth;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;
using Square;

if (args is not ["--read-only"]) return 2;
const int brandId = 5;
const string origin = SquareOAuthEnvironment.ProductionBaseUrl;
var stage = "confirming the exact B Bagel grant";
try
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(105));
    var ct = deadline.Token;
    await using var db = new FourthPipelineContext();
    var brand = await db.Brands.AsNoTracking().SingleAsync(b => b.Id == brandId && b.Active, ct);
    Require(brand.Name == "B Bagel");
    var credential = await SquareWorkerOAuthProbe.BrandCredentials(db, brandId).AsNoTracking().SingleAsync(ct);
    var binding = SquareOAuthTokenMetadata.FromStoredValue(credential.SupplimentalData2);
    Require(binding?.SquareEnvironment == SquareOAuthEnvironment.Production &&
        binding.SquareOAuthApplicationId is > 0 && !string.IsNullOrWhiteSpace(binding.SquareMerchantId) &&
        credential.BaseEndpoint == origin);
    var profile = await db.SquareSellerProfiles.AsNoTracking().SingleAsync(p => p.BrandId == brandId &&
        p.Environment == SquareOAuthEnvironment.Production && p.MerchantId == binding.SquareMerchantId, ct);
    Require(profile.BusinessName == "B Bagel");
    var storedApp = await db.SquareOAuthApplications.AsNoTracking().SingleAsync(a =>
        a.Id == binding.SquareOAuthApplicationId && a.Active && a.Environment == SquareOAuthEnvironment.Production, ct);
    Require(storedApp.ApplicationId == credential.ClientId);
    var storage = SquareOAuthSecretStorage.FromEnvironment();
    var token = storage.ReadAccessToken(credential);
    var scopes = await new SquareOAuthGrantValidator().ReadTokenStatusAsync(origin, token, ct);
    Require(scopes != null && scopes.Errors?.Any() != true && scopes.MerchantId == binding.SquareMerchantId &&
        scopes.ClientId == credential.ClientId && new HashSet<string>(scopes.Scopes ?? [], StringComparer.Ordinal)
        .SetEquals(SquareOAuthReadScopes.ForConsent(includeAttendance: false)));

    const string locId = "L5G96FAQ3PSC1";
    const string code = "CAMDEN";
    var day = new DateOnly(2026, 12, 8);
    stage = "validating the saved Camden route and live Square location";
    var draft = await db.SquareStoreConfigs.AsNoTracking().Where(x => x.StoreIntegration.Store.BrandId == brandId &&
        x.LocationId == locId).Select(x => new { x.StoreIntegrationId, Name = x.StoreIntegration.Store.Name }).SingleAsync(ct);
    var cfg = await db.FourthSalesApiStoreConfig.AsNoTracking().SingleAsync(x => x.StoreIntegrationId == draft.StoreIntegrationId, ct);
    Require(draft.Name == "Camden" && cfg.SiteLocationCode == code && cfg.RevenueCenter == code &&
        string.IsNullOrEmpty(cfg.UnitId) && cfg.RevenueCenterMappingType == FourthSalesRevenueCenterMappingType.ByStore);
    var response = await new SquareOAuthGrantValidator().ReadLocationsAsync(origin, token, ct);
    Require(response.Errors?.Any() != true && response.Locations != null);
    var location = response.Locations.Single(x => x.Id == locId);
    Require(location.Name == "Camden" && location.MerchantId == binding.SquareMerchantId && location.Country?.ToString() == "GB" &&
        location.Currency?.ToString() == "GBP" && location.Status?.ToString() == "ACTIVE" && location.Timezone == "Europe/London");
    var clock = new SquareSalesTradingClock(location.Timezone);
    var (start, end) = clock.Window(day);
    Require(end < DateTime.UtcNow);
    // Preview-only copy of the verified draft mapping. Never activate or update the database.
    var destination = new FourthSalesExportContext(locId, new FourthSalesApiStoreConfig { Active = true, MappingsConfirmed = true,
        UnitId = "", SiteLocationCode = code, RevenueCenter = code, RevenueCenterDescription = "Camden",
        RevenueCenterMappingType = FourthSalesRevenueCenterMappingType.ByStore });
    stage = "reading the closed day from Square Orders, Payments, Refunds and Catalogue";
    var generator = new SquareToFourthCSVGenerator(token, origin);
    await generator.GatherDataForBrand().WaitAsync(ct);
    var gathered = await generator.GatherDataForLocation(start, end, location, clock, keepEmptyForAudit: true).WaitAsync(ct);
    Require(gathered.DataGatherResult is DataGatherResult.Complete or DataGatherResult.OrderEmpty);
    var datasets = generator._squareLocationDatasets;
    stage = "resolving the known historical catalogue identity from the original order version";
    var historyLine = datasets.SelectMany(d => d.orders ?? [])
        .Single(o => o.Id == "X1zedkkgxQxSZQSpSZ0nDqPiFJLZY" && o.LocationId == locId)
        .LineItems!.Single(x => x.Uid == "4937c99b-a704-472d-b284-3c0ac36cab51" && x.Name == "Double Espresso");
    Require(!string.IsNullOrEmpty(historyLine.CatalogObjectId) && historyLine.CatalogVersion is > 0);
    using var historyHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        { BaseAddress = new Uri(origin), Timeout = TimeSpan.FromSeconds(12) };
    historyHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    historyHttp.DefaultRequestHeaders.Add("Square-Version", "2026-11-18");
    async Task<JsonElement> Historical(string id)
    {
        using var result = await historyHttp.GetAsync("/v2/catalog/object/" + Uri.EscapeDataString(id) +
            "?include_related_objects=true&catalog_version=" + historyLine.CatalogVersion.Value.ToString(CultureInfo.InvariantCulture), ct);
        result.EnsureSuccessStatusCode();
        return await result.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
    }
    var historical = await Historical(historyLine.CatalogObjectId);
    var variation = historical.GetProperty("object");
    Require(variation.GetProperty("type").GetString() == "ITEM_VARIATION" && variation.GetProperty("id").GetString() == historyLine.CatalogObjectId);
    var variationData = variation.GetProperty("item_variation_data");
    var parentId = variationData.GetProperty("item_id").GetString();
    var parent = historical.GetProperty("related_objects").EnumerateArray().Single(x => x.GetProperty("id").GetString() == parentId);
    var categoryId = parent.GetProperty("item_data").GetProperty("reporting_category").GetProperty("id").GetString();
    Require(!string.IsNullOrEmpty(parentId) && !string.IsNullOrEmpty(categoryId));
    var cat = (await Historical(categoryId)).GetProperty("object");
    var categoryName = cat.GetProperty("category_data").GetProperty("name").GetString();
    Require(cat.GetProperty("id").GetString() == categoryId && categoryName == "Hot Drinks");
    var catalog = generator._squareBrandSalesDataset;
    catalog.allProductVariations = catalog.allProductVariations.Where(x => x.Id != historyLine.CatalogObjectId)
        .Append(new CatalogObjectItemVariation { Id = historyLine.CatalogObjectId, ItemVariationData = new CatalogItemVariation
            { ItemId = parentId, Sku = variationData.TryGetProperty("sku", out var sku) ? sku.GetString() : null } }).ToArray();
    catalog.allItems = catalog.allItems.Where(x => x.Id != parentId).Append(new CatalogObjectItem
        { Id = parentId, ItemData = new CatalogItem { ReportingCategory = new CatalogObjectCategory { Id = categoryId } } }).ToArray();
    if (!catalog.allCategories.Any(x => x.Id == categoryId))
        catalog.allCategories = catalog.allCategories.Append(new global::Square.CatalogObjectCategory
            { Id = categoryId, CategoryData = new CatalogCategory { Name = categoryName } }).ToArray();
    var rows = generator.CreateSalesRows(destination).ToArray();
    if (rows.Length == 0) {
        Console.WriteLine(JsonSerializer.Serialize(new { Status = "NoEligibleCsvRows", StartUtc = start, EndUtc = end,
            CompletedOrders = datasets.Sum(d => d.orders?.Count() ?? 0),
            CompletedPayments = datasets.Sum(d => (d.paymentsForOrders ?? []).Count(p => p.Status == "COMPLETED")),
            CompletedRefunds = datasets.Sum(d => (d.refundsForOrders ?? []).Count(p => p.Status == "COMPLETED")),
            SquareWrites = 0, FourthCalls = 0 }));
        return 0;
    }
    stage = "checking exact serialized CSV against Square";
    using var output = new MemoryStream();
    SquarePosSalesPreview.WriteCsv(output, rows);
    var bytes = output.ToArray();
    var tenders = SquareSalesTenderReconciliation.CheckCsv(datasets, bytes);
    var detail = SquareSalesDetailReconciliation.CheckCsv(datasets, bytes);
    var evidence = SquareDailySalesAudit.Compare(datasets, bytes, start, end, tenders, detail);
    var structure = SquarePosCsvStructure.Check(bytes);
    var groups = PosGatewayGroupManifest.Read(new StringReader(Encoding.UTF8.GetString(bytes)));
    var holds = SquarePosPayloadPolicy.Review(tenders, detail, groups, bytes.LongLength, destination, day, structure,
        SquareUkSalesCurrency.IsUkPoundPayload(datasets)).ToList();
    if (evidence.RawIssueCount != 0 || evidence.CsvRefundIssueCount != 0) holds.Add("SquareSourceOrRefundIssues");
    if (evidence.Measures.Any(m => m.Difference is decimal amount && amount != 0)) holds.Add("DailyTotalsMismatch");
    var digest = Convert.ToHexString(SHA256.HashData(bytes));
    var path = @"C:\Users\Administrator\AppData\Local\Temp\b-bagel-square-read-20261207\BBAGEL-CAMDEN-2026-12-08-FOURTH-TEST-VAT-SPLIT.csv";
    using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(bytes);
    Console.WriteLine(JsonSerializer.Serialize(new { Status = holds.Count == 0 ? "ApiReconciled" : "Hold",
        StartUtc = start, EndUtc = end, Store = "B Bagel Camden", DraftDestination = code + "/" + code, cfg.MappingsConfirmed,
        Digest = digest, Rows = rows.Length, Holds = holds, Tenders = tenders, Detail = detail, Evidence = evidence,
        Groups = groups, SquareWrites = 0, FourthCalls = 0 }));
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Camden preview stopped while {stage} ({ex.GetType().Name}" +
        (ex is HttpRequestException h ? $", HTTP {(int?)h.StatusCode}" : "") + ").");
    return 1;
}
static void Require([DoesNotReturnIf(false)] bool ok) { if (!ok) throw new InvalidOperationException(); }
