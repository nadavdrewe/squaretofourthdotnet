using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace squareservice.pipeline.fourth.com.Services;

public sealed record NightlyGapSnapshot(int BrandId, int StoreIntegrationId, DateOnly[] Days)
{
    // One pending notification per store, independent of process and release directory.
    public Guid MailboxId() => new(BrandId, 0x4741, 0x5001,
        BitConverter.GetBytes((long)StoreIntegrationId));
}

public sealed record PendingPipelineAlert(Guid Id, PipelineFailureAlert Alert, int Failures, DateTimeOffset NotBeforeUtc)
{
    public static PendingPipelineAlert New(PipelineFailureAlert alert, DateTimeOffset now) =>
        new(alert.LaunchEventId ?? alert.Gap?.MailboxId() ?? alert.Catalogue?.ScopeId ?? Guid.NewGuid(), alert, 0, now);

    public PendingPipelineAlert AfterFailure(DateTimeOffset now)
    {
        var failures = Failures + 1;
        return this with { Failures = failures, NotBeforeUtc = now.AddMinutes(failures switch
        {
            1 => 2, 2 => 10, 3 => 30, _ => 120
        }) };
    }
}

// Only the notification service touches this mailbox. It contains no payloads,
// credentials or stack traces, and has no dependency on the Fourth database or client.
public sealed class PipelineAlertOutbox
{
    private const int MaxPending = 128;
    private const int MaxCatalogueBytes = 262144;
    private readonly string _directory;

    public PipelineAlertOutbox(string directory)
    {
        var parent = Path.GetDirectoryName(directory);
        if (parent == null || !Directory.Exists(parent) || IsLink(parent)) throw new IOException("Invalid alert outbox parent.");
        Directory.CreateDirectory(directory);
        if (IsLink(directory)) throw new IOException("Invalid alert outbox directory.");
        _directory = directory;
    }

