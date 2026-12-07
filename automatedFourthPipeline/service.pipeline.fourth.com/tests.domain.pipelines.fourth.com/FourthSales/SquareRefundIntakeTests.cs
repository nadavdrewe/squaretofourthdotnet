using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Configs.Store;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Shouldly;
using square.pipeline.fourth.com.Services;
using Square;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareRefundIntakeTests
    {
        private static readonly DateTime Start = new(2026, 10, 25, 4, 0, 0, DateTimeKind.Utc);

        [Test]
        public async Task RemembersPendingRefundAndObservesCompletionWithoutReopeningTheOriginalWindow()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using (var db = new FourthPipelineContext(options))
            {
                await SeedAsync(db);
                var source = new Source { Listed = new[] { Refund("one", "PENDING", Start.AddHours(1)) } };
                var result = await Scan(db, source, Start.AddDays(1));
                result.NewCompletions.ShouldBe(0);
                source.Requests.ShouldBeEmpty();
                (await db.SquareRefundObservations.SingleAsync()).Status.ShouldBe("PENDING");
            }

            await using (var db = new FourthPipelineContext(options))
            {
                var result = await Scan(db, new Source(), Start.AddDays(1));
                result.Deferred.ShouldBe(1);
                (await db.SquareRefundObservations.SingleAsync()).Status.ShouldBe("PENDING");
            }

            var settled = Refund("one", "COMPLETED", Start.AddDays(2));
            await using (var db = new FourthPipelineContext(options))
            {
                var source = new Source { Retrieved = settled };
                var result = await Scan(db, source, Start.AddDays(1));
                result.NewCompletions.ShouldBe(1);
                result.StartUtc.ShouldBe(result.EndUtc);
                source.Requests.ShouldBe(new[] { "one" });
                var stored = await db.SquareRefundObservations.SingleAsync();
                stored.Status.ShouldBe("COMPLETED");
                stored.PaymentId.ShouldBe("original-payment");
                stored.OrderId.ShouldBe("original-order");
                stored.MinorUnits.ShouldBe(250L);
                stored.FirstCompletionObservedAtUtc.ShouldNotBeNull();
            }

            await using (var db = new FourthPipelineContext(options))
            {
                var result = await Scan(db, new Source { Listed = new[] { settled, settled } }, Start.AddDays(3));
                result.NewCompletions.ShouldBe(0);
                (await db.SquareRefundObservations.CountAsync()).ShouldBe(1);
                await Should.ThrowAsync<InvalidOperationException>(() => new SquareRefundIntake(db, new Source())
                    .ScanAsync(1, 1, "other-seller", "loc", Start, Start.AddDays(4)));
            }
        }

        [Test]
        public async Task WrongLocationDoesNotAdvanceCheckpointAndTerminalConflictsDoNotOverwriteEvidence()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await SeedAsync(db);
            await Should.ThrowAsync<InvalidOperationException>(() => Scan(db,
                new Source { Listed = new[] { Refund("other", "PENDING", Start.AddHours(1)) with { LocationId = "wrong" } } },
                Start.AddDays(1)));
            (await db.SquareRefundCheckpoints.CountAsync()).ShouldBe(0);
            await Scan(db, new Source { Listed = new[] { Refund("one", "COMPLETED", Start.AddHours(1)) } }, Start.AddDays(1));
            var result = await Scan(db, new Source { Listed = new[] { Refund("one", "REJECTED", Start.AddDays(1).AddHours(1)) } },
                Start.AddDays(2));
            result.Conflicts.ShouldBe(1);
            var row = await db.SquareRefundObservations.SingleAsync();
            row.Conflict.ShouldBeTrue();
            row.Status.ShouldBe("COMPLETED");
        }

        private static Task<SquareRefundIntakeResult> Scan(FourthPipelineContext db, Source source, DateTime end) =>
            new SquareRefundIntake(db, source).ScanAsync(1, 1, "seller", "loc", Start, end);

        private static async Task SeedAsync(FourthPipelineContext db)
        {
            await db.Database.EnsureCreatedAsync();
            db.Brands.Add(new Brand { Id = 1, Active = true });
            db.Stores.Add(new Store { Id = 1, BrandId = 1, Active = true });
            db.StoreIntegrations.Add(new StoreIntegration { Id = 1, StoreId = 1, Active = true });
            db.SquareStoreConfigs.Add(new SquareStoreConfig { StoreIntegrationId = 1, LocationId = "loc", Active = true });
            await db.SaveChangesAsync();
        }

        private static PaymentRefund Refund(string id, string status, DateTime updated) => new()
        {
            Id = id, Status = status, LocationId = "loc", PaymentId = "original-payment", OrderId = "original-order",
            CreatedAt = Start.ToString("O"), UpdatedAt = updated.ToString("O"), AmountMoney = new Money { Amount = 250, Currency = Currency.Gbp }
        };

        private sealed class Source : ISquareRefundSource
        {
            public IReadOnlyList<PaymentRefund> Listed { get; init; } = Array.Empty<PaymentRefund>();
            public PaymentRefund Retrieved { get; init; }
            public List<string> Requests { get; } = new();
            public Task<IReadOnlyList<PaymentRefund>> ListUpdatedAsync(string locationId, DateTime startUtc, DateTime endUtc,
                CancellationToken ct) => Task.FromResult(Listed);
            public Task<PaymentRefund> RetrieveAsync(string id, CancellationToken ct)
            {
                Requests.Add(id);
                return Task.FromResult(Retrieved);
            }
        }
    }
}
