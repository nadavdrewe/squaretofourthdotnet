using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using shared.pipeline.fouth.com.Enums;
using NUnit.Framework;
using Shouldly;
using Square;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    [TestFixture]
    public class SquareOAuthTokenServiceTests
    {
        [TestCase("missing-timecards")]
        [TestCase("extra-scope")]
        [TestCase("wrong-seller")]
        [TestCase("wrong-app")]
        [Explicit("Creates and removes an isolated LocalDB database; calls no vendor.")]
        public async Task InvalidRefreshedProductionGrantDoesNotChangeEitherEncryptedPair(string scenario)
        {
            var options = new DbContextOptionsBuilder<FourthPipelineContext>()
                .UseSqlServer($@"Server=(localdb)\MSSQLLocalDB;Database=FourthOAuthScopeTest_{Guid.NewGuid():N};Integrated Security=true;Connect Timeout=10")
                .Options;
            await using var db = new FourthPipelineContext(options);
            var storage = new SquareOAuthSecretStorage("fixture", _ => Convert.ToBase64String(new byte[32]));
            var required = SquareOAuthReadScopes.ForConsent(true);
            try
            {
                await db.Database.EnsureCreatedAsync();
                var brand = new Brand { Active = true, Name = "Scope fixture" };
                var app = new SquareOAuthApplication { Name = "Fixture app", ApplicationId = "fixture-app", Active = true,
                    Environment = "Production", RedirectUri = "https://portal.example/oauthredirect/accept", ClientSecret = "fixture" };
                db.SquareOAuthApplications.Add(app);
                var credential = new BaseCredential { Brand = brand, ClientId = app.ApplicationId, CredentialType = CredentialTypes.SquareApi,
                    BaseEndpoint = SquareOAuthEnvironment.ProductionBaseUrl, WhenCreatedUTC = DateTime.UtcNow };
                db.CredentialsPool.Add(credential);
                await db.SaveChangesAsync();
                (await SquareOAuthAuthorizationPersistence.ActivateAsync(db, credential.Id, brand.Id, app.Id, app.ApplicationId,
                    app.Environment, required, new ObtainTokenResponse { AccessToken = "access", RefreshToken = "refresh", MerchantId = "seller" },
                    storage: storage)).ShouldBe(SquareOAuthActivationOutcome.Connected);
                var snapshot = await db.CredentialsPool.AsNoTracking().SingleAsync();
                var backup = await db.BackupCredentials.AsNoTracking().SingleAsync();
                await Should.ThrowAsync<SquareWorkerProbeRejectedException>(() => SquareOAuthCredentialRefresh.GetAccessTokenAsync(
                    db, credential, SquareOAuthTokenService.GetCredentialBaseUrl, (_, _, _) => Task.FromResult(
                        new ObtainTokenResponse { AccessToken = "rejected-access", RefreshToken = "rejected-refresh", MerchantId = "seller" }),
                    forceRefresh: true, storage: storage, readStatus: (_, access, _) =>
                    {
                        access.ShouldBe("rejected-access");
                        return Task.FromResult(new RetrieveTokenStatusResponse
                        {
                            ClientId = scenario == "wrong-app" ? "other-app" : app.ApplicationId,
                            MerchantId = scenario == "wrong-seller" ? "other-seller" : "seller",
                            Scopes = scenario == "missing-timecards" ? required.Where(x => x != "TIMECARDS_READ").ToArray() :
                                scenario == "extra-scope" ? required.Append("CUSTOMERS_READ").ToArray() : required
                        });
                    }));
                var after = await db.CredentialsPool.AsNoTracking().SingleAsync();
                after.LatestAccessToken.ShouldBe(snapshot.LatestAccessToken);
                after.RefreshToken.ShouldBe(snapshot.RefreshToken);
                var afterBackup = await db.BackupCredentials.AsNoTracking().SingleAsync();
                afterBackup.EncryptedAccessToken.ShouldBe(backup.EncryptedAccessToken);
                afterBackup.EncryptedRefreshToken.ShouldBe(backup.EncryptedRefreshToken);
            }
            finally { await db.Database.EnsureDeletedAsync(); }
        }

        [Test]
        public void RejectsMismatchedEnvironmentApplicationOrMerchant()
        {
            var credential = new BaseCredential { ClientId = "app", BaseEndpoint = SquareOAuthEnvironment.SandboxBaseUrl };
            SquareOAuthTokenService.ApplyTokenResponse(credential, new ObtainTokenResponse
            { AccessToken = "original", RefreshToken = "refresh", MerchantId = "seller" },
                true, SquareOAuthEnvironment.Production, squareOAuthApplicationId: 42);
            Should.Throw<InvalidOperationException>(() => SquareOAuthTokenService.GetCredentialBaseUrl(credential));
            credential.BaseEndpoint = "https://connect.squareup.com.example";
            Should.Throw<InvalidOperationException>(() => SquareOAuthTokenService.GetCredentialBaseUrl(credential));
            Should.Throw<InvalidOperationException>(() =>
                SquareOAuthTokenService.ValidateApplicationBinding(credential, null, SquareOAuthEnvironment.ProductionBaseUrl));
            Should.Throw<InvalidOperationException>(() => SquareOAuthTokenService.ValidateApplicationBinding(credential,
                new SquareOAuthApplication { Id = 42, ApplicationId = "app", Environment = "Production", Active = false },
                SquareOAuthEnvironment.ProductionBaseUrl));
            Should.Throw<InvalidOperationException>(() => SquareOAuthTokenService.ApplyTokenResponse(credential,
                new ObtainTokenResponse { AccessToken = "other", MerchantId = "other-seller" }));
            Should.Throw<InvalidOperationException>(() => SquareOAuthTokenService.ApplyTokenResponse(credential,
                new ObtainTokenResponse { AccessToken = "unbound", RefreshToken = "replacement" }));
            credential.LatestAccessToken.ShouldBe("original");
            credential.RefreshToken.ShouldBe("refresh");
        }

        [Test]
        public async Task StaleRefreshCannotOverwriteRotatedTokens()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var first = new FourthPipelineContext(options);
            await first.Database.EnsureCreatedAsync();
            var credential = new BaseCredential { Active = true, CredentialType = CredentialTypes.SquareApi,
                LatestAccessToken = "access", RefreshToken = "refresh" };
            first.CredentialsPool.Add(credential);
            await first.SaveChangesAsync();
            await using var second = new FourthPipelineContext(options);
            var stale = await second.CredentialsPool.SingleAsync();
            (await SquareOAuthRefreshPersistence.TryApplyAsync(first, credential,
                new ObtainTokenResponse { AccessToken = "new-access", RefreshToken = "new-refresh", MerchantId = "seller" },
                SquareOAuthEnvironment.SandboxBaseUrl)).ShouldBeTrue();
            (await SquareOAuthRefreshPersistence.TryApplyAsync(second, stale,
                new ObtainTokenResponse { AccessToken = "stale", RefreshToken = "stale-refresh" },
                SquareOAuthEnvironment.SandboxBaseUrl)).ShouldBeFalse();
            stale.LatestAccessToken.ShouldBe("new-access");
            stale.RefreshToken.ShouldBe("new-refresh");
            SquareOAuthTokenMetadata.FromStoredValue(stale.SupplimentalData2).SquareEnvironment.ShouldBe("Sandbox");
        }

        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(false, true)]
        [Explicit("Creates and removes an isolated database in local SQL Server LocalDB; calls no vendor.")]
        public async Task ConcurrentRefreshesUseOneVendorRequest(bool trackWaitingCredential, bool forceRefresh)
        {
            var options = new DbContextOptionsBuilder<FourthPipelineContext>()
                .UseSqlServer($@"Server=(localdb)\MSSQLLocalDB;Database=FourthOAuthRefreshTest_{Guid.NewGuid():N};Integrated Security=true;Connect Timeout=10")
                .Options;
            await using var first = new FourthPipelineContext(options);
            var storage = new SquareOAuthSecretStorage("fixture", _ => Convert.ToBase64String(new byte[32]));
            try
            {
                await first.Database.EnsureCreatedAsync();
                var brand = new Brand { Active = true, Name = "OAuth fixture" };
                var app = new SquareOAuthApplication { Name = "Fixture app", ApplicationId = "fixture-app", Active = true,
                    Environment = SquareOAuthEnvironment.Production, RedirectUri = "https://portal.example/oauthredirect/accept" };
                app.ClientSecret = storage.WriteAppSecret(app, "fixture-secret");
                first.SquareOAuthApplications.Add(app);
                var credential = new BaseCredential { Brand = brand, ClientId = app.ApplicationId,
                    CredentialType = CredentialTypes.SquareApi, BaseEndpoint = SquareOAuthEnvironment.ProductionBaseUrl,
                    WhenCreatedUTC = DateTime.UtcNow };
                first.CredentialsPool.Add(credential);
                await first.SaveChangesAsync();
                (await SquareOAuthAuthorizationPersistence.ActivateAsync(first, credential.Id, brand.Id, app.Id, app.ApplicationId,
                    app.Environment, SquareOAuthReadScopes.ForConsent(false), new ObtainTokenResponse
                    {
                        AccessToken = "current", RefreshToken = "old-refresh", MerchantId = "seller",
                        ExpiresAt = DateTime.UtcNow.AddDays(forceRefresh ? 5 : -1).ToString("O")
                    }, storage: storage)).ShouldBe(SquareOAuthActivationOutcome.Connected);
                await using var second = new FourthPipelineContext(options);
                var stale = trackWaitingCredential
                    ? await second.CredentialsPool.SingleAsync()
                    : await second.CredentialsPool.AsNoTracking().SingleAsync();
                var firstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var requests = 0;
                async Task<ObtainTokenResponse> SimulateSquare(BaseCredential current, string origin, bool due)
                {
                    if (!due) return null;
                    Interlocked.Increment(ref requests);
                    current.RefreshToken.ShouldStartWith("sqenc:v1:");
                    storage.ReadRefreshToken(current).ShouldBe("old-refresh");
                    origin.ShouldBe(SquareOAuthEnvironment.ProductionBaseUrl);
                    firstRequest.TrySetResult();
                    await releaseRequest.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    return new ObtainTokenResponse { AccessToken = "new-access", RefreshToken = "new-refresh", MerchantId = "seller",
                        ExpiresAt = DateTime.UtcNow.AddDays(25).ToString("O") };
                }

                Task<RetrieveTokenStatusResponse> Verify(string origin, string token, CancellationToken ct)
                {
                    origin.ShouldBe(SquareOAuthEnvironment.ProductionBaseUrl);
                    token.ShouldBe("new-access");
                    return Task.FromResult(new RetrieveTokenStatusResponse { ClientId = app.ApplicationId, MerchantId = "seller",
                        Scopes = SquareOAuthReadScopes.ForConsent(false) });
                }
                var refreshFirst = SquareOAuthCredentialRefresh.GetAccessTokenAsync(
                    first, credential, SquareOAuthTokenService.GetCredentialBaseUrl, SimulateSquare, forceRefresh: forceRefresh, storage: storage, readStatus: Verify);
                var firstReachedVendor = await Task.WhenAny(firstRequest.Task, refreshFirst).WaitAsync(TimeSpan.FromSeconds(10));
                if (firstReachedVendor == refreshFirst) await refreshFirst;
                var refreshSecond = SquareOAuthCredentialRefresh.GetAccessTokenAsync(
                    second, stale, SquareOAuthTokenService.GetCredentialBaseUrl, SimulateSquare, forceRefresh: forceRefresh, storage: storage, readStatus: Verify);
                try
                {
                    var early = await Task.WhenAny(refreshSecond, Task.Delay(200));
                    early.ShouldNotBe(refreshSecond);
                }
                finally
                {
                    releaseRequest.TrySetResult();
                    await Task.WhenAll(refreshFirst, refreshSecond);
                }
                refreshFirst.Result.ShouldBe("new-access");
                refreshSecond.Result.ShouldBe("new-access");
                requests.ShouldBe(1);
                if (trackWaitingCredential) storage.ReadRefreshToken(stale).ShouldBe("new-refresh");
                var persisted = await second.CredentialsPool.AsNoTracking().SingleAsync();
                persisted.LatestAccessToken.ShouldStartWith("sqenc:v1:");
                persisted.RefreshToken.ShouldStartWith("sqenc:v1:");
                storage.ReadRefreshToken(persisted).ShouldBe("new-refresh");
                var backup = await second.BackupCredentials.AsNoTracking().SingleAsync();
                backup.EncryptedRefreshToken.ShouldNotBe(persisted.RefreshToken);
                storage.ReadBackupRefreshToken(backup).ShouldBe("new-refresh");
                storage.ReadBackupAccessToken(backup).ShouldBe("new-access");
            }
            finally
            {
                await first.Database.EnsureDeletedAsync();
            }
        }

        [Test]
        public void ApplyTokenResponse_StoresAccessRefreshAndMetadata()
        {
            var credential = new BaseCredential
            {
                RefreshToken = "old-refresh"
            };

            var response = new ObtainTokenResponse
            {
                AccessToken = "new-access",
                RefreshToken = "new-refresh",
                MerchantId = "merchant-1",
                TokenType = "bearer",
                ExpiresAt = "2026-04-30T00:00:00Z",
                ShortLived = false
            };

            SquareOAuthTokenService.ApplyTokenResponse(credential, response, requireRefreshToken: true);

            credential.LatestAccessToken.ShouldBe("new-access");
            credential.RefreshToken.ShouldBe("new-refresh");
            credential.WhenUpdatedUTC.ShouldBeGreaterThan(DateTime.UtcNow.AddMinutes(-1));

            using var metadata = JsonDocument.Parse(credential.SupplimentalData2);
            metadata.RootElement.GetProperty("squareMerchantId").GetString().ShouldBe("merchant-1");
            metadata.RootElement.GetProperty("squareTokenType").GetString().ShouldBe("bearer");
            metadata.RootElement.GetProperty("squareAccessTokenExpiresAt").GetString().ShouldBe("2026-04-30T00:00:00Z");
            metadata.RootElement.GetProperty("squareShortLived").GetBoolean().ShouldBeFalse();
            metadata.RootElement.GetProperty("refreshedAtUtc").GetDateTime().ShouldBeGreaterThan(DateTime.UtcNow.AddMinutes(-1));
        }

        [Test]
        public void ApplyTokenResponse_PreservesExistingRefreshToken_WhenRefreshResponseOmitsIt()
        {
            var credential = new BaseCredential
            {
                RefreshToken = "existing-refresh"
            };

            var response = new ObtainTokenResponse
            {
                AccessToken = "refreshed-access"
            };

            SquareOAuthTokenService.ApplyTokenResponse(credential, response);

            credential.LatestAccessToken.ShouldBe("refreshed-access");
            credential.RefreshToken.ShouldBe("existing-refresh");
        }

        [Test]
        public void ApplyTokenResponse_ThrowsWhenInitialOAuthResponseHasNoRefreshToken()
        {
            var credential = new BaseCredential();
            var response = new ObtainTokenResponse
            {
                AccessToken = "new-access"
            };

            Should.Throw<InvalidOperationException>(() =>
                SquareOAuthTokenService.ApplyTokenResponse(credential, response, requireRefreshToken: true));
        }

        [Test]
        public void ApplyTokenResponse_StoresEnvironmentAndScopes()
        {
            var credential = new BaseCredential();
            var response = new ObtainTokenResponse { AccessToken = "access", RefreshToken = "refresh" };

            SquareOAuthTokenService.ApplyTokenResponse(
                credential,
                response,
                requireRefreshToken: true,
                environment: SquareOAuthEnvironment.Sandbox,
                scopes: new[] { "ORDERS_READ", "PAYMENTS_READ" });

            using var metadata = JsonDocument.Parse(credential.SupplimentalData2);
            metadata.RootElement.GetProperty("squareEnvironment").GetString().ShouldBe(SquareOAuthEnvironment.Sandbox);
            metadata.RootElement.GetProperty("squareScopes").GetArrayLength().ShouldBe(2);
        }

        [Test]
        public void ApplyTokenResponse_PreservesSelectedOAuthApplicationAcrossRefresh()
        {
            var credential = new BaseCredential();
            var initialResponse = new ObtainTokenResponse
            {
                AccessToken = "initial-access",
                RefreshToken = "refresh"
            };

            SquareOAuthTokenService.ApplyTokenResponse(
                credential,
                initialResponse,
                requireRefreshToken: true,
                environment: SquareOAuthEnvironment.Production,
                squareOAuthApplicationId: 42);

            SquareOAuthTokenService.ApplyTokenResponse(
                credential,
                new ObtainTokenResponse { AccessToken = "refreshed-access" });

            var metadata = SquareOAuthTokenMetadata.FromStoredValue(credential.SupplimentalData2);
            metadata.SquareOAuthApplicationId.ShouldBe(42);
        }

        [Test]
        public void IsRefreshDue_RefreshesEverySevenDays()
        {
            var credential = new BaseCredential
            {
                LatestAccessToken = "access",
                RefreshToken = "refresh",
                SupplimentalData2 = "{\"refreshedAtUtc\":\"2026-01-01T00:00:00Z\"}"
            };

            SquareOAuthTokenService.IsRefreshDue(credential, new DateTime(2026, 1, 8, 0, 0, 0, DateTimeKind.Utc)).ShouldBeTrue();
        }
    }
}
