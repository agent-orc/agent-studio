using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Pipeline;
using AgentStudio.Prompts;
using AgentStudio.Git;
using AgentStudio.Cli;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using Microsoft.Extensions.Logging;
using Contract = AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using AgentStudio.Security;

namespace AgentStudio.Review;

/// <summary>
/// Freezes deterministic tool gates and read-only semantic aspect calls into the
/// ReviewSubject before a remote executor claims it. The Task Server still owns
/// admission and the final lane decision. The runner receives only immutable
/// commands for the exact result SHA covered by the ReviewAttempt lease.
/// </summary>
public sealed partial class RemoteReviewPlanBuilder
{
    /// <summary>Applies a recorded optional-check disposition without changing mandatory proof or the result identity.</summary>
    internal static Contract.ReviewPlanDto WithoutUnavailableOptionalCommands(Contract.ReviewPlanDto plan, string reason)
        => plan with
        {
            Commands = plan.Commands.Where(command => command.Required).ToArray(),
            RequiredAspects = plan.RequiredAspects.Where(aspect =>
                !plan.Commands.Any(command => command.Aspect == aspect && !command.Required)
                || plan.Commands.Any(command => command.Aspect == aspect && command.Required)).ToArray(),
            SkippedAspects = [.. plan.SkippedAspects ?? [],
                .. plan.Commands.Where(command => !command.Required)
                    .Select(command => new Contract.ReviewSkippedAspectDto(command.Aspect, reason))],
        };

    private static readonly string[] DefaultAspectIds =
    [
        "requirement-fit",
        "code-quality",
        "documentation-impact",
        "tests-and-evidence",
        "visual-review",
    ];

    private static readonly AspectDefinition ConceptFitDefinition = new(
        Id: "concept-fit",
        ConcernNamespace: "requirement",
        PromptTemplate: "review-aspect-concept-fit.md",
        Title: "Concept fit",
        FallbackSystem: "Compare the delivered Dossier with the current prompt.md. Block a missing required section, contradicted operator direction, open decision without a recommendation, or absent implementation cards. Cite the exact brief direction and Dossier location.");

    private static readonly AspectDefinition DocumentationFitDefinition = new(
        Id: Contract.ContentVerdictPolicy.RequirementFit,
        ConcernNamespace: "requirement",
        PromptTemplate: "review-aspect-documentation-fit.md",
        Title: "Documentation fit",
        FallbackSystem: "Check the task requirements and changed documentation. Check workbench.json validity, local links and includes, external resource loads, and the repository language rules. Cite each concrete gap in the delivery.");

    private static readonly AspectDefinition DeepReviewDefinition = new(
        Id: "deep-review",
        ConcernNamespace: "review",
        PromptTemplate: "review-aspect-deep-review.md",
        Title: "Deep review",
        FallbackSystem: "Review the delivered change for concrete defects and cite the exact missing contract.");

    // The deterministic tool aspects a no-change result (AGT-3079) and a
    // confirmed documentation-only delivery (AGT-4771) skip.
    private static readonly string[] SkippableToolAspects =
    [
        "build-tests",
        "lint",
        "review-verification",
    ];

    private readonly AspectRunnerService _aspects;
    private readonly IConfiguration _configuration;
    private readonly GitService? _git;
    private readonly TimeProvider _time;
    private readonly ILogger<RemoteReviewPlanBuilder>? _logger;
    private readonly DecisionRuleVersionStore? _rules;
    private readonly ProjectRegistry? _projects;
    private readonly QuotaAdmissionService? _quota;
    private readonly ModelRoutingPolicyRegistry? _routing;
    private readonly ReviewObservationStore? _observations;
    private readonly PostMergeModeService? _postMergeMode;
    private readonly AgentStudio.Projects.ProjectRepositoryVisibility? _visibility;
    private readonly int _reviewBaseReaderVersion;

    public RemoteReviewPlanBuilder(
        AspectRunnerService aspects,
        IConfiguration configuration,
        GitService? git = null,
        TimeProvider? time = null,
        ILogger<RemoteReviewPlanBuilder>? logger = null,
        DecisionRuleVersionStore? rules = null,
        ProjectRegistry? projects = null,
        QuotaAdmissionService? quota = null,
        ModelRoutingPolicyRegistry? routing = null,
        ReviewObservationStore? observations = null,
        PostMergeModeService? postMergeMode = null,
        AgentStudio.Projects.ProjectRepositoryVisibility? visibility = null,
        int reviewBaseReaderVersion = ReviewBaseChecks.ReaderVersion)
    {
        _aspects = aspects;
        _configuration = configuration;
        _git = git;
        _time = time ?? TimeProvider.System;
        _logger = logger;
        _rules = rules;
        _projects = projects;
        _quota = quota;
        _routing = routing;
        _observations = observations;
        _postMergeMode = postMergeMode;
        _visibility = visibility;
        _reviewBaseReaderVersion = reviewBaseReaderVersion;
    }

    private static bool UsesFixedReviewChecks(ProjectSettings? settings)
        => settings is not null && TestingStrategies.Resolve(settings) == TestingStrategies.Fast;

    internal bool MayBuild(ReviewPlanReaderHold? hold, string? repositoryPath, ProjectSettings? settings)
        => hold is null || (UsesFixedReviewChecks(settings) && repositoryPath is not null
            // A checkout with origin must confirm compatibility at the published target.
            && (_git?.HasOriginRemote(repositoryPath) == true
                || CanReadHeldInventory(hold, ReviewBaseChecks.TryReadInventory(repositoryPath))));

    private bool CanReadHeldInventory(ReviewPlanReaderHold hold, ReviewBaseChecks.InventorySnapshot? inventory)
        => inventory is not null
            && MonolithTransitionAdapter.ReviewPlanReaderMayBuild(hold, _reviewBaseReaderVersion, inventory.Revision)
            && inventory.ProjectDefinition is { IsValid: true };

    private static ReviewBaseChecks.InventorySnapshot? ReadFixedInventory(
        TaskInfo? task, string? repositoryPath, ProjectSettings? settings)
        => task is not null && !TaskModes.IsReportOnly(task.Mode) && UsesFixedReviewChecks(settings)
            ? ReviewBaseChecks.TryReadInventory(repositoryPath)
            : null;

    internal Contract.ReviewPlanDto BuildForReviewAttempt(
        ReviewAttemptDto review, TaskInfo? task, string? repositoryPath, ProjectSettings? projectSettings,
        string? integrationRef, IReadOnlyList<string>? changedFiles = null, string? immutableResultRef = null,
        Func<string?, IReadOnlyList<string>?>? changedFilesAtTarget = null, string? publishedCommit = null,
        CancellationToken ct = default)
    {
        var plan = publishedCommit is not null && repositoryPath is not null && integrationRef is not null
            ? BuildAtPublishedCommit(task, repositoryPath, projectSettings, integrationRef, publishedCommit,
                review.Subject.ExpectedResultSha, changedFiles ?? changedFilesAtTarget?.Invoke(publishedCommit),
                immutableResultRef, review)
            : BuildPublished(task, repositoryPath, projectSettings, integrationRef, review.Subject.ExpectedResultSha,
                changedFiles, immutableResultRef, changedFilesAtTarget, review, ct);
        if (review.PlanReaderHold is not null && plan.PublishedPlanWaitReason is not null)
            throw new ReviewPlanInputUnconfirmedException();
        if (task is not null && plan.Commands.FirstOrDefault(command => command.Aspect == "visual-review") is { } visual)
            _aspects.CaptureVisualReviewVersions(task.ProjectName, task.Id, review.AttemptId, repositoryPath,
                review.Subject.ExpectedResultSha, visual.CliType, visual.Model, visual.ThinkingLevel);
        return WithImplementationSkills(plan, task, review);
    }

    private Contract.ReviewPlanDto WithImplementationSkills(Contract.ReviewPlanDto plan, TaskInfo? task, ReviewAttemptDto? review)
    {
        if (task is null || !plan.Commands.Any(command => command.Aspect is "code-quality" or "visual-review")) return plan;
        var receipt = AspectRunnerService.ReadReviewSkillReceipt(task.FolderPath, review?.SourceRunAttemptId);
        if (receipt is null) return plan;
        return plan with { Commands = plan.Commands.Select(Include).ToArray() };

        Contract.ReviewCommandDto Include(Contract.ReviewCommandDto command)
        {
            if (command.Prompt is null || command.Aspect is not ("code-quality" or "visual-review")) return command;
            var result = _aspects.IncludeReviewSkills(command.Prompt, command.Aspect, receipt);
            if (review is not null)
                _aspects.CaptureReviewSkillVersions(task.ProjectName, task.Id, review.AttemptId,
                    command.StepId.EndsWith("-non-blocking", StringComparison.Ordinal) ? command.Aspect + "-non-blocking" : command.Aspect,
                    command.CliType, command.Model, command.ThinkingLevel, result.Versions);
            return command with
            {
                Prompt = result.Prompt,
                SkillOmission = result.Omission,
                ImplementationSkillBlockLength = result.BlockLength,
                NonBlockingReviewer = command.NonBlockingReviewer is { } sibling ? Include(sibling) : null,
                TimeoutSeconds = result.Versions.Count == 0 ? command.TimeoutSeconds
                    : ReviewAspectTimeoutPolicy.Derive(command.CliType!, command.Model!, command.ThinkingLevel,
                        Contract.ReviewAspectBudgetPolicy.MaterialCharacters(result.Prompt), _configuration).Seconds,
            };
        }
    }

    /// <summary>
    /// AGT-3079: a valid result that changes no path against its merge base
    /// with the integration ref is already contained in the integration line,
    /// so build, test and lint would only compare that SHA with itself. Null
    /// paths mean the diff could not be computed and never count as no change.
    /// The caller must measure <paramref name="changedPaths"/> against the
    /// integration ref; an empty diff against any other base (a continuation
    /// round's pickup base) proves nothing about the integration line. See
    /// <see cref="CompletionChangedFiles"/>.
    /// </summary>
    internal static bool IsNoChangeResult(
        IReadOnlyList<string>? changedPaths,
        string? resultSha,
        string? resultRef)
        => changedPaths is { Count: 0 }
           && ReviewSubjectStore.IsValidResultSha(resultSha)
           && !string.IsNullOrWhiteSpace(resultRef);

    internal static string NoChangeSkipReason(string? integrationRef)
        => $"Result has no changed path against its merge base with {integrationRef}; "
           + "build, test and lint would compare this SHA with itself. "
           + "The integration lane verifies the contained tree before completion (AGT-3002).";

    internal const string DocumentationOnlyToolSkipReason =
        "Every changed path is documentation (DocsOnlyDeliveryPolicy), so build, test and lint "
        + "cannot change; the documentation-fit review checks the pages and the light integration "
        + "gate checks the merge (AGT-4771).";

    internal static string ConceptDossierSkipReason(string dossierDirectory)
        => $"Concept delivery covers {dossierDirectory}/ and any permitted index rows; "
           + "the concept-fit aspect judges it, and build, test, lint and dependency "
           + "preparation of the repository do not apply (AGT-3698).";

    /// <summary>
    /// AGT-3740: the first rule that keeps build and tests in the review
    /// instead of deferring them to the batch gate, or null when the plan may
    /// defer. Each rule names itself, and the plan carries the text as
    /// <c>BuildTestDeferralDisabledReason</c>, so the card shows why a review
    /// ran its own build and tests. Before, only the test selection rules
    /// named themselves; a plan sealed while the batch gate looked disabled or
    /// the diff was unavailable gave no reason at all.
    /// </summary>
    internal static string? BatchDeferralBlocker(bool batchGateEnabled, bool postMerge,
        bool noCodingTask, string? batchScope, IReadOnlyList<string>? changedPaths,
        string? resultRef, string? resultSha, bool concept = false)
    {
        if (!batchGateEnabled) return "The project batch gate was off when the review plan was sealed.";
        if (postMerge) return "The project integrates post-merge, so no batch gate runs.";
        if (concept) return "A concept Dossier requires per-delivery placement and review before sight review.";
        if (noCodingTask) return "A report-only or card-less review has no batch gate.";
        if (changedPaths is null)
            return "The changed paths against the integration branch were unavailable when the review plan was sealed.";
        if (changedPaths.Count == 0) return "The delivery changes no path against the integration branch.";
        if (batchScope != "code" && !DocsOnlyDeliveryPolicy.IsDocsOnly(changedPaths))
            return "The batch gate scope is documentation only and this delivery changes code.";
        if (string.IsNullOrWhiteSpace(resultRef)) return "The delivery has no immutable result ref.";
        if (!ReviewSubjectStore.IsValidResultSha(resultSha)) return "The delivery has no valid result SHA.";
        return null;
    }

