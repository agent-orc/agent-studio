using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;
using System.Collections.Concurrent;
using CodingAgentRunner.Model;

namespace AgentRunner;

internal static class CodexPoolProbe
{
    private static readonly ConcurrentDictionary<string, DateTimeOffset> NextStatus = new();
    private static Func<string, string, CancellationToken, Task<ProcessResult>>? _statusLauncher;

    public static void UseStatusLauncher(Func<string, string, CancellationToken, Task<ProcessResult>> launcher)
        => _statusLauncher = launcher;

    public static void RefreshEntries(string binary)
    {
        if (_statusLauncher is null || !ProviderAuthProbe.ExecutableExists(binary)) return;
        var pool = ProviderProcessAdmission.ForHost();
        foreach (var (id, home) in pool.CodexHomes())
        {
            if (!File.Exists(Path.Combine(home, "auth.json"))) continue;
            var now = DateTimeOffset.UtcNow;
            if (NextStatus.TryGetValue(home, out var next) && next > now) continue;
            NextStatus[home] = now.AddMinutes(5);
            _ = RefreshAsync(pool, id, binary);
        }
    }

    private static async Task RefreshAsync(ProviderProcessAdmission pool, int id, string binary)
    {
        try
        {
            using var lease = pool.TryCodexProbe(id);
            if (lease?.SourceHome is not { } home) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var context = TaskCleanContextStore.Acquire("codex", $"codex-status-{id}", runnerManaged: true,
                sourceHome: home);
            var freshness = ProviderCredentialMonitor.Inspect(binary, daemonEnvironment:
                new Dictionary<string, string?> { ["CODEX_HOME"] = home });
            if (freshness.EffectiveSource == "absent") return;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var credential = lease.CaptureCodexCredential();
                var result = await _statusLauncher!(binary, context.HomePath, timeout.Token);
                var evidence = ProviderAccessClassifier.Classify(result.ExitCode, result.StdOut, result.StdErr, statusProbe: true);
                if (evidence.Kind != ProviderAccessEvidenceKind.AuthenticationFailure
                    || credential?.HandleFailure(attempt == 0, Console.Error.WriteLine) != true) return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine($"Codex sign-in {id}: linked auth.json status probe failed ({ex.GetType().Name}).");
        }
    }

    public static async Task<bool> VerifyAsync(string binary, string sourceHome, CancellationToken ct)
    {
        var root = Path.Combine(Path.GetTempPath(), "studio-codex-sign-in", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var init = await ProcessRunner.InitializeGitRepositoryAsync(root, ct);
            if (!init.Success) return false;
            using var context = TaskCleanContextStore.Acquire("codex", "codex-sign-in-verification",
                rootOverride: Path.Combine(root, "contexts"), runnerManaged: true, sourceHome: sourceHome);
            var run = await CarWorkerExecution.RunAsync(
                new DetachedJobSpec(binary, [], root, "Reply with OK. Do not use tools or access files.", root,
                    45, "codex", PermissionMode: CliPermissionModes.ReadOnly, ContextMode: CliContextModes.Shared),
                root, (_, _) => { },
                stopToken: ct, borrowedCleanContext: context);
            return !run.LaunchFailed && !run.TimedOut && run.Result.ExitCode == 0;
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
