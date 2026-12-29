using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using com.fourth.pipeline.pos.Services.SalesApi;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;
using domain.pipeline.fourth.com.Services.Square;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Shouldly;
using web.pipeline.fourth.com.Controllers;
using web.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    [TestFixture]
    public class PosSalesSubmissionLedgerTests
    {
        private static readonly SquareSalesTradingClock Clock = new("Europe/London");
        private SqliteConnection _connection;
        private DbContextOptions<FourthPipelineContext> _options;

        [SetUp]
        public async Task SetUp()
        {
            _connection = new SqliteConnection("Data Source=:memory:");
            await _connection.OpenAsync();
            _options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlite(_connection).Options;
            await using var db = new FourthPipelineContext(_options);
            await db.Database.EnsureCreatedAsync();
            db.Brands.AddRange(new Brand { Id = 1 }, new Brand { Id = 2 });
            db.Stores.AddRange(new Store { Id = 10, BrandId = 1 }, new Store { Id = 20, BrandId = 2 });
            db.StoreIntegrations.AddRange(new StoreIntegration { Id = 11, StoreId = 10 },
                new StoreIntegration { Id = 12, StoreId = 10 }, new StoreIntegration { Id = 21, StoreId = 20 });
            await db.SaveChangesAsync();
        }

        [TearDown]
        public async Task TearDown() => await _connection.DisposeAsync();

        [Test]
        public async Task RestartAfterClaimHoldsEvenChangedBytesOrMapping()
        {
            await using (var first = new FourthPipelineContext(_options))
            {
                (await new PosSalesSubmissionLedger(first).TryClaimAsync(Submission(), Clock)).Acquired.ShouldBeTrue();
                // Simulate losing the process before it can record the result.
            }
            await using var next = new FourthPipelineContext(_options);
            var changed = Submission();
            changed.PayloadSha256 = new string('B', 64);
            changed.FourthSiteCode = "changed";
            var retry = await new PosSalesSubmissionLedger(next).TryClaimAsync(changed, Clock);
            retry.Acquired.ShouldBeFalse();
            retry.ExistingStatus.ShouldBe(PosSalesSubmissionLedger.DispatchClaimed);
            (await next.PosSalesSubmissions.SingleAsync()).PayloadSha256.ShouldBe(new string('A', 64));
        }

        [TestCase(PosUploadOutcome.FileReceived, "FileReceived")]
        [TestCase(PosUploadOutcome.Unknown, "UnknownOutcome")]
        [TestCase(PosUploadOutcome.Rejected, "Rejected")]
        [TestCase(PosUploadOutcome.AuthenticationFailed, "AuthenticationFailed")]
        public async Task OutcomePersistsAndDoesNotUnlockAutomaticReplay(PosUploadOutcome outcome, string expected)
        {
            await using (var first = new FourthPipelineContext(_options))
            {
                var ledger = new PosSalesSubmissionLedger(first);
                var submission = Submission();
                (await ledger.TryClaimAsync(submission, Clock)).Acquired.ShouldBeTrue();
                await ledger.RecordOutcomeAsync(submission, new PosUploadResult(outcome, 200));
            }
            await using var next = new FourthPipelineContext(_options);
            (await next.PosSalesSubmissions.SingleAsync()).OutcomeAtUtc.ShouldNotBeNull();
            (await new PosSalesSubmissionLedger(next).TryClaimAsync(Submission(), Clock)).ExistingStatus.ShouldBe(expected);
        }

        [Test]
        public async Task HoldBeforeSendRecordsNoHttpStatusAndRetainsDuplicateProtection()
        {
            await using var db = new FourthPipelineContext(_options);
            var ledger = new PosSalesSubmissionLedger(db);
            var submission = Submission();
            (await ledger.TryClaimAsync(submission, Clock)).Acquired.ShouldBeTrue();
            await ledger.RecordHoldBeforeSendAsync(submission);
            var persisted = await db.PosSalesSubmissions.AsNoTracking().SingleAsync();
            persisted.Status.ShouldBe(PosSalesSubmissionLedger.HeldBeforeSend);
            persisted.HttpStatusCode.ShouldBeNull();
            persisted.OutcomeAtUtc.ShouldNotBeNull();
            var replay = await ledger.TryClaimAsync(Submission(), Clock);
            replay.Acquired.ShouldBeFalse();
            replay.ExistingStatus.ShouldBe(PosSalesSubmissionLedger.HeldBeforeSend);
        }

        [Test]
        public async Task OutcomeUpdatesOnlyItsOwnStillPendingClaimAndDoesNotFlushOtherWrites()
        {
            await using var db = new FourthPipelineContext(_options);
            var ledger = new PosSalesSubmissionLedger(db);
            var first = Submission();
            var second = Submission(2, 21);
            (await ledger.TryClaimAsync(first, Clock)).Acquired.ShouldBeTrue();
            (await ledger.TryClaimAsync(second, Clock)).Acquired.ShouldBeTrue();
            await using var other = new FourthPipelineContext(_options);
            await other.PosSalesSubmissions.Where(x => x.Id == first.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "UnknownOutcome"));
            await Should.ThrowAsync<InvalidOperationException>(() =>
                ledger.RecordOutcomeAsync(first, new PosUploadResult(PosUploadOutcome.FileReceived, 200)));
            first.Status.ShouldBe(PosSalesSubmissionLedger.DispatchClaimed);
            db.Brands.Add(new Brand { Id = 9 });
            await ledger.RecordOutcomeAsync(second, new PosUploadResult(PosUploadOutcome.AuthenticationFailed, 403));
            (await other.Brands.AnyAsync(x => x.Id == 9)).ShouldBeFalse();
            await db.SaveChangesAsync();
            (await other.PosSalesSubmissions.AsNoTracking().SingleAsync(x => x.Id == first.Id)).Status.ShouldBe("UnknownOutcome");
            (await other.PosSalesSubmissions.AsNoTracking().SingleAsync(x => x.Id == second.Id)).HttpStatusCode.ShouldBe(403);
        }

        [TestCase(false, "2026-03-28T04:00Z", "2026-03-29T03:00Z", true, true, "OverridePreview")]
        [TestCase(false, "2026-03-28T04:00Z", null, true, true, "OverridePreview")]
        [TestCase(false, null, "2026-03-29T03:00Z", true, true, "OverridePreview")]
        [TestCase(true, null, null, true, true, "RecoveryPreview")]
        [TestCase(false, null, null, false, true, "Generated")]
        [TestCase(false, null, null, true, false, "Generated")]
        [TestCase(false, " ", null, true, true, null)]
        public void OnlyNormalRunsWithBothSwitchesCanProceedToDispatchChecks(
            bool recovery, string from, string to, bool master, bool store, string expected) =>
            PosSalesDispatchPolicy.PreviewStatus(recovery, from, to, master, store).ShouldBe(expected);

        [Test]
        public async Task SchemaRejectsDuplicateClaimsEvenWhenPreflightIsBypassed()
        {
            await using var db = new FourthPipelineContext(_options);
            (await new PosSalesSubmissionLedger(db).TryClaimAsync(Submission(), Clock)).Acquired.ShouldBeTrue();
            await using var concurrent = new FourthPipelineContext(_options);
            var sameStore = Submission(square: "different-location");
            sameStore.Status = PosSalesSubmissionLedger.DispatchClaimed;
            concurrent.PosSalesSubmissions.Add(sameStore);
            await Should.ThrowAsync<DbUpdateException>(() => concurrent.SaveChangesAsync());
            concurrent.ChangeTracker.Clear();
            var sameLocation = Submission(store: 12);
            sameLocation.Status = PosSalesSubmissionLedger.DispatchClaimed;
            concurrent.PosSalesSubmissions.Add(sameLocation);
            await Should.ThrowAsync<DbUpdateException>(() => concurrent.SaveChangesAsync());
        }

        [Test]
        public async Task PreviewComparesBytesWithoutCreatingClaimsOrExposingAFormerTenantsEvidence()
        {
            await using var db = new FourthPipelineContext(_options);
            var ledger = new PosSalesSubmissionLedger(db);
            (await ledger.InspectPriorDispatchAsync(Submission())).ShouldBeNull();
            (await db.PosSalesSubmissions.CountAsync()).ShouldBe(0);
            var original = Submission();
            (await ledger.TryClaimAsync(original, Clock)).Acquired.ShouldBeTrue();
            var same = await ledger.InspectPriorDispatchAsync(Submission());
            same.PriorSubmissionId.ShouldBe(original.Id);
            same.Comparison.ShouldBe("ExactPayloadReplay");
            same.DestinationChanged.ShouldBe(false);
            var revised = Submission();
            revised.PayloadSha256 = new string('B', 64);
            revised.FourthSiteCode = "changed-site";
            revised.RowCount = 5;
            var review = await ledger.InspectPriorDispatchAsync(revised);
            review.Comparison.ShouldBe("ChangedPayload");
            review.CandidateRows.ShouldBe(5);
            review.PriorRows.ShouldBe(1);
            review.DestinationChanged.ShouldBe(true);
            (await ledger.TryClaimAsync(revised, Clock)).Evidence.ShouldBe(review);

            revised.PeriodStartUtc = revised.PeriodStartUtc.AddHours(1);
            (await ledger.InspectPriorDispatchAsync(revised)).Comparison.ShouldBe("DifferentWindow");
            (await ledger.InspectPriorDispatchAsync(Submission(2, 21))).ShouldBeNull();
            await db.Stores.Where(x => x.Id == 10).ExecuteUpdateAsync(s => s.SetProperty(x => x.BrandId, 2));
            var transferred = await ledger.InspectPriorDispatchAsync(Submission(2, 11));
            transferred.Reason.ShouldBe("PriorStoreDispatch");
            transferred.PriorSubmissionId.ShouldBeNull();
            transferred.PriorSha256.ShouldBeNull();
            transferred.PriorRows.ShouldBeNull();
            (await db.PosSalesSubmissions.CountAsync()).ShouldBe(1);
        }

        [Test]
        public async Task ChangedTradingBoundaryAndRecreatedMappingCannotResendOverlappingHours()
        {
            await using var db = new FourthPipelineContext(_options);
            var ledger = new PosSalesSubmissionLedger(db);
            var first = Submission();
            (await ledger.TryClaimAsync(first, Clock)).Acquired.ShouldBeTrue();
            first.Id.ShouldBeGreaterThan(0);

            var revised = Submission(store: 12, square: "replacement-square-location");
            revised.FourthSiteCode = "changed-destination";
            revised.TradingDate = revised.TradingDate.AddDays(1);
            revised.PeriodStartUtc = first.PeriodEndUtc.AddHours(-1);
            revised.PeriodEndUtc = first.PeriodEndUtc.AddHours(23);
            (await ledger.TryClaimAsync(revised, Clock)).ExistingStatus.ShouldBe(PosSalesSubmissionLedger.OverlappingDispatch);

            var adjacent = Submission(store: 12, square: "replacement-square-location");
            adjacent.TradingDate = revised.TradingDate;
            adjacent.PeriodStartUtc = first.PeriodEndUtc;
            adjacent.PeriodEndUtc = first.PeriodEndUtc.AddDays(1);
            (await ledger.TryClaimAsync(adjacent, Clock)).Acquired.ShouldBeTrue();
            (await ledger.TryClaimAsync(Submission(2, 21), Clock)).Acquired.ShouldBeTrue();
            (await db.PosSalesSubmissions.CountAsync()).ShouldBe(3);
        }

        [TestCase(1)]
        [TestCase(3)]
        public async Task LaterCutoverCannotCreateAnUncoveredWindowEvenWithMissingTradingDates(int daysLater)
        {
            await using var db = new FourthPipelineContext(_options);
            var ledger = new PosSalesSubmissionLedger(db);
            var first = Submission();
            (await ledger.TryClaimAsync(first, Clock)).Acquired.ShouldBeTrue();
            var laterClock = new SquareSalesTradingClock("Europe/London", new TimeOnly(5, 0));
            var candidate = Submission(store: 12, square: "replacement-location");
            candidate.TradingDate = first.TradingDate.AddDays(daysLater);
            (candidate.PeriodStartUtc, candidate.PeriodEndUtc) = laterClock.Window(candidate.TradingDate);
            var blocked = await ledger.TryClaimAsync(candidate, laterClock);
            blocked.Acquired.ShouldBeFalse();
            blocked.ExistingStatus.ShouldBe(PosSalesSubmissionLedger.TradingWindowChanged);
            blocked.Evidence.PriorSubmissionId.ShouldBe(first.Id);
            (await db.PosSalesSubmissions.CountAsync()).ShouldBe(1);

            (candidate.PeriodStartUtc, candidate.PeriodEndUtc) = Clock.Window(candidate.TradingDate);
            (await ledger.TryClaimAsync(candidate, Clock)).Acquired.ShouldBeTrue();
        }

        [TestCase(3, 28, 23)]
        [TestCase(10, 24, 25)]
        public async Task LondonDstDoesNotTripTheDispatchWindowChangeHold(int month, int day, int hours)
        {
            await using var db = new FourthPipelineContext(_options);
            var ledger = new PosSalesSubmissionLedger(db);
            var date = new DateOnly(2026, month, day);
            foreach (var offset in new[] { -1, 0, 1 })
            {
                var candidate = Submission();
                candidate.TradingDate = date.AddDays(offset);
                (candidate.PeriodStartUtc, candidate.PeriodEndUtc) = Clock.Window(candidate.TradingDate);
                if (offset == 0)
                    (candidate.PeriodEndUtc - candidate.PeriodStartUtc).TotalHours.ShouldBe(hours);
                (await ledger.TryClaimAsync(candidate, Clock)).Acquired.ShouldBeTrue();
            }
            (await db.PosSalesSubmissions.CountAsync()).ShouldBe(3);
        }

        [Test]
        public async Task EarlierCandidateCannotUseDifferentClockFromAlreadyRecordedLaterDate()
        {
            await using var db = new FourthPipelineContext(_options);
            var ledger = new PosSalesSubmissionLedger(db);
            var later = Submission();
            (await ledger.TryClaimAsync(later, Clock)).Acquired.ShouldBeTrue();
            var earlier = Submission();
            earlier.TradingDate = later.TradingDate.AddDays(-2);
            var changedClock = new SquareSalesTradingClock("Europe/London", new TimeOnly(3, 0));
            (earlier.PeriodStartUtc, earlier.PeriodEndUtc) = changedClock.Window(earlier.TradingDate);
            (await ledger.TryClaimAsync(earlier, changedClock)).ExistingStatus.ShouldBe(PosSalesSubmissionLedger.TradingWindowChanged);
            await Should.ThrowAsync<ArgumentException>(() => ledger.TryClaimAsync(earlier, Clock));
            (await db.PosSalesSubmissions.CountAsync()).ShouldBe(1);
        }

        [Test]
        [Explicit("Creates a disposable LocalDB database; no Fourth requests.")]
        public async Task SimultaneousDifferentTradingDatesCannotClaimOverlappingUtcWindows()
        {
            var options = new DbContextOptionsBuilder<FourthPipelineContext>()
                .UseSqlServer($@"Server=(localdb)\MSSQLLocalDB;Database=FourthPosOverlapTest_{Guid.NewGuid():N};Integrated Security=true;Connect Timeout=10")
                .Options;
            await using var seed = new FourthPipelineContext(options);
            try
            {
                await seed.Database.EnsureCreatedAsync();
                var brand = new Brand { Name = "Test brand" };
                var store = new Store { Brand = brand };
                var firstMapping = new StoreIntegration { Store = store };
                var secondMapping = new StoreIntegration { Store = store };
                seed.StoreIntegrations.AddRange(firstMapping, secondMapping);
                await seed.SaveChangesAsync();

                var first = Submission(brand.Id, firstMapping.Id);
                var second = Submission(brand.Id, secondMapping.Id, "new-location");
                second.TradingDate = first.TradingDate.AddDays(1);
                second.PeriodStartUtc = first.PeriodEndUtc.AddHours(-1);
                second.PeriodEndUtc = first.PeriodEndUtc.AddHours(23);
                async Task<PosSalesClaim> Claim(PosSalesSubmission candidate, SquareSalesTradingClock clock)
                {
                    await using var db = new FourthPipelineContext(options);
                    return await new PosSalesSubmissionLedger(db).TryClaimAsync(candidate, clock);
                }

                var results = await Task.WhenAll(Claim(first, Clock),
                    Claim(second, new SquareSalesTradingClock("Europe/London", new TimeOnly(3, 0))));
                Array.FindAll(results, x => x.Acquired).Length.ShouldBe(1);
                Array.Find(results, x => !x.Acquired).ExistingStatus.ShouldBe(PosSalesSubmissionLedger.OverlappingDispatch);
                (await seed.PosSalesSubmissions.CountAsync()).ShouldBe(1);
            }
            finally { await seed.Database.EnsureDeletedAsync(); }
        }

        [Test]
        public async Task PriorUploadedWindowIsHeldButOtherTenantIsNot()
        {
            await using var db = new FourthPipelineContext(_options);
            var candidate = Submission();
            db.PipelineRunRecords.Add(new PipelineRunRecord
            {
                BrandId = 1, StoreIntegrationId = 11, DataType = "SalesCsv", Status = "Uploaded",
                PeriodStartUtc = candidate.PeriodStartUtc.AddHours(-1), PeriodEndUtc = candidate.PeriodEndUtc.AddHours(-1)
            });
            await db.SaveChangesAsync();
            var ledger = new PosSalesSubmissionLedger(db);
            (await ledger.TryClaimAsync(candidate, Clock)).ExistingStatus.ShouldBe("HistoricalDispatch");
            (await ledger.TryClaimAsync(Submission(2, 21), Clock)).Acquired.ShouldBeTrue();
            await Should.ThrowAsync<InvalidOperationException>(() => ledger.TryClaimAsync(Submission(2, 11), Clock));
        }

        [Test]
        public async Task NightlyClaimArchivesOnceBeforeSendAndRollsBackIfTheArchiveFails()
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(
                "CheckCode,ReceiptCode,TransactionId,Time,TransactionTypeCode,SalesItemDesc,SalesItemPLU,Qty,ListPrice,PricePaid,Tax,Deduction,TenderAmount,TenderTypeCode,MajorGroupDesc,FamilyGroupDesc,SiteLocationCode,TradingDate,Currency\r\n" +
                "A,A,1,12:00:00,TENDER,£2.50,,,0,0,0,0,2.50,CASH,,,004,2026-11-17,GBP\r\n");
            PosSalesSubmission Candidate()
            {
                var r = Submission();
                r.PayloadBytes = bytes.Length;
                r.PayloadSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                return r;
            }
            await using (var db = new FourthPipelineContext(_options))
            {
                var ledger = new PosSalesSubmissionLedger(db);
                Should.Throw<ArgumentException>(() => { _ = ledger.TryClaimWithPayloadAsync(Submission(), Clock, bytes); });
                await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER abort_archive BEFORE INSERT ON PipelineRunRecords BEGIN SELECT RAISE(ABORT, 'fixture'); END;");
                await Should.ThrowAsync<DbUpdateException>(() => ledger.TryClaimWithPayloadAsync(Candidate(),Clock,bytes));
            }
            await using var clean = new FourthPipelineContext(_options);
            (await clean.PosSalesSubmissions.CountAsync()).ShouldBe(0);
            await clean.Database.ExecuteSqlRawAsync("DROP TRIGGER abort_archive;");
            (await clean.PosSalesSubmissionTotals.CountAsync()).ShouldBe(0);
            await clean.Database.ExecuteSqlRawAsync("CREATE TRIGGER abort_totals BEFORE INSERT ON PosSalesSubmissionTotals BEGIN SELECT RAISE(ABORT, 'fixture'); END;");
            await Should.ThrowAsync<DbUpdateException>(() => new PosSalesSubmissionLedger(clean).TryClaimWithPayloadAsync(Candidate(),Clock,bytes));
            await clean.SaveChangesAsync();
            (await clean.PosSalesSubmissions.CountAsync()).ShouldBe(0);
            (await clean.PipelineRunRecords.CountAsync()).ShouldBe(0);
            await clean.Database.ExecuteSqlRawAsync("DROP TRIGGER abort_totals;");
            var retry = new PosSalesSubmissionLedger(clean);
            (await retry.TryClaimWithPayloadAsync(Candidate(), Clock, bytes)).Acquired.ShouldBeTrue();
            (await retry.TryClaimWithPayloadAsync(Candidate(), Clock, bytes)).Acquired.ShouldBeFalse();
            var archive = await clean.PipelineRunRecords.SingleAsync();
            archive.DataType.ShouldBe(PosSalesSubmissionLedger.ArchiveKind);
            archive.Payload.ShouldBe(System.Text.Encoding.UTF8.GetString(bytes));
            archive.StoreId.ShouldBe(10);
            var totals = await clean.PosSalesSubmissionTotals.AsNoTracking().SingleAsync();
            totals.Collected.ShouldBe(2.50m);
            totals.SubmissionId.ShouldBe((await clean.PosSalesSubmissions.SingleAsync()).Id);
            (await clean.PosSalesSubmissions.SingleAsync()).Status.ShouldBe(PosSalesSubmissionLedger.DispatchClaimed);
        }

        private static PosSalesSubmission Submission(int brand = 1, int store = 11, string square = "sq-loc")
        {
            var start = new DateTime(2026, 11, 17, 4, 0, 0, DateTimeKind.Utc);
            return new PosSalesSubmission
            {
                BrandId = brand, StoreIntegrationId = store, SquareLocationId = square, FourthSiteCode = "004",
                TradingDate = DateOnly.FromDateTime(start), PeriodStartUtc = start, PeriodEndUtc = start.AddDays(1),
                PayloadSha256 = new string('A', 64), FileName = "test.csv", PayloadBytes = 10, RowCount = 1,
                GatewayOrigin = "https://fourth.example"
            };
        }

        [Test]
        public async Task ReviewIsAppendOnlyAndNeverUnlocksDispatch()
        {
            await using var db = new FourthPipelineContext(_options);
            var ledger = new PosSalesSubmissionLedger(db);
            var submission = Submission();
            (await ledger.TryClaimAsync(submission, Clock)).Acquired.ShouldBeTrue();
            await Should.ThrowAsync<InvalidOperationException>(() => ledger.AppendReviewAsync(submission.Id, 0,
                PosSalesReviewDecision.ImportConfirmed, "admin", "case-1", "Import evidence"));
            await ledger.RecordOutcomeAsync(submission, new PosUploadResult(PosUploadOutcome.Unknown, null));
            await Should.ThrowAsync<ArgumentException>(() => ledger.AppendReviewAsync(submission.Id, 0,
                PosSalesReviewDecision.ImportConfirmed, "admin", "", "missing reference"));
            var first = await ledger.AppendReviewAsync(submission.Id, 0, PosSalesReviewDecision.NotImportedConfirmed,
                "operator-1", "case-1", "Fourth could not find the import.");
            first.Revision.ShouldBe(1);
            first.ActorId.ShouldBe("operator-1");
            await Should.ThrowAsync<InvalidOperationException>(() => ledger.AppendReviewAsync(submission.Id, 0,
                PosSalesReviewDecision.ImportConfirmed, "operator-2", "case-2", "stale view"));
            var second = await ledger.AppendReviewAsync(submission.Id, 1, PosSalesReviewDecision.CorrectionRequired,
                "operator-2", "case-2", "Fourth requests a corrected dataset.");
            second.Revision.ShouldBe(2);
            await using var reopened = new FourthPipelineContext(_options);
            (await reopened.PosSalesReviews.CountAsync()).ShouldBe(2);
            (await reopened.PosSalesReviews.SingleAsync(x => x.Revision == 1)).Decision.ShouldBe(PosSalesReviewDecision.NotImportedConfirmed);
            (await new PosSalesSubmissionLedger(reopened).TryClaimAsync(Submission(), Clock)).ExistingStatus.ShouldBe("UnknownOutcome");
        }

        [Test]
        public async Task PortalReadIsTenantScopedAndOnlyOperatorCanAppend()
        {
            await using var db = new FourthPipelineContext(_options);
            db.ClientAccesses.Add(new ClientAccess { BrandId = 1, UserId = "client", Email = "client@example.invalid" });
            await db.SaveChangesAsync();
            var ledger = new PosSalesSubmissionLedger(db);
            var first = Submission();
            var second = Submission(2, 21);
            (await ledger.TryClaimAsync(first, Clock)).Acquired.ShouldBeTrue();
            (await ledger.TryClaimAsync(second, Clock)).Acquired.ShouldBeTrue();
            await ledger.RecordOutcomeAsync(first, new PosUploadResult(PosUploadOutcome.FileReceived, 200));
            var controller = new PosSalesSubmissionsController(db, new ClientAccessService(db));
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "client") }, "test"))
            }};
            var index = (await controller.Index(CancellationToken.None)).ShouldBeOfType<ViewResult>();
            ((IReadOnlyList<PosSalesListItem>)index.Model).Count.ShouldBe(1);
            (await controller.Details(second.Id, CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
            (await controller.Review(first.Id, 0, PosSalesReviewDecision.ImportConfirmed, "case", "evidence", CancellationToken.None))
                .ShouldBeOfType<ForbidResult>();

            controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Name, "ops-user"), new Claim(ClaimTypes.Role, "Administrator")
            }, "test"));
            (await controller.Review(first.Id, 0, PosSalesReviewDecision.ImportConfirmed, "case", "evidence", CancellationToken.None))
                .ShouldBeOfType<RedirectToActionResult>();
            (await db.PosSalesReviews.SingleAsync()).ActorId.ShouldBe("ops-user");
        }
    }
}
