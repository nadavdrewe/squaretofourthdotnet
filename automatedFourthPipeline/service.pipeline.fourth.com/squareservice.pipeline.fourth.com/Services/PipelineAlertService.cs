using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using domain.pipeline.fourth.com.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace squareservice.pipeline.fourth.com.Services
{
    public interface IPipelineAlertService
    {
        Task NotifyFailureAsync(PipelineFailureAlert alert);
    }

    public sealed class PipelineFailureAlert
    {
        public int? BrandId { get; set; }
        public string Scope { get; set; }
        public string BrandName { get; set; }
        public string StoreName { get; set; }
        public string DataType { get; set; }
        public string Status { get; set; }
        public DateTime? PeriodStartUtc { get; set; }
        public DateTime? PeriodEndUtc { get; set; }
        public DateTime? TransactionDate { get; set; }
        public string OutputFullPath { get; set; }
        public int? FourthStatusCode { get; set; }
        public string Summary { get; set; }
        public string CorrelationId { get; set; }
        public string FailureType { get; set; }
        public NightlyGapSnapshot Gap { get; set; }
        public SquareGroupSnapshot Catalogue { get; set; }
        public Guid? LaunchEventId { get; set; }
    }

    public static class PipelineAlertIsolation
    {
        public static async Task NotifySafelyAsync(this IPipelineAlertService alerts, PipelineFailureAlert alert, ILogger logger)
        {
            try { await alerts.NotifyFailureAsync(alert); }
            catch (Exception ex)
            {
                logger.LogWarning("Could not enqueue pipeline alert ({FailureType}); pipeline outcome unchanged.", ex.GetType().Name);
            }
        }
    }

    public interface IPipelineAlertTransport
    {
        Task SendAsync(MailMessage message, IConfigurationSection settings, CancellationToken ct);
    }

    public sealed class SmtpPipelineAlertTransport : IPipelineAlertTransport
    {
        internal static bool IsWindowsService => OperatingSystem.IsWindows() &&
            Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService();

        internal static string WorkerSecretDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "SquareToFourth", "WorkerSecrets");

        public async Task SendAsync(MailMessage message, IConfigurationSection settings, CancellationToken ct)
        {
            var host = settings["Smtp:Host"];
            var username = settings["Smtp:Username"];
            var useTls = settings.GetValue<bool>("Smtp:EnableSsl", true);
            var password = settings["Smtp:Password"];
            // Never use the machine's Gmail credential for a configured third-party relay.
            if (string.IsNullOrEmpty(password) && useTls && settings.GetValue<int>("Smtp:Port", 587) == 587 &&
                string.Equals(host, "smtp.gmail.com", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(username, "nadavdrewe@gmail.com", StringComparison.OrdinalIgnoreCase))
                password = ReadProtectedGmailPassword();
            if (string.IsNullOrWhiteSpace(host) || (!string.IsNullOrWhiteSpace(username) && string.IsNullOrEmpty(password)))
                throw new InvalidOperationException("SMTP configuration is incomplete.");
            using var client = new SmtpClient(host, settings.GetValue<int>("Smtp:Port", 587))
            {
                EnableSsl = useTls,
                DeliveryMethod = SmtpDeliveryMethod.Network,
                UseDefaultCredentials = settings.GetValue<bool>("Smtp:UseDefaultCredentials", false)
            };
            if (!client.EnableSsl && (client.UseDefaultCredentials || !string.IsNullOrWhiteSpace(username)))
                throw new InvalidOperationException("SMTP credentials require TLS.");
            if (!string.IsNullOrWhiteSpace(username))
            {
                client.Credentials = new NetworkCredential(username, password);
            }
            await client.SendMailAsync(message, ct);
        }

        private static string ReadProtectedGmailPassword()
        {
            if (!OperatingSystem.IsWindows() || !IsWindowsService) return null;
            var dir = WorkerSecretDirectory;
            var parent = Path.GetDirectoryName(dir);
            var path = Path.Combine(dir, "gmail-alerts.dpapi");
            if (!File.Exists(path)) return null;
            foreach (var element in new[] { parent, dir, path })
                if ((File.GetAttributes(element) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
            using var file = File.OpenRead(path);
            if (file.Length is <= 0 or > 4096) throw new InvalidDataException();
            var encrypted = new byte[(int)file.Length];
            file.ReadExactly(encrypted);
            var plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.LocalMachine);
            try
            {
                if (plain.Length != 16) throw new InvalidDataException();
                foreach (var b in plain)
                    if (!char.IsAsciiLetterOrDigit((char)b)) throw new InvalidDataException();
                return Encoding.ASCII.GetString(plain);
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
    }

    // Bounded, best-effort notification queue. The sales job never waits for SMTP.
    public sealed class PipelineAlertService(
        IConfiguration configuration, ILogger<PipelineAlertService> logger, IPipelineAlertTransport transport,
        IServiceScopeFactory scopes = null)
        : BackgroundService, IPipelineAlertService
    {
        private readonly Channel<PipelineFailureAlert> _queue = Channel.CreateBounded<PipelineFailureAlert>(
            new BoundedChannelOptions(128) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

        public Task NotifyFailureAsync(PipelineFailureAlert alert)
        {
            if (alert != null && configuration.GetValue<bool>("PipelineAlerts:Enabled") && !_queue.Writer.TryWrite(alert))
                logger.LogWarning("Pipeline email queue is full; discarded alert {Status} for run {CorrelationId}. The pipeline outcome is unchanged.",
                    alert.Status, alert.CorrelationId);
            return Task.CompletedTask;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!SmtpPipelineAlertTransport.IsWindowsService)
            {
                await foreach (var alert in _queue.Reader.ReadAllAsync(stoppingToken))
                    await SendAsync(alert, stoppingToken);
                return;
            }

            PipelineAlertOutbox outbox = null;
            var retryOutboxAt = DateTimeOffset.MinValue;
            var malformedLogAt = DateTimeOffset.MinValue;
            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    if (!bool.TryParse(configuration["PipelineAlerts:Enabled"], out var enabled) || !enabled)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                        continue;
                    }
                    try
                    {
                        if (outbox == null && DateTimeOffset.UtcNow >= retryOutboxAt)
                            outbox = new PipelineAlertOutbox(Path.Combine(SmtpPipelineAlertTransport.WorkerSecretDirectory, "AlertOutbox"));
                        while (!stoppingToken.IsCancellationRequested && _queue.Reader.TryRead(out var alert))
                        {
                            if (outbox == null && alert.LaunchEventId.HasValue)
                                logger.LogWarning("Store launch notification deferred until the outbox is available.");
                            else if (outbox == null) await SendAsync(alert, stoppingToken);
                            else
                            {
                                try { outbox.Save(PendingPipelineAlert.New(alert, DateTimeOffset.UtcNow)); }
                                catch (Exception ex)
                                {
                                    if (alert.LaunchEventId.HasValue)
                                    {
                                        logger.LogWarning("Store launch notification deferred ({FailureType}).", ex.GetType().Name);
                                        continue;
                                    }
                                    logger.LogWarning("Alert could not be stored ({FailureType}); attempting email without persistence.", ex.GetType().Name);
                                    await SendAsync(alert, stoppingToken);
                                }
                            }
                        }
                        if (outbox != null)
                        {
                            foreach (var item in outbox.ReadDue(DateTimeOffset.UtcNow, () =>
                            {
                                if (DateTimeOffset.UtcNow < malformedLogAt) return;
                                malformedLogAt = DateTimeOffset.UtcNow.AddMinutes(1);
                                logger.LogWarning("One or more pipeline alert outbox records are unreadable.");
                            }))
                            {
                                if (stoppingToken.IsCancellationRequested) break;
                                if (await SendAsync(item.Alert, stoppingToken)) outbox.Complete(item, true);
                                else if (!stoppingToken.IsCancellationRequested)
                                {
                                    if (item.Failures >= 4)
                                    {
                                        logger.LogWarning("SMTP retries exhausted for run {CorrelationId}; sales outcome unchanged.", item.Alert.CorrelationId);
                                        outbox.Complete(item, false);
                                    }
                                    else outbox.Save(item.AfterFailure(DateTimeOffset.UtcNow));
                                }
                            }
                        }
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning("Pipeline email outbox unavailable ({FailureType}); sales is unaffected.", ex.GetType().Name);
                        outbox = null;
                        retryOutboxAt = DateTimeOffset.UtcNow.AddMinutes(1);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            finally
            {
                if (outbox != null)
                    while (_queue.Reader.TryRead(out var alert))
                        try { outbox.Save(PendingPipelineAlert.New(alert, DateTimeOffset.UtcNow)); }
                        catch (Exception ex) { logger.LogWarning("Could not preserve a queued alert on shutdown ({FailureType}).", ex.GetType().Name); }
            }
        }

        private async Task<bool> SendAsync(PipelineFailureAlert alert, CancellationToken stoppingToken)
        {
            // An empty snapshot clears outbox state; never email it, even in fallback mode.
            if (alert.Gap?.Days.Length == 0) return true;
            try
            {
                var section = configuration.GetSection("PipelineAlerts");
                if (!section.GetValue<bool>("Enabled")) return false;
                using var message = new MailMessage(section["FromAddress"], section["ToAddress"])
                {
                    Subject = BuildSubject(alert),
                    Body = BuildBody(alert),
                    IsBodyHtml = false
                };
                if (alert.Catalogue is { MissingSkus: > 0 })
                {
                    try
                    {
                        using var scope = scopes?.CreateScope();
                        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        limit.CancelAfter(TimeSpan.FromSeconds(5));
                        await BlankSkuEmail.ApplyAsync(message, alert, scope?.ServiceProvider.GetRequiredService<FourthPipelineContext>(), limit.Token);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        message.Bcc.Clear();
                        logger.LogWarning("SKU recipient lookup failed ({Type}); sending to primary only.", ex.GetType().Name);
                    }
                }
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(section.GetValue("Smtp:TimeoutSeconds", 15), 1, 30)));
                await transport.SendAsync(message, section, deadline.Token);
                logger.LogInformation("Pipeline email sent for {Status}, run {CorrelationId}.", alert.Status, alert.CorrelationId);
                return true;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return false; }
            catch (Exception ex)
            {
                logger.LogWarning("Pipeline email failed for {Status}, run {CorrelationId} ({FailureType}). No sales retry was scheduled.",
                    alert.Status, alert.CorrelationId, ex.GetType().Name);
                return false;
            }
        }

        private static string BuildSubject(PipelineFailureAlert alert) =>
            $"Square to Fourth: {OneLine(alert.Status ?? alert.DataType ?? "Pipeline")} - {OneLine(alert.BrandName ?? "Unknown brand")} / {OneLine(alert.StoreName ?? "Unknown store")}";

        private static string BuildBody(PipelineFailureAlert alert)
        {
            if (alert.Catalogue != null)
                return $"{alert.BrandName} / {alert.StoreName}\n\n{alert.Summary ?? alert.Catalogue.Describe(null)}";
            if (alert.LaunchEventId.HasValue)
                return $"{alert.BrandName} / {alert.StoreName}\n\n{alert.Summary}\n\nThis notification does not change delivery settings.";
            var builder = new StringBuilder();
            builder.AppendLine("Square to Fourth pipeline alert");
            builder.AppendLine();
            builder.AppendLine($"Scope: {alert.Scope}");
            builder.AppendLine($"Brand: {alert.BrandName}");
            builder.AppendLine($"Store: {alert.StoreName}");
            builder.AppendLine($"Data type: {alert.DataType}");
            builder.AppendLine($"Status: {alert.Status}");
            builder.AppendLine($"Trading date: {alert.TransactionDate:yyyy-MM-dd}");
            builder.AppendLine($"Period start UTC: {alert.PeriodStartUtc:O}");
            builder.AppendLine($"Period end UTC: {alert.PeriodEndUtc:O}");
            builder.AppendLine($"Output file: {Path.GetFileName(alert.OutputFullPath)}");
            builder.AppendLine($"Fourth status code: {alert.FourthStatusCode}");
            builder.AppendLine($"Pipeline run reference: {alert.CorrelationId}");
            builder.AppendLine($"Summary: {alert.Summary}");
            if (!string.IsNullOrEmpty(alert.FailureType)) builder.AppendLine($"Failure type: {alert.FailureType}");
            builder.AppendLine("See Pipeline Runs and Event Logs in the portal. Do not resend if Fourth's receipt is uncertain.");
            return builder.ToString();
        }

        private static string OneLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ');
    }
}
