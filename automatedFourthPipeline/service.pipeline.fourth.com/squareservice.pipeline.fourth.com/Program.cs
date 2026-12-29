using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using com.fourth.pipeline.pos.Services.SalesApi;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using domain.pipeline.fourth.com.Services.Square.SquareToFourthTimesheetsApi;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Quartz;
using Quartz.Impl;
using Quartz.Spi;
using Serilog;
using squareservice.pipeline.fourth.com.Services;
using squareservice.pipeline.fourth.com.Job;
using squareservice.pipeline.fourth.com.JobFactory;
using ILArmyLogistics.Worker;

namespace squareservice.pipeline.fourth.com
{
    public class Program
    {
        public static async Task<int> Main(string[] args)
        {
            if (args.Any(x => x.StartsWith("--pos-totals", StringComparison.OrdinalIgnoreCase)))
                return await PosTotalsCommand.Run(args);
            if (args.Any(x => x.Equals("--compare-pos-sales-correction", StringComparison.OrdinalIgnoreCase)))
                return ComparePosSalesCorrection(args);
            if (args.Any(x => x.Equals("--preview-pos-sales", StringComparison.OrdinalIgnoreCase)))
                return await PreviewPosSalesAsync(args);
            if (args.Any(x => x.Equals("--list-pos-gateway-groups", StringComparison.OrdinalIgnoreCase)))
                return ListPosGatewayGroups(args);
            if (args.Any(x => x.Equals(PosGatewayTestRequest.Command, StringComparison.OrdinalIgnoreCase)))
                return await CheckPosGatewayTestConfigAsync(args);
            if (args.Any(x => x.Equals(FourthAttendanceSourceRequest.Command, StringComparison.OrdinalIgnoreCase)))
                return await CheckFourthAttendanceSourceAsync(args);
            if (args.Any(x => x.Equals(SquareOAuthAppPreflightRequest.Command, StringComparison.OrdinalIgnoreCase)))
                return await CheckSquareOAuthAppAsync(args);
            if (args.Any(x => x.StartsWith("--protect", StringComparison.OrdinalIgnoreCase)))
                return await ProtectSquareOAuthAsync(args);
            if (args.Any(x => x.StartsWith("--verify", StringComparison.OrdinalIgnoreCase)))
                return await VerifySquareOAuthAsync(args);
            try
            {
                WorkerOAuthKeyRing.LoadForService();
                await CreateHostBuilder(args).Build().RunAsync();
                return 0;
            }
            catch (Exception ex)
            {
                var msg = "Square sales Service died:" + ex.Message;
                Log.Fatal(msg);
                return 1;
            }
            finally
            {
                Log.CloseAndFlush();
            }
        }

