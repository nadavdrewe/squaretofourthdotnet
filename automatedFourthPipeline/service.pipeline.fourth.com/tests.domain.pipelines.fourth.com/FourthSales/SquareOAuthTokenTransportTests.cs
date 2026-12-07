using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using NUnit.Framework;
using Shouldly;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareOAuthTokenTransportTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task AmbiguousSquareFailureDoesNotReplayTokenRequest(bool refresh)
        {
            using var handler = new SquareTokenEndpoint(refresh, unavailable: true);
            using var http = new HttpClient(handler);
            var service = new TestTokenService(http);
            await Should.ThrowAsync<InvalidOperationException>(async () =>
            {
                if (refresh)
                    await service.RefreshSquareToken("test-client", "test-secret", "test-refresh",
                        baseUrl: SquareOAuthEnvironment.SandboxBaseUrl);
                else
                    await service.GetSquareOauthAccessToken("test-client", "test-secret", "test-code",
                        "http://localhost/callback", SquareOAuthEnvironment.Sandbox);
            });
            handler.Requests.ShouldBe(1);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ReadsSquareTokenWithoutAnExistingBearerToken(bool refresh)
        {
            using var handler = new SquareTokenEndpoint(refresh, unavailable: false);
            using var http = new HttpClient(handler);
            var service = new TestTokenService(http);
            var result = refresh
                ? await service.RefreshSquareToken("test-client", "test-secret", "test-refresh", baseUrl: SquareOAuthEnvironment.SandboxBaseUrl)
                : await service.GetSquareOauthAccessToken("test-client", "test-secret", "test-code", "http://localhost/callback",
                    SquareOAuthEnvironment.Sandbox);
            result.AccessToken.ShouldBe("fixture-access");
            result.RefreshToken.ShouldBe("fixture-refresh");
            result.MerchantId.ShouldBe("fixture-seller");
            handler.Requests.ShouldBe(1);
        }

        private sealed class TestTokenService(HttpClient http) : SquareOAuthTokenService(http);

        [TestCase(false, "expired")]
        [TestCase(true, "expired")]
        [TestCase(true, "no-offset")]
        [TestCase(false, "no-expiry")]
        [TestCase(true, "wrong-type")]
        [TestCase(true, "no-seller")]
        [TestCase(false, "no-seller")]
        [TestCase(false, "no-refresh")]
        [TestCase(true, "bad-access")]
        [TestCase(true, "blank-refresh")]
        [TestCase(true, "errors")]
        public async Task SuccessfulHttpResponseCannotReturnAnUnusableGrant(bool refresh, string fault)
        {
            using var handler = new SquareTokenEndpoint(refresh, unavailable: false, fault: fault);
            using var http = new HttpClient(handler);
            var service = new TestTokenService(http);
            await Should.ThrowAsync<InvalidOperationException>(async () =>
            {
                if (refresh)
                    await service.RefreshSquareToken("test-client", "test-secret", "test-refresh",
                        baseUrl: SquareOAuthEnvironment.SandboxBaseUrl);
                else
                    await service.GetSquareOauthAccessToken("test-client", "test-secret", "test-code",
                        "http://localhost/callback", SquareOAuthEnvironment.Sandbox);
            });
            handler.Requests.ShouldBe(1);
        }

        private sealed class SquareTokenEndpoint(bool refresh, bool unavailable, string fault = null) : HttpMessageHandler
        {
            public int Requests { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                ++Requests;
                request.Method.ShouldBe(HttpMethod.Post);
                request.RequestUri.Host.ShouldBe("connect.squareupsandbox.com");
                request.RequestUri.AbsolutePath.ShouldBe("/oauth2/token");
                request.Headers.Authorization.ShouldBeNull();
                using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
                var body = json.RootElement;
                body.GetProperty("client_id").GetString().ShouldBe("test-client");
                body.GetProperty("client_secret").GetString().ShouldBe("test-secret");
                body.GetProperty("grant_type").GetString().ShouldBe(refresh ? "refresh_token" : "authorization_code");
                body.GetProperty(refresh ? "refresh_token" : "code").GetString().ShouldBe(refresh ? "test-refresh" : "test-code");
                body.TryGetProperty(refresh ? "code" : "refresh_token", out _).ShouldBeFalse();
                if (!refresh) body.GetProperty("redirect_uri").GetString().ShouldBe("http://localhost/callback");
                return new HttpResponseMessage(unavailable ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                {
                    Content = new StringContent(unavailable ? "{}" : JsonSerializer.Serialize(new
                    {
                        access_token = fault == "bad-access" ? "invalid access" : "fixture-access",
                        refresh_token = fault == "no-refresh" ? null : fault == "blank-refresh" ? " " : "fixture-refresh",
                        merchant_id = fault == "no-seller" ? null : "fixture-seller",
                        errors = fault == "errors" ? new[] { new { category = "API_ERROR", code = "INTERNAL_SERVER_ERROR" } } : null,
                        expires_at = fault switch
                        {
                            "expired" => DateTimeOffset.UtcNow.AddDays(-1).ToString("O"),
                            "no-offset" => DateTimeOffset.UtcNow.AddDays(2).ToString("yyyy-MM-dd'T'HH:mm:ss"),
                            "no-expiry" => null,
                            _ => DateTimeOffset.UtcNow.AddDays(2).ToString("O")
                        },
                        token_type = fault == "wrong-type" ? "unsupported" : "bearer"
                    }), System.Text.Encoding.UTF8, "application/json")
                };
            }
        }
    }
}
