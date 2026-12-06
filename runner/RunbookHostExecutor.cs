using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Win32.SafeHandles;

namespace AgentRunner;

/// <param name="Output">The masked, bounded tail of the step's stdout and stderr, one line per entry.</param>
public sealed record RunbookHostStepResult(int Index, bool Success, string? Output = null,
    string? ScriptSha256 = null, string? ScriptError = null);
public sealed record RunbookHostResult(bool Success, IReadOnlyList<RunbookHostStepResult> Steps);

/// <summary>
/// Runs operator-installed scripts by identifier on the assigned deploy host.
/// No repository command or shell text arrives from project.yml. Script output
/// returns only as a bounded tail per step with every secret value masked.
/// </summary>
public static class RunbookHostExecutor
{
    private const int SigKill = 9;
    private const int MaxTerminationSweeps = 20;
    private const uint MemfdCloseOnExec = 0x0001;
    private const uint MemfdAllowSealing = 0x0002;
    private const int AddSeals = 1033;
    private const int SealSeal = 0x0001;
    private const int SealShrink = 0x0002;
    private const int SealGrow = 0x0004;
    private const int SealWrite = 0x0008;
    /// <summary>Inherited by every descendant, including one that starts a new session.</summary>
    private const string RunMarkerVariable = "AGENT_STUDIO_RUNBOOK_RUN";
    private static readonly TimeSpan StepTimeout = TimeSpan.FromMinutes(9);
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);

    public static async Task<RunbookHostResult> ExecuteAsync(string project, string environment,
        string destination, RunbookScriptPlan? plan, IReadOnlyDictionary<string, string> variables,
        IReadOnlyDictionary<string, string> secretVariables, IReadOnlyList<string> environmentSecretRefs,
        string scriptRoot, string secretRoot,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(project) || project is "." or ".."
            || project.IndexOfAny(['/', '\\', '\0']) >= 0 || !Identifier(environment))
            throw new InvalidOperationException("Invalid runbook identifiers.");
        if (plan is null || plan.RequiredCapability != PortableScriptCapabilities.BoundRunbook
            || !plan.IsValid() || plan.Scripts.Any(script => !Identifier(script.Name)))
            throw new InvalidOperationException("The runbook has no supported script binding.");

        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Bound runbook execution requires Linux.");

        // Seal every verified copy before any step starts. A process running as the
        // deploy account cannot overwrite a sealed copy or replace its descriptor path.
        var snapshots = new List<SafeFileHandle>(plan.Scripts.Count);
        try
        {
            var remaining = RunbookScriptPlan.MaxScriptBytes;
            for (var index = 0; index < plan.Scripts.Count; index++)
            {
                var script = plan.Scripts[index];
                var source = Path.Combine(scriptRoot, project, script.Name + ".sh");
                try
                {
                    await using var file = File.OpenRead(source);
                    if (file.Length > remaining)
                        return PreflightFailure(index, script.Name, "runbook-script-unreadable");
                    var bytes = new byte[file.Length];
                    await file.ReadExactlyAsync(bytes, cancellationToken);
                    if (file.ReadByte() != -1)
                        return PreflightFailure(index, script.Name, "runbook-script-unreadable");
                    var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    if (digest != script.Sha256)
                        return PreflightFailure(index, script.Name, "runbook-script-mismatch", digest);
                    snapshots.Add(SealScript(script.Name, bytes));
                    remaining -= bytes.Length;
                }
                catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return PreflightFailure(index, script.Name, "runbook-script-missing");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return PreflightFailure(index, script.Name, "runbook-script-unreadable");
                }
            }
            return await ExecuteVerifiedAsync(project, environment, destination, plan.Scripts, variables, secretVariables,
                    environmentSecretRefs, snapshots, secretRoot, cancellationToken);
        }
        finally
        {
            foreach (var snapshot in snapshots) snapshot.Dispose();
        }
    }

    private static RunbookHostResult PreflightFailure(int index, string name, string error, string? digest = null)
        => new(false, [new(index, false, $"{error}: {name}.sh", digest, error)]);

    private static SafeFileHandle SealScript(string name, byte[] bytes)
    {
        var fd = CreateMemoryFile(name + ".sh", MemfdCloseOnExec | MemfdAllowSealing);
        if (fd < 0) throw new IOException("Could not create the runbook script snapshot.");
        var snapshot = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            RandomAccess.Write(snapshot, bytes, fileOffset: 0);
            if (SetFileSeals(snapshot, AddSeals, SealSeal | SealShrink | SealGrow | SealWrite) != 0)
                throw new IOException("Could not seal the runbook script snapshot.");
            return snapshot;
        }
        catch
        {
            snapshot.Dispose();
            throw;
        }
    }

    private static async Task<RunbookHostResult> ExecuteVerifiedAsync(string project, string environment, string destination,
        IReadOnlyList<RunbookScript> steps, IReadOnlyDictionary<string, string> variables,
        IReadOnlyDictionary<string, string> secretVariables, IReadOnlyList<string> environmentSecretRefs,
        IReadOnlyList<SafeFileHandle> snapshots, string secretRoot, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["AGENT_STUDIO_PROJECT"] = project,
            ["AGENT_STUDIO_ENVIRONMENT"] = environment,
            ["AGENT_STUDIO_DESTINATION"] = destination,
            [RunMarkerVariable] = Guid.NewGuid().ToString("N"),
        };
        foreach (var (name, value) in variables)
        {
            if (!VariableName(name) || name.StartsWith("AGENT_STUDIO_", StringComparison.Ordinal)
                || ProjectDeploymentVocabulary.IsReservedVariableName(name))
                throw new InvalidOperationException("Invalid runbook variable name.");
            values[name] = value;
        }
        foreach (var (name, secret) in secretVariables)
        {
            if (!VariableName(name) || name.StartsWith("AGENT_STUDIO_", StringComparison.Ordinal)
                || ProjectDeploymentVocabulary.IsReservedVariableName(name)
                || !SecretIdentifier(secret) || values.ContainsKey(name))
                throw new InvalidOperationException("Invalid runbook secret reference.");
            values[name] = (await File.ReadAllTextAsync(Path.Combine(secretRoot, secret), cancellationToken))
                .TrimEnd('\r', '\n');
        }
        foreach (var secret in environmentSecretRefs)
        {
            if (!SecretIdentifier(secret)) throw new InvalidOperationException("Invalid environment secret reference.");
            var name = secret.Replace('-', '_').Replace('.', '_').ToUpperInvariant();
            if (ProjectDeploymentVocabulary.IsReservedVariableName(name))
                throw new InvalidOperationException("Invalid environment secret reference.");
            if (values.ContainsKey(name)) continue;
            values[name] = (await File.ReadAllTextAsync(Path.Combine(secretRoot, secret), cancellationToken))
                .TrimEnd('\r', '\n');
        }
        var mask = SecretLiterals(values, secretVariables.Keys.Concat(environmentSecretRefs
            .Select(secret => secret.Replace('-', '_').Replace('.', '_').ToUpperInvariant())));
        var results = new List<RunbookHostStepResult>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RunTimeout);
        for (var index = 0; index < steps.Count; index++)
        {
            var digest = steps[index].Sha256;
            if (deadline.IsCancellationRequested)
            {
                results.Add(new(index, false, "The runbook time limit ended before this step started.", digest));
                break;
            }
            // The host holds this descriptor open while /bin/sh reads the sealed bytes.
            var script = FormattableString.Invariant($"/proc/{Environment.ProcessId}/fd/{snapshots[index].DangerousGetHandle()}");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            timeout.CancelAfter(StepTimeout);
            // A separate session lets cancellation signal descendants even if the shell exits first.
            var start = new ProcessStartInfo("setsid")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // An absolute shell path keeps the inherited PATH from choosing the interpreter.
            start.ArgumentList.Add("/bin/sh");
            start.ArgumentList.Add(script);
            foreach (var (name, value) in values) start.Environment[name] = value;
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Runbook step could not start.");
            var tail = new StepOutput(mask);
            var output = tail.DrainAsync(process.StandardOutput);
            var error = tail.DrainAsync(process.StandardError);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                // A child can inherit a redirected pipe after the script exits.
                await Task.WhenAll(output, error).WaitAsync(timeout.Token);
                if (process.ExitCode != 0) tail.Note($"Exit code {process.ExitCode}.");
                results.Add(new(index, process.ExitCode == 0, tail.Text(), digest));
            }
            catch (OperationCanceledException)
            {
                Terminate(process, values[RunMarkerVariable]);
                // A survivor that holds a pipe must not hang execution; the bounds end cleanup either way.
                await SettleAsync(process.WaitForExitAsync(CancellationToken.None));
                await SettleAsync(Task.WhenAll(output, error));
                cancellationToken.ThrowIfCancellationRequested();
                tail.Note("The step was stopped at its time limit.");
                results.Add(new(index, false, tail.Text(), digest));
            }
            if (!results[^1].Success) break;
        }
        return new(results.Count == steps.Count && results.All(result => result.Success), results);
    }

    /// <summary>Every secret value the scripts receive, and each line of a multi-line one, longest first.</summary>
    private static string[] SecretLiterals(IReadOnlyDictionary<string, string> values, IEnumerable<string> names)
        => names.Distinct(StringComparer.Ordinal).Where(values.ContainsKey).Select(name => values[name])
            .SelectMany(value => value.Split('\n').Select(line => line.TrimEnd('\r')).Append(value))
            .Where(value => value.Length >= StepOutput.MinimumSecretLength).Distinct(StringComparer.Ordinal)
            .OrderByDescending(value => value.Length).ToArray();

    /// <summary>
    /// The last <see cref="MaxLines"/> lines of stdout and stderr, interleaved as they arrive.
    /// Each line is masked before it is cut, so a cut never exposes the start of a secret.
    /// </summary>
    internal sealed class StepOutput(IReadOnlyList<string> secrets)
    {
        public const int MaxLines = 200;
        public const int MaxLineLength = 400;
        public const int MinimumSecretLength = 4;
        /// <summary>Raw characters kept per line before masking; longer lines are cut here.</summary>
        private const int MaxRawLineLength = 8192;
        private const string Masked = "[masked]";
        private readonly object _gate = new();
        private readonly Queue<string> _lines = new();
        private int _omitted;

        public async Task DrainAsync(StreamReader reader)
        {
            var buffer = new char[4096];
            var line = new StringBuilder();
            int read;
            while ((read = await reader.ReadAsync(buffer)) > 0)
            {
                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] == '\n')
                    {
                        Add(line.ToString());
                        line.Clear();
                    }
                    else if (line.Length < MaxRawLineLength) line.Append(buffer[i]);
                }
            }
            if (line.Length > 0) Add(line.ToString());
        }

        public void Note(string message) => Add(message);

        public string? Text()
        {
            lock (_gate)
            {
                if (_lines.Count == 0) return null;
                var lines = _omitted > 0 ? _lines.Prepend($"({_omitted} earlier lines omitted)") : _lines;
                return string.Join('\n', lines);
            }
        }

        private void Add(string raw)
        {
            var text = raw.TrimEnd('\r');
            foreach (var secret in secrets) text = text.Replace(secret, Masked, StringComparison.Ordinal);
            text = new string(text.Select(ch => ch == '\t' ? ' ' : ch).Where(ch => !char.IsControl(ch)).ToArray());
            if (text.Length > MaxLineLength) text = text[..MaxLineLength] + "…";
            lock (_gate)
            {
                _lines.Enqueue(text);
                if (_lines.Count <= MaxLines) return;
                _lines.Dequeue();
                _omitted++;
            }
        }
    }

    private static void Terminate(Process process, string runMarker)
    {
        if (SendSignal(-process.Id, SigKill) != 0 && !process.HasExited) process.Kill(entireProcessTree: true);
        // A descendant that called setsid left the process group but still carries the run marker.
        // Repeat until a sweep finds nothing, so a child forked during a sweep is caught by the next.
        for (var sweep = 0; sweep < MaxTerminationSweeps; sweep++)
            if (KillMarkedProcesses(runMarker) == 0) return;
    }

    private static int KillMarkedProcesses(string runMarker)
    {
        if (!Directory.Exists("/proc")) return 0;
        var entry = Encoding.ASCII.GetBytes(RunMarkerVariable + "=" + runMarker + "\0");
        var killed = 0;
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || id == Environment.ProcessId)
                continue;
            byte[] environment;
            try
            {
                environment = File.ReadAllBytes(Path.Combine(directory, "environ"));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The process exited during the sweep or belongs to another user; neither is a runbook descendant.
                continue;
            }
            if (HasEntry(environment, entry) && SendSignal(id, SigKill) == 0) killed++;
        }
        return killed;
    }

    private static bool HasEntry(ReadOnlySpan<byte> environment, ReadOnlySpan<byte> entry)
    {
        for (var start = 0; start < environment.Length;)
        {
            if (environment[start..].StartsWith(entry)) return true;
            var next = environment[start..].IndexOf((byte)0);
            if (next < 0) return false;
            start += next + 1;
        }
        return false;
    }

    private static async Task SettleAsync(Task task)
    {
        try
        {
            await task.WaitAsync(CleanupTimeout);
        }
        catch (TimeoutException)
        {
            // The step already failed; an unreaped survivor must not hold the host.
            return;
        }
    }

    private static bool Identifier(string value)
        => value.Length is > 0 and <= 64 && value[0] is >= 'a' and <= 'z'
           && value.All(character => character is >= 'a' and <= 'z' || char.IsAsciiDigit(character)
               || character is '.' or '_' or '-');

    private static bool VariableName(string value)
        => value.Length is > 0 and <= 128 && (char.IsAsciiLetter(value[0]) || value[0] == '_')
           && value.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');

    private static bool SecretIdentifier(string value)
        => value.Length is > 0 and <= 64 && char.IsAsciiLetter(value[0])
           && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int SendSignal(int processId, int signal);

    [DllImport("libc", EntryPoint = "memfd_create")]
    private static extern int CreateMemoryFile([MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint flags);

    [DllImport("libc", EntryPoint = "fcntl")]
    private static extern int SetFileSeals(SafeFileHandle file, int command, int seals);
}