    private string? InventoryDeferralReason(string repositoryPath, string? integrationRef,
        string? resultSha, IReadOnlyList<string> changedPaths)
    {
        foreach (var path in changedPaths)
        {
            if (path is ".agent-studio/project.yml" or "frontend/package.json"
                or "frontend/angular.json" or "backend/OrchestratorApi.csproj")
                return $"Verify command inventory changed: {path}.";
            if (!IsBackendTestProjectFile(path)) continue;
            if (_git is null || string.IsNullOrWhiteSpace(integrationRef)
                || !ReviewSubjectStore.IsValidResultSha(resultSha))
                return $"Cannot classify verify command inventory change: {path}.";
            var baseSha = _git.GetMergeBase(repositoryPath, integrationRef, resultSha);
            if (baseSha is null)
                return $"Cannot classify verify command inventory change: {path}.";
            var before = _git.ReadFilesAtRevision(repositoryPath, baseSha, [path]);
            var after = _git.ReadFilesAtRevision(repositoryPath, resultSha!, [path]);
            if (before.Failure is not null || after.Failure is not null
                || !before.Files.TryGetValue(path, out var oldContent)
                || !after.Files.TryGetValue(path, out var newContent))
                return $"Cannot classify verify command inventory change: {path}.";
            if (!ReviewInventoryChangePolicy.IsContentOnlyTestProjectChange(oldContent, newContent))
                return $"Test project verify command inventory changed beyond copy content items: {path}.";
        }
        return null;
    }

    /// <summary>
    /// A backend test project file, or the build file the backend test
    /// projects share once backend.Tests is split into area projects (AGT-4750).
    /// </summary>
    internal static bool IsBackendTestProjectFile(string path)
        => path.StartsWith("backend.Tests/", StringComparison.Ordinal)
            && (path.EndsWith(".csproj", StringComparison.Ordinal)
                || path is "backend.Tests/Directory.Build.props" or "backend.Tests/Directory.Build.targets");

    /// <param name="changedFiles">
    /// The delivery's paths against its merge base, when known. A diff that
    /// can change the Compose stack adds the Compose-render steps, whose host
    /// requirement routes the review to an executor that can render Compose
    /// (AGT-2981). Null keeps the diff-independent plan. An empty list marks a
    /// no-change result (<see cref="IsNoChangeResult"/>), so it must come from
    /// a diff against <paramref name="integrationRef"/>.
    /// </param>
    /// <param name="changedFilesAtTarget">
    /// Optional Git diff reader for callers that know the immutable result SHA.
    /// It receives the revision selected for the review plan.
    /// </param>
    public Contract.ReviewPlanDto Build(
        TaskInfo? task,
        string? repositoryPath,
        ProjectSettings? projectSettings,
        string? integrationRef,
        string? expectedResultSha = null,
        IReadOnlyList<string>? changedFiles = null,
        string? immutableResultRef = null,
        Func<string?, IReadOnlyList<string>?>? changedFilesAtTarget = null,
        CancellationToken ct = default)
        => WithImplementationSkills(BuildPublished(task, repositoryPath, projectSettings, integrationRef, expectedResultSha, changedFiles,
            immutableResultRef, changedFilesAtTarget, review: null, ct), task, null);

    private Contract.ReviewPlanDto BuildPublished(
        TaskInfo? task, string? repositoryPath, ProjectSettings? projectSettings, string? integrationRef,
        string? expectedResultSha, IReadOnlyList<string>? changedFiles, string? immutableResultRef,
        Func<string?, IReadOnlyList<string>?>? changedFilesAtTarget,
        ReviewAttemptDto? review, CancellationToken ct)
    {
        if (_git is null || repositoryPath is null || integrationRef is null
            || !_git.HasOriginRemote(repositoryPath))
            return BuildCore(task, repositoryPath, projectSettings, integrationRef, null,
                expectedResultSha, changedFiles ?? changedFilesAtTarget?.Invoke(integrationRef), immutableResultRef,
                review);

        var targetBranch = TaskIntegrationBranch.Name(integrationRef);
        var published = _git.FetchPublishedIntegrationTip(repositoryPath, targetBranch, ct);
        if (published is null)
            return WaitingForPublishedPlan(integrationRef, $"Could not fetch origin/{targetBranch} for the review plan.");

        return BuildAtPublishedCommit(task, repositoryPath, projectSettings, integrationRef, published,
            expectedResultSha, changedFiles ?? changedFilesAtTarget?.Invoke(published), immutableResultRef, review);
    }

    internal Contract.ReviewPlanDto BuildAtPublishedCommit(
        TaskInfo? task, string repositoryPath, ProjectSettings? settings, string integrationRef, string published,
        string? resultSha, IReadOnlyList<string>? changedFiles = null, string? resultRef = null,
        ReviewAttemptDto? review = null)
    {
        var git = _git!;
        if (string.Equals(git.ReadHeadShaAt(repositoryPath), published, StringComparison.OrdinalIgnoreCase)
            && CommitCandidateGate.ReadDirtyPaths(repositoryPath) is { Count: 0 })
            return BuildCore(task, repositoryPath, settings, integrationRef, published, resultSha, changedFiles, resultRef,
                review);

        // The developer checkout may contain unpublished command definitions or
        // fixed checks. Read the plan at the same commit the executor will verify.
        DirectoryInfo directory;
        try { directory = Directory.CreateTempSubdirectory("review-plan-"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Could not create a temporary review worktree for {PublishedCommit}", published);
            return WaitingForPublishedPlan(integrationRef, $"Could not open published target {published} for the review plan.");
        }
        var worktree = Path.Combine(directory.FullName, "target");
        var added = false;
        try
        {
            added = git.WorktreeAddDetached(repositoryPath, worktree, published).Success;
            return added
                ? BuildCore(task, worktree, settings, integrationRef, published, resultSha, changedFiles, resultRef,
                    review)
                : WaitingForPublishedPlan(integrationRef, $"Could not open published target {published} for the review plan.");
        }
        finally
        {
            try
            {
                if ((!added && !File.Exists(Path.Combine(worktree, ".git")))
                    || git.WorktreeRemove(repositoryPath, worktree).Success)
                    directory.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "Could not remove temporary review worktree at {Worktree}", worktree);
            }
        }
    }

    private static Contract.ReviewPlanDto WaitingForPublishedPlan(string integrationRef, string reason)
        => new([V1ReviewPlaneEndpoints.CompletionOnlyCommand()], ["completion"], IntegrationRef: integrationRef)
        {
            PublishedPlanWaitReason = reason,
        };

    private Contract.ReviewPlanDto BuildCore(
        TaskInfo? task, string? repositoryPath, ProjectSettings? projectSettings, string? integrationRef,
        string? published, string? expectedResultSha, IReadOnlyList<string>? changedFiles, string? immutableResultRef,
        ReviewAttemptDto? review)
    {
        // Read from the checkout selected for verification, including when it is a detached worktree.
        var inventory = ReadFixedInventory(task, repositoryPath, projectSettings);
        var hold = review?.PlanReaderHold;
        if (hold is not null && !CanReadHeldInventory(hold, inventory))
            throw new ReviewPlanInputUnconfirmedException();

        // AGT-3077: every plan shape carries the repository visibility, so a
        // private repository is refused at claim time on any executor without
        // a read credential for it. AGT-3408: what GitHub reports through the
        // App joins the project setting; GitHub's "private" always holds.
        var fixedCheckWarnings = new List<ReviewBaseChecks.Warning>();
        var planRevision = published ?? integrationRef;
        var subject = task is null ? null : ReviewSubjectStore.Read(task.FolderPath);
        var resultRef = immutableResultRef ?? subject?.ImmutableResultRef;
        var resultSha = expectedResultSha ?? subject?.ResultSha;
        var (changedPaths, deliveryBase, docsOnly, reverify) = ResolveReviewPaths(
            task, repositoryPath, integrationRef, published, resultSha, subject?.BaseSha, resultRef, changedFiles);
        var plan = WithVerifyDefinition(task, BuildPlan(task, repositoryPath, projectSettings, planRevision,
                resultSha, resultRef, changedPaths, deliveryBase, docsOnly, reverify, changedFiles,
                inventory, hold is not null, fixedCheckWarnings) with
            {
                Quarantines = task is null ? [] : _postMergeMode?.ReadState(task.ProjectName)?.Quarantines ?? [],
                PrivateRepository = task is not null && _visibility is not null
                    ? _visibility.IsPrivate(task, projectSettings)
                    : Contract.ReviewRepositoryAccessPolicy.IsPrivate(projectSettings?.RepositoryVisibility),
                PlanCommitSha = published,
                IntegrationRef = integrationRef,
            }, repositoryPath, projectSettings?.BuildProfile, changedPaths);
        // RemoteReview:ParallelToolSteps=false leaves every plan serial, for a
        // fleet whose review executors predate the tool-step scheduler.
        if (_configuration.GetValue("RemoteReview:ParallelToolSteps", true))
            plan = WithToolStepDependencies(plan, repositoryPath);

        if (task is not null && projectSettings?.ReviewRouteCanaries is not null)
            plan = ProjectSettingsService.StampReviewRouteRequests(projectSettings, PipelineTypes.Resolve(task), plan);

        var warnings = fixedCheckWarnings.Select(warning => warning.Message).ToList();
        if (!string.IsNullOrEmpty(repositoryPath))
        {
            var definition = inventory is null
                ? Contract.ProjectDefinitionReader.ReadWorkspace(repositoryPath)
                : inventory.ProjectDefinition;
            if (definition is not null)
            {
                warnings.AddRange(definition.Warnings);
                warnings.AddRange(definition.Issues.Where(issue => issue.Code != "definition-missing").Select(issue =>
                    Contract.RepositoryReaderWarning.Describe(Contract.ProjectPreparationPaths.Definition, issue.Message)));
            }
            warnings.AddRange(Contract.TestQuarantineFile.Read(repositoryPath).Issues);
        }
        if (review is not null && inventory is not null
            && inventory.Revision != ReviewBaseChecks.TryReadInventory(repositoryPath)?.Revision)
            throw new ReviewPlanInputUnconfirmedException();
        if (warnings.Count == 0) return plan;
        var reasons = warnings.Distinct().ToArray();
        foreach (var warning in reasons)
            _logger?.LogWarning("review-repository-file-warning task={TaskKey} detail={Warning}", task?.Id, warning);
        var selection = plan.SuiteSelection ?? new Contract.ReviewSuiteSelectionDto([], [], []);
        var unreadable = fixedCheckWarnings.Where(warning => warning.Unreadable).Distinct()
            .Select(warning => new Contract.ReviewSkippedAspectDto(ReviewBaseChecks.Scope, warning.Message)).ToArray();
        return plan with
        {
            SuiteSelection = selection with { Reasons = selection.Reasons.Union(reasons, StringComparer.Ordinal).ToArray() },
            SkippedAspects = unreadable.Length == 0 ? plan.SkippedAspects : [.. plan.SkippedAspects ?? [], .. unreadable],
        };
    }

    /// <summary>
    /// AGT-4654: marks which tool steps read the output of which earlier ones,
    /// so the executor runs independent steps side by side. Wrapper scripts
    /// are classified by their text at the commit the plan was read from; a
    /// script that cannot be read keeps its step in the serial order. A plan
    /// whose steps are already sealed is left alone: the mark is part of the
    /// sealed command.
    /// </summary>
    private static Contract.ReviewPlanDto WithToolStepDependencies(Contract.ReviewPlanDto plan, string? repositoryPath)
    {
        if (plan.Commands.Any(command => command.LibraryStep is not null)) return plan;
        var revision = plan.PlanCommitSha;
        var commands = Contract.ReviewToolStepDependencies.Mark(plan.Commands,
            path => string.IsNullOrWhiteSpace(repositoryPath) || string.IsNullOrWhiteSpace(revision)
                ? null
                : Git(repositoryPath, "show", $"{revision}:{path}"));
        return ReferenceEquals(commands, plan.Commands) ? plan : plan with { Commands = commands };
    }

    /// <summary>
    /// AGT-3428: the review states at its start that no check can verify this
    /// delivery, instead of passing and leaving the merge to find out. A plan
    /// that runs any build, test or lint command, a deferred batch gate, a
    /// docs-only or no-change result, and a delivery that adds the definition
    /// itself are left alone.
    /// </summary>
    private Contract.ReviewPlanDto WithVerifyDefinition(
        TaskInfo? task,
        Contract.ReviewPlanDto plan,
        string? repositoryPath,
        BuildProfile? profile,
        IReadOnlyList<string>? changedPaths)
    {
        if (task is null || TaskModes.IsReportOnly(task.Mode) || TaskModes.IsConcept(task.Mode)
            || plan.BuildTestDeferredToBatch || string.IsNullOrWhiteSpace(repositoryPath)
            || plan.Commands.Any(command => command.Aspect is "build-tests" or "lint" or "review-verification"))
            return plan;
        var report = VerifyDefinitionPolicy.Inspect(repositoryPath, profile);
        if (!report.IsMissing) return plan;
        if (changedPaths is { Count: 0 } || DocsOnlyDeliveryPolicy.IsDocsOnly(changedPaths)
            || changedPaths?.Any(path => string.Equals(path.Replace('\\', '/'),
                Contract.ProjectPreparationPaths.Definition, StringComparison.Ordinal)) == true)
            return plan;
        _logger?.LogWarning(
            "remote-review-plan-verify-definition-missing task={TaskKey} repository={Repository}",
            string.IsNullOrWhiteSpace(task.TaskKey) ? task.Id : task.TaskKey, repositoryPath);
        return plan with
        {
            VerifyDefinitionMissing = report.Message,
            SkippedAspects = [.. plan.SkippedAspects ?? [],
                new Contract.ReviewSkippedAspectDto("build-tests", VerifyDefinitionPolicy.Summary)],
        };
    }

