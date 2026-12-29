using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Quartz;
using squareservice.pipeline.fourth.com.Services;

namespace squareservice.pipeline.fourth.com.Job
{
    [DisallowConcurrentExecution]
    public sealed class RenewSquareOAuthConnectionsJob(
        FourthPipelineContext db, IConfiguration configuration, ILogger<RenewSquareOAuthConnectionsJob> logger,
        IPipelineAlertService alerts) : IJob
    {
        public async Task Execute(IJobExecutionContext context)
        {
            var settings = configuration.GetSection("SquareOAuthRenewal");
            if (!settings.GetValue<bool>("Enabled"))
                return;

            var overdueBrands = new List<int>();
            var environment = settings.GetValue<string>("Environment");
            var brands = settings.GetSection("BrandIds").Get<int[]>() ?? Array.Empty<int>();
            if (environment is not (SquareOAuthEnvironment.Production or SquareOAuthEnvironment.Sandbox) ||
                brands.Length == 0 || Array.Exists(brands, id => id <= 0))
            {
                logger.LogError("Square OAuth renewal is enabled but has no valid explicit environment and brand allowlist. No credentials were checked.");
                return;
            }
            await SquareOAuthRenewalSweep.RunAsync(db, brands,
                environment,
                (brandId, outcome) =>
                {
                    if (outcome == SquareOAuthRenewalOutcome.Overdue)
                    {
                        overdueBrands.Add(brandId);
                        logger.LogError("Scheduled Square OAuth renewal overdue for brand {BrandId} in {Environment}. Check the seller connection.",
                            brandId, environment);
                    }
                    else if (outcome == SquareOAuthRenewalOutcome.Failed || outcome == SquareOAuthRenewalOutcome.NotEligible)
                        logger.LogWarning("Scheduled Square OAuth renewal for brand {BrandId}: {Outcome}. Check the seller connection.",
                            brandId, outcome);
                    else
                        logger.LogInformation("Scheduled Square OAuth renewal for brand {BrandId}: {Outcome}.", brandId, outcome);
                }, context.CancellationToken);
            if (settings.GetValue<bool>("AlertOnOverdue"))
            {
                foreach (var brandId in overdueBrands)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    await alerts.NotifySafelyAsync(new PipelineFailureAlert
                    {
                        Scope = "Square OAuth renewal " + environment,
                        BrandName = "Brand " + brandId.ToString(CultureInfo.InvariantCulture),
                        DataType = "Square OAuth",
                        Status = "Overdue"
                    }, logger);
                }
            }
        }
    }
}
