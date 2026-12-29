using System.Collections.Generic;
using System;
using domain.pipeline.fourth.com.Services.Square;
using ILArmyLogistics.Worker;
using Microsoft.Extensions.Configuration;
using squareservice.pipeline.fourth.com.Job;

namespace squareservice.pipeline.fourth.com;

public static class SquareWorkerSchedules
{
    // LastClosedWindow alone falls back to the day before yesterday if the
    // worker fires too early. A nightly upload must not silently lag a day.
    public static DateOnly? UnclosedPreviousDay(SquareSalesTradingClock clock, DateTimeOffset now)
    {
        var yesterday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, clock.Zone).DateTime).AddDays(-1);
        return now.UtcDateTime < clock.Window(yesterday).EndUtc ? yesterday : null;
    }

    public static IEnumerable<Schedule> FromConfiguration(IConfiguration config)
    {
        if (config.GetValue("SquareToFourthSales:ScheduleEnabled", true))
            yield return Schedule.ForUkNightlyPipeline(typeof(PushNightlyDataToSquareUSTimeZoneJob),
                config.GetValue("SquareToFourthSales:CronExpression", "0 30 4 * * ?"),
                config.GetValue<bool>("SquareToFourthSales:RunOnStartup"));

        if (config.GetValue<bool>("SquareOAuthRenewal:Enabled"))
            yield return new Schedule(typeof(RenewSquareOAuthConnectionsJob), "0 17 0/6 * * ?",
                config.GetValue<bool>("SquareOAuthRenewal:RunOnStartup"));
    }
}