    private (IReadOnlyList<string>? Paths, string? Base, bool DocsOnly, bool Reverify) ResolveReviewPaths(
        TaskInfo? task, string? repositoryPath, string? branch, string? published,
        string? resultSha, string? runBase, string? resultRef, IReadOnlyList<string>? changedFiles)
    {
        var integrationRef = published ?? branch;
        IReadOnlyList<string>? OrdinaryPaths() =>
            changedFiles ?? (_git is null || repositoryPath is null || integrationRef is null
                || string.IsNullOrWhiteSpace(resultRef) ? null
                : _git.ChangedPathsAgainstMergeBase(repositoryPath, integrationRef, resultRef));
        if (task is null || TaskModes.Normalize(task.Mode) is not (TaskModes.Coding or TaskModes.Concept)
            || _git is null || repositoryPath is null || branch is null || integrationRef is null
            || !ReviewSubjectStore.IsValidResultSha(resultSha))
            return (OrdinaryPaths(), null, false, false);

        if (TaskModes.IsConcept(task.Mode))
        {
            var (paths, diffBase) = ConceptDeliveryDiff.Read(
                _git, repositoryPath, branch, resultSha!, runBase, published);
            return (paths, diffBase, false, false);
        }

        var deliveryBase = _git.GetMergeBase(repositoryPath, integrationRef, resultSha!);
        var fullPaths = deliveryBase is null ? null
            : _git.ChangedPathsAgainstMergeBase(repositoryPath, deliveryBase, resultSha!);
        if (fullPaths is { Count: > 0 })
            return (fullPaths, deliveryBase, DocsOnlyDeliveryPolicy.IsDocsOnly(fullPaths), false);
        if (fullPaths is { Count: 0 } && !string.IsNullOrWhiteSpace(resultRef)
            && RedeliveryVerificationScope(_git, task, repositoryPath, integrationRef, resultSha!) is { } reviewed)
            return (reviewed.Paths, reviewed.Base, false, true);

        // A pickup diff can omit changes from earlier rounds. It cannot
        // establish a docs-only or contained delivery if the full diff failed.
        var ordinaryPaths = OrdinaryPaths();
        if (fullPaths is null && (ordinaryPaths is { Count: 0 } || DocsOnlyDeliveryPolicy.IsDocsOnly(ordinaryPaths)))
            return (null, null, false, false);
        return (ordinaryPaths, fullPaths is null ? null : deliveryBase, false, false);
    }

