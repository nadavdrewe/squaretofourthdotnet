using System;
using System.Linq;
using domain.pipeline.fourth.com.Services.Square;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Shouldly;
using squareservice.pipeline.fourth.com;

namespace tests.domain.pipelines.fourth.com.FourthSales;

public class SalesScheduleSafetyTests
{
    [Test]
    public void NoSalesOverrideMeansFourThirtyLondon()
    {
        var schedule = SquareWorkerSchedules.FromConfiguration(new ConfigurationBuilder().Build()).Single();
        schedule.CronExpression.ShouldBe("0 30 4 * * ?");
        schedule.TimeZone.Id.ShouldBe("Europe/London");
        schedule.RunOnStartup.ShouldBeFalse();
    }

    [TestCase(1, 1, "04:00")]
    [TestCase(3, 28, "04:00")]
    [TestCase(10, 31, "04:00")]
    [TestCase(7, 10, "05:00")]
    public void AnEarlyRunMustNotProcessTheDayBeforeYesterday(int month, int day, string cutoff)
    {
        var yesterday = new DateOnly(2027, month, day).AddDays(-1);
        var clock = SquareSalesTradingClock.ForSales("Europe/London", cutoff, "04:00");
        var boundary = new DateTimeOffset(clock.Window(yesterday).EndUtc);
        SquareWorkerSchedules.UnclosedPreviousDay(clock, boundary.AddTicks(-1)).ShouldBe(yesterday);
        SquareWorkerSchedules.UnclosedPreviousDay(clock, boundary).ShouldBeNull();
        SquareWorkerSchedules.UnclosedPreviousDay(clock, boundary.AddMinutes(30)).ShouldBeNull();
    }
}
