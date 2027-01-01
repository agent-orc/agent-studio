using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace AgentRunner;

/// <summary>Proves the tool runs in a different user namespace when agy accepts --sandbox.</summary>
internal sealed class AgySandboxProbe
{
    internal const string DisableAutoUpdate = "AGY_CLI_DISABLE_AUTO_UPDATE";
    internal const string Unavailable = "agy-sandbox-unavailable";
    internal static AgySandboxProbe Shared { get; } = new();

    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);

    internal async Task<bool> IsReadyAsync(string executable, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) return false;
        var entry = _entries.GetOrAdd(executable, _ => new CacheEntry());
        await entry.Gate.WaitAsync(ct);
        try
        {
            var installedAt = File.GetLastWriteTimeUtc(executable);
            if (entry.ExpiresAt > DateTime.UtcNow && installedAt == entry.InstalledAt)
                return entry.Ready;

            entry.Ready = await ProbeAsync(executable, ct);
            entry.InstalledAt = installedAt;
            entry.ExpiresAt = DateTime.UtcNow.AddMinutes(entry.Ready ? 10 : 1);
            return entry.Ready;
        }
        finally { entry.Gate.Release(); }
    }

    private static async Task<bool> ProbeAsync(string executable, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var hostNamespace = new FileInfo("/proc/self/ns/user").LinkTarget;
            if (hostNamespace is null) return false;
            var scratch = Directory.CreateTempSubdirectory("runner-agy-sandbox-");
            try
            {
                var proofFile = $"sandbox-proof-{Guid.NewGuid():N}";
                var proofPath = Path.Combine(scratch.FullName, "workspace", proofFile);
                var prompt = $"Run exactly this shell command in the current directory: "
                    + $"(id && readlink /proc/self/ns/user) > {proofFile}\n"
                    + "Reply OK if it succeeds. Leave the output file in place.";
                var result = await CarWorkerExecution.RunAgySandboxProbeAsync(
                    executable, prompt, scratch.FullName, deadline.Token);
                return result.Success && File.Exists(proofPath)
                    && HasSandboxProof(await ReadProofAsync(proofPath, deadline.Token), hostNamespace);
            }
            finally { scratch.Delete(recursive: true); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or InvalidOperationException) { return false; }
    }

    private static async Task<string> ReadProofAsync(string path, CancellationToken ct)
    {
        if (new FileInfo(path) is { LinkTarget: not null } or { Length: <= 0 or > 4096 }) return "";
        using var reader = File.OpenText(path);
        var buffer = new char[4097];
        var read = await reader.ReadBlockAsync(buffer, ct);
        return new string(buffer, 0, read);
    }

    internal static bool HasSandboxProof(string shellOutput, string hostNamespace)
    {
        if (!Regex.IsMatch(hostNamespace, @"^user:\[\d+\]$")) return false;
        var match = Regex.Match(shellOutput.Trim(), @"\Auid=\d+[^\r\n]*\r?\n(user:\[\d+\])\z");
        return match.Success && match.Groups[1].Value != hostNamespace;
    }

    private sealed class CacheEntry
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal DateTime InstalledAt;
        internal DateTime ExpiresAt;
        internal bool Ready;
    }
}
