using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace AgentStudio.Runner;

/// <summary>Result of running one dry-run command.</summary>
public sealed record BuildCommandResult(int ExitCode, string Output)
{
    public bool Succeeded => ExitCode == 0;
    public string? FailureCode { get; init; }
}

/// <summary>
/// Runs a single shell command for the validation dry-run. Injected so the
/// orchestration in <see cref="BuildProfileValidationService"/> is testable
/// without spawning real package managers.
/// </summary>
public interface IBuildCommandRunner
{
    Task<BuildCommandResult> RunAsync(string workingDir, string command, CancellationToken ct);

    Task<BuildCommandResult> RunAsync(string workingDir, DryRunStep step, CancellationToken ct)
        => RunAsync(workingDir, step.Command, ct);
}

/// <summary>
/// Default <see cref="IBuildCommandRunner"/>: runs the command through git-bash
/// (<c>bash -lc</c>, located by <see cref="BashExecutable"/>) in the given
/// working directory, matching the repo's shell policy (sh, not PowerShell).
/// Captures combined stdout+stderr (tail-bounded).
/// </summary>
public sealed class ProcessBuildCommandRunner : IBuildCommandRunner
{
    private const int MaxCapturedChars = 8000;

    public Task<BuildCommandResult> RunAsync(string workingDir, string command, CancellationToken ct)
        => RunAsync(workingDir, new DryRunStep(DryRunStepKind.Build, command), ct);

    public async Task<BuildCommandResult> RunAsync(string workingDir, DryRunStep step, CancellationToken ct)
    {
        var command = step.Command;
        using var envelope = step.Environment is { } environment ? new TestCommandEnvelope(environment) : null;
        var invocation = envelope?.Launch(BashExecutable.Path, ["-c", command])
            ?? (BashExecutable.Path, (IReadOnlyList<string>)["-lc", command]);
        var psi = new ProcessStartInfo
        {
            FileName = invocation.Item1,
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in invocation.Item2) psi.ArgumentList.Add(argument);
        if (envelope is not null)
        {
            psi.Environment.Clear();
            foreach (var (key, value) in envelope.Environment) psi.Environment[key] = value;
            HostListenerEnvironment.RemoveFrom(psi.Environment);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (step.Stage?.TimeoutSeconds is { } seconds) deadline.CancelAfter(TimeSpan.FromSeconds(seconds));

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
            var stdout = ReadTailAsync(proc.StandardOutput, deadline.Token);
            var stderr = ReadTailAsync(proc.StandardError, deadline.Token);
            await proc.WaitForExitAsync(deadline.Token);
            var output = await stdout + await stderr;
            return new BuildCommandResult(proc.ExitCode,
                output.Length > MaxCapturedChars ? output[^MaxCapturedChars..] : output);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: true); }
            catch (InvalidOperationException exception)
            {
                SilentCatch.Note(exception, "Dry-run process exited before cancellation cleanup.");
            }
            await proc.WaitForExitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            return new BuildCommandResult(-1, $"Stage '{step.Stage?.Id}' exceeded its execution budget.")
            {
                FailureCode = "stage-timeout",
            };
        }
        catch (Exception ex)
        {
            return new BuildCommandResult(-1, $"failed to launch '{command}': {ex.Message}");
        }
    }

    private static async Task<string> ReadTailAsync(StreamReader reader, CancellationToken ct)
    {
        var tail = new System.Text.StringBuilder();
        var buffer = new char[1024];
        int count;
        while ((count = await reader.ReadAsync(buffer, ct)) > 0)
        {
            tail.Append(buffer, 0, count);
            if (tail.Length > MaxCapturedChars) tail.Remove(0, tail.Length - MaxCapturedChars);
        }
        return tail.ToString();
    }
}

/// <summary>Outcome of a full validation dry-run.</summary>
public sealed record DryRunValidationResult(bool Green, string Status, string Summary, string? FailedCommand)
{
    public string? FailureCode { get; init; }
    public VerifyPlan? Verification { get; init; }
    public IReadOnlyList<DryRunStageCapacityIssue> CapacityIssues { get; init; } = [];
}

