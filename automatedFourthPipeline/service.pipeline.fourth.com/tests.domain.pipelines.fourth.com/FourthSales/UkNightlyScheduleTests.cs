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

        // Use the actual production precedence: a legacy release base plus a pilot override.
        // This test can also run against the hash-verified, installed worker binaries.
        private static ICronTrigger MorningTrigger(DateTimeOffset initial)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string>
            {
                ["SquareToFourthSales:CronExpression"] = "0 0 11 * * ?"
            }).AddInMemoryCollection(new Dictionary<string,string>
            {
                ["SquareToFourthSales:CronExpression"] = "0 30 4 * * ?",
                ["SquareToFourthSales:ScheduleEnabled"] = "true",
                ["SquareToFourthSales:RunOnStartup"] = "false",
                ["SquareOAuthRenewal:Enabled"] = "true",
                ["SquareOAuthRenewal:RunOnStartup"] = "true"
            }).Build();
            var schedules = SquareWorkerSchedules.FromConfiguration(config).ToList();
            schedules.Count.ShouldBe(2);
            var sales = schedules.Single(s => s.JobType == typeof(PushNightlyDataToSquareUSTimeZoneJob));
            sales.RunOnStartup.ShouldBeFalse();
            var renewal = schedules.Single(s => s.JobType == typeof(RenewSquareOAuthConnectionsJob));
            renewal.CronExpression.ShouldBe("0 17 0/6 * * ?");
            return (ICronTrigger)sales.CreateTrigger().GetTriggerBuilder().StartAt(initial).Build();
        }

        [Test]
        public void CamdenScheduleChangeAfterTheOldRunDoesNotRepeatOrSkipATradingDay()
        {
            var restarted = new DateTimeOffset(2026,12,13,21,36,53,TimeSpan.Zero);
            var trigger = MorningTrigger(restarted);
            var next = trigger.GetFireTimeAfter(restarted).Value;
            next.ShouldBe(new DateTimeOffset(2026,12,14,4,30,0,TimeSpan.Zero));
            trigger.GetFireTimeAfter(next).ShouldBe(next.AddDays(1));
            var clock = SquareSalesTradingClock.ForSales("Europe/London", "04:00", null);
            var previousEnd = clock.LastClosedWindow(new DateTimeOffset(2026,12,13,11,0,0,TimeSpan.Zero)).EndUtc;
            clock.LastClosedWindow(next).StartUtc.ShouldBe(previousEnd);
            clock.TradingDate(clock.LastClosedWindow(next).StartUtc).ShouldBe(new DateOnly(2026,12,13));
        }

        [TestCase(3, 28, 4, 3, 23)]
        [TestCase(10, 24, 3, 4, 25)]
        public void NightlyCronKeepsFourThirtyLondonTimeAndSelectsTheClosedDstDay(
            int month, int day, int beforeUtcHour, int afterUtcHour, int windowHours)
        {
            var initial = new DateTimeOffset(2026, month, day, 0, 0, 0, TimeSpan.Zero);
            var trigger = MorningTrigger(initial);
            var previous = trigger.GetFireTimeAfter(initial);
            previous.ShouldBe(initial.AddHours(beforeUtcHour).AddMinutes(30));
            var next = trigger.GetFireTimeAfter(previous);
            next.ShouldBe(initial.AddDays(1).AddHours(afterUtcHour).AddMinutes(30));
            trigger.TimeZone.Id.ShouldBe("Europe/London");
            trigger.MisfireInstruction.ShouldBe(MisfireInstruction.CronTrigger.FireOnceNow);

            var clock = SquareSalesTradingClock.ForSales("Europe/London", null, null);
            var previousWindow = clock.LastClosedWindow(previous.Value);
            var nextWindow = clock.LastClosedWindow(next.Value);
            nextWindow.StartUtc.ShouldBe(previousWindow.EndUtc);
            (next.Value.UtcDateTime - nextWindow.EndUtc).ShouldBe(TimeSpan.FromMinutes(30));
            (nextWindow.EndUtc - nextWindow.StartUtc).TotalHours.ShouldBe(windowHours);
            clock.TradingDate(nextWindow.StartUtc).ShouldBe(new DateOnly(2026, month, day));
        }

        [Test]
        public void EveryCamdenTradingDayIn2027HasExactlyOneMorningSlot()
        {
            var last = new DateTimeOffset(2027, 1, 1, 5, 0, 0, TimeSpan.Zero);
            var trigger = MorningTrigger(last);
            var clock = SquareSalesTradingClock.ForSales("Europe/London", "04:00", null);
            for (var day = new DateOnly(2027, 1, 1); day.Year == 2027; day = day.AddDays(1))
            {
                var fire = trigger.GetFireTimeAfter(last).Value;
                var window = clock.Window(day);
                fire.UtcDateTime.ShouldBe(window.EndUtc.AddMinutes(30));
                clock.LastClosedWindow(fire).ShouldBe(window);
                last = fire;
            }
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