    private Contract.ReviewPlanDto BuildPlan(
        TaskInfo? task,
        string? repositoryPath,
        ProjectSettings? projectSettings,
        string? integrationRef,
        string? resultSha,
        string? resultRef,
        IReadOnlyList<string>? changedPaths,
        string? deliveryBase,
        bool docsOnly,
        bool reverify,
        IReadOnlyList<string>? changedFiles,
        ReviewBaseChecks.InventorySnapshot? inventory, bool resumingHold, List<ReviewBaseChecks.Warning> warnings)
    {
        var fastCoding = task is not null && TaskModes.Normalize(task.Mode) == TaskModes.Coding
            && projectSettings is not null && TestingStrategies.Resolve(projectSettings) == TestingStrategies.Fast;
        Contract.ReviewTestSelectionDto[]? requiredTests = null;
        var snapshotPlan = inventory is null ? null
            : VerifyCommandPlanner.Plan(repositoryPath!, projectSettings?.BuildProfile, inventory.ProjectDefinition);
        StagedVerifyPlan SelectFixedChecks(string repository, VerifyPlan declared, StagedVerifyPlan selection)
        {
            var selected = FixedReviewSelection(task!, repository, declared, selection, changedPaths, resultSha,
                deliveryBase, inventory, resumingHold, warnings);
            requiredTests = selected.Commands.Select(command => command.RequiredTests)
                .OfType<Contract.ReviewTestSelectionDto>().ToArray();
            return selected;
        }

        StagedVerifyPlan KeepRoutineTests(string repository, VerifyPlan declared, StagedVerifyPlan selection)
        {
            // A repository with a fixed review inventory has opted into a bounded
            // review and post-merge routine coverage. Other repositories need a
            // runnable test command even when class or package selection is empty.
            if (inventory is not null || docsOnly
                || selection.Commands.Any(command => command.Kind == VerifyCommandKind.Test)
                || !declared.Commands.Any(command => command.Kind == VerifyCommandKind.Test))
                return selection;

            var full = TestSelectionPlanner.Plan(repository, declared, changedPaths,
                projectSettings!.TestExecution, TaskStates.AutoReview, TestExecutionLevels.Full);
            return DeterministicTestScope.WithDigest(full with
            {
                Commands = selection.Commands.Concat(full.Commands.Where(command =>
                    command.Kind == VerifyCommandKind.Test)).ToArray(),
                Audit = full.Audit with
                {
                    Reasons = [.. selection.Audit.Reasons, "Review found no matching test command; runs the full declared test inventory."],
                },
            });
        }

        Contract.ReviewPlanDto ConfirmFixedChecks(Contract.ReviewPlanDto plan)
        {
            if ((resumingHold && requiredTests is null) || (requiredTests is not null && requiredTests.Any(required =>
                    !plan.Commands.Any(command => command.RequiredTests == required))))
                throw new ReviewPlanInputUnconfirmedException();
            return plan;
        }

        var toolPlan = V1ReviewPlaneEndpoints.FallbackPlan(repositoryPath,
            projectSettings?.BuildProfile, integrationRef, changedPaths, declaredOverride: snapshotPlan) with
        {
            RequireDifferentHostFailureDomain = projectSettings?.RequireDifferentReviewHost == true,
        };
        var ordinaryToolPlan = toolPlan;
        var usesSharedSelection = toolPlan.SuiteSelection is not null;
        // AGT-3698: a concept delivery confined to one docs/<topic>/ Dossier is
        // judged by concept-fit alone. Installing and testing the repository
        // proves nothing about the Dossier and let unrelated tooling block it.
        // All concept deliveries still use the per-delivery merge so Dossier
        // placement and review run before sight review (AGT-3696).
        var conceptDossier = task is not null && TaskModes.IsConcept(task.Mode)
            ? ConceptWorkbenchContract.SingleDossierDirectory(changedPaths,
                ConceptIndex.ReadDiff(_git, repositoryPath, deliveryBase ?? integrationRef, resultSha ?? resultRef, changedPaths))
            : null;
        var deferralDisabledReason = conceptDossier is not null
            ? ConceptDossierSkipReason(conceptDossier)
            : reverify ? "This delivery repeats the card's reviewed change and needs fresh build and test evidence."
            : BatchDeferralBlocker(
                projectSettings?.BatchGate.Enabled == true,
                projectSettings is not null
                && PostMergeModeService.Effective(_postMergeMode, task?.ProjectName ?? string.Empty, projectSettings)
                    == IntegrationTestModes.PostMerge,
                task is null || TaskModes.IsReportOnly(task.Mode),
                projectSettings?.BatchGate.EffectiveScope, changedPaths, resultRef, resultSha,
                concept: task is not null && TaskModes.IsConcept(task.Mode));
        var deferBuildTest = deferralDisabledReason is null;
        var noChange = IsNoChangeResult(changedPaths, resultSha, resultRef);
        // The base checkout cannot answer for a document this delivery adds or
        // deletes. Without a delivery base the paths can miss earlier rounds.
        var buildScope = fastCoding && !docsOnly && deliveryBase is not null && !string.IsNullOrWhiteSpace(repositoryPath)
            ? BuildCommandScope.TrySelect(repositoryPath,
                snapshotPlan ?? VerifyCommandPlanner.Plan(repositoryPath, projectSettings!.BuildProfile), changedPaths,
                path => _git!.FileExistsAtCommit(repositoryPath, resultSha!, path))
            : null;
        string? testLevel = null;
        string? selectionDigest = null;
        if (deferBuildTest)
        {
            var options = projectSettings!.BatchGate;
            var selectionRepo = repositoryPath ?? string.Empty;
            // Selection reads the existing checkout's command inventory. A
            // test-project content item cannot change the verify commands;
            // all other inventory edits still require the per-card gate.
            var inventoryPaths = changedFiles is { Count: > 0 }
                ? changedPaths!.Union(changedFiles, StringComparer.Ordinal).ToArray() : changedPaths!;
            deferralDisabledReason = InventoryDeferralReason(selectionRepo,
                integrationRef, resultSha, inventoryPaths);
            if (deferralDisabledReason is not null)
                deferBuildTest = false;
            if (deferBuildTest)
            {
                    var verify = snapshotPlan ?? VerifyCommandPlanner.Plan(selectionRepo, projectSettings.BuildProfile);
                    var level = DocsOnlyDeliveryPolicy.IsDocsOnly(changedPaths)
                        || options.ReviewTestLevel == "build-only"
                            ? TestExecutionLevels.BuildOnly : TestExecutionLevels.WorkPackage;
                    // AGT-3085: the deferred plan alone selects .NET test classes
                    // by reference to the changed types; the batch gate's Full
                    // run on the combined candidate covers what that misses.
                    var selection = ProjectAffectedVerifyPlanner.TryPlan(selectionRepo, verify, changedPaths,
                        "remote-review", TestExecutionLevels.WorkPackage)
                        ?? TestSelectionPlanner.Plan(selectionRepo,
                            verify, changedPaths, projectSettings.TestExecution, "remote-review", level,
                            ReferenceSelection(selectionRepo, resultSha!));
                    if (usesSharedSelection) level = selection.Audit.Level;
                    LogReferenceSelection(task!, selection.Audit);
                    if (UsesFixedReviewChecks(projectSettings))
                    {
                        selection = SelectFixedChecks(selectionRepo, verify, selection);
                        level = selection.Audit.Level;
                    }
                    var selected = selection.Commands.Where(command =>
                        command.Kind != VerifyCommandKind.Test || command.BlocksWorkPackage).ToArray();
                    if (selection.Audit.Level == TestExecutionLevels.Full
                        || selection.Audit.FullSuiteRequired
                        || selection.Audit.UnmappedSourceDirectories.Count > 0
                        || (level == TestExecutionLevels.WorkPackage
                            && !selected.Any(command => command.Kind == VerifyCommandKind.Test)))
                    {
                        deferBuildTest = false;
                        deferralDisabledReason = selection.Audit.FullSuiteRequired
                            ? "Test selection requires the full suite."
                            : selection.Audit.UnmappedSourceDirectories.Count > 0
                                ? "Test selection found source directories without a test mapping."
                                : "Test selection found no class-filtered test command for this work package.";
                    }
                    else
                    {
                        toolPlan = V1ReviewPlaneEndpoints.FallbackPlan(selectionRepo,
                            projectSettings.BuildProfile, integrationRef, changedPaths,
                            verify with { Commands = selected }, DotNetReviewReasons(selection), snapshotPlan,
                            // The batch gate, not the scoped integration step, follows this review.
                            buildScope, integrationRunsReleaseCheck: false,
                            dotNetImpactedTests: selection.Audit.ImpactedTests) with
                        {
                            BuildTestDeferredToBatch = true,
                        };
                        toolPlan = toolPlan with
                        {
                            Commands = toolPlan.Commands.Select(command =>
                                command.Aspect == "build-tests"
                                    ? command with { Aspect = "review-verification" }
                                    : command).ToArray(),
                        };
                        testLevel = level;
                        selectionDigest = fastCoding && selection.Audit.Digest is not null
                            ? selection.Audit.Digest : Convert.ToHexStringLower(SHA256.HashData(
                            Encoding.UTF8.GetBytes(string.Join("\n", level,
                                string.Join("\n", changedPaths ?? []),
                                string.Join("\n", selected.Select(command =>
                                    $"{command.Kind}:{command.WorkingSubdir}:{command.Command}"))))));
                    }
            }
        }
        // A repeated delivery can be contained already, so no merge is certain to
        // follow. Before the merge, a shared selection map picks the integration
        // builds itself; only the post-merge compile check uses the build scope.
        var integrationRunsReleaseCheck = buildScope is not null && !reverify
            && (!usesSharedSelection
                || PostMergeModeService.Effective(_postMergeMode, task!.ProjectName, projectSettings!)
                    == IntegrationTestModes.PostMerge)
            && PreDevelopBuildGate.AppliesTo(projectSettings!.BuildProfile, changedPaths, repositoryPath);
        // AGT-3310: testing.perCard: affected runs tier T1 per card. Full keeps
        // the plan above byte for byte; so does a T1 scope that falls back.
        // AGT-3965: perCard is derived from testing.strategy; only strict is full.
        var perCardApplied = false;
        if (!deferBuildTest && !noChange && conceptDossier is null
            && task is not null && !TaskModes.IsReportOnly(task.Mode)
            && projectSettings is not null
            && (usesSharedSelection || PerCardTestModes.Resolve(projectSettings) == PerCardTestModes.Affected)
            && changedPaths is { Count: > 0 } && !string.IsNullOrWhiteSpace(repositoryPath)
            && ReviewSubjectStore.IsValidResultSha(resultSha))
        {
            var verify = snapshotPlan ?? VerifyCommandPlanner.Plan(repositoryPath, projectSettings!.BuildProfile);
            var selection = PerCardVerifyPlanner.Plan(repositoryPath, verify, changedPaths, null,
                projectSettings.TestExecution, ReferenceSelection(repositoryPath, resultSha!));
            LogReferenceSelection(task, selection.Audit);
            _logger?.LogInformation(
                "remote-review-plan-per-card task={TaskKey} selector={Selector} full={Full} mapDigest={MapDigest} selection={Digest} reasons={Reasons}",
                string.IsNullOrWhiteSpace(task.TaskKey) ? task.Id : task.TaskKey, selection.Audit.Selector,
                selection.Audit.FullSuiteRequired, selection.Audit.ProjectMapDigest, selection.Audit.Digest,
                string.Join(" | ", selection.Audit.Reasons));
            if (!selection.Audit.FullSuiteRequired || usesSharedSelection)
            {
                if (!usesSharedSelection && (inventory is not null || docsOnly)
                    && TestingStrategies.Resolve(projectSettings) == TestingStrategies.Fast)
                {
                    // A folder mapping can select a declared .NET command verbatim,
                    // even when that command targets a specific class or trait.
                    var fullCommands = verify.Commands.Where(command => command.Kind == VerifyCommandKind.Test
                            && (!GateFlakyRerunPolicy.IsTargetableDotNetTest(command.Command)
                                || ReviewBaseChecks.HasWholeProjectFilter(command.Command)))
                        .Select(command => (command.Command, command.WorkingSubdir, command.Shell)).ToHashSet();
                    var omitted = selection.Commands.Where(command => command.Kind == VerifyCommandKind.Test
                        && fullCommands.Contains((command.Command, command.WorkingSubdir, command.Shell))).ToArray();
                    if (omitted.Length > 0)
                        selection = DeterministicTestScope.WithDigest(selection with
                        {
                            Commands = selection.Commands.Except(omitted).ToArray(),
                            Audit = selection.Audit with
                            {
                                SelectedCommands = selection.Audit.SelectedCommands.Except(omitted.Select(TestSelectionPlanner.Describe)).ToArray(),
                                OmittedTestCommands = selection.Audit.OmittedTestCommands.Concat(omitted.Select(TestSelectionPlanner.Describe)).Distinct().ToArray(),
                                Reasons = [.. selection.Audit.Reasons, "fast: unchanged full test commands run after integration"],
                            },
                        });
                }
                if (UsesFixedReviewChecks(projectSettings))
                    selection = SelectFixedChecks(repositoryPath, verify, selection);
                selection = KeepRoutineTests(repositoryPath, verify, selection);
                toolPlan = V1ReviewPlaneEndpoints.FallbackPlan(repositoryPath, projectSettings.BuildProfile,
                    integrationRef, changedPaths, verify with { Commands = selection.Commands }, DotNetReviewReasons(selection),
                    snapshotPlan, buildScope, integrationRunsReleaseCheck,
                    dotNetImpactedTests: selection.Audit.ImpactedTests) with
                {
                    RequireDifferentHostFailureDomain = projectSettings.RequireDifferentReviewHost == true,
                };
                testLevel = selection.Audit.Level;
                selectionDigest = selection.Audit.Digest;
                perCardApplied = true;
            }
        }
        // Try fixed and changed-test checks before falling back to the full
        // routine inventory for a repository without a fixed review declaration.
        if (!deferBuildTest && !noChange && conceptDossier is null
            && task is not null && !TaskModes.IsReportOnly(task.Mode)
            && projectSettings is not null
            && TestingStrategies.Resolve(projectSettings) == TestingStrategies.Fast
            && !string.IsNullOrWhiteSpace(repositoryPath))
        {
            if (!perCardApplied)
            {
                var verify = snapshotPlan ?? VerifyCommandPlanner.Plan(repositoryPath, projectSettings.BuildProfile);
                var selection = DeterministicTestScope.WithDigest(TestSelectionPlanner.Plan(
                    repositoryPath, verify, changedPaths, projectSettings.TestExecution,
                    TaskStates.AutoReview, TestExecutionLevels.BuildOnly));
                selection = SelectFixedChecks(repositoryPath, verify, selection);
                selection = KeepRoutineTests(repositoryPath, verify, selection);
                toolPlan = V1ReviewPlaneEndpoints.FallbackPlan(repositoryPath, projectSettings.BuildProfile,
                    integrationRef, changedPaths, verify with { Commands = selection.Commands }, DotNetReviewReasons(selection),
                    snapshotPlan, buildScope, integrationRunsReleaseCheck,
                    dotNetImpactedTests: selection.Audit.ImpactedTests) with
                {
                    RequireDifferentHostFailureDomain = projectSettings.RequireDifferentReviewHost == true,
                };
                testLevel = selection.Audit.Level;
                selectionDigest = selection.Audit.Digest;
                perCardApplied = true;
            }
            ordinaryToolPlan = toolPlan;
        }
        if (task is null || TaskModes.IsReportOnly(task.Mode))
            return ConfirmFixedChecks(toolPlan);

        var settings = PipelineTypeSettings.ForTask(projectSettings, task);
        var pipeline = PipelineCatalogue.ForTask(task);
        var configured = ConfiguredAspectIds();
        var condition = new PipelineStepConditionContext
        {
            ExitCode = 0,
            TaskType = task.TaskType,
            Tags = task.Tags,
        };
        var inputs = Inputs(task);
        var design = LocalVisualScreenshotEvidence.ReadDesign(task.FolderPath);
        // AGT-3420: the default aspect model belongs to the review CLI in use.
        var hostDefault = ReviewAspectModelPolicy.ResolveHost(_configuration);
        if (hostDefault.Fault is not null)
            _logger?.LogError(
                "remote-review-plan-model-pair-rejected task={TaskKey} setting={Setting} cli={Cli} model={Model}: {Fault}",
                string.IsNullOrWhiteSpace(task.TaskKey) ? task.Id : task.TaskKey,
                ReviewAspectModelPolicy.ModelSetting, hostDefault.CliType, hostDefault.Model, hostDefault.Fault);

        var commands = conceptDossier is null ? toolPlan.Commands.ToList() : [];
        var skipped = new List<Contract.ReviewSkippedAspectDto>();
        if (conceptDossier is not null)
        {
            skipped.AddRange(toolPlan.Commands.Select(command => command.Aspect)
                .Prepend("build-tests")
                .Where(aspect => aspect != "completion")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(aspect => new Contract.ReviewSkippedAspectDto(
                    aspect, ConceptDossierSkipReason(conceptDossier))));
            _logger?.LogInformation(
                "remote-review-plan-concept-dossier task={TaskKey} dossier={Dossier} skipped={Skipped}",
                string.IsNullOrWhiteSpace(task.TaskKey) ? task.Id : task.TaskKey, conceptDossier,
                string.Join(",", skipped.Select(item => item.Aspect)));
        }
        if (noChange)
        {
            static bool Skipped(Contract.ReviewCommandDto command)
                => SkippableToolAspects.Contains(command.Aspect, StringComparer.OrdinalIgnoreCase);
            skipped.AddRange(commands.Where(Skipped)
                .Select(command => command.Aspect)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(aspect => new Contract.ReviewSkippedAspectDto(
                    aspect, NoChangeSkipReason(integrationRef))));
            commands.RemoveAll(Skipped);
        }
        var isConcept = TaskModes.IsConcept(task.Mode);
        var reviewPaths = reverify ? [] : changedPaths;
        PipelineStep[] aspectSteps = isConcept
            ? [PipelineCatalogue.RemoteConceptFitStep]
            : pipeline.Post.Where(step => step.Kind == StepKind.Aspect).ToArray();
        var documentationReview = docsOnly && configured.Contains(Contract.ContentVerdictPolicy.RequirementFit)
            && aspectSteps.Any(step => step.Id == $"aspect-{Contract.ContentVerdictPolicy.RequirementFit}"
                && PipelineStepConfigResolver.ShouldRun(settings, step, condition)
                && string.IsNullOrWhiteSpace(PipelineStepConfigResolver.ResolvePrompt(settings, step.Id))
                && PipelineStepConfigResolver.Lookup(settings, step.Id)?.NonBlockingReviewer is null);
        // AGT-4771: a delivery whose full diff is documentation only cannot
        // change a build, test or lint signal; the same rule integrates it
        // through the light gate. Its review installed dependencies and built
        // the solution before the one low-effort documentation-fit reviewer
        // ran, the larger part of a docs-only card's review time. Those tool
        // commands and the preparation are dropped. Fail closed: a plan whose
        // command carries required tests, or whose declared impact map selects
        // a suite for these paths (a project's own docs check), keeps its
        // tools, and a mixed or unknown diff never sets documentationReview.
        var documentationToolsSkipped = documentationReview
            && toolPlan.SuiteSelection?.SelectedSuites is not { Count: > 0 }
            && !commands.Any(command => command.RequiredTests is not null);
        if (documentationToolsSkipped)
        {
            static bool Skipped(Contract.ReviewCommandDto command)
                => SkippableToolAspects.Contains(command.Aspect, StringComparer.OrdinalIgnoreCase);
            skipped.AddRange(commands.Where(Skipped)
                .Select(command => command.Aspect)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(aspect => new Contract.ReviewSkippedAspectDto(aspect, DocumentationOnlyToolSkipReason)));
            commands.RemoveAll(Skipped);
        }
        foreach (var step in aspectSteps)
        {
            var aspectId = step.Id.StartsWith("aspect-", StringComparison.OrdinalIgnoreCase)
                ? step.Id["aspect-".Length..]
                : step.Id;
            if (documentationReview && aspectId != Contract.ContentVerdictPolicy.RequirementFit)
            {
                skipped.Add(new(aspectId, "The documentation-only requirement-fit review covers this delivery."));
                continue;
            }
            if (aspectId == "visual-review" && design is null && reviewPaths is not null
                && !Contract.VisualReviewEvidence.IsFrontendVisualChange(reviewPaths))
            {
                skipped.Add(new(aspectId, "No frontend template or style changed."));
                continue;
            }
            if (!isConcept && !configured.Contains(aspectId))
            {
                skipped.Add(new(aspectId, "Not selected by ReviewDecisionOrchestrator:AspectRunners."));
                continue;
            }
            if (!PipelineStepConfigResolver.ShouldRun(settings, step, condition))
            {
                var configuredCondition = PipelineStepConfigResolver.ResolveCondition(settings, step);
                var reason = !PipelineStepConfigResolver.IsEnabled(settings, step)
                    ? "Disabled by the project pipeline-step setting."
                    : $"Project pipeline-step condition '{configuredCondition?.When ?? "unknown"}'"
                      + (string.IsNullOrWhiteSpace(configuredCondition?.Value)
                          ? string.Empty : $" = '{configuredCondition.Value}'")
                      + " did not match this card.";
                skipped.Add(new(aspectId, reason));
                continue;
            }
            var definition = isConcept
                ? ConceptFitDefinition
                : documentationReview ? DocumentationFitDefinition : AspectRunnerService.Catalogue[aspectId];

            var (choice, thinking, _) = ReviewAspectModelPolicy.ResolveRemoteRoute(hostDefault, settings, step);
            if (choice.Fault is not null)
                _logger?.LogWarning(
                    "remote-review-plan-model-pair-fallback task={TaskKey} step={StepId} cli={Cli} model={Model}: {Fault}",
                    string.IsNullOrWhiteSpace(task.TaskKey) ? task.Id : task.TaskKey,
                    step.Id, choice.CliType, choice.Model, choice.Fault);
            var dossier = isConcept ? ConceptDossierReviewMaterial.Render(task.FolderPath, conceptDossier) : null;
            var promptOverride = PipelineStepConfigResolver.ResolvePrompt(settings, step.Id);
            if (documentationReview)
                thinking = ModelMetadataRegistry.ResolveThinkingLevel(choice.CliType, choice.Model, "low");
            var primary = BuildReviewer(step.Id, choice.CliType, choice.Model, thinking);
            if (!isConcept && PipelineStepConfigResolver.Lookup(settings, step.Id)?.NonBlockingReviewer is { } reviewer)
            {
                primary = primary with
                {
                    NonBlockingReviewer = BuildReviewer(step.Id + "-non-blocking", reviewer.CliType,
                        reviewer.Model, ModelMetadataRegistry.ResolveThinkingLevel(
                            reviewer.CliType, reviewer.Model, reviewer.ThinkingLevel)),
                };
            }
            Contract.ReviewFindingVerifierRoute? verifier = null;
            var verifierStep = PipelineCatalogue.CodeQualityVerifierStep;
            if (step.Id == PipelineCatalogue.CodeQualityFinderStepId
                && PipelineStepConfigResolver.IsEnabled(settings, verifierStep))
            {
                var (route, effort, _) = ReviewAspectModelPolicy.ResolveRemoteRoute(hostDefault, settings, verifierStep);
                verifier = new(route.CliType, route.Model, effort,
                    PipelineStepConfigResolver.ShouldRun(settings, verifierStep, condition));
            }
            commands.Add(primary with { FindingVerifier = verifier });

            Contract.ReviewCommandDto BuildReviewer(string stepId, string cli, string model, string? level)
            {
                var prompt = _aspects.BuildAspectPrompt(definition, inputs, model, promptOverride,
                    step.Id, isConcept ? new Dictionary<string, string?> { ["dossier_material"] = dossier } : null);
                if (dossier is not null && !prompt.Contains(dossier, StringComparison.Ordinal))
                    prompt += "\n\n## Dossier files\n\n" + dossier;
                if (!isConcept && !documentationReview)
                    prompt = ReviewAspectCachePrompt.ComposeStock(prompt, inputs, cli, aspectId, promptOverride);
                var budget = ReviewAspectTimeoutPolicy.Derive(cli, model, level,
                    Contract.ReviewAspectBudgetPolicy.MaterialCharacters(prompt), _configuration);
                return new Contract.ReviewCommandDto(stepId, aspectId, cli, [],
                    TimeoutSeconds: budget.Seconds, ExecutionKind: Contract.ReviewCommandKinds.AgentAspect,
                    Prompt: prompt, CliType: cli, Model: model, ThinkingLevel: level);
            }
        }

        var deepDecision = isConcept || documentationReview ? null : DecideDeepReview(task, inputs.TaskBody, projectSettings,
            reviewPaths,
            noChange || reverify ? 0 : _git is null || string.IsNullOrWhiteSpace(repositoryPath)
                || string.IsNullOrWhiteSpace(integrationRef) || !ReviewSubjectStore.IsValidResultSha(resultSha)
                    ? -1 : _git.ChangedLinesAgainstMergeBase(repositoryPath, integrationRef, resultSha!) ?? -1,
            resultSha ?? string.Empty);
        if (deepDecision is { Dispatched: true })
        {
            var prompt = _aspects.BuildAspectPrompt(DeepReviewDefinition, inputs, deepDecision.Model,
                pipelineStepId: "post-deep-review",
                extraValues: new Dictionary<string, string?>
                {
                    ["decision_receipt"] = deepDecision.ReceiptId,
                    ["acceptance_scope_json"] = JsonSerializer.Serialize(inputs.AcceptanceScope),
                    ["task_body_json"] = JsonSerializer.Serialize(inputs.TaskBody),
                    ["results_inventory_json"] = JsonSerializer.Serialize(inputs.ResultsInventory),
                    ["earlier_deep_findings_json"] = JsonSerializer.Serialize(
                        AgentStudio.Review.ReviewProjectionReader.Read(task, [], null).Attempts
                            .SelectMany(attempt => attempt.Aspects
                                .Where(aspect => string.Equals(aspect.Aspect, "deep-review", StringComparison.OrdinalIgnoreCase)
                                    && Contract.ReviewGradingPolicy.IsBlockingToken(aspect.Status))
                                .Select(aspect => new { attempt.AttemptId, aspect.Status, aspect.Summary }))
                            .Take(2).ToArray()),
                });
            var reviewCli = deepDecision.Model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase)
                ? "claude" : "codex";
            var budget = ReviewAspectTimeoutPolicy.Derive(reviewCli, deepDecision.Model,
                deepDecision.ThinkingLevel, Contract.ReviewAspectBudgetPolicy.MaterialCharacters(prompt),
                _configuration);
            commands.Add(new Contract.ReviewCommandDto(
                "post-deep-review", "deep-review", reviewCli, [],
                TimeoutSeconds: budget.Seconds,
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect,
                Prompt: prompt, CliType: reviewCli, Model: deepDecision.Model,
                ThinkingLevel: deepDecision.ThinkingLevel));
        }
        else if (deepDecision is { Mode: DeepReviewPolicy.Active })
            skipped.Add(new("deep-review", $"{deepDecision.Mode} decision {deepDecision.ReceiptId}: "
                + string.Join(", ", deepDecision.Grounds)));

