using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Configs.Store;
using data.pipeline.fourth.com.Models.Credentials;
using data.pipeline.fourth.com.Models.Mappings;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using domain.pipeline.fourth.com.Services.Square.SquareToFourthTimesheetsApi;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Shouldly;
using square.pipeline.fourth.com.Services;
using Square;
using shared.pipeline.fouth.com.Enums;
using shared.pipeline.fourth.com;
using web.pipeline.fourth.com.Controllers;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public class SquareAttendanceIntakeTests
    {
        private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-25T00:00:00Z");
        private static readonly DateTimeOffset End = Start.AddDays(1);
        private static readonly Dictionary<string, string> Employees = new() { ["member"] = "0042" };

        [Test]
        public async Task NewerTrackedRevisionWinsAndKeepsActualBreaksAcrossDst()
        {
            var current = Closed() with
            {
                Breaks = new[] {
                    BreakAt("unpaid", "2026-10-25T01:45:00+01:00", "2026-10-25T01:15:00+00:00", false),
                    BreakAt("paid", "2026-10-25T01:20:00+00:00", "2026-10-25T01:30:00+00:00", true)
                }
            };
            var older = current with { Version = 1, EndAt = null, Status = TimecardStatus.Open, Breaks = Array.Empty<Break>() };
            var source = new Source { StartRows = new[] { older }, EndRows = new[] { current }, Tracked = current };
            var result = (await Read(source, new[] { "card", "card" })).Single();
            result.Readiness.ShouldBe(AttendanceReadiness.Ready);
            result.SourceVersion.ShouldBe(2);
            result.FourthEmployeeNumber.ShouldBe("0042");
            result.ClockIn.Value.Offset.ShouldBe(TimeSpan.FromHours(1));
            result.Elapsed.ShouldBe(TimeSpan.FromHours(3));
            result.UnpaidBreakTime.ShouldBe(TimeSpan.FromMinutes(30));
            result.PaidBreakTime.ShouldBe(TimeSpan.FromMinutes(10));
            result.Breaks.Count.ShouldBe(2);
            source.Windows.ShouldBe(new[] { (Start.AddDays(-3), End, false), (Start.AddDays(-3), End, true) });
            source.Retrieved.ShouldBe(new[] { "card" });
        }

        [Test]
        public async Task EndWindowCanBringInShiftStartedBeforeLookback()
        {
            var source = new Source { EndRows = new[] { Closed() with { StartAt = "2026-10-20T00:30:00Z" } } };
            (await Read(source)).Single().Readiness.ShouldBe(AttendanceReadiness.Ready);
        }

        [TestCase(3, 29, 23)]
        [TestCase(10, 25, 25)]
        public async Task LondonCutoffIncludesClockOutOnlyOnTheNewDay(int month, int day, int hours)
        {
            var clock = SquareSalesTradingClock.ForAttendanceSource("Europe/London");
            var date = new DateOnly(2026, month, day);
            var today = clock.Window(date);
            var tomorrow = clock.Window(date.AddDays(1));
            (today.EndUtc - today.StartUtc).TotalHours.ShouldBe(hours);
            today.EndUtc.ShouldBe(tomorrow.StartUtc);
            var card = Closed() with { StartAt = today.StartUtc.AddHours(-2).ToString("O"), EndAt = today.EndUtc.ToString("O") };
            var source = new Source { EndRows = [card] };
            var intake = new SquareAttendanceIntake(source);
            (await intake.ReadAsync("loc", "Europe/London", today.StartUtc, today.EndUtc, TimeSpan.Zero, [], Employees))
                .ShouldBeEmpty();
            var next = await intake.ReadAsync("loc", "Europe/London", tomorrow.StartUtc, tomorrow.EndUtc, TimeSpan.Zero, [], Employees);
            next.Single().ClockOut!.Value.UtcDateTime.ShouldBe(today.EndUtc);
        }

        [Test]
        public async Task NewestOutOfWindowSearchCopyCannotPromoteAnOlderCopyButTargetedRereadCanRecordIt()
        {
            var old = Closed() with { Version = 1, StartAt = Start.AddHours(1).ToString("O") };
            var latest = old with { Version = 2, StartAt = Start.AddDays(-2).ToString("O"), EndAt = End.ToString("O") };
            var source = new Source { StartRows = [old], EndRows = [latest], Tracked = latest };
            var intake = new SquareAttendanceIntake(source);
            (await intake.ReadAsync("loc", "Europe/London", Start, End, TimeSpan.Zero, [], Employees)).ShouldBeEmpty();
            var corrected = await intake.ReadAsync("loc", "Europe/London", Start, End, TimeSpan.Zero, ["card"], Employees);
            corrected.Single().SourceVersion.ShouldBe(2);
        }

        [Test]
        public async Task MissingMappingAndMovedLocationAreBlocked()
        {
            var source = new Source { StartRows = new[] {
                Closed() with { Id = "missing", TeamMemberId = "unmapped" },
                Closed() with { Id = "moved", LocationId = "other" }
            }};
            var rows = await Read(source);
            rows.All(x => x.Readiness == AttendanceReadiness.Blocked && x.FourthEmployeeNumber == null).ShouldBeTrue();
            var missing = rows.Single(x => x.TimecardId == "missing");
            missing.Reason.ShouldBe(SquareAttendanceIntake.MissingEmployeeMappingReason);
            missing.SquareTeamMemberId.ShouldBe("unmapped");
            missing.ClockIn.ShouldNotBeNull();
            rows.Single(x => x.TimecardId == "moved").Reason.ShouldContain("another Square location");
            rows.Single(x => x.TimecardId == "moved").ClockIn.ShouldBeNull();
        }

        [Test]
        public async Task RouteInputRequiresExactCurrentRevisionScopeMappingsAndNoPendingSquareChange()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Brands.Add(new Brand { Id = 1, Active = true });
            db.Stores.Add(new Store { Id = 2, BrandId = 1, Active = true });
            db.StoreIntegrations.Add(new StoreIntegration { Id = 3, StoreId = 2, Active = true,
                IntegrationType = IntegrationTypes.SquareToFourthPosSales });
            db.SquareStoreConfigs.Add(new SquareStoreConfig { StoreIntegrationId = 3, LocationId = "loc", Active = true });
            var employee = new SquareEmployeeMapping { StoreIntegrationId = 3,
                SquareTeamMemberId = "member", FourthEmployeeNumber = "0042", Active = true };
            db.SquareEmployeeMappings.Add(employee);
            var credential = new BaseCredential { BrandId = 1, Active = true, CredentialType = CredentialTypes.SquareApi,
                SupplimentalData2 = SquareOAuthTokenMetadata.Serialize(new SquareOAuthTokenMetadata
                { SquareMerchantId = "seller", SquareOAuthApplicationId = 7, SquareEnvironment = "Production" }) };
            db.CredentialsPool.Add(credential);
            await db.SaveChangesAsync();
            var card = Closed();
            var poll = await new SquareAttendancePoller(db, new SquareAttendanceIntake(new Source { EndRows = [card] }))
                .PollAsync(1, 3, "loc", "Europe/London", Start.UtcDateTime, End.UtcDateTime, TimeSpan.Zero,
                    merchantId: "seller", oauthApplicationId: 7, squareEnvironment: "Production");
            poll.Ready.ShouldBe(1);
            var revision = await db.SquareAttendanceRevisions.SingleAsync();
            (await ReadCandidate(brand: 2)).Status.ShouldBe(FourthAttendanceSourceStatus.NotFound);
            (await ReadCandidate(expected: 2)).Status.ShouldBe(FourthAttendanceSourceStatus.StaleRevision);
            (await ReadCandidate()).Status.ShouldBe(FourthAttendanceSourceStatus.WorkforceMappingRequired);

            db.FourthWorkforceStoreConfigs.Add(new FourthWorkforceStoreConfig { StoreIntegrationId = 3,
                LocationCode = "TNA-004", Active = true });
            await db.SaveChangesAsync();
            var candidate = await ReadCandidate();
            candidate.Status.ShouldBe(FourthAttendanceSourceStatus.ReadyForRouteValidation);
            candidate.Input.FourthLocationCode.ShouldBe("TNA-004");
            candidate.Input.Observation.FourthEmployeeNumber.ShouldBe("0042");
            candidate.Input.StoredRevisionId.ShouldBe(revision.Id);
            var request = new FourthAttendanceSourceRequest(1, 3, revision.Id);
            (await FourthAttendanceSourceReader.ReadStoredRevisionAsync(db, request)).Status
                .ShouldBe(FourthAttendanceSourceStatus.ReadyForRouteValidation);
            foreach (var wrong in new[] { request with { BrandId = 2 }, request with { StoreIntegrationId = 4 },
                request with { StoredRevisionId = revision.Id + 1 } })
            {
                var missing = await FourthAttendanceSourceReader.ReadStoredRevisionAsync(db, wrong);
                missing.Status.ShouldBe(FourthAttendanceSourceStatus.NotFound);
                missing.Input.ShouldBeNull();
            }
            var storedGrant = credential.SupplimentalData2;
            foreach (var (app, environment) in new[] { (8, "Production"), (7, "Sandbox") })
            {
                credential.SupplimentalData2 = SquareOAuthTokenMetadata.Serialize(new SquareOAuthTokenMetadata
                    { SquareMerchantId = "seller", SquareOAuthApplicationId = app, SquareEnvironment = environment });
                await db.SaveChangesAsync();
                (await ReadCandidate()).Status.ShouldBe(FourthAttendanceSourceStatus.SquareBindingChanged);
                var changedPoller = new SquareAttendancePoller(db, new SquareAttendanceIntake(new Source { EndRows = [card] }));
                (await Should.ThrowAsync<InvalidOperationException>(() => changedPoller.PollAsync(1, 3, "loc", "Europe/London",
                    Start.UtcDateTime, End.UtcDateTime.AddDays(1), TimeSpan.Zero,
                    merchantId: "seller", oauthApplicationId: app, squareEnvironment: environment)))
                    .Message.ShouldContain("application or environment changed");
            }
            credential.SupplimentalData2 = storedGrant;
            await db.SaveChangesAsync();
            (await db.SquareAttendanceRevisions.CountAsync()).ShouldBe(1);

            var validJson = revision.ObservationJson;
            revision.ObservationJson = validJson + " ";
            await db.SaveChangesAsync();
            (await ReadCandidate()).Status.ShouldBe(FourthAttendanceSourceStatus.SourceHeld);
            revision.ObservationJson = validJson;
            employee.FourthEmployeeNumber = "0009";
            await db.SaveChangesAsync();
            (await ReadCandidate()).Status.ShouldBe(FourthAttendanceSourceStatus.EmployeeMappingChanged);
            employee.FourthEmployeeNumber = "0042";
            var pending = new SquareAttendanceRefreshRequest { BrandId = 1, MerchantId = "seller", OAuthApplicationId = 7,
                TimecardId = "card", SquareLocationId = "other-location", EventId = "move",
                EventType = "labor.timecard.updated", OccurredAtUtc = End.UtcDateTime, NextAttemptAtUtc = End.UtcDateTime.AddDays(2) };
            db.SquareAttendanceRefreshRequests.Add(pending);
            await db.SaveChangesAsync();
            (await ReadCandidate()).Status.ShouldBe(FourthAttendanceSourceStatus.PendingSquareChange);
            pending.ProcessedAtUtc = End.UtcDateTime;
            db.SquareAttendanceDeletions.Add(new SquareAttendanceDeletion { BrandId = 1, MerchantId = "seller",
                OAuthApplicationId = 7, TimecardId = "card", EventId = "deletion", OccurredAtUtc = End.UtcDateTime });
            await db.SaveChangesAsync();
            (await ReadCandidate()).Status.ShouldBe(FourthAttendanceSourceStatus.PendingSquareChange);
            db.ChangeTracker.HasChanges().ShouldBeFalse();

            Task<FourthAttendanceSourceResult> ReadCandidate(int brand = 1, int expected = 1) =>
                FourthAttendanceSourceReader.ReadAsync(db, brand, 3, "card", expected);
        }

        [Test]
        public void AttendanceSourceCommandRequiresThreeScopedNumericIds()
        {
            FourthAttendanceSourceRequest.TryParse(["--check-fourth-attendance-source", "1", "2", "2147483648"], out var parsed)
                .ShouldBeTrue();
            parsed.ShouldBe(new FourthAttendanceSourceRequest(1, 2, 2147483648));
            FourthAttendanceSourceRequest.TryParse(["--check-fourth-attendance-source", "1", "2", "0"], out _)
                .ShouldBeFalse();
            FourthAttendanceSourceRequest.TryParse(["--check-fourth-attendance-source", "1", "2", "square-test-id"], out _)
                .ShouldBeFalse();
            FourthAttendanceSourceRequest.TryParse(["--check-fourth-attendance-source", "1", "2", "3", "--apply"], out _)
                .ShouldBeFalse();
        }

        [Test]
        public async Task ConfirmsAnOlderBlockedCardFromTargetedRereadWithoutTurningMappingChangeIntoSquareConflict()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            var card = Closed() with { Breaks = [BreakAt("unpaid", "2026-10-25T01:45:00+01:00", "2026-10-25T01:15:00Z", false)] };
            await using (var db = new FourthPipelineContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                db.Brands.Add(new Brand { Id = 1 });
                db.Stores.Add(new Store { Id = 2, BrandId = 1 });
                db.StoreIntegrations.Add(new StoreIntegration { Id = 3, StoreId = 2, Active = true });
                db.SquareStoreConfigs.Add(new SquareStoreConfig { StoreIntegrationId = 3, LocationId = "loc", Active = true });
                await db.SaveChangesAsync();
                var first = await Run(db, new Source { EndRows = [card] }, End);
                first.Blocked.ShouldBe(1);
                var held = JsonSerializer.Deserialize<AttendanceObservation>((await db.SquareAttendanceRevisions.SingleAsync()).ObservationJson);
                held.FourthEmployeeNumber.ShouldBeNull();
                held.SquareTeamMemberId.ShouldBe("member");
                held.UnpaidBreakTime.ShouldBe(TimeSpan.FromMinutes(30));
                held.ClockIn!.Value.Offset.ShouldBe(TimeSpan.FromHours(1));
                held.Breaks.Single().Id.ShouldBe("unpaid");

                db.SquareEmployeeMappings.Add(new SquareEmployeeMapping { StoreIntegrationId = 3,
                    SquareTeamMemberId = "member", FourthEmployeeNumber = "0042", Active = true });
                await db.SaveChangesAsync();
            }
            await using (var db = new FourthPipelineContext(options))
            {
                // The card is older than the next scan's window and is not returned by search.
                var source = new Source { Tracked = card };
                var repaired = await Run(db, source, End.AddDays(1));
                repaired.Ready.ShouldBe(1);
                repaired.NewRevisions.ShouldBe(1);
                source.Retrieved.ShouldBe(new[] { "card" });
                var history = await db.SquareAttendanceRevisions.OrderBy(x => x.RevisionNumber).ToArrayAsync();
                history.Select(x => x.Readiness).ShouldBe(new[] { "Blocked", "Ready" });
                history[0].SourceHash.ShouldBe(history[1].SourceHash);
                history[1].RevisionConflict.ShouldBeFalse();
                var ready = JsonSerializer.Deserialize<AttendanceObservation>(history[1].ObservationJson);
                ready.FourthEmployeeNumber.ShouldBe("0042");
                ready.UnpaidBreakTime.ShouldBe(TimeSpan.FromMinutes(30));
                (await Run(db, new Source { EndRows = [card] }, End.AddDays(2))).NewRevisions.ShouldBe(0);
            }

            static Task<AttendancePollResult> Run(FourthPipelineContext db, Source source, DateTimeOffset end) =>
                new SquareAttendancePoller(db, new SquareAttendanceIntake(source))
                    .PollAsync(1, 3, "loc", "Europe/London", Start.UtcDateTime, end.UtcDateTime, TimeSpan.Zero);
        }

        [Test]
        public async Task OpenShiftKeepsOpenBreakWithoutInventingPaidHours()
        {
            var source = new Source { StartRows = new[] { Closed() with {
                Status = TimecardStatus.Open, EndAt = null,
                Breaks = new[] { BreakAt("open", "2026-10-25T01:45:00+01:00", null, false) }
            }}};
            var row = (await Read(source)).Single();
            row.Readiness.ShouldBe(AttendanceReadiness.Open);
            row.ClockOut.ShouldBeNull();
            row.UnpaidBreakTime.ShouldBeNull();
            row.PaidBreakTime.ShouldBeNull();
            row.Breaks.Single().End.ShouldBeNull();
        }

        [Test]
        public async Task InvalidBreaksAndEqualVersionConflictsAreNotExportable()
        {
            var invalid = Closed() with { Id = "invalid", Breaks = new[] {
                BreakAt("outside", "2026-10-25T04:00:00Z", "2026-10-25T04:05:00Z", false) }};
            var source = new Source { StartRows = new[] { Closed(), invalid },
                EndRows = new[] { Closed() with { EndAt = "2026-10-25T03:00:00Z" } } };
            var rows = await Read(source);
            rows.Single(x => x.TimecardId == "card").Reason.ShouldContain("Conflicting");
            rows.Single(x => x.TimecardId == "invalid").Reason.ShouldContain("outside");
        }

        [Test]
        public async Task MissingTrackedReadDoesNotBecomeDeletion()
        {
            await Should.ThrowAsync<InvalidOperationException>(() => Read(new Source(), new[] { "card" }));
        }

        [Test]
        public async Task NotFoundOnTrackedRereadKeepsLastObservationWithoutBlockingOtherCards()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            var first = Closed() with { Version = 1, EndAt = null, Status = TimecardStatus.Open };
            await using (var db = new FourthPipelineContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                db.Brands.Add(new Brand { Id = 1 });
                db.Stores.Add(new Store { Id = 2, BrandId = 1 });
                db.StoreIntegrations.Add(new StoreIntegration { Id = 3, StoreId = 2, Active = true });
                db.SquareStoreConfigs.Add(new SquareStoreConfig { StoreIntegrationId = 3, LocationId = "loc", Active = true });
                db.SquareEmployeeMappings.Add(new SquareEmployeeMapping { StoreIntegrationId = 3, SquareTeamMemberId = "member",
                    FourthEmployeeNumber = "0042", Active = true });
                await db.SaveChangesAsync();
                (await Run(db, new Source { StartRows = [first] }, End)).Open.ShouldBe(1);
            }

            var fresh = Closed() with { Id = "fresh", StartAt = "2026-10-26T10:00:00Z", EndAt = "2026-10-26T18:00:00Z",
                UpdatedAt = "2026-10-26T18:01:00Z" };
            await using (var db = new FourthPipelineContext(options))
            {
                var unauthorised = new Source { StartRows = [fresh],
                    RetrieveFailure = new SquareApiException("Not authorised", 401, new { }) };
                await Should.ThrowAsync<SquareApiException>(() => Run(db, unauthorised, End.AddDays(1)));
                (await db.SquareAttendanceCheckpoints.SingleAsync()).CompletedThroughUtc.ShouldBe(End.UtcDateTime);

                var missing = new Source { StartRows = [fresh], EndRows = [Closed()],
                    RetrieveFailure = new SquareApiException("Not found", 404, new { }) };
                var result = await Run(db, missing, End.AddDays(1));
                result.Advanced.ShouldBeTrue();
                result.Ready.ShouldBe(1);
                result.RereadsNotFound.ShouldBe(1);
                result.Deleted.ShouldBe(0);
                missing.Retrieved.ShouldBe(new[] { "card" });
                (await db.SquareAttendanceRevisions.SingleAsync(x => x.TimecardId == "card")).Readiness.ShouldBe("Open");
                (await db.SquareAttendanceRevisions.SingleAsync(x => x.TimecardId == "fresh")).Readiness.ShouldBe("Ready");
            }

            await using (var db = new FourthPipelineContext(options))
            {
                var corrected = new Source { Tracked = Closed() };
                var result = await Run(db, corrected, End.AddDays(2));
                result.RereadsNotFound.ShouldBe(0);
                result.Ready.ShouldBe(1);
                corrected.Retrieved.ShouldBe(new[] { "card" });
                (await db.SquareAttendanceRevisions.Where(x => x.TimecardId == "card").OrderBy(x => x.RevisionNumber)
                    .Select(x => x.Readiness).ToArrayAsync()).ShouldBe(new[] { "Open", "Ready" });
            }

            static Task<AttendancePollResult> Run(FourthPipelineContext db, Source source, DateTimeOffset end) =>
                new SquareAttendancePoller(db, new SquareAttendanceIntake(source))
                    .PollAsync(1, 3, "loc", "Europe/London", Start.UtcDateTime, end.UtcDateTime, TimeSpan.FromDays(1));
        }

        [Test]
        public async Task CrossStoreTimecardHoldsBothStoresWithoutTouchingAnotherSellerOrBrand()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using (var seed = new FourthPipelineContext(options))
            {
                await seed.Database.EnsureCreatedAsync();
                seed.Brands.AddRange(new Brand { Id = 1 }, new Brand { Id = 2 });
                foreach (var store in new[] { (Id: 1, Brand: 1), (Id: 2, Brand: 1), (Id: 3, Brand: 2), (Id: 4, Brand: 1) })
                {
                    seed.Stores.Add(new Store { Id = store.Id, BrandId = store.Brand });
                    seed.StoreIntegrations.Add(new StoreIntegration { Id = store.Id, StoreId = store.Id, Active = true });
                    seed.SquareStoreConfigs.Add(new SquareStoreConfig
                        { StoreIntegrationId = store.Id, LocationId = $"location-{store.Id}", Active = true });
                    seed.SquareEmployeeMappings.Add(new SquareEmployeeMapping
                        { StoreIntegrationId = store.Id, SquareTeamMemberId = "member", FourthEmployeeNumber = $"employee-{store.Id}", Active = true });
                }
                await seed.SaveChangesAsync();
            }

            async Task<AttendancePollResult> Observe(int brand, int store, string merchant, int version, int day = 0)
            {
                await using var db = new FourthPipelineContext(options);
                var location = $"location-{store}";
                var card = Closed() with { LocationId = location, Version = version };
                return await new SquareAttendancePoller(db, new SquareAttendanceIntake(new Source
                    { ExpectedLocation = location, EndRows = new[] { card }, Tracked = card }))
                    .PollAsync(brand, store, location, "Europe/London", Start.UtcDateTime, End.UtcDateTime.AddDays(day),
                        TimeSpan.Zero, merchantId: merchant, oauthApplicationId: 7);
            }

            (await Observe(1, 1, "seller", 2)).Ready.ShouldBe(1);
            (await Observe(2, 3, "seller", 2)).Ready.ShouldBe(1);
            (await Observe(1, 4, "other-seller", 2)).Ready.ShouldBe(1);
            var moved = await Observe(1, 2, "seller", 3);
            moved.Ready.ShouldBe(0);
            moved.Blocked.ShouldBe(1);
            moved.OtherStoreHolds.ShouldBe(1);
            var replay = await Observe(1, 2, "seller", 3, day: 1);
            replay.NewRevisions.ShouldBe(0);
            replay.OtherStoreHolds.ShouldBe(0);

            await using var final = new FourthPipelineContext(options);
            var rows = await final.SquareAttendanceRevisions.AsNoTracking().Include(x => x.Checkpoint).ToListAsync();
            var latest = rows.GroupBy(x => x.Checkpoint.StoreIntegrationId)
                .ToDictionary(x => x.Key, x => x.MaxBy(r => r.RevisionNumber));
            foreach (var store in new[] { 1, 2 })
            {
                var held = latest[store];
                held.Readiness.ShouldBe("Blocked");
                var observation = JsonSerializer.Deserialize<AttendanceObservation>(held.ObservationJson);
                observation.Reason.ShouldBe(SquareAttendancePoller.TransferHoldReason);
                observation.FourthEmployeeNumber.ShouldBeNull();
            }
            latest[1].SourceVersion.ShouldBe(2);
            latest[2].SourceVersion.ShouldBe(3);
            latest[3].Readiness.ShouldBe("Ready");
            latest[4].Readiness.ShouldBe("Ready");
        }

        [Test]
        [Explicit("Uses an isolated LocalDB database, fake Square source and no vendor calls.")]
        public async Task ConcurrentStoreCommitsLeaveNoReadyCopyOfTheSameTimecard()
        {
            var options = new DbContextOptionsBuilder<FourthPipelineContext>()
                .UseSqlServer($@"Server=(localdb)\MSSQLLocalDB;Database=FourthAttendanceTransferTest_{Guid.NewGuid():N};Integrated Security=true;Connect Timeout=10")
                .Options;
            await using var seed = new FourthPipelineContext(options);
            try
            {
                await seed.Database.EnsureCreatedAsync();
                var brand = new Brand { Name = "Test brand" };
                StoreIntegration StoreWithMapping(string location)
                {
                    var integration = new StoreIntegration { Store = new Store { Brand = brand }, Active = true };
                    seed.SquareStoreConfigs.Add(new SquareStoreConfig { StoreIntegration = integration, LocationId = location, Active = true });
                    seed.SquareEmployeeMappings.Add(new SquareEmployeeMapping
                        { StoreIntegration = integration, SquareTeamMemberId = "member", FourthEmployeeNumber = location, Active = true });
                    return integration;
                }
                var first = StoreWithMapping("first");
                var second = StoreWithMapping("second");
                await seed.SaveChangesAsync();
                var bothReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var arrived = 0;
                async Task<AttendancePollResult> PollConcurrently(int store, string location)
                {
                    await using var db = new FourthPipelineContext(options);
                    var source = new Source
                    {
                        ExpectedLocation = location, EndRows = new[] { Closed() with { LocationId = location } },
                        BeforeEndSearchReturns = () =>
                        {
                            if (Interlocked.Increment(ref arrived) == 2) bothReady.TrySetResult();
                            return bothReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
                        }
                    };
                    return await new SquareAttendancePoller(db, new SquareAttendanceIntake(source))
                        .PollAsync(brand.Id, store, location, "Europe/London", Start.UtcDateTime, End.UtcDateTime,
                            TimeSpan.Zero, merchantId: "seller", oauthApplicationId: 7);
                }

                var results = await Task.WhenAll(PollConcurrently(first.Id, "first"), PollConcurrently(second.Id, "second"));
                results.Sum(x => x.OtherStoreHolds).ShouldBe(1);
                var rows = await seed.SquareAttendanceRevisions.AsNoTracking().ToListAsync();
                rows.GroupBy(x => x.CheckpointId).Select(g => g.MaxBy(x => x.RevisionNumber).Readiness)
                    .ShouldBe(new[] { "Blocked", "Blocked" });
            }
            finally { await seed.Database.EnsureDeletedAsync(); }
        }

        [Test]
        public async Task DeferredBatchDoesNotStarveLaterEventsOrPublishAnOutOfBatchStaleCard()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            var clock = new TestClock(Start.AddDays(8));
            await using (var seed = new FourthPipelineContext(options))
            {
                await seed.Database.EnsureCreatedAsync();
                seed.Brands.Add(new Brand { Id = 1 });
                seed.Stores.Add(new Store { Id = 2, BrandId = 1 });
                seed.StoreIntegrations.Add(new StoreIntegration { Id = 3, StoreId = 2, Active = true });
                seed.SquareStoreConfigs.Add(new SquareStoreConfig { StoreIntegrationId = 3, LocationId = "loc", Active = true });
                seed.SquareEmployeeMappings.Add(new SquareEmployeeMapping
                    { StoreIntegrationId = 3, SquareTeamMemberId = "member", FourthEmployeeNumber = "0042", Active = true });
                await seed.SaveChangesAsync();
                seed.SquareAttendanceRefreshRequests.AddRange(Enumerable.Range(1, 101).Select(i => new SquareAttendanceRefreshRequest
                {
                    Id = i, BrandId = 1, MerchantId = "seller", OAuthApplicationId = 7, SquareLocationId = "loc",
                    EventId = "event-" + i, EventType = "labor.timecard.updated", TimecardId = i <= 100 ? "deferred" : "later",
                    SourceVersion = 3, OccurredAtUtc = clock.GetUtcNow().UtcDateTime
                }));
                await seed.SaveChangesAsync();
            }

            await using (var first = new FourthPipelineContext(options))
            {
                var source = new Source { StartRows = new[] { Closed() with { Id = "later" } } };
                var result = await Poll(first, source, Start.UtcDateTime, End.UtcDateTime, clock);
                result.Advanced.ShouldBeTrue();
                result.RefreshesDeferred.ShouldBe(101);
                result.NewRevisions.ShouldBe(0);
                source.Retrieved.ShouldBe(new[] { "deferred" });
                var queue = await first.SquareAttendanceRefreshRequests.AsNoTracking().OrderBy(x => x.Id).ToArrayAsync();
                queue.Take(100).All(x => x.NextAttemptAtUtc == clock.GetUtcNow().UtcDateTime.AddMinutes(15) &&
                    x.AttemptCount == 1 && x.ProcessedAtUtc == null).ShouldBeTrue();
                queue.Last().NextAttemptAtUtc.ShouldBeNull();
            }

            await using (var second = new FourthPipelineContext(options))
            {
                var source = new Source { Other = Closed() with { Id = "later", Version = 3 } };
                var result = await Poll(second, source, Start.UtcDateTime, End.UtcDateTime, clock);
                result.Advanced.ShouldBeFalse();
                result.RefreshesProcessed.ShouldBe(1);
                result.Ready.ShouldBe(1);
                source.Retrieved.ShouldBe(new[] { "later" });
                (await second.SquareAttendanceRevisions.SingleAsync()).SourceVersion.ShouldBe(3);
            }

            clock.Advance(TimeSpan.FromMinutes(15));
            await using (var retry = new FourthPipelineContext(options))
            {
                var source = new Source();
                var result = await Poll(retry, source, Start.UtcDateTime, End.UtcDateTime, clock);
                result.RefreshesDeferred.ShouldBe(100);
                source.Retrieved.ShouldBe(new[] { "deferred" });
                (await retry.SquareAttendanceRefreshRequests.Where(x => x.Id == 1).SingleAsync())
                    .NextAttemptAtUtc.ShouldBe(clock.GetUtcNow().UtcDateTime.AddMinutes(30));
            }
        }

        [Test]
        public async Task DurableIntakeResumesFromCheckpointAndIgnoresStaleOrUnchangedCopies()
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            var start = Start.UtcDateTime;
            var end = End.UtcDateTime;
            var open = Closed() with { Version = 1, EndAt = null, Status = TimecardStatus.Open };
            await using (var db = new FourthPipelineContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                db.Brands.Add(new Brand { Id = 1 });
                db.Stores.Add(new Store { Id = 2, BrandId = 1 });
                db.StoreIntegrations.Add(new StoreIntegration { Id = 3, StoreId = 2, Active = true });
                db.SquareStoreConfigs.Add(new SquareStoreConfig { StoreIntegrationId = 3, LocationId = "loc", Active = true });
                db.SquareEmployeeMappings.Add(new SquareEmployeeMapping
                {
                    StoreIntegrationId = 3, SquareTeamMemberId = "member", FourthEmployeeNumber = "0042", Active = true
                });
                await db.SaveChangesAsync();
                var result = await Poll(db, new Source { StartRows = new[] { open } }, start, end);
                result.Open.ShouldBe(1);
                result.NewRevisions.ShouldBe(1);
            }

            await using (var db = new FourthPipelineContext(options))
            {
                await Should.ThrowAsync<InvalidOperationException>(() => Poll(db, new Source(), start, end.AddDays(1)));
                (await db.SquareAttendanceCheckpoints.SingleAsync()).CompletedThroughUtc.ShouldBe(end);
                var late = new Source { Tracked = Closed() };
                var result = await Poll(db, late, start, end.AddDays(1));
                result.StartUtc.ShouldBe(end);
                result.Ready.ShouldBe(1);
                late.Retrieved.ShouldBe(new[] { "card" });
            }

            await using (var db = new FourthPipelineContext(options))
            {
                var older = await Poll(db, new Source { StartRows = new[] { open } }, start, end.AddDays(2));
                older.NewRevisions.ShouldBe(0);
                var replay = await Poll(db, new Source { StartRows = new[] { Closed() } }, start, end.AddDays(3));
                replay.NewRevisions.ShouldBe(0);
                (await db.SquareAttendanceRevisions.OrderBy(x => x.RevisionNumber).Select(x => x.Readiness).ToArrayAsync())
                    .ShouldBe(new[] { "Open", "Ready" });
                await Should.ThrowAsync<InvalidOperationException>(() =>
                    new SquareAttendancePoller(db, new SquareAttendanceIntake(new Source()))
                        .PollAsync(99, 3, "loc", "Europe/London", start, end.AddDays(4), TimeSpan.Zero));
            }

            await using (var db = new FourthPipelineContext(options))
            {
                var conflict = Closed() with { EndAt = "2026-10-25T03:00:00Z" };
                (await Poll(db, new Source { StartRows = new[] { conflict } }, start, end.AddDays(4))).Blocked.ShouldBe(1);
                var repeated = await Poll(db, new Source { Tracked = Closed() }, start, end.AddDays(5));
                repeated.Blocked.ShouldBe(1);
                repeated.NewRevisions.ShouldBe(0);
                db.CredentialsPool.Add(new BaseCredential { BrandId = 1, Active = true, CredentialType = CredentialTypes.SquareApi,
                    SupplimentalData2 = SquareOAuthTokenMetadata.Serialize(new SquareOAuthTokenMetadata
                    { SquareMerchantId = "seller", SquareOAuthApplicationId = 7 }) });
                await db.SaveChangesAsync();

                (await Deliver(db, "seller", "delete-1", false)).ShouldBeOfType<UnauthorizedResult>();
                (await Deliver(db, "wrong-seller", "delete-1", true)).ShouldBeOfType<ForbidResult>();
                (await Deliver(db, "seller", "update-1", true, "labor.timecard.updated")).ShouldBeOfType<NoContentResult>();
                (await Deliver(db, "seller", "update-1", true, "labor.timecard.updated")).ShouldBeOfType<NoContentResult>();
                (await db.SquareAttendanceRefreshRequests.CountAsync()).ShouldBe(1);
                (await Deliver(db, "seller", "update-other", true, "labor.timecard.updated", "other-card")).ShouldBeOfType<NoContentResult>();
            }

            await using (var db = new FourthPipelineContext(options))
            {
                // No new day, and the card is only available via a targeted reread.
                var readyOther = Closed() with { Id = "other-card", Version = 3, UpdatedAt = "2026-10-28T12:00:00Z" };
                var behind = new Source { Tracked = Closed(), Other = readyOther };
                var clock = new TestClock(DateTimeOffset.UtcNow);
                var partial = await Poll(db, behind, start, end.AddDays(5), clock);
                partial.RefreshesDeferred.ShouldBe(1);
                partial.RefreshesProcessed.ShouldBe(1);
                (await db.SquareAttendanceRefreshRequests.AsNoTracking().SingleAsync(x => x.EventId == "update-1")).ProcessedAtUtc.ShouldBeNull();
                var newer = new Source { Tracked = Closed() with
                {
                    Version = 3, EndAt = "2026-10-25T03:00:00Z", UpdatedAt = "2026-10-28T12:00:00Z"
                }};
                clock.Advance(TimeSpan.FromMinutes(15));
                var result = await Poll(db, newer, start, end.AddDays(5), clock);
                result.Advanced.ShouldBeFalse();
                result.Ready.ShouldBe(1);
                result.RefreshesProcessed.ShouldBe(1);
                newer.Windows.ShouldBeEmpty();
                newer.Retrieved.ShouldBe(new[] { "card" });
                (await db.SquareAttendanceRefreshRequests.SingleAsync(x => x.EventId == "update-1")).ProcessedAtUtc.ShouldNotBeNull();
                (await Deliver(db, "seller", "delete-1", true)).ShouldBeOfType<NoContentResult>();
                (await Deliver(db, "seller", "delete-1", true)).ShouldBeOfType<NoContentResult>();
                (await db.SquareAttendanceDeletions.CountAsync()).ShouldBe(1);
            }

            await using (var db = new FourthPipelineContext(options))
            {
                // Process an event even when there is no new completed polling window.
                var removed = await Poll(db, new Source(), start, end.AddDays(5));
                removed.Advanced.ShouldBeFalse();
                removed.Deleted.ShouldBe(1);
                var stale = await Poll(db, new Source { StartRows = new[] { Closed() } }, start, end.AddDays(6));
                stale.NewRevisions.ShouldBe(0);
                (await db.SquareAttendanceRevisions.Where(x => x.TimecardId == "card")
                    .OrderBy(x => x.RevisionNumber).Select(x => x.Readiness).ToArrayAsync())
                    .ShouldBe(new[] { "Open", "Ready", "Blocked", "Ready", "Deleted" });
            }
        }

        private static Task<AttendancePollResult> Poll(FourthPipelineContext db, Source source, DateTime start, DateTime end,
            TimeProvider timeProvider = null) =>
            new SquareAttendancePoller(db, new SquareAttendanceIntake(source), timeProvider)
                .PollAsync(1, 3, "loc", "Europe/London", start, end, TimeSpan.FromDays(7), merchantId: "seller", oauthApplicationId: 7);

        private sealed class TestClock(DateTimeOffset now) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => now;
            public void Advance(TimeSpan duration) => now += duration;
        }

        private static async Task<IActionResult> Deliver(FourthPipelineContext db, string merchant, string eventId, bool validSignature,
            string type = "labor.timecard.deleted", string cardId = "card")
        {
            const string url = "https://portal.example/square-webhooks/attendance/test";
            const string key = "test-signing-key";
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["SquareAttendanceWebhooks:test:Enabled"] = "true",
                ["SquareAttendanceWebhooks:test:NotificationUrl"] = url,
                ["SquareAttendanceWebhooks:test:SignatureKey"] = key,
                ["SquareAttendanceWebhooks:test:BrandId"] = "1",
                ["SquareAttendanceWebhooks:test:OAuthApplicationId"] = "7",
                ["SquareAttendanceWebhooks:test:MerchantId"] = "seller"
            }).Build();
            object data = type == "labor.timecard.deleted" ? new { id = cardId, deleted = true } :
                new { id = cardId, @object = new { timecard = new { id = cardId, location_id = "loc",
                    version = 3, updated_at = "2026-10-28T12:00:00Z", wage = "not persisted" } } };
            var body = JsonSerializer.Serialize(new { merchant_id = merchant, event_id = eventId,
                type, created_at = "2026-10-29T04:00:00Z", data });
            var context = new DefaultHttpContext();
            await using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(body));
            context.Request.Body = bytes;
            context.Request.Headers["x-square-hmacsha256-signature"] = validSignature
                ? Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(url + body))) : "not-valid";
            var controller = new SquareAttendanceWebhooksController(db, config)
            { ControllerContext = new ControllerContext { HttpContext = context } };
            return await controller.Receive("test", CancellationToken.None);
        }

        [TestCase("matching-transfer", 0, 0, 1)]
        [TestCase("different-app", 1, 0, 0)]
        [TestCase("confirmed-deletion", 0, 1, 0)]
        public async Task FirstWindowHonorsSignedLocationChangesWithoutConsumingTheOtherQueue(
            string scenario, int ready, int deleted, int locationHolds)
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(connection).Options;
            await using var db = new FourthPipelineContext(options);
            await db.Database.EnsureCreatedAsync();
            db.Brands.Add(new Brand { Id = 1, Active = true });
            db.Stores.Add(new Store { Id = 2, BrandId = 1, Active = true });
            db.StoreIntegrations.Add(new StoreIntegration { Id = 3, StoreId = 2, Active = true });
            db.SquareStoreConfigs.Add(new SquareStoreConfig { StoreIntegrationId = 3, LocationId = "loc", Active = true });
            db.SquareEmployeeMappings.Add(new SquareEmployeeMapping { StoreIntegrationId = 3, Active = true,
                SquareTeamMemberId = "member", FourthEmployeeNumber = "0042" });
            db.SquareAttendanceRefreshRequests.Add(new SquareAttendanceRefreshRequest
            {
                BrandId = 1, MerchantId = "seller", OAuthApplicationId = scenario == "different-app" ? 8 : 7,
                SquareLocationId = "new-location", EventId = "signed-move", EventType = "labor.timecard.updated",
                TimecardId = "card", OccurredAtUtc = Start.AddHours(4).UtcDateTime, SourceVersion = 3
            });
            if (scenario == "confirmed-deletion")
                db.SquareAttendanceDeletions.Add(new SquareAttendanceDeletion { BrandId = 1, MerchantId = "seller",
                    OAuthApplicationId = 7, EventId = "signed-delete", TimecardId = "card", OccurredAtUtc = End.UtcDateTime });
            await db.SaveChangesAsync();

            var source = new Source { EndRows = [Closed()] };
            var result = await new SquareAttendancePoller(db, new SquareAttendanceIntake(source))
                .PollAsync(1, 3, "loc", "Europe/London", Start.UtcDateTime, End.UtcDateTime, TimeSpan.Zero,
                    merchantId: "seller", oauthApplicationId: 7, squareEnvironment: "Production");
            result.Advanced.ShouldBeTrue();
            result.Ready.ShouldBe(ready);
            result.Deleted.ShouldBe(deleted);
            result.PendingLocationHolds.ShouldBe(locationHolds);
            (await db.SquareAttendanceRevisions.CountAsync()).ShouldBe(ready + deleted);
            (await db.SquareAttendanceRefreshRequests.SingleAsync()).ProcessedAtUtc.ShouldBeNull();
            source.Retrieved.ShouldBeEmpty();
        }

        [Test]
        public async Task SquareEndSearchPagesWithoutAStartFilterAndRejectsRepeatedCursor()
        {
            using var handler = new SquareHttp();
            using var http = new HttpClient(handler);
            var labor = new TestLaborService(http);
            var rows = await labor.SearchAsync("loc", Start, End, true, CancellationToken.None);
            handler.Requests.ShouldBe(2);
            rows.Select(x => x.Id).ShouldBe(new[] { "page-1", "page-2" });

            using var repeated = new SquareHttp { RepeatCursor = true };
            using var repeatedHttp = new HttpClient(repeated);
            await Should.ThrowAsync<InvalidOperationException>(() =>
                new TestLaborService(repeatedHttp).SearchAsync("loc", Start, End, true, CancellationToken.None));
            repeated.Requests.ShouldBe(2);
        }

        private static Timecard Closed() => new()
        {
            Id = "card", LocationId = "loc", TeamMemberId = "member", Status = TimecardStatus.Closed,
            StartAt = "2026-10-25T00:30:00+01:00", EndAt = "2026-10-25T02:30:00Z",
            UpdatedAt = "2026-10-25T02:31:00Z", Version = 2
        };

        private static Break BreakAt(string id, string start, string end, bool paid) => new()
        {
            Id = id, StartAt = start, EndAt = end, IsPaid = paid, BreakTypeId = "type",
            Name = "Break", ExpectedDuration = "PT15M"
        };

        private static Task<IReadOnlyList<AttendanceObservation>> Read(Source source, string[] tracked = null) =>
            new SquareAttendanceIntake(source).ReadAsync("loc", "Europe/London", Start, End, TimeSpan.FromDays(3), tracked, Employees);

        private sealed class Source : ISquareTimecardSource
        {
            public string ExpectedLocation { get; init; } = "loc";
            public Func<Task> BeforeEndSearchReturns { get; init; }
            public IReadOnlyList<Timecard> StartRows { get; init; } = Array.Empty<Timecard>();
            public IReadOnlyList<Timecard> EndRows { get; init; } = Array.Empty<Timecard>();
            public Timecard Tracked { get; init; }
            public Timecard Other { get; init; }
            public Exception RetrieveFailure { get; init; }
            public List<(DateTimeOffset Start, DateTimeOffset End, bool ByEnd)> Windows { get; } = new();
            public List<string> Retrieved { get; } = new();
            public async Task<IReadOnlyList<Timecard>> SearchAsync(string location, DateTimeOffset start,
                DateTimeOffset end, bool byClockOut, CancellationToken ct)
            {
                location.ShouldBe(ExpectedLocation);
                Windows.Add((start, end, byClockOut));
                if (byClockOut && BeforeEndSearchReturns != null) await BeforeEndSearchReturns();
                return byClockOut ? EndRows : StartRows;
            }
            public Task<Timecard> RetrieveAsync(string id, CancellationToken ct)
            {
                Retrieved.Add(id);
                if (RetrieveFailure != null) return Task.FromException<Timecard>(RetrieveFailure);
                return Task.FromResult(id == Other?.Id ? Other : Tracked);
            }
        }

        private sealed class TestLaborService : LaborService
        {
            public TestLaborService(HttpClient http) : base("fake-only") =>
                _client = new SquareClient("fake-only", new ClientOptions { BaseUrl = "https://square.example", HttpClient = http });
        }

        private sealed class SquareHttp : HttpMessageHandler
        {
            public int Requests { get; private set; }
            public bool RepeatCursor { get; init; }
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Requests++;
                request.RequestUri.Host.ShouldBe("square.example");
                request.RequestUri.AbsolutePath.ShouldBe("/v2/labor/timecards/search");
                using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                var filter = json.RootElement.GetProperty("query").GetProperty("filter");
                filter.GetProperty("location_ids")[0].GetString().ShouldBe("loc");
                filter.GetProperty("end").GetProperty("start_at").GetString().ShouldBe("2026-10-25T00:00:00.0000000Z");
                filter.TryGetProperty("start", out _).ShouldBeFalse();
                if (Requests == 2) json.RootElement.GetProperty("cursor").GetString().ShouldBe("cursor-1");
                var cursor = Requests == 1 || RepeatCursor ? ",\"cursor\":\"cursor-1\"" : "";
                var body = $"{{\"timecards\":[{{\"id\":\"page-{Requests}\",\"location_id\":\"loc\",\"team_member_id\":\"member\",\"start_at\":\"2026-10-25T00:00:00Z\"}}]{cursor}}}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
        }
    }
}
