using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Pipeline;

/// <summary>
/// Build boundary in front of the integration branch. Where
/// <see cref="PreMainTestGate"/> guards the release branch with the mandatory
/// full suite BEFORE a fast-forward, this gate guards <c>develop</c> with the
/// cheap staged verification AFTER the merge commit exists: the interesting subject is
/// the MERGE RESULT (delivery + current integration tip), which no earlier gate
/// has ever verified. Deliveries whose exact merge diff touches code run the
/// bounded <see cref="TestExecutionLevels.WorkPackage"/> slice: touched-folder
/// Angular specs plus the fixed studio-shell and task-detail barrel collision
/// probes for a frontend diff, the impacted .NET test projects narrowed to the
/// touched test classes for a managed diff. A diff that touches neither keeps
/// the build-only level. The full suite remains exclusive to the promotion
/// boundary; the cheaper <see cref="TestExecutionLevels.CompileOnly"/> level is
/// reachable only through a reused Remote Review verdict (AGT-2839).
///
/// <para>
/// AGT-2854: before this, a backend-only diff was pinned to
/// <see cref="TestExecutionLevels.BuildOnly"/> and ran no test here at all,
/// while the auto-review gate that was meant to cover it runs on Linux. A
/// Windows-only red test therefore reached <c>develop</c> without ever having
/// been executed on the host that fails it.
/// </para>
///
/// <para>
/// Convention instead of a settings switch: the gate applies when the project
/// declares build commands in its <see cref="BuildProfile"/>, when the exact
/// merge diff provides a work package, or when a code diff lands in a repository
/// whose project.yml or discovery yields build or test commands
/// (<see cref="AppliesTo"/>).
/// A project whose merge touches neither stack merges as before.
/// The verification itself always runs against the exact merged SHA in an
/// isolated worktree (<c>RequireExactSubject</c>), so the live checkout is never
/// used as a command workspace.
/// </para>
/// </summary>
public sealed class PreDevelopBuildGate
{
    private readonly IBuildTestGateRunner _runner;

    public PreDevelopBuildGate(IBuildTestGateRunner runner) => _runner = runner;

    /// <summary>
    /// True when the project's build profile yields build commands, or when the
    /// exact merge diff touches code that has a convention-derived work package
    /// (Angular specs for <c>frontend/</c>, impacted test projects for managed
    /// sources), or when it can change the Compose stack of a repository that
    /// carries the render scripts (AGT-2981), or when a non-documentation diff
    /// lands in a repository whose own definition yields build or test commands
    /// (<see cref="TouchesDeclaredCommands"/>). A project whose merge touches
    /// none of these stays ungated rather than receiving an invented command.
    /// </summary>
    public static bool AppliesTo(
        BuildProfile? profile,
        IReadOnlyList<string>? changedFiles = null,
        string? repositoryPath = null)
        => HasSelectionMap(repositoryPath)
            || VerifyCommandPlanner.HasProfileBuildCommands(profile)
            || FrontendWorkPackagePlanner.TouchesFrontend(changedFiles)
            || DotNetWorkPackagePlanner.TouchesDotNet(changedFiles)
            || ComposeRenderGatePolicy.Commands(repositoryPath, changedFiles).Count > 0
            || TouchesDeclaredCommands(profile, changedFiles, repositoryPath);

    private static bool HasSelectionMap(string? repositoryPath)
        => !string.IsNullOrWhiteSpace(repositoryPath)
            && ProjectDefinitionReader.ReadWorkspace(repositoryPath).Definition?.TestSelection.Count > 0;

    /// <summary>
    /// AGT-3811: the stack-neutral rule. Commands from
    /// <c>.agent-studio/project.yml</c> or discovery (a root <c>package.json</c>,
    /// a Cargo or Go module) gate a merge exactly like central profile build
    /// commands, so a root-level Node or custom library is no longer the one
    /// stack that reaches <c>develop</c> unbuilt. A documentation-only diff
    /// (<see cref="DocsOnlyDeliveryPolicy"/>) cannot change a build or test
    /// signal and stays ungated; an empty or unknown diff is not covered here.
    /// </summary>
    internal static bool TouchesDeclaredCommands(
        BuildProfile? profile,
        IReadOnlyList<string>? changedFiles,
        string? repositoryPath)
        => changedFiles is { Count: > 0 }
            && !DocsOnlyDeliveryPolicy.IsDocsOnly(changedFiles)
            && VerifyCommandPlanner.HasRepositoryBuildOrTestCommands(repositoryPath, profile);

