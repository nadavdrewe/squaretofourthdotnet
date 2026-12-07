using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace squareservice.pipeline.fourth.com.Services;

public static class WorkerOAuthKeyRing
{
    // Optional Windows service provisioning. Never consult IIS or a merchant-selected path.
    public static void LoadForService()
    {
        if (!OperatingSystem.IsWindows() ||
            !Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService()) return;
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "SquareToFourth", "WorkerSecrets", "oauth-ring.dpapi");
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length is <= 0 or > 65536) throw new InvalidDataException();
            var encrypted = new byte[(int)file.Length];
            file.ReadExactly(encrypted);
            var plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try { Apply(plain, Environment.GetEnvironmentVariable, Environment.SetEnvironmentVariable); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (FileNotFoundException) { } // Existing process-environment deployments remain supported.
        catch (DirectoryNotFoundException) { }
        catch (Exception)
        {
            throw new InvalidOperationException("Cannot load the service identity's protected Square OAuth key ring.");
        }
    }

    public static void Apply(byte[] json, Func<string,string> get, Action<string,string> set)
    {
        const string active = "SquareOAuthStorage__ActiveKey", prefix = "SquareOAuthStorage__Key_";
        using var doc = JsonDocument.Parse(json);
        var values = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        bool ValidId(string id) => id is { Length: > 0 and <= 32 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
        foreach (var pair in doc.RootElement.EnumerateObject())
        {
            var value = pair.Value.GetString();
            if (pair.Name == active && ValidId(value)) { }
            else if (pair.Name.StartsWith(prefix, StringComparison.Ordinal) && ValidId(pair.Name[prefix.Length..]))
            {
                Span<byte> key = new byte[32];
                try { if (!Convert.TryFromBase64String(value, key, out var length) || length != 32) throw new InvalidDataException(); }
                finally { CryptographicOperations.ZeroMemory(key); }
            }
            else throw new InvalidDataException();
            if (!values.TryAdd(pair.Name, value) || (get(pair.Name) is string existing && existing != value))
                throw new InvalidDataException();
        }
        if (!values.TryGetValue(active, out var id) || !values.Keys.Contains(prefix + id, StringComparer.Ordinal))
            throw new InvalidDataException();
        foreach (var pair in values) set(pair.Key, pair.Value);
    }
}
