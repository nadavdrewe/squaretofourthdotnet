using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace com.fourth.pipeline.pos.Services.SalesApi
{
    public enum PosUploadOutcome { FileReceived, Rejected, Unknown, AuthenticationFailed }

    public sealed record PosUploadResult(PosUploadOutcome Outcome, int? StatusCode, long? ReceiptSize = null);

    /// <summary>Fourth POS Transaction API; not the T&A or generic Fourth OAuth client.</summary>
    public sealed class FourthPosGatewayClient
    {
        public const int MaxCsvBytesExclusive = 30_000_000;
        private static readonly HttpClient ProductionClient = new(new HttpClientHandler { AllowAutoRedirect = false });
        private readonly HttpClient _http;
        private readonly Uri _root;
        private readonly Uri _tokenEndpoint;
        private readonly Uri _filesEndpoint;

        public FourthPosGatewayClient(string root, HttpClient http = null)
        {
            if (!Uri.TryCreate(root, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || uri.AbsolutePath != "/" ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new ArgumentException("POS Gateway requires a provisioned HTTPS origin, without a path, query or credentials.");
            _root = uri;
            _tokenEndpoint = new Uri(uri, "token");
            _filesEndpoint = new Uri(uri, "api/files");
            _http = http ?? ProductionClient;
        }

        private FourthPosGatewayClient(Uri root, Uri tokenEndpoint, Uri filesEndpoint, HttpClient http)
        {
            _root = root;
            _tokenEndpoint = tokenEndpoint;
            _filesEndpoint = filesEndpoint;
            _http = http ?? ProductionClient;
        }

        public static FourthPosGatewayClient ForEndpoints(string tokenUrl, string filesUrl, HttpClient http = null)
        {
            var token = RequireEndpoint(tokenUrl);
            var files = RequireEndpoint(filesUrl);
            if (!token.AbsolutePath.EndsWith("/token", StringComparison.OrdinalIgnoreCase) ||
                !files.AbsolutePath.EndsWith("/api/files", StringComparison.Ordinal) ||
                !string.Equals(token.GetLeftPart(UriPartial.Authority), files.GetLeftPart(UriPartial.Authority),
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(token.AbsolutePath[..^"token".Length], files.AbsolutePath[..^"api/files".Length],
                    StringComparison.Ordinal))
                throw new ArgumentException("POS Gateway token and files URLs must share the same HTTPS origin and service path.");
            var root = new Uri(token.GetLeftPart(UriPartial.Authority) + token.AbsolutePath[..^"token".Length]);
            if (root.GetLeftPart(UriPartial.Path).TrimEnd('/').Length > 255)
                throw new ArgumentException("POS Gateway service URL is too long.");
            return new FourthPosGatewayClient(root, token, files, http);
        }

        private static Uri RequireEndpoint(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                uri.AbsolutePath.Contains('%'))
                throw new ArgumentException("POS Gateway requires HTTPS endpoints without credentials, query or fragments.");
            return uri;
        }

        // The ledger's GatewayOrigin column includes the provisioned service path when present.
        public string Origin => _root.GetLeftPart(UriPartial.Path).TrimEnd('/');

        public async Task<PosUploadResult> UploadAsync(string username, string password, string csvFilePath,
            CancellationToken cancellationToken = default)
        {
            var length = new FileInfo(csvFilePath).Length;
            if (length == 0 || length >= MaxCsvBytesExclusive)
                throw new ArgumentException("POS Gateway requires a non-empty CSV below 30 MB.");
            return await UploadAsync(username, password, Path.GetFileName(csvFilePath),
                await File.ReadAllBytesAsync(csvFilePath, cancellationToken), cancellationToken);
        }

        public async Task<PosUploadResult> UploadAsync(string username, string password, string fileName,
            byte[] csvBytes, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
                throw new ArgumentException("POS Gateway requires a provisioned username and password.");
            if (string.IsNullOrEmpty(fileName) || fileName != Path.GetFileName(fileName) ||
                !fileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ||
                csvBytes == null || csvBytes.Length == 0 || csvBytes.Length >= MaxCsvBytesExclusive)
                throw new ArgumentException("POS Gateway requires a non-empty CSV below 30 MB.");
            var (token, authStatus) = await ObtainTokenAsync(username, password, cancellationToken);
            if (token == null)
                return new PosUploadResult(PosUploadOutcome.AuthenticationFailed, authStatus);
            using var request = new HttpRequestMessage(HttpMethod.Post, _filesEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var multipart = new MultipartFormDataContent();
            request.Content = multipart;
            multipart.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { FileName = fileName };
            var part = new ByteArrayContent(csvBytes);
            part.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
            multipart.Add(part, "file", fileName);

            int? status = null;
            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                status = (int)response.StatusCode;
                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return new PosUploadResult(PosUploadOutcome.Rejected, status);
                if (response.StatusCode != HttpStatusCode.OK)
                    return new PosUploadResult(PosUploadOutcome.Unknown, status);

                using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
                if (json.RootElement.ValueKind == JsonValueKind.Array && json.RootElement.GetArrayLength() == 1)
                {
                    var item = json.RootElement[0];
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("Name", out var name) && name.ValueKind == JsonValueKind.String &&
                        name.GetString()?.Split('/')[^1] == fileName &&
                        item.TryGetProperty("Size", out var size) && size.ValueKind == JsonValueKind.Number &&
                        size.TryGetInt64(out var bytes) && bytes == csvBytes.LongLength)
                        return new PosUploadResult(PosUploadOutcome.FileReceived, status, bytes);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
            {
                // Fourth may have received the file. Do not retry on this path.
            }
            return new PosUploadResult(PosUploadOutcome.Unknown, status);
        }

        private async Task<(string Token, int? Status)> ObtainTokenAsync(string username, string password, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _tokenEndpoint);
            request.Content = new FormUrlEncodedContent(new System.Collections.Generic.Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["username"] = username,
                ["password"] = password
            });
            int? status = null;
            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                status = (int)response.StatusCode;
                if (!response.IsSuccessStatusCode)
                    return (null, status);
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("access_token", out var token) &&
                    token.ValueKind == JsonValueKind.String && IsUsableBearerToken(token.GetString()))
                    return (token.GetString(), status);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
            {
                // No file was posted. Never expose the token response or credentials.
            }
            return (null, status);
        }

        private static bool IsUsableBearerToken(string token) =>
            !string.IsNullOrEmpty(token) &&
            System.Text.RegularExpressions.Regex.IsMatch(token, @"\A[A-Za-z0-9._~+/-]+=*\z");
    }
}
