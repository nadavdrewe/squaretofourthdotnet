using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using squareservice.pipeline.fourth.com;
using domain.pipeline.fourth.com.Services.Square;
using ILArmyLogistics.Worker;
using NUnit.Framework;
using Quartz;
using Shouldly;
using squareservice.pipeline.fourth.com.Job;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    [TestFixture]
    public class UkNightlyScheduleTests
    {
        [Test]
        public void RenewalOnlyWorkerCannotRunSalesEvenWhenSalesStartupWasPreviouslyEnabled()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string>
            {
                ["SquareToFourthSales:ScheduleEnabled"] = "false",
                ["SquareToFourthSales:RunOnStartup"] = "true",
                ["SquareOAuthRenewal:Enabled"] = "true",
                ["SquareOAuthRenewal:RunOnStartup"] = "true"
            }).Build();
            var only = SquareWorkerSchedules.FromConfiguration(config).Single();
            only.JobType.ShouldBe(typeof(RenewSquareOAuthConnectionsJob));
            only.RunOnStartup.ShouldBeTrue();
            ((ICronTrigger)only.CreateTrigger()).TimeZone.ShouldBe(TimeZoneInfo.Utc);
        }

        [Test]
        public void DefaultWorkerRetainsOnlyNightlySalesWithoutStartupExecution()
        {
            var only = SquareWorkerSchedules.FromConfiguration(new ConfigurationBuilder().Build()).Single();
            only.JobType.ShouldBe(typeof(PushNightlyDataToSquareUSTimeZoneJob));
            only.RunOnStartup.ShouldBeFalse();
        }

        [TestCase(3, 28, 11, 10, 23)]
        [TestCase(10, 24, 10, 11, 25)]
        public void NightlyCronKeepsElevenLondonTimeAndSelectsTheClosedDstDay(
            int month, int day, int beforeUtcHour, int afterUtcHour, int windowHours)
        {
            var initial = new DateTimeOffset(2026, month, day, 0, 0, 0, TimeSpan.Zero);
            var trigger = (ICronTrigger)Schedule.ForUkNightlyPipeline(
                typeof(PushNightlyDataToSquareUSTimeZoneJob), "0 0 11 * * ?", false)
                .CreateTrigger().GetTriggerBuilder().StartAt(initial).Build();
            var previous = trigger.GetFireTimeAfter(initial);
            previous.ShouldBe(initial.AddHours(beforeUtcHour));
            var next = trigger.GetFireTimeAfter(previous);
            next.ShouldBe(initial.AddDays(1).AddHours(afterUtcHour));
            trigger.TimeZone.Id.ShouldBe("Europe/London");
            trigger.MisfireInstruction.ShouldBe(MisfireInstruction.CronTrigger.FireOnceNow);

            var clock = SquareSalesTradingClock.ForSales("Europe/London", null, null);
            var previousWindow = clock.LastClosedWindow(previous.Value);
            var nextWindow = clock.LastClosedWindow(next.Value);
            nextWindow.StartUtc.ShouldBe(previousWindow.EndUtc);
            (nextWindow.EndUtc - nextWindow.StartUtc).TotalHours.ShouldBe(windowHours);
            clock.TradingDate(nextWindow.StartUtc).ShouldBe(new DateOnly(2026, month, day));
        }

        [Test]
        public void StoreCutoverWinsAndAnInvalidOverrideDoesNotSilentlyUseTheDefault()
        {
            var asOf = new DateTimeOffset(2026, 6, 11, 3, 15, 0, TimeSpan.Zero);
            var store = SquareSalesTradingClock.ForSales("Europe/London", "05:00", "04:00");
            var standard = SquareSalesTradingClock.ForSales("Europe/London", null, "04:00");
            store.LastClosedWindow(asOf).ShouldBe(store.Window(new DateOnly(2026, 6, 9)));
            standard.LastClosedWindow(asOf).ShouldBe(standard.Window(new DateOnly(2026, 6, 10)));
            Should.Throw<InvalidOperationException>(() => SquareSalesTradingClock.ForSales("Europe/London", "24:00", "04:00"));
            Should.Throw<InvalidOperationException>(() => SquareSalesTradingClock.ForSales("Europe/London", "", "04:00"));
        }
    }
}
