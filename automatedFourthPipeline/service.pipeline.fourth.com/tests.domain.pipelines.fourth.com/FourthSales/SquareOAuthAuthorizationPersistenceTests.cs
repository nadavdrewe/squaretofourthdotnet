using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Configs.Store;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using shared.pipeline.fouth.com.Enums;
using shared.pipeline.fourth.com;
using Shouldly;
using Square;
using Square.Locations;
using web.pipeline.fourth.com.Controllers;
using web.pipeline.fourth.com.Models;
using web.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public class SquareOAuthAuthorizationPersistenceTests
    {
        [TestCase("duplicate", 400, 0)]
        [TestCase("denied", 400, 0)]
        [TestCase("empty-code", 400, 0)]
        [TestCase("wrong-state", 400, 0)]
        [TestCase("missing-key", 503, 0)]
        [TestCase("unavailable", 502, 1)]
        public async Task FailedPortalCallbackNeverReplacesActiveSeller(string fault, int status, int tokenPosts)
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Brands.Add(new Brand { Id = 1, Active = true });
            db.SquareOAuthApplications.Add(Application(1, "Production"));
            var now = DateTime.UtcNow;
            var live = Pending(1, now);
            live.Active = true;
            live.SupplimentalData1 = null;
            SquareOAuthTokenService.ApplyTokenResponse(live, Token("seller"), true, "Production", squareOAuthApplicationId: 1);
            db.CredentialsPool.AddRange(live, Pending(2, now));
            await db.SaveChangesAsync();

            using var endpoint = new UnavailableTokenEndpoint();
            using var http = new HttpClient(endpoint);
            var controller = new OauthRedirectController(db, new FixtureTokenService(http),
                new SquareOAuthConfigurationService(Options.Create(new SquareOAuthOptions()), db),
                new SquareOAuthSecretStorage(fault == "missing-key" ? null : "fixture",
                    _ => Convert.ToBase64String(new byte[32])), new FixtureGrantValidator(http))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            if (fault == "duplicate")
                controller.Request.QueryString = new QueryString("?code=test-code&code=other&state=2_nonce");

            var result = await controller.Accept(fault == "empty-code" ? null : "test-code", null,
                fault == "wrong-state" ? "2_wrong-nonce" : "2_nonce", fault == "denied" ? "access_denied" : null);
            ((result as ObjectResult)?.StatusCode).ShouldBe(status);
            controller.Response.Headers.CacheControl.ToString().ShouldBe("no-store");
            controller.Response.Headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");
            endpoint.Requests.ShouldBe(tokenPosts);
            var after = await db.CredentialsPool.AsNoTracking().SingleAsync(x => x.Active);
            after.Id.ShouldBe(1);
            after.LatestAccessToken.ShouldBe("test-access");
            var pending = await db.CredentialsPool.AsNoTracking().SingleAsync(x => x.Id == 2);
            if (fault == "unavailable")
            {
                pending.SupplimentalData1.ShouldBeNull();
                (await controller.Accept("test-code", null, "2_nonce", null)).ShouldBeOfType<BadRequestObjectResult>();
                endpoint.Requests.ShouldBe(1);
            }
            else
                pending.SupplimentalData1.ShouldNotBeNull();
        }

        private sealed class FixtureTokenService(HttpClient http) : SquareOAuthTokenService(http);
        private sealed class FixtureGrantValidator(HttpClient http) : SquareOAuthGrantValidator(http);

        [TestCase(false, null)]
        [TestCase(true, null)]
        [TestCase(true, "inventory-denied")]
        [TestCase(true, "missing-inventory")]
        [TestCase(true, "wrong-seller")]
        public async Task InventoryInvitationAddsOnlyReadScopeAndReplacesThePinnedGrantOnlyAfterVerification(bool upgrade, string fault)
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var app = Application(1, "Production");
            var now = DateTime.UtcNow;
            var storage = FixtureStorage();
            db.Brands.Add(new Brand { Id = 1, Name = "Fixture", Active = true });
            db.SquareOAuthApplications.Add(app);
            if (upgrade)
            {
                var old = Pending(1, now.AddDays(-1));
                old.Active = true;
                old.SupplimentalData1 = null;
                SquareOAuthTokenService.ApplyTokenResponse(old, Token("seller"), true, "Production",
                    scopes: SquareOAuthReadScopes.ForConsent(true), squareOAuthApplicationId: 1);
                storage.ProtectTokens(old);
                db.CredentialsPool.Add(old);
            }
            await db.SaveChangesAsync();
            if (upgrade)
                (await SquareConnectionInvites.IssueAsync(db, 1, app, false, "seller", now,
                    includeInventory: true, replacesCredentialId: 1)).ShouldBeNull();
            var code = await SquareConnectionInvites.IssueAsync(db, 1, app, upgrade, upgrade ? "seller" : null, now,
                includeInventory: true, replacesCredentialId: upgrade ? 1 : null);
            code.ShouldNotBeNull();
            var config = new SquareOAuthConfigurationService(Options.Create(new SquareOAuthOptions()), db);
            var entry = new SquareConnectController(db, config, storage)
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            var start = (await entry.Index(code)).ShouldBeOfType<RedirectResult>();
            var query = QueryHelpers.ParseQuery(new Uri(start.Url).Query);
            var expectedScopes = SquareOAuthReadScopes.ForConsent(upgrade, true);
            query["scope"].ToString().Split(' ').ShouldBe(expectedScopes);
            expectedScopes.Any(x => x.EndsWith("_WRITE", StringComparison.Ordinal)).ShouldBeFalse();
            (await db.CredentialsPool.CountAsync(x => x.Active)).ShouldBe(upgrade ? 1 : 0);
            using var vendor = new SuccessfulOAuthEndpoint(expectedScopes, fault);
            using var http = new HttpClient(vendor);
            var callback = new OauthRedirectController(db, new FixtureTokenService(http), config, storage, new FixtureGrantValidator(http))
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            callback.Request.Headers.Cookie = entry.Response.Headers.SetCookie.Single().Split(';')[0];
            db.ChangeTracker.Clear();
            var result = await callback.Accept("test-code", null, query["state"], null);
            var current = await db.CredentialsPool.AsNoTracking().SingleAsync(x => x.Active);
            var invite = await db.SquareConnectionInvites.AsNoTracking().SingleAsync();
            if (fault != null)
            {
                result.ShouldBeAssignableTo<ObjectResult>().StatusCode.ShouldBe(fault == "wrong-seller" ? 409 : 502);
                current.Id.ShouldBe(1);
                (await db.BackupCredentials.CountAsync()).ShouldBe(0);
                invite.CompletedAtUtc.ShouldBeNull();
                return;
            }
            result.ShouldBeOfType<RedirectToActionResult>();
            vendor.InventoryReads.ShouldBe(1);
            invite.CompletedAtUtc.ShouldNotBeNull();
            (await db.BackupCredentials.AsNoTracking().SingleAsync()).IncludesInventory.ShouldBeTrue();
            if (upgrade) current.Id.ShouldNotBe(1);
            (await entry.Index(code)).ShouldBeOfType<ViewResult>();
            entry.ModelState[string.Empty].Errors.Last().ErrorMessage.ShouldContain("already used");
        }

        [Test]
        public async Task InventoryInvitationCannotBeIssuedForSandbox()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var app = Application(1, "Sandbox");
            db.Brands.Add(new Brand { Id = 1, Name = "Fixture", Active = true });
            db.SquareOAuthApplications.Add(app);
            await db.SaveChangesAsync();
            (await SquareConnectionInvites.IssueAsync(db, 1, app, false, null, DateTime.UtcNow, includeInventory: true)).ShouldBeNull();
            (await db.SquareConnectionInvites.CountAsync()).ShouldBe(0);
        }

        [TestCase(false, "seller", true)]
        [TestCase(true, "seller", true)]
        [TestCase(true, "different-seller", false)]
        public async Task CodeOnlyInviteGetsBoundTokensWithoutCreatingPortalAccount(bool attendance, string expectedSeller, bool success)
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var application = Application(1, "Production");
            db.Brands.Add(new Brand { Id = 1, Name = "Preconfigured", Active = true });
            db.SquareOAuthApplications.Add(application);
            await db.SaveChangesAsync();

            var scopes = SquareOAuthReadScopes.ForConsent(attendance);
            var storage = FixtureStorage();
            var config = new SquareOAuthConfigurationService(Options.Create(new SquareOAuthOptions()), db);
            var code = await SquareConnectionInvites.IssueAsync(db, 1, application, attendance, expectedSeller, DateTime.UtcNow);
            var invitation = await db.SquareConnectionInvites.AsNoTracking().SingleAsync();
            invitation.CodeHash.ShouldNotBe(code);
            var httpContext = new DefaultHttpContext();
            var entry = new SquareConnectController(db, config, storage)
            {
                ControllerContext = new ControllerContext { HttpContext = httpContext }
            };
            (await entry.Index("bad code")).ShouldBeOfType<ViewResult>();
            entry.ModelState[string.Empty].Errors.Single().ErrorMessage.ShouldContain("32-character");
            entry.ModelState.Clear();
            var start = (await entry.Index(code.ToLowerInvariant().Insert(16, " \r\n-"))).ShouldBeOfType<RedirectResult>();
            new Uri(start.Url).Host.ShouldBe("connect.squareup.com");
            var query = QueryHelpers.ParseQuery(new Uri(start.Url).Query);
            query["scope"].ToString().Split(' ').ShouldBe(scopes);
            query["session"].ToString().ShouldBe("false");
            start.Url.Contains(code, StringComparison.OrdinalIgnoreCase).ShouldBeFalse();
            var state = query["state"].ToString();
            var cookie = httpContext.Response.Headers.SetCookie.Single();
            cookie.ShouldContain("secure");
            cookie.ShouldContain("httponly");
            var binding = cookie.Split(';')[0];
            (await entry.Index(code)).ShouldBeOfType<ViewResult>();
            entry.ModelState[string.Empty].Errors.Single().ErrorMessage.ShouldContain("already started");

            using var vendor = new SuccessfulOAuthEndpoint(scopes);
            using var http = new HttpClient(vendor);
            var callback = new OauthRedirectController(db, new FixtureTokenService(http), config, storage, new FixtureGrantValidator(http))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            (await callback.Accept("test-code", null, state, null)).ShouldBeOfType<BadRequestObjectResult>();
            vendor.TokenPosts.ShouldBe(0);
            callback.Request.Headers.Cookie = binding;
            db.ChangeTracker.Clear();
            var result = await callback.Accept("test-code", null, state, null);
            var saved = await db.CredentialsPool.AsNoTracking().SingleAsync();
            saved.Active.ShouldBe(success);
            vendor.TokenPosts.ShouldBe(1);
            (await db.ClientAccesses.CountAsync()).ShouldBe(0);
            if (!success)
            {
                result.ShouldBeOfType<ConflictObjectResult>();
                (await db.BackupCredentials.CountAsync()).ShouldBe(0);
                return;
            }
            var redirect = result.ShouldBeOfType<RedirectToActionResult>();
            redirect.ControllerName.ShouldBe("SquareConnect");
            redirect.ActionName.ShouldBe("Complete");
            saved.LatestAccessToken.ShouldStartWith("sqenc:v1:");
            saved.RefreshToken.ShouldStartWith("sqenc:v1:");
            var backup = await db.BackupCredentials.AsNoTracking().SingleAsync();
            backup.IncludesAttendance.ShouldBe(attendance);
            storage.ReadBackupRefreshToken(backup).ShouldBe("fixture-refresh");
            (await callback.Accept("test-code", null, state, null)).ShouldBeOfType<BadRequestObjectResult>();
            (await SquareConnectionInvites.IssueAsync(db, 1, application, false, null, DateTime.UtcNow)).ShouldBeNull();
        }

        [Test]
        public async Task InterruptedInviteCanRestartButAnOlderCallbackCannotActivate()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var app = Application(1, "Production");
            db.Brands.Add(new Brand { Id = 1, Active = true });
            db.SquareOAuthApplications.Add(app);
            await db.SaveChangesAsync();

            var now = DateTime.UtcNow;
            var code = await SquareConnectionInvites.IssueAsync(db, 1, app, false, "seller", now);
            var invite = await db.SquareConnectionInvites.AsNoTracking().SingleAsync();
            var hash = SquareConnectionInvites.CodeHash(code);
            var firstBrowser = SquareConnectionInvites.NewBrowserBinding();
            var (first, oldState) = await SquareConnectionInvites.RedeemAsync(db, invite.Id, hash, app, firstBrowser, now);
            var restartAt = now.Add(SquareConnectionInvites.AttemptLifetime);
            var (tooSoon, _) = await SquareConnectionInvites.RedeemAsync(db, invite.Id, hash, app, firstBrowser, restartAt.AddTicks(-1));
            tooSoon.ShouldBeNull();
            (await SquareOAuthAuthorizationPersistence.TryClaimAsync(db, first, oldState.Nonce, restartAt.AddTicks(-1))).ShouldBeTrue();

            var secondBrowser = SquareConnectionInvites.NewBrowserBinding();
            var (second, newState) = await SquareConnectionInvites.RedeemAsync(db, invite.Id, hash, app, secondBrowser, restartAt);
            second.Id.ShouldNotBe(first.Id);
            newState.Nonce.ShouldNotBe(oldState.Nonce);
            newState.ExpectedMerchantId.ShouldBe("seller");
            newState.Scopes.ShouldBe(oldState.Scopes);
            SquareConnectionInvites.MatchesBrowser(newState, firstBrowser).ShouldBeFalse();
            SquareConnectionInvites.MatchesBrowser(newState, secondBrowser).ShouldBeTrue();

            db.ChangeTracker.Clear();
            var storage = FixtureStorage();
            (await SquareOAuthAuthorizationPersistence.ActivateAsync(db, first.Id, 1, app.Id, app.ApplicationId, app.Environment,
                oldState.Scopes, Token("seller"), storage: storage, connectionInviteId: invite.Id))
                .ShouldBe(SquareOAuthActivationOutcome.NoLongerAvailable);
            (await db.BackupCredentials.CountAsync()).ShouldBe(0);
            (await SquareOAuthAuthorizationPersistence.TryClaimAsync(db, second, newState.Nonce, restartAt)).ShouldBeTrue();
            (await SquareOAuthAuthorizationPersistence.ActivateAsync(db, second.Id, 1, app.Id, app.ApplicationId, app.Environment,
                newState.Scopes, Token("seller"), storage: storage, connectionInviteId: invite.Id))
                .ShouldBe(SquareOAuthActivationOutcome.Connected);
            var (alreadyConnected, _) = await SquareConnectionInvites.RedeemAsync(db, invite.Id, hash, app, secondBrowser,
                restartAt.Add(SquareConnectionInvites.AttemptLifetime));
            alreadyConnected.ShouldBeNull();
        }

        [Test]
        public async Task NewInviteCancelsAnInflightCallbackAndRejectsChangedApplication()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var application = Application(1, "Production");
            db.Brands.Add(new Brand { Id = 1, Active = true });
            db.SquareOAuthApplications.Add(application);
            await db.SaveChangesAsync();
            var now = DateTime.UtcNow;
            var first = await SquareConnectionInvites.IssueAsync(db, 1, application, false, null, now);
            var firstRow = await db.SquareConnectionInvites.AsNoTracking().SingleAsync();
            var (credential, pending) = await SquareConnectionInvites.RedeemAsync(db, firstRow.Id,
                SquareConnectionInvites.CodeHash(first), application, SquareConnectionInvites.NewBrowserBinding(), now);
            (await SquareOAuthAuthorizationPersistence.TryClaimAsync(db, credential, pending.Nonce, now)).ShouldBeTrue();
            var replacement = await SquareConnectionInvites.IssueAsync(db, 1, application, false, null, now);
            db.ChangeTracker.Clear();
            (await SquareOAuthAuthorizationPersistence.ActivateAsync(db, credential.Id, 1, application.Id,
                application.ApplicationId, "Production", pending.Scopes, Token("seller"), storage: FixtureStorage(),
                connectionInviteId: firstRow.Id)).ShouldBe(SquareOAuthActivationOutcome.NoLongerAvailable);
            var fresh = await db.SquareConnectionInvites.AsNoTracking().OrderByDescending(x => x.Id).FirstAsync();
            application.ApplicationId = "changed-app";
            var (blocked, _) = await SquareConnectionInvites.RedeemAsync(db, fresh.Id,
                SquareConnectionInvites.CodeHash(replacement), application, SquareConnectionInvites.NewBrowserBinding(), now);
            blocked.ShouldBeNull();
        }

        [TestCase(47, true)]
        [TestCase(48, false)]
        public async Task ConnectionCodeAllowsFortyEightHoursBeforeTheMerchantStarts(int hoursLater, bool accepted)
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var app = Application(1, "Production");
            db.Brands.Add(new Brand { Id = 1, Active = true });
            db.SquareOAuthApplications.Add(app);
            await db.SaveChangesAsync();
            var now = DateTime.UtcNow;
            var code = await SquareConnectionInvites.IssueAsync(db, 1, app, false, null, now);
            var invite = await db.SquareConnectionInvites.AsNoTracking().SingleAsync();
            (invite.ExpiresAtUtc - invite.CreatedAtUtc).ShouldBe(TimeSpan.FromHours(48));
            var (credential, pending) = await SquareConnectionInvites.RedeemAsync(db, invite.Id,
                SquareConnectionInvites.CodeHash(code), app, SquareConnectionInvites.NewBrowserBinding(), now.AddHours(hoursLater));
            (credential != null).ShouldBe(accepted);
            if (accepted)
                SquareOAuthAuthorizationPersistence.MatchesPending(credential, pending.Nonce, now.AddHours(hoursLater).AddMinutes(11), out _)
                    .ShouldBeFalse();
        }

        [TestCase(false)]
        [TestCase(true)]
        [TestCase(true, "wrong-location")]
        [TestCase(true, "inventory-denied")]
        [TestCase(true, "missing-inventory")]
        public async Task PortalConsentPersistsEncryptedGrantForScopedWorkerSalesReadAfterRefresh(bool inventory, string fault = null)
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            var storage = new SquareOAuthSecretStorage("fixture", _ => Convert.ToBase64String(new byte[32]));
            var scopes = SquareOAuthReadScopes.ForConsent(false, inventory);
            using var endpoint = new SuccessfulOAuthEndpoint(scopes, fault);
            using var http = new HttpClient(endpoint);
            var tokens = new FixtureTokenService(http);
            await using (var portal = new FourthPipelineContext(options))
            {
                await portal.Database.EnsureCreatedAsync();
                portal.Brands.Add(new Brand { Id = 1, Active = true });
                portal.Brands.Add(new Brand { Id = 2, Active = true });
                portal.Stores.Add(new Store { Id = 1, BrandId = 1, Active = true });
                portal.StoreIntegrations.Add(new StoreIntegration
                    { Id = 1, StoreId = 1, Active = true, IntegrationType = IntegrationTypes.SquareToFourthPosSales });
                portal.Add(new SquareStoreConfig { Id = 1, StoreIntegrationId = 1, LocationId = "shop", Active = true });
                portal.SquareOAuthApplications.Add(Application(1, "Production"));
                var now = DateTime.UtcNow;
                var config = new SquareOAuthConfigurationService(Options.Create(new SquareOAuthOptions
                {
                    InventoryReadPilot = inventory ? new() { BrandId = 1, MerchantId = "seller", LocationId = "shop" } : new()
                }), portal);
                if (inventory)
                {
                    var old = Pending(1, now.AddHours(-1));
                    old.Active = true;
                    old.SupplimentalData1 = null;
                    SquareOAuthTokenService.ApplyTokenResponse(old, Token("seller"), true, "Production", scopes: SquareOAuthReadScopes.ForConsent(false), squareOAuthApplicationId: 1);
                    storage.ProtectTokens(old);
                    portal.CredentialsPool.Add(old);
                }
                else
                {
                    var pending = Pending(1, now);
                    pending.SupplimentalData1 = JsonSerializer.Serialize(new SquareOAuthPendingAuthorization
                    {
                        Nonce = "nonce", Environment = "Production", SquareOAuthApplicationId = 1, CreatedAtUtc = now, Scopes = scopes
                    });
                    portal.CredentialsPool.Add(pending);
                }
                await portal.SaveChangesAsync();
                portal.ChangeTracker.Clear();
                var state = "1_nonce";
                if (inventory)
                {
                    var login = new OauthLoginController(portal, config, new ClientAccessService(portal), storage)
                    {
                        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
                    };
                    login.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "Administrator")], "test"));
                    (await login.Authorize(2, 1, includeInventory: true)).ShouldBeOfType<ForbidResult>();
                    var request = (await login.Authorize(1, 1, includeInventory: true)).ShouldBeOfType<RedirectResult>();
                    var query = QueryHelpers.ParseQuery(new Uri(request.Url).Query);
                    query["scope"].ToString().Split(' ').ShouldBe(scopes);
                    state = query["state"].ToString();
                    portal.ChangeTracker.Clear(); // The callback runs in a separate HTTP request.
                }
                var controller = new OauthRedirectController(portal, tokens, config, storage, new FixtureGrantValidator(http))
                {
                    ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
                };
                var callback = await controller.Accept("test-code", null, state, null);
                if (fault != null)
                {
                    callback.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(502);
                    (await portal.CredentialsPool.AsNoTracking().SingleAsync(x => x.Active)).Id.ShouldBe(1);
                    (await portal.BackupCredentials.CountAsync()).ShouldBe(0);
                    endpoint.InventoryReads.ShouldBe(fault == "inventory-denied" ? 1 : 0);
                    return;
                }
                callback.ShouldBeOfType<RedirectToActionResult>();
                (await controller.Accept("test-code", null, state, null)).ShouldBeOfType<BadRequestObjectResult>();
            }
            await using (var renewal = new FourthPipelineContext(options))
            {
                var saved = await renewal.CredentialsPool.AsNoTracking().SingleAsync(x => x.Active);
                saved.Active.ShouldBeTrue();
                saved.LatestAccessToken.ShouldStartWith("sqenc:v1:");
                saved.RefreshToken.ShouldStartWith("sqenc:v1:");
                var originalBackup = await renewal.BackupCredentials.AsNoTracking().SingleAsync();
                originalBackup.IncludesInventory.ShouldBe(inventory);
                originalBackup.EncryptedAccessToken.ShouldStartWith("sqenc:v1:");
                originalBackup.EncryptedAccessToken.ShouldNotBe(saved.LatestAccessToken);
                originalBackup.EncryptedRefreshToken.ShouldNotBe(saved.RefreshToken);
                storage.ReadBackupRefreshToken(originalBackup).ShouldBe("fixture-refresh");
                var refreshed = await tokens.RefreshSquareToken("app", "test-only", storage.ReadRefreshToken(saved),
                    baseUrl: SquareOAuthEnvironment.ProductionBaseUrl);
                (await SquareOAuthRefreshPersistence.TryApplyAsync(renewal, saved, refreshed,
                    SquareOAuthEnvironment.ProductionBaseUrl, storage)).ShouldBeTrue();
                var renewedBackup = await renewal.BackupCredentials.AsNoTracking().SingleAsync();
                renewedBackup.IncludesInventory.ShouldBe(inventory);
                renewedBackup.EncryptedAccessToken.ShouldNotBe(originalBackup.EncryptedAccessToken);
                storage.ReadBackupAccessToken(renewedBackup).ShouldBe("renewed-access");
                if (inventory)
                {
                    renewedBackup.IncludesInventory = false;
                    Should.Throw<InvalidOperationException>(() => storage.ReadBackupAccessToken(renewedBackup));
                }
            }
            await using var worker = new FourthPipelineContext(options);
            var result = await SquareWorkerOAuthProbe.VerifyAsync(worker,
                new(1, 1, "Production", false, CheckSalesRead: true), CancellationToken.None,
                async (origin, access, locationId, ct) =>
                {
                    var response = await Client(origin, access).Locations.GetAsync(new GetLocationsRequest { LocationId = locationId },
                        cancellationToken: ct);
                    return response.Location;
                }, (origin, access, ct) => Client(origin, access).OAuth.RetrieveTokenStatusAsync(cancellationToken: ct),
                readStorage: storage, ordersHttpClient: http);
            result.ShouldBe(SquareWorkerProbeOutcome.ScopedReadPassed);
            endpoint.TokenPosts.ShouldBe(2);
            endpoint.RefreshedLocationReads.ShouldBe(1);
            endpoint.RefreshedStatusReads.ShouldBe(1);
            endpoint.RefreshedOrdersReads.ShouldBe(1);
            endpoint.InventoryReads.ShouldBe(inventory ? 1 : 0);
            var current = await worker.CredentialsPool.AsNoTracking().SingleAsync(x => x.Active);
            current.LatestAccessToken.ShouldStartWith("sqenc:v1:");
            (await SquareOAuthAuthorizationPersistence.DisconnectLocallyAsync(worker, 1, current.Id)).ShouldBeTrue();
            (await worker.BackupCredentials.CountAsync()).ShouldBe(0);

            SquareClient Client(string origin, string token) => new(token, new ClientOptions { BaseUrl = origin, HttpClient = http });
        }

        private sealed class SuccessfulOAuthEndpoint(string[] scopes, string fault = null) : HttpMessageHandler
        {
            public int TokenPosts { get; private set; }
            public int RefreshedLocationReads { get; private set; }
            public int RefreshedStatusReads { get; private set; }
            public int RefreshedOrdersReads { get; private set; }
            public int InventoryReads { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                request.RequestUri.Host.ShouldBe("connect.squareup.com");
                object body;
                switch (request.RequestUri.AbsolutePath)
                {
                    case "/oauth2/token":
                        TokenPosts++;
                        using (var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)))
                        {
                            var field = TokenPosts == 1 ? "code" : "refresh_token";
                            json.RootElement.GetProperty(field).GetString().ShouldBe(TokenPosts == 1 ? "test-code" : "fixture-refresh");
                        }
                        body = new { access_token = TokenPosts == 1 ? "fixture-access" : "renewed-access",
                            refresh_token = "fixture-refresh", merchant_id = fault == "wrong-seller" ? "other-seller" : "seller", token_type = "bearer",
                            expires_at = DateTimeOffset.UtcNow.AddDays(2).ToString("O") };
                        break;
                    case "/oauth2/token/status":
                        request.Headers.Authorization?.Parameter.ShouldBe(TokenPosts == 1 ? "fixture-access" : "renewed-access");
                        if (TokenPosts == 2) RefreshedStatusReads++;
                        body = new { client_id = "app", merchant_id = "seller",
                            scopes = fault == "missing-inventory" ? scopes.Where(x => x != SquareOAuthReadScopes.Inventory).ToArray() : scopes };
                        break;
                    case "/v2/locations":
                        request.Headers.Authorization?.Parameter.ShouldBe("fixture-access");
                        body = new { locations = new[] { new { id = fault == "wrong-location" ? "other-shop" : "shop",
                            merchant_id = "seller", country = "GB", currency = "GBP", status = "ACTIVE" } } };
                        break;
                    case "/v2/inventory/changes/batch-retrieve":
                        InventoryReads++;
                        request.Method.ShouldBe(HttpMethod.Post);
                        request.Headers.Authorization?.Parameter.ShouldBe("fixture-access");
                        using (var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)))
                        {
                            json.RootElement.GetProperty("location_ids").EnumerateArray().Select(x => x.GetString()).ShouldBe(new[] { "shop" });
                            json.RootElement.GetProperty("limit").GetInt32().ShouldBe(1);
                        }
                        if (fault == "inventory-denied") return new HttpResponseMessage(HttpStatusCode.Forbidden);
                        body = new { changes = Array.Empty<object>() };
                        break;
                    case "/v2/locations/shop":
                        request.Headers.Authorization?.Parameter.ShouldBe("renewed-access");
                        RefreshedLocationReads++;
                        body = new { location = new { id = "shop", merchant_id = "seller", country = "GB", currency = "GBP", status = "ACTIVE" } };
                        break;
                    case "/v2/orders/search":
                        request.Headers.Authorization?.Parameter.ShouldBe("renewed-access");
                        using (var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)))
                            json.RootElement.GetProperty("location_ids").EnumerateArray().Select(x => x.GetString()).ShouldBe(new[] { "shop" });
                        RefreshedOrdersReads++;
                        body = new { order_entries = new[] { new { order_id = "test-order", location_id = "shop" } } };
                        break;
                    default: throw new InvalidOperationException("Unexpected Square fixture path: " + request.RequestUri.AbsolutePath);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = System.Net.Http.Json.JsonContent.Create(body) };
            }
        }

        private sealed class UnavailableTokenEndpoint : HttpMessageHandler
        {
            public int Requests { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
        }

        [Test]
        public async Task ClaimRejectsExpiredLegacyWrongNonceInactiveBrandAndConcurrentReplay()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var first = new FourthPipelineContext(options);
            await first.Database.EnsureCreatedAsync();
            first.Brands.AddRange(new Brand { Id = 1, Active = true }, new Brand { Id = 2, Active = false });
            first.SquareOAuthApplications.Add(Application(1, "Production"));
            var now = DateTime.UtcNow;
            var pending = Pending(1, now);
            var legacy = Pending(2, now);
            legacy.SupplimentalData1 = "nonce";
            first.CredentialsPool.AddRange(pending, legacy, Pending(3, now.AddMinutes(-11)), Pending(4, now, brand: 2));
            await first.SaveChangesAsync();
            var current = await first.CredentialsPool.AsNoTracking().SingleAsync(x => x.Id == 1);
            (await SquareOAuthAuthorizationPersistence.TryClaimAsync(first, current, "wrong", now)).ShouldBeFalse();
            foreach (var id in new[] { 2, 3, 4 })
            {
                var invalid = await first.CredentialsPool.AsNoTracking().SingleAsync(x => x.Id == id);
                (await SquareOAuthAuthorizationPersistence.TryClaimAsync(first, invalid, "nonce", now)).ShouldBeFalse();
            }

            await using var other = new FourthPipelineContext(options);
            var stale = await other.CredentialsPool.AsNoTracking().SingleAsync(x => x.Id == 1);
            (await SquareOAuthAuthorizationPersistence.TryClaimAsync(first, current, "nonce", now)).ShouldBeTrue();
            (await SquareOAuthAuthorizationPersistence.TryClaimAsync(other, stale, "nonce", now)).ShouldBeFalse();
            (await other.CredentialsPool.AsNoTracking().SingleAsync(x => x.Id == 1)).SupplimentalData1.ShouldBeNull();
        }

        [Test]
        public async Task LocalDisconnectRejectsOtherUsersAndStaleControlsAndCancelsAnInFlightCallback()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Brands.AddRange(new Brand { Id = 1, Active = true }, new Brand { Id = 2, Active = true });
            db.ClientAccesses.AddRange(
                new ClientAccess { BrandId = 1, UserId = "owner", Email = "owner@example.invalid", IsOwner = true },
                new ClientAccess { BrandId = 1, UserId = "reader", Email = "reader@example.invalid" },
                new ClientAccess { BrandId = 2, UserId = "foreign", Email = "foreign@example.invalid", IsOwner = true });
            db.SquareOAuthApplications.Add(Application(1, "Production"));
            var now = DateTime.UtcNow;
            var connected = Pending(1, now);
            connected.Active = true;
            connected.SupplimentalData1 = null;
            SquareOAuthTokenService.ApplyTokenResponse(connected, Token("seller"), true, "Production", squareOAuthApplicationId: 1);
            var otherBrand = Pending(2, now, brand: 2);
            otherBrand.Active = true;
            otherBrand.SupplimentalData1 = null;
            SquareOAuthTokenService.ApplyTokenResponse(otherBrand, Token("seller"), true, "Production", squareOAuthApplicationId: 1);
            db.CredentialsPool.AddRange(connected, otherBrand, Pending(3, now), Pending(4, now));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var inFlight = await db.CredentialsPool.AsNoTracking().SingleAsync(x => x.Id == 3);
            (await SquareOAuthAuthorizationPersistence.TryClaimAsync(db, inFlight, "nonce", now)).ShouldBeTrue();

            var controller = new ClientSetupController(db, new ClientAccessService(db))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            void SetUser(string userId) => controller.HttpContext.User =
                new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId) }, "test"));
            SetUser("reader");
            (await controller.DisconnectSquare(1, 1)).ShouldBeOfType<ForbidResult>();
            SetUser("foreign");
            (await controller.DisconnectSquare(1, 1)).ShouldBeOfType<ForbidResult>();
            SetUser("owner");
            (await controller.DisconnectSquare(1, 2)).ShouldBeOfType<ConflictObjectResult>();
            (await db.CredentialsPool.AsNoTracking().SingleAsync(x => x.Id == 1)).Active.ShouldBeTrue();

            (await SquareOAuthAuthorizationPersistence.DisconnectLocallyAsync(db, 1, 1)).ShouldBeTrue();
            var disconnected = await db.CredentialsPool.AsNoTracking().SingleAsync(x => x.Id == 1);
            disconnected.Active.ShouldBeFalse();
            disconnected.SupplimentalData1.ShouldBe(SquareOAuthAuthorizationPersistence.DisconnectedState);
            disconnected.LatestAccessToken.ShouldBeNull();
            disconnected.RefreshToken.ShouldBeNull();
            SquareOAuthTokenMetadata.FromStoredValue(disconnected.SupplimentalData2).SquareMerchantId.ShouldBe("seller");
            (await db.CredentialsPool.AsNoTracking().SingleAsync(x => x.Id == 2)).Active.ShouldBeTrue();
            (await SquareOAuthAuthorizationPersistence.ActivateAsync(db, 3, 1, 1, "app", "Production", null, Token("seller")))
                .ShouldBe(SquareOAuthActivationOutcome.NoLongerAvailable);
            var pending = await db.CredentialsPool.AsNoTracking().SingleAsync(x => x.Id == 4);
            (await SquareOAuthAuthorizationPersistence.TryClaimAsync(db, pending, "nonce", now)).ShouldBeFalse();
            (await SquareOAuthRefreshPersistence.TryApplyAsync(db, connected, Token("seller"), SquareOAuthEnvironment.ProductionBaseUrl))
                .ShouldBeFalse();

            var newConsent = Pending(5, now);
            (await SquareOAuthAuthorizationPersistence.CreatePendingAsync(db, newConsent)).ShouldBeTrue();
            (await SquareOAuthAuthorizationPersistence.TryClaimAsync(db, newConsent, "nonce", now)).ShouldBeTrue();
            db.ChangeTracker.Clear();
            (await SquareOAuthAuthorizationPersistence.ActivateAsync(db, 5, 1, 1, "app", "Production", null, Token("seller"),
                storage: FixtureStorage()))
                .ShouldBe(SquareOAuthActivationOutcome.Connected);
        }

        [Test]
        public async Task ActivationPreservesTheCurrentSellerAndRejectsOlderCallbackAfterSameSellerReconnect()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            var now = DateTime.UtcNow;
            await using (var db = new FourthPipelineContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                db.Brands.Add(new Brand { Id = 1, Active = true });
                db.SquareOAuthApplications.AddRange(Application(1, "Production"), Application(2, "Sandbox"));
                db.CredentialsPool.AddRange(Enumerable.Range(1, 4).Select(id => Pending(id, now)));
                db.CredentialsPool.Add(Pending(5, now, environment: "Sandbox", applicationId: 2));
                await db.SaveChangesAsync();
            }

            async Task<SquareOAuthActivationOutcome> Connect(int id, string seller, bool claim = true,
                string environment = "Production", int applicationId = 1)
            {
                await using var db = new FourthPipelineContext(options);
                if (claim)
                {
                    var pending = await db.CredentialsPool.AsNoTracking().SingleAsync(x => x.Id == id);
                    (await SquareOAuthAuthorizationPersistence.TryClaimAsync(db, pending, "nonce", now)).ShouldBeTrue();
                }
                return await SquareOAuthAuthorizationPersistence.ActivateAsync(db, id, 1, applicationId, "app", environment,
                    new[] { "MERCHANT_PROFILE_READ" }, new ObtainTokenResponse
                    { MerchantId = seller, AccessToken = "access-" + id, RefreshToken = "refresh-" + id },
                    storage: FixtureStorage());
            }

            (await Connect(1, "seller", claim: false)).ShouldBe(SquareOAuthActivationOutcome.NoLongerAvailable);
            (await Connect(1, "seller")).ShouldBe(SquareOAuthActivationOutcome.Connected);
            (await Connect(3, "other")).ShouldBe(SquareOAuthActivationOutcome.DifferentSellerOrEnvironment);
            (await Connect(5, "seller", environment: "Sandbox", applicationId: 2))
                .ShouldBe(SquareOAuthActivationOutcome.DifferentSellerOrEnvironment);
            (await Connect(4, "seller")).ShouldBe(SquareOAuthActivationOutcome.Connected);
            (await Connect(2, "seller")).ShouldBe(SquareOAuthActivationOutcome.Superseded);

            await using var final = new FourthPipelineContext(options);
            (await final.CredentialsPool.SingleAsync(x => x.Active)).Id.ShouldBe(4);
            (await final.BackupCredentials.SingleAsync()).CredentialId.ShouldBe(4);
            var replaced = await final.CredentialsPool.SingleAsync(x => x.Id == 1);
            replaced.LatestAccessToken.ShouldBeNull();
            replaced.RefreshToken.ShouldBeNull();
            SquareOAuthTokenMetadata.FromStoredValue(replaced.SupplimentalData2).SquareMerchantId.ShouldBe("seller");
        }

        private static SquareOAuthSecretStorage FixtureStorage() =>
            new("fixture", _ => Convert.ToBase64String(new byte[32]));

        private static SquareOAuthApplication Application(int id, string environment) => new()
        {
            Id = id, ApplicationId = "app", Name = "Test", Environment = environment, Active = true,
            ClientSecret = "test-only", RedirectUri = "https://portal.example/oauthredirect/accept"
        };

        private static ObtainTokenResponse Token(string seller) => new()
        {
            MerchantId = seller, AccessToken = "test-access", RefreshToken = "test-refresh"
        };

        private static BaseCredential Pending(int id, DateTime utc, int brand = 1, string environment = "Production",
            int applicationId = 1) => new()
        {
            Id = id, BrandId = brand, ClientId = "app", CredentialType = CredentialTypes.SquareApi,
            BaseEndpoint = SquareOAuthEnvironment.GetBaseUrl(environment),
            SupplimentalData1 = JsonSerializer.Serialize(new SquareOAuthPendingAuthorization
            {
                Nonce = "nonce", Environment = environment, SquareOAuthApplicationId = applicationId, CreatedAtUtc = utc
            })
        };
    }
}
