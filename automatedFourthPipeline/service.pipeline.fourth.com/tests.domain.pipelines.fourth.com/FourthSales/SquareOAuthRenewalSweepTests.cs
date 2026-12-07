using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using shared.pipeline.fouth.com.Enums;
using Shouldly;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public class SquareOAuthRenewalSweepTests
    {
        [Test]
        public async Task SweepChecksOnlyCurrentDueConnectionsInApprovedActiveBrandsAndEnvironment()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Brands.AddRange(Enumerable.Range(1, 13).Select(i => new Brand { Id = i, Active = i != 5 }));
            db.Stores.Add(new Store { Id = 1, BrandId = 8, Active = true });
            var now = new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc);
            BaseCredential Create(int id, int brand, string environment = SquareOAuthEnvironment.Production,
                DateTime? refreshedAt = null, bool isLinked = true, int? storeId = null, DateTime? expires = null,
                bool hasAccess = true, bool hasExpiry = true) => new()
            {
                Id = id, BrandId = brand, StoreId = storeId, Active = true, CredentialType = CredentialTypes.SquareApi,
                ClientId = "test-app", BaseEndpoint = SquareOAuthEnvironment.GetBaseUrl(environment),
                LatestAccessToken = hasAccess ? "test-access" : null, RefreshToken = "test-refresh",
                SupplimentalData2 = SquareOAuthTokenMetadata.Serialize(new()
                {
                    SquareEnvironment = environment, SquareMerchantId = "test-merchant",
                    RefreshedAtUtc = refreshedAt ?? now.AddDays(-7), SquareOAuthApplicationId = isLinked ? 5 : null,
                    SquareAccessTokenExpiresAt = hasExpiry ? (expires ?? now.AddDays(20)).ToString("O") : null
                })
            };
            db.CredentialsPool.AddRange(
                Create(1, 1),
                Create(2, 2, refreshedAt: now.AddDays(-6).AddHours(-18)), // due within the 12-hour lead
                Create(3, 3), Create(4, 3, refreshedAt: now), // older due row must not be refreshed
                Create(5, 4), Create(6, 4, SquareOAuthEnvironment.Sandbox), // no falling back across environments
                Create(7, 5), // inactive brand
                Create(8, 6), // unapproved brand
                Create(9, 7, isLinked: false),
                Create(10, 8, storeId: 1),
                Create(11, 9, refreshedAt: now.AddDays(-8)),
                Create(12, 10, refreshedAt: now.AddDays(-8).AddSeconds(1)),
                Create(13, 11, refreshedAt: now.AddDays(-1), expires: now),
                Create(14, 12, refreshedAt: now, hasAccess: false),
                Create(15, 13, refreshedAt: now, hasExpiry: false));
            await db.SaveChangesAsync();

            var attempts = new List<int>();
            var outcomes = new Dictionary<int, SquareOAuthRenewalOutcome>();
            await SquareOAuthRenewalSweep.RunAsync(db, new[] { 1, 2, 3, 4, 5, 7, 8, 2, 9, 10, 11, 12, 13 },
                SquareOAuthEnvironment.Production, outcomes.Add, CancellationToken.None,
                (credential, _) =>
                {
                    attempts.Add(credential.Id);
                    if (credential.Id == 1 || credential.Id >= 11) throw new InvalidOperationException("Fake token endpoint error.");
                    return Task.CompletedTask;
                }, new FixedClock(now));

            attempts.ShouldBe(new[] { 1, 2, 11, 12, 13, 14, 15 });
            outcomes[1].ShouldBe(SquareOAuthRenewalOutcome.Failed);
            outcomes[2].ShouldBe(SquareOAuthRenewalOutcome.Checked);
            outcomes[3].ShouldBe(SquareOAuthRenewalOutcome.NotDue);
            foreach (var brand in new[] { 4, 5, 7, 8 }) outcomes[brand].ShouldBe(SquareOAuthRenewalOutcome.NotEligible);
            outcomes.ContainsKey(6).ShouldBeFalse();
            outcomes[9].ShouldBe(SquareOAuthRenewalOutcome.Overdue);
            outcomes[10].ShouldBe(SquareOAuthRenewalOutcome.Failed);
            outcomes[11].ShouldBe(SquareOAuthRenewalOutcome.Overdue);
            outcomes[12].ShouldBe(SquareOAuthRenewalOutcome.Overdue);
            outcomes[13].ShouldBe(SquareOAuthRenewalOutcome.Overdue);
        }

        private sealed class FixedClock(DateTimeOffset now) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => now;
        }

        [Test]
        public async Task SweepDoesNotAcceptAnUnscopedOrUnknownEnvironmentConfiguration()
        {
            await Should.ThrowAsync<ArgumentException>(() => SquareOAuthRenewalSweep.RunAsync(null,
                Array.Empty<int>(), SquareOAuthEnvironment.Production, (_, _) => { }, CancellationToken.None));
            await Should.ThrowAsync<ArgumentException>(() => SquareOAuthRenewalSweep.RunAsync(null,
                new[] { 1 }, "not-an-environment", (_, _) => { }, CancellationToken.None));
        }
    }
}