/// <summary>Resolves local validation only to a real project source workspace.</summary>
public static class BuildProfileValidationWorkspace
{
    public static string? Resolve(WatchPathEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!string.IsNullOrWhiteSpace(entry.RepositoryPath)
            && Directory.Exists(entry.RepositoryPath))
            return Path.GetFullPath(entry.RepositoryPath);
        if (!string.IsNullOrWhiteSpace(entry.RootPath)
            && Directory.Exists(entry.RootPath))
            return Path.GetFullPath(entry.RootPath);
        return null;
    }
}

/// <summary>
/// Drives the onboarding validation dry-run (Slice P / ASS-1663): mark the
/// project's build profile <c>validating</c>, run the planned install + build
/// commands in order, stop at the first non-zero exit, then flip the profile to
/// <c>pipeline-ready</c> (green) or <c>validation-failed</c> (red). Only on green
/// does <see cref="BuildProfileGate"/> let the runner auto-pick the project.
///
/// <para>
/// The command execution is delegated to an injected <see cref="IBuildCommandRunner"/>
/// so the orchestration + status transitions are unit-testable without a real
/// package manager. The dry-run executes in the supplied working directory; the
/// endpoint resolves it from the project's registered RepositoryPath or
/// RootPath and never substitutes the task-store workspace.
/// </para>
/// </summary>
public sealed class BuildProfileValidationService
{
    private readonly ProjectSettingsService _settings;
    private readonly IBuildCommandRunner _runner;
    private readonly ILogger<BuildProfileValidationService> _logger;

    public BuildProfileValidationService(
        ProjectSettingsService settings,
        IBuildCommandRunner runner,
        ILogger<BuildProfileValidationService> logger)
    {
        _settings = settings;
        _runner = runner;
        _logger = logger;
    }

    public Task<DryRunValidationResult> ValidateAsync(string projectName, string workingDir, CancellationToken ct)
        => ValidateAsync(projectName, workingDir, pinnedRevision: null, git: null, ct);

    internal async Task<DryRunValidationResult> ValidateAsync(string projectName, string workingDir,
        string? pinnedRevision, AgentStudio.Git.GitService? git, CancellationToken ct, GateHostMemory? hostMemory = null)
    {
        var profile = _settings.Get(projectName).BuildProfile;
        var resolved = BuildProfileDryRunPlanner.Resolve(workingDir, profile, pinnedRevision, hostMemory, projectName);
        // Historical checks validate the requested subject without changing current onboarding state.
        var updateProfile = pinnedRevision is null && profile is not null;
        var plan = resolved.Verification;
        if (plan.StageIssues.Count > 0)
        {
            var error = string.Join(" | ", plan.StageIssues.Select(issue => issue.Message));
            if (updateProfile) _settings.MarkBuildProfileValidationFailed(projectName, error);
            return new DryRunValidationResult(false, BuildProfileStatuses.ValidationFailed, error, null)
            {
                FailureCode = "stage-invalid",
                Verification = plan,
            };
        }
        if (resolved.CapacityIssues is [{ } issue, ..])
        {
            if (updateProfile) _settings.MarkBuildProfileValidationFailed(projectName, issue.Message);
            return new DryRunValidationResult(false, BuildProfileStatuses.ValidationFailed, issue.Message, null)
            {
                FailureCode = "stage-capacity",
                Verification = plan,
                CapacityIssues = resolved.CapacityIssues,
            };
        }
        if (profile is null && plan.Source != VerifyPlan.SourceProjectDefinition)
            return new DryRunValidationResult(false, BuildProfileStatuses.Declared, "no build profile declared", null)
            {
                FailureCode = "no-build-profile",
                Verification = plan,
            };

        if (pinnedRevision is null || resolved.Steps.Count == 0)
        {
            try
            {
                return await RunAsync(projectName, workingDir, resolved, updateProfile, ct);
            }
            catch (OperationCanceledException) when (updateProfile && ct.IsCancellationRequested)
            {
                _settings.MarkBuildProfileValidationFailed(projectName, "Build-profile validation was cancelled.");
                throw;
            }
        }

        ct.ThrowIfCancellationRequested();
        var checkout = Path.Combine(Path.GetTempPath(), "studio-profile-" + Guid.NewGuid().ToString("N"));
        var detached = git!.WorktreeAddDetached(workingDir, checkout, pinnedRevision);
        if (!detached.Success)
            return new DryRunValidationResult(false, BuildProfileStatuses.ValidationFailed,
                detached.Error ?? "The pinned checkout could not be created.", null)
            {
                FailureCode = "stage-checkout-failed",
                Verification = plan,
            };
        try
        {
            return await RunAsync(projectName, checkout, resolved, updateProfile, ct);
        }
        finally
        {
            git.WorktreeRemove(workingDir, checkout);
        }
    }

