using AgentStudio.Magazine;
using System.Globalization;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using CreateTaskRequest = AgentStudio.Shared.CreateTaskRequest;
using StatusCommandSummary = AgentStudio.TaskServer.Contracts.StatusCommandSummary;

namespace AgentStudio.Tasks;

/// <summary>
/// Field-level writes against an existing job: the per-field setters
/// (model, cli-type, title, useOwnSession, commit, contextUsage),
/// editing of <c>prompt.md</c>, the create-job flow that mints a new
/// job folder, the binary attachment uploader, and the
/// continuation-note appender that records user follow-ups into
/// <c>prompt.md</c>.
///
/// Pattern: every public method does <see cref="TaskScannerService.FindJob"/>
/// → <see cref="TaskJsonFile.UpdateField"/>. Splitting this out of the
/// scanner keeps the read surface focused on read and makes the write
/// surface easy to grep when a "where do we touch this field" question
/// comes up.
/// </summary>
public partial class TaskMutationService
{
    private readonly TaskScannerService _scanner;
    private readonly ClientIdentityStore _clients;
    private readonly ProjectRegistry _projectRegistry;
    private readonly TaskChangeNotifier _notifier;
    private readonly ILogger<TaskMutationService> _logger;
    // ADR-0049: optional unified-timeline writer. Production DI supplies it;
    // tests that construct TaskMutationService directly may pass null and
    // simply skip the timeline event.
    private readonly TimelineLog? _timeline;
    private readonly BriefCheckEntry? _briefCheck;
    private readonly OrchestratorLog? _activityFeed;
    private readonly GitService? _git;
    // Lane mutex: serialise the slug-uniqueness check + folder create in
    // CreateJob with the other lane writers (move/archive/delete) so two
    // concurrent creates cannot pick the same dedupe suffix and land two
    // folders on the same slug. Optional so test fixtures that build the
    // service directly keep compiling; the NullSingleton still serialises.
    private readonly LaneMutexRegistry _laneMutex;
    private readonly ConcurrentDictionary<string, HashSet<string>> _reservedJobIds =
        new(FileSystemPathComparer.Instance);
    private readonly Lock _createIdentityLock = new();
    private readonly Dictionary<string, int> _lastCreateOrder = new(FileSystemPathComparer.Instance);

    /// <summary>
    /// Injectable durability boundary for task metadata writes.
    /// </summary>
    private readonly IAtomicJsonFileWriter? _keyFileWriter;
    private readonly bool _guardedDelivery;
    private readonly AgentStudio.Projects.ProjectSettingsService? _dispatchSettings;

    public TaskMutationService(TaskScannerService scanner, ClientIdentityStore clients, ProjectRegistry projectRegistry, TaskChangeNotifier notifier, ILogger<TaskMutationService> logger, TimelineLog? timeline = null, LaneMutexRegistry? laneMutex = null, GitService? git = null, IAtomicJsonFileWriter? fileWriter = null, OrchestratorLog? activityFeed = null, IConfiguration? configuration = null, AgentStudio.Projects.ProjectSettingsService? dispatchSettings = null, AttemptAuthorityService? routingAuthority = null, PickupLockFile? pickupLocks = null, BriefCheckEntry? briefCheck = null)
    {
        _briefCheck = briefCheck;
        _dispatchSettings = dispatchSettings;
        _routingAuthority = routingAuthority;
        _pickupLocks = pickupLocks;
        _scanner = scanner;
        _clients = clients;
        _projectRegistry = projectRegistry;
        _notifier = notifier;
        _logger = logger;
        _timeline = timeline;
        _activityFeed = activityFeed;
        _laneMutex = laneMutex ?? LaneMutexRegistry.NullSingleton;
        _git = git;
        _keyFileWriter = fileWriter;
        _guardedDelivery = configuration?.GetValue("DeliveryChain:Guarded", true) ?? false;
    }

    /// <summary>
    /// Cycle 2: every public mutation that writes to disk routes its
    /// success return through this helper so the in-memory snapshot is
    /// invalidated synchronously. Without this, a POST-then-GET sequence
    /// (e.g. SetJobTitle then refresh) could see the pre-write snapshot
    /// for up to 250 ms (the FileSystemWatcher debounce window).
    /// Also publishes a typed <c>jobUpdated</c> event to
    /// <see cref="TaskChangeNotifier"/> so the SignalR hub can push the
    /// change to connected clients without waiting for the next poll.
    /// </summary>
    private bool Updated(TaskInfo info)
    {
        _scanner.InvalidateCache(changedPath: Path.Combine(info.FolderPath, "task.json"));
        _scanner.PublishCoreFromFolder(info.FolderPath, info.WatchPath, info.ProjectName, info.State);
        _notifier.PublishUpdated(info.ProjectName, info.Id, info.WatchPath);
        return true;
    }

    /// <summary>
    /// Folder-only invalidation for the internal helpers
    /// (<see cref="SetJobCommitOnFolder"/>, <see cref="AppendJobCommitOnFolder"/>,
    /// <see cref="SetJobLastProgressAt"/>, <see cref="SetJobPhase"/>) whose
    /// callers do not always have a <see cref="TaskInfo"/> in hand. Skips the
    /// SignalR push: those code paths are either user-invisible heartbeats
    /// (<c>lastProgressAt</c>), or land on a job that the user-facing
    /// surface (Move, CreateJob) is about to push for separately.
    /// </summary>
    private bool Updated(string folderPath)
    {
        _scanner.InvalidateCache(changedPath: Path.Combine(folderPath, "task.json"));
        _scanner.PublishCoreFromKnownFolder(folderPath);
        return true;
    }

    // Routing edits do not change task identity, lane, or references. Publish
    // the durable card into both resident projections without invalidating the
    // entire workspace snapshot and making the next lookup rescan every card.
    private bool RoutingUpdated(TaskInfo info)
    {
        using (TaskSwitchTrace.Span("mutation.publish"))
            _scanner.PublishRoutingFromFolder(info.FolderPath, info.WatchPath, info.ProjectName, info.State);
        _notifier.PublishUpdated(info.ProjectName, info.Id, info.WatchPath);
        return true;
    }

    public bool ApplyProjectModelMigration(string jobId, ModelMigrationEntry migration, string watchPath)
        => WriteJobModel(jobId, migration.To, watchPath, "preference", migration.ThinkingLevel, migration);

    public bool SetJobModel(string jobId, string? model, string? watchPath = null, string pinMode = "preference",
        string? thinkingLevel = null)
        => WriteJobModel(jobId, model, watchPath, pinMode, thinkingLevel, null);

    private bool WriteJobModel(string jobId, string? model, string? watchPath, string pinMode,
        string? thinkingLevel, ModelMigrationEntry? migration)
    {
        TaskInfo? info;
        using (TaskSwitchTrace.Span("mutation.lookup")) info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        return WithUnclaimedRoutingCard(info, current =>
        {
            info = current;
            if (migration is not null)
            {
                if (!ModelMigrationPolicy.AppliesToCardOnProjectAcceptance(
                        migration, info.State, info.ModelExplicit, info.Model)) return false;
                pinMode = info.PinMode;
            }
            var previousModel = ModelMetadataRegistry.NormalizeForCli(info.CliType, info.Model);
            var normalizedModel = ModelMetadataRegistry.NormalizeForCli(info.CliType, model);
            var explicitEffort = !string.IsNullOrWhiteSpace(thinkingLevel);
            var fields = new Dictionary<string, object>
            {
                ["model"] = normalizedModel ?? "",
                ["modelExplicit"] = !string.IsNullOrWhiteSpace(model),
                ["pinMode"] = pinMode,
                ["thinkingLevel"] = ModelMetadataRegistry.ResolveThinkingLevel(
                    info.CliType, normalizedModel, explicitEffort ? thinkingLevel : info.ThinkingLevel) ?? "",
            };
            if (explicitEffort) fields["thinkingLevelExplicit"] = true;
            using (TaskSwitchTrace.Span("mutation.write"))
                if (!WriteRoutingFields(info, fields)) return false;
            AppendModelChangeMarker(info, previousModel, normalizedModel);
            return RoutingUpdated(info);
        });
    }

    /// <summary>
    /// Record an operator model switch as a <c>[taskboard] Model changed</c>
    /// line on the <c>[system]</c> stream of <c>logs/cli-output.log</c> so the
    /// conversation projection can surface it as a "Model changed: X → Y"
    /// notice in the chat. Only writes when the normalized model actually
    /// changed and the job already has a conversation log to annotate — a
    /// pre-run config tweak on a never-run job has no chat to mark. Mirrors the
    /// text line format the CLI-output parser consumes
    /// (<c>[HH:mm:ss.fff] [system] …</c>); failures are swallowed so a log
    /// write can never fail the model PUT.
    /// </summary>
    private void AppendModelChangeMarker(TaskInfo info, string? previousModel, string? newModel)
    {
        // Compare canonical ids so older persisted aliases cannot produce a
        // phantom "Model changed" notice. The human spelling is displayed.
        if (string.Equals(
                ModelMetadataRegistry.NormalizeId(previousModel),
                ModelMetadataRegistry.NormalizeId(newModel),
                StringComparison.OrdinalIgnoreCase)) return;

        var from = string.IsNullOrWhiteSpace(previousModel) ? "default" : previousModel;
        var to = string.IsNullOrWhiteSpace(newModel) ? "default" : newModel;

        try
        {
            var logPath = TaskPaths.CliOutputLog(info.FolderPath);
            // Only annotate an existing conversation; skip when the job never ran.
            if (!File.Exists(logPath) || new FileInfo(logPath).Length == 0) return;

            var ts = DateTime.UtcNow.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
            var line = $"[{ts}] [system] [taskboard] Model changed from={from} to={to}";
            CliOutputLogFile.Append(logPath, line);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to record model-change marker in CLI log for {JobId}", info.Id);
        }
    }

    public bool SetJobThinkingLevel(string jobId, string? thinkingLevel, string? watchPath = null, string pinMode = "preference")
    {
        TaskInfo? info;
        using (TaskSwitchTrace.Span("mutation.lookup")) info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        return WithUnclaimedRoutingCard(info, current =>
        {
            info = current;
            var normalized = ModelMetadataRegistry.ResolveThinkingLevel(info.CliType, info.Model, thinkingLevel);
            using (TaskSwitchTrace.Span("mutation.write"))
                if (!WriteRoutingFields(info, new Dictionary<string, object>
                    {
                        ["thinkingLevel"] = normalized ?? "",
                        ["thinkingLevelExplicit"] = !string.IsNullOrWhiteSpace(thinkingLevel),
                        ["pinMode"] = pinMode,
                    })) return false;
            return RoutingUpdated(info);
        });
    }

    public bool SetJobCliType(string jobId, string cliType, string? watchPath = null, string pinMode = "preference", bool? useOwnSession = null)
    {
        TaskInfo? info;
        using (TaskSwitchTrace.Span("mutation.lookup")) info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        return WithUnclaimedRoutingCard(info, current =>
        {
            info = current;
            var normalized = CliTypes.Normalize(cliType);
            var normalizedModel = ModelMetadataRegistry.NormalizeForCli(normalized, info.Model);
            var fields = new Dictionary<string, object>
            {
                ["cliType"] = normalized,
                ["pinMode"] = pinMode,
                ["model"] = normalizedModel ?? "",
                ["thinkingLevel"] = ModelMetadataRegistry.ResolveThinkingLevel(normalized, normalizedModel, info.ThinkingLevel) ?? "",
                ["agent"] = normalized,
            };
            // Keep the parallel `agent` field in lockstep with `cliType`. The two
            // were originally meant to address different layers (which CLI vs.
            // which logical agent) but every supported CLI maps 1:1 to one agent
            // value, and the kanban card's text label reads `agent` while the
            // icon reads `cliType`. A mass-flip of cliType without syncing agent
            // produced cards showing "claude" with the Codex icon on 2026-05-12
            // (see job bug-clitype-and-agent-fields-drift-on-mass-flip).
            // Switching CLI invalidates the previous session - clear it so the next run mints a new one.
            if (!string.Equals(normalized, info.CliType, StringComparison.OrdinalIgnoreCase))
                fields["sessionName"] = "";
            if (useOwnSession.HasValue) fields["useOwnSession"] = useOwnSession.Value;
            using (TaskSwitchTrace.Span("mutation.write"))
                if (!WriteRoutingFields(info, fields)) return false;
            return RoutingUpdated(info);
        });
    }

    private TaskInfo? ReadCurrentRoutingCard(TaskInfo known)
    {
        using var span = TaskSwitchTrace.Span("mutation.read-current");
        // The preceding routing writer publishes before releasing this same
        // file lock. Its resident fact is therefore the newest routing input
        // without a second folder scan on the common path. A fact whose
        // task.json stamp no longer matches the disk missed a write (an
        // external writer, or a publication that has not landed yet) and
        // would normalize the new value against the old CLI (AGT-3723).
        var published = _scanner.FindPublishedJob(known.Id, known.WatchPath);
        if (published is not null && FileSystemPathComparer.Instance.Equals(
                published.FolderPath, known.FolderPath)
            && MatchesTaskJson(published)) return published;
        return _scanner.ScanJobFolder(known.FolderPath,
            new WatchPathEntry { Name = known.ProjectName, Path = known.WatchPath },
            known.State, bypassMemo: true);
    }

    private static bool MatchesTaskJson(TaskInfo info) =>
        info.TaskJsonLength >= 0
        && TaskCoreSourceStamp.Read(Path.Combine(info.FolderPath, "task.json"))
            == new TaskCoreSourceStamp(info.TaskJsonLength, info.TaskJsonWriteTicks);

    private static IDisposable AcquireRoutingLock(string folder)
    {
        var gate = TaskJsonFile.SyncRoot(folder);
        using (TaskSwitchTrace.Span("mutation.lock")) Monitor.Enter(gate);
        return new RoutingLockLease(gate);
    }

    private sealed class RoutingLockLease(object gate) : IDisposable
    {
        public void Dispose() => Monitor.Exit(gate);
    }

    public bool SetJobUseOwnSession(string jobId, bool useOwn, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        return info is not null && WithUnclaimedRoutingCard(info, current =>
            WriteRoutingFields(current, new() { ["useOwnSession"] = useOwn }) && Updated(current));
    }

    public bool SetJobCommit(string jobId, TaskCommitInfo commit, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        return AppendJobCommitOnFolder(info.FolderPath, commit);
    }

    public bool SetJobCommitOnFolder(string folderPath, TaskCommitInfo commit)
    {
        if (!Directory.Exists(folderPath)) return false;
        return AppendJobCommitOnFolder(folderPath, commit);
    }

    /// <summary>
    /// Append a new commit to the task's commit chain in <c>task.json</c>.
    /// Existing entries are preserved (oldest -&gt; newest); the singular
    /// legacy <c>commit</c> field is also updated to mirror the newest
    /// entry so consumers that still read the old shape see the latest
    /// commit, not a stale first one. Dedupes by SHA so a re-stamp from
    /// the same SHA does not bloat the chain - in that case we replace
    /// the existing entry in place to refresh metadata
    /// (file count, message, timestamp) without re-ordering.
    ///
    /// <para>
    /// Tasks regularly produce more than one commit across iterations:
    /// continue-mode adds a follow-up, crash-recovery leaves a recovery
    /// commit plus a follow-up, operator-driven steers ("change this and
    /// continue") often add a separate commit. Each of those goes
    /// through this method so the detail view can render the full chain.
    /// </para>
    /// </summary>
    public bool AppendJobCommitOnFolder(string folderPath, TaskCommitInfo commit)
    {
        var metadata = PrepareCommitMetadata(folderPath, [commit]);
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            if (!Directory.Exists(folderPath)) return false;
            var jobJsonPath = Path.Combine(folderPath, "task.json");
            if (!File.Exists(jobJsonPath)) return false;
            try
            {
                var json = File.ReadAllText(jobJsonPath);
                var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, TaskJsonFile.ReadOpts)
                          ?? new Dictionary<string, JsonElement>();

                var chain = new List<TaskCommitInfo>();
                if (doc.TryGetValue("commits", out var commitsEl) && commitsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in commitsEl.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var parsed = JsonSerializer.Deserialize<TaskCommitInfo>(item.GetRawText(), TaskJsonFile.ReadOpts);
                        if (parsed != null && !string.IsNullOrWhiteSpace(parsed.Sha)) chain.Add(parsed);
                    }
                }
                else if (doc.TryGetValue("commit", out var legacyEl) && legacyEl.ValueKind == JsonValueKind.Object)
                {
                    var parsed = JsonSerializer.Deserialize<TaskCommitInfo>(legacyEl.GetRawText(), TaskJsonFile.ReadOpts);
                    if (parsed != null && !string.IsNullOrWhiteSpace(parsed.Sha)) chain.Add(parsed);
                }

                var existingIdx = chain.FindIndex(c => string.Equals(c.Sha, commit.Sha, StringComparison.OrdinalIgnoreCase));
                if (existingIdx >= 0)
                {
                    chain[existingIdx] = commit with
                    {
                        Branch = chain[existingIdx].Branch ?? commit.Branch,
                        Repository = chain[existingIdx].Repository ?? commit.Repository,
                        RunAttemptId = chain[existingIdx].RunAttemptId ?? commit.RunAttemptId,
                        RunnerId = chain[existingIdx].RunnerId ?? commit.RunnerId,
                        ResultSha = chain[existingIdx].ResultSha ?? commit.ResultSha,
                        Attribution = chain[existingIdx].Attribution ?? commit.Attribution,
                        Confidence = chain[existingIdx].Confidence ?? commit.Confidence,
                        PushStatus = chain[existingIdx].PushStatus,
                        PushAttempts = chain[existingIdx].PushAttempts,
                        PushNextRetryAtUtc = chain[existingIdx].PushNextRetryAtUtc,
                        PushError = chain[existingIdx].PushError,
                        DeliveryGeneration = chain[existingIdx].DeliveryGeneration ?? commit.DeliveryGeneration,
                        DeliveryAttemptId = chain[existingIdx].DeliveryAttemptId ?? commit.DeliveryAttemptId,
                        DeliveryRef = chain[existingIdx].DeliveryRef ?? commit.DeliveryRef,
                        IntegrationRule = chain[existingIdx].IntegrationRule ?? commit.IntegrationRule,
                        SupersededBySha = chain[existingIdx].SupersededBySha
                            ?? commit.SupersededBySha,
                        SupersededByAttempt = chain[existingIdx].SupersededByAttempt
                            ?? commit.SupersededByAttempt,
                    };
                }
                else chain.Add(commit);

