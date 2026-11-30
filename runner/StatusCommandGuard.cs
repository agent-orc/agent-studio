using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal sealed class StatusCommandGuard(string directory, int intervalSeconds)
{
    private const string Python = "/usr/bin/python3";
    private const int HookTimeoutSeconds = 200;
    private const string CodexHookKey = "/<session-flags>/config.toml:pre_tool_use:0:0";
    private static readonly JsonSerializerOptions HookIdentityJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private string ScriptPath => Path.Combine(directory, "status_guard.py");
    private string DatabasePath => Path.Combine(directory, "calls.sqlite3");
    private string ClaudeSettings => Path.Combine(directory, "claude-hooks.json");
    private string HookCommand(string mode, bool countOnly = false) =>
        $"{Python} -I -B {Quote(ScriptPath)} {mode} {Quote(DatabasePath)} "
        + (countOnly ? 0 : intervalSeconds).ToString(CultureInfo.InvariantCulture);

    public void AddHookArguments(IList<string> arguments, string cliType)
    {
        if (cliType == CliSelection.ClaudeCli)
        {
            SignalRecordingCliSpawner.AddArguments(arguments, ["--settings", ClaudeSettings]);
        }
        else if (cliType == CliSelection.CodexCli)
        {
            // Run before the tool starts its command deadline and leave Bash initialization to Codex.
            // Codex applies shell environment overrides to the tool but does
            // not pass them to the hook. Keep measuring when such a flag is set.
            var configuredEnvironment = arguments.Any(argument =>
                argument.StartsWith("shell_environment_policy.", StringComparison.Ordinal)
                || argument.StartsWith("shell_environment_policy=", StringComparison.Ordinal)
                || argument.StartsWith("--config=shell_environment_policy", StringComparison.Ordinal));
            var command = HookCommand("codex-hook", countOnly: configuredEnvironment);
            var definition = "hooks.PreToolUse=[{matcher=\"Bash\", hooks=[{type=\"command\", command="
                + JsonSerializer.Serialize(command, HookIdentityJson) + $", timeout={HookTimeoutSeconds}}}]}}]";
            // Codex 0.166.0 hashes the normalized hook declaration as sorted, compact JSON.
            // Scope trust to this declaration and leave all other hook trust checks in place.
            var identity = JsonSerializer.SerializeToUtf8Bytes(new
            {
                event_name = "pre_tool_use",
                hooks = new[] { new { @async = false, command, timeout = HookTimeoutSeconds, type = "command" } },
                matcher = "Bash",
            }, HookIdentityJson);
            var hash = Convert.ToHexStringLower(SHA256.HashData(identity));
            var trust = $"hooks.state={{\"{CodexHookKey}\"={{trusted_hash=\"sha256:{hash}\"}}}}";
            arguments.Insert(0, trust);
            arguments.Insert(0, "--config");
            arguments.Insert(0, definition);
            arguments.Insert(0, "--config");
        }
    }

    public static StatusCommandGuard? Prepare(DetachedJobSpec spec, string cliType, Action<string, string> append)
    {
        if (cliType is not (CliSelection.ClaudeCli or CliSelection.CodexCli)
            || spec.StatusGuardDirectory is not { } directory
            || spec.StatusCommandIntervalSeconds <= 0)
            return null;
        if (!OperatingSystem.IsLinux() || !File.Exists(Python))
        {
            append("system", "[runner] status command guard requires Linux Bash and /usr/bin/python3");
            return null;
        }

        var guard = new StatusCommandGuard(directory, spec.StatusCommandIntervalSeconds);
        try
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.WriteAllText(guard.ScriptPath, Resource("status_guard.py"));
            if (cliType == CliSelection.ClaudeCli)
            {
                File.WriteAllText(guard.ClaudeSettings, JsonSerializer.Serialize(new
                {
                    hooks = new
                    {
                        PreToolUse = new[] { new
                        {
                            matcher = "Bash",
                            hooks = new[] { new
                            {
                                type = "command",
                                command = guard.HookCommand("bash-hook"),
                                timeout = HookTimeoutSeconds,
                            } },
                        } },
                    },
                }));
            }
            return guard;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            append("system", $"[runner] status command guard could not initialize: {ex.Message}");
            return null;
        }
    }

    public StatusCommandSummary? ReadSummary(Action<string, string> append)
    {
        if (!File.Exists(DatabasePath)) return new(0, 0, 0);
        try
        {
            var start = new ProcessStartInfo(Python)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                ArgumentList = { "-I", "-B", ScriptPath, "summarize", DatabasePath },
            };
            using var child = Process.Start(start);
            if (child is null) return null;
            if (!child.WaitForExit(5000))
            {
                child.Kill();
                return null;
            }
            var fields = child.StandardOutput.ReadToEnd().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (child.ExitCode == 0 && fields.Length == 3
                && long.TryParse(fields[0], out var calls) && long.TryParse(fields[1], out var delayed)
                && long.TryParse(fields[2], out var repeated))
                return new StatusCommandSummary(calls, delayed, repeated);
            append("system", "[runner] status command guard returned invalid counters");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            append("system", $"[runner] status command guard counters were unavailable: {ex.Message}");
        }
        return null;
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private static string Resource(string name)
    {
        using var stream = typeof(StatusCommandGuard).Assembly.GetManifestResourceStream("AgentRunner.StatusGuard." + name)
            ?? throw new InvalidOperationException($"Missing status guard resource '{name}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
