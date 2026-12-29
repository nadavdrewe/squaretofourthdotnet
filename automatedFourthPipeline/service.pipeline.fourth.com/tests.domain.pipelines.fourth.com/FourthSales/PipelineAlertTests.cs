using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Services.Fourth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Shouldly;
using squareservice.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class PipelineAlertTests
    {
        [Test]
        public void LaunchUsesLondonTimeAndSeparateDurableReceiptsForEachStoreAndStage()
        {
            var launch = new StoreLaunch(5,4,"one",new DateOnly(2027,3,30));
            var now = new DateTimeOffset(2027,3,30,7,0,0,TimeSpan.Zero);
            launch.Due(now.AddSeconds(-1)).ShouldBeFalse();
            launch.Due(now).ShouldBeTrue();
            (launch with {Date=new DateOnly(2027,1,26)}).Due(now.AddDays(-63)).ShouldBeFalse();
            var scratch = Directory.CreateTempSubdirectory("launch-test-");
            try
            {
                var path=Path.Combine(scratch.FullName,"alerts");
                var box=new PipelineAlertOutbox(path);
                var first=PendingPipelineAlert.New(launch.Notice("brand","shop",null),now);
                box.Save(first);
                box.Save(first.AfterFailure(now));
                box=new PipelineAlertOutbox(path);
                box.Save(first);
                box.ReadDue(now,()=>Assert.Fail()).Count.ShouldBe(0);
                box.Complete(first,true);
                box=new PipelineAlertOutbox(path);
                box.Save(first);
                box.Save(PendingPipelineAlert.New(launch.Notice("brand","shop",launch.Date),now));
                box.Save(PendingPipelineAlert.New((launch with { Integration=9 }).Notice("brand","second",null),now));
                box.ReadDue(now,()=>Assert.Fail()).Count.ShouldBe(2);
            }
            finally { scratch.Delete(true); }
        }

        [Test]
        public async Task SalesDoesNotWaitForBrokenSmtpAndTheNextAlertStillSends()
        {
            var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var failFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondSent = new TaskCompletionSource<(string To, string Body)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            using var service = Build(async (message, ct) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    firstEntered.TrySetResult();
                    await failFirst.Task.WaitAsync(ct);
                    throw new SmtpException("simulated mail server failure");
                }
                secondSent.TrySetResult((message.To[0].Address, message.Body));
            });
            await service.StartAsync(default);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await service.NotifyFailureAsync(new() { Status = "PayloadHeld" }).WaitAsync(timeout.Token);
                await firstEntered.Task.WaitAsync(timeout.Token);
                // Queue the next store's outcome while the first SMTP operation is still stuck.
                await service.NotifyFailureAsync(new() { Status = "UnknownOutcome", CorrelationId = "run-42",
                    Summary = "Verify the Fourth receipt.", OutputFullPath = System.IO.Path.Combine("private-dir", "checked.csv"),
                    FourthStatusCode = 503 }).WaitAsync(timeout.Token);
                secondSent.Task.IsCompleted.ShouldBeFalse();
                failFirst.TrySetResult();
                var (to, body) = await secondSent.Task.WaitAsync(timeout.Token);
                to.ShouldBe("nadavdrewe@gmail.com");
                body.ShouldContain("run-42");
                body.ShouldContain("checked.csv");
                body.ShouldContain("503");
                body.ShouldNotContain("private-dir");
                calls.ShouldBe(2); // SMTP failure did not retry the first notification.
            }
            finally { await service.StopAsync(default); }
        }

        [Test]
        public async Task TimedOutMailDoesNotPreventAnotherAlert()
        {
            var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            using var service = Build(async (_, ct) =>
            {
                if (Interlocked.Increment(ref calls) == 1) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                else sent.TrySetResult();
            }, timeoutSeconds: 1);
            await service.StartAsync(default);
            try
            {
                await service.NotifyFailureAsync(new() { Status = "NoSales" });
                await service.NotifyFailureAsync(new() { Status = "AuthenticationFailed" });
                await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
                calls.ShouldBe(2);
            }
            finally { await service.StopAsync(default); }
        }

        [Test]
        public async Task AThrowingNotifierCannotTurnARecordedOutcomeIntoAFailure()
        {
            await new ThrowingAlerts().NotifySafelyAsync(new() { Status = "FileReceived" }, NullLogger.Instance);
        }

        [Test]
        public void FailedMailIsAvailableAfterRestartButNotRetriedBeforeItsDeadline()
        {
            var scratch = Directory.CreateTempSubdirectory("fourth-alert-");
            try
            {
                var path = Path.Combine(scratch.FullName, "outbox");
                var now = DateTimeOffset.UtcNow;
                var outbox = new PipelineAlertOutbox(path);
                var item = PendingPipelineAlert.New(new PipelineFailureAlert
                {
                    Status = "PayloadHeld", Scope = "Commissioning", CorrelationId = "fixture"
                }, now);
                outbox.Save(item);
                outbox.ReadDue(now, () => Assert.Fail("Malformed outbox entry")).ShouldHaveSingleItem().Id.ShouldBe(item.Id);
                outbox.Save(item.AfterFailure(now));

                var restarted = new PipelineAlertOutbox(path);
                restarted.ReadDue(now.AddMinutes(1), () => Assert.Fail("Malformed outbox entry")).ShouldBeEmpty();
                var due = restarted.ReadDue(now.AddMinutes(2), () => Assert.Fail("Malformed outbox entry")).ShouldHaveSingleItem();
                due.Id.ShouldBe(item.Id);
                due.Failures.ShouldBe(1);
                restarted.Complete(due, true);
                restarted.ReadDue(now.AddDays(1), () => Assert.Fail("Malformed outbox entry")).ShouldBeEmpty();
                File.ReadAllText(Path.Combine(path, item.Id.ToString("N") + ".sent")).ShouldContain("Accepted by SMTP");
            }
            finally
            {
                foreach (var file in Directory.EnumerateFiles(Path.Combine(scratch.FullName, "outbox"))) File.Delete(file);
                Directory.Delete(Path.Combine(scratch.FullName, "outbox"));
                scratch.Delete();
            }
        }

        [Test]
        public void SalesAlertsSeparateEmptyDaysRefundHoldsMismatchesAndBenignDuplicates()
        {
            SalesAlertPolicy.EmptySource(0, true).Status.ShouldBe("NoSales");
            SalesAlertPolicy.EmptySource(0, false).ShouldBeNull();
            SalesAlertPolicy.EmptySource(2, false).Status.ShouldBe("CompletedPaymentsWithoutSalesRows");
            SalesAlertPolicy.ZeroNet(0, true).Status.ShouldBe("ZeroNetTenders");
            SalesAlertPolicy.ZeroNet(0, false).ShouldBeNull();
            SalesAlertPolicy.ZeroNet(16.60m, true).ShouldBeNull();
            SalesAlertPolicy.Preview(false, false, false, 0, true).Status.ShouldBe("ReconciliationMismatch");
            SalesAlertPolicy.Preview(true, true, false, 10, true).Status.ShouldBe("RefundEvidenceHeld");
            SalesAlertPolicy.Preview(true, false, true, 10, true).Status.ShouldBe("DeliveryNotApproved");
            SalesAlertPolicy.AlertOnZero("bad", "bad").ShouldBeTrue();
            SalesAlertPolicy.AlertOnZero("false", "true").ShouldBeFalse();
            var prior = new PosSalesHoldEvidence(1, null, "FileReceived", "ExactPayloadReplay", "a", "a", 52, 52, false);
            SalesAlertPolicy.DispatchHold(new(false, "FileReceived", prior)).ShouldBeNull();
            SalesAlertPolicy.DispatchHold(new(false, "FileReceived", prior with { Comparison = "ChangedPayload" })).Status.ShouldBe("DispatchHeld");
            SalesAlertPolicy.DispatchHold(new(false, "UnknownOutcome")).Status.ShouldBe("DispatchHeld");
        }

        [TestCase(false, false, true, true, false, true)]
        [TestCase(false, false, true, false, true, true)]
        [TestCase(false, false, true, false, false, false)]
        [TestCase(false, false, false, true, true, false)]
        [TestCase(true, false, true, true, true, false)]
        [TestCase(false, true, true, true, true, false)]
        public void RoutineWindowAlertsStayScopedToProductionScheduledWork(bool recovery, bool overridden,
            bool production, bool verified, bool uploading, bool expected) =>
            SalesAlertPolicy.AlertOnWindow(recovery, overridden, production, verified, uploading).ShouldBe(expected);

        private static PipelineAlertService Build(Func<MailMessage, CancellationToken, Task> send, int timeoutSeconds = 15)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["PipelineAlerts:Enabled"] = "true",
                ["PipelineAlerts:ToAddress"] = "nadavdrewe@gmail.com",
                ["PipelineAlerts:FromAddress"] = "nadavdrewe@gmail.com",
                ["PipelineAlerts:Smtp:TimeoutSeconds"] = timeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }).Build();
            return new(config, NullLogger<PipelineAlertService>.Instance, new FixtureTransport(send));
        }

        private sealed class FixtureTransport(Func<MailMessage, CancellationToken, Task> send) : IPipelineAlertTransport
        {
            public Task SendAsync(MailMessage message, IConfigurationSection settings, CancellationToken ct) => send(message, ct);
        }

        private sealed class ThrowingAlerts : IPipelineAlertService
        {
            public Task NotifyFailureAsync(PipelineFailureAlert alert) => throw new SmtpException();
        }
    }
}