    public void Save(PendingPipelineAlert item)
    {
        var target = PathFor(item.Id);
        if (item.Alert.LaunchEventId.HasValue && item.Failures == 0 &&
            (File.Exists(target) || File.Exists(Receipt(item.Id)))) return;
        if (item.Failures == 0 && item.Alert.Catalogue is { } snapshot)
        {
            var prior = LastCatalogue(item.Id);
            if (snapshot.Matches(prior))
            {
                File.Delete(target);
                return;
            }
            if (File.Exists(target) && snapshot.Matches(ReadItem(target, item.Id).Alert.Catalogue)) return;
            item.Alert.Summary = snapshot.Describe(prior);
            // Never persist an entry the reader cannot process. A larger notice can
            // still use the transport's non-persistent best-effort fallback.
            if (JsonSerializer.SerializeToUtf8Bytes(item).Length > MaxCatalogueBytes - 128)
                throw new IOException("Catalogue notice exceeds the outbox limit.");
        }
        if (item.Failures == 0 && item.Alert.Gap is { } gap)
        {
            var sent = SentDays(item.Id);
            var current = sent.Intersect(gap.Days).ToArray();
            // Forget resolved dates so a genuinely reopened gap can alert again.
            if (current.Length != sent.Length) RecordDays(item.Id, current);
            if (!gap.Days.Except(current).Any())
            {
                File.Delete(target);
                return;
            }
            if (File.Exists(target))
            {
                var pending = ReadItem(target, item.Id);
                if (pending.Alert.Gap?.Days.SequenceEqual(gap.Days) == true) return; // keep retry deadline
            }
        }
        if (!File.Exists(target) && Directory.EnumerateFiles(_directory, "*.pending").Take(MaxPending).Count() >= MaxPending)
            throw new IOException("Alert outbox capacity reached.");
        var tmp = target + ".tmp";
        if (File.Exists(tmp) && IsLink(tmp) || File.Exists(target) && IsLink(target)) throw new IOException("Invalid alert entry.");
        using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, item);
            file.Flush(flushToDisk: true);
        }
        File.Move(tmp, target, overwrite: true);
    }

    public IReadOnlyList<PendingPipelineAlert> ReadDue(DateTimeOffset now, Action malformed)
    {
        var result = new List<PendingPipelineAlert>();
        foreach (var path in Directory.EnumerateFiles(_directory, "*.pending").Take(MaxPending))
        {
            try
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)) throw new IOException();
                var item = ReadItem(path, id);
                if (item.Alert.LaunchEventId.HasValue && File.Exists(Receipt(id)) ||
                    item.Alert.Catalogue?.Matches(LastCatalogue(id)) == true)
                {
                    File.Delete(path);
                    continue;
                }
                if (item.Alert.Gap is { } gap && !gap.Days.Except(SentDays(id)).Any())
                {
                    File.Delete(path); // restarted between receipt write and pending-file removal
                    continue;
                }
                if (item.NotBeforeUtc <= now) result.Add(item);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { malformed(); }
        }
        return result.OrderBy(x => x.NotBeforeUtc).ToArray();
    }

    public void Complete(PendingPipelineAlert item, bool sent)
    {
        if (sent && item.Alert.Gap is { } gap) RecordDays(item.Id, gap.Days);
        if (sent && item.Alert.Catalogue is { } snapshot)
            WriteReceipt(PathFor(item.Id) + ".groups", snapshot);
        // A receipt for the operator's one-time commissioning probe contains no email data.
        if (sent && (item.Alert.Scope == "Commissioning" || item.Alert.LaunchEventId.HasValue))
        {
            var receipt = Receipt(item.Id);
            if (!File.Exists(receipt))
            {
                using var file = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                using var writer = new StreamWriter(file);
                writer.WriteLine("Accepted by SMTP");
            }
        }
        File.Delete(PathFor(item.Id));
    }

    private static PendingPipelineAlert ReadItem(string path, Guid id)
    {
        if (IsLink(path)) throw new IOException();
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > MaxCatalogueBytes) throw new IOException();
        var item = JsonSerializer.Deserialize<PendingPipelineAlert>(file);
        if (item?.Id != id || item.Alert == null || item.Failures is < 0 or > 4 ||
            item.Alert.Catalogue == null && file.Length > 32768 ||
            item.Alert.Gap is { } gap && (gap.MailboxId() != id || gap.Days == null) ||
            item.Alert.Catalogue is { } snapshot && (snapshot.ScopeId != id || snapshot.Groups == null)) throw new JsonException();
        return item;
    }

    private SquareGroupSnapshot LastCatalogue(Guid id)
    {
        var path = PathFor(id) + ".groups";
        if (!File.Exists(path)) return null;
        if (IsLink(path)) throw new IOException();
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > MaxCatalogueBytes) throw new IOException();
        var prior = JsonSerializer.Deserialize<SquareGroupSnapshot>(file);
        if (prior?.ScopeId != id || prior.Groups == null) throw new JsonException();
        return prior;
    }

    private DateOnly[] SentDays(Guid id)
    {
        var path = PathFor(id) + ".receipt";
        if (!File.Exists(path)) return [];
        if (IsLink(path)) throw new IOException();
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > 4096) throw new IOException();
        return JsonSerializer.Deserialize<DateOnly[]>(file) ?? throw new JsonException();
    }

    private void RecordDays(Guid id, DateOnly[] days)
    {
        var path = PathFor(id) + ".receipt";
        if (days.Length == 0) { File.Delete(path); return; }
        WriteReceipt(path, days);
    }

    private static void WriteReceipt<T>(string path, T value)
    {
        var tmp = path + ".tmp";
        if (File.Exists(tmp) && IsLink(tmp)) throw new IOException();
        using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, value);
            file.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    private string PathFor(Guid id) => Path.Combine(_directory, id.ToString("N") + ".pending");
    private string Receipt(Guid id) => Path.Combine(_directory, id.ToString("N") + ".sent");
    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
