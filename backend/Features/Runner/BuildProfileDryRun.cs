using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>The kind of a dry-run step, for the timeline label / logs.</summary>
public enum DryRunStepKind
{
    Install,
    Build,
}

/// <summary>One ordered command in the validation dry-run.</summary>
public sealed record DryRunStep(DryRunStepKind Kind, string Command)
{
    public ProjectExecutionStage? Stage { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
}

public sealed record DryRunStageCapacityIssue(string StageId, long RequestedBytes, long CapacityBytes, string Message);

internal sealed record ResolvedBuildProfileDryRun(VerifyPlan Verification, IReadOnlyList<DryRunStep> Steps)
{
    internal IReadOnlyList<DryRunStageCapacityIssue> CapacityIssues { get; init; } = [];
}

/// <summary>
/// Pure planner (Slice P / ASS-1663) that turns a <see cref="BuildProfile"/> into
/// the ordered command list of the validation dry-run: the install command (if
/// any) first, then every build command in declared order. Deterministic and
/// side-effect-free so the ordering is unit-testable without running anything.
///
/// <para>
/// Test commands are intentionally NOT part of the dry-run: the onboarding gate
/// is "install + build green", which is the cheap, deterministic check that the
/// stack can be set up in a fresh worktree. Running the full test suite belongs
/// to a later verify post-step, not the onboarding gate.
/// </para>
/// </summary>
public static class BuildProfileDryRunPlanner
{
    internal static ResolvedBuildProfileDryRun Resolve(string repositoryPath, BuildProfile? profile,
        string? revision = null, GateHostMemory? hostMemory = null, string? project = null)
    {
        if (revision is not null && (!RemoteBuildTestGateRunner.ValidSha(revision)
            || !TrackedRepositoryFiles.RunGit(repositoryPath, ["cat-file", "-e", revision + "^{commit}"], out _)))
        {
            return new(new VerifyPlan([], VerifyPlan.SourceNone)
            {
                Revision = revision,
                StageIssues = [new("revision", "stage-revision-unavailable", "The pinned commit is unavailable in this repository.")],
            }, []);
        }
        revision ??= VerifyCommandPlanner.ReadRevision(repositoryPath);
        var plan = revision is null ? VerifyCommandPlanner.Plan(repositoryPath, profile)
            : VerifyCommandPlanner.PlanAtRevision(repositoryPath, profile, revision);
        if (plan.StageIssues.Count > 0) return new(plan, []);
        if (plan.Source is not (VerifyPlan.SourceProjectDefinition or VerifyPlan.SourceBuildProfile))
            return new(plan, Plan(profile));

        var steps = new List<DryRunStep>();
        if (plan.Prepare is { Length: > 0 } prepare)
        {
            var repositoryPrepare = plan.Source == VerifyPlan.SourceProjectDefinition;
            steps.Add(new(DryRunStepKind.Install, repositoryPrepare ? $"bash -- '{prepare.Replace("'", "'\"'\"'")}'" : prepare)
            {
                Environment = repositoryPrepare ? plan.Environment : null,
            });
        }
        foreach (var command in plan.Commands.Where(command => command.Kind == VerifyCommandKind.Build))
            steps.Add(new(DryRunStepKind.Build, command.Command)
            {
                Stage = command.Stage,
                Environment = command.Stage is not null || plan.Source == VerifyPlan.SourceProjectDefinition
                    ? ProjectExecutionStagePolicy.MergeEnvironment(plan.Environment, command.Stage) : null,
            });
        var declared = plan.Commands.Select(command => command.Stage).OfType<ProjectExecutionStage>()
            .Where(stage => stage.Resources is not null).ToArray();
        if (declared.Length == 0) return new(plan, steps);

        var memory = hostMemory ?? GateHostMemory.ForWorker(replay: false);
        var projectKey = GateStageContext.ProjectKey(new(repositoryPath, revision, "build-profile") { Project = project });
        var capacityIssues = new List<DryRunStageCapacityIssue>();
        foreach (var stage in declared)
        {
            if (memory.CheckDeclaration(projectKey, stage.Id, plan.MeasurementRevision(stage), stage.Resources!) is { } refusal)
                capacityIssues.Add(new(stage.Id, refusal.RequestedBytes, refusal.CapacityBytes, refusal.Message));
        }
        return new(plan, steps) { CapacityIssues = capacityIssues };
    }

    public static IReadOnlyList<DryRunStep> Plan(BuildProfile? profile)
    {
        var steps = new List<DryRunStep>();
        if (profile is null) return steps;

        if (!string.IsNullOrWhiteSpace(profile.InstallCmd))
            steps.Add(new DryRunStep(DryRunStepKind.Install, profile.InstallCmd.Trim()));

        foreach (var build in profile.BuildCmds ?? Array.Empty<string>())
            if (!string.IsNullOrWhiteSpace(build))
                steps.Add(new DryRunStep(DryRunStepKind.Build, build.Trim()));

        return steps;
    }
}
