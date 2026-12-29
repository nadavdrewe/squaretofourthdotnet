using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models.Credentials;
using Square;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    public class SquareOAuthGrantValidator
    {
        private static readonly HttpClient ReadClient = new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        private readonly HttpClient _client;

        public SquareOAuthGrantValidator() : this(ReadClient) { }

        protected SquareOAuthGrantValidator(HttpClient client) =>
            _client = client ?? throw new ArgumentNullException(nameof(client));

        public Task<string[]> CheckAsync(string environment, string appId, ObtainTokenResponse grant,
            string[] requested, CancellationToken ct, string requiredLocationId = null) => ValidateNewGrantAsync(environment, appId, grant, requested, ct,
                (origin, token, cancel) => Client(origin, token, _client).OAuth.RetrieveTokenStatusAsync(cancellationToken: cancel),
                (origin, token, cancel) => Client(origin, token, _client).Locations.ListAsync(cancellationToken: cancel), requiredLocationId);

        public async Task<string> ResolveInventoryLocationAsync(ObtainTokenResponse grant, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(grant?.AccessToken) || string.IsNullOrWhiteSpace(grant.MerchantId))
                throw new SquareWorkerProbeRejectedException("Square did not return a complete seller authorization.");
            var reply = await ReadLocationsAsync(SquareOAuthEnvironment.ProductionBaseUrl, grant.AccessToken, ct);
            var location = reply?.Errors?.Any() == true ? null : reply?.Locations
                ?.Where(x => x != null && x.MerchantId == grant.MerchantId && !string.IsNullOrWhiteSpace(x.Id) &&
                    x.Country?.ToString() == "GB" && x.Currency?.ToString() == "GBP" && x.Status?.ToString() == "ACTIVE")
                .OrderBy(x => x.Id, StringComparer.Ordinal).FirstOrDefault();
            return location?.Id ?? throw new SquareWorkerProbeRejectedException("Square did not confirm an active UK location using GBP for this seller.");
        }

        // Read-only, even though Square specifies POST for its batch query. No counts or changes are returned to the caller.
        public async Task RequireInventoryReadAsync(string token, string verifiedLocationId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(verifiedLocationId))
                throw new SquareWorkerProbeRejectedException("Square inventory verification requires a verified location and access token.");
            var now = DateTimeOffset.UtcNow;
            using var req = new HttpRequestMessage(HttpMethod.Post,
                SquareOAuthEnvironment.ProductionBaseUrl + "/v2/inventory/changes/batch-retrieve")
            {
                Content = JsonContent.Create(new { location_ids = new[] { verifiedLocationId }, types = new[] { "ADJUSTMENT" },
                    updated_after = Utc(now.AddDays(-1)), updated_before = Utc(now), limit = 1 })
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Add("Square-Version", "2026-11-18");
            using var reply = await _client.SendAsync(req, ct);
            if (!reply.IsSuccessStatusCode)
                throw new SquareWorkerProbeRejectedException("Square did not allow an inventory read at the configured location.");
            try
            {
                using var body = await reply.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: ct);
                if (body?.RootElement.ValueKind != JsonValueKind.Object ||
                    (body.RootElement.TryGetProperty("errors", out var errors) &&
                        (errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() != 0)) ||
                    (body.RootElement.TryGetProperty("changes", out var changes) && changes.ValueKind != JsonValueKind.Array))
                    throw new SquareWorkerProbeRejectedException("Square did not return a valid inventory read response.");
            }
            catch (JsonException)
            {
                throw new SquareWorkerProbeRejectedException("Square did not return a valid inventory read response.");
            }

            static string Utc(DateTimeOffset instant) =>
                instant.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        }

        public Task<RetrieveTokenStatusResponse> ReadTokenStatusAsync(string origin, string token, CancellationToken ct) =>
            Client(origin, token, _client).OAuth.RetrieveTokenStatusAsync(cancellationToken: ct);

        public Task<ListLocationsResponse> ReadLocationsAsync(string origin, string token, CancellationToken ct) =>
            Client(origin, token, _client).Locations.ListAsync(cancellationToken: ct);

        public static async Task<string[]> ValidateNewGrantAsync(string environment, string appId, ObtainTokenResponse grant,
            string[] requested, CancellationToken ct,
            Func<string, string, CancellationToken, Task<RetrieveTokenStatusResponse>> readStatus = null,
            Func<string, string, CancellationToken, Task<ListLocationsResponse>> readLocations = null, string requiredLocationId = null)
        {
            if (environment is not (SquareOAuthEnvironment.Production or SquareOAuthEnvironment.Sandbox) ||
                string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(grant?.AccessToken) ||
                string.IsNullOrWhiteSpace(grant.RefreshToken) || string.IsNullOrWhiteSpace(grant.MerchantId))
                throw new SquareWorkerProbeRejectedException("Square did not return a complete seller authorization.");
            var expected = SquareOAuthReadScopes.ExpectedFrom(requested);
            if (requested == null || requested.Length != expected.Length ||
                !new HashSet<string>(expected, StringComparer.Ordinal).SetEquals(requested) ||
                (SquareOAuthReadScopes.HasInventory(requested) && environment != SquareOAuthEnvironment.Production))
                throw new SquareWorkerProbeRejectedException("The requested permissions are incomplete or unsupported.");

            var origin = SquareOAuthEnvironment.GetBaseUrl(environment);
            var production = environment == SquareOAuthEnvironment.Production;
            if (production)
            {
                var status = await (readStatus ?? RetrieveStatusAsync)(origin, grant.AccessToken, ct);
                if (status == null || status.Errors?.Any() == true || status.ClientId != appId || status.MerchantId != grant.MerchantId)
                    throw new SquareWorkerProbeRejectedException("Square did not confirm this token's application and seller.");
                var scopes = new HashSet<string>(status.Scopes ?? Array.Empty<string>(), StringComparer.Ordinal);
                if (!scopes.IsSupersetOf(expected))
                    throw new SquareWorkerProbeRejectedException("Square did not grant all requested read permissions.");
                if (!scopes.SetEquals(expected))
                    throw new SquareWorkerProbeRejectedException("Square returned additional timecard, write, or other access that wasn't requested.");
            }

            var response = await (readLocations ?? ListLocationsAsync)(origin, grant.AccessToken, ct);
            if (response == null || response.Errors?.Any() == true || response.Locations == null ||
                !response.Locations.Any(x => x != null && !string.IsNullOrWhiteSpace(x.Id) && x.MerchantId == grant.MerchantId &&
                    (!production || (x.Country?.ToString() == "GB" && x.Currency?.ToString() == "GBP")) &&
                    (requiredLocationId == null || (x.Id == requiredLocationId && x.Status?.ToString() == "ACTIVE"))))
                throw new SquareWorkerProbeRejectedException(production ? "Square did not confirm a UK location using GBP for this seller."
                    : "Square did not confirm a location for this Sandbox seller.");
            return expected;
        }

        private static SquareClient Client(string origin, string token, HttpClient http = null) => new(token,
            new ClientOptions { BaseUrl = SquareOAuthTokenService.ValidateSquareOrigin(origin), HttpClient = http ?? ReadClient });

        public static Task<RetrieveTokenStatusResponse> RetrieveStatusAsync(string origin, string token, CancellationToken ct) =>
            Client(origin, token).OAuth.RetrieveTokenStatusAsync(cancellationToken: ct);

        internal static async Task ValidateRefreshedGrantAsync(BaseCredential credential, ObtainTokenResponse result,
            string origin, CancellationToken ct, Func<string, string, CancellationToken, Task<RetrieveTokenStatusResponse>> readStatus)
        {
            var binding = SquareOAuthTokenMetadata.FromStoredValue(credential.SupplimentalData2);
            if (origin != SquareOAuthEnvironment.ProductionBaseUrl || binding?.SquareOAuthApplicationId is not > 0)
                return;
            var expected = SquareOAuthReadScopes.ExpectedFrom(binding.SquareScopes);
            if (binding.SquareEnvironment != SquareOAuthEnvironment.Production || string.IsNullOrWhiteSpace(binding.SquareMerchantId) ||
                string.IsNullOrWhiteSpace(result?.AccessToken) || binding.SquareMerchantId != result.MerchantId ||
                binding.SquareScopes == null || binding.SquareScopes.Length != expected.Length ||
                !new HashSet<string>(expected, StringComparer.Ordinal).SetEquals(binding.SquareScopes))
                throw new SquareWorkerProbeRejectedException("The refreshed token does not match a complete recorded Production grant.");
            var status = await (readStatus ?? RetrieveStatusAsync)(origin, result.AccessToken, ct);
            if (status == null || status.Errors?.Any() == true || string.IsNullOrWhiteSpace(credential.ClientId) ||
                status.ClientId != credential.ClientId || status.MerchantId != binding.SquareMerchantId ||
                !new HashSet<string>(expected, StringComparer.Ordinal).SetEquals(status.Scopes ?? []))
                throw new SquareWorkerProbeRejectedException("Square did not verify the same app, seller, and selected permissions after refresh.");
        }

        private static Task<ListLocationsResponse> ListLocationsAsync(string origin, string token, CancellationToken ct) =>
            Client(origin, token).Locations.ListAsync(cancellationToken: ct);
    }
}
