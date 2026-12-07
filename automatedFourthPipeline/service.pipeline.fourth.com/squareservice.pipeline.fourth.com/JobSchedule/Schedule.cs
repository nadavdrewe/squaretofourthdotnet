using System;
using Quartz;

namespace ILArmyLogistics.Worker
{
    public class Schedule
    {
        /// <summary>
        /// Used to schedule a IJob
        /// </summary>
        /// <param name="jobType"></param>
        /// <param name="cronExpression"></param>
        public Schedule(Type jobType, string cronExpression, bool runOnStartup = false, TimeZoneInfo timeZone = null)
        {
            JobType = jobType;
            CronExpression = cronExpression;
            RunOnStartup = runOnStartup;
            TimeZone = timeZone ?? TimeZoneInfo.Utc;
        }

        public Type JobType { get; }
        public string CronExpression { get; }
        public bool RunOnStartup { get; }
        public TimeZoneInfo TimeZone { get; }

        public static Schedule ForUkNightlyPipeline(Type jobType, string cronExpression, bool runOnStartup) =>
            new Schedule(jobType, cronExpression, runOnStartup, TimeZoneInfo.FindSystemTimeZoneById("Europe/London"));

        public ITrigger CreateTrigger() =>
            TriggerBuilder.Create()
                .WithIdentity($"{JobType.FullName}.trigger")
                .WithCronSchedule(CronExpression, cron => cron.InTimeZone(TimeZone).WithMisfireHandlingInstructionFireAndProceed())
                .WithDescription(CronExpression)
                .Build();
    }
}
