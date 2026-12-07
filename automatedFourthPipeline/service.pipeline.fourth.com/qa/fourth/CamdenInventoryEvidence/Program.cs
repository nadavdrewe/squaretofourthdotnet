using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using domain.pipeline.fourth.com.Services.Square;

// Production Square QA seller only, using a separate app grant, never a portal credential.
const string Seller = "MLQEAGBFY878C", Location = "LCHAV2HR43WPG", App = "sq0idp-FAqAf5Z8m7abeEur32Vz2Q";
var required = new[] { "MERCHANT_PROFILE_READ", "PAYMENTS_READ", "ORDERS_READ", "INVENTORY_READ" };
var clock = new SquareSalesTradingClock("Europe/London", new TimeOnly(4, 0));
var stage = "arguments";
try
{
    if (args is ["--self-test"])
    {
        SelfTest();
        return 0;
    }

    var checkAccess = args is ["--check-access"];
    if (!checkAccess && (args.Length != 3 || args[0] != "--compare" || args[1] == args[2]))
    {
        Console.Error.WriteLine("Usage: --check-access | --compare <restock-refund-id> <skip-restock-refund-id> | --self-test");
        return 2;
    }
    var refundIds = args.Skip(1).Select(Identifier).ToArray();
    stage = "read dedicated Camden QA token from private process input";
    var token = Environment.GetEnvironmentVariable("CAMDEN_INVENTORY_QA_ACCESS_TOKEN");
    if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(70));
    using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
    { BaseAddress = new Uri("https://connect.squareup.com"), Timeout = TimeSpan.FromSeconds(12) };
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    http.DefaultRequestHeaders.Add("Square-Version", "2026-11-18");
    var ct = deadline.Token;

    async Task<JsonElement> Read(HttpMethod method, string path, object? body = null)
    {
        using var req = new HttpRequestMessage(method, path);
        if (body != null) req.Content = JsonContent.Create(body);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        using var parsed = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (Arr(parsed.RootElement, "errors").Any()) throw new InvalidOperationException();
        return parsed.RootElement.Clone();
    }

    stage = "verify token app, merchant and read-only scope";
    var binding = await Read(HttpMethod.Post, "/oauth2/token/status");
    var scopes = Arr(binding, "scopes").Select(s => s.GetString() ?? "").ToHashSet(StringComparer.Ordinal);
    Need(Str(binding, "merchant_id") == Seller && Str(binding, "client_id") == App &&
        required.All(scopes.Contains) && scopes.All(s => s.EndsWith("_READ", StringComparison.Ordinal)));
    stage = "verify active Camden location";
    var location = Field(await Read(HttpMethod.Get, "/v2/locations/" + Location), "location");
    Need(Str(location, "merchant_id") == Seller && Str(location, "id") == Location &&
        Str(location, "name") == "Camden" && Str(location, "status") == "ACTIVE" && Str(location, "currency") == "GBP" &&
        Str(location, "country") == "GB" && Str(location, "timezone") == "Europe/London");
    if (checkAccess)
    {
        stage = "verify that Camden inventory read returns a successful page";
        var now = DateTimeOffset.UtcNow;
        var reply = await Read(HttpMethod.Post, "/v2/inventory/changes/batch-retrieve", new
        {
            location_ids = new[] { Location }, types = new[] { "ADJUSTMENT" },
            updated_after = Utc(now.AddDays(-1)), updated_before = Utc(now), limit = 1
        });
        Need(Field(reply, "changes").ValueKind is JsonValueKind.Array or JsonValueKind.Undefined);
        Console.WriteLine("{\"CamdenOnly\":true,\"InventoryReadSucceeded\":true,\"SquareWrites\":0,\"FourthCalls\":0}");
        return 0;
    }

    var output = new List<object>();
    var provedRestock = false;
    var skipWithoutStock = false;
    for (var i = 0; i < refundIds.Length; i++)
    {
        var refundId = refundIds[i];
        stage = "verify a completed Camden-only cash refund and its original sale";
        var refund = Field(await Read(HttpMethod.Get, "/v2/refunds/" + refundId), "refund");
        Need(Str(refund, "id") == refundId && Str(refund, "location_id") == Location &&
            Str(refund, "status") == "COMPLETED" && Field(refund, "unlinked").ValueKind != JsonValueKind.True &&
            Str(Field(refund, "amount_money"), "currency") == "GBP" && Field(refund, "amount_money").GetProperty("amount").GetInt64() > 0);
        var payId = Identifier(Str(refund, "payment_id"));
        var payment = Field(await Read(HttpMethod.Get, "/v2/payments/" + payId), "payment");
        Need(Str(payment, "id") == payId && Str(payment, "source_type") == "CASH" &&
            Str(payment, "location_id") == Location && Str(payment, "status") == "COMPLETED");
        var original = Identifier(Str(payment, "order_id"));
        var retId = Identifier(Str(refund, "order_id"));
        Need(original != retId);
        var sale = Field(await Read(HttpMethod.Get, "/v2/orders/" + original), "order");
        var ret = Field(await Read(HttpMethod.Get, "/v2/orders/" + retId), "order");
        Need(Str(sale, "id") == original && Str(sale, "location_id") == Location && Str(sale, "state") == "COMPLETED" &&
            Str(ret, "id") == retId && Str(ret, "location_id") == Location && Str(ret, "state") == "COMPLETED");
        stage = "verify the native item and quantity";
        // Require a clean one-line native return, so restock quantity is attributable.
        var returns = Arr(ret, "returns").ToArray();
        Need(returns.Length == 1 && Str(returns[0], "source_order_id") == original);
        var returned = Arr(returns[0], "return_line_items").ToArray();
        Need(returned.Length == 1 && Str(returned[0], "item_type") == "ITEM");
        var line = returned[0];
        var variant = Identifier(Str(line, "catalog_object_id"));
        var quantity = decimal.Parse(Str(line, "quantity") ?? "", CultureInfo.InvariantCulture);
        var matchingLines = Arr(sale, "line_items").Where(x => Str(x, "catalog_object_id") == variant).ToArray();
        Need(quantity > 0 && matchingLines.Length == 1 && !string.IsNullOrWhiteSpace(Str(line, "source_line_item_uid")) &&
            Str(matchingLines[0], "uid") == Str(line, "source_line_item_uid") &&
            decimal.Parse(Str(matchingLines[0], "quantity") ?? "", CultureInfo.InvariantCulture) >= quantity);

        stage = "read inventory for that one Camden item";
        var (created, updated, day) = RefundTime(clock, Str(refund, "created_at"), Str(refund, "updated_at"));
        var orderDay = clock.TradingDate(Instant(Str(sale, "closed_at")));
        var providerReturnClosed = Instant(Str(ret, "closed_at"));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var adjustments = new List<JsonElement>();
        string? cursor = null;
        for (var page = 0; ; page++)
        {
            Need(page < 12 && (cursor == null || seen.Add(cursor)));
            var batch = await Read(HttpMethod.Post, "/v2/inventory/changes/batch-retrieve", new
            {
                location_ids = new[] { Location }, catalog_object_ids = new[] { variant }, types = new[] { "ADJUSTMENT" },
                updated_after = Utc(created.AddDays(-1)), updated_before = Utc(updated.AddDays(2)), cursor, limit = 100
            });
            Need(Field(batch, "changes").ValueKind == JsonValueKind.Array);
            adjustments.AddRange(Arr(batch, "changes").Where(x => Str(x, "type") == "ADJUSTMENT").Select(x => Field(x, "adjustment")));
            cursor = Str(batch, "cursor");
            if (string.IsNullOrEmpty(cursor)) break;
        }
        var linked = adjustments.Where(a => Str(a, "refund_id") == refundId && Str(a, "catalog_object_id") == variant)
            .Select(a => new Movement(Str(a, "id"), Str(a, "to_location_id") ?? Str(a, "location_id"),
                Str(a, "from_state"), Str(a, "to_state"), Str(a, "quantity"))).ToArray();
        var exact = StockEvidence(linked, quantity, Location);
        if (i == 0) provedRestock = exact == "ConfirmedInStock";
        // A clean read without an in-stock event is negative evidence, not complete proof
        // of the choice. The test operator must attest the UI choice and compare stock counts.
        if (i == 1) skipWithoutStock = exact == "NoLinkedInStock";
        output.Add(new { Case = i == 0 ? "Restock" : "SkipRestock", Quantity = quantity,
            SquareCreatedAt = created, SquareUpdatedAt = updated, FourthTradingDate = day,
            UpdatedTradingDate = clock.TradingDate(updated), OriginalTradingDate = orderDay,
            ReturnOrderClosedTradingDate = clock.TradingDate(providerReturnClosed),
            InventoryReadSucceeded = true, LinkedAdjustments = linked.Length, InventoryEvidence = exact });
    }
    Console.WriteLine(JsonSerializer.Serialize(new { CamdenOnly = true, Cases = output, NativeRestockProven = provedRestock,
        SkipRestockNoLinkedStockIncrease = skipWithoutStock, SkipRestockRequiresOperatorEvidence = true,
        SquareWrites = 0, FourthCalls = 0 }, new JsonSerializerOptions { WriteIndented = true }));
    return provedRestock && skipWithoutStock ? 0 : 4;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Camden QA stopped at {stage}: {ex.GetType().Name}" +
        (ex is HttpRequestException h && h.StatusCode.HasValue ? $" (HTTP {(int)h.StatusCode.Value})" : ""));
    return 1;
}

