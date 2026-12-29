using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NUnit.Framework;
using shared.pipeline.fouth.com.Enums;
using Shouldly;

namespace tests.domain.pipelines.fourth.com.FourthSales;

public sealed class FourthPipelineUpgradeTests
{
    [Test]
    [Explicit("Creates and deletes only a uniquely named disposable SQL Server LocalDB database.")]
    public async Task InventoryMigrationKeepsExistingSalesBackupReadableAndDisabled()
    {
        var options = new DbContextOptionsBuilder<FourthPipelineContext>()
            .UseSqlServer($@"Server=(localdb)\MSSQLLocalDB;Database=FourthInventoryMigrationTest_{Guid.NewGuid():N};Integrated Security=true;Connect Timeout=10")
            .Options;
        await using var db = new FourthPipelineContext(options);
        var storage = new SquareOAuthSecretStorage("fixture", _ => Convert.ToBase64String(new byte[32]));
        try
        {
            await db.GetService<IMigrator>().MigrateAsync("20261119125100_VerifiedSquareSellerProfiles");
            var brand = new Brand { Name = "Fixture", Active = true };
            var app = new SquareOAuthApplication { Name = "Fixture", Active = true, Environment = "Production", ApplicationId = "fixture-app",
                ClientSecret = "fixture", RedirectUri = "https://portal.example/oauthredirect/accept" };
            db.AddRange(brand, app);
            await db.SaveChangesAsync();
            var old = new BackupCredential { CredentialId = 1, BrandId = brand.Id, SquareOAuthApplicationId = app.Id,
                SquareClientId = "fixture-app", IncludesAttendance = false, Environment = "Production", MerchantId = "fixture-seller",
                ConsentStartedAtUtc = DateTime.UtcNow, BackedUpAtUtc = DateTime.UtcNow };
            old.EncryptedAccessToken = AsPreviouslyWritten("fixture-access", "access");
            old.EncryptedRefreshToken = AsPreviouslyWritten("fixture-refresh", "refresh");
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO BackupCredentials (CredentialId, BrandId, SquareOAuthApplicationId, SquareClientId, IncludesAttendance,
                    Environment, MerchantId, EncryptedAccessToken, EncryptedRefreshToken, ConsentStartedAtUtc, BackedUpAtUtc)
                VALUES ({old.CredentialId}, {old.BrandId}, {old.SquareOAuthApplicationId}, {old.SquareClientId}, {old.IncludesAttendance},
                    {old.Environment}, {old.MerchantId}, {old.EncryptedAccessToken}, {old.EncryptedRefreshToken}, {old.ConsentStartedAtUtc}, {old.BackedUpAtUtc})
                """);
            var now = DateTime.UtcNow;
            var expiry = now.AddHours(48);
            var hash = SquareConnectionInvites.CodeHash(SquareConnectionInvites.NewCode());
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO SquareConnectionInvites (BrandId, ApplicationId, ApplicationClientId, Environment, RedirectUri,
                    CodeHash, IncludeAttendance, CreatedAtUtc, ExpiresAtUtc)
                VALUES ({brand.Id}, {app.Id}, {app.ApplicationId}, {app.Environment}, {app.RedirectUri},
                    {hash}, {false}, {now}, {expiry})
                """);
            await db.Database.MigrateAsync();
            await db.Database.MigrateAsync();
            (await db.Database.GetPendingMigrationsAsync()).ShouldBeEmpty();
            var backup = await db.BackupCredentials.AsNoTracking().SingleAsync();
            backup.IncludesInventory.ShouldBeFalse();
            backup.EncryptedAccessToken.ShouldBe(old.EncryptedAccessToken);
            backup.EncryptedRefreshToken.ShouldBe(old.EncryptedRefreshToken);
            storage.ReadBackupRefreshToken(backup).ShouldBe("fixture-refresh");
            var invite = await db.SquareConnectionInvites.AsNoTracking().SingleAsync();
            invite.CodeHash.ShouldBe(hash);
            invite.ExpiresAtUtc.ShouldBe(expiry);
            invite.IncludeInventory.ShouldBeFalse();
            invite.ReplacesCredentialId.ShouldBeNull();
            invite.CompletedAtUtc.ShouldBeNull();

            string AsPreviouslyWritten(string value, string field)
            {
                var context = JsonSerializer.SerializeToUtf8Bytes(new { Domain = "SquareBackupTokenBound", old.CredentialId,
                    old.BrandId, old.SquareOAuthApplicationId, old.Environment, old.MerchantId, old.SquareClientId,
                    old.IncludesAttendance, field });
                var bytes = Encoding.UTF8.GetBytes(value);
                var packet = new byte[28 + bytes.Length];
                RandomNumberGenerator.Fill(packet.AsSpan(0, 12));
                using var aes = new AesGcm(new byte[32], 16);
                aes.Encrypt(packet.AsSpan(0, 12), bytes, packet.AsSpan(28), packet.AsSpan(12, 16), context);
                return "sqenc:v1:fixture:" + Convert.ToBase64String(packet);
            }
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    [Test]
    [Explicit("Migrates only a uniquely named disposable SQL Server LocalDB database; no vendor calls.")]
    public async Task UpgradeFromPosApprovalPreservesLegacyGrantAndDoesNotGuessAttendanceBinding()
    {
        const string baseline = "20261118184130_PosGatewayMappingApproval";
        var options = new DbContextOptionsBuilder<FourthPipelineContext>()
            .UseSqlServer($@"Server=(localdb)\MSSQLLocalDB;Database=FourthPipelineUpgradeTest_{Guid.NewGuid():N};Integrated Security=true;Connect Timeout=10")
            .Options;
        await using var db = new FourthPipelineContext(options);
        var keys = new SquareOAuthSecretStorage("fixture", _ => Convert.ToBase64String(new byte[32]));
        try
        {
            await db.GetService<IMigrator>().MigrateAsync(baseline);
            (await db.Database.GetAppliedMigrationsAsync()).Last().ShouldBe(baseline);
            var brand = new Brand { Name = "Fixture", Active = true };
            var integration = new StoreIntegration { Store = new Store { Brand = brand, Active = true }, Active = true };
            var primary = new BaseCredential { Brand = brand, Active = true, CredentialType = CredentialTypes.SquareApi,
                ClientId = "fixture-app", BaseEndpoint = SquareOAuthEnvironment.ProductionBaseUrl };
            const string callback = "https://portal.example/oauthredirect/accept";
            var app = new SquareOAuthApplication { Name = "Upgrade fixture", ApplicationId = "fixture-app",
                Environment = SquareOAuthEnvironment.Production, RedirectUri = callback, Active = true };
            app.ClientSecret = keys.WriteAppSecret(app, "fixture-application-secret");
            db.SquareOAuthApplications.Add(app);
            db.StoreIntegrations.Add(integration);
            db.CredentialsPool.Add(primary);
            await db.SaveChangesAsync();
            primary.LatestAccessToken = "fixture-access";
            primary.RefreshToken = "fixture-refresh";
            keys.ProtectTokens(primary);
            await db.SaveChangesAsync();
            var accessCiphertext = primary.LatestAccessToken;
            var refreshCiphertext = primary.RefreshToken;
            var checkpoint = Guid.NewGuid();
            var through = new DateTime(2026, 11, 18, 0, 0, 0, DateTimeKind.Utc);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO SquareAttendanceCheckpoints
                    (StoreIntegrationId, SquareLocationId, LocationTimezone, CompletedThroughUtc, RevisionToken, SquareMerchantId)
                VALUES ({integration.Id}, {"fixture-location"}, {"Europe/London"}, {through}, {checkpoint}, {"fixture-seller"})
                """);
            await db.Database.MigrateAsync();
            await db.Database.MigrateAsync(); // Already applied migrations should not replay.
            var applied = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
            applied.SkipWhile(x => x != baseline).Skip(1).ShouldBe(new[]
            {
                "20261118205004_SquareOAuthBackupCredentials",
                "20261118205616_SquareAttendanceCheckpointGrant",
                "20261118210813_SquareOAuthBackupRestoreBinding"
            });
            (await db.Database.GetPendingMigrationsAsync()).ShouldBeEmpty();
            var grant = await db.CredentialsPool.AsNoTracking().SingleAsync(x => x.Id == primary.Id);
            grant.Active.ShouldBeTrue();
            grant.LatestAccessToken.ShouldBe(accessCiphertext);
            grant.RefreshToken.ShouldBe(refreshCiphertext);
            keys.ReadAccessToken(grant).ShouldBe("fixture-access");
            keys.ReadRefreshToken(grant).ShouldBe("fixture-refresh");
            await SquareOAuthAppPreflight.CheckAsync(db, new(app.Id, SquareOAuthEnvironment.Production, callback), keys);
            var old = await db.SquareAttendanceCheckpoints.AsNoTracking().SingleAsync();
            old.RevisionToken.ShouldBe(checkpoint);
            old.CompletedThroughUtc.ShouldBe(through);
            old.SquareMerchantId.ShouldBe("fixture-seller");
            old.SquareOAuthApplicationId.ShouldBeNull();
            old.SquareEnvironment.ShouldBeNull();
            (await db.BackupCredentials.CountAsync()).ShouldBe(0);
            (await db.PosGatewayConnections.CountAsync(x => x.Enabled)).ShouldBe(0);
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }
}
