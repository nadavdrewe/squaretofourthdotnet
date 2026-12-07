using System.Collections.Generic;
using ILArmyLogistics.Worker;
using Microsoft.Extensions.Configuration;
using squareservice.pipeline.fourth.com.Job;

namespace squareservice.pipeline.fourth.com;

public static class SquareWorkerSchedules
{
    public static IEnumerable<Schedule> FromConfiguration(IConfiguration config)
    {
        if (config.GetValue("SquareToFourthSales:ScheduleEnabled", true))
            yield return Schedule.ForUkNightlyPipeline(typeof(PushNightlyDataToSquareUSTimeZoneJob),
                config.GetValue("SquareToFourthSales:CronExpression", "0 0 11 * * ?"),
                config.GetValue<bool>("SquareToFourthSales:RunOnStartup"));

        if (config.GetValue<bool>("SquareOAuthRenewal:Enabled"))
            yield return new Schedule(typeof(RenewSquareOAuthConnectionsJob), "0 17 0/6 * * ?",
                config.GetValue<bool>("SquareOAuthRenewal:RunOnStartup"));
    }
}