    /// <summary>
    /// The owner-facing sentence for a merge no gate covers, naming every rule
    /// it was checked against. Written to the log and to the card's
    /// integration-verification record.
    /// </summary>
    public const string NotApplicableReason =
        "no gate ran: the merge touches neither frontend/, managed sources, nor the Compose stack, "
        + "and it changes only documentation or the repository declares no build or test commands "
        + "(build profile, .agent-studio/project.yml, or discovery)";

    /// <summary>
    /// The level matrix for the exact merge diff. Pure, so the four cases are
    /// tested directly:
    /// <list type="bullet">
    ///   <item>managed sources only: <c>work-package</c>, the impacted .NET test
    ///     projects narrowed to the touched test classes.</item>
    ///   <item><c>frontend/</c> only: <c>work-package</c>, the Angular include
    ///     slice and the frontend lints, no .NET test project.</item>
    ///   <item>both: <c>work-package</c> covering both stacks.</item>
    ///   <item>neither (docs, scripts, workflow files): <c>build-only</c>.</item>
    /// </list>
    /// An unavailable diff resolves to work-package, where the planner's own
    /// conservative fallback takes over; it must never silently become
    /// build-only.
    /// <para>
    /// AGT-3811: a repository whose own <c>.agent-studio/project.yml</c> or
    /// discovery supplies the verify commands, and that has neither a
    /// <c>frontend/</c> folder nor a tracked .NET project, has no convention
    /// slice, so build-only would drop its declared tests altogether. A
    /// non-documentation diff there resolves to work-package, whose unmapped
    /// fallback runs the declared test commands (for example <c>npm test</c> of
    /// a root Node library). Central build-profile commands keep the matrix
    /// above.
    /// </para>
    /// </summary>
    public static string ResolveTestLevel(
        IReadOnlyList<string>? changedFiles,
        string? repositoryPath = null,
        BuildProfile? profile = null)
        => HasSelectionMap(repositoryPath) || changedFiles is null
            || FrontendWorkPackagePlanner.TouchesFrontend(changedFiles)
            || DotNetWorkPackagePlanner.TouchesDotNet(changedFiles)
            || TouchesDeclaredStackWithoutConventionSlice(changedFiles, repositoryPath, profile)
                ? TestExecutionLevels.WorkPackage
                : TestExecutionLevels.BuildOnly;

