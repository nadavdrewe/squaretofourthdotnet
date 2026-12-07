using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using domain.pipeline.fourth.com.Services.Square.SquareToFourthTimesheetsApi;
using data.pipeline.fourth.com.Models.Configs.Store;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using shared.pipeline.fouth.com.Enums;
using shared.pipeline.fourth.com;
using Shouldly;
using web.pipeline.fourth.com.Controllers;
using web.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareAttendanceReviewTests
    {
        [Test]
        public async Task ReportsOnlyOwnedStoreAndLatestObservationsWithoutExposingPayloads()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            var now = DateTime.UtcNow;
            foreach (var id in new[] { 1, 2 })
            {
                db.Brands.Add(new Brand { Id = id, Name = $"Brand {id}", Active = true });
                db.Stores.Add(new Store { Id = id, BrandId = id, Name = $"Store {id}", Active = true });
                db.StoreIntegrations.Add(new StoreIntegration { Id = id, StoreId = id, Active = true,
                    IntegrationType = IntegrationTypes.SquareToFourthPosSales });
                db.SquareStoreConfigs.Add(new SquareStoreConfig { StoreIntegrationId = id, LocationId = "location", Active = true });
                db.SquareAttendanceCheckpoints.Add(new SquareAttendanceCheckpoint
                {
                    Id = id, StoreIntegrationId = id, SquareLocationId = "location", LocationTimezone = "Europe/London",
                    SquareMerchantId = "merchant-binding", SquareOAuthApplicationId = 5, SquareEnvironment = "Production",
                    CompletedThroughUtc = now
                });
            }
            db.ClientAccesses.AddRange(
                new ClientAccess { BrandId = 1, UserId = "owner", Email = "owner@example.invalid", IsOwner = true },
                new ClientAccess { BrandId = 2, UserId = "owner", Email = "owner@example.invalid", IsOwner = false });
            var seller = new BaseCredential
            {
                BrandId = 1, Active = true, CredentialType = CredentialTypes.SquareApi,
                SupplimentalData2 = SquareOAuthTokenMetadata.Serialize(new()
                    { SquareOAuthApplicationId = 5, SquareMerchantId = "merchant-binding", SquareEnvironment = "Production" })
            };
            db.CredentialsPool.Add(seller);
            db.SquareAttendanceRevisions.AddRange(
                Revision(1, "fixed", 1, "Blocked"),
                Revision(1, "fixed", 2, "Ready"),
                Revision(1, "blocked", 1, "Blocked", "No confirmed Fourth employee number for the Square team member."),
                Revision(1, "diagnose", 1, "Blocked", "sensitive-reason"),
                Revision(2, "foreign-card", 1, "Blocked"));
            db.SquareAttendanceRefreshRequests.AddRange(
                Pending(1, "owned-event", "location", 5, "merchant-binding"),
                Pending(2, "foreign-event", "location", 5, "merchant-binding"),
                Pending(1, "other-location", "elsewhere", 5, "merchant-binding"),
                Pending(1, "other-app", "location", 6, "merchant-binding"),
                Pending(1, "other-merchant", "location", 5, "different"),
                Pending(1, "processed", "location", 5, "merchant-binding", now));
            await db.SaveChangesAsync();

            var controller = new SquareAttendanceReviewController(db, new ClientAccessService(db))
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "owner")], "test"))
                    }
                }
            };
            var index = (ViewResult)await controller.Index(null, CancellationToken.None);
            ((IReadOnlyList<AttendanceCheckpointItem>)index.Model).Select(x => x.Id).ShouldBe(new[] { 1 });
            (await controller.Details(2, CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
            var result = (ViewResult)await controller.Details(1, CancellationToken.None);
            var details = (AttendanceReviewDetails)result.Model;
            details.Counts.Single(x => x.Readiness == "Ready").Count.ShouldBe(1);
            details.Counts.Single(x => x.Readiness == "Blocked").Count.ShouldBe(2);
            details.Blocked.Single(x => x.TimecardId == "blocked").Reason.ShouldBe("Missing Fourth employee mapping");
            details.Blocked.Single(x => x.TimecardId == "diagnose").Reason.ShouldBe("Needs investigation");
            details.PendingCount.ShouldBe(1);
            details.Pending.Single().TimecardId.ShouldBe("owned-event");
            var stale = await db.SquareAttendanceRevisions.SingleAsync(x => x.CheckpointId == 1 && x.TimecardId == "fixed" &&
                x.RevisionNumber == 1);
            var held = await db.SquareAttendanceRevisions.SingleAsync(x => x.CheckpointId == 1 && x.TimecardId == "blocked");
            var foreign = await db.SquareAttendanceRevisions.SingleAsync(x => x.CheckpointId == 2);
            details.Recent.Count.ShouldBe(3);
            details.Recent.Any(x => x.Id == stale.Id || x.Id == foreign.Id).ShouldBeFalse();
            (await controller.CheckSource(1, foreign.Id, CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
            (await controller.CheckSource(2, foreign.Id, CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
            var staleResult = (ViewResult)await controller.CheckSource(1, stale.Id, CancellationToken.None);
            ((AttendanceSourceCheck)staleResult.Model).Status.ShouldBe(FourthAttendanceSourceStatus.StaleRevision);
            var heldResult = (ViewResult)await controller.CheckSource(1, held.Id, CancellationToken.None);
            ((AttendanceSourceCheck)heldResult.Model).Status.ShouldBe(FourthAttendanceSourceStatus.SourceHeld);
            JsonSerializer.Serialize(heldResult.Model).ShouldNotContain("sensitive-employee");
            var serialized = JsonSerializer.Serialize(details);
            foreach (var privateValue in new[] { "foreign", "merchant-binding", "sensitive-reason", "sensitive-employee" })
                serialized.ShouldNotContain(privateValue);

            seller.SupplimentalData2 = SquareOAuthTokenMetadata.Serialize(new()
                { SquareOAuthApplicationId = 6, SquareMerchantId = "merchant-binding", SquareEnvironment = "Production" });
            await db.SaveChangesAsync();
            result = (ViewResult)await controller.Details(1, CancellationToken.None);
            details = (AttendanceReviewDetails)result.Model;
            details.CanScopeQueue.ShouldBeFalse();
            details.Pending.ShouldBeEmpty();

            SquareAttendanceRevision Revision(int checkpoint, string card, int number, string readiness, string reason = null) => new()
            {
                CheckpointId = checkpoint, TimecardId = card, RevisionNumber = number, Readiness = readiness, ObservedAtUtc = now,
                PayloadSha256 = new string('A', 64), ObservationJson = JsonSerializer.Serialize(new { Reason = reason, Employee = "sensitive-employee" })
            };
            SquareAttendanceRefreshRequest Pending(int brand, string id, string location, int app, string merchant, DateTime? processed = null) =>
                new() { BrandId = brand, EventId = id, TimecardId = id, SquareLocationId = location,
                    OAuthApplicationId = app, MerchantId = merchant, EventType = "labor.timecard.updated",
                    OccurredAtUtc = now, ProcessedAtUtc = processed };
        }
    }
}
