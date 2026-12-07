using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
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
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using shared.pipeline.fouth.com.Enums;
using Shouldly;
using Square;
using web.pipeline.fourth.com.Controllers;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public class SquareOAuthRevocationTests
    {
        [Test]
        public async Task SignedRevocationIsScopedAndDoesNotUndoNewerConsent()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            var when = DateTime.UtcNow.AddMinutes(-2);
            db.Brands.AddRange(Enumerable.Range(1, 8).Select(id => new Brand { Id = id, Active = true }));
            db.SquareOAuthApplications.AddRange(Application(1, "Production"), Application(2, "Production"), Application(3, "Sandbox"));
            var revoked = Linked(1, 1, "merchant", when.AddMinutes(-1));
            var sameMerchantOtherBrand = Linked(2, 1, "merchant", when.AddMinutes(-1));
            var differentMerchant = Linked(3, 1, "other-merchant", when.AddMinutes(-1));
            var differentApp = Linked(4, 2, "merchant", when.AddMinutes(-1));
            var differentEnvironment = Linked(5, 3, "merchant", when.AddMinutes(-1), "Sandbox");
            var newConsent = Linked(6, 1, "merchant", when.AddMinutes(1));
            var inFlight = Credential(7, 1, when.AddMinutes(-1)); // Already claimed; merchant is not stored until activation.
            db.CredentialsPool.AddRange(revoked, sameMerchantOtherBrand, differentMerchant, differentApp,
                differentEnvironment, newConsent, inFlight, Credential(8, 1, when.AddMinutes(1)));
            // The backup deliberately survives a missing primary row. Square revocation must still remove it.
            db.BackupCredentials.AddRange(
                Backup(101, 1, "merchant", when.AddMinutes(-1)),
                Backup(103, 3, "other-merchant", when.AddMinutes(-1)),
                Backup(106, 6, "merchant", when.AddMinutes(1)));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            (await Send(db, when, "wrong-key")).ShouldBeOfType<UnauthorizedResult>();
            (await Send(db, when, "hook-key", enabled: false)).ShouldBeOfType<NotFoundResult>();
            (await Send(db, when, "hook-key", environment: "Sandbox")).ShouldBeOfType<NotFoundResult>();
            (await db.SquareOAuthRevocations.CountAsync()).ShouldBe(0);

            (await Send(db, when, "hook-key")).ShouldBeOfType<NoContentResult>();
            (await Send(db, when, "hook-key")).ShouldBeOfType<NoContentResult>();
            (await Send(db, when.AddSeconds(-30), "hook-key")).ShouldBeOfType<NoContentResult>();
            (await db.SquareOAuthRevocations.SingleAsync()).RevokedAtUtc.ShouldBe(when);
            (await db.BackupCredentials.OrderBy(x => x.CredentialId).Select(x => x.CredentialId).ToArrayAsync())
                .ShouldBe(new[] { 103, 106 });
            var rows = await db.CredentialsPool.AsNoTracking().OrderBy(x => x.Id).ToArrayAsync();
            foreach (var row in rows.Take(2))
            {
                row.Active.ShouldBeFalse();
                row.SupplimentalData1.ShouldBe(SquareOAuthRevocationPersistence.RevokedState);
                row.LatestAccessToken.ShouldBeNull();
                row.RefreshToken.ShouldBeNull();
            }
            rows.Skip(2).Take(4).All(x => x.Active).ShouldBeTrue();
            (await SquareOAuthAuthorizationPersistence.ActivateAsync(db, 7, 7, 1, "app-1", "Production", null, Token("merchant")))
                .ShouldBe(SquareOAuthActivationOutcome.NoLongerAvailable);
            (await SquareOAuthAuthorizationPersistence.ActivateAsync(db, 8, 8, 1, "app-1", "Production", null, Token("merchant"),
                storage: new SquareOAuthSecretStorage("fixture", _ => Convert.ToBase64String(new byte[32]))))
                .ShouldBe(SquareOAuthActivationOutcome.Connected);
        }

        private static BackupCredential Backup(int id, int brand, string merchant, DateTime started) => new()
        {
            CredentialId = id, BrandId = brand, Environment = "Production", SquareOAuthApplicationId = 1,
            MerchantId = merchant, ConsentStartedAtUtc = started,
            EncryptedAccessToken = "fixture-only", EncryptedRefreshToken = "fixture-only"
        };

        private static async Task<IActionResult> Send(FourthPipelineContext db, DateTime when, string signingKey,
            bool enabled = true, string environment = "Production")
        {
            const string url = "https://portal.example/square-webhooks/oauth/test";
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "oauth.authorization.revoked", merchant_id = "merchant", event_id = "event-id",
                data = new { type = "revocation", @object = new { revocation = new { revoked_at = when } } }
            });
            var signature = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey),
                Encoding.UTF8.GetBytes(url).Concat(bytes).ToArray()));
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["SquareOAuthWebhooks:test:Enabled"] = enabled.ToString(),
                ["SquareOAuthWebhooks:test:SignatureKey"] = "hook-key",
                ["SquareOAuthWebhooks:test:OAuthApplicationId"] = "1",
                ["SquareOAuthWebhooks:test:Environment"] = environment,
                ["SquareOAuthWebhooks:test:NotificationUrl"] = url
            }).Build();
            var http = new DefaultHttpContext();
            await using var body = new MemoryStream(bytes);
            http.Request.Body = body;
            http.Request.Headers["x-square-hmacsha256-signature"] = signature;
            var controller = new SquareOAuthWebhooksController(db, config)
            {
                ControllerContext = new ControllerContext { HttpContext = http }
            };
            return await controller.Receive("test", CancellationToken.None);
        }

        private static SquareOAuthApplication Application(int id, string environment) => new()
        {
            Id = id, ApplicationId = $"app-{id}", Name = $"App {id}", Environment = environment, Active = true,
            ClientSecret = "test-only", RedirectUri = "https://portal.example/oauthredirect/accept"
        };

        private static BaseCredential Credential(int id, int app, DateTime start, string environment = "Production") => new()
        {
            Id = id, BrandId = id, ClientId = $"app-{app}", CredentialType = CredentialTypes.SquareApi,
            BaseEndpoint = SquareOAuthEnvironment.GetBaseUrl(environment), WhenCreatedUTC = start
        };

        private static BaseCredential Linked(int id, int app, string merchant, DateTime start, string environment = "Production")
        {
            var credential = Credential(id, app, start, environment);
            credential.Active = true;
            SquareOAuthTokenService.ApplyTokenResponse(credential, Token(merchant), true, environment, squareOAuthApplicationId: app);
            return credential;
        }

        private static ObtainTokenResponse Token(string merchant) =>
            new() { MerchantId = merchant, AccessToken = "test-access", RefreshToken = "test-refresh" };
    }
}
