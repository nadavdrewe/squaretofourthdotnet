using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Square;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareSandboxOAuthSmokeTests
    {
        public const string Callback = "http://localhost:54731/square-oauth/callback";
        private const string BaseAddress = "http://localhost:54731";

        [Test]
        [Explicit("Requires live Sandbox seller consent. Exchanges and refreshes an OAuth grant; no production or Fourth calls.")]
        public async Task SandboxSellerConsentThenRefreshAndRead()
        {
            var id = Environment.GetEnvironmentVariable("FOURTH_PIPELINE_SANDBOX_OAUTH_APP_ID");
            var secret = Environment.GetEnvironmentVariable("FOURTH_PIPELINE_SANDBOX_OAUTH_APP_SECRET");
            Assert.That(id?.StartsWith("sandbox-", StringComparison.Ordinal) == true && !string.IsNullOrWhiteSpace(secret),
                "Supply the sandbox application ID and secret through process environment variables.");
            var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var returned = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders(); // Don't log the callback query string.
            builder.WebHost.UseUrls(BaseAddress);
            await using var app = builder.Build();
            app.MapGet("/square-oauth/callback", (HttpRequest request) =>
            {
                var incoming = request.Query["state"];
                if (incoming.Count != 1 || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(incoming[0] ?? string.Empty), Encoding.UTF8.GetBytes(state)))
                    return Results.BadRequest("State did not match this local OAuth test.");
                var codes = request.Query["code"];
                if (codes.Count != 1 || string.IsNullOrWhiteSpace(codes[0]) || request.Query.ContainsKey("error"))
                {
                    returned.TrySetException(new InvalidOperationException("Square did not return a consent code."));
                    return Results.BadRequest("Consent was not completed.");
                }
                returned.TrySetResult(codes[0]);
                return Results.Text("Square consent returned. Token exchange and refresh are running locally.");
            });
            await app.StartAsync();
            var authorize = QueryHelpers.AddQueryString(SquareEnvironment.Sandbox + "/oauth2/authorize",
                new System.Collections.Generic.Dictionary<string, string>
                {
                    ["client_id"] = id, ["redirect_uri"] = Callback, ["state"] = state,
                    ["scope"] = string.Join(" ", SquareOAuthReadScopes.ForConsent(false))
                });
            var link = Path.Combine(Path.GetTempPath(), "square-sandbox-consent-" +
                DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".txt");
            await using (var stream = new FileStream(link, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            await using (var writer = new StreamWriter(stream))
                await writer.WriteAsync(authorize);
            try
            {
                var code = await returned.Task.WaitAsync(TimeSpan.FromMinutes(4));
                var tokens = new SquareOAuthTokenService();
                var initial = await tokens.GetSquareOauthAccessToken(id, secret, code, Callback, "Sandbox");
                Assert.That(initial != null && !string.IsNullOrWhiteSpace(initial.AccessToken) &&
                    !string.IsNullOrWhiteSpace(initial.RefreshToken) && !string.IsNullOrWhiteSpace(initial.MerchantId),
                    "Square exchange did not provide access, refresh and seller evidence.");
                var refreshed = await tokens.RefreshSquareToken(id, secret, initial.RefreshToken, Callback, SquareEnvironment.Sandbox);
                Assert.That(refreshed != null && !string.IsNullOrWhiteSpace(refreshed.AccessToken) &&
                    refreshed.MerchantId == initial.MerchantId, "Refresh did not return access for the same sandbox seller.");
                var client = new SquareClient(refreshed.AccessToken, new ClientOptions { BaseUrl = SquareEnvironment.Sandbox });
                var locations = await client.Locations.ListAsync();
                var wanted = Environment.GetEnvironmentVariable("FOURTH_PIPELINE_SANDBOX_SQUARE_LOCATION_ID");
                Assert.That(!string.IsNullOrWhiteSpace(wanted) && locations.Errors?.Any() != true &&
                    locations.Locations?.Any(x => x.Id == wanted && x.MerchantId == initial.MerchantId) == true,
                    "The refreshed token did not resolve the specified location for the authorized sandbox seller.");
                TestContext.WriteLine("Sandbox consent, code exchange, refresh, and scoped location read passed.");
                if (Environment.GetEnvironmentVariable("FOURTH_PIPELINE_SANDBOX_SALES_REPLAY_RECENT") == "1")
                    await SquareSandboxSalesSmokeTests.VerifyCsvAsync(refreshed.AccessToken, replay: true);
            }
            finally
            {
                File.Delete(link);
                await app.StopAsync();
            }
        }
    }
}
