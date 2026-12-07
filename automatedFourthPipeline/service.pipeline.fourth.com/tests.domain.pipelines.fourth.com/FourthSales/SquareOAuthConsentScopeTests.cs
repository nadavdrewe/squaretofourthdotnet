using System.Linq;
using System;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Shouldly;
using Square;
using web.pipeline.fourth.com.Controllers;
using web.pipeline.fourth.com.Models;
using web.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareOAuthConsentScopeTests
    {
        [TestCase(false)]
        [TestCase(true)]
        [TestCase(false, false)]
        public async Task PortalRequestsAndPersistsOnlyTheSelectedReadPermissions(bool attendance, bool keyAvailable = true)
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Brands.Add(new Brand { Id = 1, Name = "Brand", Active = true });
            db.ClientAccesses.Add(new ClientAccess { BrandId = 1, UserId = "owner", IsOwner = true,
                Email = "owner@example.invalid", Active = true });
            db.SquareOAuthApplications.Add(new SquareOAuthApplication
            {
                Id = 1, Name = "Mock", ApplicationId = "app", ClientSecret = "fake", Environment = "Production",
                RedirectUri = "https://portal.example/oauthredirect/accept", Active = true
            });
            await db.SaveChangesAsync();
            var controller = new OauthLoginController(db, new SquareOAuthConfigurationService(
                Options.Create(new SquareOAuthOptions()), db), new ClientAccessService(db),
                new SquareOAuthSecretStorage(keyAvailable ? "fixture" : null, _ => Convert.ToBase64String(new byte[32])))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "owner")], "test"))
                } }
            };
            (await controller.Authorize(2, 1, attendance)).ShouldBeOfType<ForbidResult>();
            var result = await controller.Authorize(1, 1, attendance);
            if (!keyAvailable)
            {
                result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(503);
                (await db.CredentialsPool.AnyAsync()).ShouldBeFalse();
                return;
            }
            var redirect = result.ShouldBeOfType<RedirectResult>();
            var query = QueryHelpers.ParseQuery(new System.Uri(redirect.Url).Query);
            query.ContainsKey("redirect_uri").ShouldBeFalse();
            query["session"].ToString().ShouldBe("false");
            var requested = query["scope"].ToString().Split(' ');
            requested.Contains("TIMECARDS_READ").ShouldBe(attendance);
            SquareOAuthReadScopes.MissingSalesScopes(requested).ShouldBeEmpty();
            requested.Any(x => x.EndsWith("_WRITE")).ShouldBeFalse();
            var stored = await db.CredentialsPool.SingleAsync();
            JsonSerializer.Deserialize<SquareOAuthPendingAuthorization>(stored.SupplimentalData1).Scopes.ShouldBe(requested);
            stored.Active.ShouldBeFalse();
        }

        [TestCase("https://portal.example/oauthredirect/accept", true)]
        [TestCase("http://portal.example/oauthredirect/accept", false)]
        [TestCase("https://portal.example/oauthredirect/accept?state=override", false)]
        [TestCase("https://portal.example/oauthredirect/accept#fragment", false)]
        [TestCase("https://someone@portal.example/oauthredirect/accept", false)]
        [TestCase("https://portal.example/wrong/oauthredirect/accept", false)]
        public void AcceptsOnlySafeCallbackUrls(string url, bool expected)
        {
            var config = new SquareOAuthConfigurationService(Options.Create(new SquareOAuthOptions()), null);
            var app = new SquareOAuthApplication { Active = true, Name = "Fixture", ApplicationId = "app",
                ClientSecret = "fixture", Environment = "Production", RedirectUri = url };
            config.TryValidate(app, out _, out _).ShouldBe(expected);
        }

        [Test]
        public async Task AppPreflightRequiresAnExactCallbackAndReadableProtectedSecretWithoutWrites()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            const string callback = "https://portal.example/oauthredirect/accept";
            var app = new SquareOAuthApplication { Id = 1, Active = true, Name = "Fixture", ApplicationId = "app",
                Environment = "Production", RedirectUri = callback, ClientSecret = "legacy-secret" };
            db.SquareOAuthApplications.Add(app);
            await db.SaveChangesAsync();
            var storage = new SquareOAuthSecretStorage("fixture", _ => Convert.ToBase64String(new byte[32]));
            SquareOAuthAppPreflightRequest.TryParse([SquareOAuthAppPreflightRequest.Command, "1", "Production", callback],
                out var request).ShouldBeTrue();
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() => SquareOAuthAppPreflight.CheckAsync(db, request, storage));
            app.ClientSecret = storage.WriteAppSecret(app, "first-party-fixture-secret");
            await db.SaveChangesAsync();
            await SquareOAuthAppPreflight.CheckAsync(db, request, storage);
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() => SquareOAuthAppPreflight.CheckAsync(db,
                request with { ExpectedCallback = callback + "/" }, storage));
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() => SquareOAuthAppPreflight.CheckAsync(db,
                request with { Environment = "Sandbox" }, storage));
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() => SquareOAuthAppPreflight.CheckAsync(db,
                request, new SquareOAuthSecretStorage("unavailable", _ => null)));
            (await db.SquareOAuthApplications.AsNoTracking().SingleAsync()).ClientSecret.ShouldBe(app.ClientSecret);
            (await db.CredentialsPool.AnyAsync()).ShouldBeFalse();
        }

        [Test]
        public void AttendanceNeedsBothPerStoreOptInAndTimecardConsent()
        {
            var sales = new SquareOAuthTokenMetadata { SquareScopes = SquareOAuthReadScopes.ForConsent(false) };
            var withAttendance = new SquareOAuthTokenMetadata { SquareScopes = SquareOAuthReadScopes.ForConsent(true) };
            SquareOAuthReadScopes.AttendanceMode(false, false, withAttendance).ShouldBe(SquareAttendanceReadMode.Disabled);
            SquareOAuthReadScopes.AttendanceMode(true, false, sales).ShouldBe(SquareAttendanceReadMode.MissingTimecardConsent);
            SquareOAuthReadScopes.AttendanceMode(false, true, null).ShouldBe(SquareAttendanceReadMode.MissingTimecardConsent);
            SquareOAuthReadScopes.AttendanceMode(true, true, withAttendance).ShouldBe(SquareAttendanceReadMode.Normalized);
            SquareOAuthReadScopes.AttendanceMode(false, true, withAttendance).ShouldBe(SquareAttendanceReadMode.LegacyPreview);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ProductionActivationChecksGrantedScopesAndSellerLocationBeforeReturningVerifiedScope(bool attendance)
        {
            var request = SquareOAuthReadScopes.ForConsent(attendance);
            var token = new ObtainTokenResponse { AccessToken = "demo", RefreshToken = "demo-refresh", MerchantId = "merchant" };
            var status = new RetrieveTokenStatusResponse { ClientId = "app", MerchantId = "merchant", Scopes = request };
            var location = new Location { Id = "loc", Country = Country.Gb, Currency = Currency.Gbp, MerchantId = "merchant" };
            var locationCalls = 0;
            (await Run()).ShouldBe(request);
            foreach (var required in request)
            {
                status = status with { Scopes = request.Where(x => x != required).ToArray() };
                (await Should.ThrowAsync<SquareWorkerProbeRejectedException>(Run)).Message.ShouldContain("all requested");
            }
            foreach (var unexpected in attendance ? new[] { "PAYMENTS_WRITE", "CUSTOMERS_READ" } :
                new[] { "TIMECARDS_READ", "PAYMENTS_WRITE_ADDITIONAL_RECIPIENTS", "CUSTOMERS_READ" })
            {
                status = status with { Scopes = [.. request, unexpected] };
                (await Should.ThrowAsync<SquareWorkerProbeRejectedException>(Run)).Message.ShouldContain("additional");
            }
            status = status with { Scopes = request, ClientId = "other-app" };
            await Should.ThrowAsync<SquareWorkerProbeRejectedException>(Run);
            locationCalls.ShouldBe(1);
            status = status with { ClientId = "app" };
            location = location with { Currency = Currency.Usd };
            (await Should.ThrowAsync<SquareWorkerProbeRejectedException>(Run)).Message.ShouldContain("GBP");

            Task<string[]> Run() => SquareOAuthGrantValidator.ValidateNewGrantAsync("Production", "app", token,
                request, CancellationToken.None,
                (origin, actualToken, _) =>
                {
                    origin.ShouldBe(SquareOAuthEnvironment.ProductionBaseUrl);
                    actualToken.ShouldBe("demo");
                    return Task.FromResult(status);
                },
                (_, _, _) =>
                {
                    locationCalls++;
                    return Task.FromResult(new ListLocationsResponse { Locations = [location] });
                });
        }

        [Test]
        public async Task SandboxDoesNotIntrospectProductionTokens()
        {
            var expected = SquareOAuthReadScopes.ForConsent(true);
            var token = new ObtainTokenResponse { AccessToken = "sandbox", RefreshToken = "sandbox-refresh", MerchantId = "sample" };
            var scopes = await SquareOAuthGrantValidator.ValidateNewGrantAsync("Sandbox", "test-app", token, expected,
                CancellationToken.None,
                (_, _, _) => throw new InvalidOperationException("Unexpected production token status call."),
                (origin, _, _) =>
                {
                    origin.ShouldBe(SquareOAuthEnvironment.SandboxBaseUrl);
                    return Task.FromResult(new ListLocationsResponse { Locations = [new Location { Id = "sample-shop",
                        MerchantId = "sample", Country = Country.Us, Currency = Currency.Usd }] });
                });
            scopes.ShouldBe(expected);
        }
    }
}
