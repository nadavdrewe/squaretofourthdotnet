using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Shouldly;
using web.pipeline.fourth.com.Controllers;
using web.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareRefundReviewTests
    {
        [Test]
        public async Task ReviewIsOwnerScopedAndSeparatesConflictsFromCleanCompletions()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            var now = DateTime.UtcNow;
            db.Brands.AddRange(new Brand { Id = 1 }, new Brand { Id = 2 });
            db.ClientAccesses.AddRange(
                new ClientAccess { BrandId = 1, UserId = "user", Email = "owner@example.invalid", IsOwner = true },
                new ClientAccess { BrandId = 2, UserId = "user", Email = "owner@example.invalid", IsOwner = false });
            foreach (var id in new[] { 1, 2, 3 })
            {
                db.Stores.Add(new Store { Id = id, BrandId = id == 3 ? 1 : id });
                db.StoreIntegrations.Add(new StoreIntegration { Id = id, StoreId = id });
                db.SquareRefundCheckpoints.Add(new SquareRefundCheckpoint
                {
                    StoreIntegrationId = id, BrandId = id == 3 ? 2 : id,
                    SquareMerchantId = "seller", SquareLocationId = "location", CompletedThroughUtc = now
                });
            }
            db.SquareRefundObservations.AddRange(Enumerable.Range(1, 51).Select(i => Observation(1, "pending-" + i, "PENDING")));
            db.SquareRefundObservations.AddRange(Observation(1, "clean", "COMPLETED"),
                Observation(1, "conflict", "COMPLETED", true), Observation(2, "other-owner", "COMPLETED"),
                Observation(3, "former-owner", "COMPLETED"));
            await db.SaveChangesAsync();

            var controller = new SquareRefundReviewController(db, new ClientAccessService(db))
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "user") }, "test"))
                    }
                }
            };
            var index = (ViewResult)await controller.Index(null, CancellationToken.None);
            ((IReadOnlyList<RefundReviewStore>)index.Model).Select(x => x.StoreIntegrationId).ShouldBe(new[] { 1 });
            (await controller.Details(2, "all")).ShouldBeOfType<NotFoundResult>();
            (await controller.Details(3, "all")).ShouldBeOfType<NotFoundResult>();
            (await controller.Details(1, "automatic-resend")).ShouldBeOfType<BadRequestObjectResult>();

            async Task<RefundReviewDetails> Review(string filter, int page = 1) =>
                (RefundReviewDetails)((ViewResult)await controller.Details(1, filter, page)).Model;
            var complete = await Review("COMPLETED");
            complete.Observations.Single().RefundId.ShouldBe("clean");
            complete.Observations.Single().DisplayAmount.ShouldBe("GBP 2.50");
            (await Review("conflicts")).Observations.Single().RefundId.ShouldBe("conflict");
            var pending = await Review("PENDING");
            pending.Observations.Count.ShouldBe(50);
            pending.HasNextPage.ShouldBeTrue();
            (await Review("PENDING", 2)).Observations.Count.ShouldBe(1);
            (await db.SquareRefundObservations.CountAsync()).ShouldBe(55);

            SquareRefundObservation Observation(int store, string refund, string status, bool conflict = false) => new()
            {
                StoreIntegrationId = store, RefundId = refund, Status = status, Currency = "GBP", MinorUnits = 250,
                SquareCreatedAtUtc = now, SquareUpdatedAtUtc = now, LastCheckedAtUtc = now, Conflict = conflict
            };
        }
    }
}
