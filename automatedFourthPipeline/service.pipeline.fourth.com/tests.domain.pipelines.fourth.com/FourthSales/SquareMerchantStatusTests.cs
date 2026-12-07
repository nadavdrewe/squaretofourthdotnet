using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NUnit.Framework;
using shared.pipeline.fouth.com.Enums;
using Shouldly;
using Square;
using web.pipeline.fourth.com.Controllers;
using web.pipeline.fourth.com.Models;
using web.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public class SquareMerchantStatusTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task DashboardSeparatesStoredEvidenceFromLiveVerification(bool missingScope)
        {
            await using var sql = new SqliteConnection("Data Source=:memory:");
            await sql.OpenAsync();
            using var db = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(sql).Options);
            await db.Database.EnsureCreatedAsync();
            var storage = new SquareOAuthSecretStorage("fixture", _ => Convert.ToBase64String(new byte[32]));
            var app = new SquareOAuthApplication { Id = 2, Name = "App", Active = true, ApplicationId = "app-fixture",
                Environment = "Production", RedirectUri = "https://portal.example/oauthredirect/accept", ClientSecret = "fixture" };
            db.SquareOAuthApplications.Add(app);
            db.Brands.AddRange(new Brand { Id = 1, Name = "Connected", Active = true, InitalSetupSytemType = CredentialTypes.SquareApi },
                new Brand { Id = 2, Name = "Invited", Active = true }, new Brand { Id = 3, Name = "Not a Square merchant", Active = true });
            await db.SaveChangesAsync();
            var now = DateTime.UtcNow;
            var code = await SquareConnectionInvites.IssueAsync(db, 1, app, false, null, now);
            var issued = await db.SquareConnectionInvites.AsNoTracking().SingleAsync();
            await SquareConnectionInvites.IssueAsync(db, 2, app, true, null, now);
            var (pending, state) = await SquareConnectionInvites.RedeemAsync(db, issued.Id, SquareConnectionInvites.CodeHash(code),
                app, SquareConnectionInvites.NewBrowserBinding(), now);
            (await SquareOAuthAuthorizationPersistence.TryClaimAsync(db, pending, state.Nonce, now)).ShouldBeTrue();
            db.ChangeTracker.Clear();
            var sales = SquareOAuthReadScopes.ForConsent(false);
            (await SquareOAuthAuthorizationPersistence.ActivateAsync(db, pending.Id, 1, app.Id, app.ApplicationId, "Production", sales,
                new ObtainTokenResponse { AccessToken = "secret-fixture-access", RefreshToken = "secret-fixture-refresh", MerchantId = "seller-fixture",
                    ExpiresAt = now.AddDays(30).ToString("O") }, storage: storage, connectionInviteId: issued.Id))
                .ShouldBe(SquareOAuthActivationOutcome.Connected);
            using var cache = new MemoryCache(new MemoryCacheOptions());
            using var endpoint = new ReadOnlySquare(missingScope ? sales.Where(s => s != "PAYMENTS_READ").ToArray() : sales);
            using var http = new HttpClient(endpoint);
            var controller = new SquareMerchantStatusController(db, storage, cache, new FixtureSquare(http))
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            async Task<IReadOnlyList<SquareMerchantStatusRow>> Rows() =>
                (IReadOnlyList<SquareMerchantStatusRow>)((ViewResult)await controller.Index()).Model;
            var all = await Rows();
            all.Count.ShouldBe(2);
            var connected = all.Single(x => x.BrandId == 1);
            connected.Stage.ShouldBe("OAuth complete");
            connected.Live.ShouldBeNull();
            connected.Backup.ShouldBe("Encrypted · matches current pair");
            connected.CanVerify.ShouldBeTrue();
            all.Single(x => x.BrandId == 2).Stage.ShouldBe("Code ready — not used");
            all.Single(x => x.BrandId == 2).AttendanceRequired.ShouldBeTrue();
            endpoint.Requests.ShouldBe(0);
            (await controller.Verify(2)).ShouldBeOfType<ConflictObjectResult>();
            (await controller.Verify(1)).ShouldBeOfType<RedirectToActionResult>();
            var after = (await Rows()).Single(x => x.BrandId == 1);
            if (missingScope)
            {
                after.Live.MissingScopes.ShouldBe(new[] { "PAYMENTS_READ" });
                endpoint.Requests.ShouldBe(1);
            }
            else
            {
                after.Live.Result.ShouldContain("Square verified");
                endpoint.Requests.ShouldBe(2);
            }
            JsonSerializer.Serialize(after).ShouldNotContain("secret-fixture");
            await db.CredentialsPool.Where(x => x.Id == pending.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.WhenUpdatedUTC, now.AddMinutes(5)));
            (await Rows()).Single(x => x.BrandId == 1).Live.ShouldBeNull();
        }

        [Test]
        public void AnExpiredAttemptIsNotCompleteAndUnrecordedScopesAreNotGranted()
        {
            var now = DateTime.UtcNow;
            SquareMerchantStatusPolicy.Stage(true, false, 0, null,
                new SquareConnectionInvite { RedeemedAtUtc = now.AddMinutes(-30) }, now)
                .ShouldBe("OAuth not completed — issue a new code");
            SquareMerchantStatusPolicy.MissingScopes(SquareOAuthReadScopes.ForConsent(false), true)
                .ShouldBe(new[] { "TIMECARDS_READ" });
            ((AuthorizeAttribute)typeof(SquareMerchantStatusController)
                .GetCustomAttributes(typeof(AuthorizeAttribute), true).Single()).Roles.ShouldBe("Administrator");
        }

        private sealed class FixtureSquare(HttpClient client) : SquareOAuthGrantValidator(client);

        private sealed class ReadOnlySquare(string[] scopes) : HttpMessageHandler
        {
            public int Requests { get; private set; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests++;
                request.RequestUri.Host.ShouldBe("connect.squareup.com");
                request.Headers.Authorization?.Parameter.ShouldBe("secret-fixture-access");
                object result = request.RequestUri.AbsolutePath switch
                {
                    "/oauth2/token/status" => new { client_id = "app-fixture", merchant_id = "seller-fixture", scopes },
                    "/v2/locations" => new { locations = new[] {
                        new { id = "shop", merchant_id = "seller-fixture", status = "ACTIVE", country = "GB", currency = "GBP" } } },
                    _ => throw new InvalidOperationException("Unexpected request outside read-only verification.")
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent(JsonSerializer.Serialize(result), Encoding.UTF8, "application/json") });
            }
        }
    }
}
