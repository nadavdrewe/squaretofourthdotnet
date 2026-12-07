using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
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
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using shared.pipeline.fouth.com.Enums;
using Shouldly;
using Square;
using web.pipeline.fourth.com.Controllers;

namespace tests.domain.pipelines.fourth.com.FourthSales;

public sealed class SquareBackupRestoreTests
{
    [Test]
    public async Task AdministratorCanRestoreAndSeeOnlyTheNewAccessTokenOnce()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>()
            .UseSqlite(connection).Options);
        var secrets = FixtureStorage();
        await SeedAsync(db, secrets);
        await db.CredentialsPool.Where(x => x.Id == 10).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
        using var api = new SquareEndpoint();
        using var http = new HttpClient(api);
        var restore = new SquareOAuthBackupRestore(db, secrets, new FixtureTokenService(http), new FixtureValidator(http));
        var controller = new SquareBackupRestoreController(db, restore)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        void Role(string role) => controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "fixture-operator"), new Claim(ClaimTypes.Role, role)], "fixture"));
        Role("Customer");
        (await controller.Index(1, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await controller.Restore(1, 10, SquareBackupRestoreReason.DatabaseRecovery, CancellationToken.None))
            .ShouldBeOfType<ForbidResult>();
        Role("Administrator");
        (await controller.Restore(1, 10, null, CancellationToken.None)).ShouldBeOfType<BadRequestObjectResult>();
        (await controller.Restore(2, 10, SquareBackupRestoreReason.DatabaseRecovery, CancellationToken.None))
            .ShouldBeOfType<ConflictObjectResult>();
        controller.Response.Headers["Content-Security-Policy"].ToString().ShouldNotContain("script-src");
        api.Calls.ShouldBe(0);
        var page = (ViewResult)await controller.Index(1, CancellationToken.None);
        JsonSerializer.Serialize(page.Model).ShouldNotContain("sqenc");
        var result = (ViewResult)await controller.Restore(1, 10, SquareBackupRestoreReason.MissingPrimaryRecord, CancellationToken.None);
        var restored = (SquareBackupRestoreResult)result.Model;
        result.ViewName.ShouldBe("Restored");
        controller.Response.Headers.CacheControl.ToString().ShouldBe("no-store");
        var nonce = result.ViewData["RevealNonce"].ShouldBeOfType<string>();
        Convert.FromBase64String(nonce).Length.ShouldBe(32);
        controller.Response.Headers["Content-Security-Policy"].ToString()
            .ShouldBe($"default-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'; script-src 'nonce-{nonce}'");
        controller.Response.Headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");
        controller.Response.Headers.XContentTypeOptions.ToString().ShouldBe("nosniff");
        JsonSerializer.Serialize(restored).ShouldNotContain("fixture-fresh");
        restored.TakeAccessToken().ShouldBe("fixture-fresh-access");
        restored.TakeAccessToken().ShouldBeNull();
        var primary = await db.CredentialsPool.AsNoTracking().SingleAsync(x => x.Active);
        var backup = await db.BackupCredentials.AsNoTracking().SingleAsync();
        primary.Id.ShouldBe(restored.CredentialId);
        backup.CredentialId.ShouldBe(primary.Id);
        backup.CredentialId.ShouldNotBe(10);
        primary.LatestAccessToken.ShouldStartWith("sqenc:v1:");
        secrets.ReadBackupRefreshToken(backup).ShouldBe("fixture-fresh-refresh");
        var audit = await db.PipelineEventLogs.SingleAsync();
        audit.Id.ShouldBe(restored.AuditId);
        audit.DetailsJson.ShouldContain("fixture-operator");
        audit.DetailsJson.ShouldContain("MissingPrimaryRecord");
        audit.DetailsJson.ShouldNotContain("fixture-fresh");
        (await controller.Restore(1, 10, SquareBackupRestoreReason.DatabaseRecovery, CancellationToken.None))
            .ShouldBeOfType<ConflictObjectResult>();
        api.Calls.ShouldBe(2);
    }

    [TestCase("active")]
    [TestCase("revoked")]
    [TestCase("wrong-seller")]
    public async Task RestoreDoesNotOverwriteOrRecreateARejectedGrant(string scenario)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>()
            .UseSqlite(connection).Options);
        var secrets = FixtureStorage();
        await SeedAsync(db, secrets);
        if (scenario != "active")
            await db.CredentialsPool.Where(x => x.Id == 10).ExecuteDeleteAsync();
        if (scenario == "revoked")
            await SquareOAuthRevocationPersistence.ApplyAsync(db, 7, "Sandbox", "fixture-seller", DateTime.UtcNow, CancellationToken.None);
        using var api = new SquareEndpoint(scenario == "wrong-seller");
        using var http = new HttpClient(api);
        var restore = new SquareOAuthBackupRestore(db, secrets, new FixtureTokenService(http), new FixtureValidator(http));
        await Should.ThrowAsync<InvalidOperationException>(() => restore.RestoreAsync(1, 10,
            SquareBackupRestoreReason.DatabaseRecovery, "fixture-operator"));
        (await db.PipelineEventLogs.CountAsync()).ShouldBe(0);
        (await db.CredentialsPool.CountAsync(x => x.Active)).ShouldBe(scenario == "active" ? 1 : 0);
        api.Calls.ShouldBe(scenario == "wrong-seller" ? 1 : 0);
    }

    [Test]
    public async Task RefreshRollsBackThePrimaryWhenTheBackupBindingIsWrong()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options);
        var secrets = FixtureStorage();
        await SeedAsync(db, secrets);
        await db.BackupCredentials.ExecuteUpdateAsync(update => update.SetProperty(x => x.SquareClientId, "unrelated-app"));
        var before = await db.CredentialsPool.AsNoTracking().SingleAsync();
        var backup = await db.BackupCredentials.AsNoTracking().SingleAsync();
        await Should.ThrowAsync<InvalidOperationException>(() => SquareOAuthRefreshPersistence.TryApplyAsync(db, before,
            new ObtainTokenResponse { MerchantId = "fixture-seller", AccessToken = "replacement-access", RefreshToken = "replacement-refresh" },
            SquareOAuthEnvironment.SandboxBaseUrl, secrets));
        var after = await db.CredentialsPool.AsNoTracking().SingleAsync();
        after.LatestAccessToken.ShouldBe(before.LatestAccessToken);
        after.RefreshToken.ShouldBe(before.RefreshToken);
        after.SupplimentalData2.ShouldBe(before.SupplimentalData2);
        (await db.BackupCredentials.AsNoTracking().SingleAsync()).EncryptedRefreshToken.ShouldBe(backup.EncryptedRefreshToken);
    }

    [TestCase(false)]
    [TestCase(true)]
    [Explicit("Refreshes a fixture grant under a real SQL Server LocalDB lock, with mocked Square endpoints.")]
    public async Task InventoryWorkerRefreshRequiresAndPersistsTheExactScope(bool missingInventory)
    {
        var options = new DbContextOptionsBuilder<FourthPipelineContext>()
            .UseSqlServer($@"Server=(localdb)\MSSQLLocalDB;Database=FourthInventoryRefreshTest_{Guid.NewGuid():N};Integrated Security=true;Connect Timeout=10")
            .Options;
        await using var db = new FourthPipelineContext(options);
        var storage = FixtureStorage();
        try
        {
            var fixture = await SeedAsync(db, storage, SquareOAuthEnvironment.Production, inventory: true);
            using var endpoint = new SquareEndpoint(production: true, inventory: true, fault: missingInventory ? "missing-inventory" : null);
            using var http = new HttpClient(endpoint);
            var tokens = new FixtureTokenService(http);
            var validator = new FixtureValidator(http);
            var active = await db.CredentialsPool.AsNoTracking().SingleAsync(x => x.Id == fixture.CredentialId);
            var before = await db.BackupCredentials.AsNoTracking().SingleAsync();
            Task<string> Refresh() => SquareOAuthCredentialRefresh.GetAccessTokenAsync(db, active,
                SquareOAuthTokenService.GetCredentialBaseUrl, (current, origin, _) => tokens.RefreshSquareToken("fixture-app", "fixture-secret",
                    storage.ReadRefreshToken(current), baseUrl: origin), forceRefresh: true, storage: storage, readStatus: validator.ReadTokenStatusAsync);
            if (missingInventory) await Should.ThrowAsync<SquareWorkerProbeRejectedException>(Refresh);
            else (await Refresh()).ShouldBe("fixture-fresh-access");
            var current = await db.CredentialsPool.AsNoTracking().SingleAsync(x => x.Active);
            var backup = await db.BackupCredentials.AsNoTracking().SingleAsync();
            backup.IncludesInventory.ShouldBeTrue();
            var expected = missingInventory ? "fixture-old-access" : "fixture-fresh-access";
            storage.ReadBackupAccessToken(backup).ShouldBe(expected);
            storage.ReadAccessToken(current).ShouldBe(expected);
            if (missingInventory) backup.EncryptedAccessToken.ShouldBe(before.EncryptedAccessToken);
            endpoint.Calls.ShouldBe(2);
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    [TestCase(null, 3, false)]
    [TestCase(null, 3, true)]
    [TestCase(null, 3, false, true)]
    [TestCase("missing-inventory", 2, false, true)]
    [TestCase("wrong-app", 2, false)]
    [TestCase("missing-scopes", 2, false)]
    [TestCase("missing-timecards", 2, true)]
    [TestCase("extra-write", 2, false)]
    [TestCase("extra-read", 2, false)]
    [TestCase("wrong-location", 3, true)]
    [TestCase("vendor-rejected-refresh", 1, true)]
    public async Task ProductionRestoreOnlyRevealsAGrantAfterSquareConfirmsAppPermissionsAndUkLocation(string fault, int expectedCalls,
        bool attendance, bool inventory = false)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options);
        var secrets = FixtureStorage();
        var seed = await SeedAsync(db, secrets, SquareOAuthEnvironment.Production, attendance, inventory);
        await db.CredentialsPool.Where(x => x.Id == seed.CredentialId).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
        var original = await db.BackupCredentials.AsNoTracking().SingleAsync();
        using var api = new SquareEndpoint(production: true, fault: fault, attendance: attendance, inventory: inventory);
        using var http = new HttpClient(api);
        var service = new SquareOAuthBackupRestore(db, secrets, new FixtureTokenService(http), new FixtureValidator(http));
        Task<SquareBackupRestoreResult> Restore() => service.RestoreAsync(seed.BrandId, seed.CredentialId,
            SquareBackupRestoreReason.DatabaseRecovery, "fixture-operator");
        if (fault == null)
        {
            var result = await Restore();
            result.TakeAccessToken().ShouldBe("fixture-fresh-access");
            result.TakeAccessToken().ShouldBeNull();
            var primary = await db.CredentialsPool.AsNoTracking().SingleAsync(x => x.Active);
            var backup = await db.BackupCredentials.AsNoTracking().SingleAsync();
            backup.CredentialId.ShouldBe(primary.Id);
            backup.IncludesAttendance.ShouldBe(attendance);
            backup.IncludesInventory.ShouldBe(inventory);
            SquareOAuthTokenMetadata.FromStoredValue(primary.SupplimentalData2).SquareScopes.ShouldBe(SquareOAuthReadScopes.ForConsent(attendance, inventory));
            secrets.ReadAccessToken(primary).ShouldBe(secrets.ReadBackupAccessToken(backup));
            secrets.ReadRefreshToken(primary).ShouldBe(secrets.ReadBackupRefreshToken(backup));
            (await db.PipelineEventLogs.CountAsync()).ShouldBe(1);
        }
        else
        {
            if (fault == "vendor-rejected-refresh") await Should.ThrowAsync<InvalidOperationException>(Restore);
            else await Should.ThrowAsync<SquareWorkerProbeRejectedException>(Restore);
            (await db.CredentialsPool.AnyAsync(x => x.Active)).ShouldBeFalse();
            (await db.PipelineEventLogs.AnyAsync()).ShouldBeFalse();
            (await db.BackupCredentials.AsNoTracking().SingleAsync()).EncryptedRefreshToken.ShouldBe(original.EncryptedRefreshToken);
        }
        api.Calls.ShouldBe(expectedCalls);
    }

    [Test]
    [Explicit("Creates and removes a disposable LocalDB database. Square calls are simulated.")]
    public async Task ConcurrentRestoresOnlyRefreshAndRevealOnce()
    {
        var options = new DbContextOptionsBuilder<FourthPipelineContext>()
            .UseSqlServer($@"Server=(localdb)\MSSQLLocalDB;Database=FourthBackupRestoreTest_{Guid.NewGuid():N};Integrated Security=true;Connect Timeout=10")
            .Options;
        await using var seed = new FourthPipelineContext(options);
        var secrets = FixtureStorage();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task FakeSquareWait()
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        using var api = new SquareEndpoint(beforeRefresh: FakeSquareWait);
        using var http = new HttpClient(api);
        try
        {
            var fixture = await SeedAsync(seed, secrets);
            await seed.CredentialsPool.Where(x => x.Id == fixture.CredentialId).ExecuteDeleteAsync();
            async Task<SquareBackupRestoreResult> Run()
            {
                await using var db = new FourthPipelineContext(options);
                var service = new SquareOAuthBackupRestore(db, secrets, new FixtureTokenService(http), new FixtureValidator(http));
                try
                {
                    return await service.RestoreAsync(fixture.BrandId, fixture.CredentialId,
                        SquareBackupRestoreReason.DatabaseRecovery, "fixture-operator");
                }
                catch (InvalidOperationException) { return null; }
            }

            var first = Run();
            if (await Task.WhenAny(entered.Task, first).WaitAsync(TimeSpan.FromSeconds(5)) == first)
                Assert.Fail("The first restore stopped before it reached the fake Square endpoint.");
            var second = Run();
            SquareBackupRestoreResult[] results;
            try
            {
                (await Task.WhenAny(second, Task.Delay(200))).ShouldNotBe(second);
                api.TokenCalls.ShouldBe(1);
            }
            finally
            {
                release.TrySetResult();
                results = await Task.WhenAll(first, second);
            }
            results.Count(x => x != null).ShouldBe(1);
            results.Single(x => x != null).TakeAccessToken().ShouldBe("fixture-fresh-access");
            api.TokenCalls.ShouldBe(1);
            (await seed.PipelineEventLogs.CountAsync()).ShouldBe(1);
        }
        finally
        {
            release.TrySetResult();
            await seed.Database.EnsureDeletedAsync();
        }
    }

    private static async Task<(int BrandId, int CredentialId)> SeedAsync(FourthPipelineContext db, SquareOAuthSecretStorage secrets,
        string environment = SquareOAuthEnvironment.Sandbox, bool attendance = false, bool inventory = false)
    {
        await db.Database.EnsureCreatedAsync();
        var generated = db.Database.IsSqlServer();
        var brand = new Brand { Id = generated ? 0 : 1, Active = true };
        db.Brands.AddRange(brand, new Brand { Id = generated ? 0 : 2, Active = true });
        var app = new SquareOAuthApplication { Id = generated ? 0 : 7, Environment = environment, ApplicationId = "fixture-app",
            Name = "Fixture", ClientSecret = "fixture-secret", RedirectUri = "https://example.invalid/oauthredirect/accept", Active = true };
        db.SquareOAuthApplications.Add(app);
        await db.SaveChangesAsync();
        var credential = new BaseCredential { Id = generated ? 0 : 10, BrandId = brand.Id, ClientId = "fixture-app",
            BaseEndpoint = SquareOAuthEnvironment.GetBaseUrl(environment), CredentialType = CredentialTypes.SquareApi,
            WhenCreatedUTC = DateTime.UtcNow.AddMinutes(-1) };
        db.CredentialsPool.Add(credential);
        await db.SaveChangesAsync();
        (await SquareOAuthAuthorizationPersistence.ActivateAsync(db, credential.Id, brand.Id, app.Id, "fixture-app", environment,
            SquareOAuthReadScopes.ForConsent(attendance),
            new ObtainTokenResponse { MerchantId = "fixture-seller", AccessToken = "fixture-old-access", RefreshToken = "fixture-old-refresh" },
            storage: secrets)).ShouldBe(SquareOAuthActivationOutcome.Connected);
        if (inventory)
        {
            var replacement = new BaseCredential { BrandId = brand.Id, ClientId = app.ApplicationId,
                CredentialType = CredentialTypes.SquareApi, BaseEndpoint = SquareOAuthEnvironment.ProductionBaseUrl,
                WhenCreatedUTC = DateTime.UtcNow };
            db.CredentialsPool.Add(replacement);
            await db.SaveChangesAsync();
            (await SquareOAuthAuthorizationPersistence.ActivateAsync(db, replacement.Id, brand.Id, app.Id, app.ApplicationId, environment,
                SquareOAuthReadScopes.ForConsent(attendance, true),
                new ObtainTokenResponse { MerchantId = "fixture-seller", AccessToken = "fixture-old-access", RefreshToken = "fixture-old-refresh" },
                storage: secrets)).ShouldBe(SquareOAuthActivationOutcome.Connected);
            return (brand.Id, replacement.Id);
        }
        return (brand.Id, credential.Id);
    }

    private static SquareOAuthSecretStorage FixtureStorage() => new("fixture", _ => Convert.ToBase64String(new byte[32]));
    private sealed class FixtureTokenService(HttpClient http) : SquareOAuthTokenService(http);
    private sealed class FixtureValidator(HttpClient http) : SquareOAuthGrantValidator(http);
    private sealed class SquareEndpoint(bool wrongSeller = false, Func<Task> beforeRefresh = null, bool production = false,
        string fault = null, bool attendance = false, bool inventory = false) : HttpMessageHandler
    {
        private int _calls;
        private int _tokenCalls;
        public int Calls => _calls;
        public int TokenCalls => _tokenCalls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            request.RequestUri.Host.ShouldBe(production ? "connect.squareup.com" : "connect.squareupsandbox.com");
            object payload;
            if (request.RequestUri.AbsolutePath == "/oauth2/token")
            {
                Interlocked.Increment(ref _tokenCalls);
                if (beforeRefresh != null) await beforeRefresh();
                using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                json.RootElement.GetProperty("refresh_token").GetString().ShouldBe("fixture-old-refresh");
                json.RootElement.GetProperty("client_id").GetString().ShouldBe("fixture-app");
                if (fault == "vendor-rejected-refresh")
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    { Content = JsonContent.Create(new { errors = new[] { new { code = "INVALID_GRANT" } } }) };
                payload = new { merchant_id = wrongSeller ? "another-seller" : "fixture-seller",
                    access_token = "fixture-fresh-access", refresh_token = "fixture-fresh-refresh",
                    token_type = "bearer", expires_at = DateTimeOffset.UtcNow.AddDays(2).ToString("O") };
            }
            else if (production && request.RequestUri.AbsolutePath == "/oauth2/token/status")
            {
                request.Headers.Authorization?.Parameter.ShouldBe("fixture-fresh-access");
                var scopes = SquareOAuthReadScopes.ForConsent(attendance, inventory);
                payload = new { client_id = fault == "wrong-app" ? "other-app" : "fixture-app", merchant_id = "fixture-seller",
                    scopes = fault == "missing-scopes" ? scopes.Skip(1).ToArray() :
                        fault == "missing-timecards" ? scopes.Where(x => x != "TIMECARDS_READ").ToArray() :
                        fault == "missing-inventory" ? scopes.Where(x => x != SquareOAuthReadScopes.Inventory).ToArray() :
                        fault == "extra-write" ? scopes.Append("PAYMENTS_WRITE_ADDITIONAL_RECIPIENTS").ToArray() :
                        fault == "extra-read" ? scopes.Append("CUSTOMERS_READ").ToArray() : scopes };
            }
            else
            {
                request.RequestUri.AbsolutePath.ShouldBe("/v2/locations");
                request.Headers.Authorization?.Parameter.ShouldBe("fixture-fresh-access");
                payload = new { locations = new[] { new { id = "fixture-location", merchant_id = "fixture-seller",
                    country = fault == "wrong-location" ? "US" : "GB", currency = "GBP" } } };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };
        }
    }
}