    private async Task<DryRunValidationResult> RunAsync(string projectName, string workingDir,
        ResolvedBuildProfileDryRun resolved, bool updateProfile, CancellationToken ct)
    {
        var plan = resolved.Verification;
        var steps = resolved.Steps;
        if (steps.Count == 0)
        {
            // Nothing to install/build is treated as trivially green - the project
            // declared a profile with no commands, so there is nothing the dry-run
            // can disprove. Pipeline-ready opens the gate.
            if (updateProfile) _settings.MarkBuildProfileValidated(projectName);
            _logger.LogInformation("Build-profile validation for {Project}: no commands to run -> pipeline-ready", projectName);
            return new DryRunValidationResult(true, BuildProfileStatuses.PipelineReady, "no install/build commands; trivially green", null)
                { Verification = plan };
        }

        if (updateProfile) _settings.MarkBuildProfileValidating(projectName);
        var sw = Stopwatch.StartNew();
        _logger.LogInformation("Build-profile validation dry-run started for {Project}: {Count} step(s) in {Dir}",
            projectName, steps.Count, workingDir);

        foreach (var step in steps)
        {
            ct.ThrowIfCancellationRequested();
            var result = await _runner.RunAsync(workingDir, step, ct);
            _logger.LogInformation("Build-profile dry-run {Kind} `{Command}` exited {Code} for {Project}",
                step.Kind, step.Command, result.ExitCode, projectName);
            if (!result.Succeeded)
            {
                var tail = Tail(result.Output);
                var error = $"{step.Kind.ToString().ToLowerInvariant()} step `{step.Command}` exited {result.ExitCode}{(string.IsNullOrWhiteSpace(tail) ? "" : $": {tail}")}";
                if (updateProfile) _settings.MarkBuildProfileValidationFailed(projectName, error);
                _logger.LogWarning("Build-profile validation FAILED for {Project} after {Elapsed}ms: {Error}",
                    projectName, sw.ElapsedMilliseconds, error);
                return new DryRunValidationResult(false, BuildProfileStatuses.ValidationFailed, error, step.Command)
                {
                    FailureCode = result.FailureCode,
                    Verification = plan,
                };
            }
        }

        if (updateProfile) _settings.MarkBuildProfileValidated(projectName);
        _logger.LogInformation("Build-profile validation GREEN for {Project} after {Elapsed}ms ({Count} step(s)) -> pipeline-ready",
            projectName, sw.ElapsedMilliseconds, steps.Count);
        return new DryRunValidationResult(true, BuildProfileStatuses.PipelineReady,
            $"{steps.Count} step(s) green in {sw.ElapsedMilliseconds}ms", null) { Verification = plan };
    }

    private static string Tail(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return "";
        var lines = output.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var tail = string.Join(" | ", lines[^Math.Min(3, lines.Length)..]);
        return tail.Length > 300 ? tail[^300..] : tail;
    }
}