        private static int ComparePosSalesCorrection(string[] args)
        {
            if (args.Length != 4 || args[0] != "--compare-pos-sales-correction" ||
                args[1].Length != 64 || args[1].Any(x => !Uri.IsHexDigit(x)))
            {
                Console.Error.WriteLine("Usage: --compare-pos-sales-correction <recorded-prior-sha256> <prior-csv> <candidate-csv>");
                return 2;
            }
            try
            {
                var report = SquarePosCorrectionEvidence.Compare(args[1], ReadBounded(args[2]), ReadBounded(args[3]));
                Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
                return report.Added + report.Missing + report.Changed == 0 ? 0 : 3;
            }
            catch (InvalidDataException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
            catch (Exception)
            {
                Console.Error.WriteLine("Could not compare the supplied POS CSVs.");
                return 1;
            }

            static byte[] ReadBounded(string path)
            {
                using var file = File.OpenRead(path);
                if (file.Length <= 0 || file.Length >= FourthPosGatewayClient.MaxCsvBytesExclusive)
                    throw new InvalidDataException("Each POS CSV must be non-empty and below the gateway size limit.");
                var bytes = new byte[(int)file.Length];
                file.ReadExactly(bytes);
                if (file.ReadByte() != -1) throw new InvalidDataException("A POS CSV changed during the read.");
                return bytes;
            }
        }

        private static async Task<int> PreviewPosSalesAsync(string[] args)
        {
            if (args.Length != 7 || args[0] != "--preview-pos-sales" ||
                !int.TryParse(args[1], out var brand) || brand <= 0 ||
                !int.TryParse(args[2], out var store) || store <= 0 ||
                args[3] is not (SquareOAuthEnvironment.Production or SquareOAuthEnvironment.Sandbox) ||
                !DateOnly.TryParseExact(args[4], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
                !TimeOnly.TryParseExact(args[5], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var cutover))
            {
                Console.Error.WriteLine("Usage: --preview-pos-sales <brand-id> <store-integration-id> <Sandbox|Production> <yyyy-MM-dd> <HH:mm-local-cutover> <new-csv-path>");
                return 2;
            }
            try
            {
                if (File.Exists(args[6])) throw new SquareWorkerProbeRejectedException("Choose a new destination file.");
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                await using var db = new FourthPipelineContext();
                var result = await SquarePosSalesPreview.BuildAsync(db, brand, store, args[3], day, cutover,
                    DateTimeOffset.UtcNow, deadline.Token);
                await using (var file = new FileStream(args[6], FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await file.WriteAsync(result.Payload, deadline.Token);
                Console.WriteLine(JsonSerializer.Serialize(new { PayloadSha256 = Convert.ToHexString(SHA256.HashData(result.Payload)),
                    BrandId = brand, StoreIntegrationId = store, Environment = args[3], result.MappingSha256,
                    TradingDate = day, CutoverLocal = cutover, result.LocationId, result.TimeZone,
                    result.StartUtc, result.EndUtc, result.Provisional, result.Evidence,
                    result.Groups, result.Rows, result.TenderIssues,
                    result.DetailIssues, result.RefundTenders, result.Holds }));
                return result.Holds.Count == 0 ? 0 : 3;
            }
            catch (SquareWorkerProbeRejectedException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
            catch (Exception)
            {
                Console.Error.WriteLine("POS sales preview failed. Check store mappings, Square read access and destination file.");
                return 1;
            }
        }

        private static int ListPosGatewayGroups(string[] args)
        {
            if (args.Length != 2 || args[0] != "--list-pos-gateway-groups")
            {
                Console.Error.WriteLine("Usage: --list-pos-gateway-groups <generated-sales-csv>");
                return 2;
            }
            try
            {
                using var input = File.OpenText(args[1]);
                var manifest = PosGatewayGroupManifest.Read(input);
                Console.WriteLine(JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
                return manifest.UnclassifiedRows == 0 && manifest.Groups.Count != 0 ? 0 : 3;
            }
            catch (Exception)
            {
                Console.Error.WriteLine("Could not read a single-store, single-day POS Gateway group report from the supplied CSV.");
                return 1;
            }
        }

        private static async Task<int> CheckPosGatewayTestConfigAsync(string[] args)
        {
            if (!PosGatewayTestRequest.TryParse(args, out var request))
            {
                Console.Error.WriteLine("Usage: --check-pos-gateway-test-config <brand-id> <store-integration-id> [preview-csv [--expected-sha256 <digest> [--reviewed-scope <mapping-sha256> <yyyy-MM-dd>]]]");
                return 2;
            }
            try
            {
                await using var db = new FourthPipelineContext();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var result = await PosGatewayTestPreflight.CheckAsync(db, request, SquareOAuthSecretStorage.FromEnvironment(), deadline.Token);
                Console.WriteLine("Scoped database Test configuration passed. No vendor calls or writes.");
                if (result.PayloadSha256 != null)
                    Console.WriteLine($"CSV preflight passed (not source reconciliation): {result.TradingDate:yyyy-MM-dd}; SHA-256 {result.PayloadSha256}; reviewed mapping and day matched: {result.ReviewedScopeMatched}.");
                return 0;
            }
            catch (SquareWorkerProbeRejectedException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
            catch (Exception)
            {
                Console.Error.WriteLine("POS Gateway Test preflight failed. Check the database, stored configuration, key ring and optional CSV.");
                return 1;
            }
        }

        private static async Task<int> CheckFourthAttendanceSourceAsync(string[] args)
        {
            if (!FourthAttendanceSourceRequest.TryParse(args, out var request))
            {
                Console.Error.WriteLine("Usage: --check-fourth-attendance-source <brand-id> <store-integration-id> <stored-revision-id>");
                return 2;
            }
            try
            {
                await using var db = new FourthPipelineContext();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var result = await FourthAttendanceSourceReader.ReadStoredRevisionAsync(db, request, deadline.Token);
                // Only a status leaves the process, including on success. Never print the normalized input.
                Console.WriteLine($"Fourth attendance source only: {result.Status}. No vendor calls or writes.");
                return result.Status == FourthAttendanceSourceStatus.ReadyForRouteValidation ? 0 : 3;
            }
            catch (Exception)
            {
                Console.Error.WriteLine("Attendance source preflight failed. Check the scoped database and migrations.");
                return 1;
            }
        }

        private static async Task<int> ProtectSquareOAuthAsync(string[] args)
        {
            if (!SquareOAuthProtectionRequest.TryParse(args, out var request))
            {
                Console.Error.WriteLine("Usage: --protect-square-oauth credential <brand-id> <credential-id> <Sandbox|Production> [--apply]");
                Console.Error.WriteLine("   or: --protect-square-oauth application <local-app-id> <Sandbox|Production> [--apply]");
                Console.Error.WriteLine("   or: --protect-square-oauth backup <brand-id> <credential-id> <Sandbox|Production> [--apply]");
                return 2;
            }
            try
            {
                var connection = Environment.GetEnvironmentVariable("ConnectionStrings__FourthSalesPipelineContext");
                if (string.IsNullOrWhiteSpace(connection))
                {
                    Console.Error.WriteLine("Supply the worker database connection through its normal environment secret.");
                    return 1;
                }
                // No host, vendor calls, or scheduled jobs are started in this operation.
                var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlServer(connection).Options;
                await using var db = new FourthPipelineContext(options);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var result = await new SquareOAuthReprotection(db, SquareOAuthSecretStorage.FromEnvironment())
                    .RunAsync(request, deadline.Token);
                Console.WriteLine($"Square secret protection: {result}.");
                return 0;
            }
            catch (Exception)
            {
                Console.Error.WriteLine("Square secret protection failed. Check the target row, environment, and configured key ring.");
                return 1;
            }
        }

        private static async Task<int> CheckSquareOAuthAppAsync(string[] args)
        {
            if (!SquareOAuthAppPreflightRequest.TryParse(args, out var request))
            {
                Console.Error.WriteLine("Usage: --check-square-oauth-app <app-row-id> <Sandbox|Production> <expected-https-callback>");
                return 2;
            }
            try
            {
                var connection = Environment.GetEnvironmentVariable("ConnectionStrings__FourthSalesPipelineContext");
                if (string.IsNullOrWhiteSpace(connection))
                    throw new SquareWorkerProbeRejectedException("Supply the normal database connection through its environment secret.");
                var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlServer(connection).Options;
                await using var db = new FourthPipelineContext(options);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await SquareOAuthAppPreflight.CheckAsync(db, request, SquareOAuthSecretStorage.FromEnvironment(), deadline.Token);
                Console.WriteLine($"OAuth app row {request.AppRowId} ({request.Environment}): callback and protected local configuration verified. No vendor calls or writes.");
                return 0;
            }
            catch (SquareWorkerProbeRejectedException ex) { Console.Error.WriteLine(ex.Message); return 1; }
            catch (Exception) { Console.Error.WriteLine("OAuth app preflight failed. Check the scoped database and schema."); return 1; }
        }

        private static async Task<int> VerifySquareOAuthAsync(string[] args)
        {
            if (!SquareWorkerProbeRequest.TryParse(args, out var request))
            {
                Console.Error.WriteLine("Usage: --verify-square-oauth <brand-id> <store-integration-id> <Sandbox|Production> [--refresh] [--sales-scopes] [--sales-read]");
                Console.Error.WriteLine("   or: --verify-square-oauth <brand-id> Production --grant-only [--refresh]");
                return 2;
            }
            try
            {
                // No host, jobs, logging sinks or Fourth integration are started in this mode.
                var connection = Environment.GetEnvironmentVariable("ConnectionStrings__FourthSalesPipelineContext");
                if (string.IsNullOrWhiteSpace(connection))
                    throw new SquareWorkerProbeRejectedException("Supply the worker database connection through its normal environment secret.");
                var options = new DbContextOptionsBuilder<FourthPipelineContext>().UseSqlServer(connection).Options;
                await using var db = new FourthPipelineContext(options);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(50));
                var outcome = await SquareWorkerOAuthProbe.VerifyAsync(db, request, deadline.Token);
                var store = request.GrantOnly ? "grant only" : $"integration {request.StoreIntegrationId}";
                Console.WriteLine($"Square OAuth verification: {outcome}; brand {request.BrandId}, {store}, {request.Environment}.");
                if (request.CheckSalesScopes) Console.WriteLine("UK POS sales permissions confirmed. No sales or hours were sent.");
                if (request.CheckSalesRead) Console.WriteLine("One completed Square order summary was read at the mapped location; no order details were saved.");
                return outcome is SquareWorkerProbeOutcome.ScopedReadPassedWithoutOwnRefresh or
                    SquareWorkerProbeOutcome.GrantVerifiedWithoutOwnRefresh ? 3 : 0;
            }
            catch (SquareWorkerProbeRejectedException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
            catch (Exception)
            {
                Console.Error.WriteLine("Square OAuth verification failed. Check the worker database, Square app binding, token, and location permissions.");
                return 1;
            }
        }

        public static IHostBuilder CreateHostBuilder(string[] args) =>
            Host.CreateDefaultBuilder(args)
                .ConfigureAppConfiguration((hostContext, config) =>
                {
                    config.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);
                })
                .ConfigureServices((hostContext, services) =>
                {
                    Log.Logger = new LoggerConfiguration()
                        .ReadFrom.Configuration(hostContext.Configuration)
                        .CreateLogger();

                    // Serilog.Debugging.SelfLog.Enable(msg =>
                    // {
                    //     Debug.Print(msg);
                    //     Debugger.Break();
                    // });

                    //DO CONFIG DI
                    //services.AddHostedService<Worker>();
                    services.AddHostedService<QuartzHostedService>();
                    services.AddTransient<PushNightlyDataToSquareUSTimeZoneJob>();
                    services.AddSingleton<IPipelineAlertTransport, SmtpPipelineAlertTransport>();
                    services.AddSingleton<PipelineAlertService>();
                    services.AddSingleton<IPipelineAlertService>(provider => provider.GetRequiredService<PipelineAlertService>());
                    services.AddHostedService(provider => provider.GetRequiredService<PipelineAlertService>());
                    services.AddHostedService<NightlyPilotMonitor>();
                    services.AddHostedService<StoreLaunchMonitor>();
                    services.AddDbContext<FourthPipelineContext>(options =>
                        options.UseSqlServer(hostContext.Configuration.GetConnectionString("FourthSalesPipelineContext")));
                    // Add Quartz services
                    services.AddSingleton<IJobFactory, SingletonJobFactory>();
                    services.AddSingleton<ISchedulerFactory, StdSchedulerFactory>();

                    // Add our job
                    services.AddSingleton<QuartzHostedService>();
                    services.AddTransient<RenewSquareOAuthConnectionsJob>();
                    foreach (var schedule in SquareWorkerSchedules.FromConfiguration(hostContext.Configuration))
                        services.AddSingleton(schedule);

                    Console.WriteLine("job queued");
                })
           .UseWindowsService()
           .UseSerilog();
        
    }
}
