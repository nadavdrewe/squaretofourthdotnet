using System;
using System.Collections.Generic;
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

const string origin = SquareOAuthEnvironment.ProductionBaseUrl;
const string types = "ITEM,CATEGORY,MODIFIER_LIST,TAX,PRODUCT_SET,ITEM_OPTION,MEASUREMENT_UNIT,DISCOUNT,PRICING_RULE,AVAILABILITY_PERIOD";
var stage = "prepare";
if(args is not ["--read-only"]) return 2;
try
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
    var ct = deadline.Token;
    var source = await Survey(5, "B Bagel", null);
    Console.WriteLine(JsonSerializer.Serialize(new { BBagel = source, SquareWrites = 0, FourthCalls = 0 }));
    return 0;

    async Task<object> Survey(int brandId, string name, string? qaMerchant)
    {
        stage = "validate " + (qaMerchant == null ? "B Bagel" : "Pipeline.London QA") + " grant";
        await using var db = new FourthPipelineContext();
        var brand = await db.Brands.AsNoTracking().SingleAsync(b => b.Id == brandId && b.Active, ct);
        if (!(qaMerchant == null ? brand.Name == name : brand.Name.StartsWith(name, StringComparison.Ordinal))) throw new InvalidOperationException();
        var credential = await SquareWorkerOAuthProbe.BrandCredentials(db, brandId).AsNoTracking().SingleAsync(ct);
        var m = SquareOAuthTokenMetadata.FromStoredValue(credential.SupplimentalData2);
        if (credential.BaseEndpoint != origin || m?.SquareEnvironment != SquareOAuthEnvironment.Production || m.SquareOAuthApplicationId is not > 0 ||
            string.IsNullOrWhiteSpace(m.SquareMerchantId) || (qaMerchant != null && qaMerchant != m.SquareMerchantId)) throw new InvalidOperationException();
        if (!await db.SquareSellerProfiles.AsNoTracking().AnyAsync(p => p.BrandId == brandId && p.Environment == SquareOAuthEnvironment.Production &&
            p.MerchantId == m.SquareMerchantId && p.BusinessName == (qaMerchant == null ? name : "Pipeline.London"), ct)) throw new InvalidOperationException();
        if (!await db.SquareOAuthApplications.AsNoTracking().AnyAsync(a => a.Id == m.SquareOAuthApplicationId && a.Active &&
            a.Environment == SquareOAuthEnvironment.Production && a.ApplicationId == credential.ClientId, ct)) throw new InvalidOperationException();
        var token = SquareOAuthSecretStorage.FromEnvironment().ReadAccessToken(credential);
        var v = new SquareOAuthGrantValidator();
        var status = await v.ReadTokenStatusAsync(origin, token, ct);
        var expected = SquareOAuthReadScopes.ForConsent(includeAttendance:false, includeInventory: qaMerchant != null);
        if (status == null || status.Errors?.Any() == true || status.ClientId != credential.ClientId || status.MerchantId != m.SquareMerchantId ||
            !new HashSet<string>(status.Scopes ?? []).SetEquals(expected)) throw new InvalidOperationException();
        var locations = await v.ReadLocationsAsync(origin, token, ct);
        if (locations.Locations == null || locations.Errors?.Any() == true || locations.Locations.Any(l => l.MerchantId != m.SquareMerchantId))
            throw new InvalidOperationException();
        var active = locations.Locations.Where(l => l.Status?.ToString() == "ACTIVE" && l.Country?.ToString() == "GB" && l.Currency?.ToString() == "GBP").ToArray();
        stage = "survey " + (qaMerchant == null ? "B Bagel" : "Pipeline.London QA") + " catalogue";
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(origin), Timeout = TimeSpan.FromSeconds(18) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        http.DefaultRequestHeaders.Add("Square-Version", "2026-11-18");
        var all = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        bool finished = false;
        for (int page = 0; page < 100; page++)
        {
            stage = "read " + (qaMerchant == null ? "B Bagel" : "Pipeline.London QA") + $" catalogue page {page + 1}";
            using var response = await http.GetAsync("/v2/catalog/list?types=" + Uri.EscapeDataString(types) +
                (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), ct);
            response.EnsureSuccessStatusCode();
            var data = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken:ct);
            if (data.ValueKind != JsonValueKind.Object || Arr(data, "errors").Any()) throw new InvalidOperationException();
            foreach (var obj in Arr(data, "objects"))
            {
                if (S(obj,"id") is not string id || S(obj,"type") == null)
                { stage += ": missing catalogue identity"; throw new InvalidOperationException(); }
                if (!all.TryAdd(id, obj) && all[id].GetRawText() != obj.GetRawText())
                { stage += ": conflicting catalogue identity across pages"; throw new InvalidOperationException(); }
            }
            cursor = S(data,"cursor");
            if (string.IsNullOrEmpty(cursor)) { finished = true; break; }
            if (!seen.Add(cursor)) throw new InvalidOperationException();
        }
        if (!finished) { stage += ": page limit exceeded"; throw new InvalidOperationException(); }
        var current = all.Values.Where(o => S(o,"type") == "ITEM" && F(F(o,"item_data"),"is_archived").ValueKind != JsonValueKind.True).ToArray();
        var variations = current.SelectMany(i => Arr(F(i,"item_data"),"variations")).ToArray();
        if (qaMerchant != null) throw new InvalidOperationException();
        var safe = new { Locations = active.Select(l => new { l.Id, l.Name, l.Timezone }), Objects = all.Values };
        var output = @"C:\Users\Administrator\AppData\Local\Temp\b-bagel-square-read-20261207\source-mirror.json";
        await using (var stream = new System.IO.FileStream(output, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write, System.IO.FileShare.None))
            await JsonSerializer.SerializeAsync(stream, safe, cancellationToken:ct);
        return new { ActiveLocations = active.Select(l=>l.Name), InactiveLocations = locations.Locations.Count(l=>l.Status?.ToString()=="INACTIVE"),
            ObjectTypes = all.Values.GroupBy(o=>S(o,"type")).ToDictionary(g=>g.Key!,g=>g.Count()), ActiveItems = current.Length, ActiveItemVariations = variations.Length,
            ItemsWithTaxes = current.Count(o=>Arr(F(o,"item_data"),"tax_ids").Any()),
            ItemsWithModifierLists = current.Count(o=>Arr(F(o,"item_data"),"modifier_list_info").Any()),
            ItemsWithLocationExclusions = current.Count(o=>Arr(o,"absent_at_location_ids").Any() ||
                F(o,"present_at_all_locations").ValueKind==JsonValueKind.False),
            VariationLocationOverrides = variations.Count(o=>Arr(F(o,"item_variation_data"),"location_overrides").Any()),
            CatalogWrite = status.Scopes?.Contains("ITEMS_WRITE")==true, LocationsWrite = status.Scopes?.Contains("MERCHANT_PROFILE_WRITE")==true };
    }
}
catch(Exception ex)
{
    Console.Error.WriteLine($"Square mirror survey stopped at {stage} ({ex.GetType().Name}" +
        (ex is HttpRequestException h ? $", HTTP {(int?)h.StatusCode}" : "") + ").");
    return 1;
}

static JsonElement F(JsonElement p,string k)=>p.ValueKind==JsonValueKind.Object && p.TryGetProperty(k,out var v)?v:default;
static string? S(JsonElement p,string k)=>F(p,k).ValueKind==JsonValueKind.String?F(p,k).GetString():null;
static IEnumerable<JsonElement> Arr(JsonElement p,string k)=>F(p,k).ValueKind==JsonValueKind.Array?F(p,k).EnumerateArray():[];
