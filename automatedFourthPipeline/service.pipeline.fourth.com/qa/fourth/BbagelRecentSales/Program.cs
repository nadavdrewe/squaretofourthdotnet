using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;

var camdenTiming = args is ["--read-camden-completion-times"];
if (!camdenTiming && args is not ["--read-bbagel-after-dec08"]) return 2;
const int brand = 5;
const string camdenLocation = "L5G96FAQ3PSC1";
const string origin = SquareOAuthEnvironment.ProductionBaseUrl;
var start = new DateTimeOffset(2026, 12, camdenTiming ? 8 : 9, 4, 0, 0, TimeSpan.Zero);
var cut = start.AddDays(1);
var end = DateTimeOffset.UtcNow;
var stage = "binding";
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
var ct = deadline.Token;
try
{
    Need(end > start && end < start.AddDays(7));
    await using var db = new FourthPipelineContext();
    Need(await db.Brands.AsNoTracking().AnyAsync(x => x.Id == brand && x.Active && x.Name == "B Bagel", ct));
    var grant = await SquareWorkerOAuthProbe.BrandCredentials(db, brand).AsNoTracking().SingleAsync(ct);
    var meta = SquareOAuthTokenMetadata.FromStoredValue(grant.SupplimentalData2);
    Need(meta?.SquareEnvironment == "Production" && meta.SquareOAuthApplicationId is > 0 && grant.BaseEndpoint == origin);
    var seller = await db.SquareSellerProfiles.AsNoTracking().SingleAsync(x => x.BrandId == brand &&
        x.Environment == "Production" && x.MerchantId == meta.SquareMerchantId, ct);
    Need(seller.BusinessName == "B Bagel");
    var token = SquareOAuthSecretStorage.FromEnvironment().ReadAccessToken(grant);
    var status = await SquareOAuthGrantValidator.RetrieveStatusAsync(origin, token, ct);
    Need(status?.Errors?.Any() != true && status?.ClientId == grant.ClientId && status.MerchantId == meta.SquareMerchantId &&
        SquareOAuthReadScopes.MissingSalesScopes(status.Scopes).Length == 0);

    stage = "locations";
    using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        { BaseAddress = new Uri(origin), Timeout = TimeSpan.FromSeconds(15) };
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    http.DefaultRequestHeaders.Add("Square-Version", "2026-11-18");
    var locations = Arr(await Read("/v2/locations"), "locations").ToArray();
    Need(locations.Length is > 0 and <= 40 && locations.All(l => Str(l, "merchant_id") == meta.SquareMerchantId && Str(l, "id") != null) &&
        locations.Select(l => Str(l, "id")).Distinct().Count() == locations.Length);
    var uk = locations.Where(l => Str(l, "country") == "GB" && Str(l, "currency") == "GBP").ToArray();
    Need(uk.Length > 0);
    var mapped = await db.SquareStoreConfigs.AsNoTracking().Where(x => x.Active && x.StoreIntegration.Active &&
        x.StoreIntegration.Store.Active && x.StoreIntegration.Store.BrandId == brand).Select(x => x.LocationId).ToArrayAsync(ct);

    if (camdenTiming)
    {
        stage = "Camden completed order timestamps";
        var location = uk.Single(x => Str(x, "id") == camdenLocation && Str(x, "name") == "Camden" && Str(x, "status") == "ACTIVE");
        Need(mapped.Contains(camdenLocation) && Str(location, "timezone") == "Europe/London");
        var clock = SquareSalesTradingClock.ForSales("Europe/London", "04:00", null);
        var window = new { start_at = Stamp(start), end_at = Stamp(end) };
        var finished = await All("orders", cursor => Read("/v2/orders/search", new { location_ids = new[] { camdenLocation }, limit = 100,
            cursor, query = new { filter = new { state_filter = new { states = new[] { "COMPLETED" } },
                date_time_filter = new { closed_at = window } }, sort = new { sort_field = "CLOSED_AT", sort_order = "ASC" } } }));
        Need(finished.All(x => Str(x, "location_id") == camdenLocation && Str(x, "state") == "COMPLETED"));
        var orders = finished.Select(x => new { Closed = Time(x, "closed_at"), Created = Time(x, "created_at"),
                LastUpdate = Time(x, "updated_at") }).Where(x => x.Closed >= start && x.Closed < end).ToArray();
        var byDay = orders.GroupBy(x => clock.TradingDate(x.Closed)).OrderBy(x => x.Key).Select(group => new
        {
            TradingDay = group.Key, Count = group.Count(), FirstCloseLondon = InLondon(group.Min(x => x.Closed)),
            LastCloseLondon = InLondon(group.Max(x => x.Closed)), LastUpdateLondon = InLondon(group.Max(x => x.LastUpdate)),
            CloseTimesLondon = group.OrderBy(x => x.Closed).Take(12).Select(x => InLondon(x.Closed)).ToArray(),
            ClosedFromMidnightToCutover = group.Count(x => TimeOnly.FromDateTime(InLondon(x.Closed).DateTime) < clock.Cutover),
            MaxMinutesFromCreateToClose = Math.Round(group.Max(x => (x.Closed - x.Created).TotalMinutes), 2)
        }).ToArray();
        Console.WriteLine(JsonSerializer.Serialize(new { Store = "B Bagel Camden", FromUtc = start, CheckedAtUtc = end,
            CompletedOrders = orders.Length, TradingCutoverLondon = "04:00", Days = byDay, SquareWrites = 0, FourthRequests = 0 }));
        return 0;

        DateTimeOffset InLondon(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, clock.Zone);
    }

    var receipt = await db.PosSalesSubmissions.AsNoTracking().Where(x => x.BrandId == brand)
        .Select(x => new { x.Id, x.Status, x.TradingDate, x.OutcomeAtUtc }).ToListAsync(ct);
    var enabled = await db.PosGatewayConnections.AsNoTracking().CountAsync(x => x.Enabled, ct);
    var migration = (await db.Database.GetAppliedMigrationsAsync(ct)).LastOrDefault();

    stage = "paginated completed orders and payments";
    var rows = await Task.WhenAll(uk.Select(async location =>
    {
        var id = Str(location, "id");
        var apiWindow = new { start_at = Stamp(start), end_at = Stamp(end) };
        var ordersTask = All("orders", cursor => Read("/v2/orders/search", new { location_ids = new[] { id }, limit = 100,
            cursor, query = new { filter = new { state_filter = new { states = new[] { "COMPLETED" } },
                date_time_filter = new { closed_at = apiWindow } },
                sort = new { sort_field = "CLOSED_AT", sort_order = "ASC" } } }));
        var paymentsTask = All("payments", cursor => Read($"/v2/payments?location_id={Esc(id)}&begin_time={Esc(Stamp(start))}&end_time={Esc(Stamp(end))}&limit=100" +
            (cursor == null ? "" : "&cursor=" + Esc(cursor))));
        var completed = (await ordersTask).Where(x => Str(x, "state") == "COMPLETED")
            .Select(x => (When: Time(x, "closed_at"), Location: Str(x, "location_id"), Amount: Pennies(x))).ToArray();
        var paid = (await paymentsTask).Where(x => Str(x, "status") == "COMPLETED")
            .Select(x => (When: Time(x, "created_at"), Location: Str(x, "location_id"), Amount: Pennies(x))).ToArray();
        Need(completed.All(x => x.Location == id) && paid.All(x => x.Location == id));
        object Window(DateTimeOffset lower, DateTimeOffset upper)
        {
            var o = completed.Where(x => x.When >= lower && x.When < upper).ToArray();
            var p = paid.Where(x => x.When >= lower && x.When < upper).ToArray();
            return new { FromUtc = lower, ToUtc = upper, CompletedOrders = o.Length, OrderTotalGbp = o.Sum(x => x.Amount) / 100m,
                CompletedPayments = p.Length, PaymentTotalGbp = p.Sum(x => x.Amount) / 100m };
        }
        return new { Name = Str(location, "name"), Status = Str(location, "status"), ActivePipelineMapping = mapped.Contains(id),
            Closed = Window(start, cut < end ? cut : end), Later = end > cut ? Window(cut, end) : null };
    }));
    Console.WriteLine(JsonSerializer.Serialize(new { CheckedAtUtc = end, TradingCutoverLondon = "04:00", Locations = rows,
        NonUkLocationsExcluded = locations.Length - uk.Length, FourthEnabledRoutes = enabled, LastMigration = migration,
        PriorFourthReceipts = receipt, SquareWrites = 0, FourthRequests = 0 }));
    return 0;

    async Task<List<JsonElement>> All(string property, Func<string, Task<JsonElement>> page)
    {
        var result = new List<JsonElement>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string cursor = null;
        for (var n = 0; n < 30; n++)
        {
            var next = await page(cursor);
            foreach (var item in Arr(next, property))
            {
                var id = Str(item, "id");
                Need(id != null && seen.Add(id));
                result.Add(item);
            }
            cursor = Str(next, "cursor");
            if (string.IsNullOrWhiteSpace(cursor)) return result;
            Need(cursors.Add(cursor));
        }
        throw new InvalidOperationException();
    }
    async Task<JsonElement> Read(string path, object body = null)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        Need(json.ValueKind == JsonValueKind.Object && !Arr(json, "errors").Any());
        return json;
    }
}
catch (Exception e)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { Stage = stage, Error = e.GetType().Name,
        HttpStatus = e is HttpRequestException he ? (int?)he.StatusCode : null, SquareWrites = 0, FourthRequests = 0 }));
    return 1;
}

static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
static string Esc(string value) => Uri.EscapeDataString(value);
static DateTimeOffset Time(JsonElement e, string field) => DateTimeOffset.Parse(Str(e, field), CultureInfo.InvariantCulture);
static long Pennies(JsonElement e)
{
    var money = At(e, "total_money");
    if (Str(money, "currency") != "GBP" || At(money, "amount").ValueKind != JsonValueKind.Number) throw new InvalidOperationException();
    return At(money, "amount").GetInt64();
}
static JsonElement At(JsonElement e, string field) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(field, out var v) ? v : default;
static string Str(JsonElement e, string field) => At(e, field).ValueKind == JsonValueKind.String ? At(e, field).GetString() : null;
static IEnumerable<JsonElement> Arr(JsonElement e, string field) => At(e, field).ValueKind == JsonValueKind.Array ? At(e, field).EnumerateArray() : [];
static void Need(bool ok) { if (!ok) throw new InvalidOperationException(); }