static void Need(bool condition)
{
    if (!condition) throw new InvalidOperationException("QA evidence did not meet the scoped test conditions.");
}

static string Identifier(string? s)
{
    Need(s != null && Regex.IsMatch(s, @"\A[A-Za-z0-9_-]{1,192}\z"));
    return s!;
}

static JsonElement Field(JsonElement n, string key) =>
    n.ValueKind == JsonValueKind.Object && n.TryGetProperty(key, out var v) ? v : default;
static string? Str(JsonElement n, string key) => Field(n, key) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
static IEnumerable<JsonElement> Arr(JsonElement n, string key) => Field(n, key) is { ValueKind: JsonValueKind.Array } v
    ? v.EnumerateArray().ToArray() : [];

static DateTimeOffset Instant(string? value)
{
    if (value == null || !Regex.IsMatch(value, @"T.*(?:Z|[+-][0-9]{2}:[0-9]{2})\z") ||
        !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        throw new InvalidOperationException("Timestamp needs an explicit Square offset.");
    return parsed;
}

static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

static (DateTimeOffset Created, DateTimeOffset Updated, DateOnly TradingDate) RefundTime(
    SquareSalesTradingClock clock, string? createdAt, string? updatedAt)
{
    var created = Instant(createdAt);
    var updated = Instant(updatedAt);
    Need(created <= updated);
    // Date issued is independent of when we observed COMPLETED or last received an update.
    return (created, updated, clock.TradingDate(created));
}

static string StockEvidence(Movement[] movements, decimal returned, string location)
{
    var inStock = movements.Where(m => m.To == "IN_STOCK").ToArray();
    if (inStock.Length == 0) return "NoLinkedInStock";
    return inStock.Length == 1 && !string.IsNullOrWhiteSpace(inStock[0].Id) && inStock[0].Location == location &&
        inStock[0].From is "SOLD" or "RETURNED_BY_CUSTOMER" &&
        decimal.TryParse(inStock[0].Quantity, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var qty) &&
        qty == returned ? "ConfirmedInStock" : "AmbiguousInStockMovement";
}

static void SelfTest()
{
    var clock = new SquareSalesTradingClock("Europe/London", new TimeOnly(4, 0));
    var before = RefundTime(clock, "2026-12-03T03:59:59Z", "2026-12-03T04:00:01Z");
    Need(before.TradingDate == new DateOnly(2026, 12, 2) && clock.TradingDate(before.Updated) == new DateOnly(2026, 12, 3));
    Need(RefundTime(clock, "2026-12-03T04:00:00Z", "2026-12-04T04:01:00Z").TradingDate == new DateOnly(2026, 12, 3));
    Need(RefundTime(clock, "2026-07-02T03:00:00Z", "2026-07-02T03:05:00Z").TradingDate == new DateOnly(2026, 7, 2));
    Need(RefundTime(clock, "2026-07-02T02:59:59Z", "2026-07-02T03:05:00Z").TradingDate == new DateOnly(2026, 7, 1));
    var good = new Movement("id", "Camden", "RETURNED_BY_CUSTOMER", "IN_STOCK", "1");
    Need(StockEvidence([good], 1, "Camden") == "ConfirmedInStock");
    Need(StockEvidence([good with { To = "RETURNED_BY_CUSTOMER" }], 1, "Camden") == "NoLinkedInStock");
    Need(StockEvidence([good with { Location = "Other" }], 1, "Camden") == "AmbiguousInStockMovement");
    Need(StockEvidence([good, good], 1, "Camden") == "AmbiguousInStockMovement");
    Console.WriteLine("Eight local cutoff, DST and stock-evidence checks passed. No API calls.");
}

record Movement(string? Id, string? Location, string? From, string? To, string? Quantity);
