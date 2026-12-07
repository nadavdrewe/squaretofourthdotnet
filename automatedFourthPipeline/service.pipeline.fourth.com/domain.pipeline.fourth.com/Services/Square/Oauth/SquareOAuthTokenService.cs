using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using Square;
using Square.OAuth;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    /// <summary>
    /// Gets and refreshes token for Oauth services
    /// </summary>
    public class SquareOAuthTokenService
    {
        private static readonly HttpClient TokenHttpClient = new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = 64 * 1024
        };
        private static readonly JsonSerializerOptions TokenJson = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        private readonly HttpClient _tokenHttpClient;

        public SquareOAuthTokenService() : this(TokenHttpClient) { }

        protected SquareOAuthTokenService(HttpClient tokenHttpClient) =>
            _tokenHttpClient = tokenHttpClient ?? throw new ArgumentNullException(nameof(tokenHttpClient));
        public static void ApplyTokenResponse(
            BaseCredential credential,
            ObtainTokenResponse result,
            bool requireRefreshToken = false,
            string environment = null,
            IEnumerable<string> scopes = null,
            int? squareOAuthApplicationId = null)
        {
            if (credential == null)
            {
                throw new InvalidOperationException("Square credential not found.");
            }

            if (result == null || string.IsNullOrWhiteSpace(result.AccessToken))
            {
                throw new InvalidOperationException("Square OAuth token response did not include an access token.");
            }

            if (requireRefreshToken && string.IsNullOrWhiteSpace(result.RefreshToken))
            {
                throw new InvalidOperationException("Square OAuth token response did not include a refresh token.");
            }

            var existingMetadata = SquareOAuthTokenMetadata.FromStoredValue(credential.SupplimentalData2);
            if (!requireRefreshToken && !string.IsNullOrWhiteSpace(existingMetadata?.SquareMerchantId))
            {
                if (string.IsNullOrWhiteSpace(result.MerchantId))
                    throw new InvalidOperationException("Square refresh response did not confirm the connected merchant.");
                if (!string.Equals(existingMetadata.SquareMerchantId, result.MerchantId, StringComparison.Ordinal))
                    throw new InvalidOperationException("Square refresh response belongs to a different merchant.");
            }

            credential.LatestAccessToken = result.AccessToken;
            if (!string.IsNullOrWhiteSpace(result.RefreshToken))
            {
                credential.RefreshToken = result.RefreshToken;
            }

            credential.WhenUpdatedUTC = DateTime.UtcNow;
            credential.SupplimentalData2 = SquareOAuthTokenMetadata.Serialize(new SquareOAuthTokenMetadata
            {
                SquareMerchantId = !string.IsNullOrWhiteSpace(result.MerchantId) ? result.MerchantId :
                    requireRefreshToken ? null : existingMetadata?.SquareMerchantId,
                SquareTokenType = result.TokenType,
                SquareAccessTokenExpiresAt = result.ExpiresAt,
                SquareShortLived = result.ShortLived ?? false,
                RefreshedAtUtc = credential.WhenUpdatedUTC,
                SquareEnvironment = SquareOAuthEnvironment.Normalize(
                    environment ?? existingMetadata?.SquareEnvironment),
                SquareScopes = scopes?.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToArray()
                    ?? existingMetadata?.SquareScopes,
                SquareOAuthApplicationId = squareOAuthApplicationId ?? existingMetadata?.SquareOAuthApplicationId
            });
        }

        public static bool IsRefreshDue(BaseCredential credential, DateTime utcNow)
        {
            if (string.IsNullOrWhiteSpace(credential?.RefreshToken))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(credential.LatestAccessToken))
            {
                return true;
            }

            return SquareOAuthTokenMetadata.FromStoredValue(credential.SupplimentalData2)?.IsRefreshDue(utcNow) ?? true;
        }

        public static string GetCredentialBaseUrl(BaseCredential credential)
        {
            var metadata = SquareOAuthTokenMetadata.FromStoredValue(credential?.SupplimentalData2);
            var requested = credential?.BaseEndpoint;
            var environment = metadata?.SquareEnvironment;
            var origin = string.IsNullOrWhiteSpace(requested)
                ? SquareOAuthEnvironment.GetBaseUrl(environment) : ValidateSquareOrigin(requested);
            if (!string.IsNullOrWhiteSpace(environment) && origin != SquareOAuthEnvironment.GetBaseUrl(environment))
                throw new InvalidOperationException("Square credential environment does not match its API endpoint.");
            return origin;
        }

        public static string ValidateSquareOrigin(string url)
        {
            var origin = url?.TrimEnd('/');
            if (origin != SquareOAuthEnvironment.ProductionBaseUrl && origin != SquareOAuthEnvironment.SandboxBaseUrl)
                throw new InvalidOperationException("Square credentials require an official Square API origin.");
            return origin;
        }

        public static void ValidateApplicationBinding(BaseCredential credential, SquareOAuthApplication application, string origin)
        {
            var metadata = SquareOAuthTokenMetadata.FromStoredValue(credential.SupplimentalData2);
            if (metadata?.SquareOAuthApplicationId is int id && (application == null || application.Id != id))
                throw new InvalidOperationException("Bound Square OAuth application is missing.");
            if (application != null && (!application.Active ||
                SquareOAuthEnvironment.GetBaseUrl(application.Environment) != origin ||
                (!string.IsNullOrWhiteSpace(credential.ClientId) && credential.ClientId != application.ApplicationId)))
                throw new InvalidOperationException("Square OAuth application is inactive or does not match the credential.");
        }

        public Task<ObtainTokenResponse> GetSquareOauthAccessToken(string clientId,
            string clientSecret,
            string code,
            string redirectUri,
            string environment,
            CancellationToken cancellationToken = default)
        {
            var body = new ObtainTokenRequest
            {
                ClientId = clientId,
                GrantType = "authorization_code",
                ClientSecret = clientSecret,
                Code = code,
                RedirectUri = redirectUri
            };

            return RequestTokenAsync(SquareOAuthEnvironment.GetBaseUrl(environment), body,
                "Square OAuth token exchange failed.", cancellationToken);
        }

        public Task<ObtainTokenResponse> RefreshSquareToken(string clientId,
            string clientSecret,
            string refreshToken,
            string redirectUri = null,
            string baseUrl = null,
            CancellationToken cancellationToken = default)
        {
            var body = new ObtainTokenRequest
            {
                ClientId = clientId,
                GrantType = "refresh_token",
                ClientSecret = clientSecret,
                RefreshToken = refreshToken,
                RedirectUri = redirectUri
            };

            return RequestTokenAsync(string.IsNullOrWhiteSpace(baseUrl) ? SquareOAuthEnvironment.ProductionBaseUrl : baseUrl,
                body, "Square OAuth token refresh failed. Verify the seller connection.", cancellationToken);
        }

        private async Task<ObtainTokenResponse> RequestTokenAsync(string origin, ObtainTokenRequest body, string safeError,
            CancellationToken cancellationToken)
        {
            // The confidential OAuth grants authenticate with JSON client credentials, not a
            // seller bearer token. The Square SDK client requires a bearer token at construction.
            var endpoint = ValidateSquareOrigin(origin) + "/oauth2/token";
            using var response = await _tokenHttpClient.PostAsJsonAsync(endpoint, body, TokenJson, cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(safeError);
            try
            {
                var result = await response.Content.ReadFromJsonAsync<ObtainTokenResponse>(TokenJson, cancellationToken);
                if (result == null || result.Errors?.Any() == true || !IsBearerValue(result.AccessToken) ||
                    string.IsNullOrWhiteSpace(result.MerchantId) ||
                    (body.GrantType == "authorization_code" && string.IsNullOrWhiteSpace(result.RefreshToken)) ||
                    (result.RefreshToken != null && string.IsNullOrWhiteSpace(result.RefreshToken)) ||
                    !string.Equals(result.TokenType, "bearer", StringComparison.OrdinalIgnoreCase) ||
                    !HasUsableExpiry(result.ExpiresAt, DateTimeOffset.UtcNow))
                    throw new InvalidOperationException(safeError);
                return result;
            }
            catch (JsonException)
            {
                // Never put a vendor response body into logs or portal errors.
                throw new InvalidOperationException(safeError);
            }
        }

        private static bool IsBearerValue(string value) => !string.IsNullOrEmpty(value) &&
            System.Text.RegularExpressions.Regex.IsMatch(value, @"\A[A-Za-z0-9._~+/-]+=*\z");

        private static bool HasUsableExpiry(string value, DateTimeOffset now) =>
            value != null &&
            (value.EndsWith("Z", StringComparison.Ordinal) ||
                (value.Length >= 6 && value[^6] is '+' or '-' && value[^3] == ':')) &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var expires) &&
            expires > now;
    }
}