        var hasModelReview = commands.Any(command =>
            Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind));
        if (deferBuildTest && !hasModelReview)
        {
            if (toolPlan.Commands.Any(command => command.RequiredTests is not null))
            {
                commands = toolPlan.Commands.Select(command => command.Aspect == "review-verification"
                    ? command with { Aspect = "build-tests" } : command).ToList();
                ordinaryToolPlan = toolPlan;
                perCardApplied = true;
            }
            else
            {
                commands = ordinaryToolPlan.Commands.ToList();
                toolPlan = toolPlan with { SuiteSelection = ordinaryToolPlan.SuiteSelection };
            }
            deferralDisabledReason = "No model review is planned for this delivery.";
        }
        // A disabled concept-fit leaves a Dossier plan without commands; the
        // concept policy then fails the review for the missing aspect.
        if (conceptDossier is not null && commands.Count == 0)
            commands.Add(V1ReviewPlaneEndpoints.CompletionOnlyCommand());
        if (noChange)
        {
            if (commands.Count == 0)
                commands.Add(V1ReviewPlaneEndpoints.CompletionOnlyCommand());
            _logger?.LogInformation(
                "remote-review-plan-no-change task={TaskKey} resultSha={ResultSha} integrationRef={IntegrationRef}",
                string.IsNullOrWhiteSpace(task.TaskKey) ? task.Id : task.TaskKey, resultSha, integrationRef);
        }

        var plan = toolPlan with
        {
            Commands = commands,
            DesignReference = design is null ? null : design with
            {
                TaskKey = string.IsNullOrWhiteSpace(task.TaskKey) ? task.Id : task.TaskKey,
            },
            Preparation = noChange || conceptDossier is not null || documentationToolsSkipped
                ? []
                : deferBuildTest && !hasModelReview
                    ? ordinaryToolPlan.Preparation : toolPlan.Preparation,
            BuildTestDeferredToBatch = deferBuildTest && hasModelReview,
            BuildTestDeferralDisabledReason = !deferBuildTest || !hasModelReview
                ? deferralDisabledReason : null,
            TestLevel = (deferBuildTest && hasModelReview) || perCardApplied ? testLevel : null,
            TestSelectionDigest = (deferBuildTest && hasModelReview) || perCardApplied ? selectionDigest : null,
            RequiredAspects = commands
                .Select(command => command.Aspect)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            BriefSha256 = isConcept ? BriefVersionStore.ReadCurrent(task.FolderPath)
                : BriefVersionStore.ReadOrCreate(task.FolderPath),
            SkippedAspects = skipped,
            TaskMode = isConcept ? TaskModes.Concept : null,
            DeepReviewDecision = deepDecision is null ? null : new Contract.DeepReviewDecisionDto(
                deepDecision.ReceiptId, deepDecision.Mode, deepDecision.Selected,
                deepDecision.Dispatched, deepDecision.Model, deepDecision.ThinkingLevel,
                deepDecision.Grounds, deepDecision.RuleVersionId),
        };
        if (isConcept || documentationReview) return ConfirmFixedChecks(plan);
        var requireFullReview = false;
        if (ReviewConcernRoundStore.Read(task.FolderPath) is { StillOpen: true, PreviousVerdicts.Count: > 0 }
            && _observations is not null)
        {
            try
            {
                var cohorts = _observations.Project(task.ProjectName, task.WatchPath).ByModelAndReasoning
                    .Where(row => plan.Commands.Any(command =>
                        Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind)
                        && string.Equals(AgentStudio.Tokens.ModelIdentity.StoredId(command.Model),
                            row.Model, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(command.ThinkingLevel ?? "unknown",
                            row.ReasoningLevel, StringComparison.OrdinalIgnoreCase)))
                    .ToArray();
                requireFullReview = ReviewObservationPolicy.RequireFullReview(cohorts);
            }
            catch (Exception ex)
            {
                SilentCatch.Note(ex, "RemoteReviewPlanBuilder: observation lookup unavailable; use scoped review");
            }
        }
        plan = ApplyScopedReview(
                plan,
                task,
                repositoryPath,
                projectSettings,
                integrationRef,
                resultSha,
                requireFullReview);
        plan = ApplyEquivalentDeliveryReview(plan, task, repositoryPath, integrationRef, resultSha);
        plan = ApplyMergeOnlyRoundReview(plan, task, repositoryPath, projectSettings, integrationRef,
            resultSha, requireFullReview);
        // A scoped review drops carried-over agent commands. A no-change plan
        // has no tool command left to keep it non-empty, so it falls back to
        // the completion-only command the Task Server can admit.
        return ConfirmFixedChecks(noChange && plan.Commands.Count == 0
            ? plan with
            {
                Commands = [V1ReviewPlaneEndpoints.CompletionOnlyCommand()],
                RequiredAspects = plan.RequiredAspects
                    .Append("completion")
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
            }
            : plan);
    }

    private static Contract.ReviewPlanDto ApplyEquivalentDeliveryReview(
        Contract.ReviewPlanDto plan, TaskInfo task, string? repositoryPath,
        string? integrationRef, string? resultSha)
    {
        if (plan.CarriedVerdicts is { Count: > 0 }
            || string.IsNullOrWhiteSpace(repositoryPath)
            || string.IsNullOrWhiteSpace(integrationRef)
            || !ReviewSubjectStore.IsValidResultSha(resultSha)
            || string.IsNullOrWhiteSpace(plan.BriefSha256))
            return plan;

        var previous = LatestPassedSettlement(task, plan.BriefSha256);
        if (previous is null) return plan;

        var currentBase = Git(repositoryPath, "merge-base", integrationRef, resultSha!);
        if (!ReviewSubjectStore.IsValidResultSha(currentBase)) return plan;
        var priorDiff = OwnChangeDiff(repositoryPath, previous.Report.Workspace.MergeBaseSha!,
            previous.Report.Workspace.ExpectedResultSha);
        var currentDiff = OwnChangeDiff(repositoryPath, currentBase!, resultSha!);
        if (priorDiff is null || currentDiff is null) return plan;

        var ordinaryEqual = DiffForPaths(priorDiff, OrdinaryPath) == DiffForPaths(currentDiff, OrdinaryPath);
        if (!ordinaryEqual) return plan;
        var evidenceEqual = DiffForPaths(priorDiff, EvidencePath) == DiffForPaths(currentDiff, EvidencePath);
        var carryAspects = evidenceEqual
            ? DefaultAspectIds.Where(id => id != "visual-review").ToArray()
            : ["code-quality", "documentation-impact"];
        var previousVerdicts = previous.Report.Verdicts
            .Where(verdict => string.Equals(verdict.Status, "pass", StringComparison.OrdinalIgnoreCase))
            .GroupBy(verdict => verdict.Aspect, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
        var carry = new List<Contract.ReviewVerdictDto>();
        foreach (var aspect in carryAspects)
        {
            if (!plan.Commands.Any(command => Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind)
                    && command.NonBlockingReviewer is null
                    && string.Equals(command.Aspect, aspect, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (!previousVerdicts.TryGetValue(aspect, out var verdict)) return plan;
            carry.Add(verdict with
            {
                Classification = "carried-over",
                NonBlockingReview = null,
                CarriedOverFrom = previous.AttemptId,
            });
        }
        if (carry.Count == 0) return plan;
        return plan with
        {
            Commands = plan.Commands.Where(command => !carry.Any(verdict =>
                string.Equals(command.Aspect, verdict.Aspect, StringComparison.OrdinalIgnoreCase))).ToArray(),
            CarriedOverFrom = previous.AttemptId,
            CarriedVerdicts = carry,
        };
    }

    private static bool EvidencePath(string path)
        => string.Equals(Path.GetFileName(path), "status.md", StringComparison.OrdinalIgnoreCase)
           || path.StartsWith("results/", StringComparison.OrdinalIgnoreCase)
           || path.Contains("/results/", StringComparison.OrdinalIgnoreCase);

    private static bool OrdinaryPath(string path) => !EvidencePath(path);

    private static Dictionary<string, string>? OwnChangeDiff(string repositoryPath, string baseSha, string resultSha)
    {
        var paths = Git(repositoryPath, "diff", "--name-only", "-z", baseSha, resultSha);
        if (paths is null) return null;
        var diffs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in paths.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var diff = Git(repositoryPath, "diff", "--no-ext-diff", "--no-textconv", "--binary",
                "--unified=0", baseSha, resultSha, "--", path);
            if (diff is null) return null;
            diffs[path] = string.Join('\n', diff.Split('\n')
                .Where(line => !line.StartsWith("index ", StringComparison.Ordinal))
                .Select(line => line.StartsWith("@@ ", StringComparison.Ordinal)
                    ? "@@" : line));
        }
        return diffs;
    }

    private static string DiffForPaths(Dictionary<string, string> diffs, Func<string, bool> predicate)
        => string.Join("\n", diffs.Where(item => predicate(item.Key))
            .OrderBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => item.Key + "\n" + item.Value));

    private DeepReviewDecision DecideDeepReview(TaskInfo task, string taskBody, ProjectSettings? settings,
        IReadOnlyList<string>? changedPaths, int changedLines, string resultSha)
    {
        var ledger = ReviewRoundBudgetStore.Read(task.FolderPath);
        var blocked = ledger.Rounds.SelectMany(round => round.BlockingAspects).ToArray();
        var gateFailures = blocked.Count(aspect => aspect is "build-tests" or "lint" or "review-verification");
        var project = _projects?.FindByIdOrDisplayName(task.ProjectName);
        var ruleSet = project?.WorkspaceId is { } workspaceId && _rules is not null
            ? _rules.EffectiveRules(workspaceId, project.Id) : [];
        var rules = ruleSet.Where(rule => rule.Trigger == DecisionRuleTriggers.DeepReview)
            .OrderBy(rule => rule.Id, StringComparer.Ordinal).ToArray();
        var values = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["review.changed-lines"] = changedLines,
            ["review.previous-blocks"] = blocked.Length,
            ["review.gate-failures"] = gateFailures,
            ["review.delivered-rounds"] = ledger.Delivered,
        };
        var matching = rules.LastOrDefault(rule => values.TryGetValue(rule.FactId, out var value)
            && (rule.WarningThreshold is null
                || int.TryParse(rule.WarningThreshold, out var threshold) && value >= threshold));
        var typedSettings = PipelineTypeSettings.ForTask(settings, task);
        var deepSetting = typedSettings?.PipelineSteps?.GetValueOrDefault("post-deep-review");
        var selectedDeepModel = matching?.Model ?? deepSetting?.Model;
        var selectedDeepThinking = matching?.ThinkingLevel ?? deepSetting?.ThinkingLevel;
        var ruleSelection = matching is null ? (bool?)null
            : matching.CandidateActions.Contains(Contract.DecisionActionKinds.Prepare, StringComparer.Ordinal);
        var critical = _routing?.CorrectnessFloor(task.TaskType, task.Title, taskBody)?.Id == "sol-high"
            || task.Tags.Any(tag => tag.Equals("p0", StringComparison.OrdinalIgnoreCase)
            || tag.Contains("security", StringComparison.OrdinalIgnoreCase)
            || tag.Contains("data-loss", StringComparison.OrdinalIgnoreCase));
        var ruleVersion = project?.WorkspaceId is { } id && _rules is not null
            ? _rules.ActiveVersionId(id, project.Id) ?? _rules.ActiveVersionId(id) : null;
        var preliminaryFacts = new DeepReviewGrounds(task.Id, resultSha,
            critical ? "critical" : "routine", changedPaths ?? [], changedLines,
            task.Model, task.ThinkingLevel, blocked.Length, ledger.Delivered,
            settings?.MaxDeliveredReviewRounds ?? ReviewRoundBudgetPolicy.DefaultMaximumRounds,
            gateFailures, "unknown");
        var preliminary = MonolithTransitionAdapter.DeepReview(preliminaryFacts, DeepReviewPolicy.Shadow,
            ruleVersion, ruleSelection, selectedDeepModel, selectedDeepThinking);
        var reviewCli = preliminary.Model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase)
            ? "claude" : "codex";
        var quota = _quota?.Plan(new QuotaAdmissionRequest(reviewCli, preliminary.Model,
            preliminary.ThinkingLevel, task.ProjectName, 0, "remote-deep-review-plan"));
        var operatorSwitch = _quota?.IsOperatorSwitchActive(reviewCli) == true;
        var quotaState = DeepReviewQuotaState(quota, operatorSwitch);
        return MonolithTransitionAdapter.DeepReview(preliminaryFacts with { QuotaState = quotaState },
            _configuration["DeepReview:Mode"] ?? DeepReviewPolicy.Shadow,
            ruleVersion, ruleSelection, selectedDeepModel, selectedDeepThinking);
    }

    internal static string DeepReviewQuotaState(QuotaAdmissionPlan? plan, bool operatorSwitch)
        => plan is null ? "unknown" : operatorSwitch ? "available"
            : !plan.ShouldLaunch ? "capped"
            : plan.IsFallback ? "unavailable" : "available";

    /// <summary>
    /// Reads unchanged files from the checkout and the delivery's changed paths
    /// from the result commit (one bounded <c>git cat-file --batch</c>). The
    /// identifier index is memoised per test project and checkout HEAD.
    /// </summary>
    private DotNetReferenceSelection ReferenceSelection(string repositoryPath, string resultSha)
        => new()
        {
            Overlay = paths =>
            {
                if (_git is null) return DotNetSourceOverlay.Failed("no git service to read the delivery");
                var read = _git.ReadFilesAtRevision(repositoryPath, resultSha, paths);
                return new DotNetSourceOverlay(read.Files, read.Failure);
            },
            IndexMemo = (testProject, build) => _git is null
                ? build()
                : _git.MemoizeByHead(
                    repositoryPath,
                    $"dotnet-reference-index\n{Path.GetFullPath(repositoryPath)}\n{testProject}",
                    build),
            Time = _time,
        };

    private StagedVerifyPlan FixedReviewSelection(TaskInfo task, string repositoryPath, VerifyPlan verify,
        StagedVerifyPlan selection, IReadOnlyList<string>? changedPaths, string? resultSha, string? deliveryBase,
        ReviewBaseChecks.InventorySnapshot? inventory, bool resumingHold, List<ReviewBaseChecks.Warning> warnings)
    {
        var affected = selection;
        DotNetReferenceSelection? reference = null;
        var coding = TaskModes.Normalize(task.Mode) == TaskModes.Coding;
        if (coding)
        {
            reference = _git is not null && deliveryBase is not null && ReviewSubjectStore.IsValidResultSha(resultSha)
                ? ReferenceSelection(repositoryPath, resultSha!) with
                {
                    BeforeOverlay = paths => ReadDotNetOverlay(repositoryPath, deliveryBase, paths),
                    Overlay = paths => ReadDotNetOverlay(repositoryPath, resultSha!, paths),
                    IndexMemo = (project, _) =>
                        _git.MemoizeByHead(repositoryPath, $"dotnet-review-index\n{deliveryBase}\n{project}",
                            () => DotNetIndexAtBase(repositoryPath, deliveryBase, project)),
                }
                : null;
            var useBudget = _configuration.GetValue<bool>("RemoteReview:UseBudgetedDotNetScope");
            selection = PerCardVerifyPlanner.WithDotNetReviewSelection(repositoryPath, verify, selection,
                deliveryBase is null ? null : changedPaths,
                reference, useBudget, keepWholeProjects: inventory is null);
            var reasons = DotNetReviewReasons(selection);
            if (reasons.Length > 0)
                _logger?.LogInformation(
                    "remote-review-dotnet-selection task={TaskKey} base={BaseSha} result={ResultSha} budgeted={Budgeted} selection={Digest} reasons={Reasons}",
                    task.TaskKey ?? task.Id, deliveryBase, resultSha, useBudget, selection.Audit.Digest,
                    string.Join(" | ", reasons));
        }
        // The checkout may be the integration tip. Ownership and consumer
        // bindings must come from the immutable result, including renamed files.
        var frontendTree = FrontendWorkPackagePlanner.TouchesFrontend(changedPaths)
            ? FrontendTree(repositoryPath, resultSha) : null;
        StagedVerifyPlan selected;
        try
        {
            selected = PerCardVerifyPlanner.WithReviewBase(repositoryPath, verify, selection, changedPaths, frontendTree,
                warnings, _reviewBaseReaderVersion, inventory, resumingHold);
        }
        catch (ReviewPlanReaderIncompatibleException failure)
        {
            _logger?.LogDebug("remote-review-plan-reader-incompatible task={TaskKey} readerVersion={ReaderVersion} detail={Detail}",
                task.TaskKey ?? task.Id, _reviewBaseReaderVersion, failure.Message);
            throw;
        }
        if (coding && _logger?.IsEnabled(LogLevel.Information) == true
            && _configuration.GetValue<bool>("RemoteReview:MeasureDotNetReferenceSelection"))
            MeasureDotNetReview(task, repositoryPath, verify, affected, selected,
                deliveryBase is null ? null : changedPaths, resultSha, deliveryBase, reference);

        if (selected.Commands.Any(command => command.TestScope == ReviewBaseChecks.Scope))
            _logger?.LogInformation(
                "remote-review-fixed-checks task={TaskKey} selection={Digest} selected={Selected} attempted={Attempted} awaitingExecution={AwaitingExecution}",
                task.TaskKey ?? task.Id, selected.Audit.Digest, string.Join(" | ", selected.Audit.SelectedCommands),
                string.Join(" | ", selected.Audit.AttemptedTestCommands),
                string.Join(" | ", selected.Audit.SelectedCommands.Except(selected.Audit.AttemptedTestCommands)));
        if (frontendTree is not null)
            _logger?.LogInformation(
                "remote-review-angular-selection task={TaskKey} result={ResultSha} selection={Digest} reasons={Reasons} selected={Selected} attempted={Attempted}",
                task.TaskKey ?? task.Id, resultSha, selected.Audit.Digest, string.Join(" | ", selected.Audit.Reasons),
                string.Join(" | ", selected.Audit.SelectedCommands), string.Join(" | ", selected.Audit.AttemptedTestCommands));
        return selected;
    }

    private void MeasureDotNetReview(TaskInfo task, string repositoryPath, VerifyPlan verify,
        StagedVerifyPlan affected, StagedVerifyPlan current, IReadOnlyList<string>? paths, string? resultSha,
        string? baseSha, DotNetReferenceSelection? reference)
    {
        try
        {
            var started = Stopwatch.GetTimestamp();
            var issues = new List<string>();
            var applicable = paths is null || DotNetWorkPackagePlanner.TouchesDotNet(paths);
            var candidates = applicable ? PerCardVerifyPlanner.DotNetReviewCandidates(repositoryPath, verify,
                paths, reference, issues) : [];
            var (plan, matches) = applicable
                ? DotNetReviewPilot.Plan(repositoryPath, verify, affected, paths, candidates, issues)
                : (current, []);
            var planningMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var inventories = new Dictionary<string, DotNetTestIndex?>(StringComparer.OrdinalIgnoreCase);
            DotNetTestIndex? Inventory(string project)
            {
                if (reference is null || paths is null || !File.Exists(Path.Combine(repositoryPath, project))) return null;
                if (inventories.TryGetValue(project, out var saved)) return saved;
                try
                {
                    var baseline = reference.IndexMemo!(project, () => DotNetIndexAtBase(repositoryPath, baseSha!, project));
                    var directory = Path.GetDirectoryName(project)?.Replace('\\', '/') ?? "";
                    var prefix = directory.Length == 0 ? "" : directory + "/";
                    var changed = paths.Where(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        && DotNetReferenceSelectionPlanner.IsTestIndexPath(path)).ToArray();
                    var overlay = ReadDotNetOverlay(repositoryPath, resultSha!, changed);
                    if (overlay.Failure is not null || changed.Any(path => !overlay.Files.ContainsKey(path)))
                        return inventories[project] = null;
                    var files = baseline.Files.Values.Where(file => !overlay.Files.ContainsKey(file.Path))
                        .Concat(overlay.Files.Where(file => file.Value is not null)
                            .Select(file => DotNetSourceScanner.Scan(file.Key, file.Value!)));
                    return inventories[project] = new DotNetTestIndex(files)
                    {
                        HasCompleteReviewSources = baseline.HasCompleteReviewSources && !paths.Any(path =>
                            DotNetReviewSource.BuildInputPaths(project).Contains(path, StringComparer.OrdinalIgnoreCase)),
                    };
                }
                catch (Exception ex)
                {
                    SilentCatch.Note(ex, "Remote review: could not index the pinned test cases for measurement");
                    return inventories[project] = null;
                }
            }

            var currentEstimate = DotNetReviewPilot.Count(repositoryPath, current.Commands, Inventory);
            var pilotEstimate = DotNetReviewPilot.Count(repositoryPath, plan.Commands, Inventory);
            var testCommands = plan.Commands.Where(command => command.Kind == VerifyCommandKind.Test
                && GateFlakyRerunPolicy.IsTargetableDotNetTest(command.Command))
                .Select(command => new { command.Command, command.WorkingSubdir, command.TestScope, command.RequiredTests });
            var evidence = JsonSerializer.Serialize(new
            {
                Task = task.TaskKey ?? task.Id, Base = baseSha, Result = resultSha, Applicable = applicable,
                PlanningMs = planningMs, MeasurementMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                Issues = issues, Matches = matches,
                Mandatory = candidates.Select(project => new { project.TestProject, project.MandatoryClasses }),
                Tests = testCommands, Current = currentEstimate, Pilot = pilotEstimate,
            });
            _logger?.LogInformation("remote-review-dotnet-pilot {Evidence}", evidence);
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "Remote review: .NET reference measurement failed");
            _logger?.LogWarning(ex, "remote-review-dotnet-pilot unavailable for {TaskKey} at {ResultSha}",
                task.TaskKey ?? task.Id, resultSha);
        }
    }

    private static string[] DotNetReviewReasons(StagedVerifyPlan selection)
        => selection.Audit.Reasons.Where(reason => reason.StartsWith("fast .NET review", StringComparison.Ordinal)).ToArray();

    private DotNetSourceOverlay ReadDotNetOverlay(string repositoryPath, string revision, IReadOnlyList<string> paths)
    {
        var files = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var chunk in paths.Chunk(GitService.MaxRevisionFileReadPaths))
        {
            var read = _git!.ReadFilesAtRevision(repositoryPath, revision, chunk);
            if (read.Failure is not null) return new(files, read.Failure);
            foreach (var (path, content) in read.Files) files[path] = content;
        }
        return new(files);
    }

    private DotNetTestIndex DotNetIndexAtBase(string repositoryPath, string baseSha, string project)
    {
        var directory = Path.GetDirectoryName(project)?.Replace('\\', '/');
        var listing = Git(repositoryPath, "ls-tree", "-r", "--name-only", "-z", baseSha, "--",
            string.IsNullOrEmpty(directory) ? "." : directory)
            ?? throw new InvalidDataException($"Cannot list .NET test sources at {baseSha} for {project}.");
        var paths = listing.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(DotNetReferenceSelectionPlanner.IsTestIndexPath).ToArray();
        var inputs = DotNetReviewSource.BuildInputPaths(project).ToArray();
        var overlay = ReadDotNetOverlay(repositoryPath, baseSha, [.. paths, .. inputs]);
        if (overlay.Failure is not null)
            throw new InvalidDataException(overlay.Failure);
        return new DotNetTestIndex(paths.Where(path => overlay.Files.GetValueOrDefault(path) is not null)
            .Select(path => DotNetSourceScanner.Scan(path, overlay.Files[path]!)))
        {
            HasCompleteReviewSources = paths.All(path => overlay.Files.GetValueOrDefault(path) is not null)
                && DotNetReviewSource.UsesProjectDirectory(inputs, overlay.Files),
        };
    }

    private IReadOnlyDictionary<string, string> FrontendTree(string repositoryPath, string? resultSha)
    {
        if (_git is null || !ReviewSubjectStore.IsValidResultSha(resultSha))
            throw new InvalidDataException("Angular review selection requires a readable pinned result tree.");
        var listing = Git(repositoryPath, "ls-tree", "-r", "--name-only", "-z", resultSha!, "--", "frontend");
        if (listing is null) throw new InvalidDataException("Cannot list the pinned Angular result tree.");
        var paths = listing.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(FrontendWorkPackagePlanner.IsSourceTreePath).ToArray();
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chunk in paths.Chunk(GitService.MaxRevisionFileReadPaths))
        {
            var read = _git.ReadFilesAtRevision(repositoryPath, resultSha!, chunk);
            if (read.Failure is not null)
                throw new InvalidDataException("Cannot read the pinned Angular result tree: " + read.Failure);
            foreach (var (path, content) in read.Files)
                if (content is not null) files[path] = content;
        }
        return files;
    }

    private void LogReferenceSelection(TaskInfo task, TestSelectionAudit audit)
    {
        if (_logger is null || audit.PlanBuildTime is null) return;
        foreach (var selection in audit.ReferenceSelections)
        {
            _logger.LogInformation(
                "Review test selection for {TaskId}: {Summary}; seed types: {Seeds}",
                task.Id,
                selection.Summary,
                selection.SeedTypes.Count == 0 ? "none" : string.Join(", ", selection.SeedTypes));
        }
        _logger.LogInformation(
            "Review test selection for {TaskId}: plan built in {Milliseconds} ms",
            task.Id,
            (long)audit.PlanBuildTime.Value.TotalMilliseconds);
    }

    private static Contract.ReviewPlanDto ApplyScopedReview(
        Contract.ReviewPlanDto plan,
        TaskInfo task,
        string? repositoryPath,
        ProjectSettings? settings,
        string? integrationRef,
        string? expectedResultSha,
        bool noCarryOver)
    {
        var ledger = ReviewConcernRoundStore.Read(task.FolderPath);
        if (ledger is not { StillOpen: true, PreviousVerdicts.Count: > 0 }
            || string.IsNullOrWhiteSpace(ledger.ReviewedResultSha)
            || string.IsNullOrWhiteSpace(ledger.ReviewedIntegrationTipSha))
            return plan;

        plan = plan with
        {
            ScopedReview = new Contract.ScopedReviewPlanDto(
                !noCarryOver && (settings?.ScopedReviewAfterFinding ?? true),
                ledger.ReviewAttemptId,
                ledger.ReviewedResultSha,
                ledger.ReviewedIntegrationTipSha,
                Math.Max(0, settings?.ScopedReviewMaximumDeltaFiles ?? 20),
                ledger.AspectIds,
                ledger.PreviousVerdicts.Where(verdict =>
                    !string.Equals(verdict.Aspect, "deep-review", StringComparison.OrdinalIgnoreCase)).ToArray()),
        };
        // Freeze the code-quality recheck before deciding which aspects can carry
        // over. Admission and checkpoint recovery then see the same contract.
        if (ledger.AspectIds.Any(Contract.CodeQualityReviewPolicy.IsCodeQuality)
            && ledger.PreviousVerdicts.LastOrDefault(verdict =>
                Contract.CodeQualityReviewPolicy.IsCodeQuality(verdict.Aspect)) is { } previousQuality)
        {
            plan = plan with
            {
                Commands = plan.Commands.Select(command =>
                    Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind)
                    && Contract.CodeQualityReviewPolicy.IsCodeQuality(command.Aspect)
                        ? command with
                        {
                            Prompt = Contract.CodeQualityReviewPolicy.WithPreviousFinding(
                                command.Prompt, ledger.ReviewAttemptId, previousQuality),
                        }
                        : command).ToArray(),
            };
        }

        if (string.IsNullOrWhiteSpace(repositoryPath)
            || string.IsNullOrWhiteSpace(expectedResultSha))
            return plan;

        var semanticCommands = plan.Commands
            .Where(command => Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind))
            .ToArray();
        var previous = ledger.PreviousVerdicts
            .Where(verdict => !string.Equals(verdict.Aspect, "deep-review", StringComparison.OrdinalIgnoreCase)
                && semanticCommands.Any(command =>
                string.Equals(command.Aspect, verdict.Aspect, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(verdict => verdict.Aspect, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
        if (previous.Count == 0) return plan;

        var integrationTip = string.IsNullOrWhiteSpace(integrationRef)
            ? null
            : Git(repositoryPath, "rev-parse", integrationRef);
        var identityMatches = !string.IsNullOrWhiteSpace(ledger.ReviewedIntegrationTipSha)
                              && string.Equals(
                                  integrationTip,
                                  ledger.ReviewedIntegrationTipSha,
                                  StringComparison.OrdinalIgnoreCase);
        var delta = Git(
            repositoryPath,
            "diff",
            "--name-status",
            $"{ledger.ReviewedResultSha}..{expectedResultSha}");
        var deltaAvailable = delta is not null;
        var changes = ParseDelta(delta);
        var facts = new Contract.ScopedReviewFacts(
            Enabled: !noCarryOver && (settings?.ScopedReviewAfterFinding ?? true),
            ReviewedTreeIdentityMatches: identityMatches && deltaAvailable,
            DeltaFileCount: deltaAvailable ? changes.Count : -1,
            MaximumDeltaFiles: Math.Max(0, settings?.ScopedReviewMaximumDeltaFiles ?? 20),
            ChangedFiles: changes.Select(item => item.Path).ToArray(),
            RemovedFiles: changes.Where(item => item.Removed).Select(item => item.Path).ToArray(),
            PreviousAspects: previous.Values.Select(verdict => new Contract.ScopedReviewAspect(
                verdict.Aspect,
                verdict.Status,
                EvidencePaths(verdict.EvidenceChecked),
                ledger.AspectIds.Contains(verdict.Aspect, StringComparer.OrdinalIgnoreCase))).ToArray());
        var decisions = Contract.ScopedReviewPolicy.Plan(facts)
            .ToDictionary(item => item.Aspect, StringComparer.OrdinalIgnoreCase);
        var carried = new List<Contract.ReviewVerdictDto>();
        var scopedCommands = new List<Contract.ReviewCommandDto>();
        foreach (var plannedCommand in plan.Commands)
        {
            var command = plannedCommand;
            if (!Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind)
                || command.NonBlockingReviewer is not null
                || !decisions.TryGetValue(command.Aspect, out var decision)
                || decision.Run
                || string.Equals(command.Aspect, "visual-review", StringComparison.OrdinalIgnoreCase)
                || noCarryOver
                || !previous.TryGetValue(command.Aspect, out var priorVerdict))
            {
                if (Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind)
                    && ledger.AspectIds.Contains(command.Aspect, StringComparer.OrdinalIgnoreCase)
                    && previous.TryGetValue(command.Aspect, out var raised))
                {
                    command = command with
                    {
                        Prompt = Contract.CodeQualityReviewPolicy.WithPreviousFinding(
                            command.Prompt, ledger.ReviewAttemptId, raised),
                    };
                }
                scopedCommands.Add(command);
                continue;
            }

            carried.Add(priorVerdict with
            {
                Classification = "carried-over",
                NonBlockingReview = null,
                CarriedOverFrom = ledger.ReviewAttemptId,
            });
        }

        if (carried.Count == 0) return plan;
        return plan with
        {
            Commands = scopedCommands,
            CarriedOverFrom = ledger.ReviewAttemptId,
            CarriedVerdicts = carried,
        };
    }

    private static IReadOnlyList<string> EvidencePaths(string? evidence)
        => string.IsNullOrWhiteSpace(evidence)
            ? []
            : evidence.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IReadOnlyList<(string Path, bool Removed)> ParseDelta(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        var rows = new List<(string Path, bool Removed)>();
        foreach (var line in value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var columns = line.Split('\t', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (columns.Length < 2) continue;
            var status = columns[0];
            var path = columns[^1];
            rows.Add((path, status.StartsWith('D')));
        }
        return rows;
    }

    private static string? Git(string repositoryPath, params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = repositoryPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            var result = AgentStudio.Git.GitProcessBoundary.Run(start, timeout: TimeSpan.FromSeconds(10));
            return result.Success ? result.StandardOutput.Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The delivery's changed paths against its merge base with
    /// <paramref name="baseRef"/>, or null when the Studio checkout cannot
    /// compute them. A null diff leaves the Compose render to the pre-develop
    /// gate, which derives it from the exact merge result and fails closed on
    /// a host that cannot render.
    /// </summary>
    public static IReadOnlyList<string>? DeliveryChangedFiles(
        AgentStudio.Git.GitService git,
        string? repositoryPath,
        string? baseRef,
        string? resultSha)
        => string.IsNullOrWhiteSpace(repositoryPath)
           || string.IsNullOrWhiteSpace(baseRef)
           || string.IsNullOrWhiteSpace(resultSha)
            ? null
            : git.ChangedPathsAgainstMergeBase(repositoryPath, baseRef, resultSha);

    /// <summary>
    /// The completion path's changed paths. They are measured against the
    /// run's pickup base, which a continuation round (mechanical fallback,
    /// lost-worker or salvage continuation, older-brief start) sets to the
    /// previous, still unintegrated result. A round without a commit then has
    /// an empty pickup diff while its delivery still changes code against the
    /// integration line. An empty pickup diff is therefore measured again
    /// against <paramref name="integrationRef"/>, the base the no-change rule
    /// and every rebuild path use (AGT-3079). A non-empty or null pickup diff
    /// is returned unchanged.
    /// </summary>
    public static IReadOnlyList<string>? CompletionChangedFiles(
        AgentStudio.Git.GitService git,
        string? repositoryPath,
        string? pickupBaseSha,
        string? integrationRef,
        string? resultSha)
    {
        var pickupBase = string.IsNullOrWhiteSpace(pickupBaseSha) ? integrationRef : pickupBaseSha;
        var changed = DeliveryChangedFiles(git, repositoryPath, pickupBase, resultSha);
        return changed is { Count: 0 } && !string.Equals(pickupBase, integrationRef, StringComparison.Ordinal)
            ? DeliveryChangedFiles(git, repositoryPath, integrationRef, resultSha)
            : changed;
    }

    private IReadOnlySet<string> ConfiguredAspectIds()
    {
        var section = _configuration.GetSection("ReviewDecisionOrchestrator:AspectRunners");
        var source = section.Exists()
            ? section.GetChildren().Select(child => child.Value)
            : DefaultAspectIds;
        return source
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // The status text carries results/status.md in full, so the results
    // inventory leaves out its head excerpt (AGT-3880).
    private static readonly IReadOnlySet<string> AgentReportExcerptExclusion =
        new HashSet<string>(StringComparer.Ordinal) { "status.md" };

    private static AspectRunInputs Inputs(TaskInfo task)
    {
        var briefPath = Path.Combine(task.FolderPath, "prompt.md");
        var brief = ReviewBrief.Read(briefPath, task.Id);
        var taskBody = brief.Text;
        var recentLog = ReviewActivity.Read(task);
        var concept = TaskModes.IsConcept(task.Mode);
        var status = concept
            ? new ReviewStatus(ReadStatus(task.FolderPath), false, string.Empty)
            : ReviewStatus.Read(task.FolderPath);
        const string diff = "The executor appends the verified delivery range, changed paths and unified diff at the immutable Result-SHA. "
            + "Use this range to assess the implementation. The target merge base records whether integration already contains the result. "
            + "A baseline failure alone cannot establish a coding defect.";
        return new AspectRunInputs(
            task.ProjectName,
            task.Id,
            task.Title ?? task.Id,
            task.FolderPath,
            taskBody,
            recentLog,
            diff,
            status.Text)
        {
            // Concept review uses the generated status summary as its authority.
            // Its compact inventory must not reintroduce the agent report after
            // ReadStatus has selected that summary.
            ResultsInventory = concept
                ? ResultsInventory.Render(task.FolderPath)
                : ResultsInventory.RenderForReview(task.FolderPath,
                    excerptExclusions: status.CarriesAgentReport ? AgentReportExcerptExclusion : null),
            StatusReportNote = status.RequirementNote,
            CardMode = ReviewCardMode.Describe(task.Mode),
            AcceptanceScope = RequirementAcceptanceScope.Describe(
                task.AcceptanceScope,
                brief.DeclaresBoundedLegacyScope),
        };
    }

    /// <summary>
    /// A remote agent writes its report to <c>results/status.md</c>. The card's
    /// <c>status.md</c> is the generated summary, or a scaffold that says nothing
    /// about the work until a summary exists, so a scaffold never hides the report.
    /// Concept review reads this selection; the summary is its authority.
    /// </summary>
    private static string ReadStatus(string folderPath)
    {
        var summary = Read(Path.Combine(folderPath, "status.md"), ReviewStatus.Characters, string.Empty);
        if (ReviewStatus.IsSummary(summary))
            return summary;
        return Read(Path.Combine(folderPath, "results", "status.md"), ReviewStatus.Characters, summary);
    }

    /// <summary>
    /// The status every coding aspect reads (AGT-3880). The generated summary
    /// condenses the agent's report, so details a follow-up round asked for in
    /// <c>results/status.md</c> can be gone from it. A plan therefore carries
    /// both under their own headings, within the bound one status file had.
    /// The agent report keeps its tail first; the summary gets what is left.
    /// Without a summary, or with only the scaffold, the text is chosen as
    /// <see cref="ReadStatus"/> chooses it.
    /// </summary>
    internal sealed record ReviewStatus(string Text, bool CarriesAgentReport, string RequirementNote)
    {
        internal const int Characters = 16_000;

        internal const string AgentReportHeading =
            "=== Agent report (results/status.md, written by the agent) ===";

        internal const string SummaryHeading =
            "=== Generated summary (task-root status.md, condensed from the agent report) ===";

        internal const string SummaryTrimmed =
            "... (summary trimmed: the agent report above has priority within the status bound)";

        internal const string SummaryOmitted =
            "(Generated summary omitted: the agent report fills the status bound.)";

        internal const string AgentReportWithheld =
            "(Agent report withheld: results/status.md is a link.)";

        internal const string AgentReportNote =
            "The generated summary points to results/status.md. The agent report is the place "
            + "to check what the task and each follow-up round asked for: judge a round requirement "
            + "against the agent report, not against the condensed summary alone.";

        // Below this many characters a trimmed summary says nothing useful.
        private const int MinimumSummaryCharacters = 200;

        internal static bool IsSummary(string summary)
            => summary.Length > 0
               && !summary.Contains(AgentStudio.Tasks.TaskTransitionService.ResultScaffoldMarker, StringComparison.Ordinal);

        internal static ReviewStatus Read(string folderPath)
        {
            var summary = RedactedTail(RemoteReviewPlanBuilder.Read(
                Path.Combine(folderPath, "status.md"), Characters, string.Empty));
            var resultsPath = Path.Combine(folderPath, "results");
            var reportPath = Path.Combine(resultsPath, "status.md");
            if (IsLink(resultsPath) || IsLink(reportPath))
            {
                var summaryRoom = Characters - AgentReportWithheld.Length - 2;
                if (summary.Length > summaryRoom) summary = summary[^summaryRoom..];
                return new(summary.Length == 0 ? AgentReportWithheld : summary.TrimEnd() + "\n\n" + AgentReportWithheld,
                    false, string.Empty);
            }
            var report = RemoteReviewPlanBuilder.Read(reportPath, Characters, string.Empty).Trim();
            if (File.Exists(reportPath) && new FileInfo(reportPath).Length > Characters)
            {
                using var reader = new StreamReader(reportPath);
                var head = new char[1_000];
                var count = reader.Read(head, 0, head.Length);
                const string omitted = "\n... (report middle omitted)\n";
                var tailRoom = Characters - count - omitted.Length;
                report = new string(head, 0, count) + omitted + report[^Math.Min(tailRoom, report.Length)..];
            }
            report = CredentialRedactor.Redact(report);
            if (report.Length > Characters)
            {
                const string omitted = "\n... (report middle omitted)\n";
                const int headCharacters = 1_000;
                report = report[..headCharacters] + omitted
                    + report[^(Characters - headCharacters - omitted.Length)..];
            }
            if (report.Length == 0) return new(summary, false, string.Empty);
            if (!IsSummary(summary)) return new(report, true, string.Empty);
            return Compose(summary.Trim(), report);
        }

        private static bool IsLink(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static string RedactedTail(string text)
        {
            var redacted = CredentialRedactor.Redact(text);
            return redacted.Length <= Characters ? redacted : redacted[^Characters..];
        }

        internal static ReviewStatus Compose(string summary, string report)
        {
            var note = summary.Contains("results/status.md", StringComparison.OrdinalIgnoreCase)
                ? AgentReportNote : string.Empty;
            var reportRoom = Characters - AgentReportHeading.Length - 1;
            if (report.Length > reportRoom)
            {
                const int headCharacters = 1_000;
                const string marker = "\n... (report middle omitted)\n";
                report = report[..headCharacters] + marker
                    + report[^(reportRoom - headCharacters - marker.Length)..];
            }
            var text = new StringBuilder();
            text.AppendLf(AgentReportHeading).Append(report);
            var summaryRoom = Characters - text.Length - SummaryHeading.Length - 3;
            if (summary.Length <= summaryRoom)
                text.AppendLf().AppendLf().AppendLf(SummaryHeading).Append(summary);
            else if (summaryRoom - SummaryTrimmed.Length - 1 >= MinimumSummaryCharacters)
                text.AppendLf().AppendLf().AppendLf(SummaryHeading)
                    .AppendLf(SummaryTrimmed)
                    .Append(summary[^(summaryRoom - SummaryTrimmed.Length - 1)..]);
            else if (text.Length + SummaryOmitted.Length + 2 <= Characters)
                text.AppendLf().AppendLf().Append(SummaryOmitted);
            return new(text.ToString(), true, note);
        }
    }

    /// <summary>
    /// Brief selection preserves opening authority and closing instructions.
    /// The complete bounded source determines legacy scope before redaction or
    /// selection. Oversized sources refuse plan creation instead of silently
    /// inventing a full-task boundary from an incomplete brief.
    /// </summary>
    internal sealed record ReviewBrief(string Text, bool DeclaresBoundedLegacyScope)
    {
        internal const int Characters = 64_000;
        internal const int SourceBytes = BoundedFileRead.EvidenceTextBytes;

        internal static ReviewBrief Read(string path, string fallback)
        {
            if (!File.Exists(path)) return new(fallback, false);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > SourceBytes)
                throw new InvalidDataException($"Review brief prompt.md has {stream.Length} source bytes; "
                    + $"the complete-source limit is {SourceBytes}. Shorten the brief before freezing review.");
            // Snapshot a bounded byte sequence once: digest, length and decoded
            // authority must all describe the same source, including its BOM.
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true);
            var source = reader.ReadToEnd();
            var legacy = RequirementAcceptanceScope.DeclaresBoundedLegacyScope(source);
            var text = CredentialRedactor.Redact(source);
            if (text.Length <= Characters) return new(text, legacy);

            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            // Leave a fixed metadata allowance so redaction expansion, source
            // lengths and the omission notice count against the same budget.
            var head = SafeHead(text, 48_000);
            var tail = SafeTail(text, Characters - head.Length - 512);
            var omitted = text.Length - head.Length - tail.Length;
            var note = $"\n[brief middle omitted: {omitted} redacted UTF-16 units; source: prompt.md; "
                + $"source bytes={bytes.Length}; source UTF-16 units={source.Length}; "
                + $"SHA-256={digest} (original bytes, before redaction).]\n";
            return new(head + note + tail, legacy);
        }
    }

    /// <summary>
    /// Activity has a tail policy, independent of the brief's head/tail policy.
    /// The active canonical file is authoritative; neither root leftovers nor
    /// rotations can replace it. A visible start marker narrows the retained
    /// window to the latest invocation, including its post-exit context.
    /// </summary>
    internal static class ReviewActivity
    {
        internal const int Characters = 16_000;

        internal static string Read(TaskInfo task)
        {
            var path = TaskPaths.CliOutputLog(task.FolderPath);
            if (!File.Exists(path)) return "(Source: logs/cli-output.log unavailable.)";
            var text = BoundedFileRead.ReadTailChars(path, Characters + 1);
            var trimmed = text.Length > Characters;
            if (trimmed)
            {
                // Discard the leading partial line, including any torn token
                // or surrogate, before redaction. A giant single line is withheld.
                var newline = text.IndexOf('\n');
                text = newline < 0 ? string.Empty : text[(newline + 1)..];
            }
            var lines = text.Split('\n');
            var lastStart = Array.FindLastIndex(lines, line =>
                System.Text.RegularExpressions.Regex.IsMatch(line,
                    @"^\[\d{2}:\d{2}:\d{2}(?:\.\d+)?\] \[system\] \[taskboard\] Started \S+ CLI \(PID",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant));
            if (lastStart >= 0) text = string.Join('\n', lines[lastStart..]);
            var context = lastStart >= 0 ? "latest run start in retained tail"
                : "run boundary unavailable in retained tail; activity may span runs";
            var attempt = task.Runner is { AttemptId: { Length: > 0 } id } runner
                ? $"; run context {id}, epoch {runner.AuthorityEpoch} (file rows have no epoch tags)" : string.Empty;
            var note = $"[Source: logs/cli-output.log; {context}{attempt}; "
                + $"source bytes={new FileInfo(path).Length}; older activity omitted when outside this tail.]\n";
            text = CredentialRedactor.Redact(text);
            note = CredentialRedactor.Redact(note);
            return note + SafeTail(text, Characters - note.Length);
        }
    }

    private static string SafeHead(string text, int characters)
    {
        var count = Math.Min(text.Length, characters);
        if (count > 0 && char.IsHighSurrogate(text[count - 1])) count--;
        return text[..count];
    }

    private static string SafeTail(string text, int characters)
    {
        var start = Math.Max(0, text.Length - characters);
        if (start < text.Length && char.IsLowSurrogate(text[start])) start++;
        return text[start..];
    }

    private static string Read(string path, int maximumCharacters, string fallback)
    {
        if (!File.Exists(path)) return fallback;
        // Only the tail is kept, so only the tail is read (AGT-2991).
        return BoundedFileRead.ReadTailChars(path, maximumCharacters);
    }
}
