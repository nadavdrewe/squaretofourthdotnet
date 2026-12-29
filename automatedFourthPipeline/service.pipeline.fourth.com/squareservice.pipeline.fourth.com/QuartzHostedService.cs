using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Quartz;
using Quartz.Spi;
using ILArmyLogistics.Worker;

namespace squareservice.pipeline.fourth.com
{

    public class QuartzHostedService : BackgroundService
    {
        private readonly ISchedulerFactory _schedulerFactory;
        private readonly IJobFactory _jobFactory;
        private readonly IEnumerable<Schedule> _jobSchedules;

        public QuartzHostedService(
            ISchedulerFactory schedulerFactory,
            IJobFactory jobFactory,
            IEnumerable<Schedule> jobSchedules)
        {
            _schedulerFactory = schedulerFactory;
            _jobSchedules = jobSchedules;
            _jobFactory = jobFactory;
        }
        public IScheduler Scheduler { get; set; }


        ///// <summary>
        ///// This is where we work
        ///// </summary>
        ///// <param name="cancellationToken"></param>
        ///// <returns></returns>
        //public async Task StartAsync(CancellationToken cancellationToken)
        //{
           
        //}

        //public async Task StopAsync(CancellationToken cancellationToken)
        //{
        //    await Scheduler?.Shutdown(cancellationToken);
        //}

        private static IJobDetail CreateJob(Schedule schedule)
        {
            var jobType = schedule.JobType;
            return JobBuilder
                .Create(jobType)
                .WithIdentity(jobType.FullName)
                .WithDescription(jobType.Name)
                .Build();
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await base.StopAsync(cancellationToken);
            if (Scheduler != null)
                await Scheduler.Shutdown(waitForJobsToComplete: false, cancellationToken);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            Scheduler = await _schedulerFactory.GetScheduler(stoppingToken);
            Scheduler.JobFactory = _jobFactory;

            foreach (var jobSchedule in _jobSchedules)
            {
                var job = CreateJob(jobSchedule);
                var trigger = jobSchedule.CreateTrigger();

                var next = await Scheduler.ScheduleJob(job, trigger, stoppingToken);
                Serilog.Log.Information("Scheduled {WorkerJob} in {WorkerZone}; next UTC {NextUtc}; immediate run {Startup}.",
                    jobSchedule.JobType.Name, jobSchedule.TimeZone.Id, next.UtcDateTime.ToString("O"), jobSchedule.RunOnStartup);
            }

            await Scheduler.Start(stoppingToken);

            foreach (var jobSchedule in _jobSchedules)
            {
                if (jobSchedule.RunOnStartup)
                    await Scheduler.TriggerJob(new JobKey(jobSchedule.JobType.FullName), stoppingToken);
            }
        }
    }
}
