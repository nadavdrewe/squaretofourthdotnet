#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

// Captures only the read responses consumed by the scoped sales generator; never headers or credentials.
internal sealed class SalesReadCapture(HttpMessageHandler? inner = null)
    : DelegatingHandler(inner ?? new HttpClientHandler { AllowAutoRedirect = false })
{
    private static readonly Dictionary<string, (string File, string Field, HttpMethod Method)> Lists = new()
    {
        ["/v2/orders/search"] = ("orders.json", "orders", HttpMethod.Post),
        ["/v2/payments"] = ("payments.json", "payments", HttpMethod.Get),
        ["/v2/refunds"] = ("refunds.json", "refunds", HttpMethod.Get),
        ["/v2/catalog/list"] = ("catalog.json", "objects", HttpMethod.Get),
        ["/v2/team-members/search"] = ("team.json", "team_members", HttpMethod.Post)
    };
    private readonly Dictionary<string, List<JsonElement>> _pages = new(StringComparer.Ordinal);
    private readonly List<JsonElement> _linked = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri;
        if (uri == null || uri.Scheme != "https" || uri.Host != "connect.squareup.com" || !uri.IsDefaultPort)
            throw new InvalidOperationException("Sales capture host was out of scope.");
        var path = uri.AbsolutePath;
        var linked = path.StartsWith("/v2/payments/", StringComparison.Ordinal) && request.Method == HttpMethod.Get;
        if (!linked && (!Lists.TryGetValue(path, out var endpoint) || request.Method != endpoint.Method))
            throw new InvalidOperationException("Sales capture rejected an unexpected request.");
        var response = await base.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return response;
        try
        {
            await response.Content.LoadIntoBufferAsync(32_000_000, ct);
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var root = json.RootElement;
            if (root.TryGetProperty("errors", out var errors) &&
                (errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() != 0))
                throw new InvalidDataException("Square capture contains a response error.");
            if (linked)
            {
                var payment = root.GetProperty("payment");
                if (payment.GetProperty("id").GetString() != Uri.UnescapeDataString(path[13..]))
                    throw new InvalidDataException("Linked payment response has an unexpected ID.");
                _linked.Add(payment.Clone());
            }
            else
            {
                if (!_pages.TryGetValue(path, out var pages)) _pages.Add(path, pages = []);
                pages.Add(root.Clone());
            }
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    public async Task<IReadOnlyDictionary<string, string>> SaveAsync(string existingPrivateFolder, CancellationToken ct)
    {
        var content = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, (file, field, _)) in Lists)
        {
            if (!_pages.TryGetValue(path, out var pages) || pages.Count == 0)
                throw new InvalidDataException("A required Square source was not captured.");
            content.Add(file, CompletePages(pages, field));
        }
        content.Add("linked-payments.json", Pack("payments", _linked));
        var folder = Path.GetFullPath(existingPrivateFolder);
        if (!Directory.Exists(folder) || Directory.EnumerateFileSystemEntries(folder).Any())
            throw new InvalidDataException("Use a new, empty private capture folder outside the repository.");
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (file, bytes) in content)
        {
            await using var output = new FileStream(Path.Combine(folder, file), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await output.WriteAsync(bytes, ct);
            hashes.Add(file, Convert.ToHexString(SHA256.HashData(bytes)));
        }
        return hashes;
    }

    internal static byte[] CompletePages(IReadOnlyList<JsonElement> pages, string field)
    {
        var rows = new List<JsonElement>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            var cursor = page.TryGetProperty("cursor", out var next) && next.ValueKind != JsonValueKind.Null ? next.GetString() : null;
            if (i == pages.Count - 1 ? !string.IsNullOrEmpty(cursor) : string.IsNullOrEmpty(cursor) || !cursors.Add(cursor))
                throw new InvalidDataException("Square capture contains incomplete or ambiguous pagination.");
            if (page.TryGetProperty(field, out var items)) rows.AddRange(items.EnumerateArray());
        }
        return Pack(field, rows);
    }

    private static byte[] Pack(string field, List<JsonElement> rows)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
            if (!row.TryGetProperty("id", out var id) || id.GetString() is not { Length: > 0 } key || !ids.Add(key))
                throw new InvalidDataException("Square capture contains a missing or duplicate ID.");
        return JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, List<JsonElement>> { [field] = rows });
    }
}
