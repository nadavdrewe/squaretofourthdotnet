using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using shared.pipeline.fouth.com.Enums;
using Shouldly;
using Square;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareOAuthSecretStorageTests
    {
        [Test]
        public void EnvelopesBindSecretsToTheCorrectCredentialAndField()
        {
            var keys = TestKeys();
            var storage = new SquareOAuthSecretStorage("first", id => keys.GetValueOrDefault(id));
            var credential = new BaseCredential { Id = 11, BrandId = 31, LatestAccessToken = "access", RefreshToken = "refresh" };
            storage.ProtectTokens(credential);
            credential.LatestAccessToken.ShouldStartWith("sqenc:v1:first:");
            credential.LatestAccessToken.ShouldNotBe("access");
            storage.ReadAccessToken(credential).ShouldBe("access");
            storage.ReadRefreshToken(credential).ShouldBe("refresh");
            var swapped = new BaseCredential { Id = 11, BrandId = 31, RefreshToken = credential.LatestAccessToken };
            Should.Throw<InvalidOperationException>(() => storage.ReadRefreshToken(swapped));
            credential.BrandId = 32;
            Should.Throw<InvalidOperationException>(() => storage.ReadAccessToken(credential));
            Should.Throw<InvalidOperationException>(() => new SquareOAuthSecretStorage(null, _ => null).RequireWritable(credential.RefreshToken));
            Should.Throw<InvalidOperationException>(() => storage.ReadAccessToken(new BaseCredential { LatestAccessToken = "sqenc:v2:unknown" }));

            var app = new SquareOAuthApplication { ApplicationId = "app", Environment = "Production" };
            app.ClientSecret = storage.WriteAppSecret(app, "app-secret");
            storage.ReadAppSecret(app).ShouldBe("app-secret");
            app.Environment = "Sandbox";
            Should.Throw<InvalidOperationException>(() => storage.ReadAppSecret(app));
        }

        [Test]
        public async Task ReprotectionIsReadOnlyUnlessAppliedAndRejectsWrongBrandOrEnvironment()
        {
            var keys = TestKeys();
            var storage = new SquareOAuthSecretStorage("first", id => keys.GetValueOrDefault(id));
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Brands.Add(new data.pipeline.fourth.com.Models.Brand { Id = 7 });
            var credential = new BaseCredential
            {
                BrandId = 7, ClientSecret = "legacy-secret", CredentialType = CredentialTypes.SquareApi, Active = true,
                LatestAccessToken = "old-access", RefreshToken = "old-refresh", BaseEndpoint = SquareOAuthEnvironment.SandboxBaseUrl,
                SupplimentalData2 = SquareOAuthTokenMetadata.Serialize(new() { SquareMerchantId = "seller", SquareEnvironment = "Sandbox" }),
                WhenUpdatedUTC = DateTime.UtcNow.AddDays(-8)
            };
            var application = new SquareOAuthApplication
            {
                Name = "Square app", ApplicationId = "square-app", ClientSecret = "legacy-app",
                Environment = "Sandbox", RedirectUri = "https://portal.example/oauthredirect/accept"
            };
            db.CredentialsPool.Add(credential);
            db.SquareOAuthApplications.Add(application);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var command = new SquareOAuthReprotection(db, storage);
            var request = new SquareOAuthProtectionRequest(7, credential.Id, "Sandbox", false);
            await Should.ThrowAsync<InvalidOperationException>(() => command.RunAsync(request with { BrandId = 8, Apply = true }));
            await Should.ThrowAsync<InvalidOperationException>(() => command.RunAsync(request with { Environment = "Production", Apply = true }));
            (await command.RunAsync(request)).ShouldBe(SquareOAuthProtectionOutcome.WouldProtect);
            (await db.CredentialsPool.AsNoTracking().SingleAsync()).LatestAccessToken.ShouldBe("old-access");
            (await command.RunAsync(request with { Apply = true })).ShouldBe(SquareOAuthProtectionOutcome.Protected);
            var protectedRow = await db.CredentialsPool.AsNoTracking().SingleAsync();
            storage.ReadAccessToken(protectedRow).ShouldBe("old-access");
            storage.ReadRefreshToken(protectedRow).ShouldBe("old-refresh");
            storage.ReadCredentialClientSecret(protectedRow).ShouldBe("legacy-secret");
            protectedRow.ClientSecret.ShouldStartWith("sqenc:v1:first:");
            protectedRow.SupplimentalData2.ShouldBe(credential.SupplimentalData2);
            protectedRow.Active.ShouldBeTrue();
            (await command.RunAsync(request with { Apply = true })).ShouldBe(SquareOAuthProtectionOutcome.AlreadyProtected);
            (await db.CredentialsPool.AsNoTracking().SingleAsync()).LatestAccessToken.ShouldBe(protectedRow.LatestAccessToken);

            var appRequest = new SquareOAuthProtectionRequest(null, application.Id, "Sandbox", false);
            (await command.RunAsync(appRequest)).ShouldBe(SquareOAuthProtectionOutcome.WouldProtect);
            (await db.SquareOAuthApplications.AsNoTracking().SingleAsync()).ClientSecret.ShouldBe("legacy-app");
            (await command.RunAsync(appRequest with { Apply = true })).ShouldBe(SquareOAuthProtectionOutcome.Protected);
            var storedApp = await db.SquareOAuthApplications.AsNoTracking().SingleAsync();
            storage.ReadAppSecret(storedApp).ShouldBe("legacy-app");
            storedApp.ClientSecret.ShouldStartWith("sqenc:v1:first:");
        }

        [Test]
        public async Task OrphanedBackupCanBeReprotectedWithoutRestoringOrReactivatingTheCredential()
        {
            var keys = TestKeys();
            var first = new SquareOAuthSecretStorage("first", id => keys.GetValueOrDefault(id));
            var second = new SquareOAuthSecretStorage("second", id => keys.GetValueOrDefault(id));
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Brands.Add(new data.pipeline.fourth.com.Models.Brand { Id = 1, Active = true });
            db.SquareOAuthApplications.Add(new SquareOAuthApplication { Id = 2, Active = true,
                ApplicationId = "app", Environment = "Sandbox", Name = "Fixture", ClientSecret = "fixture-only",
                RedirectUri = "https://portal.example/oauthredirect/accept" });
            db.CredentialsPool.Add(new BaseCredential
            {
                Id = 3, BrandId = 1, ClientId = "app", BaseEndpoint = SquareOAuthEnvironment.SandboxBaseUrl,
                CredentialType = CredentialTypes.SquareApi, WhenCreatedUTC = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
            (await SquareOAuthAuthorizationPersistence.ActivateAsync(db, 3, 1, 2, "app", "Sandbox", null,
                new ObtainTokenResponse { AccessToken = "fixture-access", RefreshToken = "fixture-refresh", MerchantId = "seller" },
                storage: first)).ShouldBe(SquareOAuthActivationOutcome.Connected);
            await db.CredentialsPool.Where(x => x.Id == 3).ExecuteDeleteAsync();
            var original = await db.BackupCredentials.AsNoTracking().SingleAsync();
            var command = new SquareOAuthReprotection(db, second);
            var request = new SquareOAuthProtectionRequest(1, 3, "Sandbox", false, Backup: true);
            await Should.ThrowAsync<InvalidOperationException>(() => command.RunAsync(request with { BrandId = 9, Apply = true }));
            await Should.ThrowAsync<InvalidOperationException>(() => command.RunAsync(request with { Environment = "Production", Apply = true }));
            (await command.RunAsync(request)).ShouldBe(SquareOAuthProtectionOutcome.WouldProtect);
            (await db.BackupCredentials.AsNoTracking().SingleAsync()).EncryptedRefreshToken.ShouldBe(original.EncryptedRefreshToken);
            (await command.RunAsync(request with { Apply = true })).ShouldBe(SquareOAuthProtectionOutcome.Protected);
            keys.Remove("first");
            var revised = await db.BackupCredentials.AsNoTracking().SingleAsync();
            second.ReadBackupRefreshToken(revised).ShouldBe("fixture-refresh");
            second.ReadBackupAccessToken(revised).ShouldBe("fixture-access");
            revised.BackedUpAtUtc.ShouldBe(original.BackedUpAtUtc);
            (await db.CredentialsPool.CountAsync()).ShouldBe(0);
            (await command.RunAsync(request)).ShouldBe(SquareOAuthProtectionOutcome.AlreadyProtected);
        }

        [Test]
        public void ProtectionCommandNeverDefaultsToApplyOrAllowsAnUnscopedCredential()
        {
            SquareOAuthProtectionRequest.TryParse(new[] { "--protect-square-oauth", "credential", "5", "12", "Production" },
                out var dry).ShouldBeTrue();
            dry.Apply.ShouldBeFalse();
            dry.BrandId.ShouldBe(5);
            SquareOAuthProtectionRequest.TryParse(new[] { "--protect-square-oauth", "credential", "12", "Production", "--apply" }, out _)
                .ShouldBeFalse();
            SquareOAuthProtectionRequest.TryParse(new[] { "--protect-square-oauth", "application", "12", "Sandbox", "--apply" },
                out var apply).ShouldBeTrue();
            apply.Apply.ShouldBeTrue();
            apply.BrandId.ShouldBeNull();
            SquareOAuthProtectionRequest.TryParse(new[] { "--protect-square-oauth", "backup", "5", "12", "Sandbox" },
                out var backup).ShouldBeTrue();
            backup.Backup.ShouldBeTrue();
            backup.Apply.ShouldBeFalse();
            SquareOAuthProtectionRequest.TryParse(new[] { "--protect-square-oauth", "backup", "12", "Sandbox", "--apply" }, out _)
                .ShouldBeFalse();
        }

        [Test]
        public async Task RefreshEncryptsLegacyRowsThenRotatesKeyWithoutLosingAnOmittedRefreshToken()
        {
            var keys = TestKeys();
            var first = new SquareOAuthSecretStorage("first", id => keys.GetValueOrDefault(id));
            var second = new SquareOAuthSecretStorage("second", id => keys.GetValueOrDefault(id));
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            var credential = new BaseCredential
            {
                Active = true, CredentialType = CredentialTypes.SquareApi, LatestAccessToken = "legacy-access",
                RefreshToken = "retained-refresh", BaseEndpoint = SquareOAuthEnvironment.SandboxBaseUrl
            };
            db.CredentialsPool.Add(credential);
            await db.SaveChangesAsync();

            first.ReadAccessToken(credential).ShouldBe("legacy-access");
            (await SquareOAuthRefreshPersistence.TryApplyAsync(db, credential,
                new ObtainTokenResponse { AccessToken = "first-access" }, SquareOAuthEnvironment.SandboxBaseUrl, first)).ShouldBeTrue();
            credential.RefreshToken.ShouldStartWith("sqenc:v1:first:");
            (await SquareOAuthRefreshPersistence.TryApplyAsync(db, credential,
                new ObtainTokenResponse { AccessToken = "second-access" }, SquareOAuthEnvironment.SandboxBaseUrl, second)).ShouldBeTrue();

            var stored = await db.CredentialsPool.AsNoTracking().SingleAsync();
            stored.LatestAccessToken.ShouldStartWith("sqenc:v1:second:");
            stored.RefreshToken.ShouldStartWith("sqenc:v1:second:");
            second.ReadAccessToken(stored).ShouldBe("second-access");
            second.ReadRefreshToken(stored).ShouldBe("retained-refresh");
            Should.Throw<InvalidOperationException>(() => new SquareOAuthSecretStorage("first",
                id => id == "first" ? keys["first"] : null).ReadAccessToken(stored));
        }

        private static Dictionary<string, string> TestKeys() => new()
        {
            ["first"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["second"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        };
    }
}