                return WriteCommitState(folderPath, ApplyCommitMetadata(chain, metadata));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to append commit to {Folder}", folderPath);
                return false;
            }
        }
    }

    /// <summary>
    /// Persist the result of the deterministic commit-attribution post-step
    /// (ADR "Commit-Attribution-Regel"): a replace-all write of the
    /// <c>commits</c> chain (now carrying attribution + confidence). The
    /// singular legacy <c>commit</c> field is kept pointing at the newest
    /// attributed entry so old readers still see the latest commit. Idempotent:
    /// re-running with the same git state rewrites identical content.
    /// </summary>
    public bool SetCommitAttributionOnFolder(
        string folderPath,
        IReadOnlyList<TaskCommitInfo> attributed)
    {
        var metadata = PrepareCommitMetadata(folderPath, attributed);
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            if (!Directory.Exists(folderPath)) return false;
            var persisted = ReadPersistedCommitChain(folderPath);
            if (persisted is null) return false;
            var producerBySha = persisted
                .Where(commit => !string.IsNullOrWhiteSpace(commit.Sha))
                .GroupBy(commit => commit.Sha, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            var ordered = attributed
                .Where(c => !string.IsNullOrWhiteSpace(c.Sha))
                .Select(commit =>
                {
                    if (!producerBySha.TryGetValue(commit.Sha, out var producer)) return commit;
                    return commit with
                    {
                        Branch = producer.Branch ?? commit.Branch,
                        Repository = producer.Repository ?? commit.Repository,
                        RunAttemptId = producer.RunAttemptId ?? commit.RunAttemptId,
                        RunnerId = producer.RunnerId ?? commit.RunnerId,
                        ResultSha = producer.ResultSha ?? commit.ResultSha,
                        DeliveryGeneration = producer.DeliveryGeneration ?? commit.DeliveryGeneration,
                        DeliveryAttemptId = producer.DeliveryAttemptId ?? commit.DeliveryAttemptId,
                        DeliveryRef = producer.DeliveryRef ?? commit.DeliveryRef,
                        Attribution = commit.Attribution ?? producer.Attribution,
                        Confidence = commit.Confidence ?? producer.Confidence,
                        PushStatus = producer.PushStatus,
                        PushAttempts = producer.PushAttempts,
                        PushNextRetryAtUtc = producer.PushNextRetryAtUtc,
                        PushError = producer.PushError,
                        IntegrationRule = producer.IntegrationRule ?? commit.IntegrationRule,
                        SupersededBySha = producer.SupersededBySha ?? commit.SupersededBySha,
                        SupersededByAttempt = producer.SupersededByAttempt ?? commit.SupersededByAttempt,
                    };
                })
                .OrderBy(c => c.At)
                .ToList();
            return WriteCommitState(folderPath, ApplyCommitMetadata(ordered, metadata));
        }
    }

    /// <summary>Temporary sibling preference; never replaces an operator's card pin.</summary>
    public bool SetJobPreferencePin(string jobId, string model, string? thinkingLevel,
        DateTime expiresAt, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info is null) return false;
        return TaskJsonFile.UpdateFields(info.FolderPath, new Dictionary<string, object>
        {
            ["preferenceModel"] = model,
            ["preferenceThinkingLevel"] = thinkingLevel!,
            ["preferencePinMode"] = "preference",
            ["preferenceExpiresAt"] = expiresAt,
        }, _logger, _keyFileWriter) && Updated(info);
    }

    public bool SetJobDossier(string jobId, TaskDossier? dossier, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        if (!TaskJsonFile.UpdateField(info.FolderPath, "dossier", dossier!, _logger)) return false;
        return Updated(info);
    }

    /// <summary>
    /// Replaces one generation's attribution from its verified remote delivery
    /// range, then projects <c>commits[]</c> as the SHA-deduplicated union of
    /// every generation. Commits already owned by an earlier generation keep
    /// that producer identity when a continuation delivery inherits them.
    /// An empty value removes only the named generation, so a foreign-commit
    /// rejection cannot erase valid attribution from earlier attempts.
    /// The legacy replacement switch is reserved for the one-time reviewed-card
    /// backfill, whose unscoped entries all came from the generation it repairs.
    /// </summary>
    public bool SetRemoteCommitAttributionOnFolder(
        string folderPath,
        string runAttemptId,
        string runnerId,
        string resultSha,
        IReadOnlyList<TaskCommitInfo> attributed,
        bool replaceUnscopedLegacyAttribution = false,
        ReviewSubjectRecord? restoreEmptyChainFor = null)
    {
        var metadata = PrepareCommitMetadata(folderPath, attributed);
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            if (!Directory.Exists(folderPath)) return false;
            if (string.IsNullOrWhiteSpace(runAttemptId)
                || string.IsNullOrWhiteSpace(runnerId)
                || string.IsNullOrWhiteSpace(resultSha))
            {
                return false;
            }

            var persisted = ReadPersistedCommitChain(folderPath);
            if (persisted is null) return false;
            if (restoreEmptyChainFor is not null
                && (persisted.Count != 0 || attributed.Count == 0
                    || ReviewSubjectStore.Read(folderPath) != restoreEmptyChainFor))
                return false;
            var generationNumber = persisted.FirstOrDefault(commit =>
                string.Equals(commit.DeliveryAttemptId, runAttemptId, StringComparison.OrdinalIgnoreCase))?.DeliveryGeneration
                ?? (persisted.Select(commit => commit.DeliveryGeneration ?? 0).DefaultIfEmpty().Max() + 1);
            var generation = attributed
                .Where(commit => !string.IsNullOrWhiteSpace(commit.Sha))
                .Select(commit =>
                {
                    var previous = persisted.FirstOrDefault(candidate => string.Equals(
                        candidate.Sha, commit.Sha, StringComparison.OrdinalIgnoreCase));
                    var replay = string.Equals(previous?.DeliveryAttemptId, runAttemptId, StringComparison.OrdinalIgnoreCase);
                    return commit with
                    {
                        RunAttemptId = runAttemptId,
                        RunnerId = runnerId,
                        ResultSha = resultSha,
                        DeliveryGeneration = generationNumber,
                        DeliveryAttemptId = runAttemptId,
                        DeliveryRef = commit.Branch,
                        RecoveredAttribution = restoreEmptyChainFor is not null || replay && previous!.RecoveredAttribution,
                        Attribution = commit.Attribution ?? previous?.Attribution,
                        Confidence = commit.Confidence ?? previous?.Confidence,
                        IntegrationRule = replay ? previous?.IntegrationRule : null,
                        SupersededBySha = replay ? previous?.SupersededBySha : commit.SupersededBySha,
                        SupersededByAttempt = replay ? previous?.SupersededByAttempt : commit.SupersededByAttempt,
                        PushStatus = previous is null ? commit.PushStatus : previous.PushStatus,
                        PushAttempts = previous is null ? commit.PushAttempts : previous.PushAttempts,
                        PushNextRetryAtUtc = previous is null ? commit.PushNextRetryAtUtc : previous.PushNextRetryAtUtc,
                        PushError = previous is null ? commit.PushError : previous.PushError,
                    };
                })
                .ToList();

            persisted = persisted.Select(commit => string.Equals(
                    commit.SupersededByAttempt,
                    TaskCommitSupersession.PendingAttempt,
                    StringComparison.Ordinal)
                && !string.Equals(commit.DeliveryAttemptId, runAttemptId, StringComparison.OrdinalIgnoreCase)
                ? commit with { SupersededByAttempt = runAttemptId }
                : commit).ToList();

            var union = new List<TaskCommitInfo>();
            foreach (var commit in persisted)
            {
                if (replaceUnscopedLegacyAttribution
                    && string.IsNullOrWhiteSpace(commit.RunAttemptId))
                {
                    continue;
                }
                if (string.Equals(
                        commit.RunAttemptId,
                        runAttemptId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (union.Any(existing => string.Equals(
                        existing.Sha,
                        commit.Sha,
                        StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                union.Add(commit);
            }
            foreach (var commit in generation)
            {
                // Keep the first producer identity, but record that the current
                // verified delivery includes inherited work too. It must still block
                // if this generation has not reached the integration branch.
                var inherited = union.FindIndex(existing => string.Equals(
                    existing.Sha, commit.Sha, StringComparison.OrdinalIgnoreCase));
                if (inherited >= 0)
                {
                    var replay = string.Equals(union[inherited].DeliveryAttemptId, runAttemptId, StringComparison.OrdinalIgnoreCase);
                    union[inherited] = union[inherited] with
                    {
                        DeliveryGeneration = generationNumber,
                        DeliveryAttemptId = runAttemptId,
                        DeliveryRef = commit.Branch,
                        IntegrationRule = replay ? union[inherited].IntegrationRule : null,
                        // A new verified delivery requires this commit again.
                        // Replaying the same delivery preserves later evidence.
                        SupersededByAttempt = replay ? union[inherited].SupersededByAttempt : null,
                        SupersededBySha = replay ? union[inherited].SupersededBySha : null,
                    };
                    continue;
                }
                union.Add(commit);
            }

            return WriteCommitState(folderPath, ApplyCommitMetadata(union, metadata), allowEmptyReplacement: true);
        }
    }

    /// <summary>
    /// AGT-4812: records on a repaired card the commits of its reviewed
    /// delivery that its linked integration repair carried. The caller passes
    /// only ancestors of <paramref name="subject"/>'s result. Commits already
    /// on the chain are left unchanged and nothing is removed, so a replay is
    /// a no-op. Refused when the card's review subject changed meanwhile.
    /// </summary>
    public bool RecordRepairedSourceCommitsOnFolder(
        string folderPath,
        ReviewSubjectRecord subject,
        IReadOnlyList<TaskCommitInfo> carried)
    {
        var metadata = PrepareCommitMetadata(folderPath, carried);
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            if (!Directory.Exists(folderPath) || ReviewSubjectStore.Read(folderPath) != subject) return false;
            var persisted = ReadPersistedCommitChain(folderPath);
            if (persisted is null) return false;
            var added = carried
                .Where(commit => !string.IsNullOrWhiteSpace(commit.Sha) && !persisted.Any(existing =>
                    string.Equals(existing.Sha, commit.Sha, StringComparison.OrdinalIgnoreCase)))
                .DistinctBy(commit => commit.Sha, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (added.Count == 0) return true;
            var generation = persisted.FirstOrDefault(commit => string.Equals(
                    commit.DeliveryAttemptId, subject.RunAttemptId, StringComparison.OrdinalIgnoreCase))?.DeliveryGeneration
                ?? (persisted.Select(commit => commit.DeliveryGeneration ?? 0).DefaultIfEmpty().Max() + 1);
            var deliveryRef = TaskIntegrationBranch.Name(subject.ImmutableResultRef ?? subject.ResultRef, fallback: "");
            var chain = persisted.Concat(added.Select(commit => commit with
            {
                Branch = string.IsNullOrEmpty(deliveryRef) ? commit.Branch : deliveryRef,
                RunAttemptId = subject.RunAttemptId,
                RunnerId = subject.Executor,
                ResultSha = subject.ResultSha,
                DeliveryGeneration = generation,
                DeliveryAttemptId = subject.RunAttemptId,
                DeliveryRef = string.IsNullOrEmpty(deliveryRef) ? commit.Branch : deliveryRef,
                RecoveredAttribution = false,
                IntegrationRule = null,
                SupersededBySha = null,
                SupersededByAttempt = null,
                PushStatus = null,
                PushAttempts = 0,
                PushNextRetryAtUtc = null,
                PushError = null,
            }).OrderBy(commit => commit.At)).ToList();
            return WriteCommitState(folderPath, ApplyCommitMetadata(chain, metadata));
        }
    }

    /// <summary>
    /// Replaces one remote attempt's token rows while preserving receipts from
    /// earlier attempts. The attempt-scoped participant id makes completion
    /// replay idempotent and keeps continuation costs visible.
    /// </summary>
    public bool SetRemoteTokenSummaryOnFolder(
        string folderPath,
        string runAttemptId,
        TaskTokenSummary attemptSummary,
        StatusCommandSummary? statusCommands = null)
    {
        if (string.IsNullOrWhiteSpace(runAttemptId)) return false;
        return SetTokenReceiptEntriesOnFolder(
            folderPath,
            $"{TokenUsageHost.RemoteRunnerParticipantPrefix}{runAttemptId}",
            attemptSummary.Entries ?? [],
            statusCommands is { IsValid: true } ? runAttemptId : null,
            statusCommands);
    }

    /// <summary>
    /// Records an explicit unpriced marker for a remote attempt that ended
    /// without priceable usage (AGT-4660). Usage rows already saved for the
    /// attempt win: a replay that finds no frames, for example after the log
    /// rotated, never replaces them, and only the status counters are updated.
    /// </summary>
    public bool SetRemoteUnpricedMarkerOnFolder(
        string folderPath,
        string runAttemptId,
        TaskTokenCall marker,
        StatusCommandSummary? statusCommands = null)
    {
        if (string.IsNullOrWhiteSpace(runAttemptId) || string.IsNullOrWhiteSpace(marker.UnpricedReason)) return false;
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            if (!Directory.Exists(folderPath)) return false;
            var participant = $"{TokenUsageHost.RemoteRunnerParticipantPrefix}{runAttemptId}";
            bool hasUsage;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(folderPath, "task.json")));
                var persisted = document.RootElement.TryGetProperty("tokenSummary", out var tokenSummary)
                                && tokenSummary.ValueKind == JsonValueKind.Object
                    ? tokenSummary.Deserialize<TaskTokenSummary>(TaskJsonFile.ReadOpts)
                    : null;
                // Usage rows win, and a marker with the same reason is kept as
                // written, so a replay does not move its timestamp.
                hasUsage = (persisted?.Entries ?? []).Any(entry =>
                    (entry.UnpricedReason is null || entry.UnpricedReason == marker.UnpricedReason)
                    && (string.Equals(entry.ParticipantId, participant, StringComparison.Ordinal)
                        || (entry.ParticipantId?.StartsWith(participant + ":usage:", StringComparison.Ordinal) ?? false)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.LogError(ex, "Failed to read the token receipt in {Folder}", folderPath);
                return false;
            }
            if (!hasUsage)
                return SetRemoteTokenSummaryOnFolder(folderPath, runAttemptId,
                    new TaskTokenSummary { Entries = [marker with { ParticipantId = participant }] }, statusCommands);
            return statusCommands is not { IsValid: true }
                   || SetRemoteTokenSummaryOnFolder(folderPath, runAttemptId, new TaskTokenSummary(), statusCommands);
        }
    }

    /// <summary>
    /// Replace every receipt row owned by <paramref name="participantId"/> in
    /// <c>task.json.tokenSummary</c> with <paramref name="entries"/> and
    /// rebuild the totals. One participant id per attempt keeps completion
    /// replay idempotent while other attempts, review rows, and coding rows
    /// stay untouched (AGT-2986).
    /// </summary>
    public bool SetTokenReceiptEntriesOnFolder(
        string folderPath,
        string participantId,
        IReadOnlyList<TaskTokenCall> entries,
        string? statusAttemptId = null,
        StatusCommandSummary? statusCommands = null)
    {
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            if (!Directory.Exists(folderPath) || string.IsNullOrWhiteSpace(participantId)) return false;
            try
            {
                TaskTokenSummary? persisted = null;
                var taskJsonPath = Path.Combine(folderPath, "task.json");
                using (var document = JsonDocument.Parse(File.ReadAllText(taskJsonPath)))
                {
                    if (document.RootElement.TryGetProperty("tokenSummary", out var tokenSummary)
                        && tokenSummary.ValueKind == JsonValueKind.Object)
                    {
                        persisted = tokenSummary.Deserialize<TaskTokenSummary>(TaskJsonFile.ReadOpts);
                    }
                }

                var statusRuns = persisted?.StatusCommandsByRun;
                var statusChanged = statusAttemptId is not null && statusCommands is not null
                    && statusRuns?.GetValueOrDefault(statusAttemptId) != statusCommands;
                if (statusChanged)
                {
                    statusRuns = new Dictionary<string, StatusCommandSummary>(statusRuns ?? new Dictionary<string, StatusCommandSummary>())
                    {
                        [statusAttemptId!] = statusCommands!,
                    };
                }

                var isRemoteAttempt = participantId.StartsWith(TokenUsageHost.RemoteRunnerParticipantPrefix,
                    StringComparison.Ordinal);
                var isReviewAttempt = participantId.StartsWith("support:remote-review:", StringComparison.Ordinal);
                var retained = (persisted?.Entries ?? [])
                    .Where(entry => !string.Equals(entry.ParticipantId, participantId, StringComparison.Ordinal)
                        && !(isRemoteAttempt &&
                            (entry.ParticipantId?.StartsWith(participantId + ":usage:", StringComparison.Ordinal) ?? false))
                        && !(isReviewAttempt &&
                            (entry.ParticipantId?.StartsWith(participantId + ":step:", StringComparison.Ordinal) ?? false)))
                    .ToList();
                var recorded = retained
                    .Where(entry => TokenLedgerDuplicates.UsageIdentity(entry) is not null)
                    .Select(TokenLedgerDuplicates.CallIdentityFingerprint)
                    .ToHashSet();
                var legacy = retained
                    .Where(entry => TokenLedgerDuplicates.UsageIdentity(entry) is null
                        && (entry.ParticipantId?.StartsWith(TokenUsageHost.RemoteRunnerParticipantPrefix,
                            StringComparison.Ordinal) ?? false))
                    .Select(entry => TokenLedgerDuplicates.CallFingerprint(entry, includeParticipant: false))
                    .ToHashSet();
                var originalCalls = (persisted?.Entries ?? [])
                    .Where(previous => TokenLedgerDuplicates.UsageIdentity(previous) is not null)
                    .OrderBy(previous => previous.Ts)
                    .GroupBy(TokenLedgerDuplicates.CallIdentityFingerprint)
                    .ToDictionary(group => group.Key, group => group.First());
                var attemptEntries = new List<TaskTokenCall>();
                foreach (var source in entries)
                {
                    // Preserve the original receipt when a source log turn is replayed
                    // after its file date or the card's model changed.
                    originalCalls.TryGetValue(TokenLedgerDuplicates.CallIdentityFingerprint(source), out var original);
                    if (original is not null && ReceiptTokenPricing.MissingCacheSplit(source.Model,
                        source.InputTokens, source.CacheReadTokens, source.InputIncludesCached, source.UsageNormalization))
                        original = original with
                        {
                            InputIncludesCached = null,
                            UsageNormalization = null,
                            ModelPriced = false,
                            EstimatedApiCostUsd = 0m,
                        };
                    else if (original is not null && !string.IsNullOrWhiteSpace(source.UsageNormalization))
                        original = original with
                        {
                            InputIncludesCached = source.InputIncludesCached,
                            UsageNormalization = source.UsageNormalization,
                        };
                    var entry = (original ?? source) with
                    {
                        CountsOnlyAdded = source.CountsOnlyAdded ?? original?.CountsOnlyAdded,
                        ParticipantId = ((isRemoteAttempt &&
                            (source.ParticipantId?.StartsWith(participantId + ":usage:", StringComparison.Ordinal) ?? false))
                            || (isReviewAttempt &&
                            (source.ParticipantId?.StartsWith(participantId + ":step:", StringComparison.Ordinal) ?? false)))
                            ? source.ParticipantId : participantId,
                    };
                    var identity = isRemoteAttempt ? TokenLedgerDuplicates.UsageIdentity(entry) : null;
                    if (identity is not null
                        && (!recorded.Add(TokenLedgerDuplicates.CallIdentityFingerprint(entry))
                            || (identity.StartsWith("scope:", StringComparison.Ordinal)
                                && legacy.Contains(TokenLedgerDuplicates.CallFingerprint(entry, includeParticipant: false)))))
                        continue;
                    attemptEntries.Add(entry);
                }
                var merged = statusAttemptId is not null && entries.Count == 0
                    ? persisted?.Entries ?? []
                    : retained.Concat(attemptEntries).OrderBy(entry => entry.Ts).ToList();
                if (merged.Count == 0 && statusRuns is null) return false;
                if (persisted is not null && !statusChanged && persisted.Entries.SequenceEqual(merged)) return true;

                var lastAgentEntry = merged
                    .Where(entry => TokenParticipants.IsAgent(entry.ParticipantId)
                                    && !string.IsNullOrWhiteSpace(entry.Model))
                    .OrderBy(entry => entry.Ts)
                    .LastOrDefault();
                var summary = new TaskTokenSummary
                {
                    StatusCommandsByRun = statusRuns,
                    Calls = merged.Count,
                    InputTokens = merged.Sum(entry => entry.InputTokens),
                    OutputTokens = merged.Sum(entry => entry.OutputTokens),
                    CacheReadTokens = merged.Sum(entry => entry.CacheReadTokens),
                    CacheCreationTokens = merged.Sum(entry => entry.CacheCreationTokens),
                    TotalTokens = merged.Sum(entry => entry.InputTokens + entry.OutputTokens
                        + entry.CacheReadTokens + entry.CacheCreationTokens),
                    EstimatedApiCostUsd = merged.Sum(entry => entry.EstimatedApiCostUsd),
                    AllModelsPriced = merged.All(entry => entry.ModelPriced),
                    LastModelId = lastAgentEntry?.Model,
                    LastModel = lastAgentEntry is null
                        ? null
                        : ModelIdentity.Label(lastAgentEntry.Model) ?? lastAgentEntry.Model,
                    LastUpdate = merged.Max(entry => (DateTime?)entry.Ts),
                    Entries = merged,
                    HasModelMismatch = merged.Any(entry => entry.ModelMismatch),
                };
                if (statusAttemptId is not null && entries.Count == 0 && persisted is not null)
                    summary = persisted with { StatusCommandsByRun = statusRuns };

                TaskJsonFile.UpdateFieldOrThrow(folderPath, "tokenSummary", summary, _keyFileWriter);
                return Updated(folderPath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to persist remote token receipt in {Folder}", folderPath);
                return false;
            }
        }
    }

    /// <summary>
    /// Replaces the durable token receipt during a versioned history repair.
    /// The caller provides a fully recomputed summary and the content revision
    /// of the source receipt. A live write invalidates that revision and makes
    /// the repair fail without publishing a replacement.
    /// </summary>
    public bool ReplaceTokenSummaryForMigration(
        string folderPath, TaskTokenSummary summary, string expectedRevision)
    {
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            if (!Directory.Exists(folderPath)) return false;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(folderPath, "task.json")));
                var current = document.RootElement.TryGetProperty("tokenSummary", out var field)
                    && field.ValueKind == JsonValueKind.Object
                    ? field.Deserialize<TaskTokenSummary>(TaskJsonFile.ReadOpts) : null;
                if (!string.Equals(TokenReceiptRevision(current), expectedRevision, StringComparison.Ordinal)) return false;
                TaskJsonFile.UpdateFieldOrThrow(folderPath, "tokenSummary", summary, _keyFileWriter);
                return Updated(folderPath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to replace migrated token receipt in {Folder}", folderPath);
                return false;
            }
        }
    }

    /// <summary>Content revision of the receipt snapshot used to plan a history repair.</summary>
    public static string TokenReceiptRevision(TaskTokenSummary? summary) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(summary))));

    /// <summary>
    /// Extends the attributed commit chain after a conflict-free platform rebase.
    /// Each historical SHA remains visible and points at its exact replacement;
    /// the replacement inherits producer attribution because no new agent attempt
    /// authored it. Idempotent for a replay of the same replacement mapping.
    /// <para>AGT-4695: an empty persisted chain is seeded from the replaced
    /// originals when <paramref name="seedEmptyChainFor"/> is the card's current
    /// reviewed delivery and the replacement covers its result SHA. A green
    /// gate is then kept with the rebased commits as the card's chain instead
    /// of being rolled back for missing attribution (AGT-4640).</para>
    /// </summary>
    public bool RecordMechanicalRebaseOnFolder(
        string folderPath,
        IReadOnlyList<RebasedCommitReplacement> replacements,
        ReviewSubjectRecord? seedEmptyChainFor = null)
        => TryRecordMechanicalRebaseOnFolder(folderPath, replacements, seedEmptyChainFor).Persisted;

    /// <summary>
    /// <see cref="RecordMechanicalRebaseOnFolder"/> with the reason a refused
    /// write was refused: the typed refusal, the store that refused it, and the
    /// exception when the store threw (AGT-4802). The merge runner logs it and
    /// retries a <see cref="MechanicalRebaseAttributionWrite.Transient"/> refusal.
    /// </summary>
    public MechanicalRebaseAttributionWrite TryRecordMechanicalRebaseOnFolder(
        string folderPath,
        IReadOnlyList<RebasedCommitReplacement> replacements,
        ReviewSubjectRecord? seedEmptyChainFor = null)
    {
        var metadata = PrepareCommitMetadata(folderPath,
            replacements.SelectMany(item => new[]
            {
                new TaskCommitInfo { Sha = item.RebasedSha },
                new TaskCommitInfo { Sha = item.OriginalSha },
            }).ToList());
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            if (!Directory.Exists(folderPath))
                return MechanicalRebaseAttributionWrite.Refused(
                    MechanicalRebaseAttributionRefusals.TaskFolderMissing, MechanicalRebaseAttributionStores.TaskFolder);
            if (replacements.Count == 0)
                return MechanicalRebaseAttributionWrite.Refused(
                    MechanicalRebaseAttributionRefusals.NoReplacements, MechanicalRebaseAttributionStores.Replacements);
            var persisted = ReadPersistedCommitChain(folderPath, out var readError);
            if (persisted is null)
                return MechanicalRebaseAttributionWrite.Refused(
                    MechanicalRebaseAttributionRefusals.CommitChainUnreadable,
                    MechanicalRebaseAttributionStores.TaskCommits, readError);
            if (persisted.Count == 0)
            {
                persisted = SeedChainFromReviewedDelivery(folderPath, replacements, seedEmptyChainFor);
                if (persisted.Count == 0)
                {
                    _logger.LogWarning(
                        "rebase-attribution-empty-chain folder={Folder} subject={Subject}: no reviewed delivery covers the replaced commits.",
                        folderPath, seedEmptyChainFor?.ResultSha ?? "(none)");
                    return MechanicalRebaseAttributionWrite.Refused(
                        MechanicalRebaseAttributionRefusals.EmptyChainUnseeded,
                        MechanicalRebaseAttributionStores.ReviewSubject);
                }
            }

            var replacementByOriginal = replacements
                .Where(item => !string.IsNullOrWhiteSpace(item.OriginalSha)
                    && !string.IsNullOrWhiteSpace(item.RebasedSha))
                .GroupBy(item => item.OriginalSha, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
            if (replacementByOriginal.Count == 0)
                return MechanicalRebaseAttributionWrite.Refused(
                    MechanicalRebaseAttributionRefusals.NoReplacements, MechanicalRebaseAttributionStores.Replacements);

            var chain = new List<TaskCommitInfo>(persisted.Count + replacementByOriginal.Count);
            var derived = new List<TaskCommitInfo>();
            var derivedShas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var matched = 0;
            foreach (var commit in persisted)
            {
                if (!replacementByOriginal.TryGetValue(commit.Sha, out var replacement))
                {
                    chain.Add(commit);
                    continue;
                }

                matched++;
                chain.Add(commit with { SupersededBySha = replacement.RebasedSha });
                if (persisted.Any(existing => string.Equals(
                        existing.Sha,
                        replacement.RebasedSha,
                        StringComparison.OrdinalIgnoreCase))
                    || !derivedShas.Add(replacement.RebasedSha))
                {
                    continue;
                }
                derived.Add(commit with
                {
                    Sha = replacement.RebasedSha,
                    ShortSha = replacement.RebasedSha[..Math.Min(9, replacement.RebasedSha.Length)],
                    SupersededBySha = null,
                    SupersededByAttempt = null,
                });
            }

            if (matched == 0)
                return MechanicalRebaseAttributionWrite.Refused(
                    MechanicalRebaseAttributionRefusals.NoChainCommitReplaced,
                    MechanicalRebaseAttributionStores.TaskCommits);
            chain.AddRange(derived);
            return WriteCommitState(folderPath, ApplyCommitMetadata(chain, metadata), out var writeError)
                ? MechanicalRebaseAttributionWrite.Written
                : MechanicalRebaseAttributionWrite.Refused(
                    MechanicalRebaseAttributionRefusals.CommitStateWriteFailed,
                    MechanicalRebaseAttributionStores.TaskCommits, writeError);
        }
    }

    // The replaced originals of the current reviewed delivery become its
    // recovered generation. Only a subject that is still current and whose
    // result SHA is among the replaced commits may seed the chain.
    private static List<TaskCommitInfo> SeedChainFromReviewedDelivery(
        string folderPath,
        IReadOnlyList<RebasedCommitReplacement> replacements,
        ReviewSubjectRecord? subject)
    {
        if (subject is null
            || string.IsNullOrWhiteSpace(subject.RunAttemptId)
            || !ReviewSubjectStore.IsValidResultSha(subject.ResultSha)
            || ReviewSubjectStore.Read(folderPath) != subject
            || !replacements.Any(item => string.Equals(
                item.OriginalSha, subject.ResultSha, StringComparison.OrdinalIgnoreCase)))
        {
            return [];
        }

        var deliveryRef = TaskIntegrationBranch.Name(
            subject.ImmutableResultRef ?? subject.ResultRef, fallback: "");
        return replacements
            .Select(item => item.OriginalSha)
            .Where(ReviewSubjectStore.IsValidResultSha)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(sha => new TaskCommitInfo
            {
                Sha = sha,
                ShortSha = sha[..9],
                Repository = string.IsNullOrWhiteSpace(subject.Repository) ? null : subject.Repository,
                Branch = deliveryRef.Length == 0 ? null : deliveryRef,
                RunAttemptId = subject.RunAttemptId,
                RunnerId = string.IsNullOrWhiteSpace(subject.Executor) ? null : subject.Executor,
                ResultSha = subject.ResultSha,
                DeliveryGeneration = 1,
                DeliveryAttemptId = subject.RunAttemptId,
                DeliveryRef = deliveryRef.Length == 0 ? null : deliveryRef,
                RecoveredAttribution = true,
                Attribution = CommitAttributionKinds.Automatic,
                Confidence = 1.0,
            })
            .ToList();
    }

    /// <summary>
    /// Retains the current delivery generation as history while removing it
    /// from future integration expectations. When a current review subject is
    /// available, only commits attributed to that fenced attempt or result are
    /// marked. Legacy unscoped chains fall back to every still-active entry.
    /// </summary>
    public CommitSupersessionWriteResult SupersedeCurrentDeliveryOnFolder(
        string folderPath,
        string supersededByAttempt)
    {
        var metadata = PrepareCommitMetadata(folderPath, []);
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            if (!Directory.Exists(folderPath)
                || string.IsNullOrWhiteSpace(supersededByAttempt))
            {
                return new CommitSupersessionWriteResult(false, 0);
            }

            var persisted = ReadPersistedCommitChain(folderPath);
            if (persisted is null) return new CommitSupersessionWriteResult(false, 0);
            if (persisted.Count == 0) return new CommitSupersessionWriteResult(true, 0);

            var subject = ReviewSubjectStore.Read(folderPath);
            var hasAttempt = !string.IsNullOrWhiteSpace(subject?.RunAttemptId);
            var hasResult = !string.IsNullOrWhiteSpace(subject?.ResultSha);
            var scoped = persisted.Where(commit =>
                    !TaskCommitSupersession.IsSuperseded(commit)
                    && (hasAttempt && string.Equals(
                            commit.RunAttemptId,
                            subject?.RunAttemptId,
                            StringComparison.OrdinalIgnoreCase)
                        || hasResult && string.Equals(
                            commit.ResultSha,
                            subject?.ResultSha,
                            StringComparison.OrdinalIgnoreCase)))
                .ToList();
            var candidates = scoped.Count > 0
                ? scoped.Select(commit => commit.Sha).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : persisted.Where(commit => !TaskCommitSupersession.IsSuperseded(commit))
                    .Select(commit => commit.Sha)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (candidates.Count == 0) return new CommitSupersessionWriteResult(true, 0);
            var updated = persisted.Select(commit => candidates.Contains(commit.Sha)
                ? commit with { SupersededByAttempt = supersededByAttempt.Trim() }
                : commit).ToList();
            var written = WriteCommitState(folderPath, ApplyCommitMetadata(updated, metadata));
            return new CommitSupersessionWriteResult(written, written ? candidates.Count : 0);
        }
    }

    /// <summary>
    /// AGT-2817 - clears the <see cref="TaskCommitSupersession.PendingAttempt"/>
    /// placeholder from every commit the caller proves is contained in the
    /// integration branch. A contained delivery is not superseded: the
    /// placeholder only ever meant "requeued, replacement not published yet",
    /// and once the commit has shipped no replacement is coming. Commits with a
    /// named successor (a replacement SHA or a resolved attempt id) are never
    /// touched - that is a verdict, not a placeholder.
    /// </summary>
    public CommitSupersessionWriteResult ResolvePendingSupersessionOnFolder(
        string folderPath,
        Func<TaskCommitInfo, bool> isContained)
    {
        // Most cards wait for no replacement; those need no Git reads (AGT-5691).
        if (ReadPersistedCommitChain(folderPath) is { } chain
            && !chain.Any(TaskCommitSupersession.IsReplacementPending))
            return new CommitSupersessionWriteResult(true, 0);
        var metadata = PrepareCommitMetadata(folderPath, []);
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            if (!Directory.Exists(folderPath)) return new CommitSupersessionWriteResult(false, 0);
            var persisted = ReadPersistedCommitChain(folderPath);
            if (persisted is null) return new CommitSupersessionWriteResult(false, 0);

            var cleared = 0;
            var updated = persisted.Select(commit =>
            {
                if (!TaskCommitSupersession.IsReplacementPending(commit) || !isContained(commit)) return commit;
                cleared++;
                return commit with { SupersededByAttempt = null };
            }).ToList();
            if (cleared == 0) return new CommitSupersessionWriteResult(true, 0);
            var written = WriteCommitState(folderPath, ApplyCommitMetadata(updated, metadata));
            return new CommitSupersessionWriteResult(written, written ? cleared : 0);
        }
    }

    /// <summary>Persists <see cref="DeliveryGenerationPolicy.WithPublishedGeneration"/>. An aligned chain is not written.</summary>
    internal bool AdoptPublishedGenerationOnFolder(string folderPath)
    {
        var metadata = PrepareCommitMetadata(folderPath, []);
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            if (!Directory.Exists(folderPath) || ReadPersistedCommitChain(folderPath) is not { } persisted) return false;
            var aligned = DeliveryGenerationPolicy.WithPublishedGeneration(persisted);
            return aligned.SequenceEqual(persisted)
                || WriteCommitState(folderPath, ApplyCommitMetadata(aligned.ToList(), metadata));
        }
    }

    /// <summary>
    /// AGT-2817 - persists the grounds on which the card claims completion.
    /// Written on every accepted move into <c>6-completed</c> and replaced, not
    /// appended, so the card states its current claim. Passing null clears the
    /// claim when the card leaves the delivered lane.
    /// </summary>
    public bool SetCompletionClaimOnFolder(string folderPath, TaskCompletionClaim? claim)
    {
        if (!TaskJsonFile.UpdateField(folderPath, "completionClaim", claim!, _logger)) return false;
        _scanner.PublishRoutingFromKnownFolder(folderPath);
        return true;
    }

    /// <summary>
    /// Marks an explicit, policy-approved subset during the legacy healing
    /// sweep. The policy supplies the replacement attempt per SHA; this method
    /// owns the bounded task.json write and preserves every history entry.
    /// </summary>
    public CommitSupersessionWriteResult MarkCommitsSupersededOnFolder(
        string folderPath,
        IReadOnlyDictionary<string, string> replacements)
    {
        var metadata = PrepareCommitMetadata(folderPath, []);
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            if (!Directory.Exists(folderPath)) return new CommitSupersessionWriteResult(false, 0);
            if (replacements.Count == 0) return new CommitSupersessionWriteResult(true, 0);
            var persisted = ReadPersistedCommitChain(folderPath);
            if (persisted is null) return new CommitSupersessionWriteResult(false, 0);

            var changed = 0;
            var updated = persisted.Select(commit =>
            {
                if (TaskCommitSupersession.IsSuperseded(commit)
                    || !replacements.TryGetValue(commit.Sha, out var replacement)
                    || string.IsNullOrWhiteSpace(replacement))
                {
                    return commit;
                }
                changed++;
                return commit with { SupersededByAttempt = replacement.Trim() };
            }).ToList();
            if (changed == 0) return new CommitSupersessionWriteResult(true, 0);
            var written = WriteCommitState(folderPath, ApplyCommitMetadata(updated, metadata));
            return new CommitSupersessionWriteResult(written, written ? changed : 0);
        }
    }

    /// <summary>Updates integration evidence without dropping or replacing attributed history.</summary>
    public bool RecordCommitIntegrationOnFolder(
        string folderPath,
        IReadOnlyList<TaskRepositoryCommitMembership> decisions,
        DateTime? enteredLaneAt = null)
    {
        var metadata = PrepareCommitMetadata(folderPath, []);
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            var persisted = ReadPersistedCommitChain(folderPath);
            if (persisted is null) return false;
            var changed = false;
            var updated = persisted.Select(commit =>
            {
                var repository = TaskCommitRepository.NormalizeLegacy(commit).Repository;
                var decision = decisions.FirstOrDefault(candidate =>
                    string.Equals(candidate.Sha, commit.Sha, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(candidate.Repository, repository, StringComparison.OrdinalIgnoreCase));
                if (decision is null || decision.IntegrationRule == commit.IntegrationRule) return commit;
                changed = true;
                // Do not turn inferred equivalence into authoritative supersession:
                // a branch reset must be able to make this commit missing again.
                return commit with { IntegrationRule = decision.IntegrationRule };
            }).ToList();
            if (!changed) return true;
            // Legacy cards derive their lane-entry instant from filesystem activity.
            // Pin that existing instant before evidence writes so reconciliation does
            // not reorder the lane or reopen a refused rail action.
            var fields = new Dictionary<string, object>();
            if (enteredLaneAt is { } entered
                && TaskJsonFile.TryReadStringField(folderPath, "enteredLaneAt", _logger, out var storedEntered)
                && storedEntered is null)
                fields["enteredLaneAt"] = entered;
            return WriteCommitState(folderPath, ApplyCommitMetadata(updated, metadata), additionalFields: fields);
        }
    }

    /// <summary>
    /// Persists completed-push backstop bookkeeping (<see cref="CommitPushOutcome"/>)
    /// for a subset of a task's commits, keyed by SHA. Every history entry not
    /// named in <paramref name="outcomes"/> is left untouched.
    /// </summary>
    public bool MarkCommitPushOutcomesOnFolder(
        string folderPath,
        IReadOnlyDictionary<string, CommitPushOutcome> outcomes)
    {
        var metadata = PrepareCommitMetadata(folderPath, []);
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            if (!Directory.Exists(folderPath)) return false;
            if (outcomes.Count == 0) return true;
            var persisted = ReadPersistedCommitChain(folderPath);
            if (persisted is null) return false;

            var changed = 0;
            var updated = persisted.Select(commit =>
            {
                if (!outcomes.TryGetValue(commit.Sha, out var outcome)) return commit;
                changed++;
                return commit with
                {
                    PushStatus = outcome.PushStatus,
                    PushAttempts = outcome.PushAttempts,
                    PushNextRetryAtUtc = outcome.PushNextRetryAtUtc,
                    PushError = outcome.PushError,
                };
            }).ToList();
            if (changed == 0) return true;
            return WriteCommitState(folderPath, ApplyCommitMetadata(updated, metadata));
        }
    }

    public bool SetRunIntegrationBranchOnFolder(string folderPath, string integrationBranch)
    {
        if (!Directory.Exists(folderPath)) return false;
        var normalized = TaskIntegrationBranch.NormalizeRef(integrationBranch);
        if (normalized is null) return false;
        return TaskJsonFile.UpdateField(folderPath, "integrationBranch", normalized, _logger, _keyFileWriter)
            && Updated(folderPath);
    }

    /// <summary>
    /// Pins the per-task CLI context mode (<see cref="TaskInfo.ContextMode"/>),
    /// the highest-precedence input of
    /// <see cref="ProjectSettingsService.ResolveContextMode"/>. Used when a
    /// platform-owned round must not inherit whatever persistent CLI state the
    /// previous round left on its host.
    /// </summary>
    public bool SetContextModeOnFolder(string folderPath, string contextMode)
    {
        if (!Directory.Exists(folderPath) || !CliContextModes.IsValid(contextMode)) return false;
        return TaskJsonFile.UpdateField(
            folderPath, "contextMode", CliContextModes.Normalize(contextMode), _logger, _keyFileWriter)
            && Updated(folderPath);
    }

    /// <summary>
    /// Restores the task-level context override after a prepared continuation
    /// could not be queued. A null value removes the override that preparation
    /// added; a non-null value restores the task's previous explicit choice.
    /// </summary>
    public bool RestoreContextModeOnFolder(string folderPath, string? contextMode)
    {
        if (!Directory.Exists(folderPath)) return false;
        return contextMode is null
            ? TaskJsonFile.ClearField(folderPath, "contextMode", _logger, _keyFileWriter) == TaskJsonWriteStatus.Persisted
                && Updated(folderPath)
            : SetContextModeOnFolder(folderPath, contextMode);
    }

    /// <summary>
    /// Appends one stable integration bookkeeping record without changing any
    /// existing row. The record id is the idempotency key: a repeated sweep is
    /// a successful no-op, even if its wall clock or evidence text differs.
    /// </summary>
    public IntegrationRecordWriteResult AppendIntegrationRecordOnFolder(
        string folderPath,
        TaskIntegrationRecord record)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return new IntegrationRecordWriteResult(false, false);
        lock (TaskJsonFile.SyncRoot(folderPath))
            return AppendIntegrationRecordLocked(folderPath, record);
    }

    private IntegrationRecordWriteResult AppendIntegrationRecordLocked(
        string folderPath, TaskIntegrationRecord record)
    {
        if (!Directory.Exists(folderPath)
            || string.IsNullOrWhiteSpace(record.Id)
            || !IntegrationRecordClasses.All.Contains(record.Classification, StringComparer.Ordinal))
        {
            return new IntegrationRecordWriteResult(false, false);
        }

        var path = Path.Combine(folderPath, "task.json");
        if (!File.Exists(path)) return new IntegrationRecordWriteResult(false, false);

        try
        {
            var document = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                File.ReadAllText(path),
                TaskJsonFile.ReadOpts) ?? new Dictionary<string, JsonElement>();
            var records = new List<TaskIntegrationRecord>();
            if (document.TryGetValue("integrationRecords", out var persisted)
                && persisted.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in persisted.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var parsed = item.Deserialize<TaskIntegrationRecord>(TaskJsonFile.ReadOpts);
                    if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.Id)) records.Add(parsed);
                }
            }

            var fencedEvidence = record.IsSupersedingRepair
                || record.Id.StartsWith("operator-candidate-", StringComparison.Ordinal);
            if (fencedEvidence)
            {
                var subject = ReviewSubjectStore.Read(folderPath);
                if (!string.Equals(subject?.ResultSha, record.SourceSha, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(subject?.RunAttemptId, record.DeliveryEpoch, StringComparison.Ordinal))
                    return new IntegrationRecordWriteResult(false, false, true);
            }

            var existing = records.FirstOrDefault(item => string.Equals(
                item.Id, record.Id, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (fencedEvidence && !IntegrationEvidenceMatches(existing, record))
                    return new IntegrationRecordWriteResult(false, false, true);
                return new IntegrationRecordWriteResult(true, false, PersistedRecord: existing);
            }

            records.Add(record);
            TaskJsonFile.UpdateFieldOrThrow(folderPath, "integrationRecords", records);
            Updated(folderPath);
            return new IntegrationRecordWriteResult(true, true, PersistedRecord: record);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to append integration record in {Folder}", folderPath);
            return new IntegrationRecordWriteResult(false, false);
        }
    }

    private static bool IntegrationEvidenceMatches(TaskIntegrationRecord existing, TaskIntegrationRecord proposed)
        => existing.Classification == proposed.Classification
           && existing.Version == proposed.Version
           && existing.IntegrationBranch == proposed.IntegrationBranch
           && existing.IntegrationSha == proposed.IntegrationSha
           && existing.SourceSha == proposed.SourceSha
           && existing.DeliveryEpoch == proposed.DeliveryEpoch
           && existing.VerificationHost == proposed.VerificationHost
           && existing.SuiteSummary == proposed.SuiteSummary
           && existing.LogHash == proposed.LogHash
           && existing.VerificationStartedAtUtc == proposed.VerificationStartedAtUtc
           && existing.VerificationEndedAtUtc == proposed.VerificationEndedAtUtc
           && existing.Evidence == proposed.Evidence
           && (!proposed.IsSupersedingRepair || existing.CommitShas.SequenceEqual(proposed.CommitShas)
               && existing.FenceRefs.SequenceEqual(proposed.FenceRefs))
           && existing.VerificationSuites.SequenceEqual(proposed.VerificationSuites);

    /// <summary>Removes evidence staged for an operator move that was refused.</summary>
    public bool RemoveIntegrationRecordOnFolder(string folderPath, string recordId)
    {
        lock (TaskJsonFile.SyncRoot(folderPath))
            return RemoveIntegrationRecordLocked(folderPath, recordId);
    }

    private bool RemoveIntegrationRecordLocked(string folderPath, string recordId)
    {
        // Operator candidate receipts are final evidence, never staged move
        // evidence. The rollback path must not erase them.
        if (recordId.StartsWith("operator-candidate-", StringComparison.Ordinal)) return false;
        var path = Path.Combine(folderPath, "task.json");
        if (!File.Exists(path)) return false;
        try
        {
            var document = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                File.ReadAllText(path), TaskJsonFile.ReadOpts);
            if (document is null || !document.TryGetValue("integrationRecords", out var persisted)
                || persisted.ValueKind != JsonValueKind.Array) return false;
            var records = persisted.Deserialize<List<TaskIntegrationRecord>>(TaskJsonFile.ReadOpts) ?? [];
            if (records.RemoveAll(record => string.Equals(record.Id, recordId,
                    StringComparison.OrdinalIgnoreCase)) == 0) return false;
            TaskJsonFile.UpdateFieldOrThrow(folderPath, "integrationRecords", records);
            Updated(folderPath);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove staged integration record in {Folder}", folderPath);
            return false;
        }
    }

    private bool WriteCommitState(
        string folderPath,
        List<TaskCommitInfo> chain,
        bool allowEmptyReplacement = false,
        Dictionary<string, object>? additionalFields = null)
        => WriteCommitState(folderPath, chain, out _, allowEmptyReplacement, additionalFields);

    private bool WriteCommitState(
        string folderPath,
        List<TaskCommitInfo> chain,
        out Exception? error,
        bool allowEmptyReplacement = false,
        Dictionary<string, object>? additionalFields = null)
    {
        error = null;
        try
        {
            // No-wipe guard: never shrink a non-empty persisted chain to empty.
            // A run that crashes seconds into a resume (before it re-derives the
            // commit set) can reach this replace-all write with an empty chain;
            // overwriting would erase the task's landed-commit metadata. An empty
            // attribution result is never legitimate when commits already exist
            // (the aggregator folds the persisted chain in), so refuse and log
            // instead of silently wiping. ADR-0020 / crash-recovery hygiene.
            if (!allowEmptyReplacement && chain.Count == 0 && ReadPersistedCommitCount(folderPath) > 0)
            {
                _logger.LogWarning(
                    "Refused to wipe non-empty commit chain in {Folder}: incoming attribution was empty (likely a resume-crash race). Keeping existing commits.",
                    folderPath);
                return false;
            }

            // Every caller holds the task-file gate from its collection read.
            // Include obsolete-field removal in this same strict replacement.
            var path = Path.Combine(folderPath, "task.json");
            var document = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                File.ReadAllText(path), TaskJsonFile.ReadOpts)
                ?? throw new JsonException("Task commit document is invalid.");
            var fields = document.Where(field => field.Key != "excludedCommits")
                .ToDictionary(field => field.Key, field => (object)field.Value);
            fields["commits"] = chain;
            fields["commit"] = chain.Count > 0 ? chain[^1] : null!;
            foreach (var field in additionalFields ?? []) fields[field.Key] = field.Value;
            (_keyFileWriter ?? new AtomicJsonFileWriter()).ReplaceExisting(path,
                JsonSerializer.Serialize(fields, new JsonSerializerOptions { WriteIndented = true }));
            return Updated(folderPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write commit state to {Folder}", folderPath);
            error = ex;
            return false;
        }
    }

    /// <summary>
    /// Count of distinct commits currently persisted in a job's
    /// <c>task.json</c> (the <c>commits</c> array, or the legacy singular
    /// <c>commit</c> field). Used by the no-wipe guard in
    /// <see cref="WriteCommitState"/>; a parse failure reports 0 so the guard
    /// fails open to the normal write path.
    /// </summary>
    private static int ReadPersistedCommitCount(string folderPath)
    {
        try
        {
            var jobJsonPath = Path.Combine(folderPath, "task.json");
            if (!File.Exists(jobJsonPath)) return 0;
            var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                File.ReadAllText(jobJsonPath), TaskJsonFile.ReadOpts);
            if (doc == null) return 0;

            // Mirror AppendJobCommitOnFolder's parsing (case-insensitive via
            // ReadOpts) so the count matches what a reader would actually see.
            if (doc.TryGetValue("commits", out var commitsEl) && commitsEl.ValueKind == JsonValueKind.Array)
            {
                var count = 0;
                foreach (var item in commitsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var parsed = JsonSerializer.Deserialize<TaskCommitInfo>(item.GetRawText(), TaskJsonFile.ReadOpts);
                    if (parsed != null && !string.IsNullOrWhiteSpace(parsed.Sha)) count++;
                }
                return count;
            }
            if (doc.TryGetValue("commit", out var legacyEl) && legacyEl.ValueKind == JsonValueKind.Object)
            {
                var parsed = JsonSerializer.Deserialize<TaskCommitInfo>(legacyEl.GetRawText(), TaskJsonFile.ReadOpts);
                return parsed != null && !string.IsNullOrWhiteSpace(parsed.Sha) ? 1 : 0;
            }
            return 0;
        }
        catch (Exception ex)
        {
            // Fail open to the normal write path: the guard is a safety net, not
            // a gate. A read failure here must not block a legitimate write.
            SilentCatch.Note(ex, "TaskMutationService: best-effort persisted-commit count for the no-wipe guard.");
            return 0;
        }
    }

    /// <summary>
    /// Stamp a UTC progress heartbeat onto the job's <c>task.json</c>. Written
    /// on every CLI-output flush so <see cref="AgentStudio.Runner.CrashRecoveryService"/>
    /// can attribute orphan working-tree changes to the most-recently-active
    /// job in <c>3-progress</c> on the next backend boot. ADR-0020.
    /// </summary>
    public bool SetJobLastProgressAt(string folderPath, DateTime utcNow)
    {
        if (!Directory.Exists(folderPath)) return false;
        // Heartbeats write on every CLI flush. The card reads activity from disk mtime.
        return TaskJsonFile.UpdateField(folderPath, "lastProgressAt",
            utcNow.ToString("o", CultureInfo.InvariantCulture), _logger, _keyFileWriter);
    }

    // Compatibility for callers of the typed task-access field "taskType".
    public bool SetJobTaskType(string jobId, string taskType, string? watchPath = null)
        => WriteJobTaskType(jobId, taskType, watchPath).Status == TaskJsonWriteStatus.Persisted;

    internal TaskTextMutationResult WriteJobTaskType(string jobId, string taskType, string? watchPath)
        => WriteTaskText(jobId, watchPath, "taskType", TaskTypes.Normalize(taskType));

    /// <summary>
    /// AGT-2795: replace-all write of the structured <c>decision</c> object on a
    /// decision card. The caller (the decision-card service) owns validation and
    /// the transition side effects; this writer is deliberately thin so it can
    /// persist the requested, decided, and reopened shapes alike.
    /// </summary>
    public bool SetDecisionContent(string jobId, DecisionContent decision, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        if (!TaskJsonFile.UpdateField(info.FolderPath, "decision", decision, _logger, _keyFileWriter)) return false;
        _logger.LogInformation(
            "decision-content-set job={JobId} status={Status} chosen={Chosen}",
            jobId, decision.Status, decision.ChosenOptionId ?? "");
        return Updated(info);
    }

    /// <summary>
    /// Replace-all write of the per-job tag id array. Tag ids are normalized
    /// via <see cref="NormalizeTagId"/> (lowercase, <c>[a-z0-9-]</c>, max 32
    /// chars), de-duplicated case-insensitively, and the order of the
    /// caller's list is preserved. Empty input clears the field. The registry
    /// is consulted by readers, not writers: an unknown id is accepted at
    /// write time and rendered as a ghost chip until it lands in
    /// <c>tags.json</c> (or the job is re-tagged).
    /// </summary>
    public bool SetJobTags(string jobId, IEnumerable<string> tags, string? watchPath = null, string? taggingStatus = null)
    {
        if (taggingStatus is not (null or "tagged" or "tags-proposed")) return false;
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        var clean = (tags ?? Array.Empty<string>())
            .Select(NormalizeTagId)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var written = taggingStatus == null
            ? TaskJsonFile.UpdateField(info.FolderPath, "tags", clean, _logger, _keyFileWriter)
            : TaskJsonFile.UpdateFields(info.FolderPath, new Dictionary<string, object>
            {
                ["tags"] = clean,
                ["taggingStatus"] = taggingStatus,
            }, _logger, _keyFileWriter);
        if (!written) return false;
        return Updated(info);
    }

    /// <summary>
    /// Merge-add a single tag id without clobbering existing tags. Used by
    /// runner-side typing paths (e.g. the Codex silent-completion detector
    /// stamps <c>outcome:silent-finish</c>) where the call site does not own
    /// the full tag set and must not race with operator-authored tags. The
    /// tag id is normalised through <see cref="NormalizeTagId"/>; an
    /// already-present id (case-insensitive) is a no-op that still returns
    /// <c>true</c>. Returns <c>false</c> when the job cannot be found or the
    /// supplied id normalises to empty.
    /// </summary>
    public bool AddJobTag(string jobId, string tag, string? watchPath = null)
    {
        var normalized = NormalizeTagId(tag);
        if (string.IsNullOrWhiteSpace(normalized)) return false;
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        lock (TaskJsonFile.SyncRoot(info.FolderPath))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(info.FolderPath, "task.json")));
                var existing = document.RootElement.TryGetProperty("tags", out var tags)
                    && tags.ValueKind == JsonValueKind.Array
                    ? tags.Deserialize<List<string>>(TaskJsonFile.ReadOpts) ?? [] : [];
                var merged = existing.Select(NormalizeTagId)
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Append(normalized)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (existing.SequenceEqual(merged)) return true;
                if (!TaskJsonFile.UpdateField(info.FolderPath, "tags", merged, _logger, _keyFileWriter)) return false;
                return Updated(info);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to merge tag into {Folder}", info.FolderPath);
                return false;
            }
        }
    }

    /// <summary>
    /// F34: replace-all write of the structured <c>references</c> object
    /// (dependsOn / relatedTo / blockedBy / supersedes / followUpOf /
    /// raisedFollowUps / workbenches). The supplied set is
    /// normalised (trim, drop blanks, de-duplicate case-insensitively per kind)
    /// and written atomically. Validation that referenced keys exist, that the
    /// task does not reference itself, and that dependsOn stays a DAG is the
    /// caller's job (the endpoint owns the cross-task graph); this writer is
    /// deliberately thin so it can also persist a programmatically-built set.
    /// </summary>
    public bool SetTaskReferences(string jobId, TaskReferences references, string? watchPath = null,
        TaskReferences? expectedReferences = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        var clean = TaskReferenceValidator.Normalize(references ?? new TaskReferences());
        lock (TaskJsonFile.SyncRoot(info.FolderPath))
        {
            if (expectedReferences is not null)
            {
                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(info.FolderPath, "task.json")));
                var field = document.RootElement.EnumerateObject().FirstOrDefault(p => p.Name.Equals("references", StringComparison.OrdinalIgnoreCase));
                var current = field.Value.ValueKind == JsonValueKind.Undefined ? new TaskReferences()
                    : field.Value.Deserialize<TaskReferences>(TaskJsonFile.ReadOpts) ?? new();
                if (JsonSerializer.Serialize(TaskReferenceValidator.Normalize(current))
                    != JsonSerializer.Serialize(TaskReferenceValidator.Normalize(expectedReferences)))
                    throw new AgentStudio.Security.SecurityOperationException(409, "references-changed",
                        "The references changed after the operation was planned.");
                info = info with { References = current };
            }
            clean = AuthorizeDependencyChanges(info, clean);
            if (!TaskJsonFile.UpdateField(info.FolderPath, "references", clean, _logger, _keyFileWriter)) return false;
        }
        _logger.LogInformation(
            "task-references-set job={JobId} dependsOn={DependsOn} relatedTo={RelatedTo} blockedBy={BlockedBy} supersedes={Supersedes} followUpOf={FollowUpOf} raisedFollowUps={RaisedFollowUps} workbenches={Workbenches}",
            jobId, clean.DependsOn.Count, clean.RelatedTo.Count, clean.BlockedBy.Count,
            clean.Supersedes.Count, clean.FollowUpOf.Count, clean.RaisedFollowUps.Count,
            clean.Workbenches.Count);
        return Updated(info);
    }

    private static TaskReferences AuthorizeDependencyChanges(TaskInfo info, TaskReferences clean)
    {
        if (OperatorActorScope.Current is { TeamMemberId: { } teamMember } actor)
        {
            var old = info.References?.DependsOn ?? [];
            var approved = actor.ApprovalId is not null && actor.ApprovedBy is not null;
            foreach (var edge in old)
            {
                var replacement = clean.DependsOn.FirstOrDefault(e => e.Key.Equals(edge.Key, StringComparison.OrdinalIgnoreCase));
                if (replacement == edge) continue;
                // Approval metadata is installed only after middleware redeems a live, use-capped owner approval.
                var permitted = AgentStudio.Runner.MonolithTransitionAdapter.DispatchDependencyRemoval(
                    teamMember, edge.Origin, approved);
                if (!permitted) throw new AgentStudio.Security.SecurityOperationException(403,
                    "dispatch-foreign-edge", "Removing or changing another actor's dependency requires an explicit T2 approval.");
            }
            clean = clean with { DependsOn = clean.DependsOn.Select(edge =>
                old.Any(e => e.Key.Equals(edge.Key, StringComparison.OrdinalIgnoreCase)) ? edge
                    : edge with { Origin = "dispatch:" + teamMember }).ToList() };
        }
        return clean;
    }

    /// <summary>Atomically changes kind and content for the operator migration.</summary>
    public bool ConvertJobToDecision(string jobId, DecisionContent decision, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null || !string.Equals(info.Kind, TaskKinds.Task, StringComparison.OrdinalIgnoreCase)
            || info.State != TaskStates.Preparation) return false;
        if (!TaskJsonFile.UpdateFields(info.FolderPath,
            new Dictionary<string, object> { ["kind"] = TaskKinds.Decision, ["decision"] = decision,
                ["noBranchExpected"] = true, ["requiresIntegration"] = false },
            _logger, _keyFileWriter)) return false;
        return Updated(info);
    }

    /// <summary>
    /// Converts an escalated prose request without ever moving an ordinary
    /// task into or out of the escalated lane on a failed conversion.
    /// </summary>
    public (bool Success, string? Error) MigrateJobToDecision(
        string jobId, DecisionContent decision, TaskStateMachine states, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null || !string.Equals(info.Kind, TaskKinds.Task, StringComparison.OrdinalIgnoreCase)
            || info.State is not (TaskStates.Preparation or TaskStates.Escalated))
            return (false, "Only active prose requests in preparation or escalated may be migrated.");

        if (info.State == TaskStates.Preparation)
            return ConvertJobToDecision(jobId, decision, watchPath)
                ? (true, null) : (false, "Decision conversion failed; the card remains in its original lane.");

        var jsonPath = Path.Combine(info.FolderPath, "task.json");
        var originalJson = File.ReadAllText(jsonPath);
        var fields = new Dictionary<string, object>
        {
            ["kind"] = TaskKinds.Decision, ["decision"] = decision,
            ["noBranchExpected"] = true, ["requiresIntegration"] = false,
        };
        // In flat storage, task.json is the lane authority. Change the kind
        // and lane in one atomic replacement; the lane index is derived data.
        var flatLayout = string.Equals(
            Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(info.FolderPath))),
            TaskStorageLayout.JobsDirName, StringComparison.Ordinal);
        if (flatLayout)
        {
            fields["state"] = TaskStates.Preparation;
            fields["enteredLaneAt"] = DateTime.UtcNow.ToString("o");
        }
        if (!TaskJsonFile.UpdateFields(info.FolderPath, fields, _logger, _keyFileWriter))
            return (false, "Decision conversion failed; the card remains in its original lane.");

        _scanner.InvalidateCache();
        if (flatLayout)
        {
            try { TaskLayoutIndex.Rebuild(info.WatchPath, _logger); }
            catch (Exception ex)
            {
                // The index is rebuilt from task.json at boot. The canonical
                // decision and lane change already committed successfully.
                _logger.LogWarning(ex, "Decision migration index rebuild deferred for {JobId}", jobId);
            }
            _scanner.PublishCoreFromFolder(info.FolderPath, info.WatchPath, info.ProjectName,
                TaskStates.Preparation);
            _notifier.PublishUpdated(info.ProjectName, info.Id, info.WatchPath);
            try
            {
                _timeline?.Append(info.FolderPath, TimelineEventKinds.LaneChanged,
                    TimelineActors.System, summary: $"{TaskStates.Escalated} → {TaskStates.Preparation}",
                    details: new Dictionary<string, string>
                    {
                        ["from"] = TaskStates.Escalated,
                        ["to"] = TaskStates.Preparation,
                        ["reason"] = "Migrate active prose decision request",
                    });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not record decision migration lane change for {JobId}", jobId);
            }
            return (true, null);
        }

        var moved = states.MoveJob(jobId, TaskStates.Preparation, watchPath,
            expectedSourceState: TaskStates.Escalated, reason: "Migrate active prose decision request");
        if (moved.Status == MoveJobStatus.Success) return (true, null);
        // A move may have landed even if its later bookkeeping failed. In that
        // case the card is already the intended decision in preparation.
        _scanner.InvalidateCache();
        var current = _scanner.FindJob(jobId, watchPath);
        if (current?.State == TaskStates.Preparation && TaskKinds.IsDecision(current.Kind))
            return (true, null);
        try
        {
            TaskJsonFile.RestoreFieldsFromSnapshot(info.FolderPath, originalJson,
                "kind", "decision", "noBranchExpected", "requiresIntegration");
            _scanner.InvalidateCache();
            _scanner.PublishCoreFromFolder(info.FolderPath, info.WatchPath, info.ProjectName, info.State);
            return (false, $"Decision migration failed; the original lane and card were restored: {moved.Message ?? moved.Status.ToString()}.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not restore prose card after decision migration failure for {JobId}", jobId);
            return (false, "Decision migration failed and the original card could not be restored; operator repair is required.");
        }
    }

    public bool SetTaggingStatus(string jobId, string status, string? watchPath = null)
    {
        if (status is not ("tagged" or "tags-proposed")) return false;
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        if (!TaskJsonFile.UpdateField(info.FolderPath, "taggingStatus", status, _logger, _keyFileWriter))
            return false;
        return Updated(info);
    }

    /// <summary>
    /// AGT-4782: parks a card out of dispatch in its lane, or unparks it
    /// (<paramref name="reason"/> null). Runs under the card's lane mutex and
    /// admission mark: a remote claim either holds the mark already (the park
    /// is refused as busy) or re-reads the card under it after the park.
    /// <paramref name="liveRun"/> names a live run of the card; parking one is
    /// refused, unparking never is.
    /// </summary>
    internal OperatorParkOutcome SetOperatorPark(string jobId, string? watchPath, string? reason, string actor,
        Func<TaskInfo, string?> liveRun, bool readyOnly = false)
    {
        var found = _scanner.FindJob(jobId, watchPath);
        if (found is null) return new(OperatorParkStatus.NotFound);
        using var lane = _laneMutex.Acquire(found.WatchPath);
        lock (TaskJsonFile.SyncRoot(found.FolderPath))
        {
            using var admission = LeaseEndpoints.TryEnterCardAdmission(found, "operator park", out var admittedBy);
            if (admission is null)
                return new(OperatorParkStatus.Busy, Message: $"Run admission of this card is in progress ({admittedBy}). Retry the park.");
            var info = _scanner.FindJob(jobId, watchPath);
            if (info is null) return new(OperatorParkStatus.NotFound);
            if (readyOnly && (info.State != TaskStates.Ready || info.OperatorPark?.Reason == reason))
                return new(OperatorParkStatus.Unchanged, info);
            if (reason is null)
            {
                if (info.OperatorPark is null) return new(OperatorParkStatus.Unchanged, info);
                var cleared = WriteOperatorPark(info, null, actor);
                return cleared == TaskJsonWriteStatus.Persisted ? new(OperatorParkStatus.Done, info) : new(OperatorParkStatus.WriteFailed, info, cleared);
            }
            if (info.State is TaskStates.Completed or TaskStates.Archive)
                return new(OperatorParkStatus.Terminal, info, Message: $"The card is in {info.State}; only an open card is parked.");
            if (liveRun(info) is { } run)
                return new(OperatorParkStatus.RunLive, info, Message: $"The card has a live run ({run}). Stop it before parking; parking never touches a live attempt.");
            var park = new OperatorPark { Reason = reason, ParkedAt = DateTime.UtcNow, ParkedBy = actor };
            var written = WriteOperatorPark(info, park, actor);
            return written == TaskJsonWriteStatus.Persisted
                ? new(OperatorParkStatus.Done, info, Park: park) : new(OperatorParkStatus.WriteFailed, info, written);
        }
    }

    private TaskJsonWriteStatus WriteOperatorPark(TaskInfo info, OperatorPark? park, string actor)
    {
        var status = park is null
            ? TaskJsonFile.ClearField(info.FolderPath, OperatorPark.FieldName, _logger, _keyFileWriter)
            : TaskJsonFile.UpdateFieldWithStatus(info.FolderPath, OperatorPark.FieldName, park, _logger, _keyFileWriter);
        if (status != TaskJsonWriteStatus.Persisted)
        {
            InvalidateUnconfirmedWrite(info, status);
            return status;
        }
        _timeline?.Append(
            info.FolderPath,
            TimelineEventKinds.OperatorParked,
            actor,
            summary: park is null
                ? "Unparked: dispatch may take the card again"
                : $"Parked out of dispatch in {info.State}: {park.Reason}",
            details: new()
            {
                ["parked"] = park is null ? "false" : "true",
                ["lane"] = info.State,
                ["reason"] = park?.Reason ?? info.OperatorPark?.Reason ?? "",
            });
        _logger.LogInformation("operator-park job={JobId} parked={Parked} lane={Lane} actor={Actor}",
            info.Id, park is not null, info.State, actor);
        Updated(info);
        return status;
    }

    /// <summary>
    /// AGT-5029: marks a card to run alone in its project, or clears the mark
    /// (<paramref name="reason"/> null). Runs under the card's lane mutex and
    /// admission mark like the operator park, so a claim of this card either
    /// holds the mark already (the write is refused as busy) or re-reads the
    /// card after it. A running card may be marked: from then on no other
    /// card of its project starts until it ends.
    /// </summary>
    internal ExclusiveMarkOutcome SetExclusiveMark(string jobId, string? watchPath, string? reason, string actor)
    {
        var found = _scanner.FindJob(jobId, watchPath);
        if (found is null) return new(ExclusiveMarkStatus.NotFound);
        using var lane = _laneMutex.Acquire(found.WatchPath);
        lock (TaskJsonFile.SyncRoot(found.FolderPath))
        {
            using var admission = LeaseEndpoints.TryEnterCardAdmission(found, "exclusive mark", out var admittedBy);
            if (admission is null)
                return new(ExclusiveMarkStatus.Busy, Message: $"Run admission of this card is in progress ({admittedBy}). Retry the change.");
            var info = _scanner.FindJob(jobId, watchPath);
            if (info is null) return new(ExclusiveMarkStatus.NotFound);
            if (reason is null)
            {
                if (info.Exclusive is null) return new(ExclusiveMarkStatus.Unchanged, info);
                var cleared = WriteExclusiveMark(info, null, actor);
                return cleared == TaskJsonWriteStatus.Persisted
                    ? new(ExclusiveMarkStatus.Done, info) : new(ExclusiveMarkStatus.WriteFailed, info, cleared);
            }
            if (info.State is TaskStates.Completed or TaskStates.Archive)
                return new(ExclusiveMarkStatus.Terminal, info, Message: $"The card is in {info.State}; only an open card is marked to run alone.");
            if (TaskModes.IsReportOnly(info.Mode))
                return new(ExclusiveMarkStatus.ReadOnly, info,
                    Message: $"The card runs in the read-only mode '{info.Mode}'; it writes no files and never holds its project.");
            if (info.Exclusive is { } current && string.Equals(current.Reason, reason, StringComparison.Ordinal))
                return new(ExclusiveMarkStatus.Unchanged, info, Mark: current);
            var mark = new ExclusiveMark { Reason = reason, At = DateTime.UtcNow, By = actor };
            var written = WriteExclusiveMark(info, mark, actor);
            return written == TaskJsonWriteStatus.Persisted
                ? new(ExclusiveMarkStatus.Done, info, Mark: mark) : new(ExclusiveMarkStatus.WriteFailed, info, written);
        }
    }

    private TaskJsonWriteStatus WriteExclusiveMark(TaskInfo info, ExclusiveMark? mark, string actor)
    {
        var status = mark is null
            ? TaskJsonFile.ClearField(info.FolderPath, ExclusiveMark.FieldName, _logger, _keyFileWriter)
            : TaskJsonFile.UpdateFieldWithStatus(info.FolderPath, ExclusiveMark.FieldName, mark, _logger, _keyFileWriter);
        if (status != TaskJsonWriteStatus.Persisted)
        {
            InvalidateUnconfirmedWrite(info, status);
            return status;
        }
        _timeline?.Append(
            info.FolderPath,
            TimelineEventKinds.ExclusiveMarkChanged,
            actor,
            summary: mark is null
                ? "Parallel runs allowed: the card no longer runs alone in its project"
                : $"Runs alone in project: {mark.Reason}",
            details: new()
            {
                ["exclusive"] = mark is null ? "false" : "true",
                ["lane"] = info.State,
                ["reason"] = mark?.Reason ?? "",
                ["previousReason"] = info.Exclusive?.Reason ?? "",
            });
        _logger.LogInformation("exclusive-mark job={JobId} exclusive={Exclusive} lane={Lane} actor={Actor}",
            info.Id, mark is not null, info.State, actor);
        Updated(info);
        return status;
    }

    /// <summary>The stored improvement of a card, read under the caller's <see cref="TaskJsonFile.SyncRoot"/>.</summary>
    internal TaskImprovement? ReadImprovement(TaskInfo card)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(card.FolderPath, "task.json")));
        return TaskScannerService.ReadImprovement(document.RootElement);
    }

    /// <summary>AGT-5422: stores or removes <c>task.json.improvement</c>; the improvement service owns the rules.</summary>
    internal TaskJsonWriteStatus WriteImprovement(TaskInfo card, TaskImprovement? improvement)
    {
        var status = improvement is null
            ? TaskJsonFile.ClearField(card.FolderPath, TaskImprovement.FieldName, _logger, _keyFileWriter)
            : TaskJsonFile.UpdateFieldWithStatus(card.FolderPath, TaskImprovement.FieldName, improvement, _logger, _keyFileWriter);
        if (status == TaskJsonWriteStatus.Persisted) Updated(card);
        else InvalidateUnconfirmedWrite(card, status);
        return status;
    }

    public bool SetJobRequiresIntegration(string jobId, bool? requiresIntegration, string? watchPath = null)
        => WriteJobRequiresIntegration(jobId, requiresIntegration, watchPath) == TaskJsonWriteStatus.Persisted;

    internal TaskJsonWriteStatus WriteJobRequiresIntegration(string jobId, bool? requiresIntegration, string? watchPath)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info is null) return TaskJsonWriteStatus.Missing;
        var status = requiresIntegration.HasValue
            ? TaskJsonFile.UpdateFieldWithStatus(info.FolderPath, "requiresIntegration",
                requiresIntegration.Value, _logger, _keyFileWriter)
            : TaskJsonFile.ClearField(info.FolderPath, "requiresIntegration", _logger, _keyFileWriter);
        if (status == TaskJsonWriteStatus.Persisted) Updated(info);
        else InvalidateUnconfirmedWrite(info, status);
        return status;
    }

    /// <summary>Applies one audited incremental waits-on edit without replacing unrelated references.</summary>
    public bool EditTaskWaitsOn(
        string jobId,
        IReadOnlyList<TaskDependencyReference> add,
        IReadOnlyCollection<string> remove,
        string reason,
        string actor,
        string? watchPath = null)
        => WriteTaskWaitsOn(jobId, add, remove, reason, actor, watchPath) == TaskJsonWriteStatus.Persisted;

    internal TaskJsonWriteStatus WriteTaskWaitsOn(
        string jobId, IReadOnlyList<TaskDependencyReference> add, IReadOnlyCollection<string> remove,
        string reason, string actor, string? watchPath)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return TaskJsonWriteStatus.Missing;
        var removed = remove.Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(key => key.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dependencies = (info.References?.DependsOn ?? [])
            .Where(edge => !removed.Contains(edge.Key))
            .Concat(add)
            .ToList();
        var references = TaskReferenceValidator.Normalize((info.References ?? new TaskReferences()) with
        {
            DependsOn = dependencies,
        });
        references = AuthorizeDependencyChanges(info, references);
        var status = TaskJsonFile.UpdateFieldWithStatus(info.FolderPath, "references", references, _logger, _keyFileWriter);
        if (status != TaskJsonWriteStatus.Persisted)
        {
            InvalidateUnconfirmedWrite(info, status);
            return status;
        }
        _timeline?.Append(info.FolderPath, new TimelineEvent
        {
            Ts = DateTime.UtcNow,
            Kind = TimelineEventKinds.DependencyChanged,
            Actor = actor,
            Summary = $"Waits-on dependencies changed: {reason.Trim()}",
            Details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["added"] = string.Join(",", add.Select(edge => edge.Key)),
                ["removed"] = string.Join(",", removed),
                ["reason"] = reason.Trim(),
            },
        });
        _logger.LogInformation(
            "task-waits-on-edited job={JobId} actor={Actor} added={Added} removed={Removed} reason={Reason}",
            jobId, actor, add.Count, removed.Count, reason.Trim());
        Updated(info);
        return status;
    }

    /// <summary>
    /// Coerce arbitrary user input into the tag-id grammar: lowercase ASCII
    /// letters, digits, and hyphens, length 1..32. Unknown characters are
    /// dropped (the spec calls for silent server-side stripping; an empty
    /// result is filtered upstream so an all-junk input becomes a no-op).
    /// </summary>
    public static string NormalizeTagId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim().ToLowerInvariant();
        var sb = new StringBuilder(Math.Min(s.Length, 32));
        foreach (var c in s)
        {
            if (sb.Length >= 32) break;
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') sb.Append(c);
            else if (c == ' ' || c == '_') sb.Append('-');
        }
        // collapse runs of '-' and trim
        var collapsed = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
        return collapsed;
    }

    // Compatibility for the boolean mutation service and typed task-access callers.
    public bool SetJobTitle(string jobId, string title, string? watchPath = null)
        => !string.IsNullOrWhiteSpace(title)
            && WriteJobTitle(jobId, title, watchPath).Status == TaskJsonWriteStatus.Persisted;

    internal TaskTextMutationResult WriteJobTitle(string jobId, string title, string? watchPath)
    {
        using var work = _scanner.BeginIndexWork("one-card-edit");
        return WriteTaskText(jobId, watchPath, "title", title.Trim());
    }

    internal TaskTextMutationResult WriteJobSummary(string jobId, string? summary, string? watchPath)
        => WriteTaskText(jobId, watchPath, "summary", TaskSummaryText.Normalize(summary));

    internal void PublishShortVersion(TaskInfo card, string language, string hash, string? answer)
    {
        // A rejected answer consumes this input. Only an unavailable model (null) should retry.
        var normalized = CardShortVersion.Normalize(answer);
        var text = CardShortVersion.Valid(normalized) ? normalized : null;
        object value = answer is null ? JsonSerializer.SerializeToElement<string?>(null) : new { text, hash };
        using var lane = _laneMutex.Acquire(card.WatchPath);
        var current = _scanner.FindJob(card.Id, card.WatchPath);
        if (current is null || current.TaskKey != card.TaskKey || !CardShortVersion.Eligible(current)
            || !string.Equals(current.FolderPath, card.FolderPath, StringComparison.Ordinal)
            || CardShortVersion.Digest(CardShortVersion.Input(current, language)) != hash) return;

        lock (TaskJsonFile.SyncRoot(current.FolderPath))
        {
            using var document = JsonDocument.Parse(TaskIndexWork.ReadText(Path.Combine(current.FolderPath, "task.json")));
            var raw = document.RootElement;
            var previousHash = CardShortVersion.Hash(raw);
            if (previousHash == hash || previousHash != card.ShortVersionHash
                || CardShortVersion.Text(raw) is not null && previousHash is null
                || BriefCheckEntry.ReadString(raw, "summary") != current.Summary
                || (BriefCheckEntry.ReadString(raw, "title") ?? "") != current.Title) return;
            var receipt = TaskJsonFile.UpdateFieldWithReceipt(current.FolderPath, "shortVersion", value, _logger, _keyFileWriter);
            if (receipt.Status == TaskJsonWriteStatus.Persisted) Updated(current);
            else InvalidateUnconfirmedWrite(current, receipt.Status);
        }
    }

    /// <summary>
    /// Stores a short brief in the card folder (AGT-5865). False when the card moved or its brief
    /// changed during the call; the stored one then stays.
    /// </summary>
    internal bool PublishShortBrief(TaskInfo card, ShortBrief shortBrief)
    {
        using var lane = _laneMutex.Acquire(card.WatchPath);
        var current = _scanner.FindJob(card.Id, card.WatchPath);
        if (current is null || current.TaskKey != card.TaskKey
            || !string.Equals(current.FolderPath, card.FolderPath, StringComparison.Ordinal)
            || ShortBrief.ReadBrief(current) is not { } brief || !shortBrief.Describes(brief)) return false;
        (_keyFileWriter ?? new AtomicJsonFileWriter())
            .ReplaceExisting(Path.Combine(current.FolderPath, ShortBrief.FileName), shortBrief.ToJson());
        return true;
    }

    internal TaskTextMutationResult WriteShortVersion(string jobId, string? text, string? watchPath)
        => WriteTaskText(jobId, watchPath, "shortVersion", CardShortVersion.Normalize(text));

    private TaskTextMutationResult WriteTaskText(string jobId, string? watchPath, string field, string? value)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info is null) return new(TaskJsonWriteStatus.Missing);

        // Hold the lane and file locks through history and publication. Read the previous
        // title from the same snapshot that the writer replaces.
        using var lane = _laneMutex.Acquire(info.WatchPath);
        lock (TaskJsonFile.SyncRoot(info.FolderPath))
        {
            var receipt = TaskJsonFile.UpdateFieldWithReceipt(info.FolderPath, field, value is null ? JsonSerializer.SerializeToElement<string?>(null) : value, _logger, _keyFileWriter);
            if (receipt.Status != TaskJsonWriteStatus.Persisted)
            {
                InvalidateUnconfirmedWrite(info, receipt.Status);
                return new(receipt.Status);
            }

            if (field == "title")
            {
                var previous = receipt.PreviousValue.ValueKind == JsonValueKind.String
                    ? receipt.PreviousValue.GetString() ?? "" : "";
                if (!string.Equals(previous, value, StringComparison.Ordinal))
                {
                    TitleHistoryLog.Append(info.FolderPath, new TaskTitleHistoryEntry
                    {
                        At = DateTime.UtcNow,
                        OldTitle = previous,
                        NewTitle = value ?? "",
                        Source = "api",
                    }, _logger);
                    _logger.LogInformation("title-changed jobId={JobId} old={Old} new={New}", jobId, previous, value);
                }
            }
            Updated(info);
            return new(receipt.Status, value, receipt.Revision);
        }
    }

    private void InvalidateUnconfirmedWrite(TaskInfo info, TaskJsonWriteStatus status)
    {
        if (status is TaskJsonWriteStatus.Uncertain or TaskJsonWriteStatus.Missing)
            _scanner.InvalidateCache(changedPath: Path.Combine(info.FolderPath, "task.json"));
    }

    public bool UpdateContextUsage(string jobId, ContextUsageSnapshot snapshot, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        // Context usage is refreshed on every CLI flush and is read from disk on demand.
        return TaskJsonFile.UpdateField(info.FolderPath, "contextUsage", snapshot, _logger, _keyFileWriter);
    }

    /// <summary>
    /// Application-owned write of the optional <c>phase</c> field on a job's
    /// <c>task.json</c>. Used by the orchestrator-intake hosted service to
    /// move a 2-ready card through <c>human-ready → intake-running →
    /// intake-passed | intake-blocked</c> without changing the filesystem
    /// state. Pass <see cref="LifecyclePhases.IsAllowed"/> values; an empty
    /// string clears the field. Validation against the state happens at the
    /// scanner so a corrupt write is rendered inert rather than fatal.
    /// </summary>
    /// <summary>Persists the intake's size estimate on task.json (AGT-4659).</summary>
    public bool SetJobEstimatedSize(string folderPath, string estimatedSize)
    {
        if (!Directory.Exists(folderPath)) return false;
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            if (TaskJsonFile.TryReadStringField(folderPath, "estimatedSize", _logger, out var current)
                && string.Equals(current, estimatedSize, StringComparison.Ordinal))
                return true;
            if (!TaskJsonFile.UpdateFields(
                folderPath,
                new Dictionary<string, object> { ["estimatedSize"] = estimatedSize },
                _logger, _keyFileWriter)) return false;
        }
        return Updated(folderPath);
    }

    public bool SetJobPhase(string folderPath, string? phase)
    {
        if (!Directory.Exists(folderPath)) return false;
        var normalizedPhase = phase ?? "";
        lock (TaskJsonFile.SyncRoot(folderPath))
        {
            if (TaskJsonFile.TryReadStringField(folderPath, "phase", _logger, out var currentPhase)
                && string.Equals(currentPhase ?? "", normalizedPhase, StringComparison.Ordinal))
            {
                // A previous rename can be visible before its directory flush succeeds.
                // Confirm that rename without rewriting the phase or its entry timestamp.
                try
                {
                    AtomicJsonFileWriter.FlushDirectory(Path.Combine(folderPath, "task.json"));
                    return true;
                }
                catch (DirectoryDurabilityException ex)
                {
                    _logger.LogError(ex, "Could not confirm task phase durability at {Dir}", folderPath);
                    return false;
                }
            }

            if (!TaskJsonFile.UpdateFields(
                folderPath,
                new Dictionary<string, object>
                {
                    ["phase"] = normalizedPhase,
                    ["phaseEnteredAt"] = string.IsNullOrWhiteSpace(phase)
                        ? ""
                        : DateTime.UtcNow.ToString("o"),
                },
                _logger, _keyFileWriter)) return false;
        }
        return Updated(folderPath);
    }

    private readonly object _releaseGate = new();

    /// <summary>
    /// Sets the explicit content-release approval consumed by release-gated
    /// dependsOn edges. Terminal lane movement intentionally does not call this
    /// method: approval must come from an operator, a dedicated release step, or
    /// the green-deploy policy the Owner switched on for the project.
    ///
    /// <para>AGT-2709: because nothing else in the lifecycle produces this
    /// decision, it gets its own <c>task_released</c> timeline row carrying the
    /// actor and the release-gated dependents it unblocks. <paramref name="actor"/>
    /// is a <see cref="TimelineActors"/> value; callers that are not an operator
    /// leave it null and the row is attributed to the system.</para>
    ///
    /// <para>AGT-5469: every row names the current delivery, so a release that a
    /// person takes back stays back for that delivery. The green-deploy policy
    /// passes <paramref name="policy"/>. It writes nothing when the card, its
    /// delivery or its last release decision changed since the policy decided,
    /// and it keeps no release that the timeline does not name.</para>
    /// </summary>
    public bool SetJobReleased(string jobId, bool released, string? watchPath = null, string? actor = null,
        PolicyRelease? policy = null)
    {
        lock (_releaseGate) return WriteReleased(jobId, released, watchPath, actor, policy);
    }

    private bool WriteReleased(string jobId, bool released, string? watchPath, string? actor, PolicyRelease? policy)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        var delivery = CurrentDelivery.Read(info.FolderPath)?.Sha;
        if (policy is not null && (_timeline is null || info.Released || !WaitsOnEvaluator.IsFulfilledState(info.State)
                || delivery != policy.Delivery || ReleaseDecision.Last(_timeline, info.FolderPath)?.At != policy.LastDecisionAt))
            return false;
        if (!TaskJsonFile.UpdateField(info.FolderPath, "released", released, _logger))
            return false;
        var dependents = ReleaseGatedDependentKeys(info);
        var details = new Dictionary<string, string>
        {
            ["released"] = released ? "true" : "false",
            ["dependents"] = string.Join(", ", dependents),
        };
        if (delivery is not null) details["delivery"] = delivery;
        if (policy is not null)
        {
            details["policy"] = AiOperatorDeciders.GreenDeployRelease;
            details["commit"] = policy.Commit;
            details["check"] = policy.Check;
        }
        var recorded = _timeline?.Append(
            info.FolderPath,
            TimelineEventKinds.TaskReleased,
            string.IsNullOrWhiteSpace(actor) ? TimelineActors.System : actor,
            summary: policy is not null ? $"Released by the green deploy policy. {policy.Reason}"
                : released ? "Released for release-gated dependents"
                : "Release withdrawn from release-gated dependents",
            details: details) ?? false;
        if (policy is not null && !recorded)
        {
            TaskJsonFile.UpdateField(info.FolderPath, "released", false, _logger);
            return false;
        }
        _logger.LogInformation(
            "task-release-set job={JobId} released={Released} dependents={Dependents}",
            jobId, released, dependents.Count);
        return Updated(info);
    }

    /// <summary>
    /// Stable keys of the tasks whose <c>dependsOn</c> edge to
    /// <paramref name="info"/> carries <c>releaseGate: true</c> - the dependents a
    /// release decision actually moves. Best-effort: a keyless task cannot be
    /// depended on, and an index miss records an empty list rather than failing
    /// the write.
    /// </summary>
    private List<string> ReleaseGatedDependentKeys(TaskInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.Key)) return [];
        try
        {
            return _scanner.GetCoreReferenceIndex()
                .Dependents(info.Key, TaskReferenceKinds.DependsOn)
                .Where(link => link.ReleaseGate && !string.IsNullOrWhiteSpace(link.SourceKey))
                .Select(link => link.SourceKey!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "TaskMutationService: best-effort release-gated dependent list for the timeline row.");
            return [];
        }
    }

    internal static List<TaskCommitInfo>? ReadPersistedCommitChain(string folderPath)
        => ReadPersistedCommitChain(folderPath, out _);

    internal static List<TaskCommitInfo>? ReadPersistedCommitChain(string folderPath, out Exception? error)
    {
        error = null;
        try
        {
            var taskJsonPath = Path.Combine(folderPath, "task.json");
            if (!File.Exists(taskJsonPath)) return [];
            var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                File.ReadAllText(taskJsonPath), TaskJsonFile.ReadOpts);
            if (doc == null) return [];

            var chain = new List<TaskCommitInfo>();
            if (doc.TryGetValue("commits", out var commitsEl)
                && commitsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in commitsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var parsed = JsonSerializer.Deserialize<TaskCommitInfo>(
                        item.GetRawText(), TaskJsonFile.ReadOpts);
                    if (parsed != null && !string.IsNullOrWhiteSpace(parsed.Sha))
                        chain.Add(parsed);
                }
                return chain;
            }

            if (doc.TryGetValue("commit", out var legacyEl)
                && legacyEl.ValueKind == JsonValueKind.Object)
            {
                var parsed = JsonSerializer.Deserialize<TaskCommitInfo>(
                    legacyEl.GetRawText(), TaskJsonFile.ReadOpts);
                if (parsed != null && !string.IsNullOrWhiteSpace(parsed.Sha))
                    chain.Add(parsed);
            }
            return chain;
        }
        catch (Exception ex)
        {
            SilentCatch.Note(
                ex,
                "TaskMutationService: best-effort persisted commit chain for generation union.");
            error = ex;
            return null;
        }
    }

    /// <summary>
    /// One-time compatibility migration for multi-repository attribution. The
    /// former message-only <c>[repository]</c> convention is parsed once and
    /// persisted as structured commit data; the subject remains unchanged.
    /// </summary>
    public int BackfillLegacyCommitRepositories()
    {
        var migrated = 0;
        foreach (var task in _scanner.ScanAllJobsWithArchive())
        {
            // AGT-4239: Git metadata is read only for a card this migration
            // actually rewrites. Preparing it for every card ran Git and a full
            // task-tree walk per card on every boot, and kept a 4,000-card
            // workspace unhealthy for longer than the deploy window.
            // The shared scan hydrates both legacy and array commits, including
            // archive. Only candidates need their pre-normalization wire fields.
            if (task.Commits.Count == 0) continue;
            if (NormalizeLegacyRepositories(ReadPersistedCommitChain(task.FolderPath)) is null) continue;
            var metadata = PrepareCommitMetadata(task.FolderPath, [], task);
            lock (TaskJsonFile.SyncRoot(task.FolderPath))
            {
                var normalized = NormalizeLegacyRepositories(ReadPersistedCommitChain(task.FolderPath));
                if (normalized is null || !WriteCommitState(task.FolderPath, ApplyCommitMetadata(normalized, metadata))) continue;
                migrated++;
            }
        }

        if (migrated > 0)
            _logger.LogInformation("commit-repository-backfill migratedTasks={Tasks}", migrated);
        return migrated;
    }

    /// <summary>The normalized chain, or null when no commit carries a legacy repository prefix.</summary>
    private static List<TaskCommitInfo>? NormalizeLegacyRepositories(List<TaskCommitInfo>? persisted)
    {
        if (persisted is null || persisted.Count == 0) return null;
        var changed = false;
        var normalized = persisted.Select(commit =>
        {
            var replacement = TaskCommitRepository.NormalizeLegacy(commit);
            changed |= !string.Equals(replacement.Repository, commit.Repository, StringComparison.Ordinal);
            return replacement;
        }).ToList();
        return changed ? normalized : null;
    }

    /// <summary>
    /// One-time, idempotent repair for live cards whose persisted commit entries
    /// pre-date Git-derived <c>filesChanged</c> and <c>files</c> metadata. Git is
    /// read-only; the only writes go through the ordinary commit-state boundary.
    /// Archived cards are deliberately excluded from the migration.
    /// </summary>
    public CommitMetadataBackfillResult BackfillMissingCommitMetadata()
    {
        if (_git is null) return new CommitMetadataBackfillResult(0, 0, 0);

        var repairedTasks = 0;
        var repairedCommits = 0;
        var unresolvedTasks = 0;
        foreach (var task in _scanner.ScanAllJobs()
                     .Where(task => !string.Equals(
                         task.State,
                         TaskStates.Archive,
                         StringComparison.OrdinalIgnoreCase)))
        {
            if (task.Commits.Count == 0) continue;
            var missing = ReadMissingCommitMetadataShas(task.FolderPath);
            if (missing.Count == 0) continue;

            var persisted = ReadPersistedCommitChain(task.FolderPath);
            if (persisted is null || persisted.Count == 0) continue;
            var enriched = EnrichCommitMetadataFromGit(
                task.FolderPath,
                persisted,
                out var resolved,
                task);
            if (missing.Any(sha => !ShaSetContains(resolved, sha)))
            {
                unresolvedTasks++;
                _logger.LogWarning(
                    "commit-metadata-backfill unresolved project={Project} job={JobId} missing={Missing}",
                    task.ProjectName,
                    task.Id,
                    string.Join(",", missing));
                continue;
            }

            lock (TaskJsonFile.SyncRoot(task.FolderPath))
            {
                var current = ReadPersistedCommitChain(task.FolderPath);
                if (current is null || !WriteCommitState(task.FolderPath,
                        ApplyCommitMetadata(current, enriched.Where(commit => ShaSetContains(resolved, commit.Sha)).ToList())))
                {
                    unresolvedTasks++;
                    continue;
                }
            }

            repairedTasks++;
            repairedCommits += missing.Count;
        }

        if (repairedTasks > 0)
        {
            _logger.LogInformation(
                "commit-metadata-backfill repairedTasks={Tasks} repairedCommits={Commits}",
                repairedTasks,
                repairedCommits);
        }
        return new CommitMetadataBackfillResult(
            repairedTasks,
            repairedCommits,
            unresolvedTasks);
    }

    private List<TaskCommitInfo> PrepareCommitMetadata(
        string folderPath, IReadOnlyList<TaskCommitInfo> incoming, TaskInfo? knownTask = null)
    {
        if (_git is null) return [];
        var candidates = (ReadPersistedCommitChain(folderPath) ?? [])
            .Concat(incoming).ToList();
        var enriched = EnrichCommitMetadataFromGit(folderPath, candidates, out var resolved, knownTask);
        return enriched.Where(commit => ShaSetContains(resolved, commit.Sha)).ToList();
    }

    private static List<TaskCommitInfo> ApplyCommitMetadata(
        IEnumerable<TaskCommitInfo> current, IReadOnlyList<TaskCommitInfo> metadata) =>
        current.Select(commit =>
        {
            var match = metadata.FirstOrDefault(candidate => string.Equals(
                candidate.Sha, commit.Sha, StringComparison.OrdinalIgnoreCase));
            return match is null ? commit : commit with { FilesChanged = match.FilesChanged, Files = match.Files };
        }).ToList();

    /// <summary>
    /// Resolves file metadata before the task-file transaction from Git
    /// truth. This keeps attribution, salvage, operator, recovery, and sweep
    /// producers from drifting according to which metadata they happened to
    /// supply. If the repository or object is unavailable, the supplied record
    /// is preserved rather than inventing a zero-file result.
    /// </summary>
    private List<TaskCommitInfo> EnrichCommitMetadataFromGit(
        string folderPath,
        IReadOnlyList<TaskCommitInfo> commits,
        out HashSet<string> resolvedShas,
        TaskInfo? knownTask = null)
    {
        resolvedShas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_git is null || commits.Count == 0) return commits.ToList();

        try
        {
            var normalizedFolder = NormalizePath(folderPath);
            if (knownTask is not null && string.Equals(NormalizePath(knownTask.FolderPath), normalizedFolder,
                    StringComparison.OrdinalIgnoreCase))
                return EnrichCommitMetadataAtRoot(knownTask, commits, resolvedShas);
            // The resident card of this folder names its repository; only a
            // folder the index does not know needs a look at every card.
            var task = _scanner.FindResidentByFolder(folderPath)
                ?? _scanner.ScanAllJobsWithArchive().FirstOrDefault(candidate =>
                    string.Equals(
                        NormalizePath(candidate.FolderPath),
                        normalizedFolder,
                        StringComparison.OrdinalIgnoreCase));
            if (task is null) return commits.ToList();

            var metadata = _git.GetCommitMeta(
                task.Id,
                task.WatchPath,
                commits.Select(commit => commit.Sha));
            var enriched = new List<TaskCommitInfo>(commits.Count);
            foreach (var commit in commits)
            {
                var resolvedSha = ResolveSha(metadata.Keys, commit.Sha);
                if (resolvedSha is null)
                {
                    enriched.Add(commit);
                    continue;
                }

                var files = _git.GetCommitFiles(task.Id, task.WatchPath, commit.Sha);
                enriched.Add(commit with
                {
                    FilesChanged = files.Count,
                    Files = files.Select(file => file.Path).ToList(),
                });
                resolvedShas.Add(resolvedSha);
            }
            return enriched;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "commit-metadata-enrichment failed folder={Folder}",
                folderPath);
            return commits.ToList();
        }
    }

    /// <summary>
    /// The same Git truth as the lookup path, for a card the sweep already
    /// holds: one repository resolution per card and root-scoped Git reads,
    /// with no task-index lookup per commit (AGT-4239).
    /// </summary>
    private List<TaskCommitInfo> EnrichCommitMetadataAtRoot(
        TaskInfo task, IReadOnlyList<TaskCommitInfo> commits, HashSet<string> resolvedShas)
    {
        var configured = _git!.ResolveRepoRoot(task);
        var root = configured is null ? null : GitService.ResolveToplevelOrNull(configured);
        if (root is null) return commits.ToList();
        var metadata = _git.GetCommitMetaAtRoot(root, commits.Select(commit => commit.Sha));
        var enriched = new List<TaskCommitInfo>(commits.Count);
        foreach (var commit in commits)
        {
            var resolvedSha = ResolveSha(metadata.Keys, commit.Sha);
            if (resolvedSha is null)
            {
                enriched.Add(commit);
                continue;
            }
            var files = _git.GetCommitFilesAtRoot(root, commit.Sha);
            enriched.Add(commit with
            {
                FilesChanged = files.Count,
                Files = files.Select(file => file.Path).ToList(),
            });
            resolvedShas.Add(resolvedSha);
        }
        return enriched;
    }

    private static HashSet<string> ReadMissingCommitMetadataShas(string folderPath)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var path = Path.Combine(folderPath, "task.json");
            if (!File.Exists(path)) return result;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (TryGetProperty(root, "commits", out var commits)
                && commits.ValueKind == JsonValueKind.Array)
            {
                foreach (var commit in commits.EnumerateArray())
                    AddWhenMetadataMissing(commit, result);
                return result;
            }

            if (TryGetProperty(root, "commit", out var legacy)
                && legacy.ValueKind == JsonValueKind.Object)
            {
                AddWhenMetadataMissing(legacy, result);
            }
        }
        catch (Exception ex)
        {
            SilentCatch.Note(
                ex,
                "TaskMutationService: best-effort missing commit metadata inspection.");
        }
        return result;
    }

    private static void AddWhenMetadataMissing(
        JsonElement commit,
        HashSet<string> result)
    {
        if (commit.ValueKind != JsonValueKind.Object
            || !TryGetProperty(commit, "sha", out var shaElement))
        {
            return;
        }
        var sha = shaElement.GetString();
        if (string.IsNullOrWhiteSpace(sha)) return;
        if (!TryGetProperty(commit, "filesChanged", out var filesChanged)
            || filesChanged.ValueKind != JsonValueKind.Number
            || !TryGetProperty(commit, "files", out var files)
            || files.ValueKind != JsonValueKind.Array)
        {
            result.Add(sha);
        }
    }

    private static bool TryGetProperty(
        JsonElement element,
        string name,
        out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;
            value = property.Value;
            return true;
        }
        value = default;
        return false;
    }

    private static string? ResolveSha(IEnumerable<string> fullShas, string sha)
    {
        if (string.IsNullOrWhiteSpace(sha)) return null;
        return fullShas.FirstOrDefault(candidate =>
            string.Equals(candidate, sha, StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith(sha, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShaSetContains(IReadOnlySet<string> shas, string sha)
        => ResolveSha(shas, sha) is not null;

    private static string NormalizePath(string path)
        => Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>
    /// Application-owned write of the append-only <c>provenance</c> object on a
    /// job's <c>task.json</c> (ASS-1724). The caller
    /// (<see cref="TaskProvenanceService"/>) owns the append semantics - it reads
    /// the current provenance off <see cref="TaskInfo"/>, adds one transition, and
    /// hands the merged record here for a replace-all write. Folder-only
    /// invalidation: provenance is not surfaced on the kanban card, so no SignalR
    /// push is needed; the read endpoint pulls it fresh on demand.
    /// </summary>
    public bool SetProvenanceOnFolder(string folderPath, TaskProvenance provenance)
    {
        if (!Directory.Exists(folderPath)) return false;
        return TaskJsonFile.UpdateField(folderPath, "provenance", provenance, _logger, _keyFileWriter)
            && Updated(folderPath);
    }

    /// <summary>
    /// Application-owned write of the <c>externalCompletion</c> object on a
    /// job's <c>task.json</c> (out-of-band task completion, §3 of
    /// <c>docs/concepts/out-of-band-task-completion.md</c>). Replace-all write:
    /// the external-completion endpoint owns the record and hands the finished
    /// shape here. Invalidates the scanner cache so the "extern erledigt" badge
    /// shows without waiting out the FileSystemWatcher debounce.
    /// </summary>
    public bool SetExternalCompletionOnFolder(string folderPath, ExternalCompletionInfo externalCompletion)
    {
        if (!Directory.Exists(folderPath)) return false;
        return TaskJsonFile.UpdateField(folderPath, "externalCompletion", externalCompletion, _logger, _keyFileWriter)
            && Updated(folderPath);
    }

    /// <summary>Creates a review follow-up with its scheduling edge in the first published snapshot.</summary>
    internal string? CreateReviewFollowUp(CreateTaskRequest req, TaskInfo source)
    {
        var sourceKey = source.Key ?? source.Id;
        var commits = source.Commits.Where(TaskCommitSupersession.IsEffectiveDelivery)
            .Select(commit => !string.IsNullOrWhiteSpace(commit.ResultSha) ? commit.ResultSha : commit.Sha)
            .Where(sha => !string.IsNullOrWhiteSpace(sha)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var delivery = commits.Length > 0 ? string.Join(", ", commits)
            : "not yet recorded; wait for the source card's current delivery integration";
        return CreateJob(req with
        {
            PromptMarkdown = $"{req.PromptMarkdown}\n\nParent delivery: {sourceKey}, commit(s): {delivery}. "
                + "Build on this delivery after it is integrated into the target branch.",
        }, new TaskReferences { DependsOn = [sourceKey], FollowUpOf = [sourceKey] });
    }

    internal string? ResolveCreationCli(CreateTaskRequest req)
    {
        if (!string.IsNullOrWhiteSpace(req.CliType)) return CliTypes.Normalize(req.CliType);
        var owner = _clients.Find(req.OwnerClientId ?? DefaultClientIdentity.Id);
        if (CliTypes.IsValid(owner?.DefaultCliType)) return CliTypes.Normalize(owner!.DefaultCliType);
        // Concept promotion resolves an unset route against the project's defaults.
        return TaskModes.IsConcept(req.Mode)
            || string.Equals(req.Agent, AgentTypes.Human, StringComparison.OrdinalIgnoreCase)
            ? null : CliTypes.Codex;
    }

    internal (string? Model, string? ThinkingLevel) ResolveCreationClientRoute(CreateTaskRequest req, string? cli)
    {
        var owner = _clients.Find(req.OwnerClientId ?? DefaultClientIdentity.Id);
        return owner?.DefaultModel is { } model && ModelMetadataRegistry.IsCompatibleWithCli(cli, model)
            && (string.IsNullOrWhiteSpace(owner.DefaultCliType)
                || string.Equals(cli, owner.DefaultCliType, StringComparison.OrdinalIgnoreCase))
            ? (model, owner.DefaultThinkingLevel)
            : (null, null);
    }

    public string? CreateJob(CreateTaskRequest req) => CreateJob(req, initialReferences: null);

    private static readonly JsonSerializerOptions MagazineJson = new(JsonSerializerDefaults.Web);

    internal IResult AttachMagazineDeliverable(TaskInfo expected, AttachMagazineDeliverableRequest request,
        string scope, string actor, TaskFileHistoryService history, AcceptedResearchArticlePublisher publisher, bool previewOnly)
    {
        var acceptedVersion = request.AcceptedResultVersion?.Trim().ToLowerInvariant();
        using var laneLock = _laneMutex.TryAcquireStrict(expected.WatchPath);
        if (laneLock is null)
            return Results.Conflict(new { error = "The card is moving. Retry the Magazine attachment." });

        MagazineDeliverableDeclaration declaration;
        lock (TaskJsonFile.SyncRoot(expected.FolderPath))
        {
            var task = ReadCurrentRoutingCard(expected);
            if (task is null || task.State != expected.State)
                return Results.Conflict(new { error = "The card changed while checking the declaration." });
            if (!MagazineDeliverableContract.IsResearch(task.Mode, task.Kind))
                return Results.BadRequest(new { error = "Only research cards can declare a Magazine destination." });
            var completed = task.State is TaskStates.Completed or TaskStates.Archive;
            if (completed != (acceptedVersion is not null))
                return Results.Conflict(new { error = "An accepted card requires an exact accepted result version." });

            var key = task.Key ?? task.Id;
            try
            {
                declaration = MagazineDeliverableContract.Declare(request.MagazineDeliverable, scope, key,
                    actor, DateTimeOffset.UtcNow, acceptedVersion);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            var preview = MagazineDeliverableContract.Preview(key, declaration);
            if (completed && !previewOnly && request.Confirmation != preview.Confirmation)
                return Results.Conflict(new { error = "Preview and confirm the exact audience and accepted result version." });
            var existing = task.MagazineDeliverable;
            var sameDeclaration = existing is not null && MagazineDeliverableContract.Preview(key, existing) == preview;
            if (existing is not null && !sameDeclaration
                && (existing.Scope != declaration.Scope || existing.Slug != declaration.Slug
                    || existing.TeamMemberId != declaration.TeamMemberId || existing.RoleId != declaration.RoleId
                    || existing.ReportingWindow != declaration.ReportingWindow
                    || completed && existing.Publication is { Status: "pending" or "published" }))
                return Results.Conflict(new { error = "This card already has a Magazine declaration." });

            MagazinePublication? publication = existing?.Publication;
            if (completed && !(sameDeclaration && publication is { Status: "pending" or "published" }))
            {
                var files = history.ReadMagazineResult(task, acceptedVersion);
                if (files is null)
                    return Results.Conflict(new { error = $"{key}: The requested version is not a known accepted Magazine bundle for this card." });
                if (!previewOnly)
                {
                    try { publication = publisher.StageAttachment(task, declaration, files); }
                    catch (MagazineException ex) { return Results.Conflict(new { error = $"{key}: {ex.Message}" }); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                    {
                        _logger.LogWarning(ex, "Could not stage Magazine attachment for {TaskKey}", key);
                        return Results.Conflict(new { error = $"{key}: Magazine publication could not be staged." });
                    }
                }
            }
            if (previewOnly) return Results.Ok(preview);
            if (sameDeclaration && (!completed || publication == existing?.Publication))
                declaration = existing!;
            else
            {
                var fields = new Dictionary<string, object>
                {
                    [ResearchMagazineDeliverable.Field] =
                        JsonSerializer.SerializeToElement(declaration, MagazineJson),
                };
                if (completed && publication is not null)
                    fields[AcceptedResearchArticlePublisher.PublicationField] =
                        JsonSerializer.SerializeToElement(publication, MagazineJson);
                if (!TaskJsonFile.UpdateFields(task.FolderPath, fields, _logger, _keyFileWriter))
                    return Results.Conflict(new { error = "The card changed before the declaration was saved." });
                declaration = declaration with { Publication = publication };
            }
        }

        Updated(expected);
        if (declaration.Publication is { Status: "pending" } staged)
            declaration = declaration with { Publication = publisher.Complete(staged) ?? staged };
        return Results.Ok(declaration);
    }

    internal string? CreateJobWithMagazineDeclaration(CreateTaskRequest request, MagazineDeliverableDeclaration? declaration,
        WatchPathEntry destination, TaskImprovement? improvement = null)
        => CreateJob(request, initialReferences: null, declaration: declaration, destination: destination, improvement: improvement);

    /// <summary>The stable key a create wrote to task.json, for the create answer.</summary>
    internal string? CreatedTaskKey(string jobId, WatchPathEntry destination)
        => _scanner.FindPublishedJob(jobId, destination.Path)?.Key;

    internal string? CreateSubAppCard(CreateTaskRequest request)
        => CreateJob(request, initialReferences: null, createExact: true);

    internal string? CreateTestFindingCard(CreateTaskRequest request)
        => CreateJob(request, initialReferences: null, createExact: true);

    internal string? CreateBenchmarkCard(CreateTaskRequest request)
        => CreateJob(request, initialReferences: null, createExact: true);

    internal string? CreateReviewGapFollowUp(CreateTaskRequest request)
        => CreateJob(request, initialReferences: null, createExact: true);

    internal string? CreateInstallationResearch(CreateTaskRequest req) =>
        CreateJob(req, initialReferences: null, authenticatedTeamMember: true);

    /// <summary>GP-D8 B: the server-side Steering case path, after its scoped admission.</summary>
    internal string? CreateSteeringCard(CreateTaskRequest req) =>
        AgentStudio.Runner.MonolithTransitionAdapter.IsSteeringCard(req.CreationSource)
            ? CreateJob(req, initialReferences: null, authenticatedTeamMember: true)
            : null;

    /// <summary>A card promoted from a concept; <paramref name="improvement"/> is null for every card without a loss to reduce.</summary>
    internal string? CreatePromotedCard(CreateTaskRequest request, TaskImprovement? improvement) =>
        CreateJob(request, initialReferences: null, improvement: improvement);

    internal string? CreatePlannedCard(CreateTaskRequest request, TaskReferences references) =>
        CreateJob(request, references, authenticatedTeamMember: true);

    internal string? CreateGoalBreachCard(CreateTaskRequest request) =>
        CreateJob(request, initialReferences: null, authenticatedTeamMember: true);

    internal string? CreatePostMergeTestRepair(string projectId, CreateTaskRequest req) =>
        CreateJob(req with
        {
            Project = projectId,
            CreationSource = HumanReviewEscalationCategories.PostMergeRepairCreationSource,
        }, initialReferences: null,
            authenticatedTeamMember: req.CreatedBy == AgentStudio.TeamMembers.LineGuardianStore.Principal(projectId));

    internal WatchPathEntry? ResolveCreationProject(CreateTaskRequest req)
    {
        var watchPaths = _scanner.GetWatchPaths();
        // D1: a caller addresses the target project by a path-free handle — a
        // short code / Kürzel (e.g. ASS) or a stable PROJ-NNN id (both survive a
        // folder move that a hard-coded path would not). The preferred `Project`
        // field wins; `WatchPath` is the deprecated fallback for legacy callers
        // and may itself carry a handle or a raw path. Resolution turns any of
        // these into the project's storage location; a plain path passes
        // through unchanged.
        var requestedHandle = string.IsNullOrWhiteSpace(req.Project) ? req.WatchPath : req.Project;
        var requestedPath = ResolveRequestedWatchPath(requestedHandle);
        // Path-aware project resolution. The previous ordinal, case-sensitive
        // `w.Path == req.WatchPath` compared the client's watchPath byte-for-byte
        // against the RESOLVED entry path (Path.GetFullPath, back-slashed on
        // Windows), so a create that posted the same directory with forward
        // slashes / a trailing separator / different drive-letter case matched
        // no entry and returned null → 409 "already exists or invalid input".
        // See WatchPathComparison (AGT-1940).
        return string.IsNullOrEmpty(requestedPath)
            ? watchPaths.FirstOrDefault()
            : watchPaths.FirstOrDefault(w => WatchPathComparison.PathsEqual(w.Path, requestedPath));
    }

    private string? CreateJob(CreateTaskRequest req, TaskReferences? initialReferences,
        bool authenticatedTeamMember = false, MagazineDeliverableDeclaration? declaration = null, WatchPathEntry? destination = null,
        bool createExact = false, TaskImprovement? improvement = null, QuickMark? quick = null)
    {
        if (TaskSummaryText.IsTooLong(req.Summary) || !CardShortVersion.Valid(req.ShortVersion)) return null;
        var entry = destination ?? ResolveCreationProject(req);
        if (entry == null) return null;
        var storedSource = req.CreationSource is { } source ? TeamMemberDataNames.LegacyToken(source.Trim()) : null;
        if (!authenticatedTeamMember && (storedSource?.StartsWith("installation-persona:", StringComparison.OrdinalIgnoreCase) == true
            || req.CreationSource?.Trim().StartsWith(AgentStudio.TeamMembers.TeamMemberCardPlanning.CreationSourcePrefix, StringComparison.OrdinalIgnoreCase) == true
            || storedSource?.StartsWith(AgentStudio.TeamMembers.TeamMemberGoals.BreachSourcePrefix, StringComparison.OrdinalIgnoreCase) == true
            || AgentStudio.Runner.MonolithTransitionAdapter.IsSteeringCard(req.CreationSource?.Trim())
            || TimelineActors.IsTeamMember(req.CreatedBy))) return null;
        if (!AgentStudio.Dispatch.DispatchSourceMetadata.Valid(req)) return null;

        var acceptanceScope = TaskAcceptanceScopes.Normalize(req.AcceptanceScope);
        if (req.AcceptanceScope is not null && acceptanceScope is null) return null;
        if (req.Kind is not null && !TaskKinds.All.Contains(req.Kind.Trim(), StringComparer.OrdinalIgnoreCase)) return null;
        if (req.Dossier != null && !ConceptDossierContract.IsDossierPath(req.Dossier.Path)) return null;

        // Backlog is the default landing lane when the caller supplies no
        // targetState. An explicit valid lane is authoritative. In particular,
        // operator and automation callers may intentionally create a card in a
        // review lane; silently clamping those requests to Backlog loses the
        // caller's routing decision and lets later guards misclassify the card.
        var isDecision = TaskKinds.IsDecision(req.Kind);
        // AGT-2795: a decision card is a decision request, not runnable work. Its
        // structured content is validated up front so a malformed request is
        // rejected before a card folder is created, and a default create lands it
        // in preparation with the decision badge rather than backlog.
        DecisionContent? decisionContent = null;
        if (isDecision)
        {
            decisionContent = (req.Decision ?? new DecisionContent()) with
            {
                Status = DecisionStatuses.Pending,
                ChosenOptionId = null,
                OwnAnswer = false,
                Rationale = null,
                DecidedBy = null,
                DecidedAt = null,
                RecordPath = null,
                DecisionId = null,
                History = [],
                Dependants = (req.Decision?.Dependants ?? [])
                    .Where(key => !string.IsNullOrWhiteSpace(key))
                    .Select(key => key.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                AppliesTo = (req.Decision?.AppliesTo ?? [])
                    .Where(key => !string.IsNullOrWhiteSpace(key))
                    .Select(key => key.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                RemindedAt = null,
                Decider = string.IsNullOrWhiteSpace(req.Decision?.Decider)
                    ? DecisionDeciders.Operator : req.Decision.Decider.Trim(),
            };
            if (DecisionCardPolicy.ValidateContent(decisionContent).Count > 0) return null;
        }

        var targetState = string.IsNullOrWhiteSpace(req.TargetState)
            ? isDecision ? TaskStates.Preparation : TaskStates.Backlog
            : TaskStates.All.Contains(req.TargetState, StringComparer.Ordinal)
                ? req.TargetState
                : null;
        if (targetState == null) return null;
        targetState = AgentStudio.Runner.MonolithTransitionAdapter.DispatchWaveLanding(targetState, req.WaveId,
            _dispatchSettings?.Get(entry.Name).DispatchMode ?? "off", isDecision);
        if (isDecision && targetState != TaskStates.Preparation) return null;
        // A new card has no review verdict, accepted epoch, or integration
        // proof. Protected lanes can only be entered through a guarded move.
        if (_guardedDelivery && AcceptanceIntegrationPolicy.IsIntegrationRequiredAtCreation(req)
            && targetState is (TaskStates.HumanReview
                or TaskStates.Completed or TaskStates.Archive))
            return null;

        // Sanitize ID: transliterate umlauts, lowercase, replace spaces with dashes, only allow safe chars
        var baseSlug = string.IsNullOrWhiteSpace(req.Id)
            ? ToSlug(req.Title)
            : req.Id;
        if (string.IsNullOrEmpty(baseSlug)) return null;

        string? taskKey;
        string storageId;
        int storageNumber;
        string jobId;
        string jobDir;
        int resolvedOrder;
        // An id or key is accepted by the same unscoped task routes. Reserve
        // all aliases across projects before creating a folder, so one project
        // cannot shadow another project's card during authorization.
        // Capture resident identities before the create lock. A refresh may be
        // running, but creates must not queue behind a workspace scan.
        IReadOnlyList<TaskInfo> jobs;
        using (TaskSwitchTrace.Span("mutation.lookup")) jobs = _scanner.GetResidentIdentityFacts();
        IDisposable laneLock;
        using (TaskSwitchTrace.Span("mutation.lock")) laneLock = _laneMutex.Acquire(entry.Path);
        using (laneLock)
        using (TaskSwitchTrace.Span("mutation.key"))
        {
            lock (_createIdentityLock)
            {
                taskKey = MintTaskKey(entry.Path, jobs);
                var used = jobs
                    .SelectMany(job => new[] { job.Id, job.Key, job.TaskKey, TaskCoreRecord.Limit(job.Id, 128) })
                    .Where(identity => !string.IsNullOrWhiteSpace(identity))
                    .Select(identity => identity!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                // Promotion supplies a stable child id. A retry must recover the
                // existing card, never let EnsureUniqueJobId add a suffix.
                if ((req.CreationSource?.StartsWith("concept-promotion:", StringComparison.Ordinal) == true
                        || req.CreationSource?.StartsWith("decision-apply:", StringComparison.Ordinal) == true
                        || storedSource?.StartsWith("persona-proposal:", StringComparison.Ordinal) == true
                        || (authenticatedTeamMember && !string.IsNullOrWhiteSpace(req.Id)))
                    && used.Contains(baseSlug))
                    return null;
                var foreign = jobs
                    .Where(job => !WatchPathComparison.PathsEqual(job.WatchPath, entry.Path))
                    .SelectMany(job => new[] { job.Id, job.Key, job.TaskKey, TaskCoreRecord.Limit(job.Id, 128) })
                    .Where(identity => !string.IsNullOrWhiteSpace(identity))
                    .Select(identity => identity!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var reserved in _reservedJobIds.Values)
                    used.UnionWith(reserved);
                foreach (var (path, reserved) in _reservedJobIds)
                    if (!WatchPathComparison.PathsEqual(path, entry.Path)) foreign.UnionWith(reserved);
                var matchesForeignKeyPattern = _projectRegistry.List().Any(project =>
                    !WatchPathComparison.PathsEqual(project.StorageLocation, entry.Path)
                    && TaskKeyNumbers.TryParse(baseSlug, project.ShortCode, out _));
                if (!string.IsNullOrWhiteSpace(req.Id)
                    && (foreign.Contains(baseSlug)
                        || foreign.Contains(TaskCoreRecord.Limit(baseSlug, 128)!)
                        || matchesForeignKeyPattern))
                    return null;
                // A title-derived slug is free to take a suffix even when its
                // first spelling resembles another project's task key.
                if (matchesForeignKeyPattern) used.Add(baseSlug);
                if (taskKey is not null)
                {
                    var project = _projectRegistry.FindByStorageLocation(entry.Path)!;
                    while (used.Contains(taskKey)
                        || (TaskStorageLayout.TryParseKeyNumber(taskKey, out var candidateNumber)
                            && Directory.Exists(TaskStorageLayout.JobDir(entry.Path, candidateNumber, taskKey))))
                        taskKey = $"{project.ShortCode}-{_projectRegistry.IssueNextTaskKey(project.Id)}";
                }

                if (createExact && used.Contains(baseSlug)) return null;
                jobId = EnsureUniqueJobId(entry.Path, baseSlug, used);
                if (taskKey is not null)
                    _reservedJobIds.GetOrAdd(entry.Path, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase))
                        .Add(taskKey);
                storageId = taskKey ?? baseSlug;
                TaskStorageLayout.TryParseKeyNumber(storageId, out storageNumber);
                jobDir = TaskStorageLayout.JobDir(entry.Path, storageNumber, storageId);
                for (var suffix = 2; Directory.Exists(jobDir); suffix++)
                {
                    storageId = $"{taskKey ?? baseSlug}-{suffix}";
                    TaskStorageLayout.TryParseKeyNumber(storageId, out storageNumber);
                    jobDir = TaskStorageLayout.JobDir(entry.Path, storageNumber, storageId);
                }
                if (declaration is { Slug.Length: 0 })
                {
                    var slug = storageId.ToLowerInvariant();
                    if (!MagazineDeliverableContract.SlugPattern().IsMatch(slug)) return null;
                    declaration = declaration with { Slug = slug };
                }
                Directory.CreateDirectory(jobDir);
                var orderKey = entry.Path + "::" + targetState;
                var laneOrders = jobs
                    .Where(job => WatchPathComparison.PathsEqual(job.WatchPath, entry.Path)
                        && job.State == targetState)
                    .Select(job => job.Order);
                var residentMax = laneOrders.DefaultIfEmpty().Max();
                var nextOrder = Math.Max(residentMax, _lastCreateOrder.GetValueOrDefault(orderKey)) + 10;
                resolvedOrder = quick is null
                    ? AgentStudio.Runner.MonolithTransitionAdapter.DispatchWaveOrder(req.Order, nextOrder, req.WaveId)
                    : FirstReadyOrder(laneOrders);
                _lastCreateOrder[orderKey] = Math.Max(residentMax, resolvedOrder);
            }
        }
        if (!string.Equals(jobId, baseSlug, StringComparison.Ordinal))
        {
            _logger.LogInformation(
                "job-slug-deduped baseSlug={BaseSlug} resolvedSlug={ResolvedSlug} watchPath={WatchPath} targetState={TargetState}",
                baseSlug, jobId, entry.Path, targetState);
        }

        var ownerClientId = !string.IsNullOrWhiteSpace(req.OwnerClientId)
            ? req.OwnerClientId!
            : DefaultClientIdentity.Id;

        // Materialize effective agent/cliType/model from the owner's
        // client defaults when the request does not carry explicit values.
        // This prevents the old "agent: human, cliType: null, model: null"
        // triple that was misleading on the card and in the dataset.
        var ownerIdentity = _clients.Find(ownerClientId);
        var effectiveCliType = ResolveCreationCli(req);
        var effectiveModel = !string.IsNullOrWhiteSpace(req.Model)
            ? req.Model.Trim()
            : ownerIdentity?.DefaultModel;
        effectiveModel = ModelMetadataRegistry.NormalizeForCli(effectiveCliType, effectiveModel);
        var effectiveThinkingLevel = ModelMetadataRegistry.ResolveThinkingLevel(
            effectiveCliType,
            effectiveModel,
            !string.IsNullOrWhiteSpace(req.ThinkingLevel)
                ? req.ThinkingLevel
                : ownerIdentity?.DefaultThinkingLevel);
        var effectiveAgent = string.Equals(req.Agent, AgentTypes.Human, StringComparison.OrdinalIgnoreCase)
            ? AgentTypes.Human
            : effectiveCliType ?? req.Agent;

        var materializedFromDefaults = effectiveCliType != null && string.IsNullOrWhiteSpace(req.CliType);
        if (materializedFromDefaults)
        {
            _logger.LogInformation(
                "job-defaults-materialized jobId={JobId} owner={Owner} agent={Agent} cliType={CliType} model={Model}",
                jobId, ownerClientId, effectiveAgent, effectiveCliType, effectiveModel);
        }

        var jobJson = new Dictionary<string, object?>
        {
            ["id"] = jobId,
            ["title"] = req.Title,
            ["createdAt"] = DateTime.UtcNow.ToString("o"),
            ["creationSource"] = string.IsNullOrWhiteSpace(req.CreationSource) ? "human" : req.CreationSource.Trim(),
            ["waveId"] = req.WaveId?.Trim(),
            ["citedPaths"] = req.CitedPaths.Select(p => p.Trim()).Distinct(StringComparer.Ordinal).ToArray(),
            ["createdBy"] = string.IsNullOrWhiteSpace(req.CreatedBy) ? ownerClientId : req.CreatedBy.Trim(),
            // Lane-entry sort anchor: a freshly created task has just entered
            // its initial lane, so stamp it now. Re-stamped on every move.
            ["enteredLaneAt"] = DateTime.UtcNow.ToString("o"),
            ["state"] = targetState,
            ["order"] = resolvedOrder,
            ["agent"] = effectiveAgent,
            ["ownerClientId"] = ownerClientId
        };
        if (quick is not null) jobJson[QuickMark.FieldName] = quick;
        if (req.TriggeredBy is { } triggeredBy)
            jobJson["triggeredBy"] = triggeredBy;
        if (TaskSummaryText.Normalize(req.Summary) is { } summary)
            jobJson["summary"] = summary;
        if (CardShortVersion.Normalize(req.ShortVersion) is { } shortVersion)
            jobJson["shortVersion"] = shortVersion;
        if (initialReferences is not null)
            jobJson["references"] = initialReferences;
        if (acceptanceScope is not null)
            jobJson["acceptanceScope"] = acceptanceScope;
        if (improvement is not null)
            jobJson[TaskImprovement.FieldName] = improvement;
        if (!string.IsNullOrWhiteSpace(effectiveModel))
            jobJson["model"] = effectiveModel;
        jobJson["modelExplicit"] = req.ModelExplicit ?? !string.IsNullOrWhiteSpace(req.Model);
        if (!string.IsNullOrWhiteSpace(effectiveThinkingLevel))
            jobJson["thinkingLevel"] = effectiveThinkingLevel;
        jobJson["thinkingLevelExplicit"] = req.ThinkingLevelExplicit ?? !string.IsNullOrWhiteSpace(req.ThinkingLevel);
        if (!string.IsNullOrWhiteSpace(effectiveCliType))
            jobJson["cliType"] = effectiveCliType;
        // Keep the normalized card kind explicit in new task metadata.
        jobJson["kind"] = TaskKinds.Normalize(req.Kind);
        if (req.Dossier is { Path.Length: > 0 })
            jobJson["dossier"] = req.Dossier;
        // Execution mode (coding|planning|research) + web-access. mode is always
        // written; web access defaults by mode when the request omits it
        // (research on, else off) - see planning-research-task-kinds note.
        var effectiveMode = TaskModes.Normalize(req.Mode);
        jobJson["mode"] = effectiveMode;
        if (req.NoBranchExpected || isDecision || AcceptanceIntegrationPolicy.IsNoBranchTaskType(req.TaskType))
            jobJson["noBranchExpected"] = true;
        // AGT-2795: persist the validated decision content on a decision card.
        if (isDecision && decisionContent != null)
            jobJson["decision"] = decisionContent;
        if (req.RequiresIntegration.HasValue)
            jobJson["requiresIntegration"] = req.RequiresIntegration.Value;
        jobJson["allowWebAccess"] = req.AllowWebAccess ?? (effectiveMode == TaskModes.Research);
        if (req.Fixture)
            jobJson["fixture"] = true;

        // taskType is always written so a fresh task.json carries an explicit
        // value. Legacy folders without the field render as Chore (the
        // scanner's lazy default), so we only emit it on create.
        jobJson["taskType"] = TaskTypes.Normalize(req.TaskType);

        if (req.Tags is { Count: > 0 })
        {
            jobJson["tags"] = req.Tags
                .Select(NormalizeTagId)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        jobJson["key"] = storageId;
        // AGT-4727: a card created directly in Ready starts with its brief check
        // pending, in the same write that makes it visible to claimers.
        if (targetState == TaskStates.Ready && _briefCheck?.ForCreate(entry.Name, req.CreationSource, req.Summary,
                declaration is null ? req.PromptMarkdown
                    : MagazineDeliverableContract.Instructions(req.PromptMarkdown, declaration)) is { } briefCheck)
            jobJson[BriefCheckGate.Field] = briefCheck;
        if (declaration is not null)
            jobJson[ResearchMagazineDeliverable.Field] = JsonSerializer.SerializeToElement(declaration, MagazineJson);

        using (TaskSwitchTrace.Span("mutation.write"))
        {
            var metadataPath = Path.Combine(jobDir, "task.json");
            var metadata = JsonSerializer.Serialize(jobJson, new JsonSerializerOptions { WriteIndented = true });
            var promptPath = Path.Combine(jobDir, "prompt.md");
            var prompt = declaration is null ? req.PromptMarkdown
                : MagazineDeliverableContract.Instructions(req.PromptMarkdown, declaration);
            if (authenticatedTeamMember || declaration is not null || createExact || req.TriggeredBy is not null)
            {
                // The scanner only recognizes a card once its metadata is
                // visible. Publish it after the required prompt is written.
                if (createExact)
                    (_keyFileWriter ?? new AtomicJsonFileWriter()).Write(promptPath, prompt!);
                else
                    File.WriteAllText(promptPath, prompt!);
                (_keyFileWriter ?? new AtomicJsonFileWriter()).Write(metadataPath, metadata);
            }
            else
            {
                File.WriteAllText(metadataPath, metadata);
                if (!string.IsNullOrWhiteSpace(prompt))
                    File.WriteAllText(promptPath, prompt);
            }
        }

        var location = TaskStorageLayout.Location(storageNumber, storageId);
        using (TaskSwitchTrace.Span("mutation.index"))
            TaskLayoutIndex.Upsert(entry.Path, storageId, location, targetState, _logger);

        // ADR-0049: open the per-job timeline with prompt_created so the
        // Overview strip has something to render before the first agent run.
        using (TaskSwitchTrace.Span("mutation.timeline"))
        {
        _timeline?.Append(
            jobDir,
            TimelineEventKinds.PromptCreated,
            authenticatedTeamMember ? req.CreatedBy!
                : string.Equals(req.CreationSource, TimelineActors.Orchestrator, StringComparison.OrdinalIgnoreCase)
                ? TimelineActors.Orchestrator
                : TimelineActors.ForAutomatedCreator(req.CreatedBy)
                    ?? (string.IsNullOrWhiteSpace(req.Agent) ? TimelineActors.System : TimelineActors.Human(ownerClientId)),
            summary: string.IsNullOrWhiteSpace(req.Title) ? $"Task {jobId} created" : $"Task created: {req.Title}",
            payloadRef: "prompt.md",
            details: new()
            {
                ["targetState"] = targetState ?? string.Empty,
                ["agent"] = effectiveAgent ?? string.Empty,
                ["creationSource"] = string.IsNullOrWhiteSpace(req.CreationSource) ? "human" : req.CreationSource.Trim(),
                ["createdBy"] = string.IsNullOrWhiteSpace(req.CreatedBy) ? ownerClientId : req.CreatedBy.Trim(),
            });

        // AGT-2795: a decision card opens its ledger with decision_requested so
        // its history shows the fork the moment it is raised.
        if (isDecision && decisionContent != null)
            _timeline?.Append(
                jobDir,
                TimelineEventKinds.DecisionRequested,
                string.Equals(req.CreationSource, TimelineActors.Orchestrator, StringComparison.OrdinalIgnoreCase)
                    ? TimelineActors.Orchestrator
                    : TimelineActors.Human(ownerClientId),
                summary: string.IsNullOrWhiteSpace(decisionContent.Question)
                    ? "Decision requested"
                    : $"Decision requested: {decisionContent.Question}",
                details: new()
                {
                    ["decider"] = decisionContent.Decider,
                    ["options"] = decisionContent.Options.Count.ToString(),
                });
        if (isDecision && decisionContent != null)
            _activityFeed?.Append(entry.Path, new OrchestratorLogEntry
            {
                Kind = OrchestratorLogKinds.Decision,
                Topic = OrchestratorLogTopics.DecisionCard,
                Summary = $"Decision requested: {decisionContent.Question}",
                JobId = jobId,
            });
        }

        using (TaskSwitchTrace.Span("mutation.publish"))
            _scanner.PublishCreatedFromFolder(jobDir, entry.Path, entry.Name, targetState ?? string.Empty);
        // Push a typed jobCreated to connected clients so other tabs render
        // the new card within ~1s instead of waiting for the next board poll.
        // Resolve the just-written TaskInfo so the bridge can ship the canonical
        // row; on the rare miss the bridge falls back to a bulk re-pull.
        var created = _scanner.FindPublishedJob(jobId, entry.Path);
        _notifier.PublishCreated(created?.ProjectName ?? string.Empty, jobId, entry.Path);
        return jobId;
    }

    /// <summary>
    /// Resolves the caller-supplied project handle to a filesystem watchPath.
    /// The external API contract addresses projects by a stable, path-free
    /// handle so the FS layout never leaks into the wire:
    /// <list type="bullet">
    /// <item><c>PROJ-NNN</c> — the stable project id (survives a folder move).</item>
    /// <item>a short code / Kürzel (e.g. <c>ASS</c>) — the human handle.</item>
    /// </list>
    /// A value that is neither (an absolute path from a legacy/deprecated
    /// caller) passes through unchanged so existing consumers keep working
    /// during the watchPath-encapsulation migration.
    /// </summary>
    private string? ResolveRequestedWatchPath(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return requested;
        var trimmed = requested.Trim();

        if (trimmed.StartsWith("PROJ-", StringComparison.OrdinalIgnoreCase))
        {
            var byId = _projectRegistry.FindById(trimmed);
            if (byId is { StorageLocation: { Length: > 0 } storageById })
            {
                _logger.LogInformation(
                    "create-by-project-id projectId={ProjectId} resolvedWatchPath={WatchPath}",
                    trimmed, storageById);
                return storageById;
            }

            _logger.LogWarning("create-by-project-id-unresolved projectId={ProjectId}", trimmed);
            return requested;
        }

        // Short code (Kürzel) — only when the token cannot be a filesystem path.
        // Codes are 2–6 chars of A–Z/0–9, so anything holding a path separator,
        // drive colon, or dot is treated as a raw path and passed through.
        if (LooksLikeShortCode(trimmed))
        {
            var byCode = _projectRegistry.FindByShortCode(trimmed);
            if (byCode is { StorageLocation: { Length: > 0 } storageByCode })
            {
                _logger.LogInformation(
                    "create-by-short-code shortCode={ShortCode} resolvedWatchPath={WatchPath}",
                    trimmed, storageByCode);
                return storageByCode;
            }
            // Not a known code: fall through and treat the value as a raw path.
        }

        return requested;
    }

    /// <summary>
    /// True when <paramref name="value"/> has the shape of a project short code
    /// (Kürzel): 2–6 chars of A–Z/0–9 and no filesystem-path markers. Used to
    /// decide whether a create handle should be resolved via the registry
    /// before falling back to treating it as an absolute watchPath.
    /// </summary>
    private static bool LooksLikeShortCode(string value)
    {
        if (value.Length is < 2 or > 6) return false;
        foreach (var ch in value)
        {
            var isUpper = ch is >= 'A' and <= 'Z';
            var isLower = ch is >= 'a' and <= 'z';
            var isDigit = ch is >= '0' and <= '9';
            if (!isUpper && !isLower && !isDigit) return false;
        }
        return true;
    }

    private string EnsureUniqueJobId(string watchPath, string baseSlug, HashSet<string> used)
    {
        var reserved = _reservedJobIds.GetOrAdd(watchPath,
            _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (!used.Contains(baseSlug))
        {
            reserved.Add(baseSlug);
            return baseSlug;
        }
        for (var suffix = 2; ; suffix++)
        {
            var candidate = $"{baseSlug}-{suffix}";
            if (used.Contains(candidate)) continue;
            reserved.Add(candidate);
            return candidate;
        }
    }

    internal bool IsReservedIdentity(string identity)
    {
        lock (_createIdentityLock)
            return _reservedJobIds.Values.Any(reserved => reserved.Contains(identity));
    }

    public bool UpdateJobFile(string jobId, string fileName, string content, string? watchPath = null,
        string? actor = null)
    {
        var allowed = new[] { "prompt.md" };
        if (!allowed.Contains(fileName)) return false;

        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;

        // Liveness (is a CLI actually running?) is checked by the endpoint via
        // TaskRunnerService.IsJobLive - the "3-progress" folder alone is not a
        // reliable signal because jobs stay there after stop / crash / restart.

        var filePath = Path.Combine(info.FolderPath, fileName);
        var previousBrief = File.Exists(filePath) ? File.ReadAllText(filePath) : string.Empty;
        WriteAllTextWithRetry(filePath, content);
        if (string.Equals(fileName, "prompt.md", StringComparison.OrdinalIgnoreCase))
        {
            var previousVersion = AgentStudio.Runner.RunDispositionPolicy.BriefVersion(previousBrief);
            var currentVersion = BriefVersionStore.Record(info.FolderPath, content, previousBrief);
            if (!string.Equals(previousVersion, currentVersion, StringComparison.OrdinalIgnoreCase))
                _timeline?.Append(info.FolderPath, TimelineEventKinds.BriefChanged,
                    actor ?? TimelineActors.System,
                    $"Brief changed from {previousVersion} to {currentVersion}.",
                    details: new Dictionary<string, string>
                    {
                        ["fromVersion"] = previousVersion,
                        ["toVersion"] = currentVersion,
                    });
        }
        // prompt.md does not affect kanban-card fields, but UpdateJobFile is
        // user-initiated (edit prompt) and the next read should see the
        // change for any consumer that pulls TaskDetail with the prompt body.
        return Updated(info);
    }

    /// <summary>
    /// Writes a text file tolerating transient Windows file-locks. The file
    /// can be briefly held by editors (VSCode), search indexers, AV scanners,
    /// or our own readers (status panel, log panel). A short retry loop with
    /// FileShare.ReadWrite avoids surfacing an HTTP 500 to the user for what
    /// is almost always a sub-second contention.
    /// </summary>
    private static void WriteAllTextWithRetry(string filePath, string content)
    {
        const int maxAttempts = 8;
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        IOException? last = null;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    filePath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                stream.Write(bytes, 0, bytes.Length);
                return;
            }
            // A missing folder is a moved task, not a lock; waiting cannot fix it.
            catch (IOException ex) when (attempt < maxAttempts - 1
                && ex is not DirectoryNotFoundException and not FileNotFoundException)
            {
                last = ex;
                Thread.Sleep(50 * (attempt + 1));
            }
        }
        if (last != null) throw last;
    }

    /// <summary>
    /// Saves a binary attachment (typically a pasted/dropped screenshot) into the job folder's
    /// <c>attachments/</c> subdirectory and returns the stored file name. Reused inside the prompt
    /// editor as a relative reference (<c>![alt](attachments/abc.png)</c>) so the CLI agent can
    /// resolve the same image directly from disk via the relative path in <c>prompt.md</c>.
    /// </summary>
    public (string? FileName, string? Error) SaveAttachment(string jobId, string? watchPath, byte[] content, string? originalFileName, string? contentType)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return (null, "Job not found");
        if (content.Length == 0) return (null, "Empty file");
        if (content.Length > 10 * 1024 * 1024) return (null, "File too large (max 10 MB)");

        var ext = ResolveImageExtension(originalFileName, contentType);
        if (ext == null) return (null, "Unsupported file type - only png, jpg, gif, webp allowed");

        var attachmentsDir = Path.Combine(info.FolderPath, "attachments");
        Directory.CreateDirectory(attachmentsDir);

        // Short random ID keeps generated markdown readable; collisions are vanishingly rare
        // inside one job folder (~16M IDs at 4 bytes hex).
        string fileName;
        string fullPath;
        do
        {
            fileName = $"{Guid.NewGuid():N}"[..8] + ext;
            fullPath = Path.Combine(attachmentsDir, fileName);
        } while (File.Exists(fullPath));

        File.WriteAllBytes(fullPath, content);
        return (fileName, null);
    }

    private static string? ResolveImageExtension(string? originalFileName, string? contentType)
    {
        var ext = string.IsNullOrWhiteSpace(originalFileName)
            ? null
            : Path.GetExtension(originalFileName).ToLowerInvariant();

        if (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp") return ext == ".jpeg" ? ".jpg" : ext;

        return contentType?.ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/jpeg" or "image/jpg" => ".jpg",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            _ => null
        };
    }

    // Per-instance synchronization checkpoints keep race regressions deterministic.
    internal Action<string>? PendingIntentCheckpoint { get; set; }

    /// <summary>
    /// Persist a user follow-up as a saved <see cref="PendingIntent"/> on the
    /// target job. Used by the busy-project queue path: when the user sends a
    /// follow-up to a job that is not the project's current active job, the
    /// intent is saved here, the job is later promoted to <c>2-ready</c>, and
    /// the auto-pickup loop consumes the saved intent on its next tick.
    /// Latest-wins: a second save overwrites the first.
    /// </summary>
    public PendingIntent? SavePendingIntent(
        string jobId,
        string mode,
        string prompt,
        string reason,
        string? activeJobId,
        string? watchPath = null,
        ModelFallbackInfo? modelFallback = null,
        string? author = null,
        RunTriggerMetadata? triggerMetadata = null,
        string? intentId = null, bool protectExisting = false, string? decisionId = null, bool useCardRoute = false)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return null;
        using var pendingIntentLock = AcquireRoutingLock(info.FolderPath);
        var intent = new PendingIntent
        {
            IntentId = intentId ?? Guid.NewGuid().ToString("N"),
            Mode = ContinueModes.Normalize(mode),
            Prompt = prompt ?? string.Empty,
            SavedAt = DateTime.UtcNow,
            SavedReason = string.IsNullOrWhiteSpace(reason) ? "project-busy" : reason,
            Author = string.IsNullOrWhiteSpace(author) ? null : author.Trim(),
            TriggeredBy = triggerMetadata?.TriggeredBy,
            TriggerReason = triggerMetadata?.TriggerReason,
            SavedAgainstActiveJobId = activeJobId,
            ModelFallback = modelFallback,
            UseCardRoute = useCardRoute,
        };
        try
        {
            var path = Path.Combine(info.FolderPath, "pending-intent.json");
            if (protectExisting)
            {
                if (File.Exists(Path.Combine(info.FolderPath, "pending-intent.consumed.json"))) return null;
                if (File.Exists(path))
                {
                    var existing = JsonSerializer.Deserialize<PendingIntent>(File.ReadAllText(path), TaskJsonFile.ReadOpts);
                    return existing?.IntentId == intentId && existing?.Prompt == prompt ? existing : null;
                }
            }
            var document = JsonSerializer.SerializeToNode(intent, _pendingIntentWriteOpts)!.AsObject();
            if (decisionId is not null)
                document["decision"] = JsonSerializer.SerializeToNode(new { triggeredBy = decisionId });
            if (File.Exists(path) && ReadDecisionRound(path) is { } previous &&
                previous.Id != intent.IntentId && !RecordDecisionRound(info.FolderPath, previous.TriggeredBy, previous.Id))
                return null;
            (_keyFileWriter ?? new AtomicJsonFileWriter()).ReplaceExisting(
                path, document.ToJsonString(_pendingIntentWriteOpts));
            DeliveryFailureEvidence.FinishDeferredClear(info.FolderPath);
            // The durable intent already supersedes the last run's quota plan.
            // Clear the badge only after the replacement prompt is safe.
            if (useCardRoute) QuotaFallbackMarker.Clear(info.FolderPath, _logger);
            // PendingIntent appears on TaskInfo (kanban card shows the intent),
            // so the next read of the board must see it. Only this card changed.
            _scanner.PublishRoutingFromFolder(info.FolderPath, info.WatchPath, info.ProjectName, info.State);
            return intent;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save pending-intent.json for {JobId}", jobId);
            return null;
        }
    }

    internal static (string Id, string TriggeredBy)? ReadDecisionRound(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return DecisionRound(document.RootElement);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException) { return null; }
    }

    private static (string Id, string TriggeredBy)? DecisionRound(JsonElement value) =>
        value.TryGetProperty("decision", out var nested) && nested.TryGetProperty("triggeredBy", out var trigger)
            && trigger.GetString() is { } decision && value.TryGetProperty("intentId", out var id)
            && id.GetString() is { } intent ? (intent, decision) : null;

    internal bool RecordDecisionRound(string folder, string decisionId, string roundId, string? runId = null,
        string? author = null) => _timeline?.Append(folder, TimelineEventKinds.FollowUpQueued,
            author ?? TimelineActors.System, "Continue round linked to its triggering decision.", runId: runId,
            details: new() { ["triggeredBy"] = decisionId, ["intentId"] = roundId }) == true;

    private static readonly JsonSerializerOptions _pendingIntentWriteOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>
    /// Reserves a saved pending intent for one pickup. Returns null when there
    /// is nothing to reserve. The file is renamed to
    /// <c>pending-intent.consumed.json</c> until the worker-start prompt hash is
    /// acknowledged. If the caller's run fails to spawn, the rollback rule is
    /// to rename it back so the next tick retries instead of losing the user's
    /// input; see
    /// <see cref="RollbackStashedPendingIntent"/>, which only the run that
    /// stashed the intent may call. An existing reservation is never replaced
    /// by a later pickup.
    /// </summary>
    public PendingIntent? ReadAndStashPendingIntent(string jobFolder)
    {
        using var pendingIntentLock = AcquireRoutingLock(jobFolder);
        var path = Path.Combine(jobFolder, "pending-intent.json");
        if (!File.Exists(path)) return null;
        try
        {
            var stash = Path.Combine(jobFolder, "pending-intent.consumed.json");
            // An unresolved reservation belongs to its earlier pickup. Leave a
            // newer save queued until that owner acknowledges or rolls back.
            if (File.Exists(stash)) return null;
            File.Move(path, stash);
            PendingIntent? intent;
            try
            {
                var raw = File.ReadAllText(stash);
                intent = JsonSerializer.Deserialize<PendingIntent>(raw, TaskJsonFile.ReadOpts)
                    ?? throw new JsonException("The reserved pending intent is null.");
                PendingIntentCheckpoint?.Invoke("reservation-read");
            }
            catch
            {
                // A malformed or unreadable reservation must remain retryable.
                File.Move(stash, path);
                throw;
            }
            // pending-intent.json gone → TaskInfo.PendingIntent should be null.
            _scanner.InvalidateCache(changedPath: path);
            _scanner.PublishCoreFromKnownFolder(jobFolder);
            return intent;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read pending-intent.json at {Path}", path);
            return null;
        }
    }

    /// <summary>Reads the claim-owned stash without changing its lifecycle.</summary>
    public PendingIntent? ReadStashedPendingIntent(string jobFolder)
    {
        using var pendingIntentLock = AcquireRoutingLock(jobFolder);
        var stash = Path.Combine(jobFolder, "pending-intent.consumed.json");
        if (!File.Exists(stash)) return null;
        try
        {
            return JsonSerializer.Deserialize<PendingIntent>(File.ReadAllText(stash), TaskJsonFile.ReadOpts);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read stashed pending intent at {Path}", stash);
            return null;
        }
    }

    /// <summary>
    /// Commits claim-time intent consumption after the runner proves that the
    /// CLI child started with the exact prompt hash. The stash is then removed;
    /// durable proof lives in the task timeline, not in a replayable side file.
    /// </summary>
    public PendingIntentAcknowledgeResult AcknowledgeStashedPendingIntent(
        string jobFolder,
        string promptSha256,
        string runId,
        string source = "runner-start")
    {
        using var pendingIntentLock = AcquireRoutingLock(jobFolder);
        var stash = Path.Combine(jobFolder, "pending-intent.consumed.json");
        if (!File.Exists(stash)) return PendingIntentAcknowledgeResult.AlreadyResolved;
        try
        {
            using var stored = JsonDocument.Parse(File.ReadAllText(stash));
            var intent = stored.RootElement.Deserialize<PendingIntent>(TaskJsonFile.ReadOpts);
            if (intent is null) return PendingIntentAcknowledgeResult.InvalidStash;
            var intentId = stored.RootElement.TryGetProperty("intentId", out var identity)
                ? identity.GetString()
                : null;
            var receipts = _timeline?.ReadAll(jobFolder).Where(row =>
                row.Kind == TimelineEventKinds.FollowUpConsumed
                && string.Equals(row.RunId, runId, StringComparison.Ordinal)).ToList();
            var alreadyDelivered = intentId is not null && receipts?.Any(row =>
                row.Details?.GetValueOrDefault("intentId") == intentId) == true;
            // Attempt IDs are immutable. A repeated acknowledgement cannot
            // resolve a newer intent, even when its prompt is identical. Local
            // continuations may legitimately reuse a CLI session ID.
            var localSession = source.StartsWith("local-process-start", StringComparison.Ordinal)
                || source == "startup-reconciliation" && receipts?.Any(row =>
                    row.Details?.GetValueOrDefault("source")?.StartsWith(
                        "local-process-start", StringComparison.Ordinal) == true) == true;
            if (alreadyDelivered || !localSession && receipts?.Count > 0)
            {
                if (alreadyDelivered)
                {
                    // The receipt was durable but stash deletion failed. Only
                    // remove the exact intent named in that receipt.
                    File.Delete(stash);
                    DeliveryFailureEvidence.FinishDeferredClear(jobFolder);
                    _scanner.InvalidateCache(changedPath: Path.Combine(jobFolder, "pending-intent.json"));
                    _scanner.PublishCoreFromKnownFolder(jobFolder);
                }
                return PendingIntentAcknowledgeResult.AlreadyResolved;
            }
            PendingIntentCheckpoint?.Invoke("acknowledgement-read");
            var actual = AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(intent.Prompt);
            if (!string.Equals(actual, promptSha256, StringComparison.OrdinalIgnoreCase))
                return PendingIntentAcknowledgeResult.HashMismatch;

            var details = PendingIntentDetails(intent, actual, "delivered", source, intentId);
            if (DecisionRound(stored.RootElement) is { } round)
            {
                details["triggeredBy"] = round.TriggeredBy;
                if (source.StartsWith("local-process-start", StringComparison.Ordinal))
                    details["ledgerRun"] = round.Id;
            }
            if (_timeline is not null
                && !_timeline.Append(
                    jobFolder,
                    TimelineEventKinds.FollowUpConsumed,
                    string.IsNullOrWhiteSpace(intent.Author) ? TimelineActors.System : intent.Author!,
                    summary: $"Follow-up delivered to run {runId} ({intent.Mode}).",
                    runId: runId,
                    details: details))
                return PendingIntentAcknowledgeResult.HistoryWriteFailed;

            PendingIntentCheckpoint?.Invoke("acknowledgement-receipt");
            File.Delete(stash);
            DeliveryFailureEvidence.FinishDeferredClear(jobFolder);
            _scanner.InvalidateCache(changedPath: Path.Combine(jobFolder, "pending-intent.json"));
            _scanner.PublishCoreFromKnownFolder(jobFolder);
            return PendingIntentAcknowledgeResult.Consumed;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to acknowledge pending intent at {Stash}", stash);
            return PendingIntentAcknowledgeResult.InvalidStash;
        }
    }

    /// <summary>
    /// Removes any queued or stashed intent because a terminal task state wins,
    /// while retaining a non-replayable timeline receipt.
    /// </summary>
    public virtual bool SupersedePendingIntent(
        string jobFolder,
        string resolution = "superseded-by-completion",
        string? runId = null,
        string source = "terminal-transition")
    {
        using var pendingIntentLock = AcquireRoutingLock(jobFolder);
        var canonical = Path.Combine(jobFolder, "pending-intent.json");
        var stash = Path.Combine(jobFolder, "pending-intent.consumed.json");
        if (!File.Exists(canonical) && !File.Exists(stash)) return false;
        try
        {
            var evidencePath = File.Exists(canonical) ? canonical : stash;
            using var stored = JsonDocument.Parse(File.ReadAllText(evidencePath));
            var intent = stored.RootElement.Deserialize<PendingIntent>(TaskJsonFile.ReadOpts);
            if (evidencePath == canonical && ReadDecisionRound(stash) is { } reserved &&
                !RecordDecisionRound(jobFolder, reserved.TriggeredBy, reserved.Id))
                return false;
            if (intent is not null)
            {
                var hash = AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(intent.Prompt);
                var details = PendingIntentDetails(intent, hash, resolution, source, intent.IntentId);
                if (DecisionRound(stored.RootElement) is { } round)
                    details["triggeredBy"] = round.TriggeredBy;
                if (_timeline is not null
                    && !_timeline.Append(
                        jobFolder,
                        TimelineEventKinds.FollowUpSuperseded,
                        TimelineActors.System,
                        summary: "Queued follow-up superseded by task completion.",
                        runId: runId,
                        details: details))
                    return false;
            }
            if (File.Exists(canonical)) File.Delete(canonical);
            if (File.Exists(stash)) File.Delete(stash);
            DeliveryFailureEvidence.FinishDeferredClear(jobFolder);
            _scanner.InvalidateCache(changedPath: canonical);
            _scanner.PublishCoreFromKnownFolder(jobFolder);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to supersede pending intent at {Folder}", jobFolder);
            return false;
        }
    }

    internal bool WithdrawDiagnosticIntent(TaskInfo card, string key)
    {
        using var pendingIntentLock = AcquireRoutingLock(card.FolderPath);
        var path = Path.Combine(card.FolderPath, "pending-intent.json");
        var stash = Path.Combine(card.FolderPath, "pending-intent.consumed.json");
        if (Matches(stash)) return false;
        if (Matches(path))
        {
            File.Delete(path);
            DeliveryFailureEvidence.FinishDeferredClear(card.FolderPath);
        }
        ContinuationBaseStore.ClearRecoveryOperation(card.FolderPath, key);
        _scanner.InvalidateCache(changedPath: path);
        _scanner.PublishCoreFromKnownFolder(card.FolderPath);
        return true;

        bool Matches(string file) => File.Exists(file) &&
            JsonSerializer.Deserialize<PendingIntent>(File.ReadAllText(file), TaskJsonFile.ReadOpts)?.IntentId == key;
    }

    private static Dictionary<string, string> PendingIntentDetails(
        PendingIntent intent,
        string promptSha256,
        string state,
        string source,
        string? intentId = null) => new()
    {
        ["state"] = state,
        ["intentId"] = intentId ?? string.Empty,
        ["mode"] = intent.Mode,
        ["author"] = intent.Author ?? string.Empty,
        ["savedReason"] = intent.SavedReason,
        ["savedAt"] = intent.SavedAt.ToString("O"),
        ["promptSha256"] = promptSha256,
        ["source"] = source,
    };

    /// <summary>
    /// Drops both forms of a pending intent when authority proves that no
    /// continuation run may be queued. Unlike normal successful consumption,
    /// this also removes the canonical, not-yet-stashed file.
    /// </summary>
    public bool DiscardPendingIntent(string jobFolder)
    {
        using var pendingIntentLock = AcquireRoutingLock(jobFolder);
        try
        {
            var canonical = Path.Combine(jobFolder, "pending-intent.json");
            var stash = Path.Combine(jobFolder, "pending-intent.consumed.json");
            foreach (var path in new[] { canonical, stash })
                if (ReadDecisionRound(path) is { } round &&
                    !RecordDecisionRound(jobFolder, round.TriggeredBy, round.Id))
                    return false;
            if (File.Exists(canonical)) File.Delete(canonical);
            if (File.Exists(stash)) File.Delete(stash);
            DeliveryFailureEvidence.FinishDeferredClear(jobFolder);
            _scanner.InvalidateCache(changedPath: canonical);
            _scanner.PublishCoreFromKnownFolder(jobFolder);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to discard pending intent at {Folder}", jobFolder);
            return false;
        }
    }

    /// <summary>
    /// Discards the waiting intent only when it is the one the caller names, in
    /// one step with the check. True when nothing of it remains.
    /// </summary>
    internal bool DiscardPendingIntentWhen(string jobFolder, Func<PendingIntent, bool> matches)
    {
        using var pendingIntentLock = AcquireRoutingLock(jobFolder);
        var path = Path.Combine(jobFolder, "pending-intent.json");
        return !File.Exists(path)
            || JsonSerializer.Deserialize<PendingIntent>(File.ReadAllText(path), TaskJsonFile.ReadOpts) is not { } intent
            || !matches(intent)
            || DiscardPendingIntent(jobFolder);
    }

    /// <summary>
    /// Roll back a failed pending-intent consumption: move the stash back to
    /// <c>pending-intent.json</c> so the next pickup tries again. If the
    /// canonical file already exists (rare race), the stash is dropped to
    /// honor latest-wins.
    /// </summary>
    public void RollbackStashedPendingIntent(string jobFolder)
    {
        using var pendingIntentLock = AcquireRoutingLock(jobFolder);
        var stash = Path.Combine(jobFolder, "pending-intent.consumed.json");
        if (!File.Exists(stash)) return;
        var canonical = Path.Combine(jobFolder, "pending-intent.json");
        try
        {
            if (File.Exists(canonical))
            {
                if (ReadDecisionRound(stash) is { } round &&
                    !RecordDecisionRound(jobFolder, round.TriggeredBy, round.Id))
                    return;
                File.Delete(stash);
                DeliveryFailureEvidence.FinishDeferredClear(jobFolder);
            }
            else
            {
                File.Move(stash, canonical);
            }
            _scanner.InvalidateCache(changedPath: canonical);
            _scanner.PublishCoreFromKnownFolder(jobFolder);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to roll back pending-intent at {Stash}", stash);
        }
    }

    public bool SetIntegrationConflictRoute(string jobId, string cli, string? model, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info is null) return false;
        return WithUnclaimedRoutingCard(info, current =>
        {
            info = current;
            if (!WriteRoutingFields(info, new Dictionary<string, object>
                {
                    ["cliType"] = cli,
                    ["agent"] = cli,
                    ["model"] = model ?? "",
                    ["thinkingLevel"] = "medium",
                    ["modelExplicit"] = true,
                    ["thinkingLevelExplicit"] = true,
                    ["pinMode"] = "strict",
                })) return false;
            return RoutingUpdated(info);
        });
    }

    public bool SetRecoveryThinkingLevel(string jobId, string level, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        return info is not null && WithUnclaimedRoutingCard(info, current =>
            !current.ModelExplicit && !current.ThinkingLevelExplicit
            && WriteRoutingFields(current, new() { ["thinkingLevel"] = level })
            && RoutingUpdated(current));
    }

    public bool AppendContinuationNote(string jobId, string followupPrompt, string? watchPath = null)
    {
        if (string.IsNullOrWhiteSpace(followupPrompt)) return false;

        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;

        var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        var block = $"\n\n---\n\n{AgentStudio.TaskServer.Contracts.ReviewFindingRoundPrompt.ContinuationNoteHeading}{timestamp}\n\n{followupPrompt.TrimEnd()}\n";

        AppendWithLeadingNewline(Path.Combine(info.FolderPath, "prompt.md"), block);
        return true;
    }

    /// <summary>
    /// Restores the prompt after a continuation was prepared but its lane move
    /// was refused. Null means the task had no prompt before preparation.
    /// </summary>
    public bool RestorePromptOnFolder(string folderPath, string? contents)
    {
        if (!Directory.Exists(folderPath)) return false;

        try
        {
            var path = Path.Combine(folderPath, "prompt.md");
            if (contents is null)
            {
                if (File.Exists(path)) File.Delete(path);
            }
            else
            {
                WriteAllTextWithRetry(path, contents);
            }

            return Updated(folderPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to restore prompt at {Folder}", folderPath);
            return false;
        }
    }

    private static void AppendWithLeadingNewline(string filePath, string block)
    {
        try
        {
            if (File.Exists(filePath))
            {
                var existing = File.ReadAllText(filePath);
                var separator = existing.EndsWith('\n') ? string.Empty : "\n";
                File.AppendAllText(filePath, separator + block);
            }
            else
            {
                File.WriteAllText(filePath, block.TrimStart('\n'));
            }
        }
        catch (Exception __ex)
        {
            SilentCatch.Note(__ex, "TaskMutationService: Best-effort append - failure to persist the addendum should not block the CLI resume.");
            // Best-effort append - failure to persist the addendum should not block the CLI resume.
        }
    }

    /// <summary>
    /// Boot-time migration: rewrites jobs that carry the misleading
    /// <c>agent: "human" + cliType: null + model: null</c> triple when
    /// the owner client has configured defaults. Idempotent (no-op on
    /// already-migrated jobs). Returns the number of jobs backfilled.
    /// </summary>
    public int BackfillAgentDefaults()
    {
        var count = 0;
        foreach (var job in _scanner.ScanAllJobsWithArchive())
        {
            if (!string.Equals(job.Agent, AgentTypes.Human, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrWhiteSpace(job.CliType) || !string.IsNullOrWhiteSpace(job.Model))
                continue;

            var ownerId = job.OwnerClientId;
            if (string.IsNullOrWhiteSpace(ownerId)) continue;

            var owner = _clients.Find(ownerId);
            if (owner == null) continue;

            var cliType = owner.DefaultCliType is { } dc && CliTypes.IsValid(dc)
                ? CliTypes.Normalize(dc)
                : null;
            var model = owner.DefaultModel;
            model = ModelMetadataRegistry.NormalizeForCli(cliType, model);
            var thinkingLevel = ModelMetadataRegistry.ResolveThinkingLevel(cliType, model, owner.DefaultThinkingLevel);

            if (cliType == null && model == null && thinkingLevel == null) continue;

            var fields = new Dictionary<string, object>();
            if (cliType != null)
            {
                fields["cliType"] = cliType;
                fields["agent"] = cliType;
            }
            if (model != null) fields["model"] = model;
            if (thinkingLevel != null) fields["thinkingLevel"] = thinkingLevel;
            if (!WithUnclaimedRoutingCard(job, current =>
                string.IsNullOrWhiteSpace(current.CliType) && string.IsNullOrWhiteSpace(current.Model)
                && WriteRoutingFields(current, fields) && RoutingUpdated(current))) continue;

            count++;
            _logger.LogInformation(
                "backfill-agent-defaults jobId={JobId} owner={Owner} agent={Agent} cliType={CliType} model={Model} thinkingLevel={ThinkingLevel}",
                job.Id, ownerId, cliType ?? job.Agent, cliType, model, thinkingLevel);
        }
        if (count > 0) _scanner.InvalidateCache();
        return count;
    }

    /// <summary>
    /// Cards where <c>model</c> is stamped but <c>thinkingLevel</c> was
    /// never derived (pre-AGT-2808 creations). Report mode (<paramref
    /// name="apply"/> false) never writes; apply mode persists the
    /// resolved level with <c>thinkingLevelExplicit=false</c> since it's
    /// policy-derived, not an operator pin. Scans archive too so archived
    /// cards aren't missed.
    /// </summary>
    public List<BackfillThinkingLevelEntry> BackfillThinkingLevels(bool apply)
    {
        var results = new List<BackfillThinkingLevelEntry>();
        var touched = 0;
        foreach (var job in _scanner.ScanAllJobsWithArchive())
        {
            if (string.IsNullOrWhiteSpace(job.Model) || !string.IsNullOrWhiteSpace(job.ThinkingLevel))
                continue;

            var resolved = ModelMetadataRegistry.DefaultThinkingLevelForCli(job.CliType, job.Model);
            if (string.IsNullOrWhiteSpace(resolved)) continue;

            if (apply)
            {
                if (!WithUnclaimedRoutingCard(job, current => current.Model == job.Model
                    && string.IsNullOrWhiteSpace(current.ThinkingLevel)
                    && WriteRoutingFields(current, new()
                    {
                        ["thinkingLevel"] = resolved,
                        ["thinkingLevelExplicit"] = false,
                    }) && RoutingUpdated(current)))
                    continue;
                touched++;
            }

            results.Add(new BackfillThinkingLevelEntry
            {
                JobId = job.Id,
                Project = job.ProjectName,
                Model = job.Model,
                ResolvedThinkingLevel = resolved,
            });
        }
        if (touched > 0) _scanner.InvalidateCache();
        return results;
    }

    /// <summary>
    /// Mint a <c>SHC-NNN</c> task key for the project that owns
    /// <paramref name="watchPath"/>. Returns null when the project
    /// registry has no record for this path (non-fatal; the job will
    /// simply have <c>key: null</c>).
    ///
    /// <para>Before issuing, the per-project counter floor is derived from
    /// resident card keys. Create admission then skips every occupied id,
    /// key, legacy prefix, and storage folder while holding its identity
    /// reservation lock. The full workspace scan, if needed to warm a cold
    /// index, finishes before that lock is taken.</para>
    /// </summary>
    private string? MintTaskKey(string watchPath, IReadOnlyList<TaskInfo>? residentJobs = null)
    {
        try
        {
            var project = _projectRegistry.FindByStorageLocation(watchPath);
            if (project == null) return null;

            int floor;
            using (TaskSwitchTrace.Span("mutation.key.floor"))
                floor = HighestExistingKeyNumber(project.Id, project.ShortCode, residentJobs) + 1;
            using (TaskSwitchTrace.Span("mutation.key.registry"))
            {
                _projectRegistry.EnsureTaskKeyFloor(project.Id, floor);
                var seq = _projectRegistry.IssueNextTaskKey(project.Id);
                return $"{project.ShortCode}-{seq}";
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "task-key-mint-failed watchPath={WatchPath}", watchPath);
            return null;
        }
    }

    /// <summary>
    /// Highest numeric tail among the known keys for the
    /// project identified by <paramref name="projectId"/> /
    /// <paramref name="shortCode"/>. Returns 0 when the project has no
    /// keyed tasks yet. Create passes the resident core facts; legacy callers
    /// use the scanner snapshot.
    /// </summary>
    private int HighestExistingKeyNumber(string projectId, string shortCode,
        IReadOnlyList<TaskInfo>? residentJobs = null)
    {
        var max = 0;
        foreach (var job in residentJobs ?? _scanner.ScanAllJobs())
        {
            if (string.IsNullOrWhiteSpace(job.Key)) continue;
            var owner = _projectRegistry.FindByStorageLocation(job.WatchPath);
            if (owner == null ||
                !string.Equals(owner.Id, projectId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (TaskKeyNumbers.TryParse(job.Key, shortCode, out var n) && n > max)
                max = n;
        }
        return max;
    }

    /// <summary>
    /// Boot-time backfill: stamps a <c>key</c> on every job whose
    /// <c>task.json</c> currently has no key. Idempotent; jobs that
    /// already carry a key are skipped. The project counter floor is first
    /// raised past the highest key already on disk (across all tasks, not
    /// only the ones being stamped) so a freshly stamped key cannot collide
    /// with an existing one even when the in-memory counter has drifted
    /// behind disk. Returns the number of jobs stamped.
    /// </summary>
    public int BackfillTaskKeys()
    {
        var stamped = 0;
        var jobs = _scanner.ScanAllJobsWithArchive();

        // Raise every keyed project's floor past its on-disk high-water mark
        // before issuing any new number. This repairs a counter that drifted
        // below disk (the same root cause as the duplicate-key bug) so the
        // stamps below land above existing keys.
        var byProject = new Dictionary<string, (string shortCode, int max)>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in jobs)
        {
            var project = _projectRegistry.FindByStorageLocation(job.WatchPath);
            if (project == null) continue;
            if (TaskKeyNumbers.TryParse(job.Key, project.ShortCode, out var n))
            {
                if (!byProject.TryGetValue(project.Id, out var cur) || n > cur.max)
                    byProject[project.Id] = (project.ShortCode, n);
            }
        }
        foreach (var (projectId, info) in byProject)
            _projectRegistry.EnsureTaskKeyFloor(projectId, info.max + 1);

        foreach (var job in jobs)
        {
            if (!string.IsNullOrWhiteSpace(job.Key)) continue;

            var project = _projectRegistry.FindByStorageLocation(job.WatchPath);
            if (project == null) continue;

            var seq = _projectRegistry.IssueNextTaskKey(project.Id);
            var key = $"{project.ShortCode}-{seq}";
            // Counted only once the key is on disk. The counter is
            // monotonic and never rolled back, so a failed write simply
            // leaves the job unkeyed for the next boot to stamp - what it
            // must never do is report a backfill that did not happen.
            if (!TaskJsonFile.UpdateField(job.FolderPath, "key", key, _logger, _keyFileWriter)) continue;
            stamped++;
            _scanner.PublishCoreFromKnownFolder(job.FolderPath);
        }

        if (stamped > 0) _scanner.InvalidateCache();
        return stamped;
    }

    /// <summary>
    /// One-shot sweep that resolves duplicate display keys: two or more
    /// tasks in the same project carrying the identical <c>key</c>. The
    /// oldest task (earliest <c>createdAt</c>, id as tiebreak) keeps the
    /// contested key; every later namesake is re-keyed with a fresh number
    /// minted above the project's on-disk high-water mark. Only the
    /// <c>key</c> field changes - task ids, folders, and content are
    /// untouched. Idempotent: a second run with no collisions returns 0.
    /// Returns the number of tasks re-keyed.
    /// </summary>
    public int DeduplicateTaskKeys()
    {
        // Group keyed tasks by (projectId, key). A group with >1 member is a
        // collision.
        var groups = new Dictionary<(string ProjectId, string Key), List<TaskInfo>>();
        foreach (var job in _scanner.ScanAllJobsWithArchive())
        {
            if (string.IsNullOrWhiteSpace(job.Key)) continue;
            var project = _projectRegistry.FindByStorageLocation(job.WatchPath);
            if (project == null) continue;
            var gk = (project.Id, job.Key!.Trim());
            if (!groups.TryGetValue(gk, out var list))
                groups[gk] = list = new List<TaskInfo>();
            list.Add(job);
        }

        var collisions = groups
            .Where(kvp => kvp.Value.Count > 1)
            .ToList();
        if (collisions.Count == 0) return 0;

        // Raise each affected project's counter above its on-disk maximum so
        // the replacement keys we mint cannot collide with an existing one.
        foreach (var projectId in collisions.Select(c => c.Key.ProjectId).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var project = _projectRegistry.FindById(projectId);
            if (project == null) continue;
            var floor = HighestExistingKeyNumber(projectId, project.ShortCode) + 1;
            _projectRegistry.EnsureTaskKeyFloor(projectId, floor);
        }

        var rekeyed = 0;
        foreach (var ((projectId, oldKey), members) in collisions)
        {
            var project = _projectRegistry.FindById(projectId);
            if (project == null) continue;

            // Deterministic keeper: the task that has held the key longest.
            var ordered = members
                .OrderBy(m => m.CreatedAt)
                .ThenBy(m => m.Id, StringComparer.Ordinal)
                .ToList();
            var keeper = ordered[0];

            for (var i = 1; i < ordered.Count; i++)
            {
                var seq = _projectRegistry.IssueNextTaskKey(projectId);
                var newKey = $"{project.ShortCode}-{seq}";
                // The write is the whole sweep. Counting it before knowing
                // it landed turns an unwritable task.json into a reported
                // "resolved" collision while both namesakes still carry the
                // contested key on disk - the one outcome a duplicate-key
                // sweep must never produce, and invisible to every caller
                // because they only ever see the count.
                if (!TaskJsonFile.UpdateField(
                        ordered[i].FolderPath, "key", newKey, _logger, _keyFileWriter))
                {
                    _logger.LogError(
                        "task-key-dedup-write-failed project={ProjectId} oldKey={OldKey} newKey={NewKey} jobId={JobId}",
                        projectId, oldKey, newKey, ordered[i].Id);
                    continue;
                }
                rekeyed++;
                _scanner.PublishCoreFromKnownFolder(ordered[i].FolderPath);
                _logger.LogInformation(
                    "task-key-dedup project={ProjectId} oldKey={OldKey} newKey={NewKey} jobId={JobId} keeper={KeeperId}",
                    projectId, oldKey, newKey, ordered[i].Id, keeper.Id);
            }
        }

        if (rekeyed > 0) _scanner.InvalidateCache();
        return rekeyed;
    }

    private static string ToSlug(string text)
    {
        // Transliterate German umlauts to ASCII equivalents
        var s = text
            .Replace("ä", "ae").Replace("Ä", "ae")
            .Replace("ö", "oe").Replace("Ö", "oe")
            .Replace("ü", "ue").Replace("Ü", "ue")
            .Replace("ß", "ss");
        // Decompose other accented characters and strip combining marks
        s = string.Concat(
            s.Normalize(NormalizationForm.FormD)
             .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));
        s = s.ToLowerInvariant().Replace(' ', '-');
        return System.Text.RegularExpressions.Regex.Replace(s, @"[^a-z0-9\-]", "");
    }
}

public enum PendingIntentAcknowledgeResult
{
    Consumed,
    AlreadyResolved,
    HashMismatch,
    InvalidStash,
    HistoryWriteFailed,
}

public sealed record IntegrationRecordWriteResult(
    bool Succeeded, bool Appended, bool Conflict = false, TaskIntegrationRecord? PersistedRecord = null);

public sealed record CommitSupersessionWriteResult(bool Succeeded, int MarkedCommits);

public sealed record CommitMetadataBackfillResult(
    int RepairedTasks,
    int RepairedCommits,
    int UnresolvedTasks);

internal readonly record struct TaskTextMutationResult(
    TaskJsonWriteStatus Status, string? Value = null, string? Revision = null);

public sealed record BackfillThinkingLevelEntry
{
    public string JobId { get; init; } = "";
    public string Project { get; init; } = "";
    public string Model { get; init; } = "";
    public string ResolvedThinkingLevel { get; init; } = "";
}

/// <summary>AGT-5029: what setting or clearing the exclusive mark did; the endpoint maps it to the HTTP answer.</summary>
internal enum ExclusiveMarkStatus { Done, Unchanged, NotFound, Busy, Terminal, ReadOnly, WriteFailed }

internal sealed record ExclusiveMarkOutcome(ExclusiveMarkStatus Status, TaskInfo? Card = null,
    TaskJsonWriteStatus Write = TaskJsonWriteStatus.Persisted, string? Message = null, ExclusiveMark? Mark = null);

/// <summary>AGT-4782: what a park or unpark did; the endpoint maps it to the HTTP answer.</summary>
internal enum OperatorParkStatus { Done, Unchanged, NotFound, Busy, RunLive, Terminal, WriteFailed }

internal sealed record OperatorParkOutcome(OperatorParkStatus Status, TaskInfo? Card = null,
    TaskJsonWriteStatus Write = TaskJsonWriteStatus.Persisted, string? Message = null, OperatorPark? Park = null);
