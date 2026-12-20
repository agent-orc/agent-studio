using AgentStudio.Projects;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Benchmarks;

public sealed record BenchBudget(long Tokens, double Hours);
public sealed record BenchIntervention(DateTimeOffset At, string By, string Reason);
public sealed record BenchCheck(string Id, bool Passed, string Evidence);
public sealed record BenchScreenshot(int Width, string Path);
public sealed record BenchTokens(string Member, long Input, long Output, long Cache, decimal CostUsd, int UnpricedCalls = 0);
public sealed record BenchPhase(string Id, string Gate, string Version, string State = "pending",
    string? Commit = null, string? Hostname = null, DateTimeOffset? DeployedAt = null,
    IReadOnlyList<BenchCheck>? Checks = null, IReadOnlyList<BenchScreenshot>? Screenshots = null,
    IReadOnlyList<BenchTokens>? Tokens = null, double WorkSeconds = 0, double WaitSeconds = 0,
    int Rounds = 0, int Escalations = 0, DateTimeOffset? StartedAt = null,
    string? DeploymentId = null, string? ReleaseId = null, bool Triggered = false,
    DateTimeOffset? RoundStartedAt = null, DateTimeOffset? GateStartedAt = null, DateTimeOffset? GateFinishedAt = null, DateTimeOffset? FinishedAt = null,
    int CheckHostFailures = 0, DateTimeOffset? CheckRetryAt = null);

internal static class BenchPhasePolicy
{
    internal static IReadOnlyList<BenchPhase> Create() => Enumerable.Range(1, 5)
        .Select(n => new BenchPhase($"P{n}", $"G{n}", $"v{n}", Checks: [], Screenshots: [], Tokens: [])).ToArray();

    internal static IReadOnlyList<ProjectLifecyclePhase>? Lifecycle(BenchRun run, IReadOnlyList<EnvironmentDeclaration> declarations)
    {
        var phase = run.Phases?.FirstOrDefault(item => item.State != "passed");
        if (phase is null) return null;
        var stage = declarations.Where(item => item.Kind == "stage"
            && item.Hosting?.Domains.SequenceEqual([$"{run.ProjectName}.{run.BaseDomain}"]) == true).ToArray();
        var version = declarations.Where(item => item.Kind is not ("stage" or "production" or "preview") && item.Order is not null
            && item.Hosting?.Domains.SequenceEqual([$"{run.ProjectName}-{phase.Version}.{run.BaseDomain}"]) == true).ToArray();
        if (stage.Length != 1 || version.Length != 1) return null;
        return [new(version[0].Id, true, [], null), new("staging", false, [], version[0].Id)];
    }

    internal static bool IsRunHostname(BenchRun run, string? kind, IReadOnlyList<string> domains)
    {
        if (run.BaseDomain is null) return false;
        if (kind == "stage") return domains.SequenceEqual([$"{run.ProjectName}.{run.BaseDomain}"]);
        return kind is not (null or "production" or "preview") && run.Phases?.Any(phase =>
            domains.SequenceEqual([$"{run.ProjectName}-{phase.Version}.{run.BaseDomain}"])) == true;
    }

    internal static bool AllowsDeploy(BenchRun run, string releaseId, string kind, IReadOnlyList<string> domains)
    {
        if (run.Phases is not { Count: > 0 }) return true;
        if (run.State != BenchRunStates.Running || run.PendingLimit is not null) return false;
        var phase = run.Phases.FirstOrDefault(item => item.State != "passed");
        if (phase is null) return false;
        var stage = $"{run.ProjectName}.{run.BaseDomain}";
        var version = $"{run.ProjectName}-{phase.Version}.{run.BaseDomain}";
        if (domains.Contains(stage, StringComparer.Ordinal) || kind == "stage")
            return kind == "stage" && domains.SequenceEqual([stage]) && phase.State == "promoting" && phase.ReleaseId == releaseId;
        return kind is not ("production" or "preview") && phase.State == "running" && phase.Triggered && domains.SequenceEqual([version]);
    }

    internal static BenchPhase RetryCheckHost(BenchPhase phase, string reason, DateTimeOffset now)
    {
        var failures = Math.Min(phase.CheckHostFailures + 1, 7);
        var delay = TimeSpan.FromSeconds(Math.Min(900, 15 * (1 << (failures - 1))));
        var promoting = phase.State == "promoting";
        var finding = new BenchCheck("check-host", false, reason);
        return phase with
        {
            Checks = promoting ? [.. WithoutCheckHostFinding(phase), finding] : [finding],
            Screenshots = promoting ? phase.Screenshots : [],
            CheckHostFailures = failures, CheckRetryAt = now + delay,
        };
    }

    internal static BenchPhase CompleteGate(BenchPhase phase, IReadOnlyList<BenchCheck> checks,
        IReadOnlyList<BenchScreenshot> screenshots, IReadOnlyList<BenchTokens> tokens, DateTimeOffset now)
    {
        var passed = checks.All(check => check.Passed)
            && screenshots.Select(image => image.Width).Order().SequenceEqual([390, 1400]);
        return phase with
        {
            Checks = checks, Screenshots = screenshots, Tokens = tokens,
            CheckHostFailures = 0, CheckRetryAt = null,
            State = passed ? "promoting" : FailureState(phase),
            Escalations = !passed && phase.Rounds == 2 ? 1 : phase.Escalations,
            WaitSeconds = phase.WaitSeconds + Math.Max(0, (now - phase.GateStartedAt!.Value).TotalSeconds),
            GateFinishedAt = now, FinishedAt = !passed && phase.Rounds == 2 ? now : null,
        };
    }

    internal static BenchPhase CompletePromotion(BenchPhase phase, IReadOnlyList<BenchCheck> checks,
        IReadOnlyList<BenchTokens> tokens, DateTimeOffset now)
    {
        var passed = checks.All(check => check.Passed);
        return phase with
        {
            Checks = WithoutCheckHostFinding(phase).Concat(checks).ToArray(), Tokens = tokens,
            CheckHostFailures = 0, CheckRetryAt = null,
            State = passed ? "passed" : FailureState(phase),
            Escalations = !passed && phase.Rounds == 2 ? 1 : phase.Escalations,
            WaitSeconds = phase.WaitSeconds + Math.Max(0, (now - phase.GateFinishedAt!.Value).TotalSeconds),
            GateFinishedAt = passed ? phase.GateFinishedAt : now,
            FinishedAt = passed || phase.Rounds == 2 ? now : null,
        };
    }

    private static IEnumerable<BenchCheck> WithoutCheckHostFinding(BenchPhase phase) =>
        (phase.Checks ?? []).Where(check => check.Id != "check-host" || check.Passed);

    private static string FailureState(BenchPhase phase) => phase.Rounds == 2 ? "failed" : "retrying";
}
