using AgentStudio.OrchestrationDecisions;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentRunner.SourceFacts;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// Fresh, disposable exact-subject workspace for one fenced ReviewAttempt.
/// It never consults or reuses the coding checkout. All writable paths and
/// process namespaces are rooted under the attempt directory.
/// </summary>
public sealed partial class RemoteReviewWorkspace
{
    // Version 4 (AGT-3089): entries now record the baseline mode, and a
    // test-failures run that exited non-zero without a parsed failure name is
    // never stored. Every older entry is a one-time cache miss.
    private const int TestFailureParserVersion = 4;
    internal const int ReviewMaterialMaximumFiles = 200;
    internal const int ReviewMaterialMaximumLines = 12_000;
    private readonly RunnerOptions _options;
    private readonly ReviewSubjectDto _subject;
    private readonly ReviewLeaseDto _lease;
    private readonly Action<string> _log;
    private readonly Func<string, Task<FailureFingerprintHistoryDto?>>? _historyReader;
    private readonly IReviewAgentCommandRunner _agentCommands;
    private readonly Func<DateTime> _utcNow;
    private readonly ISourceFactsClient? _sourceFacts;
    private string? _initialTree;
    private IReadOnlyDictionary<string, string>? _candidateDeclaration;
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _treeDeclarations = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Sha, string Step), ReviewBaselineCacheKey> _baselineKeys = new();

    private IReadOnlyDictionary<string, string> _candidatePreparationEnvironment = TestEnvelope.EmptyEnvironment;

    private string? _baselineSha;
    private string? _deliveryBaseSha;
    private string? _integrationHeadSha;
    private string? _reviewedIntegrationTipSha;
    private readonly HashSet<string> _measuredBaselineCachePaths = new(StringComparer.Ordinal);
    /// <summary>AGT-5512: the own project preparation cache root of each isolated checkout, by checkout path.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _isolatedPreparationCaches =
        new(StringComparer.Ordinal);
    private bool _baselineCachePruned;
    private bool _dirtyBefore;
    private string _visualScreenshotEvidence = VisualReviewScreenshotBundle.NoScreenshots;

    // Keep the declaration attached to every role's supplied variables through
    // preparation, prerequisite builds, report retries and clean controls.
    private sealed class CommandEnvironment(
        IReadOnlyDictionary<string, string> declared,
        IReadOnlyDictionary<string, string?> variables,
        Func<IReadOnlyDictionary<string, string>, CommandEnvironment> rebuild)
        : Dictionary<string, string?>(variables, StringComparer.OrdinalIgnoreCase)
    {
        public IReadOnlyDictionary<string, string> Declared { get; } = declared;
        private IReadOnlyDictionary<string, string> _preparation = TestEnvelope.EmptyEnvironment;
        public bool HasPreparationBindings => _preparation.Count > 0;

        public void ApplyPreparation(IReadOnlyDictionary<string, string> bindings)
        {
            _preparation = bindings;
            foreach (var entry in bindings) this[entry.Key] = entry.Value;
        }

        /// <summary>
        /// AGT-4990: this environment with a stage's declared variables layered
        /// over the tree-level declaration. It is built again through the same
        /// steps, so every runner-owned variable (paths, ports, the build-server
        /// fence) still wins over both declarations.
        /// </summary>
        public CommandEnvironment WithStage(IReadOnlyDictionary<string, string>? stage)
        {
            if (stage is not { Count: > 0 }) return this;
            var result = rebuild(ProjectExecutionStagePolicy.MergeEnvironment(Declared, stage));
            result.ApplyPreparation(_preparation);
            return result;
        }

        /// <summary>The same environment with <paramref name="name"/> set on top, kept when a stage rebuilds it.</summary>
        public CommandEnvironment With(string name, string value)
        {
            var result = new CommandEnvironment(Declared, this, merged => rebuild(merged).With(name, value))
            {
                [name] = value,
            };
            result.ApplyPreparation(_preparation);
            return result;
        }
    }

    // AGT-4990: one budget per attempt, shared by its tool steps.
    internal ReviewCommandMemoryBudget CommandMemory { get; set; }

    public RemoteReviewWorkspace(
        RunnerOptions options,
        ReviewSubjectDto subject,
        ReviewLeaseDto lease,
        Action<string> log,
        Func<string, Task<FailureFingerprintHistoryDto?>>? historyReader = null,
        Func<DateTime>? utcNow = null,
        ISourceFactsClient? sourceFacts = null,
        string? workerDirectory = null)
    {
        _options = options;
        _subject = subject;
        _sourceFacts = sourceFacts;
        _lease = lease;
        _log = log;
        _historyReader = historyReader;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        var root = Path.GetFullPath(options.ReviewWorkDir);
        AttemptRoot = Path.Combine(root, SafeSegment(lease.ResourceNamespace));
        RepositoryPath = Path.Combine(AttemptRoot, "repository");
        ArtifactPath = Path.Combine(AttemptRoot, "artifacts");
        CachePath = Path.Combine(AttemptRoot, "cache");
        TempRoot = ReviewAttemptTemp.Root(
            options.ReviewTempBase ?? ReviewAttemptTemp.DefaultBase(),
            AttemptRoot);
        TempPath = ReviewAttemptTemp.Candidate(TempRoot);
        HomePath = Path.Combine(AttemptRoot, "home");
        CommandMemory = ReviewCommandMemoryBudget.ForWorker(options);
        BaselineCacheRoot = Path.Combine(root, ".baseline-cache");
        DependencyCacheRoot = Path.Combine(root, ".dependency-cache");
        NuGetPackagesPath = Path.Combine(DependencyCacheRoot, NuGetPackagesDirectoryName);
        NuGetScratchPath = Path.Combine(DependencyCacheRoot, NuGetScratchDirectoryName);
        _agentCommands = new RemoteReviewAgentCommandRunner(
            options,
            lease,
            RepositoryPath,
            ArtifactPath,
            HomePath,
            log,
            subject.ModelCallProjectId,
            workerDirectory);
    }

    /// <summary>Test seam: agent aspects run through <paramref name="agentCommands"/>.</summary>
    internal RemoteReviewWorkspace(
        RunnerOptions options,
        ReviewSubjectDto subject,
        ReviewLeaseDto lease,
        Action<string> log,
        IReviewAgentCommandRunner agentCommands)
        : this(options, subject, lease, log)
        => _agentCommands = agentCommands;

    private bool ReviewsPictures(ReviewCommandDto command) =>
        string.Equals(command.Aspect, "visual-review", StringComparison.OrdinalIgnoreCase)
        || _subject.Plan.DesignReference is not null && command.Aspect == "visual";

    public string AttemptRoot { get; }
    public string RepositoryPath { get; }
    public string ArtifactPath { get; }
    public string CachePath { get; }

    /// <summary>
    /// Short per-attempt temp root outside the attempt directory, so a socket
    /// below <c>TMPDIR</c> fits the Unix path limit (AGT-3429). Removed with the
    /// attempt.
    /// </summary>
    public string TempRoot { get; }

    /// <summary>Candidate <c>TMPDIR</c>, below <see cref="TempRoot"/>.</summary>
    public string TempPath { get; }
    public string HomePath { get; }
    public string BaselineCacheRoot { get; }
    public string DependencyCacheRoot { get; }

    internal const string NuGetPackagesDirectoryName = "nuget-packages";
    internal const string NuGetScratchDirectoryName = "nuget-scratch";

    /// <summary>
    /// Host-stable NuGet global packages folder shared by every attempt and role
    /// (AGT-3429). The dependency cache preserves <c>**/obj</c>, and a cached
    /// <c>project.assets.json</c> names this folder; a per-attempt folder was
    /// deleted with its attempt and the next cache hit failed with NETSDK1064.
    /// The folder is content addressed by package id and version, so candidate
    /// and baseline resolve identical bits for identical versions.
    /// </summary>
    public string NuGetPackagesPath { get; }

    /// <summary>
    /// <c>NUGET_SCRATCH</c> beside <see cref="NuGetPackagesPath"/>. NuGet keeps
    /// the file locks that serialize concurrent package extraction there, so
    /// attempts that share the package folder must share these locks too.
    /// </summary>
    public string NuGetScratchPath { get; }

    public IReadOnlyDictionary<string, string?> ProcessEnvironment() => CandidateProcessEnvironment();

    private CommandEnvironment CandidateProcessEnvironment()
    {
        var environment = ProcessEnvironment(_candidateDeclaration
            ?? ProjectDefinitionReader.ReadWorkspace(RepositoryPath).Definition?.Environment
            ?? TestEnvelope.EmptyEnvironment);
        environment.ApplyPreparation(_candidatePreparationEnvironment);
        return environment;
    }

    private CommandEnvironment ProcessEnvironment(IReadOnlyDictionary<string, string> declared)
    {
        // AGT-4654: a tool step that runs beside others has its own TMPDIR and
        // its own part of the attempt's port range, for every process it starts.
        var lane = _toolStep.Value?.Lane;
        var temp = lane?.TempPath ?? TempPath;
        var environment = TestEnvelope.BuildEnvironment(declared, HomePath, temp);
        environment["NUGET_PACKAGES"] = NuGetPackagesPath;
        environment["NUGET_SCRATCH"] = NuGetScratchPath;
        environment["npm_config_cache"] = Path.Combine(CachePath, "npm");
        environment["COMPOSE_PROJECT_NAME"] = _lease.ResourceNamespace;
        environment["AGENT_REVIEW_NAMESPACE"] = _lease.ResourceNamespace;
        environment["AGENT_REVIEW_DATABASE_NAMESPACE"] = _lease.ResourceNamespace;
        environment["AGENT_REVIEW_PORT_BASE"] = (lane?.PortBase ?? _lease.PortBase)
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
        environment["PORT"] = environment["AGENT_REVIEW_PORT_BASE"];
        if (lane is not null)
            environment["AGENT_REVIEW_PORT_COUNT"] = lane.PortCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // TMPDIR does not fence the .NET build servers. Keep shared servers
        // disabled until RunCommandAsync applies its envelope-owned compiler ID.
        ReviewBuildServerIsolation.ApplyTo(environment, temp);
        return new CommandEnvironment(declared, environment, ProcessEnvironment);
    }

    private async Task<IReadOnlyDictionary<string, string>> DeclarationAtAsync(
        string tree, CancellationToken ct, string? repositoryPath = null)
    {
        if (_treeDeclarations.TryGetValue(tree, out var cached)) return cached;
        // Read immutable objects, including for sparse checkouts and relaunched
        // workers whose preparation has already changed tracked files.
        var environment = ProcessEnvironment(TestEnvelope.EmptyEnvironment);
        var listing = await ProcessRunner.RunAsync("git", ["ls-tree", "-r", "--name-only", "-z", tree],
            repositoryPath ?? RepositoryPath, environment: environment, clearEnvironment: true, ct: ct);
        // ProcessRunner retains at most 2 MiB. A truncated listing cannot
        // prove that the pinned tree has no declaration or referenced file.
        const int captureLimit = 2 * 1024 * 1024;
        if (!listing.Success || listing.StdOut.Length >= captureLimit)
            throw new ReviewInfrastructureException("SnapshotUnavailable", $"Cannot completely read environment tree {tree}.");
        var files = listing.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        IReadOnlyDictionary<string, string> declared = TestEnvelope.EmptyEnvironment;
        if (files.Contains(ProjectPreparationPaths.Definition))
        {
            var blob = await ProcessRunner.RunAsync("git", ["show", $"{tree}:{ProjectPreparationPaths.Definition}"],
                repositoryPath ?? RepositoryPath, environment: environment, clearEnvironment: true, ct: ct);
            if (!blob.Success || blob.StdOut.Length >= captureLimit)
                throw new ReviewInfrastructureException("SnapshotUnavailable", $"Cannot completely read environment declaration at {tree}.");
            declared = ProjectDefinitionReader.Parse(blob.StdOut, files.Contains).Definition?.Environment
                ?? TestEnvelope.EmptyEnvironment;
        }
        _treeDeclarations[tree] = declared;
        return declared;
    }

    public async Task<ReviewWorkspaceProofDto> PrepareAsync(
        TaskServerClient client,
        CancellationToken ct,
        IReadOnlyList<string>? sparsePaths = null)
    {
        if (Directory.Exists(AttemptRoot))
            throw new ReviewInfrastructureException(
                "DirtyBefore",
                $"Review attempt workspace already exists: {AttemptRoot}");
        if (Directory.Exists(TempRoot) || File.Exists(TempRoot))
            throw new ReviewInfrastructureException(
                "DirtyBefore",
                $"Review attempt temp directory already exists: {TempRoot}");
        Directory.CreateDirectory(AttemptRoot);
        Directory.CreateDirectory(ArtifactPath);
        Directory.CreateDirectory(CachePath);
        ReviewAttemptTemp.Ensure(TempRoot, AttemptRoot, mustBeNew: true);
        Directory.CreateDirectory(TempPath);
        Directory.CreateDirectory(HomePath);
        Directory.CreateDirectory(BaselineCacheRoot);
        Directory.CreateDirectory(DependencyCacheRoot);

        if (!string.IsNullOrWhiteSpace(_subject.RepositoryUrl))
        {
            try { await MaterializeGitAsync(_subject.RepositoryUrl!, sparsePaths, ct); }
            catch (ReviewInfrastructureException) when (!string.IsNullOrWhiteSpace(_subject.SourceBundleArtifactId))
            {
                if (!ResilientDirectory.TryDelete(RepositoryPath))
                    throw new ReviewInfrastructureException("SnapshotUnavailable",
                        "Failed source cache checkout could not be removed before bundle fallback.");
                await MaterializeBundleAsync(client, sparsePaths, ct);
            }
        }
        else if (!string.IsNullOrWhiteSpace(_subject.SourceBundleArtifactId))
            await MaterializeBundleAsync(client, sparsePaths, ct);
        else
            throw new ReviewInfrastructureException(
                "SnapshotUnavailable",
                "Review subject has neither an immutable result ref nor a source bundle.");

        var repositoryId = !string.IsNullOrWhiteSpace(_subject.RepositoryUrl)
            ? RepositoryIdentityContract.FromUrl(_subject.RepositoryUrl)
            : _subject.RepositoryId;
        if (!string.Equals(repositoryId, _subject.RepositoryId, StringComparison.Ordinal))
            throw new ReviewInfrastructureException(
                "RepositoryMismatch",
                $"Materialized repository identity '{repositoryId}' does not match '{_subject.RepositoryId}'.");

        var head = await GitValueAsync("rev-parse", "HEAD", ct);
        if (!string.Equals(head, _subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase))
            throw new ReviewInfrastructureException(
                "ShaMismatch",
                $"Materialized HEAD '{head}' does not match expected Result-SHA '{_subject.ExpectedResultSha}'.");
        _initialTree = await GitValueAsync("rev-parse", "HEAD^{tree}", ct);
        _candidateDeclaration = await DeclarationAtAsync(_subject.ExpectedResultSha, ct);
        _dirtyBefore = (await GitValueAsync("status", "--porcelain", "--untracked-files=all", ct)).Length > 0;
        if (_dirtyBefore)
            throw new ReviewInfrastructureException("DirtyBefore", "Fresh review workspace is dirty before review.");
        if (client is not null && _subject.Plan.Commands.Any(ReviewsPictures))
            _visualScreenshotEvidence = await VisualReviewScreenshotBundle.CaptureAsync(
                client, _subject.SourceRunId, AttemptRoot, _log, ct, _subject.Plan.DesignReference);
        _log($"review subject ready repository={repositoryId} head={head} tree={_initialTree} dirty=false");
        return Proof(repositoryId!, head, _initialTree, false);
    }

    /// <summary>
    /// Reconstructs the in-memory proof state in a detached review worker after
    /// the daemon prepared the exact-subject workspace. The worker refuses to
    /// start commands unless the persisted workspace still proves the same
    /// immutable subject and a clean tree.
    /// </summary>
    internal async Task<ReviewWorkspaceProofDto> AdoptPreparedAsync(CancellationToken ct, bool relaunched = false)
    {
        if (!Directory.Exists(RepositoryPath))
            throw new ReviewInfrastructureException(
                "PreparedWorkspaceMissing",
                $"Prepared review repository is missing: {RepositoryPath}");
        // The temp root lives below /tmp, outside the attempt directory, so a
        // host reboot between preparation and adoption can remove it.
        ReviewAttemptTemp.Ensure(TempRoot, AttemptRoot, mustBeNew: false);
        Directory.CreateDirectory(TempPath);
        if (relaunched) await RemoveAbandonedIsolatedCheckoutsAsync();

        var head = await GitValueAsync("rev-parse", "HEAD", ct);
        if (!string.Equals(head, _subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase))
            throw new ReviewInfrastructureException(
                "ShaMismatch",
                $"Prepared review HEAD '{head}' does not match expected Result-SHA '{_subject.ExpectedResultSha}'.");
        _initialTree = await GitValueAsync("rev-parse", "HEAD^{tree}", ct);
        _candidateDeclaration = await DeclarationAtAsync(_subject.ExpectedResultSha, ct);
        _dirtyBefore = (await GitValueAsync("status", "--porcelain", "--untracked-files=all", ct)).Length > 0;
        if (_dirtyBefore && relaunched)
        {
            // The earlier worker's commands wrote these changes after the
            // daemon proved the tree clean; the plan still owns them.
            _dirtyBefore = false;
        }
        else if (_dirtyBefore)
            throw new ReviewInfrastructureException(
                "DirtyBefore",
                "Prepared review workspace became dirty before the detached worker adopted it.");
        // The daemon captured the screenshots; this process only sees what it
        // persisted beside the copied files.
        _visualScreenshotEvidence = VisualReviewScreenshotBundle.LoadEvidence(AttemptRoot);
        return Proof(_subject.RepositoryId, head, _initialTree, false);
    }

    public Task<ReviewExecutionEvidence> ExecutePlanAsync(CancellationToken ct)
        => ExecutePlanAsync(ct, resume: null, checkpoint: null);

    internal async Task<ReviewExecutionEvidence> ExecutePlanAsync(
        CancellationToken ct,
        ReviewExecutionCheckpoint? resume,
        Func<ReviewExecutionCheckpoint, CancellationToken, Task>? checkpoint)
    {
        try
        {
            var evidence = await ExecuteMeasuredPlanAsync(ct, resume, checkpoint);
            if (evidence.Outcome == "ReviewInfra") DiscardInfrastructureMeasurements();
            return evidence;
        }
        catch (ReviewInfrastructureException)
        {
            DiscardInfrastructureMeasurements();
            throw;
        }
        catch (TargetMergeConflictException exception)
        {
            var conflict = exception.Conflict;
            return new(ReviewOutcomeKinds.DeliveryMergeConflict, exception.Workspace, [], [], [])
            {
                TargetMergeConflict = conflict,
                Summary = exception.Summary(),
            };
        }
    }

    private void DiscardInfrastructureMeasurements()
    {
        foreach (var path in _measuredBaselineCachePaths)
        {
            try { File.Delete(path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { _log($"review infrastructure baseline eviction failed: {exception.Message}"); }
        }
    }

    private async Task<ReviewExecutionEvidence> ExecuteMeasuredPlanAsync(
        CancellationToken ct,
        ReviewExecutionCheckpoint? resume,
        Func<ReviewExecutionCheckpoint, CancellationToken, Task>? checkpoint)
    {
        var commands = resume?.Commands?.ToList() ?? [];
        var verdicts = resume?.Verdicts?.ToList()
                       ?? _subject.Plan.CarriedVerdicts?.ToList()
                       ?? [];
        // AGT-5334: a resumed attempt keeps the scoped plan its first worker
        // derived, so carried aspects stay carried and finding aspects keep
        // their previous-finding prompt.
        IReadOnlyList<ReviewCommandDto> plannedCommands = resume?.ScopedCommands
            ?? (resume is null ? _subject.Plan.Commands : WithoutCarriedAspects(_subject.Plan.Commands, verdicts));
        var scopedCommands = resume?.ScopedCommands;
        var artifacts = resume?.Artifacts?.ToList() ?? [];
        DependencyCacheSession? candidateCache = null;
        var candidateScopes = (_subject.Plan.Preparation ?? [])
            .SelectMany(command => command.DependencyScopes ?? [])
            .GroupBy(scope => scope.WorkingSubdir, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ReviewDependencyScopeDto(group.Key,
                group.SelectMany(scope => scope.Lockfiles).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()))
            .ToArray();
        var candidateDependencyRemovers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // AGT-5474: dependency directories a skipped preparation never created.
        // Their absence is expected and no step's loss.
        IReadOnlySet<string> unpreparedScopes = new HashSet<string>();
        string? lastCandidateStep = null;
        IReadOnlyList<ReviewFindingMaterial> recheckMaterial = [];
        string? reviewMaterial = null;
        string? reviewMaterialBaseSha = null;
        var containedDeliveryPaths = resume?.ContainedDeliveryPaths;
        var reviewedTargetPaths = resume?.ReviewedTargetPaths;
        var reviewedTargetMergeBaseSha = resume?.ReviewedTargetMergeBaseSha;
        // AGT-3971: the lead aspect's first streamed usage releases its siblings.
        var firstUsageObservers = new System.Collections.Concurrent.ConcurrentDictionary<string, Action<RemoteAgentUsage>>(
            StringComparer.Ordinal);
        IReadOnlyDictionary<string, ReviewVerifyReceiptDto> reusableVerify =
            new Dictionary<string, ReviewVerifyReceiptDto>(StringComparer.Ordinal);
        try
        {
            // Capture the integration tip before any verification. A resumed
            // attempt may reuse older command results, so it cannot claim a new
            // tip as their baseline and conservatively emits no reuse proof.
            _reviewedIntegrationTipSha = null;
            if (resume is null && !string.IsNullOrWhiteSpace(_subject.Plan.IntegrationRef))
            {
                try
                {
                    await ResolveBaselineShaAsync(ct);
                    _reviewedIntegrationTipSha = _integrationHeadSha;
                }
                catch (ReviewInfrastructureException exception)
                {
                    _log($"review integration tip unavailable for reuse proof: {exception.Message}");
                }
            }

            if (resume is null
                && (_subject.Plan.CarriedVerdicts?.Count ?? 0) == 0
                && _subject.Plan.ScopedReview is not null)
            {
                var scoped = await PlanScopedReviewAsync(_subject.Plan.ScopedReview, plannedCommands, ct);
                plannedCommands = scoped.Commands;
                scopedCommands = scoped.Commands;
                verdicts.AddRange(scoped.CarriedVerdicts);
            }

            // The command inventory is authoritative at the target branch. A
            // delivery based on an older tree must merge before that inventory
            // can be run against it. This check precedes even preparation.
            var skew = await FindPlanSkewAsync(plannedCommands, ct);
            if (skew is not null)
                return new ReviewExecutionEvidence(
                    ReviewOutcomeKinds.DeliveryPredatesReviewPlan,
                    await CurrentProofAsync(ct), [], [], [])
                {
                    Summary = $"Review plan needs {skew}, which this delivery predates; merge round sent.",
                };

            // AGT-4753: green results of identical commands on this tree, from
            // verification receipts the daemon looked up before launch.
            var pendingTools = plannedCommands
                .Where(command => !ReviewCommandKinds.IsAgent(command.ExecutionKind)
                                  && !CanResumeCommand(command, commands, verdicts))
                .ToArray();
            reusableVerify = await ReusableVerifyReceiptsAsync(plannedCommands, ct);
            if (ReviewVerifyReceiptReuse.MaySkipPreparation(pendingTools, reusableVerify.Keys.ToArray()))
            {
                _log($"review preparation skipped: every pending tool step ({pendingTools.Length}) is reused from a receipt");
                // A resumed attempt that did prepare had its directories.
                if (!commands.Any(item => item.Phase == "preparation"))
                    unpreparedScopes = AbsentCandidateScopes().Select(scope => scope.Scope)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                // AGT-5334: preparation runs again on a resumed attempt; its
                // new evidence replaces the checkpointed one instead of
                // reporting the step twice.
                if (resume is not null)
                    RemoveCommandEvidence(commands, artifacts,
                        item => item.Phase == "preparation" && item.WorkspaceRole == "candidate");
                candidateCache = await ExecutePreparationAsync(
                    RepositoryPath,
                    "candidate",
                    baselineSha: null,
                    CandidateProcessEnvironment(),
                    commands,
                    artifacts,
                    ct, runProjectPrepare: pendingTools.Length > 0);
            }

            // AGT-3424 (AGT-3400 PK7, option X-B): tool commands run first.
            // Whatever stops the attempt here stops it before any agent aspect
            // starts. AGT-4654: steps the plan marks as independent run side
            // by side inside the attempt's envelope; an unmarked plan, or a
            // tool-step parallelism of 1, keeps the serial order.
            await RunToolStepsAsync(plannedCommands
                .Where(command => !ReviewCommandKinds.IsAgent(command.ExecutionKind)
                                  && !CanResumeCommand(command, commands, verdicts))
                .ToArray());

            // Then the agent aspects, up to ReviewAspectParallelism at a time.
            // Each keeps its own budget; the review material is built once and
            // only read by them.
            var pendingAspects = plannedCommands
                .Where(command => ReviewCommandKinds.IsAgent(command.ExecutionKind)
                                  && !CanResumeCommand(command, commands, verdicts))
                .ToArray();
            if (pendingAspects.Length > 0)
            {
                try
                {
                    var material = await LoadReviewMaterialAsync(
                        ReviewMaterialMaximumFiles, ReviewMaterialMaximumLines, ct);
                    var paths = material.TotalFiles == material.ChangedFiles.Count
                        ? material.ChangedFiles
                        : await DeliveryChangedPathsAsync(ct);
                    if (paths.Count != material.TotalFiles)
                        throw new ReviewInfrastructureException(ReviewDeliveryRange.Unavailable,
                            $"The verified delivery range {material.BaseSha}..{material.HeadSha} "
                            + "could not supply the complete changed-file list.");
                    reviewMaterial = RenderReviewMaterial(material);
                    reviewMaterialBaseSha = material.BaseSha;
                    var contained = string.Equals(_baselineSha, material.HeadSha, StringComparison.OrdinalIgnoreCase);
                    containedDeliveryPaths = contained ? paths : null;
                    reviewedTargetPaths = contained ? null : paths;
                    reviewedTargetMergeBaseSha = contained ? null : material.BaseSha;
                }
                catch (ReviewInfrastructureException exception) when (exception.Classification == ReviewDeliveryRange.Unavailable)
                {
                    // Preserve completed measurements for the ordinary report
                    // validator, including independently diagnosed product failures.
                    throw new ReviewInfrastructureException(exception.Classification, exception.Message,
                        evidence: new("ReviewInfra", await CurrentProofAsync(ct),
                            commands.ToArray(), artifacts.ToArray(), verdicts.ToArray()));
                }
                if (_subject.OpenFindings is { Count: > 0 } open
                    && pendingAspects.Any(command => CodeQualityReviewPolicy.IsCodeQuality(command.Aspect)))
                    recheckMaterial = await ReviewFindingMaterial.BuildAsync(open, DeliveredFileAsync, ct);
                await RunAspectsAsync(pendingAspects);
            }
            RestorePlanOrder(commands, plannedCommands, command => command.StepId, item => item.StepId);
            RestorePlanOrder(verdicts, plannedCommands, command => command.Aspect, item => item.Aspect);
        }
        catch (ReviewInfrastructureException exception) when (commands.Count > 0 || verdicts.Count > 0)
        {
            // All aspect workers have joined and merged their local ledgers here.
            RestorePlanOrder(commands, plannedCommands, command => command.StepId, item => item.StepId);
            RestorePlanOrder(verdicts, plannedCommands, command => command.Aspect, item => item.Aspect);
            var proofAtFailure = exception.Evidence?.Workspace ?? await CurrentProofAsync(ct);
            throw new ReviewInfrastructureException(exception.Classification, exception.Message, exception,
                new ReviewExecutionEvidence("ReviewInfra", proofAtFailure, commands, artifacts, verdicts));
        }
        finally
        {
            if (candidateCache is not null)
                foreach (var message in candidateCache.SaveComplete()) _log(message);
        }

        async Task RunToolStepsAsync(IReadOnlyList<ReviewCommandDto> pending)
        {
            if (pending.Count == 0) return;
            var dependencies = ReviewToolStepDependencies.Resolve(plannedCommands);
            var overlap = _options.ReviewToolStepParallelism > 1
                          && ReviewToolStepDependencies.AllowsOverlap(plannedCommands);
            var units = overlap
                ? ReviewTestRunMerge.Units(pending, dependencies, command => reusableVerify.ContainsKey(command.StepId))
                : pending.Select(command => (IReadOnlyList<ReviewCommandDto>)[command]).ToArray();
            // Completed when a unit has finished, so a failed later step can
            // wait for every earlier one (ReviewToolStepScope.EarlierUnitsFinished).
            var unitFinished = units.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                .ToArray();
            var unitOf = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var index = 0; index < units.Count; index++)
                foreach (var command in units[index]) unitOf[command.StepId] = index;
            // A predecessor that is not pending already finished in a resumed run.
            var predecessors = units.Select((unit, index) => (IReadOnlyCollection<int>)(overlap
                    ? unit.SelectMany(command => dependencies[command.StepId])
                        .Where(unitOf.ContainsKey).Select(id => unitOf[id])
                        .Where(other => other != index).Distinct().Order().ToArray()
                    : index == 0 ? [] : [index - 1]))
                .ToArray();
            var lanes = new ReviewToolStepLanes(overlap ? _options.ReviewToolStepParallelism : 1,
                TestEnvelope.ProcessorCount, _lease.PortBase,
                index => index == 0 ? TempPath : Path.Combine(TempRoot, ReviewAttemptTemp.CandidateDirectoryName + index));
            _log($"review-tool-steps steps={pending.Count} units={units.Count} lanes={lanes.LaneCount} " +
                 $"cores={lanes.Cores} portsPerLane={lanes.PortCount} overlap={overlap}");
            using var turnGate = new SemaphoreSlim(1, 1);
            await ReviewToolStepScheduler.RunAsync(
                units.Select((unit, index) => (Index: index, Commands: unit)).ToArray(), predecessors, lanes,
                async (unit, lane, stepCt) =>
            {
                Directory.CreateDirectory(lane.TempPath);
                var turn = new ReviewToolStepTurn(turnGate);
                _toolStep.Value = new ReviewToolStepScope(lane, turn,
                    Task.WhenAll(unitFinished.Take(unit.Index).Select(item => item.Task)));
                _log($"review-tool-step-start steps={string.Join('+', unit.Commands.Select(command => command.StepId))} " +
                     $"lane={lane.Index} cores={lane.Cores} ports={lane.PortBase}-{lane.PortEnd} temp={lane.TempPath}");
                try
                {
                    await turn.EnterAsync(stepCt);
                    var completed = false;
                    try
                    {
                        // The attempt's own ledgers, as in the serial loop:
                        // they change only while a step holds the turn, and
                        // later steps read what earlier ones recorded.
                        await ExecuteToolUnitAsync(unit.Commands, commands, artifacts, verdicts, stepCt);
                        completed = true;
                    }
                    finally
                    {
                        await turn.EnterAsync(CancellationToken.None);
                        try
                        {
                            if (completed && !stepCt.IsCancellationRequested)
                                await SaveCheckpointAsync();
                        }
                        finally
                        {
                            turn.Exit();
                        }
                    }
                }
                finally
                {
                    _toolStep.Value = null;
                    unitFinished[unit.Index].TrySetResult();
                }
            }, ct);
        }

        // AGT-4654: a unit is one step, or several focused runs of one .NET
        // test project. Those run once with the combined filter; a step whose
        // part of that run passed cleanly takes the result, every other step
        // runs on its own exactly as before, so its verdict is attributed by
        // its own run.
        async Task ExecuteToolUnitAsync(
            IReadOnlyList<ReviewCommandDto> unit,
            List<ReviewCommandEvidenceDto> unitCommands,
            List<ReviewArtifactEvidenceDto> unitArtifacts,
            List<ReviewVerdictDto> unitVerdicts,
            CancellationToken stepCt)
        {
            if (unit.Count == 1 || ReviewTestRunMerge.Combine(unit) is not { } combined)
            {
                foreach (var command in unit)
                    await ExecuteCommandAsync(command, unitCommands, unitArtifacts, unitVerdicts, stepCt);
                return;
            }
            await EnsureCandidateDependenciesAsync(unit[0], stepCt);
            var execution = await RunCommandAsync(combined, RepositoryPath, stepCt, concurrent: true);
            ThrowIfDiskFull(execution.Process);
            var accepted = ReviewTestRunMerge.CleanPass(execution.Process, execution.Signal)
                ? unit.Where(command => ReviewTestRunMerge.Evidenced(command, execution.Process.ReviewTestRun!))
                    .Select(command => command.StepId).ToHashSet(StringComparer.Ordinal)
                : [];
            _log($"review-merged-test-run steps={combined.StepId} exit={execution.Process.ExitCode} " +
                 $"signal={execution.Signal ?? "none"} accepted={string.Join(',', accepted)}");
            var merged = new ReviewMergedTestRunDto(
                unit.Select(command => command.StepId).Where(accepted.Contains).ToArray(),
                combined.RequiredTests!.Filter);
            var shared = execution with
            {
                Process = execution.Process with { ReviewTestRun = null, ReviewTestReportPath = null },
            };
            foreach (var command in unit)
            {
                // A covered step never gives up the turn, so every evidence
                // item from here on is its own.
                var first = unitCommands.Count;
                var covered = accepted.Contains(command.StepId);
                await ExecuteCommandAsync(command, unitCommands, unitArtifacts, unitVerdicts, stepCt,
                    covered ? shared : null);
                if (!covered) continue;
                for (var index = first; index < unitCommands.Count; index++)
                    if (unitCommands[index].StepId == command.StepId)
                        unitCommands[index] = unitCommands[index] with { MergedTestRun = merged };
            }
        }

        // One planned command. The ledgers are parameters on purpose and shadow
        // the attempt's: a tool command passes the attempt's ledgers, an agent
        // aspect passes its own because other aspects run beside it.
        ReviewDependencyCacheEvidenceDto[] MissingCandidateScopes()
            => candidateScopes
                .Select(scope =>
                {
                    var installRoot = ResolveWorkingDirectory(RepositoryPath, scope.WorkingSubdir);
                    return DependencyPreparationState.Evaluate(installRoot, scope);
                })
                .Where(decision => decision.State != "hit" && decision.Reason != "no-lockfile")
                .ToArray();

        IEnumerable<ReviewDependencyCacheEvidenceDto> AbsentCandidateScopes()
            => MissingCandidateScopes().Where(scope => scope.Reason is "deps-dir-missing" or "install-root-missing");

        void RecordCandidateDependencyLoss(string stepId)
        {
            foreach (var missing in AbsentCandidateScopes())
            {
                if (candidateDependencyRemovers.TryAdd(missing.Scope, stepId))
                    _log($"review candidate dependency disappeared scope={missing.Scope} after step={stepId}");
            }
        }

        async Task EnsureCandidateDependenciesAsync(ReviewCommandDto command, CancellationToken ct)
        {
            var missing = MissingCandidateScopes();
            if (missing.Length == 0) return;
            foreach (var scope in missing)
            {
                var remover = candidateDependencyRemovers.GetValueOrDefault(scope.Scope)
                    ?? lastCandidateStep ?? "preparation";
                _log($"review candidate dependency reprepare scope={scope.Scope} " +
                     $"reason={scope.Reason} before={command.StepId} removedBy={remover}");
            }
            try
            {
                await ExecutePreparationAsync(RepositoryPath, "candidate", null,
                    CandidateProcessEnvironment(), commands, artifacts, ct, restoreCache: false, runProjectPrepare: false);
            }
            catch (ReviewInfrastructureException exception)
            {
                var scope = missing[0];
                var remover = candidateDependencyRemovers.GetValueOrDefault(scope.Scope)
                    ?? lastCandidateStep ?? "preparation";
                throw new ReviewInfrastructureException("DependencyDirectoryMissing",
                    $"Candidate dependency scope '{scope.Scope}' disappeared after step '{remover}' " +
                    $"and could not be prepared before '{command.StepId}': {exception.Message}",
                    exception, exception.Evidence);
            }
            var remaining = MissingCandidateScopes();
            if (remaining.Length > 0)
            {
                var scope = remaining[0];
                var remover = candidateDependencyRemovers.GetValueOrDefault(scope.Scope)
                    ?? lastCandidateStep ?? "preparation";
                throw await InfrastructureFailureAsync("DependencyDirectoryMissing",
                    $"Candidate dependency scope '{scope.Scope}' disappeared after step '{remover}' " +
                    $"and remains unprepared before '{command.StepId}' ({scope.Reason}).",
                    commands, artifacts, ct);
            }
            foreach (var scope in missing) candidateDependencyRemovers.Remove(scope.Scope);
        }

        // preset: AGT-4654, the clean pass of a combined test run that covered
        // this step. Everything after the run is the step's ordinary path.
        async Task ExecuteCommandAsync(
            ReviewCommandDto plannedCommand,
            List<ReviewCommandEvidenceDto> commands,
            List<ReviewArtifactEvidenceDto> artifacts,
            List<ReviewVerdictDto> verdicts,
            CancellationToken ct,
            CommandExecution? preset = null)
        {
            var headBefore = await GitValueAsync("rev-parse", "HEAD", ct);
            var treeBefore = await GitValueAsync("rev-parse", "HEAD^{tree}", ct);
            if (!string.Equals(headBefore, _subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase))
                throw new ReviewInfrastructureException(
                    "CommandSubjectMismatch",
                    $"Step '{plannedCommand.StepId}' would run at '{headBefore}', not '{_subject.ExpectedResultSha}'.");

            // AGT-4753: a green receipt of this exact command on this tree
            // stands in for running it.
            if (reusableVerify.TryGetValue(plannedCommand.StepId, out var receipt))
            {
                await ReuseVerifyReceiptAsync(
                    plannedCommand, receipt, headBefore, treeBefore, commands, artifacts, verdicts, ct);
                return;
            }

            if (!ReviewCommandKinds.IsAgent(plannedCommand.ExecutionKind))
                await EnsureCandidateDependenciesAsync(plannedCommand, ct);

            // AGT-2820: the plan froze a budget for the prompt as authored.
            // The authoritative diff is appended here, at execution time, so
            // the budget is re-derived against what the model actually has to
            // read. The executed budget - never the frozen one - is what the
            // evidence and any violation report.
            var (command, launch) = ReviewCommandKinds.IsAgent(plannedCommand.ExecutionKind)
                ? await PrepareAgentCommandAsync(plannedCommand, artifacts, ct)
                : (plannedCommand, ReviewAspectLaunch.Plain);

            if (ComposeScenarioDiskAdmission.IsComposeScenario(command))
            {
                var disk = ComposeScenarioDiskGate(command.StepId);
                if (!disk.Admit)
                {
                    throw await InfrastructureFailureAsync(
                        ComposeScenarioDiskAdmission.DiskLowClassification,
                        disk.RefusalSummary(command.StepId, CommandLine(command) ?? command.FileName),
                        commands,
                        artifacts,
                        ct);
                }
            }

            var execution = ReviewCommandKinds.IsAgent(command.ExecutionKind)
                ? await _agentCommands.RunAsync(command, launch, ct)
                : preset ?? await RunCommandAsync(command, RepositoryPath, ct, concurrent: true);
            ThrowIfDiskFull(execution.Process);
            if (!ReviewCommandKinds.IsAgent(command.ExecutionKind))
            {
                RecordCandidateDependencyLoss(command.StepId);
                lastCandidateStep = command.StepId;
            }
            if (MissingRequiredTests(command, execution) is { } missingRequired)
            {
                commands.Add(await AddCommandEvidenceAsync(command.StepId, command.Aspect, command.FileName,
                    command.Arguments, headBefore, treeBefore, execution.Process, execution.StartedAt,
                    execution.FinishedAt, execution.Signal, command.TimeoutSeconds, "verification", "candidate",
                    null, null, false, false, null, artifacts, ct, command, envelope: execution.Envelope));
                verdicts.Add(new(command.Aspect, "concerns", ReviewRequiredTestPolicy.Incomplete,
                    $"{command.StepId}: {missingRequired}", $"command:{command.StepId}", "completed required tests"));
                return;
            }
            if (AspectCommandTimedOut(command, execution))
            {
                // AGT-2749 addendum (2026-09-07 19:20): a review aspect call
                // killed on its own timeout is a budget problem, not a
                // broken toolchain. Before this check it fell into
                // AgentCommandUnavailable() below and was classified
                // ToolUnavailable - exit=124 on every card whose CLI budget
                // was too small, most visibly Claude aspect calls under the
                // old flat 60s budget.
                commands.Add(await AddCommandEvidenceAsync(
                    command.StepId,
                    command.Aspect,
                    command.FileName,
                    command.Arguments,
                    headBefore,
                    treeBefore,
                    execution.Process,
                    execution.StartedAt,
                    execution.FinishedAt,
                    execution.Signal,
                    command.TimeoutSeconds,
                    "verification",
                    "candidate",
                    baselineSha: null,
                    comparison: null,
                    retryPerformed: false,
                    dependencyCacheHit: false,
                    dependencyCache: null,
                    artifacts,
                    ct,
                    command,
                    execution.AgentUsage, envelope: execution.Envelope));
                throw await InfrastructureFailureAsync(
                    "AspectTimeout",
                    $"Review aspect '{command.StepId}' violated review-command budget on " +
                    $"model '{command.Model ?? "unspecified"}'; it was killed on its timeout, " +
                    $"not on its toolchain, and says nothing about the reviewed change: " +
                    $"{CommandLine(command)}; exit={execution.Process.ExitCode}; " +
                    $"budget={BudgetSummary(command.TimeoutSeconds, execution, command.Model)}.",
                    commands,
                    artifacts,
                    ct);
            }

            if (execution.Signal == "stalled")
            {
                commands.Add(await AddCommandEvidenceAsync(
                    command.StepId,
                    command.Aspect,
                    command.FileName,
                    command.Arguments,
                    headBefore,
                    treeBefore,
                    execution.Process,
                    execution.StartedAt,
                    execution.FinishedAt,
                    execution.Signal,
                    command.TimeoutSeconds,
                    "verification",
                    "candidate",
                    baselineSha: null,
                    comparison: null,
                    retryPerformed: false,
                    dependencyCacheHit: false,
                    dependencyCache: null,
                    artifacts,
                    ct,
                    command,
                    execution.AgentUsage, envelope: execution.Envelope));
                throw await InfrastructureFailureAsync(
                    "CommandStalled",
                    $"Review command '{command.StepId}' produced no output for its whole silence " +
                    $"window and was killed: {CommandLine(command)}; " +
                    $"{FailureDetail(execution.Process)}; " +
                    $"budget={BudgetSummary(command.TimeoutSeconds, execution, command.Model)}.",
                    commands,
                    artifacts,
                    ct);
            }

            if (StalledWithoutCpuProgress(execution))
            {
                commands.Add(await AddCommandEvidenceAsync(
                    command.StepId,
                    command.Aspect,
                    command.FileName,
                    command.Arguments,
                    headBefore,
                    treeBefore,
                    execution.Process,
                    execution.StartedAt,
                    execution.FinishedAt,
                    execution.Signal,
                    command.TimeoutSeconds,
                    "verification",
                    "candidate",
                    baselineSha: null,
                    comparison: null,
                    retryPerformed: false,
                    dependencyCacheHit: false,
                    dependencyCache: null,
                    artifacts,
                    ct,
                    command,
                    execution.AgentUsage, envelope: execution.Envelope));
                throw await InfrastructureFailureAsync(
                    NoCpuProgressClassification,
                    NoProgressSummary("Review command", command.StepId, CommandLine(command), execution),
                    commands,
                    artifacts,
                    ct);
            }

            var modelUnknown = AgentModelUnknownToCli(command, execution.Process);
            var cliRefusal = ReviewCliRefusalPolicy.Classify(command, execution.Process,
                execution.AgentUsage is not null);
            if (modelUnknown || MissingToolchain(execution.Process)
                || AgentCommandUnavailable(command, execution.Process)
                || cliRefusal is not null || execution.CheckoutReadFailure is not null)
            {
                commands.Add(await AddCommandEvidenceAsync(
                    command.StepId,
                    command.Aspect,
                    command.FileName,
                    command.Arguments,
                    headBefore,
                    treeBefore,
                    execution.Process,
                    execution.StartedAt,
                    execution.FinishedAt,
                    execution.Signal,
                    command.TimeoutSeconds,
                    "verification",
                    "candidate",
                    baselineSha: null,
                    comparison: null,
                    retryPerformed: false,
                    dependencyCacheHit: false,
                    dependencyCache: null,
                    artifacts,
                    ct,
                    command,
                    execution.AgentUsage, envelope: execution.Envelope));
                if (execution.CheckoutReadFailure is { } checkoutFailure)
                    throw await InfrastructureFailureAsync(
                        ReviewCheckoutReadPolicy.FailureClassification,
                        $"The reviewer could not read the checkout on host '{_lease.HostId}' " +
                        $"(Codex read-only sandbox, step '{command.StepId}'): {checkoutFailure}",
                        commands, artifacts, ct);
                var lostScope = AbsentCandidateScopes().FirstOrDefault(scope => !unpreparedScopes.Contains(scope.Scope));
                var remover = lostScope is null ? null : candidateDependencyRemovers.GetValueOrDefault(lostScope.Scope);
                // AGT-3420: a CLI that refuses its model failed on the
                // project's review setting, not on this host's toolchain.
                if (modelUnknown)
                    throw await InfrastructureFailureAsync(
                        ReviewModelConfigurationPolicy.Classification,
                        ReviewModelConfigurationPolicy.Summary(command.StepId, command.CliType, command.Model) +
                        $" {CommandLine(command)}; exit={execution.Process.ExitCode}.",
                        commands,
                        artifacts,
                        ct);
                // AGT-3748: a tool or module the restored entry should carry is
                // gone. Move that entry aside so the next review on this host
                // prepares a fresh one instead of failing the same way.
                var quarantined = cliRefusal is null && lostScope is null
                    ? QuarantineRestoredCache(candidateCache, command.StepId, execution.Process)
                    : null;
                throw await InfrastructureFailureAsync(
                    cliRefusal ?? (lostScope is null ? "ToolUnavailable" : "DependencyDirectoryMissing"),
                    lostScope is null
                        ? $"Review command '{command.StepId}' could not use its declared toolchain: " +
                          $"{CommandLine(command)}; exit={execution.Process.ExitCode}; " +
                          $"cause={cliRefusal ?? "tool unavailable"}; detail={FailureDetail(execution.Process)}; " +
                          $"budget={BudgetSummary(command.TimeoutSeconds, execution, command.Model)}." +
                          (quarantined is null ? "" : $" quarantinedCacheEntry={quarantined}.")
                        : $"Candidate dependency scope '{lostScope.Scope}' disappeared after step " +
                          $"'{remover ?? command.StepId}' while '{command.StepId}' ran; " +
                          $"exit={execution.Process.ExitCode}.",
                    commands, artifacts, ct);
            }

            if (TmpMountTornDownDuringBuild(execution.Process))
            {
                commands.Add(await AddCommandEvidenceAsync(
                    command.StepId,
                    command.Aspect,
                    command.FileName,
                    command.Arguments,
                    headBefore,
                    treeBefore,
                    execution.Process,
                    execution.StartedAt,
                    execution.FinishedAt,
                    execution.Signal,
                    command.TimeoutSeconds,
                    "verification",
                    "candidate",
                    baselineSha: null,
                    comparison: null,
                    retryPerformed: false,
                    dependencyCacheHit: false,
                    dependencyCache: null,
                    artifacts,
                    ct,
                    command,
                    execution.AgentUsage, envelope: execution.Envelope));
                throw await InfrastructureFailureAsync(
                    ReviewInfraAttributionPolicy.TmpMountTornDownClassification,
                    $"Review command '{command.StepId}' failed with a torn-down-/tmp signature " +
                    "(MSB1025, SocketException (99), or a NuGet mkdtemp ENOENT), not a product failure: " +
                    $"{CommandLine(command)}; exit={execution.Process.ExitCode}; " +
                    $"budget={BudgetSummary(command.TimeoutSeconds, execution, command.Model)}.",
                    commands,
                    artifacts,
                    ct);
            }

            var retryPerformed = false;
            ReviewCallUsage? initialFinderUsage = null;
            if (ReviewCommandKinds.IsAgent(command.ExecutionKind)
                && execution.Process.Success
                && string.Equals(
                    ParseVerdict(command, execution.Process).Classification,
                    "review:unparseable",
                    StringComparison.OrdinalIgnoreCase))
            {
                _log($"review aspect '{command.StepId}' returned an unparseable verdict; retrying that aspect once");
                if (command.FindingVerifier is not null)
                    initialFinderUsage = CodeQualityFindingVerifier.CallUsage(execution);
                execution = await _agentCommands.RunAsync(command,
                    ReviewAspectLaunch.Plain with { TechnicalRetry = true }, ct);
                retryPerformed = true;
                if (!execution.Process.Success || execution.Signal is not null)
                {
                    throw new ReviewInfrastructureException(
                        execution.Signal == "timeout" ? "AspectTimeout" : "ToolUnavailable",
                        $"Review aspect '{command.StepId}' failed while retrying an unparseable verdict: "
                        + $"exit={execution.Process.ExitCode}; signal={execution.Signal ?? "none"}.");
                }
            }

            ReviewVerdictDto? visualResult = null;
            var secondPassJudged = false;
            if (ReviewsPictures(command) && ReviewCommandKinds.IsAgent(command.ExecutionKind)
                && execution.Process.Success && execution.Signal is null
                && VisualReviewScreenshotBundle.Continuation(AttemptRoot) is { } continuation)
            {
                var first = ReviewVerdictCitationPolicy.Normalize(
                    ParseVerdict(command, execution.Process), semanticAspect: true);
                var followUp = plannedCommand with { StepId = plannedCommand.StepId + "-pass-2" };
                var (nextCommand, nextLaunch) = await PrepareAgentCommandAsync(
                    followUp, artifacts, ct, continuation, first);
                CommandExecution? next = null;
                try
                {
                    next = await _agentCommands.RunAsync(nextCommand, nextLaunch, ct);
                }
                catch (Exception ex) when (ex is ReviewInfrastructureException or IOException or TimeoutException
                    || ex is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    _log($"second visual review pass failed: {ex.Message}");
                }
                var second = next is { Process.Success: true, Signal: null, CheckoutReadFailure: null }
                    && !AgentCommandUnavailable(nextCommand, next.Process)
                    ? ReviewVerdictCitationPolicy.Normalize(ParseVerdict(nextCommand, next.Process), semanticAspect: true) : null;
                if (second?.Classification == ReviewCommandVerdictPolicy.UnparseableClassification)
                    second = null;
                secondPassJudged = second is not null;
                visualResult = VisualReviewEvidence.Combine(first, second);
                _log($"visual review input tokens pass 1={execution.AgentUsage?.InputTokens} " +
                     $"pass 2={next?.AgentUsage?.InputTokens}");
                artifacts.Add(await WriteArtifactAsync("review-visual-pass-2.txt",
                    second is null ? "The second visual review pass failed for a technical reason." : next!.Process.StdOut,
                    includeContent: true, ct));
                execution = execution with
                {
                    FinishedAt = next?.FinishedAt ?? _utcNow(),
                    AgentUsage = RemoteAgentUsage.Sum(execution.AgentUsage, next?.AgentUsage),
                };
            }

            ReviewVerdictDto? contentClaim = null;
            if (ReviewCommandKinds.IsAgent(command.ExecutionKind)
                && execution.Process.Success
                && ParseVerdict(command, execution.Process) is var claim
                && ReviewContentClaimPolicy.NeedsItems(claim))
            {
                _log($"review aspect '{command.StepId}' claims missing content without the text and file; repeating that aspect once");
                var repetition = await _agentCommands.RunAsync(
                    command with { Prompt = command.Prompt + ReviewContentClaimPolicy.RepetitionRequest(claim) },
                    ReviewAspectLaunch.Plain with { TechnicalRetry = true }, ct);
                retryPerformed = true;
                if (repetition.Process.Success && repetition.Signal is null && repetition.CheckoutReadFailure is null)
                {
                    // The command evidence holds the reply that decides; keep the first one readable too.
                    artifacts.Add(await WriteArtifactAsync(
                        $"review-first-reply-{SafeSegment(command.StepId)}.txt", execution.Process.StdOut, includeContent: true, ct));
                    contentClaim = claim;
                    execution = repetition with
                    {
                        StartedAt = execution.StartedAt,
                        AgentUsage = RemoteAgentUsage.Sum(execution.AgentUsage, repetition.AgentUsage),
                    };
                }
                else
                {
                    // A reviewer that could not run named nothing and withdrew nothing.
                    _log($"review aspect '{command.StepId}' could not be repeated: exit={repetition.Process.ExitCode} " +
                         $"signal={repetition.Signal ?? "none"}; its first verdict stands");
                    execution = execution with
                    {
                        AgentUsage = RemoteAgentUsage.Sum(execution.AgentUsage, repetition.AgentUsage),
                    };
                }
            }

            string? setupChangeReason = null;
            if (!ReviewCommandKinds.IsAgent(command.ExecutionKind)
                && execution.Signal is null
                && ReviewTestReportPolicy.NeedsSetupCheck(command, execution.Process))
            {
                var baseline = await ResolveBaselineShaAsync(ct);
                var diff = await ProcessRunner.RunAsync(
                    "git", ["diff", "--name-status", baseline, _subject.ExpectedResultSha],
                    RepositoryPath, environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
                if (diff.Success)
                    setupChangeReason = ReviewTestReportPolicy.SetupChangeReason(diff.StdOut.Split(
                        ['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
            }

            if (!ReviewCommandKinds.IsAgent(command.ExecutionKind)
                && execution.Signal is null
                && (execution.Process.ExitCode == 0
                    || ReviewTestReportPolicy.HasExplicitMissingReport(execution.Process))
                && ReviewTestReportPolicy.Missing(command, execution.Process, setupChangeReason is not null))
            {
                commands.Add(await AddCommandEvidenceAsync(
                    command.StepId, command.Aspect, command.FileName, command.Arguments,
                    headBefore, treeBefore, execution.Process, execution.StartedAt,
                    execution.FinishedAt, execution.Signal, command.TimeoutSeconds,
                    "verification", "candidate-report-first", null, null, false, false, null,
                    artifacts, ct, command, envelope: execution.Envelope));
                _log($"review candidate step={command.StepId} produced no test report; retrying once");
                await EnsureRetryDependenciesAsync(
                    RepositoryPath, "candidate", command.StepId, commands, artifacts, ct);
                execution = await RunCommandAsync(command, RepositoryPath, ct);
                retryPerformed = true;
                await EnsureRetryDependenciesAsync(
                    RepositoryPath, "candidate", command.StepId, commands, artifacts, ct);
                if (ReviewHostFailurePolicy.Classify(command, execution.Process, execution.AgentUsage is not null) is not null)
                {
                    commands.Add(await AddCommandEvidenceAsync(
                        command.StepId, command.Aspect, command.FileName, command.Arguments,
                        headBefore, treeBefore, execution.Process, execution.StartedAt,
                        execution.FinishedAt, execution.Signal, command.TimeoutSeconds,
                        "verification", "candidate", null, null, true, false, null,
                        artifacts, ct, command, envelope: execution.Envelope));
                    await ThrowIfHostFailureAsync(
                        "Review report retry", command, execution, candidateCache, commands, artifacts, ct);
                }
                if (execution.Signal is null
                    && ReviewTestReportPolicy.Missing(command, execution.Process, setupChangeReason is not null))
                {
                    commands.Add(await AddCommandEvidenceAsync(
                        command.StepId, command.Aspect, command.FileName, command.Arguments,
                        headBefore, treeBefore, execution.Process, execution.StartedAt,
                        execution.FinishedAt, execution.Signal, command.TimeoutSeconds,
                        "verification", "candidate", null, null, true, false, null,
                        artifacts, ct, command, envelope: execution.Envelope));
                    var reason = setupChangeReason;
                    if (reason is null)
                    {
                        var baseline = await ResolveBaselineShaAsync(ct);
                        var diff = await ProcessRunner.RunAsync(
                            "git", ["diff", "--name-status", baseline, _subject.ExpectedResultSha],
                            RepositoryPath, environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
                        if (diff.Success)
                            reason = ReviewTestReportPolicy.SetupChangeReason(diff.StdOut.Split(
                                ['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
                    }
                    var reportPath = ReviewTestReportPolicy.MissingReportPath(
                        execution.Process,
                        Path.Combine(ArtifactPath, ArtifactName("candidate", command.StepId, "stdout")));
                    var summary = $"Review test step '{command.StepId}' exited {execution.Process.ExitCode} " +
                        $"without a parseable test report after one retry; " +
                        $"{ReviewTestReportPolicy.MissingPhase(execution.Process)}; report path: {reportPath}.";
                    if (reason is null)
                    {
                        throw await InfrastructureFailureAsync(
                            ReviewTestReportPolicy.MissingReportClassification,
                            summary, commands, artifacts, ct);
                    }
                    verdicts.Add(new ReviewVerdictDto(
                        command.Aspect, "block", ReviewTestReportPolicy.MissingReportClassification,
                        summary + " Delivery changed " + reason + ".",
                        $"command:{command.StepId}; path:{reason.Split(':')[^1].Trim()}",
                        "a parseable test report",
                        new DeliveryFailureDiagnosisResult(
                            DeliveryFailureDiagnosis.Product, 1, [reason])));
                    return;
                }
            }

            var declaredQuarantine = QuarantinePartition(ParsedTestFailures(execution.Process));
            if (!ReviewCommandKinds.IsAgent(command.ExecutionKind)
                && ReviewTestFailureAttribution.IsTestCommand(command)
                && !execution.Process.Success && execution.Signal is null
                && execution.Process.ExitCode is > 0 and < 124 && declaredQuarantine.AllQuarantined
                && !ReviewTestFailureAttribution.TestHostAborted(execution.Process.StdOut + execution.Process.StdErr))
            {
                commands.Add(await AddCommandEvidenceAsync(
                    command.StepId, command.Aspect, command.FileName, command.Arguments,
                    headBefore, treeBefore, execution.Process, execution.StartedAt, execution.FinishedAt,
                    execution.Signal, command.TimeoutSeconds, "verification", "candidate", null, null,
                    retryPerformed, false, null, artifacts, ct, command, envelope: execution.Envelope));
                verdicts.Add(new(command.Aspect, "pass", "TestQuarantine",
                    "Quarantined failures did not block: " + string.Join(", ", declaredQuarantine.Ignored
                        .Select(hit => $"{hit.Test} ({hit.Card}, until {hit.ExpiresOn:yyyy-MM-dd})")),
                    $"command:{command.StepId}", "none"));
                PurgeStepTemp(command.StepId);
                return;
            }

            BaselineComparison? comparison = null;
            CommandExecution? cleanRepeat = null;
            CommandExecution? confirmation = null;
            ReviewCommandEvidenceDto? firstRequiredFailure = null;
            if (command.RequiredTests is not null && !execution.Process.Success)
            {
                // Keep the completed candidate result if a control cannot run.
                firstRequiredFailure = await AddCommandEvidenceAsync(command.StepId, command.Aspect, command.FileName,
                    command.Arguments, headBefore, treeBefore, execution.Process, execution.StartedAt,
                    execution.FinishedAt, execution.Signal, command.TimeoutSeconds, "verification", "candidate-before-controls",
                    null, null, false, false, null, artifacts, ct, command, envelope: execution.Envelope);
                commands.Add(firstRequiredFailure);
            }
            if (!ReviewCommandKinds.IsAgent(command.ExecutionKind) && !execution.Process.Success)
            {
                var (measured, missingReport) = await CompareToBaselineAsync(
                    command,
                    execution.Process,
                    commands,
                    artifacts,
                    ct);
                if (missingReport is not null)
                {
                    if (retryPerformed || execution.Signal is not null || execution.Process.ExitCode is <= 0 or >= 124)
                        throw await InfrastructureFailureAsync(
                            missingReport.Classification, missingReport.Message, commands, artifacts, ct);

                    commands.Add(await AddCommandEvidenceAsync(
                        command.StepId, command.Aspect, command.FileName, command.Arguments,
                        headBefore, treeBefore, execution.Process, execution.StartedAt,
                        execution.FinishedAt, execution.Signal, command.TimeoutSeconds,
                        "verification", "candidate-report-first", null, null, false, false, null,
                        artifacts, ct, command, envelope: execution.Envelope));
                    RecordCandidateDependencyLoss($"{command.StepId} baseline comparison");
                    // A targeted repeat could miss a failure hidden by the incomplete report.
                    var repeat = await RunCleanRepeatAsync(command, command, [], commands, artifacts, ct,
                        role: ReviewRepeatFilterPolicy.CandidateReportRetryRolePrefix + command.StepId);
                    if (repeat.Signal is not null || !repeat.Process.Success
                        || ReviewTestReportPolicy.Missing(command, repeat.Process)
                        || !ReviewBaselineTestResultPolicy.HasResult([], repeat.Process.StdOut, repeat.Process.StdErr)
                        || ReviewTestFailureAttribution.TestHostAborted(repeat.Process.StdOut + repeat.Process.StdErr))
                        throw await InfrastructureFailureAsync(
                            missingReport.Classification, missingReport.Message, commands, artifacts, ct);

                    verdicts.Add(new(command.Aspect, "pass", "BaselineUnavailableCandidatePassed",
                        $"Baseline unavailable, candidate passed the full test selection on retry. {missingReport.Message}",
                        $"command:{command.StepId}", "none"));
                    PurgeStepTemp(command.StepId);
                    return;
                }
                comparison = RequireBaselineComparison(measured, command);
                var baselinePassed = comparison is { BaselineExitCode: 0, BaselineHostAborted: false };
                comparison = ApplyDeclaredQuarantine(comparison);
                RecordCandidateDependencyLoss($"{command.StepId} baseline comparison");
                if (execution.Signal != "timeout"
                    && (execution.Signal is not null || execution.Process.ExitCode == 127
                        || execution.Process.ExitCode >= 128))
                {
                    commands.Add(await AddCommandEvidenceAsync(
                        command.StepId, command.Aspect, command.FileName, command.Arguments,
                        headBefore, treeBefore, execution.Process, execution.StartedAt,
                        execution.FinishedAt, execution.Signal, command.TimeoutSeconds,
                        "verification", "candidate", comparison.BaselineSha, comparison,
                        retryPerformed: false, dependencyCacheHit: false, dependencyCache: null,
                        artifacts, ct, command, envelope: execution.Envelope));
                    throw await InfrastructureFailureAsync(
                        execution.Signal == "timeout" || execution.Process.ExitCode == 124
                            ? "CommandTimeout" : "CommandInterrupted",
                        $"Review command '{command.StepId}' did not complete normally: " +
                        $"{CommandLine(command)}; exit={execution.Process.ExitCode}; " +
                        $"signal={execution.Signal ?? "none"}.",
                        commands, artifacts, ct);
                }
                if (comparison is not null)
                {
                    var reviewFlakyTests = ReviewFlakyTestIndex.Discover(RepositoryPath, _log);
                    retryPerformed = true;
                    // The clean repeat records its own clean-repeat evidence;
                    // the candidate evidence below keeps the first run, so a
                    // failure the repeat cleared stays visible to diagnosis.
                    var failedTests = QuarantinePartition(ParsedTestFailures(execution.Process)).Blocking;
                    var repeatCommand = command.RequiredTests is not null ? command : ReviewTargetedRerunPolicy.Select(
                        command, failedTests, execution.Process.StdOut + "\n" + execution.Process.StdErr,
                        execution.Signal);
                    _log($"review clean repeat step={command.StepId} scope=" +
                         (ReferenceEquals(repeatCommand, command) ? "full" : "failed-classes"));
                    cleanRepeat = await RunCleanRepeatAsync(
                        command, repeatCommand, failedTests, commands, artifacts, ct);
                    if (baselinePassed && comparison.BaselineFailures.Count == 0
                        && failedTests.Count > 0 && execution.Signal is null && execution.Process.ExitCode is > 0 and < 124
                        && cleanRepeat is { Signal: null, Process.Success: true }
                        && !ReviewTestReportPolicy.Missing(command, cleanRepeat.Process)
                        && !ReviewTestFailureAttribution.TestHostAborted(cleanRepeat.Process.StdOut + cleanRepeat.Process.StdErr)
                        && !ReviewTestFailureAttribution.TestHostAborted(execution.Process.StdOut + execution.Process.StdErr))
                    {
                        // Resolve a split on the same delivery tree with one more isolated measurement.
                        confirmation = await RunCleanRepeatAsync(command, repeatCommand, failedTests,
                            commands, artifacts, ct, ReviewRepeatFilterPolicy.ConfirmationRole);
                        cleanRepeat = confirmation;
                    }
                    if (MissingToolchain(cleanRepeat.Process))
                    {
                        commands.Add(await AddCommandEvidenceAsync(
                            command.StepId,
                            command.Aspect,
                            command.FileName,
                            command.Arguments,
                            headBefore,
                            treeBefore,
                            execution.Process,
                            execution.StartedAt,
                            execution.FinishedAt,
                            execution.Signal,
                            command.TimeoutSeconds,
                            "verification",
                            "candidate",
                            comparison.BaselineSha,
                            comparison: null,
                            retryPerformed: true,
                            dependencyCacheHit: false,
                            dependencyCache: null,
                            artifacts,
                            ct, envelope: execution.Envelope));
                        throw await InfrastructureFailureAsync(
                            "ToolUnavailable",
                            $"Review retry '{command.StepId}' lost its declared toolchain; " +
                            $"exit={cleanRepeat.Process.ExitCode}; budget={BudgetSummary(command.TimeoutSeconds, cleanRepeat, command.Model)}.",
                            commands,
                            artifacts,
                            ct);
                    }
                    if (cleanRepeat.Signal is not null || cleanRepeat.Process.ExitCode is 124 or < 0 or >= 128
                        || ((execution.Signal is not null || execution.Process.ExitCode is 124 or < 0)
                            && !cleanRepeat.Process.Success))
                    {
                        commands.Add(await AddCommandEvidenceAsync(
                            command.StepId, command.Aspect, command.FileName, command.Arguments,
                            headBefore, treeBefore, execution.Process, execution.StartedAt,
                            execution.FinishedAt, execution.Signal, command.TimeoutSeconds,
                            "verification", "candidate", comparison.BaselineSha, comparison,
                            retryPerformed: true, dependencyCacheHit: false, dependencyCache: null,
                            artifacts, ct, command, envelope: execution.Envelope));
                        throw await InfrastructureFailureAsync(
                            cleanRepeat.Signal == "timeout" || cleanRepeat.Process.ExitCode == 124
                                || execution.Signal == "timeout" || execution.Process.ExitCode == 124
                                ? "CommandTimeout" : "CommandInterrupted",
                            $"Review retry '{command.StepId}' did not complete normally: " +
                            $"{CommandLine(command)}; exit={cleanRepeat.Process.ExitCode}; " +
                            $"signal={cleanRepeat.Signal ?? "none"}.",
                            commands, artifacts, ct);
                    }
                    if (StalledWithoutCpuProgress(cleanRepeat))
                    {
                        commands.Add(await AddCommandEvidenceAsync(
                            command.StepId,
                            command.Aspect,
                            command.FileName,
                            command.Arguments,
                            headBefore,
                            treeBefore,
                            execution.Process,
                            execution.StartedAt,
                            execution.FinishedAt,
                            execution.Signal,
                            command.TimeoutSeconds,
                            "verification",
                            "candidate",
                            comparison.BaselineSha,
                            comparison: null,
                            retryPerformed: true,
                            dependencyCacheHit: false,
                            dependencyCache: null,
                            artifacts,
                            ct, envelope: execution.Envelope));
                        throw await InfrastructureFailureAsync(
                            NoCpuProgressClassification,
                            NoProgressSummary(
                                "Review retry",
                                command.StepId,
                                CommandLine(command),
                                cleanRepeat),
                            commands,
                            artifacts,
                            ct);
                    }
                    if (TmpMountTornDownDuringBuild(cleanRepeat.Process))
                    {
                        commands.Add(await AddCommandEvidenceAsync(
                            command.StepId,
                            command.Aspect,
                            command.FileName,
                            command.Arguments,
                            headBefore,
                            treeBefore,
                            execution.Process,
                            execution.StartedAt,
                            execution.FinishedAt,
                            execution.Signal,
                            command.TimeoutSeconds,
                            "verification",
                            "candidate",
                            comparison.BaselineSha,
                            comparison: null,
                            retryPerformed: true,
                            dependencyCacheHit: false,
                            dependencyCache: null,
                            artifacts,
                            ct, envelope: execution.Envelope));
                        throw await InfrastructureFailureAsync(
                            ReviewInfraAttributionPolicy.TmpMountTornDownClassification,
                            $"Review retry '{command.StepId}' failed with a torn-down-/tmp signature " +
                            "(MSB1025, SocketException (99), or a NuGet mkdtemp ENOENT), not a product failure; " +
                            $"exit={cleanRepeat.Process.ExitCode}; budget={BudgetSummary(command.TimeoutSeconds, cleanRepeat, command.Model)}.",
                            commands,
                            artifacts,
                            ct);
                    }
                    if (confirmation is not null
                        && (ReviewTestFailureAttribution.TestHostAborted(confirmation.Process.StdOut + confirmation.Process.StdErr)
                            || ReviewTestReportPolicy.Missing(command, confirmation.Process)))
                    {
                        commands.Add(await AddCommandEvidenceAsync(command.StepId, command.Aspect, command.FileName,
                            command.Arguments, headBefore, treeBefore, execution.Process, execution.StartedAt,
                            execution.FinishedAt, execution.Signal, command.TimeoutSeconds, "verification", "candidate",
                            comparison.BaselineSha, comparison, true, false, null, artifacts, ct, command,
                            envelope: execution.Envelope));
                        throw await InfrastructureFailureAsync("CleanRepeatUnavailable",
                            $"Confirmation of {command.StepId} produced no completed test measurement.", commands, artifacts, ct);
                    }
                    comparison = comparison.Reclassify(
                        QuarantinePartition(SubjectFailures(command, cleanRepeat.Process)).Blocking,
                        reviewFlakyTests,
                        repeatPassed: cleanRepeat.Process.Success && cleanRepeat.Signal is null);
                }
                var requiredComparison = RequireBaselineComparison(comparison, command);
                var backendChanged = await BackendChangedAgainstBaselineAsync(command, requiredComparison.BaselineSha, ct);
                IReadOnlyList<string> assertionTests = cleanRepeat is null || ReviewBaselineModes.IsExitStatus(command.BaselineMode)
                    || !ReviewTestFailureAttribution.IsTestCommand(command)
                    ? [] : ReviewTestFailureAttribution.AssertionsNeedingControl(
                        requiredComparison.InitialFailures,
                        QuarantinePartition(ParsedTestFailures(cleanRepeat.Process)).Blocking,
                        requiredComparison.BaselineFailures);
                if (command.RequiredTests is not null && cleanRepeat is not null)
                    assertionTests = requiredComparison.InitialFailures
                        .Intersect(QuarantinePartition(ParsedTestFailures(cleanRepeat.Process)).Blocking, StringComparer.Ordinal)
                        .Except(requiredComparison.BaselineFailures, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                else if (backendChanged == false) assertionTests = [];
                IReadOnlyList<ReviewAssertionEvidenceDto> assertionProofs = assertionTests.Count == 0 ? []
                    : await MeasureAssertionsAsync(command, requiredComparison, assertionTests,
                        execution, cleanRepeat!, backendChanged, artifacts, ct);
                var cacheDefect = await RepeatCachedBaselineCleanAsync(
                    command, requiredComparison, execution, cleanRepeat, commands, artifacts, ct);
                comparison = cacheDefect is not null
                    // The clean baseline repeat is the merge base's
                    // real state; the cached red result was not.
                    ? requiredComparison with { BaselineExitCode = 0, Diagnosis = cacheDefect }
                    : requiredComparison with
                    {
                        Diagnosis = assertionProofs.Count > 0
                            ? ReviewTestFailureAttribution.DiagnoseAssertions(assertionProofs)
                            : (ReviewTestFailureAttribution.IsTestCommand(command)
                                     && !ReviewBaselineModes.IsExitStatus(command.BaselineMode)
                            ? ReviewTestFailureAttribution.Diagnose(
                                        requiredComparison.InitialFailures,
                                        cleanRepeat is null ? null : QuarantinePartition(ParsedTestFailures(cleanRepeat.Process)).Blocking,
                                        requiredComparison.BaselineFailures,
                                        requiredComparison.BaselineExitCode,
                                        command.RequiredTests is null && ReviewTestFailureAttribution.IsBackendTestCommand(command),
                                        backendChanged,
                                        cleanRepeat is null
                                            ? [execution.Process.StdOut + execution.Process.StdErr]
                                            : [execution.Process.StdOut + execution.Process.StdErr,
                                                cleanRepeat.Process.StdOut + cleanRepeat.Process.StdErr])
                            : null)
                            ?? (IsBuildCommand(command) && requiredComparison.BaselineExitCode != 0
                            ? new DeliveryFailureDiagnosisResult(
                                IntegrationBranchDefectClassification, 1,
                                [$"build {command.StepId} was already red on the integration branch"])
                            : !ReviewBaselineModes.IsExitStatus(command.BaselineMode)
                              && requiredComparison.BaselineExitCode != 0
                              && requiredComparison.BaselineFailures.Count > 0
                              && cleanRepeat is not null
                              && ReviewBaselineTestResultPolicy.HasResult(
                                  QuarantinePartition(ParsedTestFailures(cleanRepeat.Process)).Blocking,
                                  cleanRepeat.Process.StdOut, cleanRepeat.Process.StdErr)
                                ? DiagnoseRedTestBaseline(requiredComparison)
                            : await DiagnoseFailureAsync(
                                command, requiredComparison, execution, cleanRepeat, ct)),
                    };
                if (confirmation is not null && comparison.Diagnosis?.ChargesCard == true)
                {
                    var repeatedFailures = requiredComparison.InitialFailures.Intersect(
                        ParsedTestFailures(confirmation.Process), StringComparer.Ordinal).ToArray();
                    comparison = comparison with
                    {
                        Diagnosis = repeatedFailures.Length == 0
                            ? new(DeliveryFailureDiagnosis.FirstOccurrence, 0.2,
                                ["The confirmation did not reproduce an original candidate failure."])
                            : comparison.Diagnosis with { Evidence = comparison.Diagnosis.Evidence.Append(
                                $"2/3 candidate runs failed {string.Join(", ", repeatedFailures)} (initial and confirmation). " +
                                "The first clean repeat and 1/1 baseline runs passed.").ToArray() },
                    };
                }
                else if (confirmation is { Signal: null, Process.Success: true } &&
                    commands.Count(item => item.StepId == command.StepId && item.Phase == "clean-repeat"
                        && item.RepeatObservation is not null && item.ExitCode == 0) == 2)
                {
                    comparison = comparison with { Diagnosis = new(DeliveryFailureDiagnosis.Environment, 1,
                        [ReviewUnattributedTestFailurePolicy.EvidencePrefix +
                         "1/3 candidate runs failed; both repeats observed the tests passing and 1/1 baseline runs passed."]) };
                }
                if (assertionProofs.Count > 0)
                    comparison = comparison with
                    {
                        AssertionEvidence = assertionProofs,
                        NewFailures = assertionTests,
                    };
                if (assertionTests.Count > ReviewRepeatFilterPolicy.MaximumAssertionControls)
                    comparison = comparison with { Diagnosis = comparison.Diagnosis! with
                    {
                        Evidence = comparison.Diagnosis.Evidence.Append(
                            $"Exact-test controls limited to {ReviewRepeatFilterPolicy.MaximumAssertionControls} of {assertionTests.Count} assertions.").ToArray(),
                    } };
                if (command.RequiredTests is null && (assertionProofs.Count == 0 || comparison.Diagnosis?.ChargesCard == true)
                    && ReviewMeasurementPolicy.MustMeasureTargetMerge(comparison.BaselineSha,
                        _integrationHeadSha, comparison.BaselineExitCode, execution.Process.ExitCode))
                    comparison = await MeasureRepairedTargetAsync(command, comparison, commands, artifacts, ct);
                if (comparison.Diagnosis?.Classification == DeliveryFailureDiagnosis.Environment
                    && confirmation is not { Signal: null, Process.Success: true }
                    && candidateCache is not null)
                {
                    // The diagnosis invalidates the cache entry, but later
                    // candidate commands still need their prepared workspace.
                    // Remove only its scope markers so the next command runs
                    // preparation again without the baseline path moving deps.
                    foreach (var message in candidateCache.Discard("diagnosed-environment"))
                        _log(message);
                    foreach (var scope in candidateScopes)
                    {
                        var marker = Path.Combine(
                            ResolveWorkingDirectory(RepositoryPath, scope.WorkingSubdir),
                            DependencyPreparationState.MarkerFileName);
                        if (File.Exists(marker)) File.Delete(marker);
                        _log($"review candidate dependency invalidated scope={scope.WorkingSubdir} after step={command.StepId}");
                    }
                    candidateCache = null;
                }
                else if (cacheDefect is not null && candidateCache is not null)
                {
                    // The candidate failed on the same cached state its clean
                    // repeat did not have. Only the entry goes; this
                    // workspace keeps its dependencies for the next steps.
                    foreach (var message in candidateCache.Discard(cacheDefect.Classification))
                        _log(message);
                    candidateCache = null;
                }
            }

            if (comparison is not null)
                comparison = comparison with { Diagnosis = BaselineVerdict(command, comparison).Diagnosis };
            if (firstRequiredFailure is not null)
                commands.Remove(firstRequiredFailure);
            ReviewVerdictDto? qualityResult = null;
            if (recheckMaterial.Count > 0 && CodeQualityReviewPolicy.IsCodeQuality(command.Aspect)
                && ReviewCommandKinds.IsAgent(command.ExecutionKind) && execution.Process.Success)
            {
                (qualityResult, execution) = await CodeQualityRecheck.CompleteAsync(
                    _agentCommands, command, execution, ParseVerdict(command, execution.Process),
                    recheckMaterial, DeliveredFileAsync, ct);
            }
            commands.Add(await AddCommandEvidenceAsync(
                command.StepId,
                command.Aspect,
                command.FileName,
                command.Arguments,
                headBefore,
                treeBefore,
                execution.Process,
                execution.StartedAt,
                execution.FinishedAt,
                execution.Signal,
                command.TimeoutSeconds,
                "verification",
                "candidate",
                comparison?.BaselineSha,
                comparison,
                retryPerformed,
                dependencyCacheHit: false,
                dependencyCache: null,
                artifacts,
                ct,
                command,
                execution.AgentUsage, envelope: execution.Envelope));
            var verdict = comparison is not null ? BaselineVerdict(command, comparison)
                : execution.Signal is null && ReviewTestReportPolicy.EmptySelectionFilter(command, execution.Process) is { } filter
                    ? new ReviewVerdictDto(command.Aspect, "not-applicable", "EmptyTestSelection",
                        $"No tests matched the filter `{filter}`.", $"command:{command.StepId}", "none")
                    : qualityResult ?? ParseVerdict(command, execution.Process);
            if (contentClaim is not null)
                verdict = ReviewContentClaimPolicy.SettleRepetition(contentClaim,
                    verdict.Classification == ReviewCommandVerdictPolicy.UnparseableClassification ? null : verdict);
            if (ReviewContentClaimPolicy.FileToCheck(verdict) is { } expectedIn
                && await DeliveredFileAsync(expectedIn, ct) is { } deliveredFile)
                artifacts.Add(await WriteArtifactAsync(
                    ReviewContentClaimPolicy.FileArtifactName(command.Aspect), deliveredFile, includeContent: true, ct));
            if (ConceptRemoteReviewPolicy.IsMaterialUnavailable(verdict))
                throw await InfrastructureFailureAsync(
                    ConceptRemoteReviewPolicy.MaterialUnavailable, ConceptRemoteReviewPolicy.MaterialFailureSummary(verdict),
                    commands, artifacts, ct);
            if (ReviewsPictures(command))
            {
                var answered = (visualResult ?? verdict).Classification != ReviewCommandVerdictPolicy.UnparseableClassification;
                verdict = VisualReviewEvidence.EnforceMissingScreenshots(visualResult ?? verdict,
                    containedDeliveryPaths ?? reviewedTargetPaths ?? await DeliveryChangedPathsAsync(ct),
                    VisualReviewScreenshotBundle.HasReadableAfterScreenshot(AttemptRoot),
                    VisualReviewScreenshotBundle.TransferError(AttemptRoot));
                if (VisualReviewScreenshotBundle.Comparison(AttemptRoot, _subject.Plan.DesignReference) is { } designComparison)
                    verdict = designComparison.Enforce(verdict);
                verdict = verdict with
                {
                    Pictures = answered ? VisualReviewScreenshotBundle.JudgedPictures(AttemptRoot, secondPassJudged) : [],
                };
            }
            var isSemantic = ReviewCommandKinds.IsAgent(command.ExecutionKind);
            if (isSemantic && command.FindingVerifier is not null && execution.Process.Success)
            {
                verdict = await CodeQualityFindingVerifier.VerifyAsync(_agentCommands, command, verdict,
                    _subject.OpenFindings, containedDeliveryPaths ?? reviewedTargetPaths ?? [],
                    reviewMaterialBaseSha!, _subject.ExpectedResultSha,
                    initialFinderUsage, ct);
            }
            else if (isSemantic)
                verdict = CodeQualityReviewPolicy.Normalize(verdict, command.Prompt);
            verdicts.Add(ReviewVerdictCitationPolicy.Normalize(verdict, isSemantic));
            // Purging the attempt temp directory under running aspects would
            // delete their files; the aspect phase purges once when it ends.
            if (!ReviewCommandKinds.IsAgent(command.ExecutionKind))
                PurgeStepTemp(command.StepId);
        }

        async Task<(ReviewCommandDto Command, ReviewAspectLaunch Launch)> PrepareAgentCommandAsync(
            ReviewCommandDto plannedCommand, List<ReviewArtifactEvidenceDto> artifacts, CancellationToken ct,
            VisualScreenshotIndex? continuation = null, ReviewVerdictDto? previous = null)
        {
            var command = plannedCommand;
            var screenshots = string.Empty;
            if (ReviewsPictures(command))
            {
                screenshots = VisualReviewScreenshotBundle.PromptSection(_visualScreenshotEvidence, RepositoryPath,
                    AttemptRoot, _subject.Plan.DesignReference, continuation);
                var instructions = previous is null ? VisualReviewEvidence.CoverageInstructions
                    : VisualReviewEvidence.FollowUp(previous);
                screenshots = instructions + screenshots;
            }
            var authored = string.Equals(command.Aspect, "concept-fit", StringComparison.OrdinalIgnoreCase)
                ? ConceptRemoteReviewPolicy.PrepareCheckoutPrompt(command.Prompt!)
                : command.Prompt!;
            var skillLength = command.ImplementationSkillBlockLength;
            if (skillLength < 0 || skillLength > authored.Length || skillLength > ReviewAspectBudgetDefaults.MaximumContextCharacters)
                throw new InvalidDataException("Invalid implementation skill block length in review plan.");
            var skillBlock = skillLength == 0 ? string.Empty : authored[^skillLength..];
            if (skillLength != 0) authored = authored[..^skillLength];
            var quality = CodeQualityReviewPolicy.IsCodeQuality(command.Aspect);
            if (quality) authored += ReviewFindingIdentity.ReviewInstructions(null);
            if (quality && recheckMaterial.Any(item => item.Reason == "Input limit"))
            {
                var omitted = recheckMaterial.Where(item => item.Reason == "Input limit")
                    .Select(item => $"{item.Claim.Id} {item.Claim.Subject}");
                artifacts.Add(await WriteArtifactAsync($"review-recheck-omissions-{SafeSegment(command.StepId)}.txt",
                    string.Join('\n', omitted), includeContent: true, ct));
            }
            var input = ReviewAspectInputBudget.Compose(
                authored, reviewMaterial!, screenshots, string.Empty, 0, skillBlock,
                quality ? ReviewFindingMaterial.Prompt(recheckMaterial) : "");
            if (previous is null && command.SkillOmission is { } omission)
                artifacts.Add(await WriteArtifactAsync(
                    $"review-skill-omission-{SafeSegment(command.StepId)}.txt", omission, includeContent: true, ct));
            var prompt = input.Prompt;
            if (input.Report != "No review input omitted.")
                artifacts.Add(await WriteArtifactAsync(
                    $"review-input-budget-{SafeSegment(command.StepId)}.txt",
                    input.Report, includeContent: true, ct));
            _log($"review-aspect-input step={command.StepId} characters={prompt.Length} " +
                 $"limit={ReviewAspectInputBudget.MaximumCharacters} omissions={input.Report != "No review input omitted."}");
            var budget = ReviewAspectBudgetPolicy.Derive(
                command.CliType,
                command.Model,
                command.ThinkingLevel,
                ReviewAspectBudgetPolicy.MaterialCharacters(prompt));
            command = command with
            {
                Prompt = prompt,
                TimeoutSeconds = Math.Max(plannedCommand.TimeoutSeconds, budget.Seconds),
            };
            var launch = new ReviewAspectLaunch(
                input.SharedPrefixLength,
                firstUsageObservers.TryRemove(command.StepId, out var observer) ? observer : null);
            _log(
                $"review-aspect-budget step={command.StepId} {budget.Describe()} " +
                $"planned={plannedCommand.TimeoutSeconds}s effective={command.TimeoutSeconds}s");
            return (command, launch);
        }

        async Task<NonBlockingReviewResult> RunNonBlockingReviewerAsync(
            ReviewCommandDto reviewer, ReviewCommandEvidenceDto primary,
            List<ReviewArtifactEvidenceDto> artifacts, CancellationToken ct)
        {
            ReviewCommandEvidenceDto? receipt = null;
            ReviewVerdictDto finding;
            try
            {
                var (command, launch) = await PrepareAgentCommandAsync(reviewer, artifacts, ct);
                var execution = await _agentCommands.RunAsync(command, launch, ct);
                receipt = await AddCommandEvidenceAsync(command.StepId, command.Aspect, command.FileName,
                    command.Arguments, primary.HeadBefore, primary.TreeBefore, execution.Process,
                    execution.StartedAt, execution.FinishedAt, execution.Signal, command.TimeoutSeconds,
                    "verification", "candidate", null, null, false, false, null, artifacts, ct,
                    command, execution.AgentUsage, envelope: execution.Envelope);
                finding = execution.CheckoutReadFailure is not null
                    ? Unavailable(ReviewCheckoutReadPolicy.FailureClassification)
                    : execution.Signal is not null || !execution.Process.Success
                        ? Unavailable(execution.Signal ?? "CommandFailed")
                        : ParseVerdict(command, execution.Process);
            }
            catch (Exception exception) when (exception is ReviewInfrastructureException
                or IOException or UnauthorizedAccessException)
            {
                _log($"non-blocking-review-unavailable step={reviewer.StepId} {exception.Message}");
                finding = Unavailable((exception as ReviewInfrastructureException)?.Classification ?? "EvidenceUnavailable");
            }

            return new(reviewer.Model!, finding.Status.Trim().ToLowerInvariant() is "pass" or "approve" or "approved"
                ? "pass" : "concerns", finding.Classification, finding.Summary,
                finding.EvidenceChecked, finding.Missing, receipt);

            ReviewVerdictDto Unavailable(string reason) => new(reviewer.Aspect, "concerns", reason,
                $"The non-blocking review could not complete ({reason}).");
        }

        async Task RunAspectsAsync(IReadOnlyList<ReviewCommandDto> aspects)
        {
            using var ledgerGate = new SemaphoreSlim(1, 1);
            var parallelism = _options.ReviewAspectParallelism;
            // Codex receives the stable prefix on stdin, but lead scheduling
            // remains Claude-only until usage receipt cohorts confirm reads.
            var lead = aspects.FirstOrDefault(candidate =>
                string.Equals(candidate.CliType, "claude", StringComparison.OrdinalIgnoreCase)
                && _agentCommands.SharesReviewPrefix(candidate)
                && aspects.Any(sibling => !ReferenceEquals(candidate, sibling)
                    && CompatibleCacheGroup(candidate, sibling)
                    && _agentCommands.SharesReviewPrefix(sibling)));
            TaskCompletionSource? released = null;
            if (lead is not null)
            {
                // AGT-3971: the lead writes the shared prefix to the provider
                // cache; a cache entry is readable once its response streams.
                // Its siblings start on the lead's first streamed usage, when
                // it ends, or after MaximumLead, whichever comes first.
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                released = gate;
                var leadStarted = DateTime.UtcNow;
                firstUsageObservers[lead.StepId] = usage =>
                {
                    var seconds = (DateTime.UtcNow - leadStarted).TotalSeconds;
                    _log(usage.CacheCreationTokens == 0 && usage.CacheReadTokens == 0
                        ? $"review-aspect-cache-unconfirmed step={lead.StepId} leadSeconds={seconds:0.0}; siblings start without a confirmed cache entry"
                        : $"review-aspect-cache-lead step={lead.StepId} leadSeconds={seconds:0.0} " +
                          $"cacheCreationTokens={usage.CacheCreationTokens} cacheReadTokens={usage.CacheReadTokens}");
                    gate.TrySetResult();
                };
                _ = Task.Delay(ClaudeSharedPrefixLaunch.MaximumLead, ct)
                    .ContinueWith(_ => gate.TrySetResult(), TaskScheduler.Default);
            }
            await ReviewAspectFanOut.RunAsync(
                aspects,
                parallelism,
                async (aspect, aspectCt) =>
                {
                    try
                    {
                        await RunAspectAsync(aspect, aspectCt);
                    }
                    finally
                    {
                        if (released is not null && ReferenceEquals(aspect, lead))
                        {
                            firstUsageObservers.TryRemove(lead.StepId, out _);
                            released.TrySetResult();
                        }
                    }
                },
                ct,
                released?.Task,
                // Only a compatible evidence group waits. Other models,
                // settings, overrides and activity scopes start immediately.
                aspect => lead is not null && !ReferenceEquals(aspect, lead)
                    && CompatibleCacheGroup(lead, aspect)
                    && _agentCommands.SharesReviewPrefix(aspect));
            PurgeStepTemp("agent-aspects");

            async Task RunAspectAsync(ReviewCommandDto aspect, CancellationToken aspectCt)
            {
                var aspectCommands = new List<ReviewCommandEvidenceDto>();
                var aspectArtifacts = new List<ReviewArtifactEvidenceDto>();
                var aspectVerdicts = new List<ReviewVerdictDto>();
                var completed = false;
                try
                {
                    await ExecuteCommandAsync(aspect, aspectCommands, aspectArtifacts, aspectVerdicts, aspectCt);
                    if (aspect.NonBlockingReviewer is { } reviewer
                        && aspectCommands.Count == 1 && aspectVerdicts.Count == 1)
                    {
                        aspectVerdicts[0] = aspectVerdicts[0] with
                        {
                            NonBlockingReview = await RunNonBlockingReviewerAsync(
                                reviewer, aspectCommands[0], aspectArtifacts, aspectCt),
                        };
                    }
                    completed = true;
                }
                finally
                {
                    // The attempt's ledgers change only under the gate, which also
                    // serialises the checkpoint writes. A result that arrives after
                    // a sibling stopped the attempt is evidence, not a checkpoint:
                    // the serial loop would not have reached it.
                    await ledgerGate.WaitAsync(CancellationToken.None);
                    try
                    {
                        commands.AddRange(aspectCommands);
                        artifacts.AddRange(aspectArtifacts);
                        verdicts.AddRange(aspectVerdicts);
                        if (completed && !aspectCt.IsCancellationRequested)
                            await SaveCheckpointAsync();
                    }
                    finally
                    {
                        ledgerGate.Release();
                    }
                }
            }
        }

        async Task SaveCheckpointAsync()
        {
            if (checkpoint is null) return;
            await checkpoint(
                new ReviewExecutionCheckpoint(
                    commands.Select(item => item.StepId).ToArray(),
                    commands.Sum(item => Math.Max(
                        0,
                        (item.FinishedAt - item.StartedAt).TotalSeconds)),
                    DateTime.UtcNow,
                    commands.ToArray(),
                    artifacts.ToArray(),
                    verdicts.ToArray(),
                    containedDeliveryPaths,
                    reviewedTargetPaths,
                    reviewedTargetMergeBaseSha,
                    scopedCommands),
                ct);
        }

        var semanticAspects = _subject.Plan.Commands
            .Where(command => ReviewCommandKinds.IsAgent(command.ExecutionKind))
            .Select(command => command.Aspect)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hasBlockingSemanticVerdict = verdicts.Any(verdict => semanticAspects.Contains(verdict.Aspect)
                                                                && ReviewGradingPolicy.IsBlockingToken(verdict.Status));
        var changedPaths = containedDeliveryPaths ?? reviewedTargetPaths
            ?? (hasBlockingSemanticVerdict ? await DeliveryChangedPathsAsync(ct) : []);
        if (hasBlockingSemanticVerdict && _deliveryBaseSha is not null
            && string.Equals(_baselineSha, _subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase))
            containedDeliveryPaths ??= changedPaths;
        if (hasBlockingSemanticVerdict)
        {
            for (var index = 0; index < verdicts.Count; index++)
                if (semanticAspects.Contains(verdicts[index].Aspect))
                    verdicts[index] = ReviewDiffEvidencePolicy.Normalize(
                        ReviewFindingIdentity.BindPriorCitation(verdicts[index], _subject.OpenFindings), changedPaths);
        }
        // Legacy checkpoints can retain verdicts without the paths shown to the reviewer.
        var missingCheckpointMaterial = resume is not null && reviewedTargetPaths is null
            && !hasBlockingSemanticVerdict && commands.Any(command => semanticAspects.Contains(command.Aspect));
        var currentProof = await CurrentProofAsync(ct);
        var proof = currentProof with
        {
            MergeBaseSha = reviewedTargetMergeBaseSha ?? currentProof.MergeBaseSha
                ?? (containedDeliveryPaths is null ? null : _subject.ExpectedResultSha),
            ChangedPaths = containedDeliveryPaths is not null ? [] : missingCheckpointMaterial ? null : changedPaths,
            DeliveryChangedPaths = containedDeliveryPaths,
        };
        // AGT-2749: a lone "concerns" verdict is a reservation, not a refusal
        // (AGT-2706 settled ProductFailure with every aspect pass and one
        // documentation-impact concern). ReviewGradingPolicy is the single
        // place that decides this; only a blocking token fails the review.
        var outcome = ReviewMeasurementPolicy.Outcome(_subject.Plan with { Commands = plannedCommands }, verdicts);
        if (outcome == "Pass" && IntegrationBranchDefectSteps(commands).Count > 0)
            outcome = "IntegrationBranchDefect";
        return new ReviewExecutionEvidence(outcome, proof, commands, artifacts, verdicts);
    }

    private static bool CompatibleCacheGroup(ReviewCommandDto lead, ReviewCommandDto sibling)
    {
        if (!string.Equals(lead.CliType, sibling.CliType, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(lead.Model, sibling.Model, StringComparison.Ordinal)
            || !string.Equals(lead.ThinkingLevel, sibling.ThinkingLevel, StringComparison.Ordinal)
            || !string.Equals(lead.FileName, sibling.FileName, StringComparison.Ordinal)
            || !string.Equals(lead.WorkingSubdir, sibling.WorkingSubdir, StringComparison.Ordinal)
            || !lead.Arguments.SequenceEqual(sibling.Arguments, StringComparer.Ordinal))
            return false;
        // Compare the bounded evidence that will actually reach the CLI, including
        // the optional activity group. The authoritative material is common to
        // this workspace and is inserted at the same marker for every aspect.
        var left = ReviewAspectInputBudget.Compose(lead.Prompt ?? "", "", "");
        var right = ReviewAspectInputBudget.Compose(sibling.Prompt ?? "", "", "");
        return left.SharedPrefixLength > 0 && right.SharedPrefixLength > 0
            && left.Prompt.AsSpan(0, left.SharedPrefixLength)
                .SequenceEqual(right.Prompt.AsSpan(0, right.SharedPrefixLength));
    }

    /// <summary>
    /// Candidate verification steps whose failure the merge base already had
    /// (AGT-2819). Derived from the recorded evidence so a resumed attempt
    /// reaches the same terminal as an uninterrupted one.
    /// </summary>
    private IReadOnlyList<string> IntegrationBranchDefectSteps(
        IReadOnlyList<ReviewCommandEvidenceDto> commands)
        => commands
            .Where(command => string.Equals(command.Phase, "verification", StringComparison.Ordinal)
                              && string.Equals(command.WorkspaceRole, "candidate", StringComparison.Ordinal)
                              && ReviewFailureAttributionPolicy.Attribute(
                                     _subject.Plan.Commands.FirstOrDefault(planned => string.Equals(
                                         planned.StepId,
                                         command.StepId,
                                         StringComparison.Ordinal)),
                                     command)
                                 == ReviewFailureOwner.IntegrationBranch)
            .Select(command => command.StepId)
            .ToArray();

    private async Task<IReadOnlyList<string>> DeliveryChangedPathsAsync(CancellationToken ct)
    {
        try
        {
            var baseline = await ResolveDeliveryBaseAsync(ct);
            var paths = new List<string>();
            var result = await ProcessRunner.RunAsync(
                "git", MergeBaseDiffMaterial.ChangedFileArguments(baseline, _subject.ExpectedResultSha),
                RepositoryPath,
                onStdOut: line =>
                {
                    if (line.Length > 0) paths.Add(line);
                },
                environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
            return result.Success ? paths : [];
        }
        catch (ReviewInfrastructureException exception)
        {
            _log($"review diff evidence unavailable: {exception.Message}");
            return [];
        }
    }

    private async Task<bool?> BackendChangedAgainstBaselineAsync(
        ReviewCommandDto command, string baselineSha, CancellationToken ct)
    {
        if (!ReviewTestFailureAttribution.IsBackendTestCommand(command)) return null;
        var diff = await ProcessRunner.RunAsync(
            "git", ["diff", "--name-only", baselineSha, _subject.ExpectedResultSha],
            RepositoryPath, environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
        if (!diff.Success)
        {
            _log($"review backend attribution diff unavailable step={command.StepId}: exit={diff.ExitCode}");
            return null;
        }
        return ReviewTestFailureAttribution.BackendChanged(
            diff.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    private async Task<ScopedRuntimePlan> PlanScopedReviewAsync(
        ScopedReviewPlanDto source,
        IReadOnlyList<ReviewCommandDto> commands,
        CancellationToken ct)
    {
        try
        {
            var delta = await GitValueAsync(
                ["diff", "--name-status", $"{source.PreviousResultSha}..{_subject.ExpectedResultSha}"],
                ct);
            var changes = ParseScopedDelta(delta);
            var semantic = commands
                .Where(command => ReviewCommandKinds.IsAgent(command.ExecutionKind))
                .ToArray();
            var previous = source.PreviousVerdicts
                .Where(verdict => semantic.Any(command => string.Equals(
                    command.Aspect,
                    verdict.Aspect,
                    StringComparison.OrdinalIgnoreCase)))
                .GroupBy(verdict => verdict.Aspect, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
            var decisions = ScopedReviewPolicy.Plan(new ScopedReviewFacts(
                source.Enabled,
                !string.IsNullOrWhiteSpace(_integrationHeadSha)
                && string.Equals(
                    _integrationHeadSha,
                    source.PreviousIntegrationTipSha,
                    StringComparison.OrdinalIgnoreCase),
                changes.Count,
                source.MaximumDeltaFiles,
                changes.Select(change => change.Path).ToArray(),
                changes.Where(change => change.Removed).Select(change => change.Path).ToArray(),
                previous.Values.Select(verdict => new ScopedReviewAspect(
                    verdict.Aspect,
                    verdict.Status,
                    EvidencePaths(verdict.EvidenceChecked),
                    source.FindingAspects.Contains(verdict.Aspect, StringComparer.OrdinalIgnoreCase))).ToArray()))
                .ToDictionary(decision => decision.Aspect, StringComparer.OrdinalIgnoreCase);
            var runnable = new List<ReviewCommandDto>();
            var carried = new List<ReviewVerdictDto>();
            foreach (var planned in commands)
            {
                var command = planned;
                if (!ReviewCommandKinds.IsAgent(command.ExecutionKind)
                    || command.NonBlockingReviewer is not null
                    || !decisions.TryGetValue(command.Aspect, out var decision)
                    || decision.Run
                    || ReviewsPictures(command)
                    || !previous.TryGetValue(command.Aspect, out var prior))
                {
                    if (ReviewCommandKinds.IsAgent(command.ExecutionKind)
                        && source.FindingAspects.Contains(command.Aspect, StringComparer.OrdinalIgnoreCase)
                        && previous.TryGetValue(command.Aspect, out var raised))
                    {
                        command = command with
                        {
                            Prompt = CodeQualityReviewPolicy.WithPreviousFinding(
                                command.Prompt, source.FromAttemptId, raised),
                        };
                    }
                    runnable.Add(command);
                    continue;
                }
                carried.Add(prior with
                {
                    Classification = "carried-over",
                    NonBlockingReview = null,
                    CarriedOverFrom = source.FromAttemptId,
                });
            }
            _log($"scoped review planned from={source.FromAttemptId} run={runnable.Count} carried={carried.Count} deltaFiles={changes.Count}");
            return new ScopedRuntimePlan(runnable, carried);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _log($"scoped review fell back to full review: {exception.Message}");
            return new ScopedRuntimePlan(commands, []);
        }
    }

    private static IReadOnlyList<string> EvidencePaths(string? evidence)
        => string.IsNullOrWhiteSpace(evidence)
            ? []
            : evidence.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IReadOnlyList<(string Path, bool Removed)> ParseScopedDelta(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        return value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('\t', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(columns => columns.Length >= 2)
            .Select(columns => (Path: columns[^1], Removed: columns[0].StartsWith('D')))
            .ToArray();
    }

    private sealed record ScopedRuntimePlan(
        IReadOnlyList<ReviewCommandDto> Commands,
        IReadOnlyList<ReviewVerdictDto> CarriedVerdicts);

    /// <summary>
    /// Puts the agent-aspect entries of a ledger back in plan order. Aspects
    /// finish in any order, and a resumed attempt holds the aspects it already
    /// completed ahead of the ones it reran; every other entry keeps its place.
    /// </summary>
    internal static void RestorePlanOrder<T>(
        List<T> ledger,
        IReadOnlyList<ReviewCommandDto> plan,
        Func<ReviewCommandDto, string> planKey,
        Func<T, string> key)
    {
        var planIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < plan.Count; index++)
            if (ReviewCommandKinds.IsAgent(plan[index].ExecutionKind))
                planIndex.TryAdd(planKey(plan[index]), index);
        var positions = Enumerable.Range(0, ledger.Count)
            .Where(position => planIndex.ContainsKey(key(ledger[position])))
            .ToArray();
        var ordered = positions
            .Select(position => ledger[position])
            .OrderBy(item => planIndex[key(item)])
            .ToArray();
        for (var index = 0; index < positions.Length; index++)
            ledger[positions[index]] = ordered[index];
    }

    /// <summary>
    /// AGT-5334: a checkpoint written before the scoped plan was persisted
    /// still holds the carried verdicts; their aspects are not run again.
    /// </summary>
    private IReadOnlyList<ReviewCommandDto> WithoutCarriedAspects(
        IReadOnlyList<ReviewCommandDto> commands,
        IReadOnlyList<ReviewVerdictDto> verdicts)
    {
        if (_subject.Plan.ScopedReview is null || (_subject.Plan.CarriedVerdicts?.Count ?? 0) > 0) return commands;
        var carried = verdicts
            .Where(verdict => verdict.CarriedOverFrom is not null)
            .Select(verdict => verdict.Aspect)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return carried.Count == 0
            ? commands
            : commands.Where(command => !ReviewCommandKinds.IsAgent(command.ExecutionKind)
                                        || !carried.Contains(command.Aspect)).ToArray();
    }

    /// <summary>
    /// Drop the previous measurements and their logs before reusing the same artifact names.
    /// </summary>
    private static void RemoveCommandEvidence(
        ICollection<ReviewCommandEvidenceDto> commands,
        ICollection<ReviewArtifactEvidenceDto> artifacts,
        Func<ReviewCommandEvidenceDto, bool> matches)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var timingPrefixes = new List<string>();
        foreach (var item in commands.Where(matches).ToArray())
        {
            names.Add(ArtifactName(item.WorkspaceRole, item.StepId, "stdout"));
            names.Add(ArtifactName(item.WorkspaceRole, item.StepId, "stderr"));
            timingPrefixes.Add($"{SafeSegment(item.WorkspaceRole)}.{SafeSegment(item.StepId)}.timing.");
            commands.Remove(item);
        }
        if (names.Count == 0) return;
        foreach (var artifact in artifacts.Where(item => names.Contains(item.Name)
                     || timingPrefixes.Any(prefix => item.Name.StartsWith(prefix, StringComparison.Ordinal))).ToArray())
            artifacts.Remove(artifact);
    }

    private static bool CanResumeCommand(
        ReviewCommandDto command,
        IReadOnlyList<ReviewCommandEvidenceDto> commands,
        IReadOnlyList<ReviewVerdictDto> verdicts)
    {
        if (!commands.Any(item => string.Equals(item.StepId, command.StepId, StringComparison.Ordinal)))
            return false;

        // Deterministic commands carry their complete result in command
        // evidence. Semantic commands additionally require the persisted
        // verdict, otherwise skipping would manufacture a passing grade from
        // an incomplete checkpoint.
        return !ReviewCommandKinds.IsAgent(command.ExecutionKind)
               || verdicts.Any(item => string.Equals(item.Aspect, command.Aspect, StringComparison.OrdinalIgnoreCase));
    }

    /// <param name="concurrent">
    /// AGT-4654: the step's own candidate run. Only this process gives up the
    /// step's turn on the attempt's shared state, so it may overlap with other
    /// tool steps; the Git reads around it keep the turn.
    /// </param>
    private async Task<CommandExecution> RunCommandAsync(
        ReviewCommandDto command,
        string workingDirectory,
        CancellationToken ct,
        CommandEnvironment? environment = null,
        bool concurrent = false)
    {
        var directory = ResolveWorkingDirectory(workingDirectory, command.WorkingSubdir);
        // AGT-4990: the stage's declared environment over the tree-level one.
        if (command.StageEnvironment is { Count: > 0 } stageEnvironment)
            environment = (environment ?? CandidateProcessEnvironment()).WithStage(stageEnvironment);
        // AGT-4990: admitted with the stage's declared memory, outside the
        // step's turn, and released as soon as the process has ended.
        async Task<CommandExecution> Admitted(Func<Task<CommandExecution>> run)
        {
            using var reservation = await CommandMemory.AcquireAsync(command.StageMemory, ct);
            if (command.StageMemory is not null || command.StageEnvironment is { Count: > 0 })
                _log($"review-command-stage step={command.StepId} {reservation.Describe()} " +
                     $"measurementGroup={command.StageMemory?.MeasurementGroup ?? "none"} " +
                     $"environment={string.Join(',', (command.StageEnvironment ?? TestEnvelope.EmptyEnvironment).Keys.Order(StringComparer.Ordinal))}");
            return await run();
        }
        Task<CommandExecution> Outside(Func<Task<CommandExecution>> run)
            => concurrent && _toolStep.Value is { } step
                ? step.Turn.OutsideAsync(async () =>
                {
                    var execution = await Admitted(run);
                    // A failed step handles its failure (baseline comparison,
                    // repeats, the attempt-wide repeat budget) only after every
                    // earlier step has finished, so those decisions keep the
                    // plan order of the serial loop. It waits without the turn.
                    if (!execution.Process.Success || execution.Signal is not null)
                        await step.EarlierUnitsFinished.WaitAsync(ct);
                    return execution;
                })
                : Admitted(run);
        if (command.RequiredTests is null)
            return await Outside(() => RunCommandAsync(command.StepId, command.FileName, command.Arguments,
                command.TimeoutSeconds, directory, ct, environment));

        var filter = ReviewRequiredTestPolicy.Filter(command.Arguments);
        if (filter is null || command.FileName != "sh")
            throw new ReviewInfrastructureException(ReviewRequiredTestPolicy.Incomplete,
                $"Required test command '{command.StepId}' has no supported VSTest filter.");
        var results = Path.Combine(AttemptRoot, $"vstest-{Guid.NewGuid():N}");
        var head = await GitValueAtAsync(workingDirectory, ["rev-parse", "HEAD"],
            environment ?? CandidateProcessEnvironment(), ct);
        var tree = await GitValueAtAsync(workingDirectory, ["write-tree"],
            environment ?? CandidateProcessEnvironment(), ct);
        try
        {
            var execution = await Outside(() => RunCommandAsync(command.StepId, command.FileName,
                ["-lc", command.Arguments[1] + $" --results-directory \"$1\" --logger 'trx;LogFileName={ReviewDotNetTestRun.FileName}'",
                    "review-vstest", results], command.TimeoutSeconds, directory, ct, environment));
            var reportPath = Path.Combine(results, ReviewDotNetTestRun.FileName);
            var run = ReviewDotNetTestRun.Read(reportPath, filter,
                head, tree, execution.Process, execution.Signal);
            return execution with { Process = execution.Process with
            {
                ReviewTestRun = run,
                ReviewTestReportPath = reportPath,
            } };
        }
        finally
        {
            try { if (Directory.Exists(results)) Directory.Delete(results, recursive: true); }
            catch (IOException exception) { _log($"VSTest report cleanup failed: {exception.Message}"); }
            catch (UnauthorizedAccessException exception) { _log($"VSTest report cleanup failed: {exception.Message}"); }
        }
    }

    private static string? MissingRequiredTests(ReviewCommandDto command, CommandExecution execution)
        => command.RequiredTests is { } selection
            ? ReviewRequiredTestPolicy.Missing(selection, execution.Process.ReviewTestRun,
                execution.Process.ExitCode, execution.Signal) : null;

    private async Task<CommandExecution> RunCommandAsync(
        string stepId,
        string fileName,
        IReadOnlyList<string> arguments,
        int timeoutSeconds,
        string workingDirectory,
        CancellationToken ct,
        CommandEnvironment? environment = null)
    {
        var supplied = environment ?? CandidateProcessEnvironment();
        var declared = supplied.Declared;
        // AGT-4654: a step's processes get the step's share of the envelope's
        // cores, and the frozen MSBuild cap follows that share.
        var lane = _toolStep.Value?.Lane;
        if (lane is not null)
            arguments = ReviewPlanResourcePolicy.ForEnvelope(arguments, lane.Cores);
        using var envelope = WorkerCgroup.PrepareTestCommand(declared, _log,
            supplied.GetValueOrDefault("HOME") ?? HomePath, supplied.GetValueOrDefault("TMPDIR") ?? TempPath,
            processorCount: lane?.Cores);
        var childEnvironment = new Dictionary<string, string?>(supplied, StringComparer.OrdinalIgnoreCase);
        foreach (var key in new[] { "TEST_ENVELOPE_HOME", "TEST_ENVELOPE_TEMP", "TEST_ENVELOPE_CGROUP",
                     "DOTNET_PROCESSOR_COUNT", TestEnvelope.SharedCompilation, TestEnvelope.CompilationId })
            if (envelope.Environment.TryGetValue(key, out var value)) childEnvironment[key] = value;
        await envelope.ProbeSdkAsync(workingDirectory, ct);
        var launch = envelope.Launch(fileName, arguments);
        LastEnvelope = envelope.Fingerprint(declared, stepId);
        var started = DateTime.UtcNow;
        ProcessResult process;
        string? signal = null;
        var noProgressAfter = NoCpuProgressWindow(timeoutSeconds);
        // Owned outside the try so the catch below can tell a wall-clock timeout
        // apart from a tree that stopped consuming CPU.
        CommandProgressWatchdog? watchdog = null;
        // The two hang detectors answer different questions and neither subsumes
        // the other: silence catches a command that keeps burning CPU without
        // ever producing a line, no-CPU-progress catches a tree blocked on a
        // host-shared handle. A blocked tree can trip both; StallDetection lets
        // whichever one actually observes its condition first claim the kill, so
        // the report always names the detector that fired rather than assuming
        // one window is always tighter than the other (AGT-2851: an operator
        // raised the silence window past the no-CPU-progress window and the old
        // "silence always wins" comment stopped matching reality).
        var silenceWindow = SilenceWindow(timeoutSeconds);
        var clock = new CommandOutputClock();
        var stall = new StallDetection();
        if (silenceWindow > TimeSpan.Zero || noProgressAfter > TimeSpan.Zero)
            _log(
                $"review-command-watchdogs step={stepId} silenceWindowSeconds={silenceWindow.TotalSeconds:0} " +
                $"noCpuProgressWindowSeconds={noProgressAfter.TotalSeconds:0} budgetSeconds={Math.Clamp(timeoutSeconds, 1, 7200)}");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 7200)));
            using var silenceWatcher = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            const int reviewStdoutChars = 2 * 1024 * 1024;
            const int reviewStderrChars = 256 * 1024;
            var completeStdout = new BoundedOutputBuffer(reviewStdoutChars);
            var completeStderr = new BoundedOutputBuffer(reviewStderrChars);
            var watching = WatchForSilenceAsync(
                stepId, clock, stall, silenceWindow, timeout, silenceWatcher.Token);
            try
            {
                var boundedProcess = await ProcessRunner.RunAsync(
                    launch.FileName,
                    launch.Arguments,
                    workingDirectory,
                    onStdOut: line =>
                    {
                        clock.Mark();
                        completeStdout.Append(line.Length > reviewStdoutChars
                            ? line[^reviewStdoutChars..] : line);
                    },
                    onStdErr: line =>
                    {
                        clock.Mark();
                        completeStderr.Append(line.Length > reviewStderrChars
                            ? line[^reviewStderrChars..] : line);
                    },
                    environment: childEnvironment,
                    clearEnvironment: true,
                    onStarted: processId => watchdog = new CommandProgressWatchdog(
                        () => ProcessTreeCpu.Sample(processId),
                        noProgressAfter,
                        onStalled: () =>
                        {
                            var sampledCpu = ProcessTreeCpu.Sample(processId);
                            if (!stall.TryRecordNoCpuProgress(
                                    DateTime.UtcNow - started, noProgressAfter, sampledCpu))
                                return; // the silence watchdog already claimed this kill.
                            _log(
                                $"review command stalled step={stepId} pid={processId} " +
                                $"noCpuProgressSeconds={noProgressAfter.TotalSeconds:0} " +
                                $"measuredCpuSeconds={(sampledCpu?.TotalSeconds ?? -1):0.0} action=kill-tree");
                            // Cancelling the run token is what actually reaps the
                            // tree: ProcessRunner kills every descendant on cancel.
                            try { timeout.Cancel(); }
                            catch (ObjectDisposedException) { /* the command already finished */ }
                        }),
                    ct: timeout.Token);
                process = new ProcessResult(
                    boundedProcess.ExitCode,
                    completeStdout.ToString(),
                    completeStderr.ToString());
            }
            finally
            {
                silenceWatcher.Cancel();
                await watching;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested
                                                  && stall.Detector == StallDetector.Silence)
        {
            var silent = stall.Silence!.Value;
            var window = stall.SilenceWindow!.Value;
            process = new ProcessResult(
                -1,
                string.Empty,
                $"Review command '{stepId}' produced no output for {silent.TotalSeconds:F0}s and was " +
                $"killed by the silence watchdog (window {window.TotalSeconds:F0}s) rather than " +
                "holding its review slot for the remaining command budget; detector=silence.");
            signal = "stalled";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested
                                                  && stall.Detector == StallDetector.NoCpuProgress)
        {
            var window = stall.NoCpuProgressWindow!.Value;
            var cpuText = stall.SampledCpu is { } sampled
                ? $"{sampled.TotalSeconds:F1}s of CPU"
                : "no observable CPU";
            process = new ProcessResult(
                -1,
                string.Empty,
                $"Review command '{stepId}' consumed {cpuText} in " +
                $"{stall.CpuElapsed!.Value.TotalSeconds:F0}s against a {window.TotalSeconds:F0}s " +
                "no-CPU-progress window and was killed rather than holding its review slot for the " +
                "remaining command budget; detector=no-cpu-progress.");
            signal = StalledSignal;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            process = new ProcessResult(-1, string.Empty, "Review command timed out.");
            signal = "timeout";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            process = new ProcessResult(
                127,
                string.Empty,
                $"Review step '{stepId}' could not start: {exception.Message}");
        }
        finally
        {
            if (watchdog is not null) await watchdog.DisposeAsync();
        }
        var fingerprint = envelope.Fingerprint(declared, stepId);
        LastEnvelope = fingerprint;
        ThrowIfDiskFull(process);
        if (!process.Success && (TestEnvelope.CanaryFailed(ParsedTestFailures(process))
            || (process.StdOut + process.StdErr).Contains("test envelope attach failed", StringComparison.Ordinal)))
            throw new ReviewInfrastructureException("TestEnvelopeInconclusive", "The test envelope canary failed; the run is inconclusive.");
        return new CommandExecution(process, started, DateTime.UtcNow, signal, Stall: stall.ToDiagnostics())
        { Envelope = fingerprint };
    }

    /// <summary>
    /// Empties the attempt temp directory once a plan step is finished
    /// (AGT-2858). A frozen plan runs preparation, build, several test commands
    /// and the semantic aspects one after another, and without this they all
    /// accumulated until the whole attempt workspace was deleted.
    ///
    /// The unit is the step, not the process: a flake retry is a second run of
    /// the same command and must still see whatever its own first run left in
    /// <c>TMPDIR</c>, exactly as a developer re-running it locally would.
    /// Bounded to paths below this attempt's <see cref="TempRoot"/> by
    /// <see cref="ReviewTempResidue.IsInside"/>, so this executor can never
    /// empty a host-shared or foreign temp directory.
    /// </summary>
    private void PurgeStepTemp(string stepId)
    {
        var purge = ReviewTempResidue.Purge(_toolStep.Value?.Lane.TempPath ?? TempPath, TempRoot);
        if (!purge.Observed) return;
        _log($"review-temp-purged step={stepId} removed={purge.Removed} retained={purge.Retained}");
    }

    /// <summary>
    /// Evidence signal for a command the hang watchdog reaped. Distinct from
    /// <c>timeout</c>: the command still had budget left, it had simply stopped
    /// doing work.
    /// </summary>
    internal const string StalledSignal = "no-progress";

    internal static bool StalledWithoutCpuProgress(CommandExecution execution)
        => execution.Signal == StalledSignal;

    /// <summary>Review report classification for a command the watchdog reaped.</summary>
    internal const string NoCpuProgressClassification = "NoCpuProgress";

    /// <summary>
    /// Names the detector, its effective window, and what was actually measured,
    /// so a card never has to guess which watchdog fired or what threshold it
    /// used (AGT-2851). Falls back to the command's own elapsed wall time only
    /// when no diagnostics were captured, which should not happen for a command
    /// classified <see cref="NoCpuProgressClassification"/>.
    /// </summary>
    private static string NoProgressSummary(
        string subject,
        string stepId,
        string? commandLine,
        CommandExecution execution)
    {
        var stall = execution.Stall;
        var window = stall?.NoCpuProgressWindow?.TotalSeconds ?? 0;
        var elapsed = stall?.CpuElapsed?.TotalSeconds
                      ?? Math.Max(0, (execution.FinishedAt - execution.StartedAt).TotalSeconds);
        var cpuText = stall?.SampledCpu is { } sampled
            ? $"{sampled.TotalSeconds:F1}s of CPU"
            : "no observable CPU";
        return $"{subject} '{stepId}' consumed {cpuText} in {elapsed:F0}s against a {window:F0}s " +
               "no-CPU-progress window and was killed as a hang, not a product failure: " +
               $"{commandLine}; detector=no-cpu-progress; signal={StalledSignal}; elapsed={elapsed:F0}s.";
    }

    private async Task ExecuteProjectPreparationAsync(
        string workspacePath,
        string workspaceRole,
        CommandEnvironment environment,
        ICollection<ReviewCommandEvidenceDto> commands,
        ICollection<ReviewArtifactEvidenceDto> artifacts,
        bool restoreCache,
        CancellationToken ct)
    {
        var definition = ProjectDefinitionReader.ReadWorkspace(workspacePath);
        var command = definition.Parsed?.Commands.Prepare;
        if (string.IsNullOrWhiteSpace(command)) return;

        var head = await GitValueAtAsync(workspacePath, ["rev-parse", "HEAD"], environment, ct);
        var name = $"{workspaceRole}-project-prepare-{Guid.NewGuid():N}.json";
        var manifestPath = Path.Combine(ArtifactPath, name);
        var preparationCache = Path.Combine(ProjectPreparationCacheRoot,
            restoreCache ? SharedPreparationCacheName : name);
        // Recorded before the first write, so a failed or cancelled preparation is removed too.
        if (!restoreCache) _isolatedPreparationCaches[workspacePath] = preparationCache;
        var result = await ProjectPreparationExecutor.RunCodingCheckoutAsync(
            workspacePath, preparationCache, manifestPath, head, _log, ct,
            environmentOverrides: environment);
        ct.ThrowIfCancellationRequested();

        if (File.Exists(manifestPath))
            artifacts.Add(await WriteArtifactAsync(name, await File.ReadAllTextAsync(manifestPath, ct), true, ct));

        if (!result.Succeeded)
        {
            var exitCode = result.ExitCode?.ToString() ??
                (result.FailureKind == PreparationFailureKind.Timeout ? "124 (timeout)" : "unavailable");
            throw await InfrastructureFailureAsync("ProjectPreparationFailed",
                $"Project prepare in workspace '{workspaceRole}' failed: command={command}; exit={exitCode}; " +
                $"detail={result.FailureReason}; output={result.Manifest?.FailureOutputTail ?? result.Output}",
                commands, artifacts, ct);
        }

        environment.ApplyPreparation(result.Environment);
        if (workspaceRole == "candidate") _candidatePreparationEnvironment = result.Environment;
    }

    private async Task<DependencyCacheSession?> ExecutePreparationAsync(
        string workspacePath,
        string workspaceRole,
        string? baselineSha,
        CommandEnvironment environment,
        ICollection<ReviewCommandEvidenceDto> commands,
        ICollection<ReviewArtifactEvidenceDto> artifacts,
        CancellationToken ct,
        bool restoreCache = true,
        bool runProjectPrepare = true)
    {
        if (runProjectPrepare)
            await ExecuteProjectPreparationAsync(workspacePath, workspaceRole, environment, commands, artifacts, restoreCache, ct);

        var preparation = _subject.Plan.Preparation ?? [];
        if (preparation.Count == 0) return null;

        // Cached restore output can refer to the private package paths of an
        // earlier preparation. Keep those dependency entries in this attempt.
        restoreCache &= !environment.HasPreparationBindings;
        var scopes = preparation
            .SelectMany(command => command.DependencyScopes ?? [])
            .GroupBy(scope => scope.WorkingSubdir, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ReviewDependencyScopeDto(
                group.Key,
                group.SelectMany(scope => scope.Lockfiles)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray()))
            .ToArray();
        var cacheRole = workspaceRole.StartsWith("baseline", StringComparison.Ordinal)
            ? "baseline"
            : "candidate";
        var cache = DependencyCacheSession.Create(
            restoreCache ? DependencyCacheRoot : Path.Combine(AttemptRoot, "clean-dependency-cache"),
            _subject.RepositoryId,
            workspacePath,
            scopes,
            _subject.Plan.PreserveGlobs,
            cacheRole,
            _log);
        var cacheMessages = restoreCache ? cache.RestoreComplete() : [];

        foreach (var command in preparation)
        {
            var headBefore = await GitValueAtAsync(
                workspacePath,
                ["rev-parse", "HEAD"],
                environment,
                ct);
            var treeBefore = await GitValueAtAsync(
                workspacePath,
                ["rev-parse", "HEAD^{tree}"],
                environment,
                ct);
            var dependencyDecisions = (command.DependencyScopes ?? [])
                .Select(scope =>
                {
                    var installRoot = ResolveWorkingDirectory(workspacePath, scope.WorkingSubdir);
                    return (InstallRoot: installRoot,
                        Decision: DependencyPreparationState.Evaluate(installRoot, scope));
                })
                .ToArray();
            var installNeeded = !DependencyPreparationSkipPolicy.MaySkip(
                command.CoveredByDependencyScopes,
                dependencyDecisions.Select(item => item.Decision).ToArray());
            if (installNeeded && dependencyDecisions.Length > 0
                && dependencyDecisions.All(item => item.Decision.State == "hit"))
                _log($"dependency-cache hit not covering step={command.StepId}; running preparation");
            CommandExecution execution;
            if (installNeeded)
            {
                // AGT-3748: an install about to rewrite the tree first drops
                // the stamp it may have restored, so an interrupted or failed
                // install never looks like a complete one.
                foreach (var item in dependencyDecisions)
                {
                    var stamp = Path.Combine(item.InstallRoot, DependencyPreparationState.MarkerFileName);
                    if (File.Exists(stamp)) File.Delete(stamp);
                }
                var workingDirectory = ResolveWorkingDirectory(
                    workspacePath,
                    command.WorkingSubdir);
                execution = Directory.Exists(workingDirectory)
                    ? await RunCommandAsync(
                        command.StepId,
                        command.FileName,
                        command.Arguments,
                        command.TimeoutSeconds,
                        workingDirectory,
                        ct,
                        environment)
                    : new CommandExecution(
                        new ProcessResult(
                            127,
                            string.Empty,
                            $"Dependency preparation directory is missing: {workingDirectory}"),
                        DateTime.UtcNow,
                        DateTime.UtcNow,
                        null);
            }
            else
            {
                var now = DateTime.UtcNow;
                var output = string.Join(Environment.NewLine,
                    cacheMessages.Concat(dependencyDecisions.Select(item =>
                        $"dependency-cache hit scope={item.Decision.Scope} " +
                        $"reason={item.Decision.Reason} lockHash={item.Decision.LockHash}")));
                execution = new CommandExecution(new ProcessResult(0, output, string.Empty), now, now, null);
            }

            var evidence = dependencyDecisions
                .Select(item => item.Decision with { InstallRan = installNeeded })
                .ToArray();
            if (installNeeded && execution.Process.Success)
            {
                foreach (var item in dependencyDecisions)
                {
                    if (!string.IsNullOrWhiteSpace(item.Decision.LockHash))
                        DependencyPreparationState.Stamp(item.InstallRoot, item.Decision.LockHash);
                }
            }

            commands.Add(await AddCommandEvidenceAsync(
                command.StepId,
                "preparation",
                command.FileName,
                command.Arguments,
                headBefore,
                treeBefore,
                execution.Process,
                execution.StartedAt,
                execution.FinishedAt,
                execution.Signal,
                command.TimeoutSeconds,
                "preparation",
                workspaceRole,
                baselineSha,
                comparison: null,
                retryPerformed: false,
                dependencyCacheHit: !installNeeded,
                dependencyCache: evidence,
                artifacts,
                ct, envelope: execution.Envelope));

            if (StalledWithoutCpuProgress(execution))
            {
                var failure = await InfrastructureFailureAsync(
                    NoCpuProgressClassification,
                    NoProgressSummary(
                        "Dependency preparation",
                        command.StepId,
                        CommandLine(command),
                        execution),
                    commands,
                    artifacts,
                    ct);
                foreach (var message in cache.SaveComplete()) _log(message);
                throw failure;
            }

            if (!execution.Process.Success || execution.Signal is not null)
            {
                var summary =
                    $"Dependency preparation '{command.StepId}' failed: " +
                    $"command={CommandLine(command)}; exit={execution.Process.ExitCode}; " +
                    $"detail={FailureDetail(execution.Process)}; " +
                    $"budget={BudgetSummary(command.TimeoutSeconds, execution)}; " +
                    $"stdout={ArtifactName(workspaceRole, command.StepId, "stdout")}; " +
                    $"stderr={ArtifactName(workspaceRole, command.StepId, "stderr")}.";
                var failure = await InfrastructureFailureAsync(
                    "PreparationFailed",
                    summary,
                    commands,
                    artifacts,
                    ct);
                foreach (var message in cache.SaveComplete()) _log(message);
                throw failure;
            }
        }

        var incomplete = cache.RecordComplete();
        if (incomplete is not null)
            _log($"dependency-cache prepared workspace not cacheable role={workspaceRole} reason={incomplete}");
        return cache;
    }

    private async Task ThrowIfHostFailureAsync(
        string run,
        ReviewCommandDto command,
        CommandExecution execution,
        DependencyCacheSession? cache,
        ICollection<ReviewCommandEvidenceDto> commands,
        ICollection<ReviewArtifactEvidenceDto> artifacts,
        CancellationToken ct)
    {
        // AGT-5335: every execution passes the same host checks before its
        // result may grade the delivery or enter the baseline store.
        var classification = ReviewHostFailurePolicy.Classify(
            command, execution.Process, execution.AgentUsage is not null);
        if (classification is null) return;
        var budget = BudgetSummary(command.TimeoutSeconds, execution, command.Model);
        if (classification == ReviewHostFailurePolicy.ToolUnavailableClassification)
        {
            var quarantined = QuarantineRestoredCache(cache, command.StepId, execution.Process);
            throw await InfrastructureFailureAsync(
                classification,
                $"{run} '{command.StepId}' could not use its declared toolchain: " +
                $"{CommandLine(command)}; exit={execution.Process.ExitCode}; budget={budget}." +
                (quarantined is null ? "" : $" quarantinedCacheEntry={quarantined}."),
                commands, artifacts, ct);
        }
        throw await InfrastructureFailureAsync(
            classification,
            classification == ReviewInfraAttributionPolicy.TmpMountTornDownClassification
                ? $"{run} '{command.StepId}' failed with a torn-down-/tmp signature " +
                  "(MSB1025, SocketException (99), or a NuGet mkdtemp ENOENT), not a product failure: " +
                  $"{CommandLine(command)}; exit={execution.Process.ExitCode}; budget={budget}."
                : $"{run} '{command.StepId}' was refused by its CLI before grading: " +
                  $"{CommandLine(command)}; exit={execution.Process.ExitCode}; cause={classification}; " +
                  $"detail={FailureDetail(execution.Process)}; budget={budget}.",
            commands, artifacts, ct);
    }

    /// <summary>
    /// AGT-3748: quarantines the entry this workspace restored when a review
    /// command then misses a declared tool or module. Returns the quarantine
    /// path, or null when the dependencies were not restored from the cache.
    /// </summary>
    private string? QuarantineRestoredCache(
        DependencyCacheSession? cache,
        string stepId,
        ProcessResult process)
    {
        if (cache is null || !cache.Restored || !MissingToolchain(process)) return null;
        foreach (var message in cache.Quarantine($"missing-tool step={stepId} exit={process.ExitCode}"))
            _log(message);
        return cache.QuarantinedPath;
    }

    internal async Task<ReviewCommandEvidenceDto> AddCommandEvidenceAsync(
        string stepId,
        string aspect,
        string fileName,
        IReadOnlyList<string> arguments,
        string headBefore,
        string treeBefore,
        ProcessResult process,
        DateTime startedAt,
        DateTime finishedAt,
        string? signal,
        int timeoutSeconds,
        string phase,
        string workspaceRole,
        string? baselineSha,
        BaselineComparison? comparison,
        bool retryPerformed,
        bool dependencyCacheHit,
        IReadOnlyList<ReviewDependencyCacheEvidenceDto>? dependencyCache,
        ICollection<ReviewArtifactEvidenceDto> artifacts,
        CancellationToken ct,
        ReviewCommandDto? plannedCommand = null,
        RemoteAgentUsage? agentUsage = null,
        string? reusedFromAttemptId = null,
        TimeSpan? reusedAge = null,
        string? repeatFilter = null,
        IReadOnlyList<string>? repeatObservedTests = null,
        string? verifyReusedFromAttemptId = null,
        TimeSpan? verifyReusedAge = null,
        string? repeatObservation = null,
        PostMergeEnvelopeFingerprint? envelope = null,
        ReviewCommandVerifyReceiptDto? verifyReceipt = null)
    {
        var stdoutName = ArtifactName(workspaceRole, stepId, "stdout");
        var stderrName = ArtifactName(workspaceRole, stepId, "stderr");
        var includeContent = !process.Success
                             || signal is not null
                             || ReviewCommandKinds.IsAgent(plannedCommand?.ExecutionKind);
        var stdout = await WriteArtifactAsync(stdoutName, process.StdOut, includeContent, ct);
        var stderr = await WriteArtifactAsync(stderrName, process.StdErr, includeContent, ct);
        artifacts.Add(stdout);
        artifacts.Add(stderr);
        var timingArtifacts = await ReviewTestTimingEvidence.CaptureAsync(
            process.StdOut,
            AttemptRoot,
            ArtifactPath,
            $"{SafeSegment(workspaceRole)}.{SafeSegment(stepId)}.timing.{Guid.NewGuid():N}",
            retryPerformed,
            _log,
            ct);
        foreach (var artifact in timingArtifacts) artifacts.Add(artifact);
        var consumed = Math.Max(0, (long)(finishedAt - startedAt).TotalMilliseconds);
        var limit = Math.Clamp(timeoutSeconds, 1, 7200) * 1000L;
        return new ReviewCommandEvidenceDto(
            stepId,
            aspect,
            fileName,
            arguments,
            _subject.ExpectedResultSha,
            headBefore,
            treeBefore,
            startedAt,
            finishedAt,
            process.ExitCode,
            signal,
            stdout.Sha256,
            stderr.Sha256,
            baselineSha,
            comparison?.NewFailures,
            comparison?.PreExistingFailures,
            comparison?.CacheHit ?? reusedFromAttemptId is not null,
            retryPerformed,
            comparison?.FlakyQuarantinedFailures,
            phase,
            workspaceRole,
            new ReviewCommandBudgetEvidenceDto(
                "review-command",
                limit,
                consumed,
                signal == "timeout" || consumed > limit),
            dependencyCacheHit,
            dependencyCache,
            plannedCommand?.ExecutionKind ?? ReviewCommandKinds.Tool,
            "remote",
            _lease.ExecutorId,
            _lease.HostId,
            _lease.AttemptId,
            plannedCommand?.Model ?? agentUsage?.PinnedModel ?? agentUsage?.Model,
            plannedCommand?.ThinkingLevel,
            agentUsage?.InputTokens ?? 0,
            agentUsage?.OutputTokens ?? 0,
            agentUsage?.CacheReadTokens ?? 0,
            agentUsage?.CacheCreationTokens ?? 0,
            agentUsage?.InputIncludesCached,
            reusedFromAttemptId ?? comparison?.ReusedFromAttemptId,
            (long)Math.Max(0, (reusedAge ?? comparison?.ReusedAge ?? TimeSpan.Zero).TotalSeconds),
            comparison?.BaselineExitCode,
            phase == "preparation"
                ? (_subject.Plan.Preparation ?? []).FirstOrDefault(item => item.StepId == stepId)?.LibraryStep
                : plannedCommand?.LibraryStep
                  ?? _subject.Plan.Commands.FirstOrDefault(item => item.StepId == stepId)?.LibraryStep,
            comparison?.Diagnosis,
            repeatFilter,
            repeatObservedTests,
            comparison?.InitialFailures ?? ParsedTestFailures(process),
            verifyReusedFromAttemptId,
            (long)Math.Max(0, (verifyReusedAge ?? TimeSpan.Zero).TotalSeconds),
            !process.Success || signal is not null
                ? ReviewCommandExitDiagnosis.OutputTail(process.StdOut, process.StdErr)
                : null,
            repeatObservation,
            ParsedTestFailures(process).Concat(comparison?.NewFailures ?? []).Concat(comparison?.PreExistingFailures ?? [])
                .Concat(comparison?.InitialFailures ?? []).Distinct(StringComparer.Ordinal)
                .ToDictionary(test => test, test => ReviewCommandExitDiagnosis.FailureMessage(
                    TestFailureMessages.FirstError(process.StdOut + "\n" + process.StdErr, test)),
                    StringComparer.Ordinal),
            plannedCommand?.CliType,
            plannedCommand?.ModelSelection)
        {
            ProviderCause = process.ProviderCause,
            PinnedModel = plannedCommand?.Model,
            ObservedCliType = plannedCommand?.RouteCanaryOccurrence is null ? null : agentUsage?.ObservedCliType,
            ModelMismatch = agentUsage?.ModelMismatch ?? false,
            ModelSource = agentUsage?.ModelSource,
            ModelUsage = agentUsage?.ModelUsage,
            Envelope = envelope,
            QuarantinedFailures = QuarantinePartition(ParsedTestFailures(process)).Ignored,
            AssertionEvidence = comparison?.AssertionEvidence ?? [],
            TestRun = process.ReviewTestRun,
            VerifyReceipt = verifyReceipt ?? ExecutedVerifyReceipt(phase, workspaceRole, plannedCommand, process),
        };
    }

    /// <summary>
    /// The file at the reviewed commit that a content claim names. Report admission
    /// searches it on a server that has no repository. Null leaves the claim unchecked there.
    /// </summary>
    private async Task<string?> DeliveredFileAsync(string path, CancellationToken ct)
    {
        var file = await ProcessRunner.RunAsync("git", ["cat-file", "blob", $"{_subject.ExpectedResultSha}:{path}"],
            RepositoryPath, environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
        return file.Success && Encoding.UTF8.GetByteCount(file.StdOut) <= ReviewContentClaimPolicy.MaximumFileBytes
            ? file.StdOut : null;
    }

    private async Task<ReviewArtifactEvidenceDto> WriteArtifactAsync(
        string name,
        string content,
        bool includeContent,
        CancellationToken ct)
    {
        var path = Path.Combine(ArtifactPath, name);
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(false), ct);
        var bytes = Encoding.UTF8.GetBytes(content);
        return new ReviewArtifactEvidenceDto(
            name,
            "text/plain",
            HashText(content),
            bytes.LongLength,
            includeContent ? Convert.ToBase64String(bytes) : null);
    }

    private async Task<ReviewInfrastructureException> InfrastructureFailureAsync(
        string classification,
        string summary,
        ICollection<ReviewCommandEvidenceDto> commands,
        ICollection<ReviewArtifactEvidenceDto> artifacts,
        CancellationToken ct)
        => new(
            classification,
            summary,
            evidence: new ReviewExecutionEvidence(
                "ReviewInfra",
                await CurrentProofAsync(ct),
                commands.ToArray(),
                artifacts.ToArray(),
                []));

    private static readonly Regex PlanFileReference = new(
        @"(?<![A-Za-z0-9_./-])(?:\./)?[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private async Task<string?> FindPlanSkewAsync(
        IReadOnlyList<ReviewCommandDto> commands, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_subject.Plan.IntegrationRef)) return null;
        var tokens = commands.Where(command => !ReviewCommandKinds.IsAgent(command.ExecutionKind))
            .SelectMany(command => new[] { command.FileName }.Concat(command.Arguments))
            .Concat((_subject.Plan.Preparation ?? []).SelectMany(command =>
                new[] { command.FileName }.Concat(command.Arguments)))
            .SelectMany(value => PlanFileReference.Matches(value).Select(match => match.Value))
            .Select(path => path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (tokens.Length == 0) return null;
        var missing = new List<string>();
        foreach (var path in tokens)
        {
            var local = Path.GetFullPath(Path.Combine(RepositoryPath, path));
            if (!local.StartsWith(RepositoryPath + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                continue;
            var candidate = await ProcessRunner.RunAsync("git", ["cat-file", "-e", $"{_subject.ExpectedResultSha}:{path}"],
                RepositoryPath, environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
            if (!candidate.Success) missing.Add(path);
        }
        if (missing.Count == 0) return null;
        await ResolveBaselineShaAsync(ct);
        var planSha = _subject.Plan.PlanCommitSha ?? _integrationHeadSha!;
        if (!Regex.IsMatch(planSha, "^[0-9a-fA-F]{40,64}$", RegexOptions.CultureInvariant))
            throw new ReviewInfrastructureException("PlanCommitUnavailable", "Review plan has no valid target-branch commit.");
        var commit = await ProcessRunner.RunAsync("git", ["cat-file", "-e", planSha + "^{commit}"],
            RepositoryPath, environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
        if (!commit.Success)
            throw new ReviewInfrastructureException("PlanCommitUnavailable",
                $"Review plan commit {planSha} is not available on the review host.");

        foreach (var path in missing)
        {
            var type = await ProcessRunner.RunAsync("git", ["cat-file", "-t", $"{planSha}:{path}"],
                RepositoryPath, environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
            if (type.Success && type.StdOut.Trim() == "blob") return path;
        }
        return null;
    }

    private async Task<ReviewWorkspaceProofDto> CurrentProofAsync(CancellationToken ct)
    {
        var finalHead = await GitValueAsync("rev-parse", "HEAD", ct);
        var finalTree = await GitValueAsync("rev-parse", "HEAD^{tree}", ct);
        var status = await GitValueAsync("status", "--porcelain", "--untracked-files=all", ct);
        var cacheDirectories = (_subject.Plan.Preparation ?? [])
            .SelectMany(command => command.DependencyScopes ?? [])
            .SelectMany(scope => new[]
            {
                Path.Combine(scope.WorkingSubdir, DependencyPreparationState.DependencyDirectoryName),
                Path.Combine(scope.WorkingSubdir, ".angular"),
            })
            .Concat(_subject.Plan.PreserveGlobs ?? [])
            .Where(path => !path.Contains('*') && !path.Contains('?'))
            .Select(path => path.Replace('\\', '/').Trim('/'))
            .Where(path => path.Length > 0)
            .ToArray();
        var productChanges = status.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(line =>
            {
                var path = line.Length > 3 ? line[3..].Replace('\\', '/') : line.Trim();
                if (path.EndsWith(DependencyPreparationState.MarkerFileName, StringComparison.Ordinal))
                    return false;
                // Evidence can be captured before the final cache save. These
                // generated directories do not make the product tree dirty.
                return !cacheDirectories.Any(directory =>
                    path.Equals(directory, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(directory + '/', StringComparison.OrdinalIgnoreCase));
            })
            .ToArray();
        var dirtyAfter = productChanges.Length > 0
                         || !string.Equals(finalHead, _subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase)
                         || !string.Equals(finalTree, _initialTree, StringComparison.OrdinalIgnoreCase);
        return Proof(_subject.RepositoryId, finalHead, finalTree, dirtyAfter);
    }

    private static void ThrowIfDiskFull(ProcessResult process)
    {
        if (ReviewInfraAttributionPolicy.Attribute(process) == ReviewInfraAttribution.DiskFull)
            throw new ReviewInfrastructureException("DiskFull",
                "Review host disk is full. Free space before retrying. " + FailureDetail(process));
    }

    private static bool MissingToolchain(ProcessResult process)
        => ReviewHostFailurePolicy.MissingToolchain(process);

    /// <summary>
    /// AGT-2750: a <c>PrivateTmp=true</c> unit restart deletes the detached
    /// worker's <c>/tmp</c> mount while it keeps running under
    /// <c>KillMode=process</c>. MSBuild's node pipe and NuGet's global
    /// mutex mkdtemp both fail against the deleted mount, and the command
    /// produces no parseable test output. Without this check
    /// <see cref="SubjectFailures"/> falls back to a single
    /// <c>&lt;unparsed failure&gt;</c> entry that <see cref="BaselineVerdict"/>
    /// then reports as <c>NewTestFailures</c> - an infrastructure incident
    /// graded as a product regression. Checked before baseline comparison so
    /// it never reaches test-failure parsing. The decision itself is pure and
    /// lives in <see cref="ReviewInfraAttributionPolicy"/>, which reads
    /// process-level evidence only (AGT-2857).
    /// </summary>
    private static bool TmpMountTornDownDuringBuild(ProcessResult process)
        => ReviewHostFailurePolicy.TmpMountTornDown(process);

    internal static string FailureDetail(ProcessResult process)
    {
        var source = !string.IsNullOrWhiteSpace(process.StdErr)
            ? process.StdErr
            : process.StdOut;
        if (string.IsNullOrWhiteSpace(source)) return "no process detail";
        var detail = string.Join(' ', source
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (detail.StartsWith(
                "Dependency preparation directory is missing:",
                StringComparison.Ordinal))
            return detail;
        return ReviewFailureText.Shorten(detail, 1_000);
    }

    /// <summary>
    /// AGT-2820: a review command that produces nothing at all is not making
    /// progress, and the command budget is the wrong instrument to notice it -
    /// four stuck reviews would each have waited out two hours. The watchdog
    /// never shortens a command that is still talking; it only cuts one that has
    /// gone completely silent for a window far longer than any real gap in
    /// build or test output.
    /// </summary>
    private TimeSpan SilenceWindow(int timeoutSeconds)
    {
        var configured = _options.CommandSilenceWatchdogSeconds;
        if (configured <= 0) return TimeSpan.Zero;
        // A window that is not strictly tighter than the command budget would
        // only ever fire at, or after, the budget itself - it adds nothing and
        // would turn a short-budget command into a stall report.
        var budget = Math.Clamp(timeoutSeconds, 1, 7200);
        return configured >= budget ? TimeSpan.Zero : TimeSpan.FromSeconds(configured);
    }

    /// <summary>
    /// AGT-2851: a healthy integration suite with <c>ParallelizeTestCollections=
    /// false</c> and long real waits between test classes can sit near 0% CPU for
    /// stretches well past the configured floor without being stuck - the fixed
    /// 900s default killed reviews that would have finished in 20-25 minutes.
    /// The effective window is never smaller than the configured floor, but it
    /// also grows with the command's own budget, so a two-hour verify command
    /// gets a full hour of genuine quiet before its tree is judged blocked.
    /// </summary>
    private TimeSpan NoCpuProgressWindow(int timeoutSeconds)
    {
        var configured = Math.Max(0, _options.ReviewNoCpuProgressSeconds);
        if (configured <= 0) return TimeSpan.Zero;
        var budget = Math.Clamp(timeoutSeconds, 1, 7200);
        var derivedFromBudget = (int)(budget * NoCpuProgressBudgetFraction);
        return TimeSpan.FromSeconds(Math.Max(configured, derivedFromBudget));
    }

    /// <summary>Share of a verify command's own budget the no-CPU-progress floor may grow to.</summary>
    private const double NoCpuProgressBudgetFraction = 0.5;

    private async Task WatchForSilenceAsync(
        string stepId,
        CommandOutputClock clock,
        StallDetection stall,
        TimeSpan silenceWindow,
        CancellationTokenSource kill,
        CancellationToken ct)
    {
        if (silenceWindow <= TimeSpan.Zero) return;
        var poll = TimeSpan.FromSeconds(Math.Clamp(silenceWindow.TotalSeconds / 20, 1, 30));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(poll, ct).ConfigureAwait(false);
                var silent = clock.SilentFor(DateTime.UtcNow);
                if (silent < silenceWindow) continue;
                if (!stall.TryRecordSilence(silent, silenceWindow))
                    return; // the no-CPU-progress watchdog already claimed this kill.
                _log(
                    $"review-command-stalled step={stepId} silentSeconds={silent.TotalSeconds:F0} " +
                    $"window={silenceWindow.TotalSeconds:F0}s; killing the command instead of " +
                    "holding the review slot for the rest of its budget");
                await kill.CancelAsync().ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // The command finished (or its own budget fired) first.
        }
    }

    /// <summary>
    /// AGT-2820: the budget line names the model as well as the limit. A review
    /// killed on its budget is an infrastructure fact about this model on this
    /// host, and an operator reading the card has to be able to tell that from a
    /// verdict about the change without opening the plan.
    /// </summary>
    private static string BudgetSummary(
        int timeoutSeconds,
        CommandExecution execution,
        string? model = null)
    {
        var limit = Math.Clamp(timeoutSeconds, 1, 7200) * 1000L;
        var consumed = Math.Max(0, (long)(execution.FinishedAt - execution.StartedAt).TotalMilliseconds);
        var violated = execution.Signal == "timeout" || consumed > limit;
        var summary = $"review-command limit={limit}ms consumed={consumed}ms " +
                      $"violated={violated.ToString().ToLowerInvariant()}";
        return string.IsNullOrWhiteSpace(model) ? summary : $"{summary} model={model}";
    }

    private static string ArtifactName(string workspaceRole, string stepId, string stream)
        => $"{SafeSegment(workspaceRole)}.{SafeSegment(stepId)}.{stream}.log";

    /// <summary>
    /// AGT-2993: measures the Docker data root (or, where it does not exist, the
    /// review workspace's filesystem) and logs it before a compose scenario step.
    /// </summary>
    private ComposeScenarioDiskDecision ComposeScenarioDiskGate(string stepId)
    {
        var path = Directory.Exists(_options.DockerDataRoot) ? _options.DockerDataRoot : RepositoryPath;
        long? free = null;
        long? total = null;
        try
        {
            var drive = new DriveInfo(path);
            free = drive.AvailableFreeSpace;
            total = drive.TotalSize;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _log($"review-compose-scenario-disk step={stepId} path={path} probe-failed={exception.Message}");
        }
        var decision = ComposeScenarioDiskAdmission.Decide(
            path, free, total, _options.ComposeScenarioMinFreePercent);
        _log(decision.Describe(stepId));
        return decision;
    }

    private static string CommandLine(ReviewPreparationCommandDto command)
        => string.Join(' ', new[] { command.FileName }.Concat(command.Arguments));

    private static string ResolveWorkingDirectory(string workspacePath, string? workingSubdir)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspacePath));
        var candidate = string.IsNullOrWhiteSpace(workingSubdir)
            ? root
            : Path.GetFullPath(Path.Combine(
                root,
                workingSubdir.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.Equals(root, StringComparison.OrdinalIgnoreCase)
            && !candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ReviewInfrastructureException(
                "PreparationPathInvalid",
                $"Command directory escaped the immutable workspace: {workingSubdir}");
        return candidate;
    }

    /// <summary>
    /// AGT-5334: the baseline path depends only on the command, so a worker
    /// that died while measuring it left the worktree that a relaunched worker
    /// would add again. The prune also clears a registration whose folder is
    /// already gone, as after the AGT-5326 restart sweep.
    /// </summary>
    private async Task RemoveLeftoverBaselineWorktreeAsync(string baselinePath, CancellationToken ct)
    {
        if (Directory.Exists(baselinePath))
        {
            _log($"review baseline worktree left by an earlier worker, removing path={baselinePath}");
            var removed = await ProcessRunner.RunAsync(
                "git", ["worktree", "remove", "--force", baselinePath], RepositoryPath,
                environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
            if (!removed.Success && !ResilientDirectory.TryDelete(baselinePath))
                _log($"review baseline worktree removal failed path={baselinePath}: {removed.StdErr.Trim()}");
        }
        var pruned = await ProcessRunner.RunAsync(
            "git", ["worktree", "prune"], RepositoryPath,
            environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
        if (!pruned.Success) _log($"review baseline worktree prune failed: {pruned.StdErr.Trim()}");
    }

    private async Task<(BaselineComparison? Comparison, ReviewInfrastructureException? MissingReport)> CompareToBaselineAsync(
        ReviewCommandDto command,
        ProcessResult subjectResult,
        ICollection<ReviewCommandEvidenceDto> commands,
        ICollection<ReviewArtifactEvidenceDto> artifacts,
        CancellationToken ct)
    {
        var baselineSha = await ResolveBaselineShaAsync(ct);
        var declared = await DeclarationAtAsync(baselineSha, ct);
        var commandHash = CommandHash(command, declared);
        var key = new ReviewBaselineCacheKey(
            _subject.RepositoryId,
            baselineSha,
            commandHash,
            ToolchainFingerprint(command, ProcessEnvironment(declared)),
            TestEnvelope.DeclaredDigest(declared),
            ReviewBaselineResultCache.EnvironmentContractVersion);
        _baselineKeys[(baselineSha, command.StepId)] = key;
        await PruneBaselineCacheAsync(ct);
        var cachePath = ReviewBaselineResultCache.EntryPath(BaselineCacheRoot, key);
        _measuredBaselineCachePaths.Add(cachePath);
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        var cached = await ReviewBaselineResultCache.ReadAsync(
            cachePath, key, TestFailureParserVersion, command.BaselineMode, DateTime.UtcNow, ct);
        if (command.RequiredTests is null && cached is not null && ReviewMeasurementPolicy.MayReuseResult(_subject.Plan.VerifyReuseFromAttemptIds))
            return (await ReuseBaselineResultAsync(command, subjectResult, cached, "hit", artifacts, commands, ct), null);

        var lockPath = cachePath + ".lock";
        await using var cacheLock = await AcquireCacheLockAsync(lockPath, ct);
        cached = await ReviewBaselineResultCache.ReadAsync(
            cachePath, key, TestFailureParserVersion, command.BaselineMode, DateTime.UtcNow, ct);
        if (command.RequiredTests is null && cached is not null && ReviewMeasurementPolicy.MayReuseResult(_subject.Plan.VerifyReuseFromAttemptIds))
            return (await ReuseBaselineResultAsync(command, subjectResult, cached, "hit-after-wait", artifacts, commands, ct), null);

        var baselinePath = Path.Combine(AttemptRoot, $"baseline-{commandHash[..12]}");
        await RemoveLeftoverBaselineWorktreeAsync(baselinePath, ct);
        try
        {
            var worktree = await ProcessRunner.RunAsync(
                "git",
                ["worktree", "add", "--detach", baselinePath, baselineSha],
                RepositoryPath,
                environment: ProcessEnvironment(),
                clearEnvironment: true,
                ct: ct);
            if (!worktree.Success)
                throw BaselineUnavailable(
                    $"Baseline worktree at '{baselineSha}' could not be created: {worktree.StdErr.Trim()}",
                    baselineSha,
                    command);
            return await MeasureBaselineAsync(
                command, subjectResult, baselineSha, declared, commandHash, key, cachePath, baselinePath,
                commands, artifacts, ct);
        }
        finally
        {
            // AGT-5326: the evidence is in the artifacts and the result in the
            // cache by now; a later step that needs this commit reads those.
            await RemoveIsolatedCheckoutAsync(baselinePath, commandHash, worktree: true, command.StepId);
        }
    }

    private async Task<(BaselineComparison? Comparison, ReviewInfrastructureException? MissingReport)> MeasureBaselineAsync(
        ReviewCommandDto command,
        ProcessResult subjectResult,
        string baselineSha,
        IReadOnlyDictionary<string, string> declared,
        string commandHash,
        ReviewBaselineCacheKey key,
        string cachePath,
        string baselinePath,
        ICollection<ReviewCommandEvidenceDto> commands,
        ICollection<ReviewArtifactEvidenceDto> artifacts,
        CancellationToken ct)
    {
        var environment = BaselineProcessEnvironment(commandHash, declared);
        var workspaceRole = $"baseline-{commandHash[..12]}";
        DependencyCacheSession? baselineCache = null;
        CommandExecution execution;
        string baselineHead;
        string baselineTree;
        try
        {
            baselineCache = await ExecutePreparationAsync(
                baselinePath,
                workspaceRole,
                baselineSha,
                environment,
                commands,
                artifacts,
                ct);
            baselineHead = await GitValueAtAsync(
                baselinePath,
                ["rev-parse", "HEAD"],
                environment,
                ct);
            baselineTree = await GitValueAtAsync(
                baselinePath,
                ["rev-parse", "HEAD^{tree}"],
                environment,
                ct);
            var isolatedBuild = await RunPrerequisiteBuildsAsync(
                command, baselinePath, environment, "BaselineUnavailable",
                baselineHead, baselineTree, workspaceRole, baselineSha, "verification", commands, artifacts, ct);
            if (isolatedBuild is { Execution.Process.Success: false })
            {
                var unavailable = BaselineUnavailable(
                    $"Isolated baseline build '{isolatedBuild.Build.StepId}' exited " +
                    $"{isolatedBuild.Execution.Process.ExitCode}; test step '{command.StepId}' could not run.",
                    baselineSha,
                    isolatedBuild.Build);
                throw await InfrastructureFailureAsync(
                    unavailable.Classification, unavailable.Message, commands, artifacts, ct);
            }
            execution = await RunCommandAsync(command, baselinePath, ct, environment);
            commands.Add(await AddCommandEvidenceAsync(
                command.StepId,
                command.Aspect,
                command.FileName,
                command.Arguments,
                baselineHead,
                baselineTree,
                execution.Process,
                execution.StartedAt,
                execution.FinishedAt,
                execution.Signal,
                command.TimeoutSeconds,
                "verification",
                workspaceRole,
                baselineSha,
                comparison: null,
                retryPerformed: false,
                dependencyCacheHit: false,
                dependencyCache: null,
                artifacts,
                ct, envelope: execution.Envelope));
            await ThrowIfHostFailureAsync(
                "Baseline review command", command, execution, baselineCache, commands, artifacts, ct);
            if (MissingRequiredTests(command, execution) is { } missingRequired)
                throw await InfrastructureFailureAsync(ReviewRequiredTestPolicy.Incomplete,
                    $"Merge base {baselineSha}, {command.StepId}: {missingRequired}", commands, artifacts, ct);
            if (StalledWithoutCpuProgress(execution))
            {
                throw await InfrastructureFailureAsync(
                    NoCpuProgressClassification,
                    NoProgressSummary(
                        "Baseline command",
                        command.StepId,
                        CommandLine(command),
                        execution),
                    commands,
                    artifacts,
                    ct);
            }
            if (execution.Signal is not null || execution.Process.ExitCode < 0)
            {
                var unavailable = BaselineUnavailable(
                    $"Baseline command '{command.StepId}' did not complete normally.",
                    baselineSha,
                    command);
                throw await InfrastructureFailureAsync(
                    unavailable.Classification,
                    unavailable.Message,
                    commands,
                    artifacts,
                    ct);
            }
            if (ReviewTestReportPolicy.Missing(command, execution.Process))
            {
                _log($"review baseline step={command.StepId} produced no test report; retrying once");
                await EnsureRetryDependenciesAsync(
                    baselinePath, "baseline", command.StepId, commands, artifacts, ct);
                execution = await RunCommandAsync(command, baselinePath, ct, environment);
                commands.Add(await AddCommandEvidenceAsync(
                    command.StepId, command.Aspect, command.FileName, command.Arguments,
                    baselineHead, baselineTree, execution.Process, execution.StartedAt,
                    execution.FinishedAt, execution.Signal, command.TimeoutSeconds,
                    "verification", workspaceRole + "-report-retry", baselineSha, null, true, false, null,
                    artifacts, ct, envelope: execution.Envelope));
                await EnsureRetryDependenciesAsync(
                    baselinePath, "baseline", command.StepId, commands, artifacts, ct);
                await ThrowIfHostFailureAsync(
                    "Baseline report retry", command, execution, baselineCache, commands, artifacts, ct);
            }
        }
        finally
        {
            // The report retry must finish before this move removes the
            // baseline's dependency directories from its workspace.
            if (baselineCache is not null)
                foreach (var message in baselineCache.SaveComplete()) _log(message);
        }
        var failures = BaselineFailures(command, execution.Process);
        if (ReviewTestReportPolicy.Missing(command, execution.Process))
        {
            // A merge-base test command must report a test result, including
            // when it exits zero. A nonzero run also needs failure names for
            // the comparison; otherwise an unrun suite could be cached and
            // cited as the merge base's measured state.
            var unavailable = BaselineUnavailable(
                UnrunBaselineSummary(command, execution.Process) +
                $"; {ReviewTestReportPolicy.MissingPhase(execution.Process)}" +
                $"; report path: {ReviewTestReportPolicy.MissingReportPath(execution.Process, Path.Combine(ArtifactPath, ArtifactName(workspaceRole + "-report-retry", command.StepId, "stdout")))}",
                baselineSha,
                command);
            if (command.RequiredTests is null && execution.Signal is null
                && execution.Process.ExitCode is >= 0 and < 124 && !MissingToolchain(execution.Process))
                return (null, unavailable);
            throw await InfrastructureFailureAsync(
                unavailable.Classification,
                unavailable.Message,
                commands,
                artifacts,
                ct);
        }
        var entry = new BaselineCacheEntry(
            TestFailureParserVersion,
            key.RepositoryId,
            key.BaselineSha,
            key.CommandHash,
            key.ToolchainFingerprint,
            _lease.AttemptId,
            baselineHead,
            baselineTree,
            execution.Process.ExitCode,
            failures,
            execution.Process.StdOut,
            execution.Process.StdErr,
            DateTime.UtcNow,
            command.BaselineMode,
            key.DeclaredEnvironmentDigest,
            key.EnvironmentContractVersion,
            execution.Envelope);
        if (command.RequiredTests is null)
            await ReviewBaselineResultCache.WriteAsync(cachePath, entry, ct);
        _log(
            $"review baseline cache fill repository={_subject.RepositoryId} baseline={baselineSha} " +
            $"step={command.StepId} mode={command.BaselineMode} exit={execution.Process.ExitCode} " +
            $"failures={failures.Count}");
        return (BaselineComparison.Create(
            baselineSha,
            failures,
            SubjectFailures(command, subjectResult),
            cacheHit: false,
            execution.Process.ExitCode) with
        {
            BaselineHostAborted = ReviewTestFailureAttribution.TestHostAborted(execution.Process.StdOut + execution.Process.StdErr),
        }, null);
    }

    private async Task<CommandExecution> RunCleanRepeatAsync(
        ReviewCommandDto plannedCommand,
        ReviewCommandDto selectedCommand,
        IReadOnlyList<string> failedTests,
        ICollection<ReviewCommandEvidenceDto> commands,
        ICollection<ReviewArtifactEvidenceDto> artifacts,
        CancellationToken ct, string role = "clean-repeat")
    {
        var afterUnreadableBaseline = role.StartsWith(
            ReviewRepeatFilterPolicy.CandidateReportRetryRolePrefix, StringComparison.Ordinal);
        var hash = CommandHash(plannedCommand);
        var path = Path.Combine(AttemptRoot, $"clean-repeat-{hash[..12]}-{Guid.NewGuid():N}");
        var runtimeKey = role == "clean-repeat" ? "clean-" + hash : HashText(path);
        try
        {
            var cloned = await ProcessRunner.RunAsync(
                "git", ["clone", "--shared", "--no-checkout", RepositoryPath, path],
                RepositoryPath, environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
            if (!cloned.Success)
                throw new ReviewInfrastructureException(
                    "CleanRepeatUnavailable", $"Clean repeat clone could not be created: {cloned.StdErr.Trim()}");
            var checkedOut = await ProcessRunner.RunAsync(
                "git", ["checkout", "--detach", _subject.ExpectedResultSha],
                path, environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
            if (!checkedOut.Success)
                throw new ReviewInfrastructureException(
                    "CleanRepeatUnavailable", $"Clean repeat subject could not be checked out: {checkedOut.StdErr.Trim()}");
            var environment = BaselineProcessEnvironment(runtimeKey, _candidateDeclaration!);
            await ExecutePreparationAsync(
                path, role, _subject.ExpectedResultSha, environment,
                commands, artifacts, ct, restoreCache: false);
            var (head, tree) = await ReadSourceAsync();
            var isolatedBuild = await RunPrerequisiteBuildsAsync(
                plannedCommand, path, environment, "CleanRepeatUnavailable",
                head, tree, role, _baselineSha, "clean-repeat", commands, artifacts, ct);
            if (isolatedBuild is { Execution.Process.Success: false })
            {
                return isolatedBuild.Execution;
            }
            if (afterUnreadableBaseline)
            {
                if (isolatedBuild is not null)
                    (head, tree) = await ReadSourceAsync();
                var repeat = await RunCommandAsync(plannedCommand, path, ct, environment);
                commands.Add(await AddCommandEvidenceAsync(
                    plannedCommand.StepId, plannedCommand.Aspect, plannedCommand.FileName, plannedCommand.Arguments,
                    head, tree, repeat.Process, repeat.StartedAt, repeat.FinishedAt, repeat.Signal,
                    plannedCommand.TimeoutSeconds, "verification", "candidate", null, null, true,
                    false, null, artifacts, ct, plannedCommand, envelope: repeat.Envelope));
                return repeat;
            }
            var command = selectedCommand;
            // AGT-3650: the repeat must show that the failed tests ran. Vitest
            // and dotnet test name passing tests only when asked to.
            var repeatEnvironment = environment.With(ReviewRepeatObservationPolicy.VitestReporterVariable, "verbose");
            var execution = await RunCommandAsync(
                ReviewTargetedRerunPolicy.WithPassedTestNames(command), path, ct, repeatEnvironment);
            string? repeatFilter = null;
            IReadOnlyList<string>? observed = null;
            string? observation = null;
            if (!ReferenceEquals(command, plannedCommand))
            {
                repeatFilter = ReviewTargetedRerunPolicy.ClassFilter(failedTests);
                observed = ReviewTargetedRerunPolicy.ObservedPassingFailures(execution.Process.StdOut, failedTests);
                if (execution.Process.Success
                    && observed.Count != failedTests.Select(name => name.Split('(', 2)[0])
                        .Distinct(StringComparer.Ordinal).Count())
                {
                    _log($"review clean repeat step={command.StepId} selected tests missing from output; running full command");
                    command = plannedCommand;
                    execution = await RunCommandAsync(
                        ReviewTargetedRerunPolicy.WithPassedTestNames(command), path, ct, repeatEnvironment);
                    repeatFilter = null;
                    observed = null;
                }
            }
            if (execution.Process.Success
                && ReviewTargetedRerunPolicy.ClassFilter(failedTests) is not null
                && (selectedCommand.FileName is "dotnet" or "sh" or "bash" or "dash"))
            {
                var allObserved = command.RequiredTests is not null
                    ? failedTests.All(test => execution.Process.ReviewTestRun?.Cases.Any(row =>
                        row.Name == test && row.Outcome == "Passed") == true)
                    : ReviewTargetedRerunPolicy.ObservedPassingFailures(execution.Process.StdOut, failedTests).Count
                        == failedTests.Select(name => name.Split('(', 2)[0]).Distinct(StringComparer.Ordinal).Count();
                if (!allObserved && command.RequiredTests is null)
                    throw new ReviewInfrastructureException("CleanRepeatUnavailable",
                        $"Clean repeat '{command.StepId}' exited successfully without reporting every previously failed test.");
                if (allObserved) observation = ReviewRepeatObservation.TestNames;
            }
            else if (execution.Process.Success && ReviewRepeatObservationPolicy.HasTestFileNames(failedTests))
            {
                var proof = ReviewRepeatObservationPolicy.Observe(
                        execution.Process.StdOut + "\n" + execution.Process.StdErr, failedTests)
                    ?? throw new ReviewInfrastructureException("CleanRepeatUnavailable",
                        $"Clean repeat '{command.StepId}' exited successfully without reporting the previously failed " +
                        $"tests or their test files as passed: {string.Join(", ", failedTests)}.");
                observation = proof.Level;
                _log($"review clean repeat step={command.StepId} observation={proof.Level} " +
                     $"tests={string.Join(", ", proof.Tests)}");
            }
            commands.Add(await AddCommandEvidenceAsync(
                command.StepId, command.Aspect, plannedCommand.FileName, plannedCommand.Arguments,
                head, tree, execution.Process, execution.StartedAt, execution.FinishedAt,
                execution.Signal, command.TimeoutSeconds, "clean-repeat", role,
                _baselineSha, comparison: null, retryPerformed: true,
                dependencyCacheHit: false, dependencyCache: null, artifacts, ct,
                plannedCommand, execution.AgentUsage,
                repeatFilter: repeatFilter, repeatObservedTests: observed,
                repeatObservation: observation, envelope: execution.Envelope));
            if (MissingRequiredTests(command, execution) is { } missingRequired)
                throw await InfrastructureFailureAsync(ReviewRequiredTestPolicy.Incomplete,
                    $"Clean repeat, {command.StepId}: {missingRequired}", commands, artifacts, ct);
            if (command.RequiredTests is not null && execution.Process.Success && observation is null)
                throw await InfrastructureFailureAsync(ReviewRequiredTestPolicy.Incomplete,
                    $"Clean repeat, {command.StepId}: previously failed cases were not observed passing.", commands, artifacts, ct);
            return execution;

            async Task<(string Head, string Tree)> ReadSourceAsync()
            {
                var actualHead = await GitValueAtAsync(path, ["rev-parse", "HEAD"], environment, ct);
                var actualTree = await GitValueAtAsync(path, ["rev-parse", "HEAD^{tree}"], environment, ct);
                if (afterUnreadableBaseline)
                {
                    var trackedChanges = await GitValueAtAsync(
                        path, ["status", "--porcelain", "--untracked-files=no"], environment, ct);
                    if (!string.Equals(actualHead, _subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(actualTree, _initialTree, StringComparison.OrdinalIgnoreCase)
                        || trackedChanges.Length > 0)
                        throw new ReviewInfrastructureException("CommandSubjectMismatch",
                            $"The isolated retry of '{plannedCommand.StepId}' has tracked source changes " +
                            "or a different revision after preparation or build.");
                }
                return (actualHead, actualTree);
            }
        }
        finally
        {
            await RemoveIsolatedCheckoutAsync(path, runtimeKey, worktree: false, plannedCommand.StepId);
        }
    }

    /// <summary>Each exact candidate repeat and base control has a fresh checkout and its own tree's envelope.</summary>
    private async Task<IReadOnlyList<ReviewAssertionEvidenceDto>> MeasureAssertionsAsync(
        ReviewCommandDto command, BaselineComparison comparison, IReadOnlyList<string> tests,
        CommandExecution first, CommandExecution clean, bool? backendChanged,
        ICollection<ReviewArtifactEvidenceDto> artifacts, CancellationToken ct)
    {
        var proofs = new List<ReviewAssertionEvidenceDto>();
        var required = command.RequiredTests is not null;
        var measurements = new Dictionary<(string Filter, bool Baseline), (CommandExecution Execution,
            bool BlockedByBuild, ReviewCommandEvidenceDto? Evidence)>();

        async Task<(CommandExecution Execution, bool BlockedByBuild, ReviewCommandEvidenceDto? Evidence)> MeasureAsync(
            ReviewCommandDto narrowed, string filter, string role, bool baseline)
        {
            // Sibling rows share the method invocation, but each row needs its own proof.
            if (!required && measurements.TryGetValue((filter, baseline), out var prior)) return prior;
            var sha = baseline ? comparison.BaselineSha : _subject.ExpectedResultSha;
            var workspaceRole = baseline ? "baseline-" + role + "-control" : role + "-candidate";
            var local = new List<ReviewCommandEvidenceDto>();
            var run = await RunCleanBaselineAsync(narrowed, sha, local, artifacts, ct, workspaceRole);
            var result = (run.Execution, run.BlockedByBuild, local.LastOrDefault(item => item.StepId == command.StepId));
            if (!required) measurements[(filter, baseline)] = result;
            return result;
        }

        foreach (var test in tests.Take(ReviewRepeatFilterPolicy.MaximumAssertionControls))
        {
            var filter = ReviewRepeatFilterPolicy.ExactTestFilter(test, allowTheoryRows: true);
            var fingerprint = ReviewTestFailureAttribution.AssertionFingerprint(AttemptRoot, command.StepId, test, first.Process);
            ReviewCommandEvidenceDto? repeat = null, control = null;
            string? repeatFingerprint = null;
            string? reason = null;
            if (comparison.BaselineHostAborted
                || ReviewTestFailureAttribution.TestHostAborted(first.Process.StdOut + first.Process.StdErr)
                || ReviewTestFailureAttribution.TestHostAborted(clean.Process.StdOut + clean.Process.StdErr))
                reason = "test-host crash interrupted the mixed run";
            else if (first.Signal is not null || clean.Signal is not null
                || first.Process.ExitCode is not (> 0 and < 124) || clean.Process.ExitCode is not (> 0 and < 124))
                reason = "mixed run did not complete normally";
            else if (!required && ReviewTestFailureAttribution.IsBackendTestCommand(command) && backendChanged != true)
                reason = "backend diff does not establish a changed backend";
            else if (filter is null)
                reason = "test name unavailable or unsafe for an exact method filter";
            else if (fingerprint is null)
                reason = "first run has no unambiguous assertion fingerprint";
            else
            {
                var narrowed = ReviewTargetedRerunPolicy.Select(command, [test], exactTest: true);
                if (ReferenceEquals(narrowed, command))
                    reason = "candidate exact-test repeat cannot safely select the test name";
                else
                {
                    narrowed = ReviewTargetedRerunPolicy.WithPassedTestNames(narrowed);
                    try
                    {
                        var role = $"assertion-{SafeSegment(command.StepId)}-{proofs.Count + 1}";
                        var measured = await MeasureAsync(narrowed, filter, role, baseline: false);
                        repeat = measured.Evidence;
                        repeatFingerprint = ReviewTestFailureAttribution.AssertionFingerprint(
                            AttemptRoot, command.StepId, test, measured.Execution.Process);
                        if (ReviewTestFailureAttribution.TryObserveExactCandidateRepeat(
                            measured.Execution, measured.BlockedByBuild, repeat,
                            required, test, fingerprint, repeatFingerprint, out reason))
                        {
                            // Like the class repeat, retain the frozen arguments and record the narrowing separately.
                            repeat = repeat with { RepeatFilter = filter, Arguments = command.Arguments };
                            var baseline = await MeasureAsync(narrowed, filter, role, baseline: true);
                            control = baseline.Evidence;
                            var passed = required
                                ? control is not null && ReviewRequiredTestPolicy.ObservedExactCase(control, test, "Passed")
                                : ReviewTestFailureAttribution.ObservedExactPass(baseline.Execution.Process.StdOut, test);
                            if (control is not null)
                                control = control with
                                {
                                    RepeatFilter = filter, RepeatObservedTests = passed ? [test] : [], Arguments = command.Arguments,
                                };
                            if (ReviewTestFailureAttribution.TestHostAborted(baseline.Execution.Process.StdOut + baseline.Execution.Process.StdErr))
                                reason = "base exact-test control aborted its test host";
                            else if (baseline.BlockedByBuild || control is null || baseline.Execution.Signal is not null
                                || !baseline.Execution.Process.Success
                                || !passed)
                                reason = "base exact-test control unavailable, failed, or did not observe the selected test passing";
                        }
                    }
                    catch (ReviewInfrastructureException exception) when (exception.Classification != "ProjectPreparationFailed")
                    {
                        var stage = repeat is null ? "candidate exact-test repeat" : "base exact-test control";
                        reason = $"{stage} unavailable: {exception.Classification}: {exception.Message}";
                    }
                }
            }
            proofs.Add(new(test, filter, fingerprint, repeatFingerprint, repeat, control, reason));
        }
        return proofs;
    }

    /// <summary>
    /// AGT-3430: the candidate's clean repeat passed but the baseline, run on
    /// cached state, was red. Before the card or the integration branch is
    /// blamed the baseline runs once more from a clean clone without the
    /// dependency cache. Green returns the diagnosis that names the cache and
    /// evicts its entries; red keeps today's integration-branch attribution
    /// (null). At most one such repeat runs per attempt; the recorded
    /// evidence, not process state, says whether it already ran, so a resumed
    /// attempt keeps the bound.
    /// </summary>
    private async Task<DeliveryFailureDiagnosisResult?> RepeatCachedBaselineCleanAsync(
        ReviewCommandDto command,
        BaselineComparison comparison,
        CommandExecution first,
        CommandExecution? cleanRepeat,
        ICollection<ReviewCommandEvidenceDto> commands,
        ICollection<ReviewArtifactEvidenceDto> artifacts,
        CancellationToken ct)
    {
        var baselineRole = _baselineKeys.TryGetValue((comparison.BaselineSha, command.StepId), out var baselineKey)
            ? $"baseline-{baselineKey.CommandHash[..12]}" : null;
        var dependencyCacheHit = commands.Any(item => item.Phase == "preparation"
            && item.WorkspaceRole == baselineRole
            && ReviewCachedBaselinePolicy.RanOnCachedDependencies(item));
        var facts = new CachedBaselineFacts(
            cleanRepeat is { Signal: null, Process.Success: true },
            comparison.BaselineExitCode,
            comparison.CacheHit,
            dependencyCacheHit,
            commands.Any(item => item.WorkspaceRole == ReviewCachedBaselinePolicy.WorkspaceRole));
        if (!ReviewCachedBaselinePolicy.ShouldRepeat(facts)) return null;

        var classification = ReviewCachedBaselinePolicy.Classification(comparison.CacheHit);
        var cache = comparison.CacheHit ? "baseline result cache" : "dependency cache";
        _log($"review clean baseline repeat step={command.StepId} baseline={comparison.BaselineSha} " +
             $"cachedExit={comparison.BaselineExitCode} cache={classification}");
        var (clean, blockedByBuild) = await RunCleanBaselineAsync(command, comparison.BaselineSha, commands, artifacts, ct);
        var outcome = ReviewCachedBaselinePolicy.Classify(
            clean.Process.ExitCode,
            clean.Signal,
            testResultMissing: !blockedByBuild
                && !ReviewBaselineModes.IsExitStatus(command.BaselineMode)
                && clean.Process.ExitCode != 0
                && BaselineFailures(command, clean.Process).Count == 0);
        _log($"review clean baseline repeat step={command.StepId} exit={clean.Process.ExitCode} " +
             $"signal={clean.Signal ?? "none"} outcome={outcome}");
        if (outcome == CleanBaselineOutcome.IntegrationBranchRed) return null;
        if (outcome == CleanBaselineOutcome.Inconclusive)
        {
            var failure = ReviewCommandExitDiagnosis.FailureText(clean.Process.StdOut, clean.Process.StdErr);
            var unavailable = BaselineUnavailable(
                $"Clean baseline repeat of '{command.StepId}' after a red {cache} baseline proved nothing: " +
                $"exit={clean.Process.ExitCode}; signal={clean.Signal ?? "none"}" +
                (failure is null ? "." : $"; {failure}"),
                comparison.BaselineSha,
                command);
            throw await InfrastructureFailureAsync(
                unavailable.Classification, unavailable.Message, commands, artifacts, ct);
        }
        var evicted = EvictCachedBaseline(command, comparison.BaselineSha, classification);
        return new DeliveryFailureDiagnosisResult(
            classification,
            1,
            [
                $"{cache} served a red baseline for {command.StepId}: cached baseline exit={comparison.BaselineExitCode} " +
                $"({comparison.Provenance}); clean baseline exit=0",
                $"candidate exit={first.Process.ExitCode}; clean repeat exit=0; the card is not charged",
                .. evicted,
            ]);
    }

    private async Task<BaselineComparison> MeasureRepairedTargetAsync(
        ReviewCommandDto command, BaselineComparison comparison,
        ICollection<ReviewCommandEvidenceDto> commands, ICollection<ReviewArtifactEvidenceDto> artifacts,
        CancellationToken ct)
    {
        var target = _integrationHeadSha!;
        var merged = await RunTargetMergeAsync(command, target, commands, artifacts, ct, repeat: false);
        if (merged is null)
            return comparison; // The fetched target is still red; retain measured branch debt.
        if (merged.Process.Success && merged.Signal is null)
            return comparison with { Diagnosis = new(IntegrationBranchDefectClassification, 1,
                [$"{command.StepId}: {CommandLine(command)} was red on stale baseline {comparison.BaselineSha}; "
                    + $"the repaired target {target} and the delivery merged with it passed. No agent round is required."]) };
        var repeat = (await RunTargetMergeAsync(command, target, commands, artifacts, ct, repeat: true))!;
        var mergeFailures = ParsedTestFailures(merged.Process);
        var repeatFailures = ParsedTestFailures(repeat.Process);
        if (merged.Signal is not null || repeat.Signal is not null
            || ReviewTestFailureAttribution.TestHostAborted(merged.Process.StdOut + merged.Process.StdErr)
            || ReviewTestFailureAttribution.TestHostAborted(repeat.Process.StdOut + repeat.Process.StdErr)
            || (!ReviewBaselineModes.IsExitStatus(command.BaselineMode)
                && (mergeFailures.Count == 0 || repeatFailures.Count == 0))
            || merged.Process.ExitCode is not (> 0 and < 124) || repeat.Process.ExitCode is not (> 0 and < 124))
            throw await InfrastructureFailureAsync("TargetMergeMeasurementIncomplete",
                $"{command.StepId} could not be measured twice on the merge with repaired target {target}.", commands, artifacts, ct);
        if (!ReviewBaselineModes.IsExitStatus(command.BaselineMode))
        {
            var mergedPartition = QuarantinePartition(mergeFailures);
            var repeatPartition = QuarantinePartition(repeatFailures);
            var attribution = ReviewTestFailureAttribution.Diagnose(
                mergedPartition.Blocking, repeatPartition.Blocking, [], 0,
                ReviewTestFailureAttribution.IsBackendTestCommand(command),
                await BackendChangedAgainstBaselineAsync(command, target, ct));
            if (mergedPartition.AllQuarantined && repeatPartition.AllQuarantined)
                attribution = new(DeliveryFailureDiagnosis.Environment, 1,
                    [ReviewUnattributedTestFailurePolicy.EvidencePrefix + "target merge failed only declared quarantined tests: "
                        + string.Join(", ", mergeFailures)]);
            if (attribution is not null)
                return comparison with { BaselineSha = target, BaselineExitCode = 0,
                    InitialFailures = mergeFailures, NewFailures = [], PreExistingFailures = [], BaselineFailures = [],
                    Diagnosis = attribution };
        }
        return comparison with { BaselineSha = target, BaselineExitCode = 0,
            InitialFailures = mergeFailures, NewFailures = mergeFailures, PreExistingFailures = [], BaselineFailures = [],
            Diagnosis = new(DeliveryFailureDiagnosis.Product, 1,
                [$"{command.StepId}: {CommandLine(command)} passed on repaired target {target} but failed twice "
                    + $"on its merge with the delivery (exit {merged.Process.ExitCode}, {repeat.Process.ExitCode}); "
                    + $"failed tests: {string.Join(", ", mergeFailures)}."]) };
    }

    private async Task<CommandExecution?> RunTargetMergeAsync(
        ReviewCommandDto command, string target,
        ICollection<ReviewCommandEvidenceDto> commands, ICollection<ReviewArtifactEvidenceDto> artifacts,
        CancellationToken ct, bool repeat)
    {
        var path = Path.Combine(AttemptRoot, $"target-merge-{Guid.NewGuid():N}");
        var role = repeat ? "target-merge-repeat" : "target-merge";
        var runtimeKey = HashText(path);
        var environment = BaselineProcessEnvironment(runtimeKey, _candidateDeclaration!);
        try
        {
            var clone = await ProcessRunner.RunAsync("git", ["clone", "--shared", "--no-checkout", RepositoryPath, path],
                RepositoryPath, environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
            if (!clone.Success) throw BaselineUnavailable("Target merge clone failed: " + clone.StdErr, target, command);
            var checkout = await ProcessRunner.RunAsync("git", ["checkout", "--detach", _subject.ExpectedResultSha],
                path, environment: environment, clearEnvironment: true, ct: ct);
            if (!checkout.Success) throw BaselineUnavailable("Target merge checkout failed: " + checkout.StdErr, target, command);
            var merge = await ProcessRunner.RunAsync("git",
                ["-c", "user.name=Review measurement", "-c", "user.email=review@example.invalid",
                    "merge", "--no-commit", "--no-ff", target], path,
                environment: environment, clearEnvironment: true, ct: ct);
            if (!merge.Success)
            {
                if (merge.ExitCode == 1)
                {
                    // ProcessRunner captures lines. Have Git write its NUL-delimited
                    // names directly so a path containing CR or LF survives intact.
                    var output = Path.Combine(path, ".git", "review-unmerged-paths");
                    var unmerged = await ProcessRunner.RunAsync("git",
                        ["diff", "--name-only", "--diff-filter=U", "-z", "--output=" + output],
                        path, environment: environment, clearEnvironment: true, ct: ct);
                    if (unmerged.Success)
                    {
                        var files = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(output, ct))
                            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
                        if (files.Length > 0)
                        {
                            // The isolated clone checked out the immutable commit before the
                            // merge. The unmerged index belongs to the probe, not to that tree.
                            var proof = Proof(_subject.RepositoryId, _subject.ExpectedResultSha, _initialTree!, false)
                                with { IntegrationTipSha = target };
                            throw new TargetMergeConflictException(new(target, files), proof, command.StepId);
                        }
                    }
                }
                throw BaselineUnavailable("Target merge could not be measured: " + merge.StdOut + merge.StdErr, target, command);
            }
            if (!repeat)
            {
                var control = await RunCleanBaselineAsync(command, target, commands, artifacts, ct, workspaceRole: "baseline-target");
                if (!control.Execution.Process.Success || control.Execution.Signal is not null) return null;
            }
            var tree = await GitValueAtAsync(path, ["write-tree"], environment, ct);
            environment = BaselineProcessEnvironment(HashText(path), await DeclarationAtAsync(tree, ct, path));
            await ExecutePreparationAsync(path, role, target, environment, commands, artifacts, ct, restoreCache: false);
            var isolatedBuild = await RunPrerequisiteBuildsAsync(command, path, environment, "TargetMergeMeasurementIncomplete",
                _subject.ExpectedResultSha, tree, role, target, "target-merge", commands, artifacts, ct);
            if (isolatedBuild is { Execution.Process.Success: false })
            {
                throw await InfrastructureFailureAsync("TargetMergeMeasurementIncomplete",
                    $"Prerequisite build '{isolatedBuild.Build.StepId}' for {command.StepId} failed on the target merge {target}.", commands, artifacts, ct);
            }
            var execution = await RunCommandAsync(command, path, ct, environment);
            commands.Add(await AddCommandEvidenceAsync(command.StepId, command.Aspect, command.FileName, command.Arguments,
                _subject.ExpectedResultSha, tree, execution.Process, execution.StartedAt, execution.FinishedAt,
                execution.Signal, command.TimeoutSeconds, "target-merge", role, target,
                comparison: null, retryPerformed: true, dependencyCacheHit: false, dependencyCache: null, artifacts, ct, command, envelope: execution.Envelope));
            return execution;
        }
        finally
        {
            await RemoveIsolatedCheckoutAsync(path, runtimeKey, worktree: false, command.StepId);
        }
    }

    /// <summary>
    /// Runs the planned command at the baseline SHA in a fresh same-host clone,
    /// with fresh home, temp and cache directories and without restoring the
    /// dependency cache. Its evidence carries phase <c>clean-repeat</c> and
    /// workspace role <see cref="ReviewCachedBaselinePolicy.WorkspaceRole"/>.
    /// </summary>
    private async Task<(CommandExecution Execution, bool BlockedByBuild)> RunCleanBaselineAsync(
        ReviewCommandDto command,
        string baselineSha,
        ICollection<ReviewCommandEvidenceDto> commands,
        ICollection<ReviewArtifactEvidenceDto> artifacts,
        CancellationToken ct, string? workspaceRole = null)
    {
        var role = workspaceRole ?? ReviewCachedBaselinePolicy.WorkspaceRole;
        var hash = CommandHash(command);
        var path = Path.Combine(AttemptRoot, $"baseline-clean-{hash[..12]}-{Guid.NewGuid():N}");
        var runtimeKey = workspaceRole is null ? "cbase-" + hash : HashText(path);
        try
        {
            var cloned = await ProcessRunner.RunAsync(
                "git", ["clone", "--shared", "--no-checkout", RepositoryPath, path],
                RepositoryPath, environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
            if (!cloned.Success)
                throw BaselineUnavailable(
                    $"Clean baseline clone could not be created: {cloned.StdErr.Trim()}", baselineSha, command);
            var checkedOut = await ProcessRunner.RunAsync(
                "git", ["checkout", "--detach", baselineSha],
                path, environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
            if (!checkedOut.Success)
                throw BaselineUnavailable(
                    $"Clean baseline could not be checked out: {checkedOut.StdErr.Trim()}", baselineSha, command);
            var environment = BaselineProcessEnvironment(runtimeKey, await DeclarationAtAsync(baselineSha, ct));
            await ExecutePreparationAsync(
                path, role, baselineSha, environment, commands, artifacts, ct, restoreCache: false);
            var head = await GitValueAtAsync(path, ["rev-parse", "HEAD"], environment, ct);
            var tree = await GitValueAtAsync(path, ["rev-parse", "HEAD^{tree}"], environment, ct);
            var isolatedBuild = await RunPrerequisiteBuildsAsync(
                command, path, environment, "BaselineUnavailable",
                head, tree, role, baselineSha, ReviewCachedBaselinePolicy.Phase, commands, artifacts, ct);
            if (isolatedBuild is { Execution.Process.Success: false })
            {
                return (isolatedBuild.Execution, true);
            }
            var execution = await RunCommandAsync(command, path, ct, environment);
            commands.Add(await AddCommandEvidenceAsync(
                command.StepId, command.Aspect, command.FileName, command.Arguments,
                head, tree, execution.Process, execution.StartedAt, execution.FinishedAt,
                execution.Signal, command.TimeoutSeconds, ReviewCachedBaselinePolicy.Phase, role,
                baselineSha, comparison: null, retryPerformed: true,
                dependencyCacheHit: false, dependencyCache: null, artifacts, ct, command, envelope: execution.Envelope));
            return (execution, false);
        }
        finally
        {
            await RemoveIsolatedCheckoutAsync(path, runtimeKey, worktree: false, command.StepId);
        }
    }

    /// <summary>
    /// Evicts the cached state a green clean baseline disproved: the stored
    /// baseline result for this command, which a cache-hit run of this or an
    /// earlier attempt wrote red, and the baseline dependency-cache entry.
    /// The next attempt runs both from scratch.
    /// </summary>
    private IReadOnlyList<string> EvictCachedBaseline(
        ReviewCommandDto command, string baselineSha, string reason)
    {
        var messages = new List<string>();
        var entry = _baselineKeys.TryGetValue((baselineSha, command.StepId), out var key)
            ? ReviewBaselineResultCache.EntryPath(BaselineCacheRoot, key) : null;
        try
        {
            if (File.Exists(entry))
            {
                File.Delete(entry);
                messages.Add($"baseline-result-cache evicted step={command.StepId} baseline={baselineSha} reason={reason}");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            messages.Add($"baseline-result-cache evict step={command.StepId} state=failed reason={exception.GetType().Name}");
        }
        messages.AddRange(DependencyCacheSession.Create(
                DependencyCacheRoot, _subject.RepositoryId, AttemptRoot, [], role: "baseline")
            .Discard(reason));
        foreach (var message in messages) _log(message);
        return messages;
    }

    private async Task<IsolatedBuildResult?> RunPrerequisiteBuildsAsync(
        ReviewCommandDto command, string workspacePath, CommandEnvironment environment,
        string classification, string head, string tree, string workspaceRole,
        string? baselineSha, string phase,
        ICollection<ReviewCommandEvidenceDto> commands,
        ICollection<ReviewArtifactEvidenceDto> artifacts, CancellationToken ct)
    {
        var builds = ReviewToolStepDependencies.PrerequisiteBuilds(_subject.Plan, command);
        if (builds.Count == 0 && command.DependsOn is not { Count: 0 }
            && ReviewToolStepDependencies.RequiresExternalBuild(command))
            throw new ReviewInfrastructureException(classification,
                $"Isolated test '{command.StepId}' needs a build before --no-build, but the plan has no preceding build step.");

        IsolatedBuildResult? last = null;
        foreach (var build in builds)
        {
            var execution = await RunCommandAsync(build, workspacePath, ct, environment);
            last = new IsolatedBuildResult(build, execution);
            // Repeats share one evidence slot. A build that stops a repeat takes priority over a success.
            bool SameBuild(ReviewCommandEvidenceDto item)
                => item.StepId == build.StepId && item.Phase == phase && item.WorkspaceRole == workspaceRole;
            var previous = commands.FirstOrDefault(SameBuild);
            if (previous is null || (previous.ExitCode == 0 && !execution.Process.Success))
            {
                if (previous is not null)
                    RemoveCommandEvidence(commands, artifacts, SameBuild);
                commands.Add(await AddCommandEvidenceAsync(
                    build.StepId, build.Aspect, build.FileName, build.Arguments, head, tree, execution.Process,
                    execution.StartedAt, execution.FinishedAt, execution.Signal, build.TimeoutSeconds,
                    phase, workspaceRole, baselineSha, comparison: null, retryPerformed: phase == "clean-repeat",
                    dependencyCacheHit: false, dependencyCache: null, artifacts, ct, build, envelope: execution.Envelope));
            }
            if (MissingToolchain(execution.Process)
                || TmpMountTornDownDuringBuild(execution.Process)
                || execution.Signal is not null || execution.Process.ExitCode < 0)
                throw await InfrastructureFailureAsync(classification,
                    $"Isolated build '{build.StepId}' for '{command.StepId}' in {workspaceRole} could not complete: " +
                    $"exit={execution.Process.ExitCode}, signal={execution.Signal ?? "none"}.", commands, artifacts, ct);
            _log($"review isolated build step={build.StepId} for test={command.StepId} exit={execution.Process.ExitCode}");
            if (!execution.Process.Success) break;
        }
        return last;
    }

    private static bool IsBuildCommand(ReviewCommandDto command)
        => Path.GetFileName(command.FileName) == "dotnet" && command.Arguments.FirstOrDefault() == "build"
           || command.Arguments.Any(argument => argument.Contains("dotnet build", StringComparison.Ordinal));

    private async Task<DeliveryFailureDiagnosisResult> DiagnoseFailureAsync(
        ReviewCommandDto command,
        BaselineComparison comparison,
        CommandExecution first,
        CommandExecution? clean,
        CancellationToken ct)
    {
        var firstResult = first.Process;
        var cleanResult = clean?.Process;
        var reproducedExit = ReviewCommandExitDiagnosis.Reproduced(
            comparison.BaselineExitCode, firstResult.ExitCode, cleanResult?.ExitCode,
            first.Signal, clean?.Signal);

        var initial = comparison.InitialFailures.Count > 0
            ? comparison.InitialFailures : comparison.PreExistingFailures;
        var fingerprint = ReviewFailureFingerprint(command.StepId, initial, firstResult);
        var cleanFingerprint = cleanResult is null || cleanResult.Success
            ? null : ReviewFailureFingerprint(command.StepId, SubjectFailures(command, cleanResult), cleanResult);
        var known = ReviewFlakyTestIndex.Discover(RepositoryPath, _log);
        var historyAvailable = false;
        var prior = 0;
        var otherCards = 0;
        using var client = _historyReader is null ? new TaskServerClient(_options) : null;
        try
        {
            var history = _historyReader is null
                ? (await client!.ReadFailureFingerprintsAsync(fingerprint, ct)).FirstOrDefault()
                : await _historyReader(fingerprint);
            prior = history?.Count ?? 0;
            otherCards = history?.CardKeys.Count(card =>
                !string.Equals(card, _subject.TaskId, StringComparison.Ordinal)) ?? 0;
            historyAvailable = true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _log($"review fingerprint history unavailable step={command.StepId}: {exception.Message}");
        }
        var diagnosis = DeliveryFailureDiagnosis.Classify(new(
            historyAvailable ? fingerprint : null,
            comparison.BaselineExitCode == 0,
            comparison.BaselineFailures.Count > 0
                ? ReviewFailureFingerprint(command.StepId, comparison.BaselineFailures, null) : null,
            cleanResult?.Success,
            cleanFingerprint,
            otherCards,
            prior,
            initial.Any(known.Contains)));
        try
        {
            if (client is not null)
                await client.RecordFailureFingerprintAsync(new(
                    fingerprint, _subject.TaskId, _lease.ExecutorId, "review",
                    $"{_lease.AttemptId}:{command.StepId}"), ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _log($"review fingerprint report failed step={command.StepId}: {exception.Message}");
        }
        return reproducedExit && diagnosis.Classification != DeliveryFailureDiagnosis.Environment
            ? new DeliveryFailureDiagnosisResult(DeliveryFailureDiagnosis.Product, 1,
                [ReviewCommandExitDiagnosis.Evidence($"{command.StepId}: {CommandLine(command)}", comparison.BaselineSha,
                    _subject.ExpectedResultSha, comparison.BaselineExitCode, firstResult.ExitCode,
                    cleanResult!.ExitCode, firstResult.StdOut, firstResult.StdErr)])
            : diagnosis;
    }

    private static DeliveryFailureDiagnosisResult DiagnoseRedTestBaseline(
        BaselineComparison comparison)
        => comparison.NewFailures.Count == 0
            ? new DeliveryFailureDiagnosisResult(
                IntegrationBranchDefectClassification, 1,
                [$"pre-existing failures: {string.Join(", ", comparison.PreExistingFailures)}",
                    "clean repeat found no new failures"])
            : new DeliveryFailureDiagnosisResult(
                DeliveryFailureDiagnosis.Product, 1,
                [$"new failures: {string.Join(", ", comparison.NewFailures)}",
                    $"pre-existing failures: {string.Join(", ", comparison.PreExistingFailures)}"]);

    private string ReviewFailureFingerprint(
        string stepId, IReadOnlyList<string> failures, ProcessResult? process)
        => AgentRunner.ReviewFailureFingerprint.Compute(AttemptRoot, stepId, failures, process);

    /// <summary>
    /// Classifies the candidate failure against a baseline result an earlier
    /// attempt already produced. The cached process streams are re-attached as
    /// this attempt's baseline command evidence, so the grade cites the same
    /// artefacts a fresh baseline run would have produced. Only the baseline
    /// run is skipped; the candidate command has already executed in this
    /// attempt's own workspace.
    /// </summary>
    private async Task<BaselineComparison> ReuseBaselineResultAsync(
        ReviewCommandDto command,
        ProcessResult subjectResult,
        BaselineCacheEntry cached,
        string hitKind,
        ICollection<ReviewArtifactEvidenceDto> artifacts,
        ICollection<ReviewCommandEvidenceDto> commands,
        CancellationToken ct)
    {
        var age = ReviewBaselineResultCache.Age(cached, DateTime.UtcNow);
        var process = new ProcessResult(cached.ExitCode, cached.StdOut, cached.StdErr);
        commands.Add(await AddCommandEvidenceAsync(
            command.StepId,
            command.Aspect,
            command.FileName,
            command.Arguments,
            cached.HeadSha,
            cached.TreeSha,
            process,
            cached.CreatedAt,
            cached.CreatedAt,
            signal: null,
            command.TimeoutSeconds,
            "verification",
            $"baseline-{cached.CommandHash[..12]}",
            cached.BaselineSha,
            comparison: null,
            retryPerformed: false,
            dependencyCacheHit: false,
            dependencyCache: null,
            artifacts,
            ct,
            reusedFromAttemptId: cached.AttemptId,
            reusedAge: age, envelope: cached.Envelope));
        _log(
            $"review baseline cache {hitKind} repository={_subject.RepositoryId} " +
            $"baseline={cached.BaselineSha} step={command.StepId} " +
            $"reusedFromAttempt={cached.AttemptId} ageMinutes={age.TotalMinutes:F0}");
        return BaselineComparison.Create(
            cached.BaselineSha,
            cached.Failures,
            SubjectFailures(command, subjectResult),
            cacheHit: true,
            cached.ExitCode,
            cached.AttemptId,
            age) with
        {
            BaselineHostAborted = ReviewTestFailureAttribution.TestHostAborted(cached.StdOut + cached.StdErr),
        };
    }

    private async Task EnsureRetryDependenciesAsync(
        string workspacePath,
        string workspaceRole,
        string stepId,
        ICollection<ReviewCommandEvidenceDto> commands,
        ICollection<ReviewArtifactEvidenceDto> artifacts,
        CancellationToken ct)
    {
        foreach (var scope in (_subject.Plan.Preparation ?? [])
                     .SelectMany(command => command.DependencyScopes ?? []))
        {
            var installRoot = ResolveWorkingDirectory(workspacePath, scope.WorkingSubdir);
            if (!DependencyPreparationState.RequiresDependencyDirectory(installRoot, scope.Lockfiles)
                || Directory.Exists(Path.Combine(
                    installRoot, DependencyPreparationState.DependencyDirectoryName)))
                continue;
            var name = string.IsNullOrWhiteSpace(scope.WorkingSubdir) ? "." : scope.WorkingSubdir;
            throw await InfrastructureFailureAsync(
                "DependencyDirectoryMissing",
                $"Review harness defect: declared dependency scope '{name}' is missing " +
                $"during the {workspaceRole} report retry of '{stepId}'.",
                commands, artifacts, ct);
        }
    }

    /// <summary>
    /// Digest of the toolchain entries the review grade records for this
    /// command (<c>runtime</c>, <c>git</c>, and the resolved executable of the
    /// command itself and of every dependency-preparation step). A host that
    /// changed its SDK, its Git, or a planned executable therefore never
    /// reuses a baseline result produced by the previous toolchain.
    /// </summary>
    private string ToolchainFingerprint(ReviewCommandDto command, IReadOnlyDictionary<string, string?>? environment = null)
    {
        var text = new StringBuilder("runtime=").Append(RuntimeInformation.FrameworkDescription);
        text.Append("\0git=").Append(ExecutableIdentity("git", environment));
        text.Append("\0command:").Append(command.StepId).Append('=')
            .Append(ExecutableIdentity(_agentCommands.PlannedExecutable(command), environment));
        foreach (var preparation in _subject.Plan.Preparation ?? [])
            text.Append("\0command:").Append(preparation.StepId).Append('=')
                .Append(ExecutableIdentity(preparation.FileName, environment));
        return HashText(text.ToString());
    }

    /// <summary>
    /// Runs once per attempt, before the first cache lookup, so a result whose
    /// baseline SHA left the integration branch or whose bounded lifetime
    /// expired is gone before it can be read.
    /// </summary>
    private async Task PruneBaselineCacheAsync(CancellationToken ct)
    {
        if (_baselineCachePruned) return;
        _baselineCachePruned = true;
        var integrationHead = _integrationHeadSha;
        await ReviewBaselineResultCache.PruneAsync(
            BaselineCacheRoot,
            _subject.RepositoryId,
            async (sha, token) => integrationHead is null
                                  || await IsOnIntegrationBranchAsync(sha, integrationHead, token),
            DateTime.UtcNow,
            _log,
            ct);
    }

    private async Task<bool> IsOnIntegrationBranchAsync(
        string sha,
        string integrationHead,
        CancellationToken ct)
    {
        var ancestry = await ProcessRunner.RunAsync(
            "git",
            ["merge-base", "--is-ancestor", sha, integrationHead],
            RepositoryPath,
            environment: ProcessEnvironment(),
            clearEnvironment: true,
            ct: ct);
        // Exit 1 is the honest "not an ancestor" answer; anything else (an
        // unknown object, a broken repository) is not proof of removal, so the
        // entry is kept and the bounded age remains its only expiry.
        return ancestry.ExitCode != 1;
    }

    private CommandEnvironment BaselineProcessEnvironment(string commandHash, IReadOnlyDictionary<string, string> declared)
    {
        var root = BaselineRuntimeRoot(commandHash);
        var cache = Path.Combine(root, "cache");
        var temp = BaselineTempPath(commandHash);
        var home = Path.Combine(root, "home");
        Directory.CreateDirectory(cache);
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(home);
        var environment = ProcessEnvironment(declared);
        environment["HOME"] = home;
        environment["USERPROFILE"] = home;
        environment["TMPDIR"] = temp;
        environment["TMP"] = temp;
        environment["TEMP"] = temp;
        environment["XDG_CACHE_HOME"] = cache;
        // NUGET_PACKAGES and NUGET_SCRATCH stay the host-stable folders from
        // ProcessEnvironment: the baseline restores its role's cached obj too.
        environment["npm_config_cache"] = Path.Combine(cache, "npm");
        environment["PIP_CACHE_DIR"] = Path.Combine(cache, "pip");
        environment["CARGO_HOME"] = Path.Combine(cache, "cargo");
        environment["GRADLE_USER_HOME"] = Path.Combine(cache, "gradle");
        environment["DOTNET_CLI_HOME"] = Path.Combine(cache, "dotnet");
        ReviewBuildServerIsolation.ApplyTo(environment, temp);
        return new CommandEnvironment(declared, environment, merged => BaselineProcessEnvironment(commandHash, merged));
    }

    /// <summary>
    /// <c>TMPDIR</c> of a baseline or clean-repeat runtime: one short directory
    /// per command hash below <see cref="TempRoot"/> (AGT-3429).
    /// </summary>
    internal string BaselineTempPath(string commandHash)
        => ReviewAttemptTemp.Role(TempRoot, commandHash);

    private string BaselineRuntimeRoot(string commandHash)
        => Path.Combine(AttemptRoot, BaselineRuntimePrefix + commandHash[..12]);

    private const string BaselineRuntimePrefix = "baseline-runtime-";

    private const string SharedPreparationCacheName = "shared";

    private string ProjectPreparationCacheRoot => Path.Combine(CachePath, "project-preparation");

    /// <summary>
    /// AGT-5326: removes a checkout that runs on a baseline runtime (the merge
    /// base, a clean repeat, a target merge) with its runtime and temp folders
    /// and its own project preparation cache (AGT-5512), which no later step
    /// can read, once its last command has ended and its evidence is in the artifacts.
    /// A review measures its baselines one at a time while the step holds the
    /// turn, so the attempt holds at most one baseline checkout. A failed
    /// removal is logged and never changes the verdict; the attempt cleanup
    /// removes the rest.
    /// </summary>
    private Task RemoveIsolatedCheckoutAsync(string checkout, string runtimeKey, bool worktree, string stepId)
    {
        var folders = new List<string> { checkout, BaselineRuntimeRoot(runtimeKey), BaselineTempPath(runtimeKey) };
        if (_isolatedPreparationCaches.TryRemove(checkout, out var preparationCache)) folders.Add(preparationCache);
        return RemoveIsolatedFoldersAsync(
            folders, worktree, $"step={stepId} checkout={Path.GetFileName(checkout)}");
    }

    /// <summary>
    /// AGT-5326: a worker that died during a baseline, clean repeat or target
    /// merge left that checkout, its runtime folders and its own project
    /// preparation cache behind. The daemon
    /// reaped the worker's processes before the relaunch, so nothing still
    /// runs in them.
    /// </summary>
    private async Task RemoveAbandonedIsolatedCheckoutsAsync()
    {
        var folders = new List<string>();
        foreach (var directory in new[] { "baseline-*", "clean-repeat-*", "target-merge-*" }
                     .SelectMany(pattern => Directory.GetDirectories(AttemptRoot, pattern)))
        {
            folders.Add(directory);
            var name = Path.GetFileName(directory);
            if (name.StartsWith(BaselineRuntimePrefix, StringComparison.Ordinal)
                && name.Length >= BaselineRuntimePrefix.Length + 12)
                folders.Add(BaselineTempPath(name[BaselineRuntimePrefix.Length..]));
        }
        if (Directory.Exists(ProjectPreparationCacheRoot))
            folders.AddRange(Directory.GetDirectories(ProjectPreparationCacheRoot)
                .Where(path => Path.GetFileName(path) != SharedPreparationCacheName));
        if (folders.Count > 0) await RemoveIsolatedFoldersAsync(folders, worktree: true, "restart");
    }

    private async Task RemoveIsolatedFoldersAsync(IReadOnlyList<string> folders, bool worktree, string context)
    {
        long freed = 0;
        var failed = 0;
        foreach (var folder in folders)
        {
            try
            {
                if (!Directory.Exists(folder)) continue;
                var bytes = RunnerPreparationCopies.Measure(new DirectoryInfo(folder));
                ResilientDirectory.Delete(folder);
                freed += bytes;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failed++;
                _log($"review isolated checkout removal failed {context} path={folder}: {exception.Message}");
            }
        }
        if (worktree)
        {
            // The checkout's administrative entry in the repository goes with it.
            var pruned = await ProcessRunner.RunAsync(
                "git", ["worktree", "prune"], RepositoryPath,
                environment: ProcessEnvironment(), clearEnvironment: true, ct: CancellationToken.None);
            if (!pruned.Success) _log($"review isolated worktree prune failed {context}: {pruned.StdErr.Trim()}");
        }
        _log($"review isolated checkout removed {context} freedBytes={freed} failed={failed}");
    }

    private async Task<string> ResolveBaselineShaAsync(CancellationToken ct)
    {
        if (_baselineSha is not null) return _baselineSha;
        if (string.IsNullOrWhiteSpace(_subject.Plan.IntegrationRef))
            throw BaselineUnavailable(
                "A baseline-compared review command requires the integration ref in the immutable review plan.",
                baselineSha: null,
                command: null);

        var credential = RepositoryCredential();
        var fetch = credential is null
            ? await ProcessRunner.RunAsync(
                "git",
                ["-c", "credential.helper=", "fetch", "--no-tags", "origin", _subject.Plan.IntegrationRef!],
                RepositoryPath,
                environment: GitTransportEnvironment(),
                clearEnvironment: true,
                ct: ct)
            : await FetchPrivateRefAsync(credential, _subject.Plan.IntegrationRef!, ct);
        if (!fetch.Success)
            throw BaselineUnavailable(
                $"Integration ref '{_subject.Plan.IntegrationRef}' could not be fetched: {fetch.StdErr.Trim()}",
                baselineSha: null,
                command: null);
        _integrationHeadSha = await GitValueAsync(["rev-parse", "FETCH_HEAD"], ct);
        _baselineSha = await GitValueAsync(["merge-base", _subject.ExpectedResultSha, "FETCH_HEAD"], ct);
        if (_baselineSha.Length == 0)
            throw BaselineUnavailable(
                $"No merge-base exists between the subject and '{_subject.Plan.IntegrationRef}'.",
                baselineSha: null,
                command: null);
        _log(
            $"review baseline resolved repository={_subject.RepositoryId} " +
            $"ref={_subject.Plan.IntegrationRef} base={_baselineSha}");
        return _baselineSha;
    }

    private async Task<string> ResolveDeliveryBaseAsync(CancellationToken ct)
    {
        if (_deliveryBaseSha is not null) return _deliveryBaseSha;
        var mergeBase = await ResolveBaselineShaAsync(ct);
        if (!string.Equals(mergeBase, _subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase))
            return _deliveryBaseSha = mergeBase;

        var range = _subject.DeliveryRange;
        if (range?.BaseSha is { Length: 40 or 64 } sha && sha.All(Uri.IsHexDigit))
        {
            // The handoff must name an ancestor. A review receipt must also
            // reproduce its original merge base against its recorded target tip.
            var target = range.ReviewAttemptId is null ? sha : range.ReviewedTargetTipSha;
            if (target is { Length: 40 or 64 } && target.All(Uri.IsHexDigit))
            {
                var proof = await ProcessRunner.RunAsync("git", ["merge-base", target, _subject.ExpectedResultSha],
                    RepositoryPath, environment: ProcessEnvironment(), clearEnvironment: true, ct: ct);
                if (proof.Success && string.Equals(proof.StdOut.Trim(), sha, StringComparison.OrdinalIgnoreCase))
                    return _deliveryBaseSha = sha.ToLowerInvariant();
            }
        }
        throw new ReviewInfrastructureException(ReviewDeliveryRange.Unavailable,
            $"Target {_subject.Plan.IntegrationRef} at {_integrationHeadSha} contains result {_subject.ExpectedResultSha}. "
            + $"Original delivery range unavailable for subject {_subject.SubjectId}, source run {_subject.SourceRunId} "
            + $"(recorded base: {range?.BaseSha ?? "missing"}).");
    }

    internal async Task<string> BuildReviewMaterialAsync(
        int maximumFiles,
        int maximumLines,
        CancellationToken ct)
        => RenderReviewMaterial(await LoadReviewMaterialAsync(maximumFiles, maximumLines, ct));

    /// <summary>
    /// Loads the immutable delivery material appended to every semantic aspect
    /// prompt. A contained result uses its attested delivery range. Both Git streams are
    /// counted while only their bounded heads are retained, so exceeding either
    /// budget can never look like a complete diff.
    ///
    /// <para>AGT-3318: the material is first read from the Task Server, where
    /// the fenced producer published the diff object for this base and head.
    /// Only a missing object falls back to a local <c>git diff</c>, through the
    /// same <see cref="MergeBaseDiffMaterial.ComputeAsync"/> the producer runs,
    /// and the miss is recorded as a demand. Either way the read time is
    /// reported for the review material p95.</para>
    /// </summary>
    private async Task<MergeBaseDiffMaterial> LoadReviewMaterialAsync(
        int maximumFiles,
        int maximumLines,
        CancellationToken ct)
    {
        if (maximumFiles <= 0) throw new ArgumentOutOfRangeException(nameof(maximumFiles));
        if (maximumLines <= 0) throw new ArgumentOutOfRangeException(nameof(maximumLines));

        var baselineSha = await ResolveDeliveryBaseAsync(ct);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var (stored, missReason) = await ReadStoredReviewMaterialAsync(baselineSha, maximumFiles, maximumLines, ct);
        MergeBaseDiffMaterial material;
        if (stored is not null)
        {
            material = stored;
        }
        else
        {
            try
            {
                material = await MergeBaseDiffMaterial.ComputeAsync(
                    RepositoryPath,
                    baselineSha,
                    _subject.ExpectedResultSha,
                    maximumFiles,
                    maximumLines,
                    ProcessEnvironment(),
                    clearEnvironment: true,
                    ct);
            }
            catch (MergeBaseDiffUnavailableException exception)
            {
                throw BaselineUnavailable(exception.Message, baselineSha, command: null);
            }
        }
        var elapsed = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        await ReportReviewMaterialReadAsync(baselineSha, stored is null, elapsed, missReason, ct);

        _log(
            $"review material prepared ref={_subject.Plan.IntegrationRef} base={baselineSha} " +
            $"result={_subject.ExpectedResultSha} files={Math.Min(material.TotalFiles, maximumFiles)}/{material.TotalFiles} " +
            $"lines={material.DiffLines.Count}/{material.TotalDiffLines} truncated={material.Truncated.ToString().ToLowerInvariant()} " +
            $"source={(stored is null ? SourceReviewMaterialSources.Fallback : SourceReviewMaterialSources.Object)} " +
            $"elapsedMs={elapsed} digest={material.ContentSha256}");
        return material;
    }

    private async Task<(MergeBaseDiffMaterial? Material, string? MissReason)> ReadStoredReviewMaterialAsync(
        string baselineSha, int maximumFiles, int maximumLines, CancellationToken ct)
    {
        if (_sourceFacts is null) return (null, "no-task-server-client");
        try
        {
            var stored = await _sourceFacts.GetSourceDiffObjectAsync(
                _subject.RepositoryId,
                baselineSha,
                _subject.ExpectedResultSha,
                SourceDiffObjectOptions.Review(maximumFiles, maximumLines),
                SourceDiffObjectOptions.RendererVersion,
                ct);
            if (stored is null) return (null, "object-missing");
            if (stored.RepositoryId != _subject.RepositoryId
                || !string.Equals(stored.BaseSha, baselineSha, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(stored.HeadSha, _subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase)
                || stored.Options != SourceDiffObjectOptions.Review(maximumFiles, maximumLines)
                || stored.RendererVersion != SourceDiffObjectOptions.RendererVersion
                || stored.MaximumFiles != maximumFiles || stored.MaximumLines != maximumLines)
                return (null, "object-key-mismatch");
            var material = MergeBaseDiffMaterial.FromObject(stored);
            // A stored body that no longer matches its digest is not evidence.
            return string.Equals(material.ContentSha256, stored.ContentSha256, StringComparison.Ordinal)
                ? (material, null)
                : (null, "object-digest-mismatch");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log($"review material object read failed; falling back to local git diff: {exception.Message}");
            return (null, "object-read-failed:" + exception.GetType().Name);
        }
    }

    private async Task ReportReviewMaterialReadAsync(
        string baselineSha, bool fallback, long elapsedMilliseconds, string? missReason, CancellationToken ct)
    {
        if (_sourceFacts is null) return;
        try
        {
            if (fallback)
                await _sourceFacts.RecordSourceFactDemandAsync(_subject.RepositoryId, new SourceFactDemandRequest(
                    SourceFactKinds.Diff, "review-material-miss", baselineSha, _subject.ExpectedResultSha,
                    FetchRef: _subject.ResultRef), ct);
            await _sourceFacts.RecordSourceReviewMaterialReadAsync(_subject.RepositoryId, new SourceReviewMaterialReadReport(
                baselineSha,
                _subject.ExpectedResultSha,
                fallback ? SourceReviewMaterialSources.Fallback : SourceReviewMaterialSources.Object,
                elapsedMilliseconds,
                missReason), ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log($"review material read report deferred source={(fallback ? "fallback" : "object")}: {exception.Message}");
        }
    }

    /// <summary>
    /// Ends the shared aspect prefix composed by the backend's
    /// <c>ReviewAspectCachePrompt</c>; the review material replaces it.
    /// </summary>
    internal const string SharedMaterialMarker = "<!-- remote-review-shared-material-v1 -->";

    /// <summary>
    /// Renders the same prompt for a stored or locally computed delivery diff.
    /// </summary>
    private string RenderReviewMaterial(MergeBaseDiffMaterial material)
    {
        var baselineSha = material.BaseSha;
        var resultSha = material.HeadSha;
        var changedFiles = material.ChangedFiles;
        var diffLines = material.DiffLines;
        var totalFiles = material.TotalFiles;
        var totalDiffLines = material.TotalDiffLines;
        var maximumFiles = material.MaximumFiles;
        var maximumLines = material.MaximumLines;
        var truncated = material.Truncated;
        var text = new StringBuilder();
        text.AppendLf("## Authoritative delivery review material");
        text.AppendLf();
        var contained = string.Equals(_baselineSha, resultSha, StringComparison.OrdinalIgnoreCase);
        text.AppendLf($"- Integration ref: `{_subject.Plan.IntegrationRef}` at `{_integrationHeadSha}` (freshly fetched)");
        text.AppendLf($"- Target merge base: `{_baselineSha}`");
        text.AppendLf($"- Target contains the result: {(contained ? "yes" : "no")}");
        var source = !contained ? "target merge base" : _subject.DeliveryRange?.ReviewAttemptId is { } prior
            ? $"accepted review {prior}" : $"source run {_subject.SourceRunId}";
        text.AppendLf($"- Delivery base: `{baselineSha}` ({source})");
        text.AppendLf($"- Delivery Result-SHA: `{resultSha}`");
        text.AppendLf($"- Changed files: {totalFiles}");
        text.AppendLf("Judge the implementation against this delivery range. Target containment records integration status. "
            + "A failure reproduced on the baseline alone supplies no evidence of a coding defect. Cite independent delivery findings.");
        text.AppendLf();
        text.AppendLf("### Changed-file list");
        text.AppendLf();
        if (changedFiles.Count == 0) text.AppendLf("_No changed files._");
        else foreach (var file in changedFiles) text.Append("- `").Append(file).AppendLf("`");
        text.AppendLf();
        text.AppendLf("### Unified diff");
        text.AppendLf();
        text.AppendLf("```diff");
        foreach (var line in diffLines) text.AppendLf(line);
        text.AppendLf("```");
        if (truncated)
        {
            text.AppendLf();
            text.Append("[[REVIEW_DIFF_TRUNCATED: diff truncated at ")
                .Append(Math.Min(totalFiles, maximumFiles)).Append(" files/")
                .Append(diffLines.Count).Append(" lines; delivery has ")
                .Append(totalFiles).Append(" changed files/")
                .Append(totalDiffLines).Append(" diff lines; budget ")
                .Append(maximumFiles).Append(" files/")
                .Append(maximumLines).AppendLf(" lines.]]");
        }
        return text.ToString();
    }

    /// <summary>
    /// Every <c>BaselineUnavailable</c> carries the base it used, the ref it
    /// resolved that base from, and the command that died. AGT-2220 repeated the
    /// bare classification four times, so nothing on the card ever showed that
    /// the base was an ancient merge-base against a stale integration ref.
    /// </summary>
    private ReviewInfrastructureException BaselineUnavailable(
        string message,
        string? baselineSha,
        ReviewCommandDto? command)
        => new(
            "BaselineUnavailable",
            ReviewInfrastructureDiagnosis.Append(
                message,
                [
                    new(ReviewInfrastructureDiagnosis.BaseKey,
                        baselineSha ?? ReviewInfrastructureDiagnosis.UnresolvedBase),
                    new(ReviewInfrastructureDiagnosis.RefKey, _subject.Plan.IntegrationRef),
                    new(ReviewInfrastructureDiagnosis.StepKey, command?.StepId),
                    new(ReviewInfrastructureDiagnosis.CommandKey, CommandLine(command)),
                ]));

    internal BaselineComparison RequireBaselineComparison(
        BaselineComparison? comparison,
        ReviewCommandDto command)
        => comparison ?? throw BaselineUnavailable(
            $"Baseline comparison for '{command.StepId}' produced no result.",
            _baselineSha,
            command);

    private static string? CommandLine(ReviewCommandDto? command)
        => command is null
            ? null
            : string.Join(' ', new[] { command.FileName }.Concat(command.Arguments));

    private static async Task<FileStream> AcquireCacheLockAsync(string path, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    path,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.Asynchronous);
            }
            catch (IOException)
            {
                await Task.Delay(100, ct);
            }
        }
    }

    private PostMergeEnvelopeFingerprint? _attemptLastEnvelope;

    /// <summary>
    /// The envelope of the last command. A tool step reads its own, because
    /// another step may finish a command at the same time (AGT-4654); the
    /// attempt keeps the latest for its environment evidence.
    /// </summary>
    private PostMergeEnvelopeFingerprint? LastEnvelope
    {
        get => _toolStep.Value is { } step ? step.LastEnvelope : _attemptLastEnvelope;
        set
        {
            if (_toolStep.Value is { } step) step.LastEnvelope = value;
            _attemptLastEnvelope = value;
        }
    }

    /// <summary>The tool step the current flow runs, when the attempt runs its tool steps (AGT-4654).</summary>
    private readonly AsyncLocal<ReviewToolStepScope?> _toolStep = new();

    public ReviewEnvironmentDto EnvironmentEvidence(
        ReviewLeaseDto? authority = null,
        ReviewWorkerProvenanceDto? worker = null)
    {
        // A re-claim changes who may submit the report without moving the
        // detached worker. Attribute the execution to the current authority,
        // while retaining the paths, ports, and namespace that were physically
        // materialized for the original lease.
        var attribution = authority ?? _lease;
        var toolchain = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["runtime"] = RuntimeInformation.FrameworkDescription,
            ["git"] = ExecutableIdentity("git"),
        };
        foreach (var command in _subject.Plan.Commands)
            toolchain[$"command:{command.StepId}"] = ExecutableIdentity(
                _agentCommands.PlannedExecutable(command));
        foreach (var command in _subject.Plan.Preparation ?? [])
            toolchain[$"command:{command.StepId}"] = ExecutableIdentity(command.FileName);
        return new ReviewEnvironmentDto(
            attribution.HostId,
            attribution.ExecutorId,
            attribution.InstanceId,
            RuntimeInformation.OSDescription,
            RuntimeInformation.ProcessArchitecture.ToString(),
            RuntimeInformation.FrameworkDescription,
            toolchain,
            new Dictionary<string, string>
            {
                ["serviceRole"] = "remote-review-executor",
                ["workspace"] = AttemptRoot,
                ["cache"] = CachePath,
                ["baselineResultCache"] = BaselineCacheRoot,
                ["dependencyCache"] = DependencyCacheRoot,
                ["nugetPackages"] = NuGetPackagesPath,
                ["temp"] = TempPath,
                ["ports"] = $"{_lease.PortBase}-{_lease.PortBase + 7}",
                ["buildServers"] = ReviewBuildServerIsolation.IsIsolated(ProcessEnvironment())
                    ? "per-attempt"
                    : "host-shared",
                // The configured floor, not the effective per-command window: each
                // command's actual window also grows with its own budget (AGT-2851).
                ["hangWatchdogFloorSeconds"] = Math.Max(0, _options.ReviewNoCpuProgressSeconds)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["containers"] = _lease.ResourceNamespace,
                ["databases"] = _lease.ResourceNamespace,
                ["credentials"] = "review-read-only",
            },
            worker) { Envelope = LastEnvelope };
    }

    /// <summary>
    /// Reaps processes still rooted in this attempt without removing it, so a
    /// relaunched worker resumes in the same workspace alone (AGT-3647).
    /// </summary>
    internal async Task ReapResidentProcessesAsync(string attemptId)
    {
        if (Directory.Exists(AttemptRoot))
            await CliProcessReaper.ReapWorkspaceAsync(AttemptRoot, attemptId, _log, CancellationToken.None);
        if (Directory.Exists(TempRoot))
            await CliProcessReaper.ReapWorkspaceAsync(TempRoot, attemptId, _log, CancellationToken.None);
    }

    public async Task<bool> CleanupAsync(string attemptId = "unknown")
    {
        if (!Directory.Exists(AttemptRoot))
        {
            RemoveTempRoot();
            return true;
        }
        var expectedRoot = Path.GetFullPath(_options.ReviewWorkDir)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(AttemptRoot);
        if (!target.StartsWith(expectedRoot, StringComparison.Ordinal)
            || string.Equals(target.TrimEnd(Path.DirectorySeparatorChar),
                expectedRoot.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.Ordinal))
            throw new InvalidOperationException("Refusing review cleanup outside the configured attempt root.");
        // A worker that died without a live daemon watching it can leave its CLI
        // child running with this attempt root as its cwd. Deleting the tree out
        // from under a live process turns it into an untraceable "(deleted)" cwd
        // zombie (AGT-2759), so every process rooted here is reaped first.
        await CliProcessReaper.ReapWorkspaceAsync(target, attemptId, _log, CancellationToken.None);
        await CliProcessReaper.ReapWorkspaceAsync(TempRoot, attemptId, _log, CancellationToken.None);
        RemoveTempRoot();
        // The attempt root holds a clone, so it contains read-only git objects
        // and possibly reparse points - a plain recursive delete cannot remove it.
        ResilientDirectory.Delete(target);
        return !Directory.Exists(target);
    }

    /// <summary>
    /// Best effort: a temp root that survives is an orphan once the attempt
    /// directory is gone, and the retention sweep removes it by its owner file.
    /// </summary>
    private void RemoveTempRoot()
    {
        if (!ReviewAttemptTemp.Remove(TempRoot))
            _log($"review temp cleanup failed path={TempRoot}; retention sweep retries");
    }

    private async Task MaterializeGitAsync(string repositoryUrl,
        IReadOnlyList<string>? sparsePaths, CancellationToken ct)
    {
        var credential = RepositoryCredential();
        var keyPath = _options.EnrolledRepositoryIdentity || _options.Role == "gate" ? null
            : RunnerFirstRunGitCredentials.Key(_options.StateDir, repositoryUrl);
        var cloneUrl = keyPath is null || repositoryUrl.StartsWith("git@github.com:", StringComparison.Ordinal)
            ? RepositoryCredentialRouting.RepositoryUrl(repositoryUrl, _options.EnrolledRepositoryIdentity)
            : "git@github.com:" + new Uri(repositoryUrl).AbsolutePath.TrimStart('/');
        var resultRef = string.IsNullOrWhiteSpace(_subject.ResultRef)
            ? _subject.ExpectedResultSha
            : _subject.ResultRef!;
        var sourceUrl = credential?.CloneUrl ?? cloneUrl;
        async Task<ProcessResult> Run(string cwd, IReadOnlyList<string> args,
            bool credentialed, CancellationToken token)
        {
            var arguments = credentialed && credential is not null
                ? CredentialedGitArguments(credential, args.ToArray())
                : ["-c", "credential.helper=", .. args];
            return await ProcessRunner.RunAsync("git", arguments, cwd,
                environment: credentialed && credential is not null
                    ? CredentialedGitEnvironment(credential) : GitTransportEnvironment(),
                clearEnvironment: true, ct: token);
        }
        (long bytes, TimeSpan ready) source;
        try
        {
            source = await HostSourceObjectCache.MaterializeAsync(sourceUrl,
                resultRef, _subject.ExpectedResultSha, RepositoryPath, Run, _utcNow, ct, sparsePaths);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
            or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new ReviewInfrastructureException("SourceUnavailable",
                $"Review source materialization failed at '{RepositoryPath}' "
                + $"using cache '{HostSourceObjectCache.Root}': {exception.Message}", exception);
        }
        catch (ReviewInfrastructureException exception) when (credential is null
            && exception.Classification == "SnapshotUnavailable"
            && LooksLikeMissingReadAccess(exception.Message))
        {
            throw new ReviewInfrastructureException(
                "SnapshotUnavailable",
                $"Repository fetch failed: the review host has no read access to '{repositoryUrl}'. "
                + (_options.EnrolledRepositoryIdentity
                    ? $"Bind the host to the project and check GitHub App coverage or supply a verified source bundle: {exception.Message}"
                    : $"Check GitHub App coverage or the scoped read credential in {ReviewRepositoryCredentials.FileVariable}: {exception.Message}"));
        }
        var (bytes, ready) = source;
        _log($"review_source_ready subject={_subject.SubjectId} bytes={bytes} ready_ms={ready.TotalMilliseconds:F0}");
    }

    /// <summary>
    /// The read credential this host holds for exactly the subject's repository.
    /// AGT-3408: a held credential is used whatever the plan's visibility says,
    /// so a project wrongly marked public costs nothing. This widens nothing:
    /// <see cref="ReviewRepositoryCredentials.Find"/> matches one repository, and
    /// only the clone and fetch processes ever receive it. A public plan does
    /// not depend on the credentials file: a file that turns unreadable or
    /// malformed later leaves it with the credential-free clone.
    /// </summary>
    private ReviewRepositoryCredential? RepositoryCredential()
    {
        if (_options.Role == "gate" || string.IsNullOrWhiteSpace(_subject.RepositoryUrl)) return null;
        try
        {
            if (!_options.EnrolledRepositoryIdentity
                && RunnerFirstRunGitCredentials.Token(_options.StateDir, _subject.RepositoryUrl) is { } firstRun)
                return firstRun;
            return ReviewRepositoryCredentials.LoadForHost(_options.StateDir, _options.ReviewGitCredentialsFile,
                    _options.EnrolledRepositoryIdentity)
                .Find(_subject.RepositoryUrl);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException
                                              or UnauthorizedAccessException)
        {
            if (!_subject.Plan.PrivateRepository) return null;
            throw new ReviewInfrastructureException(
                "SnapshotUnavailable",
                $"Review repository credentials are unreadable: {exception.Message}");
        }
    }

    private IReadOnlyDictionary<string, string?> GitTransportEnvironment()
    {
        var environment = new Dictionary<string, string?>(ProcessEnvironment(), StringComparer.Ordinal);
        if (_options.EnrolledRepositoryIdentity)
        {
            RepositoryCredentialRouting.ApplyScoped(environment, config: null);
            return environment;
        }
        if (_options.Role == "gate" || string.IsNullOrWhiteSpace(_subject.RepositoryUrl)
            || RunnerFirstRunGitCredentials.Key(_options.StateDir, _subject.RepositoryUrl) is not { } keyPath)
            return environment;
        var quotedKey = keyPath.Replace("'", "'\\''", StringComparison.Ordinal);
        var knownHosts = Path.Combine(Path.GetDirectoryName(keyPath)!, "known_hosts")
            .Replace("'", "'\\''", StringComparison.Ordinal);
        environment["GIT_SSH_COMMAND"] = $"ssh -i '{quotedKey}' -o IdentitiesOnly=yes -o BatchMode=yes "
            + $"-o StrictHostKeyChecking=accept-new -o UserKnownHostsFile='{knownHosts}'";
        return environment;
    }

    internal static bool LooksLikeMissingReadAccess(string stderr)
        => stderr.Contains("could not read Username", StringComparison.OrdinalIgnoreCase)
           || stderr.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase)
           || stderr.Contains("Repository not found", StringComparison.OrdinalIgnoreCase)
           || stderr.Contains("terminal prompts disabled", StringComparison.OrdinalIgnoreCase);

    private const string CredentialProtocolVariable = "AGENT_REVIEW_GIT_PROTOCOL";
    private const string CredentialHostVariable = "AGENT_REVIEW_GIT_HOST";
    private const string CredentialPathVariable = "AGENT_REVIEW_GIT_PATH";
    private const string CredentialUsernameVariable = "AGENT_REVIEW_GIT_USERNAME";
    private const string CredentialPasswordVariable = "AGENT_REVIEW_GIT_PASSWORD";

    /// <summary>
    /// Inline credential helper. It answers only a <c>get</c> for exactly the
    /// scoped protocol, host and repository path, so a rewritten URL or a
    /// redirect to another repository never receives the token.
    /// </summary>
    private const string CredentialHelper =
        "!f() { test \"$1\" = get || exit 0; p=; h=; r=; "
        + "while IFS= read -r line && test -n \"$line\"; do case \"$line\" in "
        + "protocol=*) p=${line#protocol=};; host=*) h=${line#host=};; path=*) r=${line#path=};; esac; done; "
        + "r=${r%/}; r=${r%.git}; "
        + "h=$(printf %s \"$h\" | tr '[:upper:]' '[:lower:]'); r=$(printf %s \"$r\" | tr '[:upper:]' '[:lower:]'); "
        + "test \"$p\" = \"$" + CredentialProtocolVariable + "\" && test \"$h\" = \"$" + CredentialHostVariable + "\" "
        + "&& test \"$r\" = \"$" + CredentialPathVariable + "\" || exit 0; "
        + "printf 'username=%s\\npassword=%s\\n' \"$" + CredentialUsernameVariable + "\" \"$"
        + CredentialPasswordVariable + "\"; }; f";

    private static string NullDevice => OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

    /// <summary>
    /// Git arguments for a child process that holds the scoped credential.
    /// Every inherited helper is cleared, hooks, ask-pass programs, redirects,
    /// automatic maintenance and every transport except the credential's own
    /// are switched off.
    /// </summary>
    internal static IReadOnlyList<string> CredentialedGitArguments(
        ReviewRepositoryCredential credential,
        params string[] command)
        =>
        [
            "-c", "credential.helper=",
            "-c", "credential.helper=" + CredentialHelper,
            "-c", "credential.useHttpPath=true",
            "-c", "core.askPass=",
            "-c", "core.hooksPath=" + NullDevice,
            "-c", "protocol.allow=never",
            "-c", $"protocol.{credential.Scheme}.allow=always",
            "-c", "http.followRedirects=false",
            "-c", "http.sslVerify=true",
            "-c", "gc.auto=0",
            "-c", "maintenance.auto=false",
            .. command,
        ];

    /// <summary>
    /// <see cref="ProcessEnvironment"/> plus the credential, for the clone and
    /// fetch child processes only. The attempt HOME may hold a global config
    /// written by review commands, so the global config is ignored here.
    /// </summary>
    internal IReadOnlyDictionary<string, string?> CredentialedGitEnvironment(ReviewRepositoryCredential credential)
        => CredentialedGitEnvironment(credential, ProcessEnvironment());

    /// <summary>
    /// <paramref name="baseEnvironment"/> plus the credential and the switches
    /// that keep every global and system git config out of the child process.
    /// </summary>
    internal static IReadOnlyDictionary<string, string?> CredentialedGitEnvironment(
        ReviewRepositoryCredential credential,
        IReadOnlyDictionary<string, string?> baseEnvironment)
    {
        var environment = new Dictionary<string, string?>(baseEnvironment, StringComparer.Ordinal)
        {
            ["GIT_CONFIG_GLOBAL"] = NullDevice,
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_TERMINAL_PROMPT"] = "0",
            [CredentialProtocolVariable] = credential.Scheme,
            [CredentialHostVariable] = credential.Authority,
            [CredentialPathVariable] = credential.RepositoryPath,
            [CredentialUsernameVariable] = credential.Username,
            [CredentialPasswordVariable] = credential.Password,
        };
        return environment;
    }

    /// <summary>
    /// Fetches <paramref name="reference"/> of a private repository after review
    /// commands may have run. Those commands can rewrite the workspace's
    /// <c>.git/config</c>, hooks and HOME, so the credentialed fetch runs in a
    /// fresh runner-owned repository and the workspace then pulls the objects
    /// from it over the local transport, without any credential. On success
    /// the workspace's <c>FETCH_HEAD</c> names the fetched commit, exactly as a
    /// direct fetch from origin would.
    /// </summary>
    private async Task<ProcessResult> FetchPrivateRefAsync(
        ReviewRepositoryCredential credential,
        string reference,
        CancellationToken ct)
    {
        var side = Path.Combine(AttemptRoot, ".private-fetch-" + Guid.NewGuid().ToString("N"));
        try
        {
            // No template and no attempt-global config: either could seed the
            // side repository with a proxy or TLS setting written by a review
            // command.
            var initEnvironment = new Dictionary<string, string?>(ProcessEnvironment(), StringComparer.Ordinal)
            {
                ["GIT_CONFIG_GLOBAL"] = NullDevice,
            };
            var init = await ProcessRunner.RunAsync(
                "git", ["init", "--bare", "--quiet", "--template=",
                    _subject.ExpectedResultSha.Length == 64 ? "--object-format=sha256" : "--object-format=sha1", side], AttemptRoot,
                environment: initEnvironment, clearEnvironment: true, ct: ct);
            if (!init.Success) return init;
            var fetched = await ProcessRunner.RunAsync(
                "git",
                CredentialedGitArguments(
                    credential, "fetch", "--no-tags", "--no-recurse-submodules", credential.CloneUrl, $"+{reference}:refs/agent-review/fetched"),
                side,
                environment: CredentialedGitEnvironment(credential),
                clearEnvironment: true,
                ct: ct);
            if (!fetched.Success) return fetched;
            return await ProcessRunner.RunAsync(
                "git",
                ["-c", "credential.helper=", "-c", "protocol.file.allow=always",
                    "fetch", "--no-tags", side, "refs/agent-review/fetched"],
                RepositoryPath,
                environment: ProcessEnvironment(),
                clearEnvironment: true,
                ct: ct);
        }
        finally
        {
            // Teardown must not replace the fetch result with a delete error.
            ResilientDirectory.TryDelete(side);
        }
    }

    /// <summary>
    /// Gate bundle source (DP-S4): a verification gate downloads its immutable
    /// bundle from the gate authority instead of a run artifact. The digest is
    /// still checked by the host source cache before materialization.
    /// </summary>
    internal Func<CancellationToken, Task<byte[]>>? BundleDownload { get; set; }

    private async Task MaterializeBundleAsync(TaskServerClient client,
        IReadOnlyList<string>? sparsePaths, CancellationToken ct)
    {
        async Task<byte[]> Download(CancellationToken token)
        {
            if (BundleDownload is { } bundleDownload) return await bundleDownload(token);
            var artifact = await client.GetArtifactContentAsync(_subject.SourceRunId,
                _subject.SourceBundleArtifactId!, token);
            if (artifact is null)
                throw new ReviewInfrastructureException("SnapshotUnavailable",
                    "Immutable source bundle is unavailable.");
            return Convert.FromBase64String(artifact.ContentBase64);
        }
        async Task<ProcessResult> Run(string cwd, IReadOnlyList<string> args,
            bool _, CancellationToken token)
            => await ProcessRunner.RunAsync("git", ["-c", "credential.helper=", .. args], cwd,
                environment: ProcessEnvironment(), clearEnvironment: true, ct: token);
        (long bytes, TimeSpan ready) source;
        try
        {
            source = await HostSourceObjectCache.MaterializeBundleAsync(
                _subject.SourceBundleSha256!, _subject.ExpectedResultSha, RepositoryPath,
                Download, Run, _utcNow, ct, sparsePaths);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
            or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new ReviewInfrastructureException("SourceUnavailable",
                $"Review source materialization failed at '{RepositoryPath}' "
                + $"using cache '{HostSourceObjectCache.Root}': {exception.Message}", exception);
        }
        var (bytes, ready) = source;
        _log($"review_source_ready subject={_subject.SubjectId} bytes={bytes} ready_ms={ready.TotalMilliseconds:F0}");
    }

    private async Task<string> GitValueAsync(string first, string second, CancellationToken ct)
        => await GitValueAsync([first, second], ct);

    private async Task<string> GitValueAsync(string first, string second, string third, CancellationToken ct)
        => await GitValueAsync([first, second, third], ct);

    private async Task<string> GitValueAsync(IReadOnlyList<string> arguments, CancellationToken ct)
        => await GitValueAtAsync(
            RepositoryPath,
            arguments,
            ProcessEnvironment(),
            ct);

    private static async Task<string> GitValueAtAsync(
        string repositoryPath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> environment,
        CancellationToken ct)
    {
        var result = await ProcessRunner.RunAsync(
            "git", arguments, repositoryPath,
            environment: environment, clearEnvironment: true, ct: ct);
        if (!result.Success)
            throw new ReviewInfrastructureException(
                "WorkspaceProofFailed",
                $"git {string.Join(' ', arguments)} failed: {result.StdErr.Trim()}");
        return result.StdOut.Trim();
    }

    private async Task GitRequiredAsync(IReadOnlyList<string> arguments, CancellationToken ct)
        => _ = await GitValueAsync(arguments, ct);

    private ReviewWorkspaceProofDto Proof(
        string repositoryId,
        string head,
        string tree,
        bool dirtyAfter)
        => new(
            repositoryId,
            _subject.ExpectedResultSha,
            head,
            tree,
            _dirtyBefore,
            dirtyAfter,
            HashText(Path.GetFullPath(AttemptRoot)),
            _lease.ResourceNamespace,
            _subject.Plan.IntegrationRef,
            // Reported only once actually resolved. Claiming a base the review
            // never compared against would let the integration gate skip a
            // suite on a state nobody verified (AGT-2839).
            _baselineSha,
            _reviewedIntegrationTipSha);

    private TestQuarantinePartition QuarantinePartition(IReadOnlyList<string> failures)
    {
        var now = DateTimeOffset.UtcNow;
        var read = TestQuarantinePolicy.ReadUnion(RepositoryPath, _subject.Plan.Quarantines, now);
        foreach (var issue in read.Issues) _log("test quarantine issue: " + issue);
        return TestQuarantinePolicy.Partition(failures, read.Entries, DateOnly.FromDateTime(now.UtcDateTime));
    }

    private BaselineComparison ApplyDeclaredQuarantine(BaselineComparison comparison)
    {
        var baseline = QuarantinePartition(comparison.BaselineFailures);
        return comparison with
        {
            InitialFailures = QuarantinePartition(comparison.InitialFailures).Blocking,
            NewFailures = QuarantinePartition(comparison.NewFailures).Blocking,
            PreExistingFailures = QuarantinePartition(comparison.PreExistingFailures).Blocking,
            BaselineFailures = baseline.Blocking,
            BaselineExitCode = baseline.AllQuarantined ? 0 : comparison.BaselineExitCode,
        };
    }

    internal static ReviewVerdictDto BaselineVerdict(
        ReviewCommandDto command,
        BaselineComparison comparison)
    {
        var newFailures = comparison.NewFailures.Count == 0
            ? "0 new failures"
            : $"{comparison.NewFailures.Count} new failures: {string.Join(", ", comparison.NewFailures)}";
        var preExisting = comparison.PreExistingFailures.Count == 0
            ? "0 pre-existing failures"
            : $"{comparison.PreExistingFailures.Count} pre-existing failures: {string.Join(", ", comparison.PreExistingFailures)}";
        var quarantined = comparison.FlakyQuarantinedFailures.Count == 0
            ? "0 flaky quarantined failures"
            : $"{comparison.FlakyQuarantinedFailures.Count} flaky quarantined failures: {string.Join(", ", comparison.FlakyQuarantinedFailures)}";
        var owner = ReviewFailureAttributionPolicy.Attribute(
            commandFailed: true,
            command.BaselineMode,
            comparison.BaselineSha,
            comparison.BaselineExitCode,
            comparison.NewFailures);
        var classification = owner switch
        {
            ReviewFailureOwner.IntegrationBranch => IntegrationBranchDefectClassification,
            _ when comparison.NewFailures.Count > 0 => "NewTestFailures",
            _ when comparison.FlakyQuarantinedFailures.Count > 0 => ReviewFlakyTestIndex.VerdictClassification,
            _ => "BaselineCompared",
        };
        if (comparison.Diagnosis is { } measuredDiagnosis)
        {
            var diagnosis = measuredDiagnosis.Classification == DeliveryFailureDiagnosis.Environment
                && owner == ReviewFailureOwner.IntegrationBranch
                && ReviewBaselineModes.IsExitStatus(command.BaselineMode)
                ? new DeliveryFailureDiagnosisResult(IntegrationBranchDefectClassification, measuredDiagnosis.Confidence,
                    measuredDiagnosis.Evidence.Append($"{command.StepId} was already red on baseline {comparison.BaselineSha}").ToArray())
                : measuredDiagnosis;
            return new ReviewVerdictDto(
                command.Aspect,
                diagnosis.ChargesCard ? "block"
                    : ReviewUnattributedTestFailurePolicy.IsNonBlocking(diagnosis) ? "concerns" : "pass",
                diagnosis.Classification,
                string.Join("; ", diagnosis.Evidence) +
                (ReviewTestFailureAttribution.IsHostCrash(diagnosis) ? "; tests-running-at-abort=" : "; failed-tests=") +
                string.Join(", ", comparison.InitialFailures) +
                $"; confidence={diagnosis.Confidence:0.00}; baseline={comparison.BaselineSha} ({comparison.Provenance})",
                $"command:{command.StepId}; baseline:{comparison.BaselineSha}",
                diagnosis.ChargesCard
                    ? comparison.AssertionEvidence.Count > 0
                        ? string.Join(", ", comparison.AssertionEvidence.Where(proof => proof.IncompleteReason is null).Select(proof => proof.Test))
                        : comparison.InitialFailures.Count > 0
                        ? string.Join(", ", comparison.InitialFailures)
                        : $"failed command {command.StepId}"
                    : "none",
                diagnosis);
        }
        var baselineState = comparison.BaselineExitCode == 0
            ? "green on the merge base"
            : $"already exiting {comparison.BaselineExitCode} on the merge base";
        return new ReviewVerdictDto(
            command.Aspect,
            owner == ReviewFailureOwner.Delivery ? "block" : "pass",
            classification,
            $"{newFailures}; {preExisting}; {quarantined}. Step {command.StepId} is {baselineState}. " +
            $"Baseline {comparison.BaselineSha} ({comparison.Provenance}).",
            $"command:{command.StepId}; baseline:{comparison.BaselineSha}",
            owner == ReviewFailureOwner.Delivery
                ? comparison.NewFailures.Count > 0
                    ? string.Join(", ", comparison.NewFailures)
                    : $"successful execution of {command.StepId}"
                : "none");
    }

    /// <summary>
    /// Verdict classification and review outcome token for a gate that was
    /// already red on the integration branch (AGT-2819).
    /// </summary>
    internal const string IntegrationBranchDefectClassification = "IntegrationBranchDefect";

    private static IReadOnlyList<string> SubjectFailures(
        ReviewCommandDto command,
        ProcessResult result)
    {
        // Exit-status comparison has no failure names to diff. Synthesising the
        // <unparsed failure> marker for a lint command made a gate that was
        // already red on the integration branch look like a brand-new product
        // failure on every card that passed through it (AGT-2819).
        if (ReviewBaselineModes.IsExitStatus(command.BaselineMode)) return [];
        var failures = ParsedTestFailures(result);
        if (!result.Success && failures.Count == 0)
            return [$"<unparsed failure in {command.StepId}>"];
        return failures;
    }

    /// <summary>
    /// Failure names recorded for the merge-base run. Empty under exit-status
    /// comparison, where the exit code alone carries the baseline's state.
    /// </summary>
    private static IReadOnlyList<string> BaselineFailures(
        ReviewCommandDto command,
        ProcessResult result)
        => ReviewBaselineModes.IsExitStatus(command.BaselineMode)
            ? []
            : ParsedTestFailures(result);

    /// <summary>
    /// One line for a test-failures baseline that exited non-zero without a
    /// test result: the step, the exit code and the lines that explain the
    /// failure, from stdout as well as stderr (AGT-3430). The first stderr line
    /// used to be quoted, which was npm's version notice while the cause sat in
    /// stdout.
    /// </summary>
    internal static string UnrunBaselineSummary(ReviewCommandDto command, ProcessResult result)
    {
        var failure = ReviewCommandExitDiagnosis.FailureText(result.StdOut, result.StdErr);
        var summary = $"baseline {command.StepId} exited {result.ExitCode} without reporting a test result";
        return failure is null ? summary : $"{summary}: {failure}";
    }

    internal static IReadOnlyList<string> ParsedTestFailures(ProcessResult result)
    {
        if (result.ReviewTestRun is { IncompleteReason: null } run)
            return run.Cases.Where(test => test.Outcome == "Failed").Select(test => test.Name)
                .Distinct(StringComparer.Ordinal).ToArray();
        if (result.Success) return [];
        var failures = new HashSet<string>(StringComparer.Ordinal);
        var fileFailures = new HashSet<string>(StringComparer.Ordinal);
        var wrapperFailures = new HashSet<string>(StringComparer.Ordinal);
        string? jestFile = null;
        foreach (var line in $"{result.StdOut}\n{result.StdErr}"
                     .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var normalizedLine = TestConsoleOutput.StripAnsi(line);
            var match = DotNetFailedPrefix.Match(normalizedLine);
            if (!match.Success) match = DotNetFailSuffix.Match(normalizedLine);
            if (match.Success)
            {
                AddFailure(failures, match.Groups["name"].Value);
                continue;
            }

            match = KarmaFailure.Match(normalizedLine);
            if (match.Success)
            {
                AddFailure(failures, match.Groups["name"].Value);
                continue;
            }

            match = TestFileFailure.Match(normalizedLine);
            if (match.Success)
            {
                var name = NormalizeFailureName(match.Groups["name"].Value);
                if (name.Contains(" > ", StringComparison.Ordinal))
                    AddFailure(failures, name);
                else
                {
                    jestFile = name;
                    AddFailure(fileFailures, name);
                }
                continue;
            }

            match = JestFailure.Match(normalizedLine);
            if (match.Success)
            {
                var name = NormalizeFailureName(match.Groups["name"].Value);
                if (jestFile is not null)
                    fileFailures.Remove(jestFile);
                AddFailure(failures, jestFile is null ? name : $"{jestFile} > {name}");
                continue;
            }

            if (NodeTapNonFailure.IsMatch(normalizedLine))
                continue;

            match = NodeTapFailure.Match(normalizedLine);
            if (!match.Success) match = NodeSpecFailure.Match(normalizedLine);
            if (match.Success)
            {
                AddFailure(failures, match.Groups["name"].Value);
                continue;
            }

            match = NpmLifecycleFailure.Match(normalizedLine);
            if (!match.Success) match = NpmLegacyLifecycleFailure.Match(normalizedLine);
            if (match.Success)
            {
                AddFailure(wrapperFailures, $"npm script {match.Groups["script"].Value}");
                continue;
            }

            if (NpmTestFailure.IsMatch(normalizedLine))
                wrapperFailures.Add("npm test");
        }
        failures.UnionWith(fileFailures);
        var parsed = failures.Count > 0 ? failures : wrapperFailures;
        return parsed
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static void AddFailure(ISet<string> failures, string value)
    {
        var name = NormalizeFailureName(value);
        if (name.Length > 0 && !name.StartsWith("!", StringComparison.Ordinal))
            failures.Add(name);
    }

    private static string NormalizeFailureName(string value)
        => FailureHierarchySeparator.Replace(value.Trim(), " > ");

    private string CommandHash(ReviewCommandDto command, IReadOnlyDictionary<string, string>? declared = null)
    {
        var text = new StringBuilder(command.FileName);
        // Both baseline and candidate caches are bound to the shared resource shape.
        text.Append("\0project-prepare=v1");
        text.Append("\0test-envelope=").Append(ReviewBaselineResultCache.EnvironmentContractVersion)
            .Append(':').Append(TestEnvelope.ProcessorCount)
            .Append("\0declared=").Append(TestEnvelope.DeclaredDigest(
                declared ?? _candidateDeclaration ?? TestEnvelope.EmptyEnvironment));
        foreach (var argument in command.Arguments)
            text.Append('\0').Append(argument);
        text.Append('\0').Append(command.WorkingSubdir);
        // AGT-4990: a stage environment changes what runs; without one the hash is unchanged.
        if (command.StageEnvironment is { Count: > 0 } stage)
            text.Append("\0stage-environment=").Append(TestEnvelope.DeclaredDigest(stage));
        // The comparison mode decides what the cached baseline entry means
        // (failure names versus exit status only), so it belongs in the key.
        text.Append('\0').Append(command.BaselineMode);
        // A pre-upgrade comparison may have measured the test without its outputs.
        foreach (var build in ReviewToolStepDependencies.PrerequisiteBuilds(_subject.Plan, command))
            text.Append("\0prerequisite=").Append(build.StepId).Append(':').Append(CommandHash(build, declared));
        return HashText(text.ToString());
    }

    private static readonly Regex DotNetFailedPrefix = new(
        @"^\s*Failed\s+(?<name>.+?)\s+\[[^\]]+\]\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DotNetFailSuffix = new(
        @"^\s*(?:\[[^\]]+\]\s+)?(?<name>.+?)\s+\[FAIL\]\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex KarmaFailure = new(
        @"^\s*.+?\([^)]*\)\s+(?<name>.+?)\s+FAILED\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TestFileFailure = new(
        @"^\s*FAIL\s+(?<name>.+?)(?:\s+\(\d+(?:\.\d+)?\s*(?:ms|s)\))?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex JestFailure = new(
        @"^\s*●\s+(?<name>.+?)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex NodeTapFailure = new(
        @"^\s*not ok\s+\d+\s+-\s+(?<name>.+?)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex NodeTapNonFailure = new(
        @"^\s*not ok\s+\d+\s+-\s+.+?\s+#\s+(?:SKIP|TODO)\b.*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex NodeSpecFailure = new(
        @"^\s*✖\s+(?<name>.+?)(?:\s+\([\d.]+\s*m?s\))?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex NpmLifecycleFailure = new(
        """^\s*npm\s+(?:ERR!|error)\s+Lifecycle script\s+[`'"](?<script>[^`'"]+)[`'"]\s+failed\b.*$""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex NpmLegacyLifecycleFailure = new(
        @"^\s*npm\s+ERR!\s+Failed at the\s+.+\s+(?<script>\S+)\s+script\.\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex NpmTestFailure = new(
        @"^\s*npm\s+ERR!\s+Test failed\.\s+See above for more details\.?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex FailureHierarchySeparator = new(
        @"\s+(?:›|>)\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static bool AgentCommandUnavailable(ReviewCommandDto command, ProcessResult result)
        => ReviewCommandKinds.IsAgent(command.ExecutionKind)
           && !result.Success
           && !result.StdOut.Contains("[[ASPECT_VERDICT:", StringComparison.Ordinal);

    /// <summary>
    /// AGT-3420: a failed agent aspect whose CLI does not know its model. A
    /// missing CLI binary (exit 127) stays a host <c>ToolUnavailable</c>.
    /// </summary>
    internal static bool AgentModelUnknownToCli(ReviewCommandDto command, ProcessResult result)
        => AgentCommandUnavailable(command, result)
           && result.ExitCode != 127
           && ReviewModelConfigurationPolicy.IsModelUnknownToCli(
               command.CliType ?? command.FileName, command.Model, result.StdOut + "\n" + result.StdErr);

    /// <summary>
    /// True when an agent-aspect call was killed on its own timeout budget
    /// (AGT-2749 addendum). <see cref="CarWorkerExecution"/> reports this as
    /// exit code 124 with a <c>"timeout"</c> signal; distinct from a genuinely
    /// missing or crashed toolchain, which <see cref="AgentCommandUnavailable"/>
    /// still classifies as <c>ToolUnavailable</c>.
    /// </summary>
    private static bool AspectCommandTimedOut(ReviewCommandDto command, CommandExecution execution)
        => ReviewCommandKinds.IsAgent(command.ExecutionKind)
           && (execution.Signal == "timeout" || execution.Process.ExitCode == 124);

    internal static string HashText(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private string ExecutableIdentity(string fileName, IReadOnlyDictionary<string, string?>? environment = null)
    {
        var path = ResolveExecutable(fileName, environment);
        if (path is null)
            return $"unresolved:{fileName}";
        using var stream = File.OpenRead(path);
        var digest = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return $"{Path.GetFullPath(path)};sha256={digest};size={stream.Length}";
    }

    private string? ResolveExecutable(string fileName, IReadOnlyDictionary<string, string?>? environment = null)
    {
        if (Path.IsPathFullyQualified(fileName))
            return File.Exists(fileName) ? fileName : null;
        if (fileName.Contains(Path.DirectorySeparatorChar)
            || fileName.Contains(Path.AltDirectorySeparatorChar))
        {
            var repositoryRelative = Path.GetFullPath(Path.Combine(RepositoryPath, fileName));
            return File.Exists(repositoryRelative) ? repositoryRelative : null;
        }

        var pathValue = (environment ?? ProcessEnvironment()).TryGetValue("PATH", out var configuredPath)
            ? configuredPath
            : null;
        foreach (var directory in (pathValue ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate)) return candidate;
            if (!OperatingSystem.IsWindows()) continue;
            foreach (var extension in (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT")
                         .Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                candidate = Path.Combine(directory, fileName + extension);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private static bool SafeEnvironmentName(string name)
        => name.Length is > 0 and <= 128
           && (char.IsLetter(name[0]) || name[0] == '_')
           && name.All(ch => char.IsLetterOrDigit(ch) || ch == '_');

    internal static string SafeSegment(string value)
        => new(value.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
}

/// <summary>
/// Last time a running review command wrote anything on either stream. Shared
/// between the process reader callbacks and the silence watchdog, so the only
/// mutable state is one interlocked tick count.
/// </summary>
internal sealed class CommandOutputClock
{
    private long _ticks = DateTime.UtcNow.Ticks;

    public void Mark() => Interlocked.Exchange(ref _ticks, DateTime.UtcNow.Ticks);

    public TimeSpan SilentFor(DateTime nowUtc)
        => TimeSpan.FromTicks(Math.Max(0, nowUtc.Ticks - Interlocked.Read(ref _ticks)));
}

/// <summary>Which hang detector, if any, ended a review command.</summary>
internal enum StallDetector
{
    None,
    Silence,
    NoCpuProgress,
}

/// <summary>
/// Records which hang detector - not the command budget - ended a review
/// command, so the cancellation is reported under the detector that actually
/// fired instead of assuming one always wins. The silence watchdog and the
/// no-CPU-progress watchdog run concurrently and can both observe a blocked
/// tree; whichever calls <see cref="TryRecordSilence"/> or
/// <see cref="TryRecordNoCpuProgress"/> first claims the kill, and the other
/// call is a no-op (AGT-2851).
/// </summary>
internal sealed class StallDetection
{
    private readonly object _gate = new();
    private bool _claimed;

    public StallDetector Detector { get; private set; } = StallDetector.None;
    public TimeSpan? Silence { get; private set; }
    public TimeSpan? SilenceWindow { get; private set; }
    public TimeSpan? CpuElapsed { get; private set; }
    public TimeSpan? NoCpuProgressWindow { get; private set; }
    public TimeSpan? SampledCpu { get; private set; }

    public bool TryRecordSilence(TimeSpan silence, TimeSpan window)
    {
        lock (_gate)
        {
            if (_claimed) return false;
            _claimed = true;
            Detector = StallDetector.Silence;
            Silence = silence;
            SilenceWindow = window;
            return true;
        }
    }

    public bool TryRecordNoCpuProgress(TimeSpan elapsed, TimeSpan window, TimeSpan? sampledCpu)
    {
        lock (_gate)
        {
            if (_claimed) return false;
            _claimed = true;
            Detector = StallDetector.NoCpuProgress;
            CpuElapsed = elapsed;
            NoCpuProgressWindow = window;
            SampledCpu = sampledCpu;
            return true;
        }
    }

    public StallDiagnostics? ToDiagnostics()
        => Detector == StallDetector.None
            ? null
            : new StallDiagnostics(Detector, Silence, SilenceWindow, CpuElapsed, NoCpuProgressWindow, SampledCpu);
}

/// <summary>Effective thresholds and measured values behind a hang-watchdog kill, for reporting.</summary>
internal sealed record StallDiagnostics(
    StallDetector Detector,
    TimeSpan? Silence,
    TimeSpan? SilenceWindow,
    TimeSpan? CpuElapsed,
    TimeSpan? NoCpuProgressWindow,
    TimeSpan? SampledCpu);

public sealed record ReviewExecutionEvidence(
    string Outcome,
    ReviewWorkspaceProofDto Workspace,
    IReadOnlyList<ReviewCommandEvidenceDto> Commands,
    IReadOnlyList<ReviewArtifactEvidenceDto> Artifacts,
    IReadOnlyList<ReviewVerdictDto> Verdicts)
{
    public string? Summary { get; init; }
    public ReviewTargetMergeConflictDto? TargetMergeConflict { get; init; }
}

internal sealed class TargetMergeConflictException(
    ReviewTargetMergeConflictDto conflict, ReviewWorkspaceProofDto workspace, string stepId) : Exception
{
    public ReviewTargetMergeConflictDto Conflict { get; } = conflict;
    public ReviewWorkspaceProofDto Workspace { get; } = workspace;

    /// <summary>The step whose measurement on the integration tip found the conflict.</summary>
    public string StepId { get; } = stepId;

    /// <summary>
    /// AGT-5044: the conflict discards every measurement, so the summary names
    /// the step that stopped the review.
    /// </summary>
    public string Summary()
        => $"{Conflict.Summary()} Step '{StepId}' stopped the review while measuring the merge with the integration tip; the report keeps no step results.";
}

internal sealed record ReviewExecutionCheckpoint(
    IReadOnlyList<string> CompletedStepIds,
    double CompletedCommandSeconds,
    DateTime UpdatedAtUtc,
    IReadOnlyList<ReviewCommandEvidenceDto>? Commands = null,
    IReadOnlyList<ReviewArtifactEvidenceDto>? Artifacts = null,
    IReadOnlyList<ReviewVerdictDto>? Verdicts = null,
    IReadOnlyList<string>? ContainedDeliveryPaths = null,
    IReadOnlyList<string>? ReviewedTargetPaths = null,
    string? ReviewedTargetMergeBaseSha = null,
    IReadOnlyList<ReviewCommandDto>? ScopedCommands = null);

internal sealed record CommandExecution(
    ProcessResult Process,
    DateTime StartedAt,
    DateTime FinishedAt,
    string? Signal,
    RemoteAgentUsage? AgentUsage = null,
    StallDiagnostics? Stall = null)
{
    public string? CheckoutReadFailure { get; init; }
    public PostMergeEnvelopeFingerprint? Envelope { get; init; }
}

internal sealed record IsolatedBuildResult(ReviewCommandDto Build, CommandExecution Execution);

internal sealed record RemoteAgentUsage(
    string? Model,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheCreationTokens,
    bool? InputIncludesCached)
{
    public string? ObservedCliType { get; init; }
    public string? PinnedModel { get; init; }
    public bool ModelMismatch { get; init; }
    public string? ModelSource { get; init; }
    public IReadOnlyList<ReviewModelUsageDto>? ModelUsage { get; init; }

    /// <summary>The usage of two calls that produced one command result.</summary>
    public static RemoteAgentUsage? Sum(RemoteAgentUsage? first, RemoteAgentUsage? second)
        => first is null || second is null ? first ?? second : second with
        {
            Model = first.Model == second.Model ? second.Model : null,
            InputTokens = first.InputTokens + second.InputTokens,
            OutputTokens = first.OutputTokens + second.OutputTokens,
            CacheReadTokens = first.CacheReadTokens + second.CacheReadTokens,
            CacheCreationTokens = first.CacheCreationTokens + second.CacheCreationTokens,
            InputIncludesCached = first.InputIncludesCached == second.InputIncludesCached ? second.InputIncludesCached : null,
            ModelMismatch = first.ModelMismatch || second.ModelMismatch,
            ModelSource = first.ModelSource == second.ModelSource ? second.ModelSource : "per-model",
            ModelUsage = first.ModelUsage is null && second.ModelUsage is null ? null
                : [.. first.ModelUsage ?? [], .. second.ModelUsage ?? []],
        };
}

internal sealed record BaselineComparison(
    string BaselineSha,
    IReadOnlyList<string> BaselineFailures,
    IReadOnlyList<string> NewFailures,
    IReadOnlyList<string> PreExistingFailures,
    IReadOnlyList<string> FlakyQuarantinedFailures,
    bool CacheHit,
    int BaselineExitCode,
    string? ReusedFromAttemptId = null,
    TimeSpan? ReusedAge = null)
{
    public IReadOnlyList<string> InitialFailures { get; init; } = [];
    public DeliveryFailureDiagnosisResult? Diagnosis { get; init; }
    public IReadOnlyList<ReviewAssertionEvidenceDto> AssertionEvidence { get; init; } = [];
    public bool BaselineHostAborted { get; init; }
    /// <summary>
    /// How the baseline side of this comparison was produced, worded once for
    /// the verdict summary, the Markdown grade, and the card projection.
    /// </summary>
    public string Provenance
        => CacheHit && !string.IsNullOrWhiteSpace(ReusedFromAttemptId)
            ? ReviewBaselineReuse.Citation(
                ReusedFromAttemptId,
                (long)Math.Max(0, (ReusedAge ?? TimeSpan.Zero).TotalSeconds))
            : ReviewBaselineReuse.ExecutedInThisAttempt;

    public static BaselineComparison Create(
        string baselineSha,
        IReadOnlyList<string> baselineFailures,
        IReadOnlyList<string> subjectFailures,
        bool cacheHit,
        int baselineExitCode,
        string? reusedFromAttemptId = null,
        TimeSpan? reusedAge = null)
    {
        var baseline = baselineFailures.ToHashSet(StringComparer.Ordinal);
        return new BaselineComparison(
            baselineSha,
            baselineFailures,
            subjectFailures.Where(failure => !baseline.Contains(failure))
                .Order(StringComparer.Ordinal)
                .ToArray(),
            subjectFailures.Where(baseline.Contains)
                .Order(StringComparer.Ordinal)
                .ToArray(),
            [],
            cacheHit,
            baselineExitCode,
            reusedFromAttemptId,
            reusedAge)
        {
            InitialFailures = subjectFailures,
        };
    }

    public BaselineComparison Reclassify(
        IReadOnlyList<string> subjectFailures,
        ReviewFlakyTestIndex reviewFlakyTests,
        bool repeatPassed)
    {
        var retried = Create(
            BaselineSha,
            BaselineFailures,
            subjectFailures,
            CacheHit,
            BaselineExitCode,
            ReusedFromAttemptId,
            ReusedAge);
        var retriedFailures = subjectFailures.ToHashSet(StringComparer.Ordinal);
        var baseline = BaselineFailures.ToHashSet(StringComparer.Ordinal);
        return retried with
        {
            InitialFailures = InitialFailures,
            BaselineHostAborted = BaselineHostAborted,
            PreExistingFailures = InitialFailures.Concat(subjectFailures)
                .Where(baseline.Contains)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray(),
            FlakyQuarantinedFailures = (repeatPassed ? NewFailures : [])
                .Where(failure => !retriedFailures.Contains(failure) && reviewFlakyTests.Contains(failure))
                .Order(StringComparer.Ordinal)
                .ToArray(),
        };
    }
}

public sealed class ReviewInfrastructureException : Exception
{
    public ReviewInfrastructureException(
        string classification,
        string message,
        Exception? inner = null,
        ReviewExecutionEvidence? evidence = null)
        : base(message, inner)
    {
        Classification = classification;
        Evidence = evidence;
    }

    public string Classification { get; }
    public ReviewExecutionEvidence? Evidence { get; }
}
