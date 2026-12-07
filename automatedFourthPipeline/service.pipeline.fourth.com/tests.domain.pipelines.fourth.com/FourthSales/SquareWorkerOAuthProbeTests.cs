using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Configs.Store;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using shared.pipeline.fouth.com.Enums;
using shared.pipeline.fourth.com;
using Shouldly;
using Square;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public class SquareWorkerOAuthProbeTests
    {
        [Test]
        public async Task ChecksOneMappedLocationAndRejectsWrongScopeBeforeCallingSquare()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Brands.Add(new Brand { Id = 1, Active = true });
            db.Stores.Add(new Store { Id = 1, BrandId = 1, Active = true });
            db.StoreIntegrations.Add(new StoreIntegration
                { Id = 1, StoreId = 1, Active = true, IntegrationType = IntegrationTypes.SquareToFourthPosSales });
            db.Add(new SquareStoreConfig { Id = 1, StoreIntegrationId = 1, LocationId = "store", Active = true });
            db.SquareOAuthApplications.Add(new SquareOAuthApplication
            {
                Id = 1, Name = "Test", ApplicationId = "app", ClientSecret = "test", Environment = "Production",
                RedirectUri = "https://portal.example/oauthredirect/accept", Active = true
            });
            var credential = new BaseCredential
            {
                Id = 1, Active = true, CredentialType = CredentialTypes.SquareApi, BrandId = 1,
                BaseEndpoint = SquareOAuthEnvironment.ProductionBaseUrl, ClientId = "app"
            };
            SquareOAuthTokenService.ApplyTokenResponse(credential, new ObtainTokenResponse
            {
                AccessToken = "stored-token", RefreshToken = "test-refresh", MerchantId = "seller",
                ExpiresAt = DateTime.UtcNow.AddDays(-1).ToString("O")
            }, true, "Production", squareOAuthApplicationId: 1); // probe must not auto-refresh even when due
            db.CredentialsPool.Add(credential);
            await db.SaveChangesAsync();
            var calls = 0;
            var returnedSeller = "seller";
            var returnedLocation = "store";
            var returnedCountry = Country.Gb;
            LocationStatus? returnedStatus = LocationStatus.Active;
            Task<Location> VerifyCall(string origin, string accessToken, string location, CancellationToken ct)
            {
                calls++;
                origin.ShouldBe(SquareOAuthEnvironment.ProductionBaseUrl);
                accessToken.ShouldBe("stored-token");
                location.ShouldBe("store");
                return Task.FromResult(new Location { Id = returnedLocation, MerchantId = returnedSeller,
                    Country = returnedCountry, Currency = Currency.Gbp, Status = returnedStatus });
            }

            var request = new SquareWorkerProbeRequest(1, 1, "Production", false);
            var mappingVerifier = new SquareStoreLocationVerifier(db);
            var candidate = new Location { Id = "unmapped-shop", MerchantId = "seller", Status = LocationStatus.Active,
                Country = Country.Gb, Currency = Currency.Gbp };
            Task<int> VerifyMapping() => mappingVerifier.VerifyAsync(1, "unmapped-shop", CancellationToken.None,
                (_, token, locationId, _) =>
                {
                    token.ShouldBe("stored-token");
                    locationId.ShouldBe("unmapped-shop");
                    return Task.FromResult(candidate);
                });
            (await VerifyMapping()).ShouldBe(1);
            candidate = candidate with { MerchantId = "another-seller" };
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(VerifyMapping);
            candidate = candidate with { MerchantId = "seller", Currency = Currency.Usd };
            (await Should.ThrowAsync<SquareWorkerProbeRejectedException>(VerifyMapping)).Message.ShouldContain("GBP");

            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                SquareWorkerOAuthProbe.VerifyAsync(db, request with { BrandId = 2 }, CancellationToken.None, VerifyCall));
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                SquareWorkerOAuthProbe.VerifyAsync(db, request with { Environment = "Sandbox" }, CancellationToken.None, VerifyCall));
            calls.ShouldBe(0);
            (await SquareWorkerOAuthProbe.VerifyAsync(db, request, CancellationToken.None, VerifyCall))
                .ShouldBe(SquareWorkerProbeOutcome.ScopedReadPassed);
            calls.ShouldBe(1);

            returnedSeller = "other";
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                SquareWorkerOAuthProbe.VerifyAsync(db, request, CancellationToken.None, VerifyCall));
            returnedSeller = "seller";
            returnedLocation = "other";
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                SquareWorkerOAuthProbe.VerifyAsync(db, request, CancellationToken.None, VerifyCall));
            calls.ShouldBe(3);

            returnedLocation = "store";
            var scoped = request with { CheckSalesScopes = true };
            string[] scopes = ["MERCHANT_PROFILE_READ", "ORDERS_READ", "PAYMENTS_READ", "ITEMS_READ", "EMPLOYEES_READ"];
            var statusApp = "app";
            var statusCalls = 0;
            Task<RetrieveTokenStatusResponse> TokenStatus(string origin, string token, CancellationToken ct)
            {
                statusCalls++;
                origin.ShouldBe(SquareOAuthEnvironment.ProductionBaseUrl);
                token.ShouldBe("stored-token");
                return Task.FromResult(new RetrieveTokenStatusResponse { ClientId = statusApp, MerchantId = "seller", Scopes = scopes });
            }
            (await SquareWorkerOAuthProbe.VerifyAsync(db, scoped, CancellationToken.None, VerifyCall, TokenStatus))
                .ShouldBe(SquareWorkerProbeOutcome.ScopedReadPassed);
            scopes = ["MERCHANT_PROFILE_READ", "ORDERS_READ", "ITEMS_READ", "EMPLOYEES_READ"];
            var missing = await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                SquareWorkerOAuthProbe.VerifyAsync(db, scoped, CancellationToken.None, VerifyCall, TokenStatus));
            missing.Message.ShouldContain("PAYMENTS_READ");
            missing.Message.ShouldNotContain("TIMECARDS_READ");
            statusApp = "wrong-app";
            (await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                SquareWorkerOAuthProbe.VerifyAsync(db, scoped, CancellationToken.None, VerifyCall, TokenStatus)))
                .Message.ShouldContain("application and seller");
            returnedCountry = Country.Us;
            (await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                SquareWorkerOAuthProbe.VerifyAsync(db, scoped, CancellationToken.None, VerifyCall, TokenStatus)))
                .Message.ShouldContain("GBP");
            statusCalls.ShouldBe(3);

            returnedCountry = Country.Gb;
            foreach (var status in new LocationStatus?[] { LocationStatus.Inactive, null })
            {
                returnedStatus = status;
                await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                    SquareWorkerOAuthProbe.VerifyAsync(db, scoped, CancellationToken.None, VerifyCall, TokenStatus));
            }
            statusCalls.ShouldBe(3);

            returnedStatus = LocationStatus.Active;
            statusApp = "app";
            scopes = SquareOAuthReadScopes.ForConsent(false);
            using var orders = new OrdersFixture();
            using var ordersClient = new HttpClient(orders);
            var withSalesRead = request with { CheckSalesRead = true };
            Task<SquareWorkerProbeOutcome> ReadSales() => SquareWorkerOAuthProbe.VerifyAsync(db, withSalesRead,
                CancellationToken.None, VerifyCall, TokenStatus, ordersHttpClient: ordersClient);
            (await ReadSales()).ShouldBe(SquareWorkerProbeOutcome.ScopedReadPassed);
            orders.Response = "{}";
            (await Should.ThrowAsync<SquareWorkerProbeRejectedException>(ReadSales)).Message.ShouldContain("No completed order");
            orders.Response = """{"order_entries":[{"order_id":"fixture","location_id":"another-shop"}]}""";
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(ReadSales);
            statusApp = "wrong-app";
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(ReadSales);
            orders.Calls.ShouldBe(3);

            db.Add(new SquareStoreConfig { Id = 2, StoreIntegrationId = 1, LocationId = "duplicate", Active = true });
            await db.SaveChangesAsync();
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() =>
                SquareWorkerOAuthProbe.VerifyAsync(db, request, CancellationToken.None, VerifyCall));
            calls.ShouldBe(13);

            // Grant-only verification works without a usable store mapping (there are
            // two active mappings above) and performs no location or order request.
            var grantRequest = new SquareWorkerProbeRequest(1, 0, "Production", false, GrantOnly: true);
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() => SquareWorkerOAuthProbe.VerifyAsync(db,
                grantRequest, CancellationToken.None, VerifyCall, TokenStatus));
            statusApp = "app";
            (await SquareWorkerOAuthProbe.VerifyAsync(db, grantRequest, CancellationToken.None, VerifyCall, TokenStatus))
                .ShouldBe(SquareWorkerProbeOutcome.GrantVerified);
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() => SquareWorkerOAuthProbe.VerifyAsync(db,
                grantRequest with { BrandId = 2 }, CancellationToken.None, VerifyCall, TokenStatus));
            calls.ShouldBe(13);
        }

        [Test]
        public void CommandRequiresExactEnvironmentAndExplicitRefreshOption()
        {
            SquareWorkerProbeRequest.TryParse(new[] { "--verify-square-oauth", "1", "2", "Production" }, out var normal).ShouldBeTrue();
            normal.Refresh.ShouldBeFalse();
            SquareWorkerProbeRequest.TryParse(new[] { "--verify-square-oauth", "1", "2", "Sandbox", "--refresh" }, out var forced).ShouldBeTrue();
            forced.Refresh.ShouldBeTrue();
            SquareWorkerProbeRequest.TryParse(new[] { "--verify-square-oauth", "1", "2", "unknown" }, out _).ShouldBeFalse();
            SquareWorkerProbeRequest.TryParse(new[] { "--verify-square-oauth", "1", "2", "Production", "--force" }, out _).ShouldBeFalse();
            SquareWorkerProbeRequest.TryParse(["--verify-square-oauth", "1", "2", "Production", "--sales-scopes"], out var sales)
                .ShouldBeTrue();
            sales.CheckSalesScopes.ShouldBeTrue();
            sales.Refresh.ShouldBeFalse();
            SquareWorkerProbeRequest.TryParse(["--verify-square-oauth", "1", "2", "Production", "--refresh", "--sales-read"], out var read)
                .ShouldBeTrue();
            (read.CheckSalesRead && read.CheckSalesScopes && read.Refresh).ShouldBeTrue();
            SquareWorkerProbeRequest.TryParse(["--verify-square-oauth", "1", "2", "Sandbox", "--sales-read"], out _).ShouldBeFalse();
            SquareWorkerProbeRequest.TryParse(["--verify-square-oauth", "1", "Production", "--grant-only", "--refresh"],
                out var grant).ShouldBeTrue();
            (grant.GrantOnly && grant.Refresh && grant.StoreIntegrationId == 0).ShouldBeTrue();
            SquareWorkerProbeRequest.TryParse(["--verify-square-oauth", "1", "Sandbox", "--grant-only"], out _).ShouldBeFalse();
            SquareWorkerProbeRequest.TryParse(["--verify-square-oauth", "1", "Production", "--grant-only", "--sales-read"], out _).ShouldBeFalse();
            SquareWorkerProbeRequest.TryParse(["--verify-square-oauth", "1", "2", "Sandbox", "--sales-scopes"], out _).ShouldBeFalse();
            SquareWorkerProbeRequest.TryParse(["--verify-square-oauth", "1", "2", "Production", "--refresh", "--refresh"], out _)
                .ShouldBeFalse();
        }

        private sealed class OrdersFixture : HttpMessageHandler
        {
            public string Response { get; set; } = """{"order_entries":[{"order_id":"fixture","location_id":"store"}]}""";
            public int Calls { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Calls++;
                request.Method.ShouldBe(HttpMethod.Post);
                request.RequestUri.AbsoluteUri.ShouldBe(SquareOAuthEnvironment.ProductionBaseUrl.TrimEnd('/') + "/v2/orders/search");
                request.Headers.Authorization?.ToString().ShouldBe("Bearer stored-token");
                using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                var body = json.RootElement;
                body.GetProperty("return_entries").GetBoolean().ShouldBeTrue();
                body.GetProperty("limit").GetInt32().ShouldBe(1);
                var locations = body.GetProperty("location_ids");
                locations.GetArrayLength().ShouldBe(1);
                locations[0].GetString().ShouldBe("store");
                var filter = body.GetProperty("query").GetProperty("filter");
                filter.GetProperty("state_filter").GetProperty("states")[0].GetString().ShouldBe("COMPLETED");
                var dates = filter.GetProperty("date_time_filter").GetProperty("closed_at");
                (dates.GetProperty("end_at").GetDateTimeOffset() - dates.GetProperty("start_at").GetDateTimeOffset())
                    .ShouldBe(TimeSpan.FromHours(24));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Response, Encoding.UTF8, "application/json") };
            }
        }
    }
}
