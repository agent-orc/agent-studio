using System.Diagnostics;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.QualityStudio;
using AgentStudio.Projects;

namespace AgentStudio.Deploy;

/// <summary><c>Invalid</c> is a request the input decides (400); <c>Conflict</c> one the stored state decides (409).</summary>
public enum DeployOutcomeKind { Ok, NotFound, Conflict, Forbidden, Invalid }

/// <param name="Reason">A machine-readable refusal reason, such as <see cref="DeployRefusalReasons.Superseded"/>.</param>
public sealed record DeployOutcome<T>(DeployOutcomeKind Kind, T? Value, string? Error, string? Reason = null)
{
    public static DeployOutcome<T> Ok(T value) => new(DeployOutcomeKind.Ok, value, null);
    public static DeployOutcome<T> NotFound(string error) => new(DeployOutcomeKind.NotFound, default, error);
    public static DeployOutcome<T> Conflict(string error, string? reason = null)
        => new(DeployOutcomeKind.Conflict, default, error, reason);
    public static DeployOutcome<T> Forbidden(string error) => new(DeployOutcomeKind.Forbidden, default, error);
    public static DeployOutcome<T> Invalid(string error) => new(DeployOutcomeKind.Invalid, default, error);
}

/// <summary>
/// BD-1 releases, standard lifecycle and deploy runs on top of the AGT-3176
/// environment declarations and host deploy queue. Every mutation reads the
/// facts, asks <see cref="StandardLifecyclePolicy"/>, then writes log and
/// audit before the run list, so an interrupted write repeats an entry rather
/// than hiding a state change.
/// </summary>
public sealed partial class DeployService
{
    private const int FirstReleaseCommitWindow = 200;
    private const int ReleaseCommitWindow = 5000;
    private const int AuditLimit = 500;
    private readonly object _gate = new();
    private readonly IncidentActions? _incidentActions;
    private readonly object _qualityGate = new();
    private readonly Dictionary<string, (string Signature, DateTimeOffset Expires, string ArtifactStamp,
        IReadOnlyList<string> CardFolders, IReadOnlyList<Release> Value)> _qualityCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime Window, int Count)> _hostLogRates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _hostLogRunIds = new(StringComparer.Ordinal);
    private readonly ProjectEnvironmentService _environments;
    private readonly DeployStore _store;
    private readonly GitService _git;
    private readonly TaskScannerService _scanner;
    private readonly TimeProvider _clock;
    private readonly IDeployResponsibleMembers? _responsibleMembers;
    private readonly DeployRecordStore? _deployRecords;
    private readonly DeployClassEvidence? _classEvidence;
    private readonly ILogger<DeployService> _logger;
    private readonly TaskMutationService? _mutations;
    private readonly ReleaseCardAttributionSource _attribution;
    private readonly PostMergeRunStore? _postMerge;
    private readonly TestQuarantineStore? _postMergeQuarantines;
    private readonly ProjectRegistry? _registry;
    private readonly InstanceDeployService? _instance;
    private readonly AgentStudio.Projects.ProjectSettingsService? _projectSettings;
    private readonly QualityReleaseRangeVerdictClient? _rangeVerdicts;
    private readonly Func<IReadOnlyList<TaskInfo>> _qualityTaskScan;
    private readonly DeliveryVerificationIndex _deliveryVerifications;
    private readonly Action<TimeSpan>? _deliveryLockHoldObserved;
    private readonly Action? _deliveryVerificationCaptured;
    private readonly AgentStudio.Projects.HealthCheckStore? _health;

    /// <summary>
    /// Ancestry answers between release commits. Commits are immutable, so a
    /// definite answer never changes; card badge polls then ask git only about
    /// a release pair they have not seen.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Repo, string Ancestor, string Descendant), bool>
        _ancestry = new();

    /// <summary>Failed Production runs whose failure card exists or was attempted in this process.</summary>
    private readonly HashSet<string> _failureCardsHandled = new(StringComparer.Ordinal);
    private readonly AgentStudio.Benchmarks.BenchRunStore? _benchRuns;
    private readonly MissingQuickChanges? _missingQuickChanges;
    private readonly Dictionary<string, (string Signature, DeliveryLaneResponse Value)> _deliveryLaneCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Signature, DeliveryColumnsResponse Value)> _deliveryColumnCache =
        new(StringComparer.OrdinalIgnoreCase);

    public DeployService(ProjectEnvironmentService environments, DeployStore store, GitService git,
        TaskScannerService scanner, TimeProvider clock, ILogger<DeployService> logger,
        TaskMutationService? mutations, ReleaseCardAttributionSource? attribution = null,
        PostMergeRunStore? postMerge = null, ProjectRegistry? registry = null,
        InstanceDeployService? instance = null,
        AgentStudio.Projects.ProjectSettingsService? projectSettings = null,
        QualityReleaseRangeVerdictClient? rangeVerdicts = null,
        Func<IReadOnlyList<TaskInfo>>? qualityTaskScan = null,
        Func<string, IntegrationVerificationRecord?>? deliveryVerificationRead = null,
        Action<TimeSpan>? deliveryLockHoldObserved = null,
        Action? deliveryVerificationCaptured = null,
        AgentStudio.Projects.HealthCheckStore? health = null,
        IncidentActions? incidentActions = null, TestQuarantineStore? postMergeQuarantines = null,
        IDeployResponsibleMembers? responsibleMembers = null, DeployClassEvidence? classEvidence = null, DeployRecordStore? deployRecords = null,
        AgentStudio.Benchmarks.BenchRunStore? benchRuns = null, MissingQuickChanges? missingQuickChanges = null)
    {
        _missingQuickChanges = missingQuickChanges;
        _benchRuns = benchRuns;
        _responsibleMembers = responsibleMembers;
        _deployRecords = deployRecords;
        _classEvidence = classEvidence;
        _environments = environments;
        _store = store;
        _git = git;
        _scanner = scanner;
        _clock = clock;
        _logger = logger;
        _mutations = mutations;
        _attribution = attribution ?? new ReleaseCardAttributionSource(scanner);
        _postMerge = postMerge;
        _postMergeQuarantines = postMergeQuarantines ?? (postMerge is null ? null
            : new TestQuarantineStore(Path.Combine(postMerge.Root, "..", "test-quarantines")));
        _registry = registry;
        _instance = instance;
        _projectSettings = projectSettings;
        _rangeVerdicts = rangeVerdicts;
        _qualityTaskScan = qualityTaskScan ?? _scanner.ScanAllJobsWithArchive;
        _deliveryVerifications = new DeliveryVerificationIndex(clock,
            deliveryVerificationRead ?? IntegrationVerificationStore.Read);
        _deliveryLockHoldObserved = deliveryLockHoldObserved;
        _deliveryVerificationCaptured = deliveryVerificationCaptured;
        _health = health;
        _incidentActions = incidentActions;
    }

    /// <summary>
    /// The lifecycle environments in lifecycle order (AGT-3276 D6); <c>Order</c>
    /// is the position. A kind beyond stage and production, such as a Dev
    /// environment, joins as <see cref="EnvironmentKinds.Other"/> only when its
    /// declaration sets an explicit order, so an existing direct-deploy target
    /// never starts receiving releases.
    /// </summary>
    public static IReadOnlyList<DeployEnvironment> MapEnvironments(string project,
        IEnumerable<EnvironmentDeclaration> declarations)
        => declarations.Where(item => item.Kind is "stage" or "production"
                || item.Kind != "preview" && item.Order is not null)
            .OrderBy(item => item.LifecycleOrder()).ThenBy(item => item.Id, StringComparer.Ordinal)
            .Select((item, index) => new DeployEnvironment(item.Id, project, item.Name, index, item.Kind switch
            {
                "stage" => EnvironmentKinds.Staging,
                "production" => EnvironmentKinds.Production,
                _ => EnvironmentKinds.Other,
            })
            { Protected = item.Protected, Automatic = item.Automatic, Requires = item.Requires })
            .ToArray();

    internal bool? BenchmarkHasLifecycle(string project, IReadOnlyList<EnvironmentDeclaration> declarations)
        => _benchRuns?.FindByProject(project) is { Phases.Count: > 0 } benchmark
            ? AgentStudio.Benchmarks.BenchPhasePolicy.Lifecycle(benchmark, declarations) is not null : null;

    public IReadOnlyList<DeployEnvironment>? Environments(string project)
    {
        if (_environments.Declarations(project) is not { } declarations) return null;
        var mapped = MapEnvironments(project, declarations);
        var instance = _instance?.Overlay(project)?.Environment;
        return mapped.Concat(instance is null ? [] : [instance with { Order = mapped.Count }])
            .Concat(PreviewEnvironments(project)).ToArray();
    }

    private IReadOnlyList<DeployEnvironment> PreviewEnvironments(string project)
        => _scanner.ScanAllJobs().Where(task => string.Equals(task.ProjectName, project, StringComparison.OrdinalIgnoreCase)
                && task.Preview is { Status: not "removing" })
            .Select(task => new DeployEnvironment("preview-" + CardPreviewPolicy.Slug(task.Key ?? task.TaskKey),
                project, $"Preview · {task.Key ?? task.TaskKey}", -1, EnvironmentKinds.Preview))
            .ToArray();

    public IReadOnlyList<ProjectTenantDefinition>? Tenants(string project)
    {
        lock (_gate)
        {
            if (_environments.Declarations(project) is null) return null;
            var repo = _git.ResolveRepoRootForProject(project);
            var path = repo is null ? null : Path.Combine(repo, ProjectPreparationPaths.Definition);
            if (path is not null && File.Exists(path)
                && ProjectDefinitionReader.Parse(File.ReadAllText(path)) is { IsValid: true } definition
                && definition.Definition?.Deployment is { } deployment)
                return deployment.Tenants;
            return SyncLocked(project)?.Records.Values.OrderByDescending(item => item.Release.CreatedAtUtc)
                .FirstOrDefault()?.Tenants ?? [];
        }
    }

    /// <summary>
    /// The integration branch built green: record the immutable release for
    /// the gate artifact, with the environment declarations as committed at
    /// that commit, then start the automatic Staging phase from that snapshot.
    /// Releases never move back in history: a commit that is a strict ancestor
    /// of the newest release's commit is refused, and an existing release
    /// starts Staging again only while it is the newest, so creation order is
    /// commit order for every release the lifecycle compares. Git reads and
    /// the archive-inclusive card scan run before the global lock; the
    /// ancestry check repeats under the lock only when another release was
    /// created meanwhile.
    /// </summary>
    public DeployOutcome<Release> CreateRelease(string project, string artifact, string commit, string actor,
        string? versionTag = null, string? branch = null, string? requestedChannel = null, bool mayOverride = false,
        ReleaseSuiteVerdict? preDeliveryVerdict = null)
    {
        const string invalid = "Artifact, commit, or stage and production declarations are invalid.";
        if (preDeliveryVerdict is { } verdict && (verdict.Status != "green"
            || !string.Equals(verdict.CommitSha, commit, StringComparison.OrdinalIgnoreCase)))
            return DeployOutcome<Release>.Conflict("A green check for this commit is required.");
        var projectRecord = _registry?.FindByIdOrDisplayName(project) ?? _registry?.FindByShortCode(project);
        if (_postMerge is not null && projectRecord is not null)
        {
            var develop = _postMerge.Read(projectRecord.Id);
            var lastTerminal = develop.Runs.LastOrDefault(run => run.Status is "red" or "green");
            var held = _postMergeQuarantines?.Read(projectRecord.Id).Entries.Any(entry => entry.Kind == "held"
                && AgentStudio.Runner.MonolithTransitionAdapter.QuarantineActive(entry, _clock.GetUtcNow())) == true;
            // AGT-4760: a red receipt the owner lifted as an environment fault no longer stops develop.
            var lineStop = develop.LineStop ?? (lastTerminal?.TestVerdicts is null && lastTerminal?.Status == "red"
                && develop.StopLifts.All(lift => lift.RunId != lastTerminal.Id)
                ? "Legacy red develop receipt" : null);
            if (!AgentStudio.Runner.MonolithTransitionAdapter.MayReleaseQuarantines(lineStop, held))
                return DeployOutcome<Release>.Conflict(
                    held ? "A held test quarantine blocks release creation." : "Develop is stopped. A green post-merge verdict is required before creating a release candidate.",
                    held ? "test-quarantine-held" : "develop-red");
        }
        try
        {
            if (_environments.Declarations(project) is null)
                return DeployOutcome<Release>.NotFound($"Unknown project '{project}'.");
        }
        catch (JsonException ex)
        {
            return DeployOutcome<Release>.Invalid($"The current environment declaration diverges from project.yml: {ex.Message}");
        }
        if (!_environments.CanQueueRelease(project, artifact, commit)) return DeployOutcome<Release>.Invalid(invalid);
        IReadOnlyList<EnvironmentDeclaration>? declarations;
        try
        {
            declarations = _environments.DeclarationsAtCommit(project, commit);
        }
        catch (JsonException ex)
        {
            return DeployOutcome<Release>.Invalid(
                $"The environment declarations at commit {ShortSha(commit)} are invalid: {ex.Message}");
        }
        if (declarations is null)
            return DeployOutcome<Release>.Conflict(
                $"The environment declarations at commit {ShortSha(commit)} could not be read completely.");
        var benchmark = _benchRuns?.FindByProject(projectRecord?.DisplayName ?? project);
        var benchmarkLifecycle = benchmark?.Phases is { Count: > 0 }
            ? AgentStudio.Benchmarks.BenchPhasePolicy.Lifecycle(benchmark, declarations) : null;
        if (benchmark?.Phases is { Count: > 0 } && (benchmarkLifecycle is null
            || benchmark.State != AgentStudio.Benchmarks.BenchRunStates.Running || benchmark.PendingLimit is not null))
            return DeployOutcome<Release>.Conflict("The benchmark phase needs its version and Stage deployment declarations.");
        var environments = MapEnvironments(project, declarations);
        var staging = environments.FirstOrDefault(item => item.Kind == EnvironmentKinds.Staging
            && StandardLifecyclePolicy.IsAutomatic(item));
        var production = environments.FirstOrDefault(item => item.Kind == EnvironmentKinds.Production);
        var directProduction = _classEvidence is not null && SettingsFor(project).DeployClass != DeployClasses.K2;
        if (benchmarkLifecycle is null && (production is null || !directProduction && staging is null
            || _classEvidence is null && !environments.Any(StandardLifecyclePolicy.RequiresApproval)))
            return DeployOutcome<Release>.Invalid(
                $"Staging and production declarations are required at commit {ShortSha(commit)}.");
        if (declarations.Any(item => (item.Kind is "stage" or "production"
                || benchmarkLifecycle?.Any(phase => phase.Phase == item.Id) == true)
                && !_environments.HasVerifiedArtifact(project, artifact, commit, item)))
            return DeployOutcome<Release>.Invalid("Artifact provenance does not match the release template.");
        var id = ReleaseSnapshot.Id(project, commit, [artifact]);
        var repo = _git.ResolveRepoRootForProject(project);
        var existing = _store.ReadReleaseRecords(project);
        var known = existing.Any(item => item.Release.Id == id);
        var newestSeen = NewestInLine(existing);
        if (OrderRejection(repo, newestSeen, id, commit, known) is { } orderRejection)
            return DeployOutcome<Release>.Conflict(orderRejection.Error, orderRejection.Reason);
        IReadOnlyList<IntegratedCardRecord> integrated;
        try
        {
            integrated = known || repo is null ? [] : _attribution.IntegratedCards(project);
        }
        catch (ReleaseAttributionUnavailableException exception)
        {
            _logger.LogWarning(exception, "Release card attribution unavailable for {Project}", project);
            return DeployOutcome<Release>.Conflict(exception.Message, DeployRefusalReasons.AttributionUnavailable);
        }
        var definitionRead = repo is null ? null : ReadDefinition(repo, commit);
        if (definitionRead is { IsValid: false })
            return DeployOutcome<Release>.Invalid($"The deployment definition at commit {ShortSha(commit)} is invalid: "
                + string.Join("; ", definitionRead.Issues.Select(issue => $"{issue.Path}: {issue.Message}")));
        var definition = definitionRead?.Definition?.Deployment;
        var knownRecord = existing.FirstOrDefault(item => item.Release.Id == id);
        var (channel, channelError) = knownRecord is null
            ? ReleaseChannelPolicy.Select(definition, versionTag, branch, requestedChannel, mayOverride)
            : (null, requestedChannel is not null && requestedChannel != knownRecord.Release.Channel
                ? $"Release already belongs to channel '{knownRecord.Release.Channel}'." : null);
        if (channelError is not null) return DeployOutcome<Release>.Invalid(channelError);
        var lifecycle = knownRecord is { Lifecycle.Count: > 0 } ? knownRecord.Lifecycle
            : benchmarkLifecycle is not null ? benchmarkLifecycle
            : channel is null or { Lifecycle: "standard" }
                ? StandardLifecyclePolicy.WithDeclaredPhases(ReleaseChannelPolicy.Lifecycle(definition, channel), environments)
                : ReleaseChannelPolicy.Lifecycle(definition, channel);
        var firstPhase = StandardLifecyclePolicy.IntegrationPhase(lifecycle, environments);
        if (benchmarkLifecycle is null && (directProduction ? StandardLifecyclePolicy.PhaseFor(lifecycle, production!) is null
            : firstPhase is null || firstPhase.Phase != staging!.Kind || !firstPhase.Automatic))
            return DeployOutcome<Release>.Invalid($"Channel '{channel?.Name ?? ReleaseSnapshot.DefaultChannel}' lifecycle has no required starting phase.");

        lock (_gate)
        {
            if (_classEvidence is not null && directProduction != (SettingsFor(project).DeployClass != DeployClasses.K2))
                return DeployOutcome<Release>.Conflict("Deploy class changed. Request the release again.");
            var current = _store.ReadReleaseRecords(project);
            var newest = NewestInLine(current);
            if (newest?.Id != newestSeen?.Id && OrderRejection(repo, newest, id, commit,
                    current.Any(item => item.Release.Id == id)) is { } raced)
                return DeployOutcome<Release>.Conflict(raced.Error, raced.Reason);
            // Under the lock, so that no quick change goes live between this look and the Staging job.
            if (!directProduction && benchmarkLifecycle is null
                && QuickChangesMissing(project, EnvironmentKinds.Staging, commit) is { } missing)
                return DeployOutcome<Release>.Conflict(missing, DeployRefusalReasons.QuickChangesMissing);
            var now = _clock.GetUtcNow().UtcDateTime;
            var (record, created) = FindOrCreateRelease(project, id, commit, [artifact], declarations, definition,
                channel?.Name ?? ReleaseSnapshot.DefaultChannel, lifecycle, repo, integrated, now, preDeliveryVerdict);
            var release = record.Release;
            if (!created && requestedChannel is not null && release.Channel != requestedChannel)
                return DeployOutcome<Release>.Conflict($"Release already belongs to channel '{release.Channel}'.");
            var audit = new List<DeployAuditEntry>();
            if (created)
                audit.Add(new(now, actor, "release-created", release.Id, null, null,
                    $"Release {release.Version} for commit {ShortSha(commit)} with {release.CardKeys.Count} card(s)."));
            if (directProduction || benchmarkLifecycle is not null)
            {
                Persist(project, _store.ReadDeployments(project), [], audit);
                SyncLocked(project);
                return DeployOutcome<Release>.Ok(release);
            }
            var responsible = Responsible(project, new DeployActor(actor, false));
            var deployClass = SettingsFor(project).DeployClass;
            var (stageVariables, stageSecrets) = ResolveVariables(record, staging!.Kind, null);
            var job = _environments.QueueReleaseJob(project, artifact, commit, record.Environments, release.Id,
                stageVariables, stageSecrets, deployClass, responsible);
            if (job is null)
            {
                Persist(project, _store.ReadDeployments(project), [], audit);
                return DeployOutcome<Release>.Invalid(invalid);
            }
            var runs = _store.ReadDeployments(project).ToList();
            var run = NewRun(release, staging!, record.Environments, DeploymentStates.Queued, DeploymentTriggers.Deploy,
                actor, null, job, now, record.Lifecycle);
            run = run with
            {
                DeployClass = deployClass, AutomaticApproval = true,
                ResponsibleMemberId = responsible?.Id, ResponsibleMemberName = responsible?.Name,
            };
            runs.Add(run);
            var log = new List<DeploymentLogEntry>
            {
                new(run.Id, run.DeployStep, now,
                    $"Release {release.Version} queued for {staging.Name} by {actor} (automatic after integration)."),
            };
            if (HostChange(record, staging.Id, job) is { } moved) log.Add(new(run.Id, run.DeployStep, now, moved));
            audit.Add(new(now, actor, "deployment-queued", release.Id, run.Id, staging.Id,
                $"Release {release.Version} queued for {staging.Name}."));
            Persist(project, runs, log, audit);
            SyncLocked(project);
            return DeployOutcome<Release>.Ok(release);
        }
    }

    /// <summary>The release a new normal release has to follow. A quick release (AGT-5567) counts as its base commit.</summary>
    private static Release? NewestInLine(IReadOnlyList<ReleaseRecord> records)
        => records.LastOrDefault(item => item.Release.Quick is null)?.Release;

    /// <summary>
    /// Why a release of <paramref name="commit"/> may not start Staging after
    /// <paramref name="newest"/>, or null. A rebuild of the newest commit and
    /// a commit unrelated in history stay allowed. The check fails closed: when
    /// git cannot answer the ancestry, the release is refused. The two
    /// "newest release" refusals carry <see cref="DeployRefusalReasons.Superseded"/>,
    /// which scripts/release/promote-develop-to-main.sh logs and continues on.
    /// </summary>
    private (string Error, string? Reason)? OrderRejection(string? repo, Release? newest, string id, string commit,
        bool known)
    {
        if (newest is null || newest.Id == id) return null;
        if (known)
            return ($"The release of commit {ShortSha(commit)} is older than the newest release {newest.Version}. "
                    + "Staging runs only the newest release; use rollback to move back.", DeployRefusalReasons.Superseded);
        if (newest.CommitSha == commit || repo is null) return null;
        return _git.TryIsAncestor(repo, commit, newest.CommitSha) switch
        {
            false => null,
            true => ($"Commit {ShortSha(commit)} is an ancestor of commit {ShortSha(newest.CommitSha)} of the newest "
                     + $"release {newest.Version}. A release never moves back in history; use rollback.",
                DeployRefusalReasons.Superseded),
            null => ($"Git could not compare commit {ShortSha(commit)} with commit {ShortSha(newest.CommitSha)} "
                     + $"of release {newest.Version}. Retry once the repository is readable.", null),
        };
    }

    public IReadOnlyList<Release>? Releases(string project)
    {
        IReadOnlyList<Release>? releases;
        lock (_gate)
        {
            releases = ReadLocked(project)?.Releases.OrderByDescending(item => item.CreatedAtUtc)
                .ThenByDescending(item => item.Id, StringComparer.Ordinal).ToArray();
        }
        return releases is null ? null : WithQuality(project, releases);
    }

    /// <summary>
    /// Releases newest first as recorded, without the quality projection, so a
    /// release page read starts no git (AGT-4788).
    /// </summary>
    public IReadOnlyList<Release>? ReleaseRecords(string project)
    {
        lock (_gate)
        {
            return ReadLocked(project)?.Releases.OrderByDescending(item => item.CreatedAtUtc)
                .ThenByDescending(item => item.Id, StringComparer.Ordinal).ToArray();
        }
    }

    /// <param name="artifact">
    /// Only releases that carry this artifact's digest (registry prefix ignored),
    /// so a host artifact maps to its release without reading the whole history.
    /// </param>
    /// <param name="notAfterUtc">Only releases created at or before this time, such as the host deploy time.</param>
    public DeployPage<Release>? ReleasePage(string project, int offset, int limit,
        string? artifact = null, DateTime? notAfterUtc = null)
    {
        IReadOnlyList<Release>? allReleases;
        DeployPage<Release>? page;
        lock (_gate)
        {
            var digest = artifact is null ? null : DigestOf(artifact);
            allReleases = ReadLocked(project)?.Releases;
            var releases = allReleases?
                .Where(item => digest is null || item.ArtifactDigests.Any(value => DigestOf(value) == digest))
                .Where(item => notAfterUtc is null || item.CreatedAtUtc <= notAfterUtc)
                .OrderByDescending(item => item.CreatedAtUtc)
                .ThenByDescending(item => item.Id, StringComparer.Ordinal).ToArray();
            if (releases is null || allReleases is null) return null;
            page = Page(releases, offset, limit);
        }
        return page with { Items = WithQuality(project, allReleases, page.Items) };
    }

    public DeployPage<Release>? ReleasePageContaining(string project, string releaseId, int limit)
    {
        Release[]? releases;
        DeployPage<Release>? page;
        lock (_gate)
        {
            releases = ReadLocked(project)?.Releases.OrderByDescending(item => item.CreatedAtUtc)
                .ThenByDescending(item => item.Id, StringComparer.Ordinal).ToArray();
            if (releases is null) return null;
            var index = Array.FindIndex(releases, item => item.Id == releaseId);
            if (index < 0) return null;
            var pageSize = Math.Clamp(limit, 1, 50);
            page = Page(releases, index / pageSize * pageSize, pageSize);
        }
        return page with { Items = WithQuality(project, releases, page.Items) };
    }

    private IReadOnlyList<Release> WithQuality(string project, IReadOnlyList<Release> releases,
        IReadOnlyList<Release>? visible = null)
    {
        if (visible is { Count: 0 }) return [];
        var config = _projectSettings?.Get(project);
        var repositoryId = config?.QualityStudioRepositoryId ?? config?.QualityStudio?.RepositoryId;
        visible ??= releases;
        var key = project + ":" + string.Join(',', visible.Select(item => item.Id));
        string Signature() => _scanner.SnapshotGeneration + ":" + repositoryId + ":"
            + string.Join(';', releases.Select(item => item.Id + ":" + item.CommitSha + ":"
                + string.Join(',', item.CardKeys)));
        var signature = Signature();
        lock (_qualityGate)
        {
            var now = _clock.GetUtcNow();
            if (_qualityCache.TryGetValue(key, out var cached)
                && cached.Signature == signature && cached.Expires > now
                && cached.ArtifactStamp == QualityArtifactStamp(cached.CardFolders))
                return cached.Value;
            var tasks = _qualityTaskScan()
                .Where(task => string.Equals(task.ProjectName, project, StringComparison.OrdinalIgnoreCase)).ToArray();
            var visibleKeys = visible.SelectMany(item => item.CardKeys).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var cardFolders = tasks.Where(task => visibleKeys.Contains(task.Key ?? task.TaskKey))
                .Select(task => task.FolderPath).Distinct(StringComparer.Ordinal).ToArray();
            var repo = _git.ResolveRepoRootForProject(project);
            var value = ReleaseQualityProjection.Project(releases, tasks, repositoryId,
                (previous, current) => repo is null ? null : _git.GetMergeBase(repo, previous, current), visible,
                head => repo is null ? null : _git.GetRootCommit(repo, head),
                (id, baseSha, headSha) => _rangeVerdicts?.Read(id, baseSha, headSha));
            if (_qualityCache.Count >= 16) _qualityCache.Remove(_qualityCache.Keys.First());
            _qualityCache[key] = (Signature(), now.AddSeconds(30), QualityArtifactStamp(cardFolders), cardFolders, value);
            return value;
        }
    }

    private static string QualityArtifactStamp(IReadOnlyList<string> folders)
    {
        var stamp = new System.Text.StringBuilder();
        foreach (var folder in folders)
        {
            var quality = Path.Combine(TaskPaths.ResultsDir(folder), "quality-studio");
            var index = new FileInfo(Path.Combine(quality, "latest-review-index.json"));
            var subject = new FileInfo(ReviewSubjectStore.PathFor(folder));
            stamp.Append(folder).Append(':').Append(Directory.GetLastWriteTimeUtc(quality).Ticks)
                .Append(':').Append(index.Exists ? index.LastWriteTimeUtc.Ticks : 0)
                .Append(':').Append(index.Exists ? index.Length : 0)
                .Append(':').Append(subject.Exists ? subject.LastWriteTimeUtc.Ticks : 0)
                .Append(':').Append(subject.Exists ? subject.Length : 0).Append(';');
        }
        return stamp.ToString();
    }

    internal static string DigestOf(string artifact)
    {
        var at = artifact.LastIndexOf('@');
        return at >= 0 ? artifact[(at + 1)..] : artifact;
    }

    public ReleaseDetailResponse? ReleaseDetail(string project, string releaseId)
    {
        lock (_gate)
        {
            var snapshot = ReadLocked(project);
            var release = snapshot?.Releases.FirstOrDefault(item => item.Id == releaseId);
            return release is null ? null : new(release, snapshot!.Deployments(project)
                .Where(item => item.ReleaseId == releaseId).ToArray());
        }
    }

    /// <summary>
    /// The deploy actions the lifecycle allows the actor, with the reason of
    /// each refusal. For one release: deploy it into each environment, or
    /// redeploy it where it is current. Without a release: per environment,
    /// deploy the next release and redeploy the current one. Reads only.
    /// </summary>
    public IReadOnlyList<DeployActionOption>? Actions(string project, string? releaseId, DeployActor actor)
    {
        lock (_gate)
        {
            var snapshot = ReadOnlySnapshot(project);
            if (snapshot is null) return null;
            Release? selected = null;
            if (releaseId is not null && !snapshot.ReleaseById.TryGetValue(releaseId, out selected)) return null;
            var deployments = snapshot.Deployments(project).Where(item => item.Tenant is null).ToArray();
            var statuses = EnvironmentStatusProjection.Project(snapshot.Environments, snapshot.Releases, deployments,
                new Dictionary<string, string>());
            var options = new List<DeployActionOption>();
            foreach (var status in statuses)
            {
                var environment = status.Environment;
                var current = status.CurrentRelease;
                if (selected is not null)
                {
                    options.Add(ActionFor(project, snapshot, selected, environment,
                        current?.Id == selected.Id ? DeployIntent.Redeploy : DeployIntent.Deploy, actor));
                    continue;
                }
                // The next release the card names, or else the newest newer one, so the card shows why it waits.
                var next = status.NewerRelease ?? snapshot.Releases
                    .Where(item => item.Quick is null && (current is null || EnvironmentStatusProjection.IsNewer(item, current)))
                    .OrderBy(item => item.CreatedAtUtc).ThenBy(item => item.Id, StringComparer.Ordinal).LastOrDefault();
                if (next is not null) options.Add(ActionFor(project, snapshot, next, environment, DeployIntent.Deploy, actor));
                if (current is not null)
                    options.Add(ActionFor(project, snapshot, current, environment, DeployIntent.Redeploy, actor));
            }
            return options;
        }
    }

    private DeployActionOption ActionFor(string project, Snapshot snapshot, Release release,
        DeployEnvironment environment, DeployIntent intent, DeployActor actor)
    {
        var action = intent == DeployIntent.Redeploy ? DeployActionKinds.Redeploy : DeployActionKinds.Deploy;
        if (QuickReleasePolicy.StartRefusal(release, environment.Kind, intent) is { } quickRefusal)
            return new(environment.Id, action, release.Id, release.Version, false, false, quickRefusal);
        if (!snapshot.Records.TryGetValue(release.Id, out var record)
            || record.Environments.All(item => item.Id != environment.Id))
            return new(environment.Id, action, release.Id, release.Version, false, false,
                MissingSnapshot(release, environment).Error);
        var admission = ProductionAdmission(project, snapshot, record, environment, null);
        if (admission is null && _classEvidence is not null && _classEvidence.Check(project, release) is null)
            return new(environment.Id, action, release.Id, release.Version, false, false,
                "A green check for this commit is required.");
        var decision = StandardLifecyclePolicy.Decide(Facts(project, snapshot, release, environment, intent,
            approve: admission is null && actor.IsApprover, actor, excludeRunId: null, tenant: null)
            with { ClassDecision = admission?.Decision });
        // An approver of another phase role can still ask for the approval.
        if (decision.Forbidden)
            decision = StandardLifecyclePolicy.Decide(Facts(project, snapshot, release, environment, intent,
                approve: false, actor, excludeRunId: null, tenant: null));
        if (decision.Outcome != LifecycleOutcome.Reject
            && QuickChangesMissing(project, environment.Kind, release.CommitSha, forRead: true) is { } missing)
            return new(environment.Id, action, release.Id, release.Version, false, false, missing);
        return new(environment.Id, action, release.Id, release.Version, decision.Outcome != LifecycleOutcome.Reject,
            decision.Outcome == LifecycleOutcome.AwaitApproval, decision.Reason);
    }

    /// <summary>
    /// F14: the secret names a deploy of the release carries into each lifecycle
    /// environment, the same names the host job lists in <c>SecretRefs</c>.
    /// Without a release id the newest release answers, because it is the one
    /// the next run deploys; an environment the release has no snapshot of
    /// answers from its current declaration. Null for an unknown project or release.
    /// </summary>
    public IReadOnlyList<EnvironmentSecretDemand>? SecretDemand(string project, string? releaseId)
    {
        lock (_gate)
        {
            var snapshot = SyncLocked(project);
            if (snapshot is null) return null;
            ReleaseRecord? record = null;
            if (releaseId is not null && !snapshot.Records.TryGetValue(releaseId, out record)) return null;
            if (releaseId is null && snapshot.Releases.LastOrDefault() is { } newest) record = snapshot.Records[newest.Id];
            var current = _environments.Declarations(project) ?? [];
            return snapshot.Environments.Select(environment => Demand(project, record, environment, current, null))
                .Where(item => item is not null).Select(item => item!).ToArray();
        }
    }

    /// <summary>The secret names the run's job carries, for the approval preflight (F14).</summary>
    public EnvironmentSecretDemand? SecretDemandForRun(string project, string deploymentId)
    {
        lock (_gate)
        {
            var snapshot = SyncLocked(project);
            var run = snapshot?.Runs.FirstOrDefault(item => item.Id == deploymentId);
            if (run is null || !snapshot!.Records.TryGetValue(run.ReleaseId, out var record)) return null;
            var environment = snapshot.Environments.FirstOrDefault(item => item.Id == run.EnvironmentId);
            return environment is null ? null
                : Demand(project, record, environment, _environments.Declarations(project) ?? [], run.Tenant,
                    run.ApprovalRequest is null ? null : run.DeployClass);
        }
    }

    /// <summary>The secret names a deploy of one release into one environment carries (F14).</summary>
    public EnvironmentSecretDemand? SecretDemandFor(string project, string releaseId, string environmentId,
        string? tenant = null)
    {
        lock (_gate)
        {
            var snapshot = SyncLocked(project);
            if (snapshot is null || !snapshot.Records.TryGetValue(releaseId, out var record)) return null;
            var environment = snapshot.Environments.FirstOrDefault(item => item.Id == environmentId);
            return environment is null ? null
                : Demand(project, record, environment, _environments.Declarations(project) ?? [], tenant);
        }
    }

    /// <summary>The secret names a redeploy or rollback of the environment would carry (F14).</summary>
    public EnvironmentSecretDemand? SecretDemandForEnvironment(string project, string environmentId, bool rollback,
        string? tenant = null)
    {
        lock (_gate)
        {
            var snapshot = SyncLocked(project);
            var environment = snapshot?.Environments.FirstOrDefault(item => item.Id == environmentId);
            if (environment is null) return null;
            var runs = snapshot!.Deployments(project).Where(item => item.EnvironmentId == environmentId
                && item.Tenant == tenant).ToArray();
            // The same target StartForEnvironment rolls back to (F13), not simply the previous release.
            var release = rollback
                ? ReleaseRuntimeHealthPolicy.Target(runs, snapshot.ReleaseById, snapshot.RuntimeHealth)?.Release
                : EnvironmentStatusProjection.CurrentRelease(runs, snapshot.ReleaseById);
            return release is null ? null : Demand(project, snapshot.Records[release.Id], environment,
                _environments.Declarations(project) ?? [], tenant);
        }
    }

    /// <summary>The waiting Production run an AGT-3176 promotion approval would approve, if any.</summary>
    public string? PendingPromotionRunId(string project, string artifact)
    {
        lock (_gate)
        {
            var snapshot = SyncLocked(project);
            var promotion = snapshot?.View.Promotions.LastOrDefault(item => item.Artifact == artifact && item.Status == "pending");
            if (promotion is null) return null;
            return snapshot!.Runs.LastOrDefault(item => item.EnvironmentId == promotion.ProductionId
                && item.State == DeploymentStates.AwaitingApproval && item.Trigger == DeploymentTriggers.Deploy
                && snapshot.Records.TryGetValue(item.ReleaseId, out var record)
                && record.Release.ArtifactDigests.Contains(artifact, StringComparer.Ordinal))?.Id;
        }
    }

    private EnvironmentSecretDemand? Demand(string project, ReleaseRecord? record, DeployEnvironment environment,
        IReadOnlyList<EnvironmentDeclaration> current, string? tenant, string? recordedClass = null)
    {
        var snapshotTarget = record?.Environments.FirstOrDefault(item => item.Id == environment.Id);
        var target = snapshotTarget ?? current.FirstOrDefault(item => item.Id == environment.Id);
        if (target is null) return null;
        IReadOnlyList<string> names;
        try { names = HostedDataBinding.DeclaredSecretNames(project, target.Id, target.SecretRefs, target.Data); }
        catch (JsonException) { names = target.SecretRefs; }
        if (snapshotTarget is not null)
        {
            // The same environment name QueueJob resolves the release variables for.
            var (_, secrets) = ResolveVariables(record!, target.Kind == "stage" ? EnvironmentKinds.Staging : target.Kind, tenant);
            names = names.Concat(secrets.Values).Distinct(StringComparer.Ordinal).ToArray();
        }
        var declared = current.FirstOrDefault(item => item.Id == environment.Id)?.SecretRefs ?? [];
        if (_classEvidence is not null && environment.Kind == EnvironmentKinds.Production)
            environment = environment with { Protected = (recordedClass ?? SettingsFor(project).DeployClass) != DeployClasses.K1 };
        return new(environment, target.Kind, snapshotTarget is null ? null : record!.Release.Id, names, declared);
    }

    public IReadOnlyList<Deployment>? Deployments(string project, string? environmentId, string? tenant = null)
    {
        lock (_gate)
        {
            return ReadLocked(project)?.Deployments(project)
                .Where(item => (environmentId is null || item.EnvironmentId == environmentId)
                    && (tenant is null || item.Tenant == tenant))
                .OrderByDescending(item => item.CreatedAtUtc).ThenByDescending(item => item.Id, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public DeployPage<Deployment>? DeploymentPage(string project, string? environmentId, string? state,
        DateTime? sinceUtc, int offset, int limit, string? tenant = null)
    {
        lock (_gate)
        {
            var snapshot = ReadLocked(project);
            if (snapshot is null) return null;
            var runs = snapshot.Deployments(project)
                .Where(item => environmentId is null || item.EnvironmentId == environmentId)
                .Where(item => tenant is null || item.Tenant == tenant)
                .Where(item => state is null || item.State == state)
                .Where(item => sinceUtc is null || item.CreatedAtUtc >= sinceUtc)
                .OrderByDescending(item => item.CreatedAtUtc).ThenByDescending(item => item.Id, StringComparer.Ordinal)
                .ToArray();
            return Page(runs, offset, limit);
        }
    }

    private static DeployPage<T> Page<T>(IReadOnlyList<T> items, int offset, int limit)
    {
        var safeOffset = Math.Max(0, offset);
        var safeLimit = Math.Clamp(limit, 1, 50);
        return new(items.Skip(safeOffset).Take(safeLimit).ToArray(), safeOffset, safeLimit, items.Count);
    }

    public Deployment? DeploymentById(string project, string deploymentId)
    {
        lock (_gate)
        {
            return ReadLocked(project)?.Deployments(project).FirstOrDefault(item => item.Id == deploymentId);
        }
    }

    internal bool IsCurrentReleaseCheckTarget(string project, string deploymentId, string hostname)
    {
        lock (_gate)
        {
            var run = _store.ReadDeployments(project).FirstOrDefault(item => item.Id == deploymentId);
            return run?.JobId is { } jobId && _environments.IsCurrentDeployedHostname(project, jobId, hostname);
        }
    }

    internal void RecordReleaseCheck(string project, string deploymentId, ReleaseCheckResult result)
    {
        lock (_gate)
        {
            var runs = _store.ReadDeployments(project).ToArray();
            var index = Array.FindIndex(runs, run => run.Id == deploymentId);
            if (index < 0 || !runs[index].DeployedHostnames.Contains(result.Hostname, StringComparer.Ordinal))
                throw new InvalidOperationException("The deployment receipt no longer exists.");
            var run = runs[index];
            runs[index] = run with { ReleaseChecks = run.ReleaseChecks
                .Where(check => check.Kind != result.Kind || check.Hostname != result.Hostname).Append(result).ToArray() };
            _store.SaveDeployments(project, runs);
        }
    }

    public DeploymentLogResponse? Log(string project, string deploymentId, string? step)
    {
        lock (_gate)
        {
            var snapshot = ReadLocked(project);
            if (snapshot is null || snapshot.Runs.All(item => item.Id != deploymentId)) return null;
            if (snapshot.Instance?.Steps.TryGetValue(deploymentId, out var instanceSteps) == true)
                return new DeploymentLogResponse(deploymentId, instanceSteps
                    .Where(item => step is null || item.Name == step)
                    .Select(item => new DeploymentLogLine(item.Name, item.FinishedAtUtc ?? item.StartedAtUtc ?? item.ReportedAtUtc,
                        item.Message is null ? item.State : item.State + ": " + item.Message)).ToArray());
            var run = snapshot.Runs.First(item => item.Id == deploymentId);
            return new DeploymentLogResponse(deploymentId, _store.ReadLog(project, deploymentId)
                .Select(item => item with { Step = DeploymentStepPlan.LogStepFor(run, item.Step) })
                .Where(item => step is null || item.Step == step).ToArray())
            { Tenant = run.Tenant };
        }
    }

    public bool AppendHostStepLog(string project, string jobId, DeployStepLogRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.LeaseToken) || string.IsNullOrWhiteSpace(request.Message)
            || request.Message.Length > 512 || request.Message.Any(char.IsControl)
            || string.IsNullOrWhiteSpace(request.Step) || request.Step.Length > 80) return false;
        lock (_gate)
        {
            var job = _environments.FindClaimedJob(project, jobId, request.LeaseToken);
            if (job is null || !job.SshSteps.Select((step, index) => $"deploy[{index}]:{step.Step}")
                    .Contains(request.Step, StringComparer.Ordinal)) return false;
            var now = _clock.GetUtcNow().UtcDateTime;
            if (_hostLogRates.Count > 1024)
                foreach (var expired in _hostLogRates.Where(item => item.Value.Window < now - TimeSpan.FromHours(1))
                             .Select(item => item.Key).ToArray())
                {
                    _hostLogRates.Remove(expired);
                    _hostLogRunIds.Remove(expired);
                }
            var key = project + "/" + jobId;
            if (_hostLogRates.TryGetValue(key, out var rate) && rate.Window > now - TimeSpan.FromMinutes(1))
            {
                if (rate.Count >= 30) return false;
                _hostLogRates[key] = (rate.Window, rate.Count + 1);
            }
            else _hostLogRates[key] = (now, 1);
            if (!_hostLogRunIds.TryGetValue(key, out var runId))
            {
                runId = _store.ReadDeployments(project).FirstOrDefault(item => item.JobId == jobId)?.Id ?? jobId;
                _hostLogRunIds[key] = runId;
            }
            _store.AppendLog(project, [new(runId, request.Step, now, request.Message)]);
            return true;
        }
    }

    public DeploySettingsResponse? DeploySettings(string project)
        => ResolveDeploySettingsProject(project) is { } name ? WithNote(name, _store.ReadSettings(name)) : null;

    public DeployOutcome<DeploySettingsResponse> SaveDeploySettings(string project, DeploySettingsRequest request,
        DeployActor actor)
    {
        if (actor is not { IsApprover: true, ApprovalRole: "Owner" })
            return DeployOutcome<DeploySettingsResponse>.Forbidden("Deploy settings require the Owner.");
        if (request.DeployClass is not null && !DeployClasses.IsValid(request.DeployClass))
            return DeployOutcome<DeploySettingsResponse>.Invalid("Deploy class must be K1, K2 or K3.");
        if (request.QuickChanges is not null && !QuickChangeModes.IsValid(request.QuickChanges))
            return DeployOutcome<DeploySettingsResponse>.Invalid(
                $"Quick changes must be {QuickChangeModes.Off}, {QuickChangeModes.Beta} or {QuickChangeModes.BetaAndMaster}.");
        if (request.BetaReleaseBy is not null && !BetaReleaseModes.IsValid(request.BetaReleaseBy))
            return DeployOutcome<DeploySettingsResponse>.Invalid(
                $"Beta release by must be {BetaReleaseModes.Owner} or {BetaReleaseModes.ReleaseManager}.");
        lock (_gate)
        {
            if (ResolveDeploySettingsProject(project) is not { } name)
                return DeployOutcome<DeploySettingsResponse>.NotFound($"Unknown project '{project}'.");
            if (request.QuickScope is not (null or QuickScopes.Interface or QuickScopes.InterfaceAndServer))
                return DeployOutcome<DeploySettingsResponse>.Invalid("Choose interface or interface-and-server.");
            if (request.QuickScope == QuickScopes.InterfaceAndServer && _instance?.IsSource(name) != true)
                return DeployOutcome<DeploySettingsResponse>.Invalid("Only the Studio installation can switch its own server.");
            if (request.BetaReleaseBy == BetaReleaseModes.ReleaseManager
                && (request.DeployClass ?? _store.ReadSettings(name).DeployClass) == DeployClasses.K3)
                return DeployOutcome<DeploySettingsResponse>.Invalid(BetaReleasePolicy.OwnerOnlyClass);
            var current = _store.ReadSettings(name);
            if (new QuickChangeLimits(request.QuickChangeGoal ?? current.QuickChangeGoal,
                    request.QuickChangeHoldLine ?? current.QuickChangeHoldLine).Refusal() is { } refusal)
                return DeployOutcome<DeploySettingsResponse>.Invalid(refusal);
            var saved = _store.SaveSettings(name, request, actor.Id, _clock.GetUtcNow().UtcDateTime);
            if (saved.HoldAutomatic) StopHeldBetaRelease(name);
            return DeployOutcome<DeploySettingsResponse>.Ok(WithNote(name, saved));
        }
    }

    private DeploySettingsResponse WithNote(string project, DeploySettingsResponse settings)
        => settings with
        {
            // No deploy job switches the Master of the running Studio; the program studio-quick does (AGT-5570).
            // Its note does not depend on the setting, so the Owner sees a missing program before switching quick changes on.
            IsStudio = _instance?.IsSource(project) == true,
            QuickChangesNote = _instance?.IsSource(project) != true
                ? QuickChangeModes.Note(settings.QuickChanges,
                    Declared(project, QuickMarkTargets.Beta), Declared(project, QuickMarkTargets.Master))
                : _instance.QuickProgramAsks ? null : QuickMasterPolicy.NoProgram,
        };

    private DeploySettingsResponse SettingsFor(string project)
        => _store.ReadSettings(ResolveDeploySettingsProject(project) ?? project);

    internal string? ResolveDeploySettingsProject(string project)
        => (_registry?.FindByIdOrDisplayName(project) ?? _registry?.FindByShortCode(project))?.DisplayName
            ?? _scanner.GetWatchPaths().FirstOrDefault(path =>
                string.Equals(path.Name, project, StringComparison.OrdinalIgnoreCase))?.Name;

    public IReadOnlyList<DeployAuditEntry>? Audit(string project)
    {
        lock (_gate)
        {
            return SyncLocked(project) is null ? null : _store.ReadAudit(project, AuditLimit);
        }
    }

    public IReadOnlyList<EnvironmentStatus>? Status(string project, string? tenant = null)
    {
        lock (_gate)
        {
            var snapshot = ReadLocked(project);
            return StatusOf(project, tenant, snapshot)?.Select(item => WithInstance(item, snapshot?.Instance)).ToArray();
        }
    }

    private IReadOnlyList<EnvironmentStatus>? StatusOf(string project, string? tenant, Snapshot? snapshot)
    {
        lock (_gate)
        {
            var previews = _scanner.ScanAllJobs().Where(task =>
                    string.Equals(task.ProjectName, project, StringComparison.OrdinalIgnoreCase)
                    && task.Preview is { Status: not ("removing" or "expired" or "removed") })
                .Select(task => new EnvironmentStatus(
                    new DeployEnvironment("preview-" + CardPreviewPolicy.Slug(task.Key ?? task.TaskKey), project,
                        $"Preview · {task.Key ?? task.TaskKey}", -1, EnvironmentKinds.Preview),
                    null, null, null, [], task.Preview!.Status == "ready" ? EnvironmentHealth.Healthy
                        : task.Preview.Status == "failed" ? EnvironmentHealth.Unhealthy : EnvironmentHealth.Unknown));
            if (snapshot is null)
            {
                var previewOnly = previews.ToArray();
                return previewOnly.Length == 0 ? null : previewOnly;
            }
            var hostHealth = tenant is null
                ? snapshot.View.Environments.ToDictionary(item => item.Declaration.Id, item => item.Health,
                    StringComparer.Ordinal)
                : snapshot.Deployments(project).Where(item => item.Tenant == tenant
                    && item.State is DeploymentStates.Succeeded or DeploymentStates.Failed)
                    .GroupBy(item => item.EnvironmentId, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.OrderBy(item => item.FinishedAtUtc)
                        .ThenBy(item => item.CreatedAtUtc)
                        .ThenBy(item => item.Id, StringComparer.Ordinal).Last().State switch
                        {
                            DeploymentStates.Succeeded => "healthy",
                            DeploymentStates.Failed => "failed",
                            _ => "unknown",
                        }, StringComparer.Ordinal);
            if (snapshot.Instance is { } instance) hostHealth[instance.Environment.Id] = instance.Health;
            var selected = tenant is null ? snapshot.Environments : snapshot.Environments
                .Where(environment => (Tenants(project) ?? []).Any(item =>
                    item.Name == tenant && item.Environments.Contains(environment.Kind, StringComparer.Ordinal))).ToArray();
            var releases = tenant is null ? snapshot.Releases : snapshot.Records.Values
                .Where(record => record.Tenants.Any(item => item.Name == tenant))
                .Select(record => record.Release).ToArray();
            var tenantRuns = snapshot.Deployments(project).Where(item => item.Tenant == tenant).ToArray();
            var confirmedHostReports = tenant is null
                ? snapshot.View.Environments.Select(view => (view.Declaration.Id,
                        Report: view.History.FirstOrDefault(row => row.Status is "healthy" or "rolled-back")))
                    .Where(item => item.Report is not null)
                    .ToDictionary(item => item.Id, item => item.Report!.At, StringComparer.Ordinal)
                : null;
            return EnvironmentStatusProjection.Project(selected, releases, tenantRuns, hostHealth,
                    confirmedHostReports)
                .Select(item => item with
                {
                    Tenant = tenant,
                    RollbackTarget = ReleaseRuntimeHealthPolicy.Target(
                        tenantRuns.Where(run => run.EnvironmentId == item.Environment.Id), snapshot.ReleaseById,
                        snapshot.RuntimeHealth),
                })
                .Concat(tenant is null ? previews : []).ToArray();
        }
    }

    public IReadOnlyList<CardDeploymentView>? Cards(string project)
    {
        var integratedCardKeys = CaptureDeliveryVerifications(project).Integrated.Keys;
        lock (_gate)
        {
            var snapshot = ReadLocked(project);
            if (snapshot is null) return null;
            var repo = _git.ResolveRepoRootForProject(project);
            var views = CardDeploymentProjection.Project(project, snapshot.Environments,
                snapshot.Releases, snapshot.Deployments(project), integratedCardKeys,
                (origin, target) => repo is not null && !IsInstanceRelease(origin) && !IsInstanceRelease(target)
                    && Contains(repo, origin.CommitSha, target.CommitSha));
            return snapshot.Instance is { } instance ? views.Select(view => WithInstance(view, instance, snapshot)).ToArray() : views;
        }
    }

    public IReadOnlyList<CardDeploymentView> CardMatrix()
    {
        var cards = new List<CardDeploymentView>();
        foreach (var project in _scanner.GetWatchPaths().Select(item => item.Name)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (_environments.Declarations(project) is not { Count: > 0 } && _instance?.IsSource(project) != true) continue;
                if (Cards(project) is { } projected) cards.AddRange(projected);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Deploy card matrix skipped project {Project}: invalid deployment state", project);
            }
        }
        return cards;
    }

    public ReleaseNotesResponse? Notes(string project, string releaseId)
    {
        lock (_gate)
        {
            var snapshot = ReadLocked(project);
            var record = snapshot?.Records.GetValueOrDefault(releaseId);
            var release = record?.Release;
            if (release is null) return null;
            var tasks = _scanner.ScanAllJobsWithArchive()
                .Where(item => string.Equals(item.ProjectName, project, StringComparison.OrdinalIgnoreCase))
                .Where(item => !string.IsNullOrWhiteSpace(item.Key))
                .GroupBy(item => item.Key!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            var currentTitles = tasks.ToDictionary(item => item.Key, item => item.Value.Title,
                StringComparer.OrdinalIgnoreCase);
            // Chores are internal or technical work: marked so product notes can leave them out.
            var maintenance = tasks.Where(item => item.Value.TaskType == TaskTypes.Chore)
                .Select(item => item.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var cards = record!.CardTitles is { } captured
                ? captured.Concat(currentTitles.Where(item => !captured.ContainsKey(item.Key)))
                    .ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase)
                : currentTitles;
            var production = snapshot!.Environments.Where(item => item.Kind == EnvironmentKinds.Production)
                .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            var preview = !snapshot.Deployments(project).Any(item => item.ReleaseId == releaseId
                && production.Contains(item.EnvironmentId) && item.State == DeploymentStates.Succeeded);
            return ReleaseNotesProjection.Project(release, cards, preview,
                _store.ReadReleaseNoteEdits(project, releaseId), maintenance);
        }
    }

    /// <summary>Rewrites one card's note of a release in product language; empty text restores the card title.</summary>
    public DeployOutcome<ReleaseNotesResponse> EditNote(string project, string releaseId, string cardKey,
        ReleaseNoteEditRequest request, DeployActor actor)
    {
        if (request.Text?.Trim() is { Length: > ReleaseNotesProjection.MaxNoteLength })
            return DeployOutcome<ReleaseNotesResponse>.Invalid(
                $"A release note has at most {ReleaseNotesProjection.MaxNoteLength} characters.");
        lock (_gate)
        {
            var release = SyncLocked(project)?.Records.GetValueOrDefault(releaseId)?.Release;
            if (release is null) return DeployOutcome<ReleaseNotesResponse>.NotFound($"Unknown release '{releaseId}'.");
            var key = release.CardKeys.FirstOrDefault(item => string.Equals(item, cardKey, StringComparison.OrdinalIgnoreCase));
            if (key is null)
                return DeployOutcome<ReleaseNotesResponse>.NotFound($"Release {release.Version} does not contain {cardKey}.");
            _store.SaveReleaseNoteEdit(project, releaseId, key, request.Text);
            _store.AppendAudit(project, [new(_clock.GetUtcNow().UtcDateTime, actor.Id, "release-note-edited", releaseId,
                null, null, string.IsNullOrWhiteSpace(request.Text)
                    ? $"Release {release.Version}: the note of {key} uses the card title again."
                    : $"Release {release.Version}: the note of {key} was edited.")]);
        }
        return DeployOutcome<ReleaseNotesResponse>.Ok(Notes(project, releaseId)!);
    }

    /// <summary>Read-only release placement; the cache changes with releases, deploy runs and integration evidence.</summary>
    public DeliveryLaneResponse? DeliveryLanes(string project)
    {
        while (true)
        {
            var verification = CaptureDeliveryVerifications(project);
            lock (_gate)
            {
                if (!_deliveryVerifications.IsCurrent(project, verification)) continue;
                var snapshot = ReadLocked(project);
                if (snapshot is null) return null;
                var runs = snapshot.Deployments(project);
                var (signature, integrated) = DeliveryInputs(snapshot, runs, verification);
                if (_deliveryLaneCache.TryGetValue(project, out var cached) && cached.Signature == signature)
                    return WithInstance(cached.Value, snapshot, integrated());
                var value = DeliveryLaneProjection.Project(project, snapshot.Environments, snapshot.Releases, runs, integrated());
                _deliveryLaneCache[project] = (signature, value);
                return WithInstance(value, snapshot, integrated());
            }
        }
    }

    /// <summary>
    /// The Delivery section read model (AGT-3276 D5, D6): the integrated
    /// column and one column per declared environment in lifecycle order.
    /// Cached like <see cref="DeliveryLanes"/>, plus host health and depth.
    /// </summary>
    public DeliveryColumnsResponse? DeliveryColumns(string project,
        int releaseDepth = DeliveryColumnProjection.DefaultReleaseDepth)
    {
        while (true)
        {
            var verification = CaptureDeliveryVerifications(project);
            lock (_gate)
            {
                var started = _deliveryLockHoldObserved is null ? 0L : Stopwatch.GetTimestamp();
                try
                {
                    if (!_deliveryVerifications.IsCurrent(project, verification)) continue;
                    var snapshot = WithInstance(project, ReadOnlySnapshot(project));
                    if (snapshot is null) return null;
                    var runs = snapshot.Deployments(project).Where(item => item.Tenant is null).ToArray();
                    var health = snapshot.View.Environments.ToDictionary(item => item.Declaration.Id, item => item.Health,
                        StringComparer.Ordinal);
                    if (snapshot.Instance is { } instance) health[instance.Environment.Id] = instance.Health;
                    var (inputs, integrated) = DeliveryInputs(snapshot, runs, verification);
                    var signature = inputs + "|" + releaseDepth + "|" + string.Join('|', health.Select(item => item.Key + ':' + item.Value));
                    if (_deliveryColumnCache.TryGetValue(project, out var cached) && cached.Signature == signature)
                        return WithInstance(cached.Value, snapshot.Instance);
                    var value = DeliveryColumnProjection.Project(project, snapshot.Environments, snapshot.Releases, runs, health,
                        snapshot.Records.ToDictionary(item => item.Key, item => item.Value.Lifecycle, StringComparer.Ordinal),
                        integrated().Keys, releaseDepth);
                    _deliveryColumnCache[project] = (signature, value);
                    return WithInstance(value, snapshot.Instance);
                }
                finally
                {
                    if (_deliveryLockHoldObserved is not null)
                        _deliveryLockHoldObserved(Stopwatch.GetElapsedTime(started));
                }
            }
        }
    }

    /// <summary>
    /// Archive-inclusive cards and their verification are captured before the
    /// deploy lock. Store writes publish a generation; external edits are
    /// reconciled on a bounded interval by the project-local index.
    /// </summary>
    private DeliveryVerificationIndex.Snapshot CaptureDeliveryVerifications(string project)
    {
        var tasks = _scanner.ScanAllJobsWithArchive()
            .Where(task => string.Equals(task.ProjectName, project, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var snapshot = _deliveryVerifications.Capture(project, tasks);
        _deliveryVerificationCaptured?.Invoke();
        return snapshot;
    }

    private static (string Signature, Func<Dictionary<string, string>> Integrated) DeliveryInputs(
        Snapshot snapshot, IReadOnlyList<Deployment> runs, DeliveryVerificationIndex.Snapshot verification)
    {
        var signature = string.Join('|', snapshot.Environments.Select(item =>
                item.Id + ':' + item.Name + ':' + item.Order))
            + "|" + string.Join('|', snapshot.Releases.Select(item => item.Id + ':' + item.CardKeys.Count))
            + "|" + string.Join('|', runs.Select(item => item.Id + ':' + item.State + ':' + item.FinishedAtUtc?.Ticks))
            + "|" + verification.Signature;
        return (signature, () => verification.Integrated);
    }

    public DeployMatrixResponse Matrix()
    {
        var rows = new List<DeployMatrixRow>();
        foreach (var watch in _scanner.GetWatchPaths().DistinctBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
        {
            var project = watch.Name;
            var registered = _registry?.FindByStorageLocation(watch.Path) ?? _registry?.FindByIdOrDisplayName(project);
            var source = _instance?.IsSource(project) == true;
            DeployMatrixRow row;
            IReadOnlyList<EnvironmentDeclaration> declarations = [];
            try
            {
                declarations = _environments.Declarations(project) ?? [];
                // Reading status reconciles the queue. Plain URL targets need no queue.
                var statuses = declarations.Count > 0 || source
                    ? Status(project) ?? [] : [];
                bool Visible(EnvironmentStatus status) => status.Instance is null
                    ? status.Environment.Kind != EnvironmentKinds.Preview
                    : !declarations.Any(item => item.Name.Equals(status.Environment.Name, StringComparison.OrdinalIgnoreCase));
                var visible = statuses.Where(Visible).ToList();
                foreach (var item in declarations.Where(item => visible.All(status => status.Environment.Id != item.Id)))
                    visible.Add(new(new(item.Id, project, item.Name, item.Order ?? 0, EnvironmentKinds.Other),
                        null, null, null, [], EnvironmentHealth.Unknown));
                row = new(project, visible, null)
                {
                    EnvironmentsDeclared = declarations.Count > 0,
                    TenantStatuses = declarations.Count == 0 ? [] : (Tenants(project) ?? [])
                        .SelectMany(tenant => Status(project, tenant.Name) ?? []).Where(Visible).ToArray(),
                };
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Deploy matrix skipped project {Project}: invalid deployment state", project);
                row = new(project, [], ex.Message);
            }
            var urls = registered?.Urls.OrderBy(url => url.SortOrder)
                .Where(url => !declarations.Any(item => item.Name.Equals(url.Label, StringComparison.OrdinalIgnoreCase))
                    && !(source && url.Label.Equals(InstanceDeployService.EnvironmentName, StringComparison.OrdinalIgnoreCase)))
                .Select(url => new DeploymentUrl(registered.Id, url.Id, string.IsNullOrWhiteSpace(url.Label) ? url.Url : url.Label, url.Url))
                .ToArray() ?? [];
            rows.Add(row with { RegistryId = registered?.Id, Urls = urls });
        }
        return new([EnvironmentKinds.Staging, EnvironmentKinds.Production], rows);
    }

    /// <summary>
    /// Folds a host claim or report into the runs. The host call has already
    /// succeeded, so a failure here must not fail it; the next read repeats
    /// the idempotent reconciliation.
    /// </summary>
    public void SyncAfterHostCall(string project)
    {
        try
        {
            lock (_gate)
            {
                SyncLocked(project);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Deploy runs for {Project} were not reconciled after a host call", project);
        }
    }

    public DeployOutcome<Deployment> RequestDeployment(string project, string releaseId, DeploymentRequest request,
        DeployActor actor, IReadOnlyList<string>? confirmedMissingSecrets = null)
    {
        lock (_gate)
        {
            var snapshot = SyncLocked(project);
            if (snapshot is null) return DeployOutcome<Deployment>.NotFound($"Unknown project '{project}'.");
            if (!snapshot.Records.TryGetValue(releaseId, out var record))
                return DeployOutcome<Deployment>.NotFound($"Unknown release '{releaseId}'.");
            var environment = snapshot.Environments.FirstOrDefault(item => item.Id == request.EnvironmentId);
            if (environment is null)
                return DeployOutcome<Deployment>.NotFound($"Unknown environment '{request.EnvironmentId}'.");
            if (_classEvidence is not null && environment.Kind == EnvironmentKinds.Production
                && snapshot.Runs.LastOrDefault(item => item.EnvironmentId == environment.Id
                    && item.ReleaseId == releaseId && item.Tenant == request.Tenant && item.Trigger == DeploymentTriggers.Deploy
                    && item.State == DeploymentStates.AwaitingApproval && item.ApprovalRequest is not null) is { } waiting)
            {
                var current = ProductionAdmission(project, snapshot, record, environment, request.Tenant, waiting.DeployClass);
                return current?.Decision.Outcome == DeployClassOutcome.RequestApproval
                    ? DeployOutcome<Deployment>.Ok(ToContract(project, waiting))
                    : DeployOutcome<Deployment>.Conflict(current?.Decision.Reason ?? "The deployment approval no longer applies.");
            }
            return Start(project, snapshot, record, environment, DeployIntent.Deploy, request.Approve, actor,
                request.Tenant, request.GuidedFailure, confirmedMissingSecrets, request.TriggeredBy);
        }
    }

    public DeployOutcome<Deployment> Redeploy(string project, string environmentId, bool approve, DeployActor actor,
        string? tenant = null, bool? guidedFailure = null, IReadOnlyList<string>? confirmedMissingSecrets = null,
        string? triggeredBy = null)
        => StartForEnvironment(project, environmentId, DeployIntent.Redeploy, approve, actor, tenant, guidedFailure,
            confirmedMissingSecrets, triggeredBy: triggeredBy);

    /// <param name="acceptIncidentTarget">
    /// The caller showed that the target had an incident while running (F13);
    /// without it a rollback to such a release is refused.
    /// </param>
    public DeployOutcome<Deployment> Rollback(string project, string environmentId, bool approve, DeployActor actor,
        string? tenant = null, bool? guidedFailure = null, IReadOnlyList<string>? confirmedMissingSecrets = null,
        bool acceptIncidentTarget = false, string? triggeredBy = null)
        => StartForEnvironment(project, environmentId, DeployIntent.Rollback, approve, actor, tenant, guidedFailure,
            confirmedMissingSecrets, acceptIncidentTarget, triggeredBy);

    /// <summary>
    /// Approves a waiting run. The lifecycle decides again, because another
    /// run may have reached the environment since the request: the approval is
    /// refused while another run is queued or running there, and a deploy that
    /// is no longer newer than the current release needs a rollback instead.
    /// Queuing the run closes the waiting runs it makes invalid.
    /// </summary>
    public DeployOutcome<Deployment> Approve(string project, string deploymentId, DeployActor actor,
        bool? guidedFailure = null, IReadOnlyList<string>? confirmedMissingSecrets = null, string? triggeredBy = null)
    {
        lock (_gate)
        {
            var found = FindRun(project, deploymentId, out var snapshot, out var run, out var record);
            if (found is not null) return found;
            var rejection = StandardLifecyclePolicy.ApprovalRejection(run!.State, actor);
            if (rejection is not null) return Refuse(run.State, rejection);
            var release = record!.Release;
            var environment = snapshot!.Environments.FirstOrDefault(item => item.Id == run.EnvironmentId);
            if (environment is null)
                return DeployOutcome<Deployment>.Conflict($"Environment '{run.EnvironmentId}' is no longer declared.");
            var target = record.Environments.FirstOrDefault(item => item.Id == environment.Id);
            if (target is null) return MissingSnapshot(release, environment);
            if (run.Tenant is not null && !target.TenantTargets.ContainsKey(run.Tenant))
                return DeployOutcome<Deployment>.Conflict($"Tenant '{run.Tenant}' has no target in {environment.Name} for this release.");
            var intent = StandardLifecyclePolicy.IntentFor(run.Trigger);
            if (QuickReleasePolicy.StartRefusal(release, environment.Kind, intent) is { } quickRefusal)
                return DeployOutcome<Deployment>.Conflict(quickRefusal);
            var admission = ProductionAdmission(project, snapshot, record, environment, run.Tenant,
                run.ApprovalRequest is null ? null : run.DeployClass);
            if (admission is not null && !admission.Decision.Admits(actor))
                return DeployOutcome<Deployment>.Forbidden("Deployment approval requires the Owner.");
            if (admission is null && _classEvidence is not null && _classEvidence.Check(project, release) is null)
                return DeployOutcome<Deployment>.Conflict("A green check for this commit is required.");
            var decision = StandardLifecyclePolicy.Decide(Facts(project, snapshot, release, environment, intent,
                approve: true, actor, excludeRunId: run.Id, tenant: run.Tenant)
                with { ClassDecision = admission?.Decision });
            if (decision.Outcome == LifecycleOutcome.Reject) return Rejected(decision);
            if (intent != DeployIntent.Rollback && run.Tenant is null
                && QuickChangesMissing(project, environment.Kind, release.CommitSha) is { } missing)
                return DeployOutcome<Deployment>.Conflict(missing, DeployRefusalReasons.QuickChangesMissing);

            var now = _clock.GetUtcNow().UtcDateTime;
            var guided = guidedFailure ?? run.GuidedFailure;
            var job = QueueJob(project, snapshot, run.Trigger, target with { GuidedFailure = guided }, release, actor.Id, run.Tenant,
                PromotionTarget(project, snapshot, release, environment, intent, run.Tenant),
                admission is null ? null : new(run.Id, run.Trigger, admission.DeployClass, false,
                    run.ResponsibleMemberId, run.ResponsibleMemberName, run.ApprovalRequest ?? admission.Request));
            if (job is null) return DeployOutcome<Deployment>.Conflict("The deploy job could not be queued.");
            var approved = run with
            {
                State = DeploymentStates.Queued, ApprovedBy = actor.Id, ApprovedAtUtc = now, JobId = job.Id,
                GuidedFailure = guided, TriggeredBy = triggeredBy ?? run.TriggeredBy,
                ReleasedByDecision = actor.ApprovalRole == BetaReleasePolicy.ApprovalRole,
                DeployClass = admission?.DeployClass ?? run.DeployClass,
                ApprovalRequest = run.ApprovalRequest ?? admission?.Request,
            };
            var runs = snapshot.Runs.Select(item => item.Id == run.Id ? approved : item).ToList();
            var log = new List<DeploymentLogEntry>
            {
                new(run.Id, DeployStepNames.Approval, now, (run.Tenant is null
                    ? $"Approved by {actor.Id}." : $"Tenant {run.Tenant} approved by {actor.Id}.")
                    + MissingSecretsNote(confirmedMissingSecrets)),
                new(run.Id, run.DeployStep, now, $"Queued for deploy host {job.HostId}."),
            };
            if (HostChange(record, environment.Id, job) is { } moved) log.Add(new(run.Id, run.DeployStep, now, moved));
            var audit = new List<DeployAuditEntry>
            {
                new(now, actor.Id, "deployment-approved", release.Id, run.Id, run.EnvironmentId,
                    $"Release {release.Version} approved for {environment.Name}." + MissingSecretsNote(confirmedMissingSecrets)),
            };
            Supersede(project, snapshot, runs, approved, intent, release, actor, log, audit, now);
            Persist(project, runs, log, audit);
            return DeployOutcome<Deployment>.Ok(SyncLocked(project)!.Deployments(project).First(item => item.Id == run.Id));
        }
    }

    public DeployOutcome<Deployment> Reject(string project, string deploymentId, DeployActor actor)
    {
        lock (_gate)
        {
            var found = FindRun(project, deploymentId, out var snapshot, out var run, out var record);
            if (found is not null) return found;
            var rejection = run!.ApprovalRequest is not null && actor.ApprovalRole != "Owner"
                ? "Deployment approval requires the Owner."
                : StandardLifecyclePolicy.ApprovalRejection(run.State, actor);
            return rejection is not null
                ? Refuse(run.State, rejection)
                : Close(project, run, actor, rejected: true, ClosesPromotion(snapshot!, run, record!.Release));
        }
    }

    /// <summary>
    /// Cancels a queued or waiting run, or aborts a running one. The host's
    /// lease is revoked on abort, so its late report is refused.
    /// </summary>
    public DeployOutcome<Deployment> Cancel(string project, string deploymentId, DeployActor actor)
    {
        lock (_gate)
        {
            var found = FindRun(project, deploymentId, out var snapshot, out var run, out var record);
            if (found is not null) return found;
            if (run!.State == DeploymentStates.WaitingForIntervention)
                return DecideIntervention(project, deploymentId, new InterventionDecisionRequest("abort"), actor);
            var environment = snapshot!.Environments.FirstOrDefault(item => item.Id == run!.EnvironmentId)
                ?? MapEnvironments(project, record!.Environments).FirstOrDefault(item => item.Id == run!.EnvironmentId);
            if (environment is null)
                return DeployOutcome<Deployment>.Conflict($"Environment '{run!.EnvironmentId}' is no longer declared.");
            var closesPromotion = ClosesPromotion(snapshot, run!, record!.Release);
            if (run.State == DeploymentStates.AwaitingApproval && run.ApprovalRequest is not null
                && actor.ApprovalRole != "Owner")
                return DeployOutcome<Deployment>.Forbidden("Deployment approval requires the Owner.");
            var rejection = StandardLifecyclePolicy.CancelRejection(run!.State, environment, actor, closesPromotion);
            if (rejection is not null)
                return DeploymentStates.IsFinished(run.State)
                    ? DeployOutcome<Deployment>.Conflict(rejection) : DeployOutcome<Deployment>.Forbidden(rejection);
            return Close(project, run, actor, rejected: false, closesPromotion);
        }
    }

    /// <summary>Resolve one failed step while the host job is no longer active.</summary>
    public DeployOutcome<Deployment> DecideIntervention(string project, string deploymentId,
        InterventionDecisionRequest request, DeployActor actor)
    {
        lock (_gate)
        {
            var found = FindRun(project, deploymentId, out var snapshot, out var run, out var release);
            if (found is not null) return found;
            var rejection = GuidedFailurePolicy.RejectDecision(run!.State, request.Action, actor.IsApprover,
                request.Reason);
            if (rejection is not null) return run.State != DeploymentStates.WaitingForIntervention
                ? DeployOutcome<Deployment>.Conflict(rejection)
                : !actor.IsApprover ? DeployOutcome<Deployment>.Forbidden(rejection)
                : DeployOutcome<Deployment>.Invalid(rejection);
            var now = _clock.GetUtcNow().UtcDateTime;
            if (run.InterventionExpiresAtUtc is { } expires && now >= expires)
            {
                SyncLocked(project);
                return DeployOutcome<Deployment>.Conflict("The intervention window has expired.");
            }
            var updated = run with { InterventionDecidedBy = actor.Id, InterventionDecision = request.Action,
                InterventionExpiresAtUtc = null };
            if (request.Action == "retry")
            {
                var target = release!.Environments.FirstOrDefault(item => item.Id == run.EnvironmentId);
                if (target is null) return DeployOutcome<Deployment>.Conflict("The release has no environment snapshot.");
                var job = _environments.QueueRetry(project, target with { GuidedFailure = run.GuidedFailure },
                    release.Release.ArtifactDigests[0], actor.Id, run.JobId!,
                    retryStep: run.FailedStep == DeployStepNames.Health && run.SshStepNames.Count == 0
                        ? DeployStepNames.Health : null);
                if (job is null) return DeployOutcome<Deployment>.Conflict(
                    "The failed step cannot be retried after another job entered this environment.");
                updated = updated with { State = DeploymentStates.Queued, JobId = job.Id,
                    PriorJobIds = [.. run.PriorJobIds, run.JobId!], FailedStep = null, Evidence = null,
                    RetryStep = job.RetryStep,
                    StartedAtUtc = null, FinishedAtUtc = null, HostId = null, HostClaims = 0 };
            }
            else if (request.Action == "skip")
                updated = updated with { State = DeploymentStates.Succeeded, FinishedAtUtc = now };
            else
                updated = updated with { State = DeploymentStates.Cancelled, FinishedAtUtc = now,
                    CancelledBy = actor.Id };
            updated = updated with { Steps = DeploymentStepPlan.Build(updated) };
            var step = run.FailedStep ?? run.DeployStep;
            var detail = request.Action == "skip" ? $"Skipped {step} by {actor.Id}: {request.Reason!.Trim()}"
                : request.Action == "retry" ? $"Retry of {step} queued by {actor.Id}."
                : $"Aborted after {step} failed by {actor.Id}.";
            var runs = snapshot!.Runs.Select(item => item.Id == run.Id ? updated : item).ToArray();
            Persist(project, runs, [new(run.Id, step, now, detail)],
                [new(now, actor.Id, "intervention-" + request.Action, run.ReleaseId, run.Id,
                    run.EnvironmentId, detail)]);
            if (request.Action is ("abort" or "skip") && run.JobId is not null)
                _environments.RollbackFailedJob(project, run.JobId, rollback: request.Action == "abort");
            return DeployOutcome<Deployment>.Ok(SyncLocked(project)!.Deployments(project).First(item => item.Id == run.Id));
        }
    }

    /// <summary>
    /// The AGT-3176 promotion routes answer through the lifecycle: they
    /// approve or reject the waiting run of the release that carries the
    /// artifact. Only an artifact from before releases existed keeps the
    /// direct promotion decision, and only while production is idle.
    /// </summary>
    public DeployOutcome<Deployment?> DecidePromotion(string project, string artifact, bool approve, DeployActor actor,
        IReadOnlyList<string>? confirmedMissingSecrets = null)
    {
        lock (_gate)
        {
            var snapshot = SyncLocked(project);
            if (snapshot is null) return DeployOutcome<Deployment?>.NotFound($"Unknown project '{project}'.");
            var promotion = snapshot.View.Promotions.LastOrDefault(item => item.Artifact == artifact && item.Status == "pending");
            if (promotion is null) return DeployOutcome<Deployment?>.Conflict("Promotion is not pending.");
            var run = snapshot.Runs.LastOrDefault(item => item.EnvironmentId == promotion.ProductionId
                && item.State == DeploymentStates.AwaitingApproval && item.Trigger == DeploymentTriggers.Deploy
                && snapshot.Records.TryGetValue(item.ReleaseId, out var record)
                && record.Release.ArtifactDigests.Contains(artifact, StringComparer.Ordinal));
            if (run is not null)
            {
                var decided = approve ? Approve(project, run.Id, actor, confirmedMissingSecrets: confirmedMissingSecrets)
                    : Reject(project, run.Id, actor);
                return new(decided.Kind, decided.Value, decided.Error);
            }
            if (snapshot.Releases.Any(item => item.ArtifactDigests.Contains(artifact, StringComparer.Ordinal)))
                return DeployOutcome<Deployment?>.Conflict("The release of this artifact is not awaiting approval.");
            if (approve && _classEvidence is not null)
                return DeployOutcome<Deployment?>.Conflict("Deploy a release with recorded evidence to request approval.");
            if (approve && HostBusy(snapshot, promotion.ProductionId))
                return DeployOutcome<Deployment?>.Conflict("Wait until the active deployment in production has finished.");
            if (!_environments.Decide(project, artifact, approve, actor.Id))
                return DeployOutcome<Deployment?>.Conflict("Promotion is not pending.");
            SyncLocked(project);
            return DeployOutcome<Deployment?>.Ok(null);
        }
    }

    /// <summary>
    /// The AGT-3176 rollback route: a rollback run through the lifecycle when
    /// the environment has a release to roll back to, the artifact history
    /// otherwise. The history covers only the environment's first release,
    /// whose predecessor is an artifact from before releases existed: a
    /// history target that belongs to any release is refused, so the route
    /// never redeploys a release (for example the one a lifecycle rollback
    /// just left) without the lifecycle decision. That rollback has no
    /// release, so it runs only while the environment is idle.
    /// </summary>
    public DeployOutcome<Deployment?> RollbackEnvironment(string project, string environmentId, DeployActor actor)
    {
        lock (_gate)
        {
            var snapshot = SyncLocked(project);
            if (snapshot is null) return DeployOutcome<Deployment?>.NotFound($"Unknown project '{project}'.");
            var environment = snapshot.Environments.FirstOrDefault(item => item.Id == environmentId);
            if (environment is not null && ReleaseRuntimeHealthPolicy.Target(
                    snapshot.Deployments(project).Where(item => item.EnvironmentId == environmentId),
                    snapshot.ReleaseById, snapshot.RuntimeHealth) is not null)
            {
                var queued = Rollback(project, environmentId, approve: true, actor);
                return new(queued.Kind, queued.Value, queued.Error);
            }
            if (_classEvidence is not null && environment?.Kind == EnvironmentKinds.Production)
                return DeployOutcome<Deployment?>.Conflict("Production rollback requires a release with recorded evidence.");
            if (HostBusy(snapshot, environmentId))
                return DeployOutcome<Deployment?>.Conflict("Wait until the active deployment has finished.");
            var releaseTarget = false;
            bool AcceptTarget(string artifact)
            {
                releaseTarget = snapshot.Releases.Any(item => item.ArtifactDigests.Contains(artifact, StringComparer.Ordinal));
                return !releaseTarget;
            }
            if (!_environments.Rollback(project, environmentId, actor.Id, AcceptTarget))
                return DeployOutcome<Deployment?>.Conflict(releaseTarget
                    ? $"{environment?.Name ?? environmentId} has no previous release to roll back to."
                    : "No previous artifact is available.");
            SyncLocked(project);
            return DeployOutcome<Deployment?>.Ok(null);
        }
    }

    private DeployOutcome<Deployment> StartForEnvironment(string project, string environmentId, DeployIntent intent,
        bool approve, DeployActor actor, string? tenant, bool? guidedFailure = null,
        IReadOnlyList<string>? confirmedMissingSecrets = null, bool acceptIncidentTarget = false,
        string? triggeredBy = null)
    {
        lock (_gate)
        {
            var snapshot = SyncLocked(project);
            if (snapshot is null) return DeployOutcome<Deployment>.NotFound($"Unknown project '{project}'.");
            var environment = snapshot.Environments.FirstOrDefault(item => item.Id == environmentId);
            if (environment is null) return DeployOutcome<Deployment>.NotFound($"Unknown environment '{environmentId}'.");
            var runs = snapshot.Deployments(project).Where(item => item.EnvironmentId == environmentId
                && item.Tenant == tenant).ToArray();
            var target = intent == DeployIntent.Rollback
                ? ReleaseRuntimeHealthPolicy.Target(runs, snapshot.ReleaseById, snapshot.RuntimeHealth) : null;
            var release = intent == DeployIntent.Rollback
                ? target?.Release
                : EnvironmentStatusProjection.CurrentRelease(runs, snapshot.ReleaseById);
            if (target?.RuntimeHealth == ReleaseRuntimeHealthPolicy.Incident && !acceptIncidentTarget)
                return DeployOutcome<Deployment>.Conflict(
                    $"Release {target.Release.Version} had an incident while it ran in {environment.Name}"
                    + (target.Incident is { } incident ? $" ({incident.Detail})" : "")
                    + ". Confirm the rollback to this release explicitly.");
            if (release is null)
                return DeployOutcome<Deployment>.Conflict(intent == DeployIntent.Rollback
                    ? $"{environment.Name} has no previous release to roll back to."
                    : $"{environment.Name} has no successfully deployed release.");
            return Start(project, snapshot, snapshot.Records[release.Id], environment, intent, approve, actor,
                tenant, guidedFailure, confirmedMissingSecrets, triggeredBy);
        }
    }

    private DeployOutcome<Deployment> Start(string project, Snapshot snapshot, ReleaseRecord record,
        DeployEnvironment environment, DeployIntent intent, bool approve, DeployActor actor,
        string? tenant = null, bool? guidedFailure = null, IReadOnlyList<string>? confirmedMissingSecrets = null,
        string? triggeredBy = null, DateTime? stageHealthyAtUtc = null, bool reconciling = false,
        bool takesBackQuickChange = false)
    {
        var release = record.Release;
        if (QuickReleasePolicy.StartRefusal(release, environment.Kind, intent) is { } quickRefusal)
            return DeployOutcome<Deployment>.Conflict(quickRefusal);
        if (tenant is not null && !record.Tenants.Any(item => item.Name == tenant
                && item.Environments.Contains(environment.Kind, StringComparer.Ordinal)))
            return DeployOutcome<Deployment>.Invalid($"Tenant '{tenant}' does not participate in {environment.Name} for this release.");
        var target = record.Environments.FirstOrDefault(item => item.Id == environment.Id);
        if (target is null) return MissingSnapshot(release, environment);
        if (_benchRuns?.FindByProject(project) is { } benchmark
            && !AgentStudio.Benchmarks.BenchPhasePolicy.AllowsDeploy(benchmark, release.Id, target.Kind, target.Hosting?.Domains ?? []))
            return DeployOutcome<Deployment>.Conflict("The benchmark phase does not permit this deployment yet.");
        if (tenant is not null && !target.TenantTargets.ContainsKey(tenant))
            return DeployOutcome<Deployment>.Invalid($"Tenant '{tenant}' has no target in {environment.Name} for this release.");
        var admission = ProductionAdmission(project, snapshot, record, environment, tenant);
        // Taking a quick change back returns to the version that was live before it. That asks nobody and no hold stops it.
        if (takesBackQuickChange && admission is not null)
            admission = new(admission.DeployClass, new(DeployClassOutcome.Start), null);
        if (admission is null && _classEvidence is not null && _classEvidence.Check(project, release) is null)
            return DeployOutcome<Deployment>.Conflict("A green check for this commit is required.");
        // A class-based approval is a separate Owner decision on the pending request.
        var facts = Facts(project, snapshot, release, environment, intent,
            approve && admission is null, actor, excludeRunId: null, tenant: tenant)
            with { ClassDecision = admission?.Decision };
        // It returns to the release its quick change replaced, not to a quick release in between.
        if (takesBackQuickChange) facts = facts with { IsRollbackTarget = true };
        var decision = StandardLifecyclePolicy.Decide(facts);
        if (decision.Outcome == LifecycleOutcome.Reject) return Rejected(decision);
        // A rollback is always possible. A quick change is never live at a tenant.
        if (intent != DeployIntent.Rollback && tenant is null
            && QuickChangesMissing(project, environment.Kind, release.CommitSha) is { } missing)
            return DeployOutcome<Deployment>.Conflict(missing, DeployRefusalReasons.QuickChangesMissing);

        var trigger = intent switch
        {
            DeployIntent.Redeploy => DeploymentTriggers.Redeploy,
            DeployIntent.Rollback => DeploymentTriggers.Rollback,
            _ => DeploymentTriggers.Deploy,
        };
        var now = _clock.GetUtcNow().UtcDateTime;
        var responsible = Responsible(project, actor);
        var deployClass = admission?.DeployClass ?? SettingsFor(project).DeployClass;
        var automatic = decision.Outcome == LifecycleOutcome.Queue && decision.ApprovedBy is null;
        var requestId = admission is null ? null : Guid.NewGuid().ToString("N");
        DeployJob? job = null;
        if (decision.Outcome == LifecycleOutcome.Queue)
        {
            job = QueueJob(project, snapshot, trigger, target with { GuidedFailure = guidedFailure ?? target.GuidedFailure },
                release, decision.ApprovedBy ?? actor.Id, tenant,
                PromotionTarget(project, snapshot, release, environment, intent, tenant),
                requestId is null ? null : new(requestId, trigger, deployClass, automatic,
                    responsible?.Id, responsible?.Name));
            if (job is null) return DeployOutcome<Deployment>.Conflict("The deploy job could not be queued.");
        }
        var run = NewRun(release, environment, record.Environments,
            job is null ? DeploymentStates.AwaitingApproval : DeploymentStates.Queued, trigger, actor.Id,
            decision.ApprovedBy, job, now, record.Lifecycle, guidedFailure, tenant);
        var incident = _incidentActions?.Open(project, environment.Id);
        run = run with
        {
            Id = requestId ?? run.Id,
            IncidentId = incident?.IncidentId, IncidentCardId = incident?.CardId, TriggeredBy = triggeredBy,
            ResponsibleMemberId = responsible?.Id, ResponsibleMemberName = responsible?.Name,
            DeployClass = deployClass, AutomaticApproval = automatic, ApprovalRequest = job is null ? admission?.Request : null,
            NeedsApproval = admission is null ? run.NeedsApproval : job is null,
            PromotionStageHealthyAtUtc = stageHealthyAtUtc,
        };
        run = run with { Steps = DeploymentStepPlan.Build(run) };
        var approvalRoles = admission is null ? StandardLifecyclePolicy.ApprovalRoles : "the Owner";
        var log = new List<DeploymentLogEntry>();
        if (job is null)
            log.Add(new(run.Id, DeployStepNames.Approval, now,
                tenant is null
                    ? $"Requested by {actor.Id}. Waiting for approval by {approvalRoles}."
                    : $"Requested by {actor.Id} for tenant {tenant}. Waiting for approval by {approvalRoles}."));
        else if (decision.ApprovedBy is not null)
            log.Add(new(run.Id, DeployStepNames.Approval, now,
                $"Approved by {decision.ApprovedBy}." + MissingSecretsNote(confirmedMissingSecrets)));
        if (job is not null)
            log.Add(new(run.Id, run.DeployStep, now,
                tenant is null
                    ? $"Release {release.Version} queued for {environment.Name} by {actor.Id} ({trigger})."
                    : $"Release {release.Version} queued for {environment.Name} tenant {tenant} by {actor.Id} ({trigger})."));
        if (job is not null && HostChange(record, environment.Id, job) is { } moved)
            log.Add(new(run.Id, run.DeployStep, now, moved));
        var action = job is null ? "approval-requested" : trigger switch
        {
            DeploymentTriggers.Redeploy => "redeploy-queued",
            DeploymentTriggers.Rollback => "rollback-queued",
            _ => "deployment-queued",
        };
        var audit = new List<DeployAuditEntry>
        {
            new(now, actor.Id, action, release.Id, run.Id, environment.Id,
                $"Release {release.Version} {(job is null ? "awaits approval" : "queued")} for {environment.Name}"
                + (tenant is null ? "" : $" tenant {tenant}") + $" ({trigger})."),
        };
        var runs = new List<DeploymentRecord>([.. snapshot.Runs, run]);
        if (job is not null) Supersede(project, snapshot, runs, run, intent, release, actor, log, audit, now);
        Persist(project, runs, log, audit);
        return DeployOutcome<Deployment>.Ok(reconciling ? ToContract(project, run)
            : SyncLocked(project)!.Deployments(project).First(item => item.Id == run.Id));
    }

    private sealed record ProductionAdmissionFacts(string DeployClass, DeployClassDecision Decision,
        DeployApprovalDetails? Request);

    private ProductionAdmissionFacts? ProductionAdmission(string project, Snapshot snapshot, ReleaseRecord record,
        DeployEnvironment environment, string? tenant, string? recordedClass = null)
    {
        if (_classEvidence is null || environment.Kind != EnvironmentKinds.Production) return null;
        var settings = SettingsFor(project);
        var deployClass = recordedClass ?? settings.DeployClass;
        var release = record.Release;
        var check = _classEvidence.Check(project, release);
        // AGT-5571: the short check takes the place of the full check, and the stored choice of the Owner that of the approval.
        if (release.Quick is { } quick)
            return new(settings.DeployClass, check is null ? new(DeployClassOutcome.Refuse, QuickReleasePolicy.NotChecked)
                : QuickReleasePolicy.SettingsRefusal(settings, quick.Target) is { } refusal
                    ? new(DeployClassOutcome.Refuse, refusal) : new(DeployClassOutcome.Start), null);
        DeploymentRecord? stage = null;
        IReadOnlyList<string> backups = [];
        if (check is not null && deployClass == DeployClasses.K2)
        {
            stage = snapshot.Runs.Where(item => item.State == DeploymentStates.Succeeded
                    && item.InterventionDecision != "skip" && item.FinishedAtUtc is not null && item.Tenant == tenant
                    && snapshot.Records.TryGetValue(item.ReleaseId, out var staged)
                    && string.Equals(staged.Release.CommitSha, release.CommitSha, StringComparison.OrdinalIgnoreCase)
                    && staged.Environments.Any(target => target.Id == item.EnvironmentId && target.Kind == "stage"))
                .MaxBy(item => item.FinishedAtUtc);
            if (stage?.FinishedAtUtc is { } finished && tenant is null
                && record.Environments.FirstOrDefault(item => item.Id == environment.Id) is { } target)
                backups = _classEvidence.Backups(project, target, finished);
        }
        var decision = DeployClassPolicy.Decide(deployClass, check is not null, stage is not null,
            backups.Count > 0, settings.HoldAutomatic) with
        {
            ReleaseManagerApproves = deployClass == DeployClasses.K2 && !settings.HoldAutomatic
                && settings.BetaReleaseBy == BetaReleaseModes.ReleaseManager,
        };
        var request = decision.Outcome == DeployClassOutcome.RequestApproval
            ? new DeployApprovalDetails(release.CommitSha, release.CardKeys, new(check!, stage?.Id, backups)) : null;
        return new(deployClass, decision, request);
    }

    /// <summary>The lifecycle facts for one release in one environment, without the run being approved.</summary>
    private static LifecycleRequest Facts(string project, Snapshot snapshot, Release release, DeployEnvironment environment,
        DeployIntent intent, bool approve, DeployActor actor, string? excludeRunId, string? tenant)
    {
        if (snapshot.Records.TryGetValue(release.Id, out var record))
            environment = MapEnvironments(project, record.Environments)
                .FirstOrDefault(item => item.Id == environment.Id) ?? environment;
        var deployments = snapshot.Deployments(project).Where(item => item.Id != excludeRunId).ToArray();
        var here = deployments.Where(item => item.EnvironmentId == environment.Id && item.Tenant == tenant).ToArray();
        var tenantDeployments = deployments.Where(item => item.Tenant == tenant).ToArray();
        var releaseEnvironments = snapshot.Records.TryGetValue(release.Id, out var previousRecord)
            ? MapEnvironments(project, previousRecord.Environments) : snapshot.Environments;
        var previous = releaseEnvironments.Where(item => item.Order < environment.Order)
            .OrderBy(item => item.Order).LastOrDefault();
        var phases = snapshot.Records.TryGetValue(release.Id, out var lifecycleRecord) ? lifecycleRecord.Lifecycle : [];
        var required = StandardLifecyclePolicy.PhaseFor(phases, environment)?.Requires;
        var prerequisite = phases.Count == 0 ? previous
            : required is null ? null : releaseEnvironments.FirstOrDefault(item => StandardLifecyclePolicy.Names(required, item));
        return new(intent, environment, actor, approve,
            prerequisite is null || EnvironmentStatusProjection.SucceededIn(tenantDeployments, release.Id, prerequisite.Id),
            EnvironmentStatusProjection.Position(release, EnvironmentStatusProjection.CurrentRelease(here, snapshot.ReleaseById)),
            ReleaseRuntimeHealthPolicy.Target(here, snapshot.ReleaseById, snapshot.RuntimeHealth)?.Release.Id == release.Id,
            here.Any(item => item.ReleaseId == release.Id && DeploymentStates.IsActive(item.State)),
            here.Any(item => item.State is DeploymentStates.Queued or DeploymentStates.Running)) { Phases = phases };
    }

    /// <summary>
    /// Closes the runs waiting for approval in the environment that the queued
    /// run makes invalid (<see cref="StandardLifecyclePolicy.Supersedes"/>),
    /// with their pending promotions.
    /// </summary>
    private void Supersede(string project, Snapshot snapshot, List<DeploymentRecord> runs, DeploymentRecord queued,
        DeployIntent intent, Release release, DeployActor actor, List<DeploymentLogEntry> log,
        List<DeployAuditEntry> audit, DateTime now)
    {
        for (var i = 0; i < runs.Count; i++)
        {
            var waiting = runs[i];
            if (waiting.Id == queued.Id || waiting.EnvironmentId != queued.EnvironmentId || waiting.Tenant != queued.Tenant
                || waiting.State != DeploymentStates.AwaitingApproval
                || !snapshot.ReleaseById.TryGetValue(waiting.ReleaseId, out var waitingRelease)
                || !StandardLifecyclePolicy.Supersedes(intent, StandardLifecyclePolicy.IntentFor(waiting.Trigger),
                    EnvironmentStatusProjection.IsNewer(waitingRelease, release))) continue;
            if (ClosesPromotion(snapshot, waiting, waitingRelease)) ClosePromotion(project, waitingRelease, actor.Id);
            runs[i] = waiting with { State = DeploymentStates.Cancelled, CancelledBy = actor.Id, FinishedAtUtc = now };
            var message = $"Superseded by release {release.Version} ({queued.Trigger}) queued by {actor.Id}.";
            log.Add(new(waiting.Id, DeployStepNames.Approval, now, message));
            audit.Add(new(now, actor.Id, "deployment-superseded", waiting.ReleaseId, waiting.Id, waiting.EnvironmentId,
                message));
        }
    }

    private DeployOutcome<Deployment> Close(string project, DeploymentRecord run, DeployActor actor, bool rejected,
        bool closesPromotion)
    {
        var running = run.State == DeploymentStates.Running;
        if (run.State is DeploymentStates.Queued or DeploymentStates.Running
            && (run.JobId is null || !_environments.CancelJob(project, run.JobId, actor.Id, abortClaimed: running)))
            return DeployOutcome<Deployment>.Conflict(running
                ? "The deploy host has already reported this deployment."
                : "A deploy host has already claimed this deployment. Abort the running deployment instead.");
        // Close the AGT-3176 promotion too, so it neither expires later nor
        // asks for approval again.
        if (closesPromotion && _store.ReadReleases(project).FirstOrDefault(item => item.Id == run.ReleaseId) is { } release)
            ClosePromotion(project, release, actor.Id);
        var now = _clock.GetUtcNow().UtcDateTime;
        var closed = run with
        {
            State = DeploymentStates.Cancelled, CancelledBy = actor.Id, FinishedAtUtc = now,
            Evidence = running ? DeployEvidence.Aborted : run.Evidence,
        };
        var runs = _store.ReadDeployments(project).Select(item => item.Id == run.Id ? closed : item).ToList();
        var message = rejected ? $"Rejected by {actor.Id}."
            : running ? $"Aborted by {actor.Id} while deploy host {run.HostId} was running it."
            : $"Cancelled by {actor.Id}.";
        var action = rejected ? "deployment-rejected" : running ? "deployment-aborted" : "deployment-cancelled";
        Persist(project, runs,
            [new(run.Id, run.State == DeploymentStates.AwaitingApproval ? DeployStepNames.Approval : run.DeployStep, now, message)],
            [new(now, actor.Id, action, run.ReleaseId, run.Id, run.EnvironmentId, message)]);
        return DeployOutcome<Deployment>.Ok(SyncLocked(project)!.Deployments(project).First(item => item.Id == run.Id));
    }

    /// <summary>A waiting plain deploy whose release has a pending AGT-3176 promotion into the environment.</summary>
    private static bool ClosesPromotion(Snapshot snapshot, DeploymentRecord run, Release release)
        => run.Tenant is null && run.State == DeploymentStates.AwaitingApproval && run.Trigger == DeploymentTriggers.Deploy
           && snapshot.View.Promotions.Any(item => item.Status == "pending" && item.ProductionId == run.EnvironmentId
               && release.ArtifactDigests.Contains(item.Artifact, StringComparer.Ordinal));

    private void ClosePromotion(string project, Release release, string actor)
    {
        foreach (var artifact in release.ArtifactDigests)
            _environments.DecidePromotion(project, artifact, false, actor);
    }

    private static bool HostBusy(Snapshot snapshot, string environmentId)
        => snapshot.View.Jobs.Any(item => item.EnvironmentId == environmentId && item.Status is "queued" or "claimed");

    /// <summary>
    /// Queues the host job from the release's snapshot of the declaration. A
    /// plain deploy of a release whose AGT-3176 promotion is pending answers
    /// that promotion, so the older promotion state stays consistent.
    /// </summary>
    private DeployJob? QueueJob(string project, Snapshot snapshot, string trigger, EnvironmentDeclaration target,
        Release release, string actor, string? tenant, string? promoteTo = null, DeployJobAdmission? admission = null)
    {
        if (_benchRuns?.FindByProject(project) is { } benchmark
            && !AgentStudio.Benchmarks.BenchPhasePolicy.AllowsDeploy(benchmark, release.Id, target.Kind, target.Hosting?.Domains ?? []))
            return null;
        var artifact = release.ArtifactDigests[0];
        var record = snapshot.Records[release.Id];
        // The same environment name DeployJobReleaseBinding verifies the variables against.
        var environment = target.Kind == "stage" ? EnvironmentKinds.Staging : target.Kind;
        var (values, secrets) = ResolveVariables(record, environment, tenant);
        if (tenant is null && trigger == DeploymentTriggers.Deploy && snapshot.View.Promotions.Any(item => item.Artifact == artifact
                && item.ProductionId == target.Id && item.Status == "pending"))
        {
            var (decided, job) = _environments.DecidePromotion(project, artifact, true, actor, target, release.Id, values, secrets, admission);
            if (decided) return job;
        }
        return _environments.QueueDeployment(project, target, artifact, actor,
            rollback: trigger == DeploymentTriggers.Rollback, tenant: tenant, releaseId: release.Id,
            variables: values, secretVariableRefs: secrets, promoteTo: promoteTo, admission: admission);
    }

    /// <summary>
    /// The Production environment a person's Staging deploy or redeploy
    /// promotes into, as the automatic Staging job does: only while Production
    /// does not run this release or a newer one and has no run of it under way.
    /// Without this a Staging retry by a person never asked for the Production
    /// approval (F7).
    /// </summary>
    private string? PromotionTarget(string project, Snapshot snapshot, Release release,
        DeployEnvironment environment, DeployIntent intent, string? tenant)
    {
        if (release.Quick is not null || tenant is not null || intent == DeployIntent.Rollback || environment.Kind != EnvironmentKinds.Staging
            || _benchRuns?.FindByProject(project)?.Phases is { Count: > 0 })
            return null;
        var production = snapshot.Environments.FirstOrDefault(item => item.Kind == EnvironmentKinds.Production);
        if (production is null) return null;
        var here = snapshot.Deployments(project)
            .Where(item => item.EnvironmentId == production.Id && item.Tenant is null).ToArray();
        if (here.Any(item => item.ReleaseId == release.Id && DeploymentStates.IsActive(item.State))) return null;
        return EnvironmentStatusProjection.Position(release, EnvironmentStatusProjection.CurrentRelease(here,
            snapshot.ReleaseById)) is ReleasePosition.NoCurrent or ReleasePosition.Newer ? production.Id : null;
    }

    /// <summary>F14: an approval the approver confirmed despite missing secret bindings says so in log and audit.</summary>
    private static string MissingSecretsNote(IReadOnlyList<string>? missing) => missing is { Count: > 0 }
        ? $" Confirmed with {missing.Count} missing secret binding(s): {string.Join(", ", missing)}."
        : "";

    private static (IReadOnlyDictionary<string, string> Values, IReadOnlyDictionary<string, string> Secrets)
        ResolveVariables(ReleaseRecord record, string environment, string? tenant)
    {
        var selectedTenant = record.Tenants.FirstOrDefault(item => item.Name == tenant);
        var resolved = record.Variables.Select(item => item.Name).Distinct(StringComparer.Ordinal)
            .Select(name => ProjectVariableResolution.Resolve(record.Variables, name, environment,
                selectedTenant, record.Release.Channel))
            .Where(item => item is not null).ToArray();
        var values = resolved.Where(item => item!.Value is not null)
            .ToDictionary(item => item!.Name, item => item!.Value!, StringComparer.Ordinal);
        var secrets = resolved.Where(item => item!.Secret is not null)
            .ToDictionary(item => item!.Name, item => item!.Secret!, StringComparer.Ordinal);
        return (values, secrets);
    }

    private DeployOutcome<Deployment>? FindRun(string project, string deploymentId, out Snapshot? snapshot,
        out DeploymentRecord? run, out ReleaseRecord? release)
    {
        snapshot = SyncLocked(project);
        var found = snapshot?.Runs.FirstOrDefault(item => item.Id == deploymentId);
        run = found;
        release = found is not null && snapshot!.Records.TryGetValue(found.ReleaseId, out var record) ? record : null;
        if (snapshot is null) return DeployOutcome<Deployment>.NotFound($"Unknown project '{project}'.");
        return found is null || release is null
            ? DeployOutcome<Deployment>.NotFound($"Unknown deployment '{deploymentId}'.") : null;
    }

    private static DeployOutcome<Deployment> Refuse(string state, string reason)
        => state == DeploymentStates.AwaitingApproval
            ? DeployOutcome<Deployment>.Forbidden(reason) : DeployOutcome<Deployment>.Conflict(reason);

    private static DeployOutcome<Deployment> Rejected(LifecycleDecision decision)
        => decision.Forbidden
            ? DeployOutcome<Deployment>.Forbidden(decision.Reason!) : DeployOutcome<Deployment>.Conflict(decision.Reason!);

    /// <summary>The run log line when the environment moved to another host after the release was created.</summary>
    internal static string? HostChange(ReleaseRecord record, string environmentId, DeployJob job)
        => record.Environments.FirstOrDefault(item => item.Id == environmentId) is { } declared
           && declared.TargetHostId != job.HostId
            ? $"Release {record.Release.Version} declared deploy host {declared.TargetHostId}; the environment now "
              + $"declares deploy host {job.HostId}, so the run goes there with the release's declaration."
            : null;

    private static DeployOutcome<Deployment> MissingSnapshot(Release release, DeployEnvironment environment)
        => DeployOutcome<Deployment>.Conflict(
            $"Release {release.Version} has no declaration for {environment.Name} at its commit. Create a new release.");

    private (ReleaseRecord Release, bool Created) FindOrCreateRelease(string project, string id, string commit,
        IReadOnlyList<string> artifacts, IReadOnlyList<EnvironmentDeclaration> declarations,
        ProjectDeploymentDefinition? definition, string channel, IReadOnlyList<ProjectLifecyclePhase> lifecycle,
        string? repo, IReadOnlyList<IntegratedCardRecord> integrated, DateTime now,
        ReleaseSuiteVerdict? preDeliveryVerdict)
    {
        var existing = _store.ReadReleaseRecords(project);
        if (existing.FirstOrDefault(item => item.Release.Id == id) is { } known) return (known, false);
        var previous = NewestInLine(existing);
        var priorKeys = existing.Where(item => repo is not null &&
                Contains(repo, item.Release.CommitSha, commit))
            .SelectMany(item => item.Release.CardKeys)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var cardKeys = repo is null ? [] : CardKeys(repo, commit, previous?.CommitSha, integrated, priorKeys);
        var release = new Release(id, project, ReleaseSnapshot.NextVersion(existing.Select(item => item.Release), now),
            commit, artifacts, ReleaseSnapshot.ProcessVersion(definition, declarations),
            ReleaseSnapshot.VariablesVersion(definition, declarations),
            cardKeys, now, channel) { PreDeliveryVerdict = preDeliveryVerdict };
        var titles = integrated.Where(card => cardKeys.Contains(card.Key, StringComparer.OrdinalIgnoreCase))
            .GroupBy(card => card.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Title, StringComparer.OrdinalIgnoreCase);
        return _store.AppendRelease(project, new(release, declarations, titles) { Lifecycle = lifecycle, Tenants = definition?.Tenants ?? [], Variables = definition?.Variables ?? [] });
    }

    private ProjectDefinitionReadResult? ReadDefinition(string repo, string commit)
        => _git.GetFileAtCommit(repo, commit, ProjectPreparationPaths.Definition) is { } yaml
            ? ProjectDefinitionReader.Parse(yaml) : null;

    /// <summary>
    /// The integration verification is the durable card mapping. A card joins
    /// the release that adds a commit its verification names, or a commit whose
    /// message keeps its key. A rewritten merge, rebase or squash may keep
    /// neither, so the release also adds the cards behind an integration-branch
    /// commit whose tree the release delta carries unchanged. Cards of an
    /// ancestor release never join again.
    /// </summary>
    private IReadOnlyList<string> CardKeys(string repo, string commit, string? previousCommit,
        IReadOnlyList<IntegratedCardRecord> integrated, IReadOnlySet<string> priorKeys)
    {
        var window = previousCommit is null ? FirstReleaseCommitWindow : ReleaseCommitWindow;
        var delta = _git.ListRevisionDetails(repo, commit, previousCommit, window);
        if (delta.Count == 0) return [];
        var revisions = delta.Select(item => item.Sha).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mentioned = ReleaseCardAttribution.FindKeys(delta.Select(item => item.Message));
        var candidates = integrated.Where(card => !priorKeys.Contains(card.Key)).ToArray();
        var direct = candidates.Where(card => card.Shas.Any(revisions.Contains) || mentioned.Contains(card.Key))
            .Select(card => card.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rewritten = candidates.Where(card => !direct.Contains(card.Key))
            .GroupBy(card => card.IntegrationBranch, StringComparer.Ordinal)
            .SelectMany(group =>
            {
                var carried = RewrittenIntegration(repo, group.Key, delta, previousCommit, window);
                return group.Where(card => card.Shas.Any(carried.Contains)).Select(card => card.Key);
            });
        return direct.Concat(rewritten)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Integration-branch commits the release carries as rewritten content: the
    /// history of the newest branch commit whose tree equals a delta commit's
    /// tree, down to the branch commit the previous release carried the same way.
    /// </summary>
    private IReadOnlySet<string> RewrittenIntegration(string repo, string branch,
        IReadOnlyList<RevisionDetail> delta, string? previousCommit, int window)
    {
        if (string.IsNullOrWhiteSpace(branch)) return new HashSet<string>();
        var history = _git.ListRevisionDetails(repo, "origin/" + branch, null, ReleaseCommitWindow, includeMessages: false);
        if (history.Count == 0)
            history = _git.ListRevisionDetails(repo, branch, null, ReleaseCommitWindow, includeMessages: false);
        var trees = delta.Select(item => item.Tree).ToHashSet(StringComparer.Ordinal);
        if (history.FirstOrDefault(item => trees.Contains(item.Tree)) is not { } carried)
            return new HashSet<string>();
        var previousTree = previousCommit is null ? null
            : _git.ListRevisionDetails(repo, previousCommit, null, 1, includeMessages: false).FirstOrDefault()?.Tree;
        var boundary = history.FirstOrDefault(item => item.Tree == previousTree)?.Sha ?? previousCommit;
        return _git.ListRevisions(repo, carried.Sha, boundary, window).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private bool Contains(string repo, string ancestor, string descendant)
    {
        if (string.Equals(ancestor, descendant, StringComparison.OrdinalIgnoreCase)) return true;
        if (_ancestry.TryGetValue((repo, ancestor, descendant), out var known)) return known;
        var answer = _git.TryIsAncestor(repo, ancestor, descendant);
        if (answer is { } definite) _ancestry[(repo, ancestor, descendant)] = definite;
        return answer == true;
    }

    /// <summary>
    /// The team member a new run names as responsible. A failed lookup leaves the
    /// run without one rather than refusing the deploy.
    /// </summary>
    private DeployResponsibleMember? Responsible(string project, DeployActor actor)
    {
        if (_responsibleMembers is null) return null;
        try { return _responsibleMembers.Resolve(project, actor); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The responsible team member of a deploy run in {Project} could not be resolved", project);
            return null;
        }
    }

    private static DeploymentRecord NewRun(Release release, DeployEnvironment environment,
        IEnumerable<EnvironmentDeclaration> declarations, string state, string trigger, string requestedBy,
        string? approvedBy, DeployJob? job, DateTime now, IReadOnlyList<ProjectLifecyclePhase>? phases = null,
        bool? guidedFailure = null, string? tenant = null)
    {
        var declaration = declarations.FirstOrDefault(item => item.Id == environment.Id);
        var template = declaration?.Template ?? "container";
        var run = new DeploymentRecord
        {
            Id = job?.Id ?? Guid.NewGuid().ToString("N"), ReleaseId = release.Id, EnvironmentId = environment.Id,
            Tenant = tenant,
            State = state, Trigger = trigger,
            DeployStep = declaration?.SshSteps.FirstOrDefault()?.Step == "static-site"
                ? DeployStepNames.PublishStatic : DeployStepNames.ForTemplate(template),
            NeedsApproval = phases is { Count: > 0 }
                ? StandardLifecyclePolicy.PhaseFor(phases, environment)?.Approval.Count > 0
                : declaration?.Protected ?? StandardLifecyclePolicy.RequiresApproval(environment),
            RequestedBy = requestedBy, ApprovedBy = approvedBy, ApprovedAtUtc = approvedBy is null ? null : now,
            JobId = job?.Id, CreatedAtUtc = now,
            GuidedFailure = guidedFailure ?? declaration?.GuidedFailure ?? false,
            InterventionTimeoutMinutes = declaration?.InterventionTimeoutMinutes ?? 60,
        };
        return run with { Steps = DeploymentStepPlan.Build(run) };
    }

    /// <summary>
    /// A read snapshot: <see cref="SyncLocked"/> plus the running Studio
    /// instance for its source project. Mutations keep using
    /// <see cref="SyncLocked"/>, so they never see, start, or persist an
    /// instance run; the operator scripts own those (AGT-3879).
    /// </summary>
    private Snapshot? ReadLocked(string project) => WithInstance(project, SyncLocked(project));

    private Snapshot? WithInstance(string project, Snapshot? snapshot)
    {
        if (snapshot is null || _instance?.Overlay(project) is not { } overlay) return snapshot;
        var environments = snapshot.Environments
            .Append(overlay.Environment with { Order = snapshot.Environments.Count }).ToArray();
        return new Snapshot(environments, snapshot.RecordList.Concat(overlay.Records).ToArray(),
            snapshot.Runs.Concat(overlay.Runs).ToArray(), snapshot.View, snapshot.RuntimeHealth) { Instance = overlay };
    }

    private static bool IsInstanceRelease(Release release)
        => release.Id.StartsWith(InstanceDeployService.ReleaseIdPrefix, StringComparison.Ordinal);

    /// <summary>The live release is the one whose server switch went through; waiting are the cards integrated after it.</summary>
    private static EnvironmentStatus WithInstance(EnvironmentStatus status, InstanceDeployOverlay? instance)
        => instance is null || status.Environment.Id != instance.Environment.Id ? status : status with
        {
            CurrentRelease = instance.LiveRelease ?? status.CurrentRelease,
            NewerRelease = status.NewerRelease is { } newer && instance.LiveRelease is { } live
                && !EnvironmentStatusProjection.IsNewer(newer, live) ? null : status.NewerRelease,
            CardsSinceLastDeploy = instance.NotLiveYet?.Select(item => item.Key).ToArray() ?? status.CardsSinceLastDeploy,
            // The generic projection calls every failure after the last success
            // uncertain; the instance knows from the server switch what runs.
            ReleaseUncertain = instance.ReleaseUncertain,
            Instance = new(instance.LiveRelease is { } running && instance.LiveSince.TryGetValue(running.Id, out var since)
                    ? since : null,
                instance.LatestRun is { } run
                    ? new(run.Id, run.State, run.Version, run.TargetCommit, run.StartedAtUtc,
                        run.FinishedAtUtc ?? run.LastReportAtUtc, run.FailedStep ?? run.LastStep)
                    : null),
        };

    /// <summary>A card is live once the live release contains one of its commits; it is live since that release went live.</summary>
    private static CardDeploymentView WithInstance(CardDeploymentView view, InstanceDeployOverlay instance, Snapshot snapshot)
        => view with
        {
            Environments = view.Environments.Select(badge =>
            {
                if (badge.EnvironmentId != instance.Environment.Id) return badge;
                if (!instance.LiveCardReleases.TryGetValue(view.CardKey, out var releaseId)
                    || !snapshot.ReleaseById.TryGetValue(releaseId, out var release))
                    return badge with { State = CardDeploymentProjection.NotDeployed, ReleaseId = null, ReleaseVersion = null, AtUtc = null, LiveSinceUtc = null };
                // The overlay names the first live release with the card, so this time does not move.
                var liveSince = instance.LiveSince.GetValueOrDefault(release.Id, release.CreatedAtUtc);
                return badge with
                {
                    State = DeploymentStates.Succeeded, ReleaseId = release.Id, ReleaseVersion = release.Version,
                    AtUtc = liveSince, LiveSinceUtc = liveSince,
                };
            }).ToArray(),
        };

    /// <summary>
    /// The integrated column of the source project lists the cards on the
    /// integration branch after the live commit, in landing order ("integrated,
    /// not live yet"); the instance column waits for the same cards.
    /// </summary>
    private static DeliveryColumnsResponse WithInstance(DeliveryColumnsResponse value, InstanceDeployOverlay? instance)
    {
        if (instance?.LiveRelease is null || instance.NotLiveYet is null) return value;
        var waiting = instance.NotLiveYet.Select(item => new DeliveryColumnCard(item.Key, null, null, false)).ToArray();
        var live = instance.LiveRelease;
        return value with
        {
            Columns = value.Columns.Select(column => column.Id == DeliveryColumnProjection.IntegratedColumnId
                ? column with { Landed = waiting }
                : column.EnvironmentId == instance.Environment.Id
                    ? column with
                    {
                        CurrentRelease = new(live.Id, live.Version, live.Channel, live.CreatedAtUtc),
                        Landed = instance.LiveReleases.Reverse().Take(value.ReleaseDepth)
                            .SelectMany(release => release.CardKeys
                                .Select(key => new DeliveryColumnCard(key, release.Id, release.Version, false)))
                            .DistinctBy(item => item.Key, StringComparer.OrdinalIgnoreCase).ToArray(),
                        Waiting = waiting,
                    }
                    : column).ToArray(),
        };
    }

    /// <summary>
    /// The lanes of the source project follow what the instance runs (AGT-3949),
    /// as its delivery columns do: the instance lane lists the cards the live
    /// commit contains, the newest live release first, and "Waiting for
    /// release" the cards integrated after it, in landing order. Without this
    /// every card integrated before the deploy records began would count as
    /// waiting. Unchanged until the background refresh computed the facts.
    /// </summary>
    private static DeliveryLaneResponse WithInstance(DeliveryLaneResponse value, Snapshot snapshot,
        IReadOnlyDictionary<string, string> titles)
    {
        if (snapshot.Instance is not { LiveRelease: not null, NotLiveYet: { } notLiveYet } instance) return value;
        var live = instance.LiveCardReleases
            .Select(item => (item.Key, Release: snapshot.ReleaseById.GetValueOrDefault(item.Value)))
            .Where(item => item.Release is not null)
            .Select(item => (item.Key, Release: item.Release!,
                Since: instance.LiveSince.GetValueOrDefault(item.Release!.Id, item.Release.CreatedAtUtc)))
            .OrderByDescending(item => item.Since).ThenBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var liveKeys = live.Select(item => item.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A card a declared environment of the same project already runs is not waiting either.
        var placed = value.Lanes.Where(lane => lane.EnvironmentId is not null)
            .SelectMany(lane => lane.Cards).Select(card => card.Key)
            .Concat(liveKeys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return value with
        {
            Lanes = value.Lanes.Select(lane => lane.EnvironmentId is null
                ? lane with
                {
                    Cards = notLiveYet.Where(item => !placed.Contains(item.Key))
                        .Select(item => new DeliveryCard(item.Key,
                            item.Title ?? titles.GetValueOrDefault(item.Key) ?? item.Key, null, null)).ToArray(),
                }
                : lane.EnvironmentId == instance.Environment.Id
                    ? lane with
                    {
                        Cards = live.Select(item => new DeliveryCard(item.Key,
                            titles.GetValueOrDefault(item.Key) ?? item.Key, item.Release.Version, item.Since)).ToArray(),
                    }
                    : lane with { Cards = lane.Cards.Where(card => !liveKeys.Contains(card.Key)).ToArray() }).ToArray(),
        };
    }

    /// <summary>
    /// AGT-5864: the ids of the Production environments the recorded releases declare; a deploy to any
    /// other environment is not live. Reads the release records only, never the repository.
    /// </summary>
    internal IReadOnlySet<string> ProductionEnvironments(string project)
        => _store.ReadReleaseRecords(project).SelectMany(record => record.Environments)
            .Where(item => item.Kind == "production").Select(item => item.Id).ToHashSet(StringComparer.Ordinal);

    // Delivery reads project current files in memory. Reconciliation writes and
    // failure-card creation belong to the background/mutation paths, never GET.
    private Snapshot? ReadOnlySnapshot(string project)
    {
        var view = _environments.Read(project);
        if (view is null) return null;
        var environments = MapEnvironments(project, view.Environments.Select(item => item.Declaration));
        var records = _store.ReadReleaseRecords(project);
        var result = DeploymentReconciler.Reconcile(new(environments, records, _store.ReadDeployments(project),
            view.Jobs, view.Promotions, _clock.GetUtcNow().UtcDateTime, _classEvidence is not null));
        return new Snapshot(environments, records, result.Deployments, view, _store.ReadRuntimeHealth(project));
    }

    private Snapshot? SyncLocked(string project)
    {
        var view = _environments.Read(project);
        if (view is null) return null;
        var environments = MapEnvironments(project, view.Environments.Select(item => item.Declaration));
        var records = _store.ReadReleaseRecords(project);
        var storedRuns = _store.ReadDeployments(project);
        var result = DeploymentReconciler.Reconcile(new(environments, records, storedRuns,
            view.Jobs, view.Promotions, _clock.GetUtcNow().UtcDateTime, _classEvidence is not null));
        if (result.Changed)
        {
            var known = storedRuns.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            var runs = result.Deployments.Select(item => known.Contains(item.Id) || item.DeployClass is not null
                ? item : StampAdoptedRun(project, item)).ToArray();
            result = result with { Deployments = runs };
            Persist(project, runs, result.Log, result.Audit);
        }
        CreateProductionFailureCards(project, environments, records, result.Deployments);
        var snapshot = new Snapshot(environments, records, result.Deployments, view,
            ObserveRuntimeHealth(project, view, records, result.Deployments));
        foreach (var run in result.Deployments.Where(item => item.InterventionDecision is "abort" or "skip" or "timeout"
                     && DeploymentStates.IsFinished(item.State) && item.JobId is not null))
            if (view.Jobs.FirstOrDefault(item => item.Id == run.JobId) is { GuidedResolved: false })
                _environments.RollbackFailedJob(project, run.JobId!, rollback: run.InterventionDecision != "skip");
        if (_classEvidence is not null && AdvanceProductionPromotions(project, snapshot))
            return SyncLocked(project);
        foreach (var record in records.Where(item => item.Lifecycle.Count > 1))
        {
            var integrationPhase = StandardLifecyclePolicy.IntegrationPhase(record.Lifecycle, environments);
            foreach (var phase in record.Lifecycle.Where(item => item != integrationPhase
                         && item.Automatic && item.Approval.Count == 0))
            {
                var environment = environments.FirstOrDefault(item => StandardLifecyclePolicy.Names(phase.Phase, item));
                if (environment is null || _classEvidence is not null && environment.Kind == EnvironmentKinds.Production
                    || result.Deployments.Any(item => item.ReleaseId == record.Release.Id
                        && item.EnvironmentId == environment.Id)) continue;
                if (phase.Requires is { } required && !environments.Any(item => StandardLifecyclePolicy.Names(required, item)
                        && EnvironmentStatusProjection.SucceededIn(snapshot.Deployments(project), record.Release.Id, item.Id)))
                    continue;
                if (Start(project, snapshot, record, environment, DeployIntent.Deploy, false,
                        new DeployActor("lifecycle", true)).Kind == DeployOutcomeKind.Ok)
                    return SyncLocked(project);
            }
        }
        return snapshot;
    }

    private DeploymentRecord StampAdoptedRun(string project, DeploymentRecord run)
    {
        var responsible = Responsible(project, new DeployActor(run.RequestedBy ?? DeploymentReconciler.LifecycleActor, false));
        return run with
        {
            DeployClass = SettingsFor(project).DeployClass,
            ResponsibleMemberId = responsible?.Id, ResponsibleMemberName = responsible?.Name,
        };
    }

    private bool AdvanceProductionPromotions(string project, Snapshot snapshot)
    {
        var settings = SettingsFor(project);
        var actor = new DeployActor(DeploymentReconciler.LifecycleActor, false);
        if (settings.DeployClass is DeployClasses.K1 or DeployClasses.K3)
        {
            // The latest release is eligible directly after its green check, even
            // when the project declares no Stage environment. A quick release goes live only through its card.
            var record = snapshot.RecordList.LastOrDefault(item => item.Release.Quick is null);
            var environment = snapshot.Environments.FirstOrDefault(item => item.Kind == EnvironmentKinds.Production);
            if (record is null || environment is null || snapshot.Runs.Any(item => item.EnvironmentId == environment.Id
                    && item.Tenant is null && item.ReleaseId == record.Release.Id))
                return false;
            var promotion = snapshot.View.Promotions.LastOrDefault(item => item.ReleaseId == record.Release.Id
                && item.ProductionId == environment.Id && item.Status == "pending");
            return Start(project, snapshot, record, environment, DeployIntent.Deploy, false, actor,
                stageHealthyAtUtc: promotion?.StageHealthyAt, reconciling: true).Kind == DeployOutcomeKind.Ok;
        }

        foreach (var promotion in snapshot.View.Promotions.Where(item => item.Status == "pending")
                     .OrderByDescending(item => item.StageHealthyAt).DistinctBy(item => item.ProductionId))
        {
            if (promotion.ReleaseId is not { } id || !snapshot.Records.TryGetValue(id, out var record)) continue;
            var environment = snapshot.Environments.FirstOrDefault(item => item.Id == promotion.ProductionId);
            if (environment is null || snapshot.Runs.Any(item => item.EnvironmentId == environment.Id
                    && item.Tenant is null && item.ReleaseId == id
                    && (DeploymentStates.IsActive(item.State) || item.CreatedAtUtc >= promotion.StageHealthyAt)))
                continue;
            if (Start(project, snapshot, record, environment, DeployIntent.Deploy, false, actor,
                    stageHealthyAtUtc: promotion.StageHealthyAt, reconciling: true).Kind == DeployOutcomeKind.Ok)
                return true;
        }
        return false;
    }

    private static readonly HashSet<string> CrashEvents = new(StringComparer.Ordinal) { "crash-loop", "crash-rollback" };

    /// <summary>
    /// F13: records in the runtime health ledger what the health checks and
    /// the deploy hosts report now, so a release keeps its incident after
    /// the next one replaced it in the environment.
    /// </summary>
    private IReadOnlyList<ReleaseRuntimeHealthRecord> ObserveRuntimeHealth(string project, ProjectEnvironmentsResponse view,
        IReadOnlyList<ReleaseRecord> records, IReadOnlyList<DeploymentRecord> runs)
    {
        var existing = _store.ReadRuntimeHealth(project);
        AgentStudio.Projects.ProjectHealthState? checks = null;
        try { checks = _health?.Load(project); }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Cannot read the health-check state of {Project} for release runtime health", project);
        }
        var observations = view.Environments.Select(environment =>
        {
            var id = environment.Declaration.Id;
            var prefix = AgentStudio.Projects.HealthCheckStore.Key(id, "");
            var states = checks?.Checks.Where(item => item.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(item => item.Value).ToArray() ?? [];
            var incidents = states.SelectMany(state => new[] { state.OpenIncident, state.LastIncident })
                .OfType<AgentStudio.Projects.HealthIncident>()
                .Select(item => new RuntimeIncidentObservation(ReleaseRuntimeHealthPolicy.HealthCheckSource,
                    item.StartedAt.UtcDateTime, $"health check {item.CheckId}: {item.FirstError}"))
                .Concat((environment.Observed?.Events ?? []).Where(item => CrashEvents.Contains(item.Kind)
                        && item.Artifact is not null)
                    .Select(item => new RuntimeIncidentObservation(ReleaseRuntimeHealthPolicy.CrashLoopSource,
                        item.At, $"the host reported {item.Kind}", item.Artifact)))
                .ToArray();
            var healthy = states.Length > 0 && states.All(state => state.OpenIncident is null)
                ? states.Where(state => state.LastSample is { Ok: true }).Select(state => state.LastSample!.At.UtcDateTime)
                    .DefaultIfEmpty().Max() : default;
            return new RuntimeHealthObservation(id, incidents, healthy == default ? null : healthy);
        }).ToArray();
        var releaseById = records.ToDictionary(item => item.Release.Id, item => item.Release, StringComparer.Ordinal);
        var (observed, changed) = ReleaseRuntimeHealthPolicy.Observe(existing,
            runs.Select(item => ToContract(project, item)).ToArray(), releaseById, observations);
        if (changed) _store.SaveRuntimeHealth(project, observed);
        return observed;
    }

    /// <summary>
    /// Creates one backlog bug card per failed Production run, worded by
    /// <see cref="ProductionFailureCard"/>. Each run is
    /// handled once per process: storage is read only when a run first fails,
    /// and the stable card id keeps a restart from creating a duplicate.
    /// </summary>
    private void CreateProductionFailureCards(string project, IReadOnlyList<DeployEnvironment> environments,
        IReadOnlyList<ReleaseRecord> records, IReadOnlyList<DeploymentRecord> runs)
    {
        var production = environments.Where(item => item.Kind == EnvironmentKinds.Production)
            .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var pending = runs.Where(item => ProductionFailureCard.Failed(item)
                && production.Contains(item.EnvironmentId)
                && !_failureCardsHandled.Contains(project + "/" + item.Id))
            .ToArray();
        if (pending.Length == 0) return;
        foreach (var run in pending) _failureCardsHandled.Add(project + "/" + run.Id);
        var watchPath = _scanner.GetWatchPaths()
            .FirstOrDefault(item => string.Equals(item.Name, project, StringComparison.OrdinalIgnoreCase))?.Path;
        if (_mutations is null || watchPath is null)
        {
            _logger.LogWarning("Cannot create Production failure cards for {Project} deployments {DeploymentIds}: "
                + "task mutations or the project watch path are unavailable", project,
                string.Join(", ", pending.Select(item => item.Id)));
            return;
        }
        // The published task index can lag a new card. Read storage once so a
        // restart cannot mint a duplicate for a run that already has its card.
        var existing = _scanner.ScanWatchPathRaw(watchPath)
            .Select(item => item.Id)
            .ToHashSet(StringComparer.Ordinal);
        var releases = records.Select(item => item.Release).ToArray();
        foreach (var run in pending.Where(item => !existing.Contains(FailureCardId(item.Id))))
        {
            if (records.All(item => item.Release.Id != run.ReleaseId)) continue;
            var excerpt = string.Join("\n", _store.ReadLog(project, run.Id).TakeLast(5)
                .Select(item => $"- {item.Step}: {item.Message}"));
            var card = ProductionFailureCard.Build(project, run, runs, releases, excerpt);
            try
            {
                var cardId = _mutations.CreateJob(card.Brief.Apply(new AgentStudio.Shared.CreateTaskRequest
                {
                    Id = FailureCardId(run.Id),
                    Title = card.Title,
                    WatchPath = watchPath,
                    TargetState = TaskStates.Backlog,
                    TaskType = TaskTypes.Bug,
                    Tags = ["production-deployment"],
                    CreationSource = "deployment",
                    CreatedBy = "system",
                }));
                if (cardId is null)
                    _logger.LogWarning("Could not create Production failure card for deployment {DeploymentId}", run.Id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // A transient storage failure retries on the next reconciliation.
                _failureCardsHandled.Remove(project + "/" + run.Id);
                _logger.LogWarning(ex, "Could not create Production failure card for deployment {DeploymentId}", run.Id);
            }
        }
    }

    private static string FailureCardId(string deploymentId) => ProductionFailureCard.CardId(deploymentId);

    private void Persist(string project, IReadOnlyList<DeploymentRecord> runs,
        IReadOnlyList<DeploymentLogEntry> log, IReadOnlyList<DeployAuditEntry> audit)
    {
        var before = _store.ReadDeployments(project).ToDictionary(item => item.Id, StringComparer.Ordinal);
        var linkedRuns = runs.Select(run =>
        {
            if (run.IncidentId is not null) return run;
            if (before.TryGetValue(run.Id, out var stored))
                return run with { IncidentId = stored.IncidentId, IncidentCardId = stored.IncidentCardId };
            var incident = _incidentActions?.At(project, run.EnvironmentId, run.CreatedAtUtc);
            return run with { IncidentId = incident?.IncidentId, IncidentCardId = incident?.CardId };
        }).ToArray();
        _store.AppendLog(project, log);
        _store.AppendAudit(project, audit);
        if (_deployRecords is not null)
        {
            var releases = _store.ReadReleases(project).ToDictionary(item => item.Id, StringComparer.Ordinal);
            foreach (var run in linkedRuns.Where(item => item.StartedAtUtc is not null && item.FinishedAtUtc is not null
                && DeploymentStates.IsFinished(item.State)
                && (!before.TryGetValue(item.Id, out var previous) || previous.State != item.State || previous.FinishedAtUtc != item.FinishedAtUtc)))
            {
                if (!releases.TryGetValue(run.ReleaseId, out var release)) continue;
                var prior = before.Values.Where(item => item.EnvironmentId == run.EnvironmentId
                    && item.State == DeploymentStates.Succeeded && item.FinishedAtUtc < run.StartedAtUtc)
                    .OrderBy(item => item.FinishedAtUtc).LastOrDefault();
                _deployRecords.RecordFinished(new DeployRecordReport
                {
                    Id = run.Id, Project = project, EnvironmentId = run.EnvironmentId,
                    StartedAtUtc = run.CreatedAtUtc, EndedAtUtc = run.FinishedAtUtc,
                    FromCommit = prior is null ? null : releases.GetValueOrDefault(prior.ReleaseId)?.CommitSha,
                    ToCommit = release.CommitSha, Version = release.Version,
                    Outcome = run.State == DeploymentStates.Succeeded
                        && run.Trigger is DeploymentTriggers.Rollback or DeploymentTriggers.AutomaticRollback
                        ? "rolled-back" : run.State == DeploymentStates.Cancelled ? "failed" : run.State,
                    Responsible = run.ResponsibleMemberName ?? run.ResponsibleMemberId ?? run.RequestedBy,
                    Steps = run.Steps.Select(step => new DeployRecordStep(step.Name, step.StartedAtUtc,
                        step.FinishedAtUtc, step.State is "succeeded" or "failed" or "running" ? step.State : "skipped")).ToArray(),
                }, run.RequestedBy ?? "studio");
            }
        }
        _store.SaveDeployments(project, linkedRuns);
        var changedLinkedRuns = linkedRuns.Where(item => item.IncidentId is not null
            && (!before.TryGetValue(item.Id, out var previous) || previous.State != item.State)).ToArray();
        if (changedLinkedRuns.Length > 0)
        {
            var releases = _store.ReadReleases(project).ToDictionary(item => item.Id, StringComparer.Ordinal);
            foreach (var run in changedLinkedRuns)
                _incidentActions?.Report(project, run.IncidentCardId, run.IncidentId, run.Id,
                    run.Trigger, run.RequestedBy ?? "deploy-host",
                    releases.GetValueOrDefault(run.ReleaseId)?.Version ?? run.ReleaseId, run.State);
        }
        foreach (var entry in audit)
            _logger.LogInformation("Deploy audit {Project} {Action} by {Actor}: {Detail}",
                project, entry.Action, entry.Actor, entry.Detail);
    }

    private static string ShortSha(string commit) => commit.Length > 7 ? commit[..7] : commit;

    private sealed class Snapshot(IReadOnlyList<DeployEnvironment> environments, IReadOnlyList<ReleaseRecord> records,
        IReadOnlyList<DeploymentRecord> runs, ProjectEnvironmentsResponse view,
        IReadOnlyList<ReleaseRuntimeHealthRecord> runtimeHealth)
    {
        public IReadOnlyList<ReleaseRuntimeHealthRecord> RuntimeHealth { get; } = runtimeHealth;
        public IReadOnlyList<DeployEnvironment> Environments { get; } = environments;
        public IReadOnlyDictionary<string, ReleaseRecord> Records { get; } =
            records.ToDictionary(item => item.Release.Id, StringComparer.Ordinal);
        public IReadOnlyList<Release> Releases { get; } = records.Select(item => item.Release).ToArray();
        public IReadOnlyDictionary<string, Release> ReleaseById { get; } =
            records.ToDictionary(item => item.Release.Id, item => item.Release, StringComparer.Ordinal);
        public IReadOnlyList<DeploymentRecord> Runs { get; } = runs;
        public ProjectEnvironmentsResponse View { get; } = view;
        /// <summary>The running Studio instance when this is its source project (AGT-3879); read paths only.</summary>
        public InstanceDeployOverlay? Instance { get; init; }
        public IReadOnlyList<ReleaseRecord> RecordList { get; } = records;
        public IReadOnlyList<Deployment> Deployments(string project) => Runs.Select(item => ToContract(project, item)).ToArray();
    }

    public static Deployment ToContract(string project, DeploymentRecord run)
        => new(run.Id, run.ReleaseId, run.EnvironmentId, run.State, run.StartedAtUtc, run.FinishedAtUtc, run.ApprovedBy,
            run.Steps.Select(step => new DeploymentStep(step.Name, step.State, step.StartedAtUtc, step.FinishedAtUtc,
                $"/api/projects/{Uri.EscapeDataString(project)}/deploy/deployments/{run.Id}/log?step={step.Name}")).ToArray(),
            run.Trigger, run.RequestedBy, run.CreatedAtUtc, run.InterventionExpiresAtUtc, run.FailedStep,
            run.InterventionDecidedBy, run.InterventionDecision)
        {
            Tenant = run.Tenant, ResponsibleMemberId = run.ResponsibleMemberId, ResponsibleMemberName = run.ResponsibleMemberName,
            DeployClass = run.DeployClass, ApprovedAtUtc = run.ApprovedAtUtc,
            AutomaticApproval = run.AutomaticApproval, ApprovalRequest = run.ApprovalRequest,
            DeployedHostnames = run.DeployedHostnames, ReleaseChecks = run.ReleaseChecks,
        };
}