    private static bool TouchesDeclaredStackWithoutConventionSlice(
        IReadOnlyList<string> changedFiles,
        string? repositoryPath,
        BuildProfile? profile)
    {
        if (changedFiles.Count == 0 || DocsOnlyDeliveryPolicy.IsDocsOnly(changedFiles)
            || string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
            return false;
        if (Directory.Exists(Path.Combine(repositoryPath, "frontend"))) return false;
        var tracked = TrackedRepositoryFiles.Read(repositoryPath);
        var dotNetInputs = tracked
            ?? Directory.EnumerateFiles(repositoryPath, "*", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName).OfType<string>();
        if (DotNetWorkPackagePlanner.TouchesDotNet(dotNetInputs)) return false;
        var plan = VerifyCommandPlanner.Plan(repositoryPath, profile);
        return plan.Source is VerifyPlan.SourceProjectDefinition or VerifyPlan.SourceAutoDiscovery
            && plan.Commands.Any(command => command.Kind == VerifyCommandKind.Test);
    }

    internal TimeSpan CapacityRetryDelay { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Verifies <paramref name="request"/>'s exact subject. The level is pinned
    /// by <see cref="ResolveTestLevel"/>, so lane configuration can neither turn
    /// this into the promotion-only full suite nor drop a code diff back to a
    /// cheaper stage.
    /// <paramref name="reuseRemoteReviewVerdict"/> is the one documented step
    /// below that matrix (AGT-2839): it drops the level to compile-only, where
    /// the merge result still has to compile, but the tests and lint were just
    /// run on exactly this content by the Remote Review. Only
    /// <see cref="MergeIntoDevelopRunner"/> sets it, and only after
    /// <see cref="IntegrationGateReusePolicy"/> proved the base is unchanged.
    /// </summary>
    public async Task<BuildTestGateResult> RunAsync(
        BuildTestGateRequest request,
        IReadOnlyList<string> changedFiles,
        BuildProfile? profile,
        TimeSpan timeout,
        CancellationToken ct,
        bool reuseRemoteReviewVerdict = false,
        string? postMergeLevel = null)
    {
        request = request with
        {
            RequireExactSubject = true,
            IntegrationPriority = true,
            RequiredTestLevel = postMergeLevel
                ?? LevelFor(changedFiles, reuseRemoteReviewVerdict, request.RepositoryPath, profile),
        };
        var gateAttempts = 0;
        var stages = new Dictionary<string, long>();
        var retryReasons = new List<string>();
        var incompleteTimings = false;
        var legacyTimings = false;
        for (var attempt = 1; ; attempt++)
        {
            var result = await _runner.RunAsync(request, changedFiles, profile,
                PostStepMode.Fail, timeout, ct).ConfigureAwait(false);
            if (request.BackendGuardTree is { } tree)
                result = IntegrationBackendGuardCheck.RequireEvidence(result, request.ExpectedSha!, tree);
            gateAttempts += result.GateAttempts;
            stages = GateStageTimings.Sum(stages, result.StageDurationsMs);
            retryReasons.AddRange(result.GateRetryReasons);
            incompleteTimings |= result.StageTimingsIncomplete;
            legacyTimings |= result.StageTimingsVersion == 0;
            if (!AgentStudio.Runner.MonolithTransitionAdapter.RetryIntegrationAdmission(
                    result.ViolatedBudget?.Name, result.ViolatedBudget?.Phase, attempt))
                return result with { GateAttempts = gateAttempts, StageDurationsMs = stages,
                    GateRetryReasons = retryReasons.ToArray(),
                    StageTimingsIncomplete = incompleteTimings || gateAttempts > 1 && legacyTimings };
            retryReasons.Add($"Gate slot admission timed out on attempt {attempt}; retrying the same candidate.");
            if (request.JobFolderPath is { } folder)
                IntegrationLaneEvents.Append(folder, request.Project ?? "", request.JobId ?? "",
                    "gate-capacity-retry", reason: $"gate capacity: admission attempt {attempt}/3 timed out; "
                        + $"retrying the same merge check in {CapacityRetryDelay.TotalSeconds:F0} seconds");
            await Task.Delay(CapacityRetryDelay, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The level the gate actually requests: <see cref="ResolveTestLevel"/>'s
    /// matrix, or compile-only when the reuse policy granted a reused Remote
    /// Review verdict for this exact merge result.
    /// </summary>
    internal static string LevelFor(
        IReadOnlyList<string>? changedFiles,
        bool reuseRemoteReviewVerdict,
        string? repositoryPath = null,
        BuildProfile? profile = null)
        => reuseRemoteReviewVerdict
            ? TestExecutionLevels.CompileOnly
            : ResolveTestLevel(changedFiles, repositoryPath, profile);

    /// <summary>
    /// The gate is green on <see cref="BuildTestGateVerdict.Ok"/> and on
    /// <see cref="BuildTestGateVerdict.NotApplicable"/> (nothing derivable to
    /// build, so it must not invent a blocker). A skipped run is not green:
    /// where commands exist, an unverified merge never stays on the integration
    /// branch. Infrastructure failures remain fail-closed as well.
    /// </summary>
    public static bool IsGreen(BuildTestGateResult result)
        => result.Verdict is BuildTestGateVerdict.Ok or BuildTestGateVerdict.NotApplicable;
}
