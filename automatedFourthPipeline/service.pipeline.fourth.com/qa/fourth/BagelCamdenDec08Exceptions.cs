using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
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

    using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        { BaseAddress = new Uri(origin), Timeout = TimeSpan.FromSeconds(12) };
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    http.DefaultRequestHeaders.Add("Square-Version", "2026-11-18");
    stage = "reading two exact Camden order lines";
    const string Camden = "L5G96FAQ3PSC1";
    var targets = new[] {
        (Order: "X1zedkkgxQxSZQSpSZ0nDqPiFJLZY", Line: "4937c99b-a704-472d-b284-3c0ac36cab51"),
        (Order: "B6X62P2LY9qHsOlZAB6zszmMQCMZY", Line: "3bfe2914-46ea-48a5-9858-870ae635a98d")
    };
    foreach (var target in targets)
    {
        var order = F(await Read("/v2/orders/" + Uri.EscapeDataString(target.Order)), "order");
        Require(Str(order, "location_id") == Camden && Str(order, "id") == target.Order && Str(order, "state") == "COMPLETED");
        var item = Arr(order,"line_items").Single(x => Str(x,"uid") == target.Line);
        var catalogueId = Str(item, "catalog_object_id");
        string? reportingName = null;
        if (!string.IsNullOrEmpty(catalogueId))
        {
            var version = F(item,"catalog_version").ValueKind == JsonValueKind.Number ? F(item,"catalog_version").GetInt64() : (long?)null;
            using var res = await http.GetAsync("/v2/catalog/object/" + Uri.EscapeDataString(catalogueId) +
                "?include_related_objects=true" + (version is > 0 ? "&catalog_version=" + version.Value.ToString(CultureInfo.InvariantCulture) : ""), ct);
            if (res.IsSuccessStatusCode)
            {
                var data = await res.Content.ReadFromJsonAsync<JsonElement>(cancellationToken:ct);
                var varData = F(F(data,"object"),"item_variation_data");
                var parentId = Str(varData,"item_id");
                var parent = Arr(data,"related_objects").FirstOrDefault(x=>Str(x,"id")==parentId);
                var reportingId = Str(F(F(parent,"item_data"),"reporting_category"),"id");
                reportingName = Str(F(Arr(data,"related_objects").FirstOrDefault(x=>Str(x,"id")==reportingId),"category_data"),"name");
                if (reportingId != null && reportingName == null)
                {
                    var category = await Read("/v2/catalog/object/" + Uri.EscapeDataString(reportingId) +
                        (version is > 0 ? "?catalog_version=" + version.Value.ToString(CultureInfo.InvariantCulture) : ""));
                    reportingName = Str(F(F(category,"object"),"category_data"),"name");
                }
            }
            else Console.WriteLine(JsonSerializer.Serialize(new { SourceItem = Str(item,"name"), CatalogResponse = (int)res.StatusCode, CatalogVersion = version }));
        }
        Console.WriteLine(JsonSerializer.Serialize(new { Item = Str(item,"name"), HasCatalogueId = catalogueId != null,
            ReportingCategory = reportingName, BasePence = Money(item,"base_price_money"), TotalPence = Money(item,"total_money"),
            VatPence = Money(item,"total_tax_money"), DiscountPence = Money(item,"total_discount_money"),
            AppliedTaxes = Arr(item,"applied_taxes").Select(t => new { TaxUid = Str(t,"tax_uid"), Pence=Money(t,"applied_money") }),
            OrderTaxes = Arr(order,"taxes").Select(t => new { Uid=Str(t,"uid"), Name=Str(t,"name"),
                Type=Str(t,"type"), Percentage=Str(t,"percentage"), Scope=Str(t,"scope"), Pence=Money(t,"applied_money") }),
            ModifierDetails = Arr(item,"modifiers").Select(m=>new { Name = Str(m,"name"), TotalPence=Money(m,"total_price_money"),
                ItemizedTaxPence=Money(m,"total_tax_money") }) }));
    }
    return 0;
    async Task<JsonElement> Read(string path)
    {
        using var res = await http.GetAsync(path,ct);
        res.EnsureSuccessStatusCode();
        var d = await res.Content.ReadFromJsonAsync<JsonElement>(cancellationToken:ct);
        Require(d.ValueKind == JsonValueKind.Object && !Arr(d,"errors").Any());
        return d;
    }
}
catch(Exception ex) {
    Console.Error.WriteLine($"Camden source check stopped while {stage} ({ex.GetType().Name}" +
        (ex is HttpRequestException h ? $", HTTP {(int?)h.StatusCode}" : "") + ").");
    return 1;
}
static long? Money(JsonElement v,string k) => F(F(v,k),"amount").ValueKind == JsonValueKind.Number ? F(F(v,k),"amount").GetInt64() : null;
static void Require([DoesNotReturnIf(false)] bool ok) { if (!ok) throw new InvalidOperationException(); }
static JsonElement F(JsonElement v, string k) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(k, out var f) ? f : default;
static string? Str(JsonElement v, string k) => F(v, k).ValueKind == JsonValueKind.String ? F(v, k).GetString() : null;
static IEnumerable<JsonElement> Arr(JsonElement v, string k) => F(v, k).ValueKind == JsonValueKind.Array ? F(v, k).EnumerateArray() : [];
