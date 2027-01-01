using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using AgentStudio.Retention;
using AgentStudio.Runner;

namespace AgentStudio.Integration;

/// <summary>
/// Commits the job-folder evidence in the workspace repository at an
/// orchestrator run boundary. This is deliberately separate from
/// <see cref="GitService"/>: source-code commits happen in the watched project
/// repository, while these commits snapshot task artifacts in TaskRepository.
/// </summary>
public sealed class WorkspaceArtifactCommitService
{
    private const string CommitterName = "agent-orchestrator";
    private const string CommitterEmail = "agent-orchestrator@local";
    private const string JobLogFolder = "logs";

    private readonly IConfiguration _configuration;
    private readonly ILogger<WorkspaceArtifactCommitService> _logger;
    private readonly WorkspaceArtifactPushQueue? _pushQueue;
    private readonly AgentStudio.Git.GitStaleLockGuard _staleLocks;
    private readonly int _indexLockRetryAttempts;
    private readonly int _indexLockRetryBackoffMs;
    private readonly long _maximumFileBytes;
    private readonly long _addBytesPerSecond;
    private readonly TimeSpan _addMaximumTimeout;
    private readonly int _lockRetryRounds;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<long, Task> _lockRetries = new();
    private readonly ConcurrentDictionary<string, byte> _refusedFileNotices =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, HashSet<string>> _ignoredPathNotices =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _ignoredFallbackNotices =
        new(StringComparer.OrdinalIgnoreCase);
    // A negative hint only. Clearing the blocker always triggers full verification.
    private readonly ConcurrentDictionary<string, string> _blockedJournalPaths = new(StringComparer.Ordinal);
    private long _nextLockRetry;

    // Per-repo serialization gate. The punctual job-folder commits and the
    // debounced Transition-Committer's evidence batches both mutate the same
    // workspace repo's index; without a shared lock two `git commit` calls can
    // collide on `.git/index.lock`. Keyed by resolved git root so distinct
    // repos never contend. Static so the single DI singleton and any test
    // instance pointed at the same repo share the gate.
    private static readonly ConcurrentDictionary<string, object> RepoGates =
        new(StringComparer.OrdinalIgnoreCase);

    internal static object RepositoryGate(string gitRoot) =>
        RepoGates.GetOrAdd(gitRoot, _ => new object());

    public WorkspaceArtifactCommitService(
        IConfiguration configuration,
        ILogger<WorkspaceArtifactCommitService> logger,
        WorkspaceArtifactPushQueue? pushQueue = null,
        AgentStudio.Git.GitStaleLockGuard? staleLocks = null,
        TimeProvider? time = null)
    {
        _configuration = configuration;
        _logger = logger;
        _pushQueue = pushQueue;
        _staleLocks = staleLocks ?? new AgentStudio.Git.GitStaleLockGuard(configuration);
        _time = time ?? TimeProvider.System;
        _indexLockRetryAttempts = Math.Clamp(
            configuration.GetValue<int?>("WorkspaceEvidence:IndexLockRetryAttempts") ?? 5, 1, 50);
        _indexLockRetryBackoffMs = Math.Clamp(
            configuration.GetValue<int?>("WorkspaceEvidence:IndexLockRetryBackoffMs") ?? 100, 0, 5000);
        _maximumFileBytes = OrchestratorLog.MaximumArtifactFileBytes(configuration);
        _addBytesPerSecond = Math.Clamp(
            configuration.GetValue<long?>("WorkspaceEvidence:GitAddBytesPerSecond")
                ?? WorkspaceAddTimeoutPolicy.DefaultBytesPerSecond,
            64L * 1024,
            1024L * 1024 * 1024);
        _addMaximumTimeout = TimeSpan.FromSeconds(Math.Clamp(
            configuration.GetValue<int?>("WorkspaceEvidence:GitAddMaxTimeoutSeconds")
                ?? (int)WorkspaceAddTimeoutPolicy.DefaultMaximum.TotalSeconds,
            (int)WorkspaceAddTimeoutPolicy.DefaultBase.TotalSeconds,
            30 * 60));
        _lockRetryRounds = Math.Clamp(
            configuration.GetValue<int?>("WorkspaceArtifacts:LockRetryRounds") ?? ArtifactCommitLockRetryPolicy.DefaultRounds,
            0,
            20);
    }

    public WorkspaceArtifactCommitResult TryCommitRunBoundary(
        string? workspaceRoot,
        string jobId,
        string? beforeMoveFolderPath,
        string? afterMoveFolderPath,
        ReviewDecisionKind verdict)
        => TryCommitJobFolder(
            workspaceRoot,
            jobId,
            beforeMoveFolderPath,
            afterMoveFolderPath,
            logLabel: $"verdict={NormalizeVerdict(verdict)}",
            failLabel: verdict.ToString(),
            planMessage: (gitRoot, pathspecs, afterFolder) =>
            {
                var runIndex = ResolveRunIndex(gitRoot, pathspecs, afterFolder);
                var steps = ResolveStepsTrailer(afterFolder);
                return new ArtifactCommitPlan(BuildCommitMessage(jobId, runIndex, verdict, steps), runIndex, steps);
            });

    /// <summary>
    /// Commits the job-folder evidence at an out-of-band completion boundary
    /// (<c>docs/concepts/out-of-band-task-completion.md</c> §3). Shares the
    /// add/diff/commit plumbing with <see cref="TryCommitRunBoundary"/>; only
    /// the commit message differs, recording the external source instead of an
    /// orchestrator verdict + run index.
    /// </summary>
    public WorkspaceArtifactCommitResult TryCommitExternalCompletion(
        string? workspaceRoot,
        string jobId,
        string? beforeMoveFolderPath,
        string? afterMoveFolderPath,
        string source)
    {
        var normalizedSource = string.IsNullOrWhiteSpace(source) ? "external" : source.Trim();
        return TryCommitJobFolder(
            workspaceRoot,
            jobId,
            beforeMoveFolderPath,
            afterMoveFolderPath,
            logLabel: $"external-completion source={normalizedSource}",
            failLabel: "external-completion",
            planMessage: (_, _, _) =>
                new ArtifactCommitPlan(BuildExternalCompletionMessage(jobId, normalizedSource), 0, null));
    }

    public WorkspaceArtifactCommitResult TryCommitArtifactUpload(
        string? workspaceRoot,
        string jobId,
        string jobFolderPath,
        IReadOnlyList<string> files)
        => TryCommitJobFolder(
            workspaceRoot,
            jobId,
            beforeMoveFolderPath: null,
            afterMoveFolderPath: jobFolderPath,
            logLabel: $"artifact-upload files={files.Count}",
            failLabel: "artifact-upload",
            planMessage: (_, _, _) =>
                new ArtifactCommitPlan(BuildArtifactUploadMessage(jobId, files), 0, null));

    /// <summary>
    /// Shared add/diff/commit core for the workspace evidence commits. The
    /// caller supplies the commit message (and the run-index/steps it wants
    /// echoed in the result) via <paramref name="planMessage"/>, which runs only
    /// after the tree is confirmed dirty, so the message builders never pay for
    /// a no-op commit.
    /// </summary>
    private WorkspaceArtifactCommitResult TryCommitJobFolder(
        string? workspaceRoot,
        string jobId,
        string? beforeMoveFolderPath,
        string? afterMoveFolderPath,
        string logLabel,
        string failLabel,
        Func<string, IReadOnlyList<string>, string, ArtifactCommitPlan> planMessage)
    {
        WorkspaceArtifactCommitResult Attempt() => CommitJobFolderOnce(
            workspaceRoot, jobId, beforeMoveFolderPath, afterMoveFolderPath, logLabel, failLabel, planMessage);

        var result = Attempt();
        if (!ArtifactCommitLockRetryPolicy.IsLockFailure(result) || _lockRetryRounds == 0) return result;
        // A lock in the workspace repository is the repository's condition,
        // not the card's: the caller gets a deferred success and the commit is
        // tried again off its path (AGT-3409).
        _logger.LogInformation(
            "workspace-artifact-commit-deferred jobId={JobId} label={Label} error={Error}",
            jobId, failLabel, result.Error);
        ScheduleLockRetry(Attempt, jobId, failLabel, round: 1);
        return WorkspaceArtifactCommitResult.DeferredOnLock(result.Error!)
            with { RefusedEvidencePaths = result.RefusedEvidencePaths };
    }

    private void ScheduleLockRetry(Func<WorkspaceArtifactCommitResult> attempt, string jobId, string label, int round)
    {
        var delay = ArtifactCommitLockRetryPolicy.DelayBefore(round, _lockRetryRounds);
        if (delay is null)
        {
            _logger.LogWarning(
                "workspace-artifact-commit-lock-retry-exhausted jobId={JobId} label={Label} rounds={Rounds}",
                jobId, label, _lockRetryRounds);
            return;
        }
        var id = Interlocked.Increment(ref _nextLockRetry);
        var retry = RetryAfterAsync(attempt, jobId, label, round, delay.Value);
        _lockRetries[id] = retry;
        retry.ContinueWith(_ => _lockRetries.TryRemove(id, out Task? _), TaskScheduler.Default);
    }

    private async Task RetryAfterAsync(
        Func<WorkspaceArtifactCommitResult> attempt, string jobId, string label, int round, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, _time).ConfigureAwait(false);
            var result = attempt();
            if (ArtifactCommitLockRetryPolicy.IsLockFailure(result))
            {
                ScheduleLockRetry(attempt, jobId, label, round + 1);
                return;
            }
            if (result.Success)
                _logger.LogInformation(
                    "workspace-artifact-commit-retried jobId={JobId} label={Label} round={Round} sha={Sha} reason={Reason}",
                    jobId, label, round, result.Sha ?? "", result.DidCommit ? "committed" : result.Error);
            else
                _logger.LogWarning(
                    "workspace-artifact-commit-retry-failed jobId={JobId} label={Label} round={Round} error={Error}",
                    jobId, label, round, result.Error);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "workspace-artifact-commit-retry-failed jobId={JobId} label={Label} round={Round}",
                jobId, label, round);
        }
    }

    /// <summary>Completes when no deferred lock retry is pending or running. For tests.</summary>
    internal async Task LockRetriesSettledAsync()
    {
        while (!_lockRetries.IsEmpty)
            await Task.WhenAll(_lockRetries.Values.ToArray()).ConfigureAwait(false);
    }

    private WorkspaceArtifactCommitResult CommitJobFolderOnce(
        string? workspaceRoot,
        string jobId,
        string? beforeMoveFolderPath,
        string? afterMoveFolderPath,
        string logLabel,
        string failLabel,
        Func<string, IReadOnlyList<string>, string, ArtifactCommitPlan> planMessage)
    {
        IReadOnlyList<string> refused = [];
        WorkspaceArtifactCommitResult WithRefusals(WorkspaceArtifactCommitResult result) =>
            result with { RefusedEvidencePaths = refused };
        try
        {
            workspaceRoot = string.IsNullOrWhiteSpace(workspaceRoot)
                ? _configuration["TaskRepository"]
                : workspaceRoot;
            if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
                return WorkspaceArtifactCommitResult.Skipped("workspace-missing");
            if (AgentStudio.Tasks.TaskArtifactsSourceSetting.IsExportedWorkspacePath(_configuration, workspaceRoot))
                return WorkspaceArtifactCommitResult.Skipped(AgentStudio.Tasks.TaskArtifactsSourceSetting.ExportSkipReason);

            var gitRoot = ResolveGitRoot(workspaceRoot);
            if (gitRoot == null)
                return WorkspaceArtifactCommitResult.Skipped("not-a-git-repo");

            var pathspecs = BuildPathspecs(gitRoot, beforeMoveFolderPath, afterMoveFolderPath);
            if (pathspecs.Count == 0)
                return WorkspaceArtifactCommitResult.Skipped("job-folder-outside-workspace");

            string? shortSha;
            ArtifactCommitPlan plan;
            // Serialize with the Transition-Committer's evidence batches (and
            // any concurrent job-folder commit) on this repo, with an
            // index.lock retry so a lost race with an external git process is
            // recovered rather than surfaced as a failure. A lock left by a dead
            // git process is cleared first (AGT-3000).
            lock (RepositoryGate(gitRoot))
            {
                _staleLocks.EnsureWritable(gitRoot);
                var oversized = FindOversizedFiles(gitRoot, ListArtifactChanges(gitRoot, pathspecs));
                refused = oversized;
                UnstageRefusedFiles(gitRoot, oversized);
                // Raw CLI and session logs stay on disk only; the job commit
                // carries the reviewed evidence, never the log folder.
                var excluded = oversized
                    .Concat(pathspecs.Select(pathspec => pathspec + "/" + JobLogFolder))
                    .ToList();
                var refusedSpecs = BuildLiteralExcludePathspecs(excluded);
                var writeTimeout = AddTimeout(gitRoot, pathspecs, refusedSpecs);
                var staged = StageSkippingIgnored(gitRoot, pathspecs, excluded, writeTimeout, "job");
                if (staged != null) return WithRefusals(staged);

                var changed = RunGit(gitRoot, ["diff", "--cached", "--quiet", "--", .. pathspecs, .. refusedSpecs]);
                if (changed.Code == 0)
                    return WithRefusals(WorkspaceArtifactCommitResult.Skipped("nothing-to-commit"));
                if (changed.Code != 1)
                    return WithRefusals(WorkspaceArtifactCommitResult.Failed("git-diff-cached", changed.ErrorText));

                var afterFolder = !string.IsNullOrWhiteSpace(afterMoveFolderPath)
                    ? afterMoveFolderPath!
                    : beforeMoveFolderPath ?? string.Empty;
                plan = planMessage(gitRoot, pathspecs, afterFolder);

                var commitArgs = new List<string>
                {
                    "-c", $"user.name={CommitterName}",
                    "-c", $"user.email={CommitterEmail}",
                    "commit", "-F", "-", "--"
                };
                commitArgs.AddRange(pathspecs);
                commitArgs.AddRange(refusedSpecs);
                var commit = RunGitRetryingIndexLock(gitRoot, commitArgs, plan.Message, writeTimeout);
                if (commit.Code != 0)
                {
                    if (commit.ErrorText.Contains("nothing to commit", StringComparison.OrdinalIgnoreCase))
                        return WithRefusals(WorkspaceArtifactCommitResult.Skipped("nothing-to-commit"));
                    return WithRefusals(WorkspaceArtifactCommitResult.Failed("git-commit", commit.ErrorText));
                }

                var sha = RunGit(gitRoot, ["rev-parse", "--short", "HEAD"]);
                shortSha = sha.Code == 0 ? sha.Out.Trim() : null;
            }
            _logger.LogInformation(
                "workspace-artifact-commit jobId={JobId} {LogLabel} runIndex={RunIndex} sha={Sha} paths={Paths}",
                jobId, logLabel, plan.RunIndex, shortSha ?? "", string.Join(",", pathspecs));
            if (WorkspaceAutoPushEnabled() && _pushQueue != null)
            {
                var enqueued = _pushQueue.Enqueue(new WorkspaceArtifactPushRequest(gitRoot, jobId));
                if (!enqueued)
                    _logger.LogWarning("workspace-artifact-push enqueue failed jobId={JobId} repo={Repo}", jobId, gitRoot);
            }
            return WithRefusals(WorkspaceArtifactCommitResult.Committed(shortSha, plan.RunIndex, plan.Steps ?? "none"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "workspace-artifact-commit failed for {JobId} ({Label})",
                jobId, failLabel);
            return WithRefusals(WorkspaceArtifactCommitResult.Failed("exception", ex.Message));
        }
    }

    internal static string BuildExternalCompletionMessage(string jobId, string source)
    {
        var normalizedJob = string.IsNullOrWhiteSpace(jobId) ? "job" : jobId.Trim();
        var normalizedSource = string.IsNullOrWhiteSpace(source) ? "external" : source.Trim();
        return
            $"chore(workspace): record external completion for {normalizedJob}\n\n" +
            $"Completed-Externally-By: {normalizedSource}\n";
    }

    private bool WorkspaceAutoPushEnabled() =>
        _configuration.GetValue<bool?>("WorkspaceArtifacts:AutoPushEnabled") ?? true;

    internal static string BuildArtifactUploadMessage(string jobId, IReadOnlyList<string> files)
    {
        var normalizedJob = string.IsNullOrWhiteSpace(jobId) ? "job" : jobId.Trim();
        var normalizedFiles = files.Count == 0
            ? "none"
            : string.Join(",", files.Select(f => string.IsNullOrWhiteSpace(f) ? "unknown" : f.Trim()));
        return
            $"chore(workspace): record uploaded artifacts for {normalizedJob}\n\n" +
            $"Artifact-Upload-Files: {normalizedFiles}\n";
    }

    /// <summary>Message plan produced once the tree is known dirty: the commit body plus the run-index/steps echoed in the result.</summary>
    private sealed record ArtifactCommitPlan(string Message, int RunIndex, string? Steps);

    internal static string BuildCommitMessage(
        string jobId,
        int runIndex,
        ReviewDecisionKind verdict,
        string steps)
    {
        var normalizedJob = string.IsNullOrWhiteSpace(jobId) ? "job" : jobId.Trim();
        var normalizedSteps = string.IsNullOrWhiteSpace(steps) ? "none" : steps.Trim();
        return
            $"chore(workspace): record run artifacts for {normalizedJob}\n\n" +
            $"Run-Index: {runIndex.ToString(CultureInfo.InvariantCulture)}\n" +
            $"Verdict: {NormalizeVerdict(verdict)}\n" +
            $"Steps: {normalizedSteps}\n";
    }

    internal static string ResolveStepsTrailer(string? jobFolderPath)
    {
        if (string.IsNullOrWhiteSpace(jobFolderPath)) return "none";
        var path = Path.Combine(jobFolderPath, "pipeline-execution.json");
        if (!File.Exists(path)) return "none";

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("steps", out var stepsEl)
                || stepsEl.ValueKind != JsonValueKind.Array)
            {
                return "none";
            }

            var steps = new List<string>();
            foreach (var step in stepsEl.EnumerateArray())
            {
                var id = GetString(step, "stepId");
                if (string.IsNullOrWhiteSpace(id)) continue;

                var verdict = GetString(step, "verdict");
                var status = ResolveTerminalStatusToken(step);
                var value = string.IsNullOrWhiteSpace(verdict) ? status : verdict;
                if (string.IsNullOrWhiteSpace(value)) continue;
                steps.Add($"{id}={NormalizeToken(value)}");
            }

            return steps.Count == 0 ? "none" : string.Join(",", steps);
        }
        catch
        {
            return "unreadable";
        }
    }

    internal static int ResolveRunIndexFromSessionEvents(string? jobFolderPath)
    {
        if (string.IsNullOrWhiteSpace(jobFolderPath)) return 0;
        var path = Path.Combine(jobFolderPath, "logs", "session-events.jsonl");
        if (!File.Exists(path)) return 0;

        var count = 0;
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind == JsonValueKind.Object) count++;
            }
            catch (Exception __ex)
            {
                SilentCatch.Note(__ex, "WorkspaceArtifactCommitService: Tolerate torn JSONL lines like TaskSessionLog does.");
                // Tolerate torn JSONL lines like TaskSessionLog does.
            }
        }
        return count;
    }

    internal static int ResolveRunIndexFromPipelineAttempt(string? jobFolderPath)
    {
        if (string.IsNullOrWhiteSpace(jobFolderPath)) return 0;
        var path = Path.Combine(jobFolderPath, "pipeline-execution.json");
        if (!File.Exists(path)) return 0;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("attempt", out var attemptEl)
                && attemptEl.ValueKind == JsonValueKind.Number
                && attemptEl.TryGetInt32(out var attempt)
                && attempt > 0)
            {
                return attempt;
            }

            if (doc.RootElement.TryGetProperty("previousAttempts", out var previousEl)
                && previousEl.ValueKind == JsonValueKind.Array)
            {
                return previousEl.GetArrayLength() + 1;
            }
        }
        catch
        {
            return 0;
        }

        return 0;
    }

    private int ResolveRunIndex(string gitRoot, IReadOnlyList<string> pathspecs, string afterFolder)
    {
        var fromPipeline = ResolveRunIndexFromPipelineAttempt(afterFolder);
        if (fromPipeline > 0) return fromPipeline;

        var fromEvents = ResolveRunIndexFromSessionEvents(afterFolder);
        if (fromEvents > 0) return fromEvents;

        var logArgs = new List<string> { "log", "--format=%B%x00", "--" };
        logArgs.AddRange(pathspecs);
        var log = RunGit(gitRoot, logArgs);
        if (log.Code != 0 || string.IsNullOrWhiteSpace(log.Out)) return 1;

        var max = 0;
        foreach (var raw in log.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!line.StartsWith("Run-Index:", StringComparison.OrdinalIgnoreCase)) continue;
                if (int.TryParse(line["Run-Index:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                    max = Math.Max(max, n);
            }
        }
        return max + 1;
    }

    /// <summary>
    /// Resolves the git top-level for a workspace/watch path, falling back to
    /// the configured <c>TaskRepository</c> when none is supplied. Used by the
    /// Transition-Committer to bucket enqueued transitions by repo without a
    /// second copy of the git-root plumbing.
    /// </summary>
    public string? ResolveWorkspaceGitRoot(string? workspaceRoot)
    {
        var root = string.IsNullOrWhiteSpace(workspaceRoot)
            ? _configuration["TaskRepository"]
            : workspaceRoot;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return null;
        return ResolveGitRoot(root);
    }

    /// <summary>
    /// Debounced evidence commit for the Transition-Committer: stages the data
    /// paths of the workspace repo touched by a batch of lane transitions
    /// (<paramref name="watchPaths"/>, each scoped to its relative folder under
    /// the git root) minus <paramref name="excludeGlobs"/>, and commits them
    /// with <paramref name="message"/>. Shares the committer identity, git
    /// plumbing, per-repo lock and index.lock retry with the punctual
    /// job-folder commits above — no parallel implementation. Push is left to
    /// the caller (the batcher enqueues onto the existing push queue when the
    /// <c>WorkspaceEvidence:Push</c> switch is on), so this method never
    /// touches the network. Never throws: every failure is returned as a
    /// <see cref="WorkspaceArtifactCommitResult.Failed"/> so the caller — and
    /// ultimately the transition that produced the evidence — is never broken.
    /// </summary>
    public WorkspaceArtifactCommitResult TryCommitEvidence(
        string gitRoot,
        IReadOnlyList<string> watchPaths,
        IReadOnlyList<string> excludeGlobs,
        string message)
    {
        IReadOnlyList<string> refused = [];
        WorkspaceArtifactCommitResult WithRefusals(WorkspaceArtifactCommitResult result) =>
            result with { RefusedEvidencePaths = refused };
        try
        {
            if (string.IsNullOrWhiteSpace(gitRoot) || !Directory.Exists(gitRoot))
                return WorkspaceArtifactCommitResult.Skipped("workspace-missing");
            if (AgentStudio.Tasks.TaskArtifactsSourceSetting.IsExportedWorkspacePath(_configuration, gitRoot))
                return WorkspaceArtifactCommitResult.Skipped(AgentStudio.Tasks.TaskArtifactsSourceSetting.ExportSkipReason);

            var pathspecs = new List<string>();
            foreach (var wp in watchPaths)
                AddPathspec(pathspecs, gitRoot, wp);
            pathspecs = pathspecs
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (pathspecs.Count == 0)
                return WorkspaceArtifactCommitResult.Skipped("no-data-paths");

            // Excludes are enforced in two places, and BOTH are required:
            //   1. `git reset` unstages them from the index (below). This alone
            //      handles untracked scratch, and keeps the index clean so the
            //      diff-check is precise.
            //   2. Filter the list of paths passed to the partial commit, which
            //      reads those paths from the working tree even after a reset.
            // Apply the globs when listing staged changes. Slashless exclude
            // globs can cause git add to skip the entire scope.
            var resetSpecs = NormalizeExcludeGlobs(excludeGlobs);
            var excludeCommitSpecs = BuildExcludePathspecs(excludeGlobs);

            string? shortSha;
            lock (RepositoryGate(gitRoot))
            {
                _staleLocks.EnsureWritable(gitRoot);
                var projectPaths = pathspecs.Select(path => Path.Combine(gitRoot, path)).ToArray();
                using var journals = OrchestratorLog.LockJournals(projectPaths);
                var publications = PrepareOrchestratorJournals(gitRoot, projectPaths, migrateTrackedSmall: false);
                var oversized = new List<string>();
                refused = oversized;
                var blocked = RetryJournalBlockers(gitRoot, publications, excludeCommitSpecs, oversized);
                var changes = ListArtifactChanges(gitRoot, [.. pathspecs, .. BuildLiteralExcludePathspecs(blocked)],
                    includeStagedRemovals: publications.Count > 0).ToArray();
                var retained = RetainedSources(publications);
                oversized.AddRange(FindOversizedFiles(gitRoot, changes.Except(retained, StringComparer.Ordinal)));
                var pending = PendingJournalPublications(gitRoot, publications, changes);
                var pendingRemovals = PendingLegacyRemovals(pending);
                var deferred = ExcludeIncompleteJournals(gitRoot, pending, excludeCommitSpecs, oversized, staged: false);
                FinishInterruptedMigrations(gitRoot, pending);
                var excluded = oversized.Concat(pendingRemovals).Concat(retained).Concat(deferred).Concat(blocked).ToArray();
                var resetRefusals = UnstageRefusedFiles(gitRoot, excluded);
                if (resetRefusals.Code != 0)
                    return WithRefusals(WorkspaceArtifactCommitResult.Failed("git-reset", resetRefusals.ErrorText));
                var writeTimeout = AddTimeout(gitRoot, pathspecs, BuildLiteralExcludePathspecs(excluded));
                // Stage the data paths, leaving out every path the workspace
                // repo's .gitignore covers (AGT-3865), then unstage the exclude
                // globs from the index.
                var staged = StageSkippingIgnored(gitRoot, pathspecs, excluded, writeTimeout, "evidence");
                if (staged is { Success: false }) return WithRefusals(staged);

                if (resetSpecs.Count > 0)
                {
                    var resetArgs = new List<string> { "reset", "-q", "--" };
                    resetArgs.AddRange(resetSpecs);
                    var reset = RunGit(gitRoot, resetArgs);
                    if (reset.Code != 0)
                        _logger.LogDebug("workspace-evidence exclude reset non-zero root={Root} error={Error}", gitRoot, reset.ErrorText);
                }

                if (staged != null) return WithRefusals(staged);

                var incomplete = ExcludeIncompleteJournals(gitRoot, pending, excludeCommitSpecs, oversized, staged: true);
                var resetIncomplete = UnstageRefusedFiles(gitRoot, incomplete);
                if (resetIncomplete.Code != 0)
                    return WithRefusals(WorkspaceArtifactCommitResult.Failed("git-reset", resetIncomplete.ErrorText));

                // The complete replacement takes over from the predecessor in
                // the same commit, including when the runtime excludes cover it.
                var legacyDeletions = PendingLegacyRemovals(pending);
                if (legacyDeletions.Length > 0)
                {
                    var migrated = StageLegacyRemovals(gitRoot, legacyDeletions, writeTimeout);
                    if (migrated.Code != 0)
                        return WithRefusals(WorkspaceArtifactCommitResult.Failed("git-rm", SummarizeGitError(migrated.ErrorText)));
                }

                var diffArgs = new List<string> { "diff", "--cached", "--name-only", "-z", "--no-renames", "--" };
                diffArgs.AddRange(pathspecs);
                diffArgs.AddRange(BuildLiteralExcludePathspecs(excluded.Concat(incomplete).ToArray()));
                diffArgs.AddRange(excludeCommitSpecs);
                var changed = RunGit(gitRoot, diffArgs);
                if (changed.Code != 0)
                    return WithRefusals(WorkspaceArtifactCommitResult.Failed("git-diff-cached", changed.ErrorText));

                var paths = GitPaths(changed).Concat(legacyDeletions).Distinct(StringComparer.Ordinal).ToArray();
                if (paths.Length == 0)
                    return WithRefusals(WorkspaceArtifactCommitResult.Skipped("nothing-to-commit"));

                var commit = RunGitRetryingIndexLock(gitRoot,
                    ["-c", $"user.name={CommitterName}", "-c", $"user.email={CommitterEmail}",
                     "commit", "-m", message, "--pathspec-from-file=-", "--pathspec-file-nul"],
                    string.Concat(BuildLiteralPathspecs(paths).Select(path => path + "\0")), writeTimeout);
                if (commit.Code != 0)
                {
                    if (commit.ErrorText.Contains("nothing to commit", StringComparison.OrdinalIgnoreCase))
                        return WithRefusals(WorkspaceArtifactCommitResult.Skipped("nothing-to-commit"));
                    return WithRefusals(WorkspaceArtifactCommitResult.Failed("git-commit", SummarizeGitError(commit.ErrorText)));
                }

                var sha = RunGit(gitRoot, ["rev-parse", "--short", "HEAD"]);
                shortSha = sha.Code == 0 ? sha.Out.Trim() : null;
            }

            _logger.LogInformation(
                "workspace-evidence-commit gitRoot={Root} sha={Sha} paths={Paths}",
                gitRoot, shortSha ?? "", string.Join(",", pathspecs));
            return WithRefusals(WorkspaceArtifactCommitResult.Committed(shortSha, 0, "evidence"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "workspace-evidence-commit failed for {Root}", gitRoot);
            return WithRefusals(WorkspaceArtifactCommitResult.Failed("exception", ex.Message));
        }
    }

    /// <summary>
    /// Hourly safety-net commit for tracked workspace files that changed outside
    /// a task transition. Also migrates and stages orchestrator journal evidence
    /// under workspace projects. Runtime-only path families stay excluded. Staged
    /// removals created while untracking those families are deliberately kept,
    /// so one sweep makes the runtime classification durable.
    /// </summary>
    public WorkspaceArtifactCommitResult TryCommitTrackedSweep(string? workspaceRoot)
    {
        IReadOnlyList<string> refused = [];
        WorkspaceArtifactCommitResult WithRefusals(WorkspaceArtifactCommitResult result) =>
            result with { RefusedEvidencePaths = refused };
        try
        {
            if (AgentStudio.Tasks.TaskArtifactsSourceSetting.IsExportedWorkspacePath(_configuration, workspaceRoot))
                return WorkspaceArtifactCommitResult.Skipped(AgentStudio.Tasks.TaskArtifactsSourceSetting.ExportSkipReason);
            var gitRoot = ResolveWorkspaceGitRoot(workspaceRoot);
            if (gitRoot == null)
                return WorkspaceArtifactCommitResult.Skipped("not-a-git-repo");

            string? shortSha;
            lock (RepositoryGate(gitRoot))
            {
                _staleLocks.EnsureWritable(gitRoot);
                var projects = Path.Combine(gitRoot, "projects");
                var indexScope = $":(top,glob)projects/*/{OrchestratorLog.JournalDirectory}/{OrchestratorLog.IndexName}";
                var stagedDeletions = StagedDeletions(gitRoot,
                    [$":(top,glob)projects/*/{OrchestratorLog.LegacyRelativePath}", indexScope]);
                var deletedLegacy = stagedDeletions.Where(path => path.EndsWith("/" + OrchestratorLog.LegacyRelativePath,
                        StringComparison.Ordinal))
                    .ToHashSet(StringComparer.Ordinal);
                // Resetting a staged deletion leaves the index file missing
                // from the worktree. Discover it on later sweeps as well.
                var unstagedIndexes = RunGit(gitRoot, ["ls-files", "-z", "--deleted", "--", indexScope]);
                if (unstagedIndexes.Code != 0)
                    return WorkspaceArtifactCommitResult.Failed("git-ls-files", unstagedIndexes.ErrorText);
                var missingIndexes = stagedDeletions.Except(deletedLegacy).Concat(GitPaths(unstagedIndexes))
                    .Where(path => !File.Exists(Path.Combine(gitRoot, path))).ToHashSet(StringComparer.Ordinal);
                var projectPaths = (Directory.Exists(projects) ? Directory.GetDirectories(projects) : [])
                    .Concat(deletedLegacy.Concat(missingIndexes)
                        .Select(path => Path.Combine(gitRoot, ParentGitPath(ParentGitPath(path)))))
                    .Distinct(StringComparer.Ordinal).ToArray();
                using var journals = OrchestratorLog.LockJournals(projectPaths);
                var publications = PrepareOrchestratorJournals(gitRoot, projectPaths, migrateTrackedSmall: true,
                    deletedLegacy, missingIndexes);
                var oversized = new List<string>();
                refused = oversized;
                var blocked = RetryJournalBlockers(gitRoot, publications, [], oversized);
                var blockedSpecs = BuildLiteralExcludePathspecs(blocked);
                var journalScopes = BuildLiteralPathspecs(publications.Select(journal => journal.Directory));
                var journalChanges = ListArtifactChanges(gitRoot, journalScopes, includeStagedRemovals: true).ToArray();

                var modified = RunGit(gitRoot, ["diff", "--name-only", "-z", "--diff-filter=ACMRTUXB", "--", .. blockedSpecs]);
                if (modified.Code != 0)
                    return WorkspaceArtifactCommitResult.Failed("git-diff", modified.ErrorText);

                var candidates = GitPaths(modified)
                    .Where(path => !IsRuntimeOnlyPath(path)
                        && !AgentStudio.Git.SecurityStorePathPolicy.IsSecurityStorePath(path)
                        && !AgentStudio.Magazine.MagazineStorePathPolicy.IsMagazineStorePath(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var stagedPaths = ListStagedPaths(gitRoot, blockedSpecs);
                var retained = RetainedSources(publications);
                oversized.AddRange(FindOversizedFiles(gitRoot, candidates.Concat(stagedPaths).Concat(journalChanges)
                    .Except(retained, StringComparer.Ordinal)));
                var pending = PendingJournalPublications(gitRoot, publications, journalChanges);
                var pendingRemovals = PendingLegacyRemovals(pending);
                var deferred = ExcludeIncompleteJournals(gitRoot, pending, [], oversized, staged: false);
                FinishInterruptedMigrations(gitRoot, pending);
                var resetRefusals = UnstageRefusedFiles(gitRoot,
                    oversized.Concat(pendingRemovals).Concat(retained).Concat(deferred).Concat(blocked).ToArray());
                if (resetRefusals.Code != 0)
                    return WithRefusals(WorkspaceArtifactCommitResult.Failed("git-reset", resetRefusals.ErrorText));

                var deferredDirectories = deferred.ToHashSet(StringComparer.Ordinal);
                var permittedJournals = journalChanges.Except(oversized, StringComparer.Ordinal)
                    .Where(path => !deferredDirectories.Contains(ParentGitPath(path))
                        && File.Exists(Path.Combine(gitRoot, path))).ToArray();
                var permittedTracked = candidates.Except(journalChanges, StringComparer.Ordinal)
                    .Except(oversized, StringComparer.Ordinal).Except(retained, StringComparer.Ordinal).ToArray();
                var writeTimeout = WorkspaceAddTimeoutPolicy.For(
                    SumFileBytes(gitRoot, permittedTracked.Concat(permittedJournals)),
                    WorkspaceAddTimeoutPolicy.DefaultBase, _addBytesPerSecond, _addMaximumTimeout);

                if (permittedTracked.Length > 0)
                {
                    var add = AddPaths(gitRoot, "-u", permittedTracked, writeTimeout);
                    if (add.Code != 0)
                        return WithRefusals(WorkspaceArtifactCommitResult.Failed("git-add", SummarizeGitError(add.ErrorText)));
                }
                if (permittedJournals.Length > 0)
                {
                    var add = AddPaths(gitRoot, "-A", permittedJournals, writeTimeout);
                    if (add.Code != 0)
                        return WithRefusals(WorkspaceArtifactCommitResult.Failed("git-add", SummarizeGitError(add.ErrorText)));
                }

                // The sweep commits the whole index, so .security/ content
                // staged by anything else is unstaged first. Staged removals
                // stay: they come from untracking the folder.
                var unstage = UnstageSecurityStoreContent(gitRoot);
                if (unstage != null) return WithRefusals(unstage);

                var stagedOversized = FindOversizedStagedFiles(gitRoot);
                oversized.AddRange(stagedOversized);
                var incomplete = ExcludeIncompleteJournals(gitRoot, pending, [], oversized, staged: true);
                var resetStaged = UnstageRefusedFiles(gitRoot, stagedOversized.Concat(incomplete).ToArray());
                if (resetStaged.Code != 0)
                    return WithRefusals(WorkspaceArtifactCommitResult.Failed("git-reset", resetStaged.ErrorText));
                var legacyDeletions = PendingLegacyRemovals(pending);
                if (legacyDeletions.Length > 0)
                {
                    var migrated = StageLegacyRemovals(gitRoot, legacyDeletions, writeTimeout);
                    if (migrated.Code != 0)
                        return WithRefusals(WorkspaceArtifactCommitResult.Failed("git-rm", SummarizeGitError(migrated.ErrorText)));
                }

                var changed = RunGit(gitRoot, ["diff", "--cached", "--quiet"]);
                if (changed.Code == 0)
                    return WithRefusals(WorkspaceArtifactCommitResult.Skipped("nothing-to-commit"));
                if (changed.Code != 1)
                    return WithRefusals(WorkspaceArtifactCommitResult.Failed("git-diff-cached", changed.ErrorText));

                var commit = RunGitRetryingIndexLock(gitRoot,
                    [
                        "-c", $"user.name={CommitterName}",
                        "-c", $"user.email={CommitterEmail}",
                        "commit", "-m", "chore(workspace): sweep tracked workspace drift"
                    ], timeout: writeTimeout);
                if (commit.Code != 0)
                    return WithRefusals(WorkspaceArtifactCommitResult.Failed("git-commit", commit.ErrorText));

                var sha = RunGit(gitRoot, ["rev-parse", "--short", "HEAD"]);
                shortSha = sha.Code == 0 ? sha.Out.Trim() : null;
            }

            _logger.LogInformation("workspace-tracked-sweep-commit gitRoot={Root} sha={Sha}", gitRoot, shortSha ?? "");
            if (WorkspaceAutoPushEnabled() && _pushQueue != null
                && !_pushQueue.Enqueue(new WorkspaceArtifactPushRequest(gitRoot, "workspace-tracked-sweep")))
            {
                _logger.LogWarning("workspace-artifact-push enqueue failed jobId=workspace-tracked-sweep repo={Repo}", gitRoot);
            }
            return WithRefusals(WorkspaceArtifactCommitResult.Committed(shortSha, 0, "tracked-sweep"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "workspace tracked sweep failed for {Root}", workspaceRoot);
            return WithRefusals(WorkspaceArtifactCommitResult.Failed("exception", ex.Message));
        }
    }

    // Git's index identifies changed candidates without walking every file in
    // each project on every flush. Include already staged changes because a
    // caller may have staged a file before the cap was checked.
    private static IEnumerable<string> ListArtifactChanges(
        string gitRoot, IReadOnlyList<string> pathspecs, bool includeStagedRemovals = false)
    {
        if (pathspecs.Count == 0) return [];
        var changes = RunGit(gitRoot,
            ["ls-files", "-z", "--modified", "--others", "--exclude-standard", "--", .. pathspecs]);
        if (changes.Code != 0)
            throw new IOException($"Could not list workspace artifact changes: {changes.ErrorText}");
        return GitPaths(changes).Concat(ListStagedPaths(gitRoot, pathspecs, includeStagedRemovals));
    }

    private static string[] ListStagedPaths(string gitRoot, IReadOnlyList<string> pathspecs, bool includeRemovals = false)
    {
        var staged = RunGit(gitRoot, ["diff", "--cached", "--name-only", "-z", "--no-renames",
            includeRemovals ? "--diff-filter=ACDMRTUXB" : "--diff-filter=ACMRTUXB", "--", .. pathspecs]);
        if (staged.Code != 0)
            throw new IOException($"Could not list staged workspace artifacts: {staged.ErrorText}");
        return GitPaths(staged);
    }

    private sealed record JournalPublication(string Directory, OrchestratorLog.JournalIndex Index,
        string? LegacyRemoval, string? RetainedSource)
    {
        public string IndexPath => Directory + "/" + OrchestratorLog.IndexName;

        public IEnumerable<string> IndexPaths()
        {
            yield return IndexPath;
            if (Index.Bank != null)
                for (var i = 0; i < sizeof(int); i++) yield return Directory + "/" + Index.PartName(i);
        }

        public bool Requires(string path)
        {
            if (IndexPaths().Contains(path, StringComparer.Ordinal)) return true;
            var name = Path.GetFileNameWithoutExtension(path);
            return int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                && number > 0 && number <= Index.Last && path == Directory + "/" + OrchestratorLog.SegmentName(number);
        }
    }

    private List<JournalPublication> PrepareOrchestratorJournals(string gitRoot, string[] projects, bool migrateTrackedSmall,
        HashSet<string>? stagedDeletions = null, HashSet<string>? missingIndexes = null)
    {
        if (projects.Length == 0) return [];

        var legacyPaths = projects.Select(path => RelativePath(gitRoot, Path.Combine(path, OrchestratorLog.LegacyRelativePath)))
            .ToArray();
        var tracked = RunGit(gitRoot, ["ls-files", "-z", "--", .. BuildLiteralPathspecs(legacyPaths)]);
        if (tracked.Code != 0)
            throw new IOException($"Could not identify tracked legacy journals: {tracked.ErrorText}");
        var trackedLegacy = GitPaths(tracked).ToHashSet(StringComparer.Ordinal);
        stagedDeletions ??= StagedDeletions(gitRoot, BuildLiteralPathspecs(legacyPaths));

        var publications = new List<JournalPublication>();
        for (var i = 0; i < projects.Length; i++)
        {
            var legacy = legacyPaths[i];
            var isTracked = trackedLegacy.Contains(legacy) || stagedDeletions.Contains(legacy);
            var directory = Path.Combine(projects[i], OrchestratorLog.JournalDirectory);
            var relativeDirectory = RelativePath(gitRoot, directory);
            var missingIndex = missingIndexes?.Contains(relativeDirectory + "/" + OrchestratorLog.IndexName) == true;
            var index = missingIndex ? default
                : OrchestratorLog.PrepareForEvidence(projects[i], _maximumFileBytes, migrateTrackedSmall || !isTracked);
            var exists = File.Exists(Path.Combine(gitRoot, legacy));
            var hasIndex = index.Last > 0 || index.UnavailablePart != null;
            var legacyRemoval = isTracked && (hasIndex || !exists) ? legacy : null;
            if (missingIndex || index.Last > 0 || Directory.Exists(directory) || legacyRemoval != null)
                publications.Add(new JournalPublication(relativeDirectory, index, legacyRemoval,
                    exists && hasIndex ? legacy : null));
        }
        return publications;
    }

    private static HashSet<string> StagedDeletions(string gitRoot, List<string> scopes)
    {
        var deleted = RunGit(gitRoot, ["diff", "--cached", "--name-only", "-z", "--no-renames", "--diff-filter=D",
            "--", .. scopes]);
        if (deleted.Code != 0)
            throw new IOException($"Could not identify staged journal removals: {deleted.ErrorText}");
        return GitPaths(deleted).ToHashSet(StringComparer.Ordinal);
    }

    private static string[] RetainedSources(IEnumerable<JournalPublication> publications) =>
        publications.Select(journal => journal.RetainedSource).OfType<string>().ToArray();

    private static void FinishInterruptedMigrations(string gitRoot, IEnumerable<JournalPublication> verified)
    {
        foreach (var journal in verified)
            if (journal.RetainedSource is { } source)
                OrchestratorLog.FinishInterruptedMigration(Path.Combine(gitRoot, journal.Directory),
                    Path.Combine(gitRoot, source), journal.Index.Last);
    }

    private List<string> RetryJournalBlockers(string gitRoot, List<JournalPublication> publications,
        IReadOnlyList<string> excludeSpecs, List<string> refused)
    {
        var excluded = new List<string>();
        publications.RemoveAll(journal =>
        {
            var key = Path.Combine(gitRoot, journal.Directory);
            if (!_blockedJournalPaths.TryGetValue(key, out var path)) return false;
            // Only a currently required file can block publication. In
            // particular a rollback or bank switch can retire an old blocker.
            if (!journal.Requires(path) || (journal.Index.UnavailablePart != Path.GetFileName(path)
                && CanRetryJournalPath(gitRoot, path, excludeSpecs)))
            {
                _blockedJournalPaths.TryRemove(key, out _);
                return false;
            }
            refused.Add(path);
            excluded.Add(journal.Directory);
            if (journal.LegacyRemoval is { } removal) excluded.Add(removal);
            else if (journal.RetainedSource is { } source) excluded.Add(source);
            return true;
        });
        return excluded;
    }

    private bool CanRetryJournalPath(string gitRoot, string path, IReadOnlyList<string> excludeSpecs)
    {
        var file = new FileInfo(Path.Combine(gitRoot, path));
        if (!file.Exists || file.Length > _maximumFileBytes) return false;
        var scope = BuildLiteralPathspecs([path]);
        if (!ListAvailableJournalFiles(gitRoot, scope, excludeSpecs, staged: false).Contains(path)) return false;
        // A tracked file can exist in the index while the partial commit
        // excludes its changes. Check just this path after a previous refusal.
        return excludeSpecs.Count == 0 || !ListArtifactChanges(gitRoot, scope).Contains(path)
            || ListArtifactChanges(gitRoot, [.. scope, .. excludeSpecs]).Contains(path);
    }

    private static string[] PendingLegacyRemovals(IEnumerable<JournalPublication> publications) =>
        publications.Select(journal => journal.LegacyRemoval).OfType<string>().ToArray();

    private List<JournalPublication> PendingJournalPublications(string gitRoot, List<JournalPublication> publications,
        IEnumerable<string> changes)
    {
        if (publications.Count == 0) return [];

        var changedDirectories = changes.Select(ParentGitPath).ToHashSet(StringComparer.Ordinal);
        // A wholly ignored new journal is absent from Git's change listing.
        var ignoredIndexes = CheckIgnored(gitRoot, publications.Where(journal => journal.Index.Last > 0)
            .Select(journal => journal.IndexPath).ToArray());
        return publications.Where(journal => journal.LegacyRemoval != null || journal.RetainedSource != null
            || journal.Index.UnavailablePart != null || changedDirectories.Contains(journal.Directory)
            || ignoredIndexes.Contains(journal.IndexPath)).ToList();
    }

    // Check names before hashing so an ignored or missing segment does not make
    // every retry stage the rest of the history again. Confirm the actual index
    // after staging, before allowing the predecessor to be removed from Git.
    private string[] ExcludeIncompleteJournals(string gitRoot, List<JournalPublication> pending,
        IReadOnlyList<string> excludeSpecs, List<string> refused, bool staged)
    {
        var refusedDirectories = refused.Select(ParentGitPath).ToHashSet(StringComparer.Ordinal);
        var checking = pending.Where(journal => !refusedDirectories.Contains(journal.Directory)).ToArray();
        if (checking.Length > 0)
        {
            var scopes = BuildLiteralPathspecs(checking.Select(journal => journal.Directory));
            _logger.LogDebug("workspace-artifact-journal-inventory root={Root} journals={Count} staged={Staged}",
                gitRoot, checking.Length, staged);
            var available = ListAvailableJournalFiles(gitRoot, scopes, excludeSpecs, staged);
            foreach (var journal in checking)
            {
                var missing = FirstUnavailableJournalFile(journal, available);
                if (missing == null) continue;
                refused.Add(missing);
                refusedDirectories.Add(journal.Directory);
                if (_refusedFileNotices.TryAdd(Path.Combine(gitRoot, journal.Directory), 0))
                    _logger.LogWarning("workspace-artifact-journal-refused durability=incomplete root={Root} path={Path}",
                        gitRoot, missing);
            }
        }

        var deferred = pending.Where(journal => refusedDirectories.Contains(journal.Directory))
            .Select(journal => journal.Directory).ToArray();
        foreach (var path in refused)
        {
            var directory = ParentGitPath(path);
            if (Path.GetFileName(directory) == OrchestratorLog.JournalDirectory)
                _blockedJournalPaths[Path.Combine(gitRoot, directory)] = path;
        }
        pending.RemoveAll(journal => refusedDirectories.Contains(journal.Directory));
        return deferred;
    }

    private static HashSet<string> ListAvailableJournalFiles(string gitRoot, List<string> scopes,
        IReadOnlyList<string> excludeSpecs, bool staged)
    {
        if (staged)
        {
            var cached = RunGit(gitRoot, ["ls-files", "-z", "--cached", "--", .. scopes]);
            var unstaged = RunGit(gitRoot, ["diff", "--name-only", "-z", "--no-renames", "--", .. scopes]);
            if (cached.Code != 0 || unstaged.Code != 0)
                throw new IOException($"Could not verify staged orchestrator journals: {cached.ErrorText} {unstaged.ErrorText}");
            var available = GitPaths(cached).ToHashSet(StringComparer.Ordinal);
            available.ExceptWith(GitPaths(unstaged));
            if (excludeSpecs.Count > 0)
            {
                // Match the partial commit's diff. Applying exclude globs to
                // ls-files --cached can prune the entire selected directory.
                string[] diff = ["diff", "--cached", "--name-only", "-z", "--no-renames", "--", .. scopes];
                var changed = RunGit(gitRoot, diff);
                var permitted = RunGit(gitRoot, [.. diff, .. excludeSpecs]);
                if (changed.Code != 0 || permitted.Code != 0)
                    throw new IOException($"Could not verify journal commit paths: {changed.ErrorText} {permitted.ErrorText}");
                available.ExceptWith(GitPaths(changed).Except(GitPaths(permitted), StringComparer.Ordinal));
            }
            return available;
        }

        var files = RunGit(gitRoot, ["ls-files", "-t", "-z", "--cached", "--others", "--deleted", "--exclude-standard",
            "--", .. scopes]);
        if (files.Code != 0)
            throw new IOException($"Could not list publishable orchestrator journal files: {files.ErrorText}");
        var entries = GitPaths(files);
        var publishable = entries.Where(entry => entry[0] != 'R').Select(entry => entry[2..]).ToHashSet(StringComparer.Ordinal);
        publishable.ExceptWith(entries.Where(entry => entry[0] == 'R').Select(entry => entry[2..]));
        if (excludeSpecs.Count > 0 && entries.Any(entry => entry[0] == '?'))
        {
            var untracked = RunGit(gitRoot, ["ls-files", "-z", "--others", "--exclude-standard", "--", .. scopes, .. excludeSpecs]);
            if (untracked.Code != 0)
                throw new IOException($"Could not list untracked orchestrator journal files: {untracked.ErrorText}");
            publishable.ExceptWith(entries.Where(entry => entry[0] == '?').Select(entry => entry[2..])
                .Except(GitPaths(untracked), StringComparer.Ordinal));
        }
        return publishable;
    }

    private static string? FirstUnavailableJournalFile(JournalPublication journal, IReadOnlySet<string> available)
    {
        if (journal.Index.UnavailablePart is { } name) return journal.Directory + "/" + name;
        if (journal.Index.Last == 0) return journal.IndexPath;
        foreach (var path in journal.IndexPaths())
            if (!available.Contains(path)) return path;
        for (var i = 0; i < journal.Index.Last; i++)
        {
            var segment = journal.Directory + "/" + OrchestratorLog.SegmentName(i + 1);
            if (!available.Contains(segment)) return segment;
        }
        return null;
    }

    private static string ParentGitPath(string path) => path[..Math.Max(0, path.LastIndexOf('/'))];

    private static string[] GitPaths(GitProcessResult result) =>
        result.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static string RelativePath(string gitRoot, string full) =>
        Path.GetRelativePath(gitRoot, full).Replace('\\', '/');

    private GitProcessResult StageLegacyRemovals(
        string gitRoot, IReadOnlyList<string> paths, TimeSpan timeout) =>
        RunGitRetryingIndexLock(gitRoot,
            ["rm", "-q", "-f", "--cached", "--ignore-unmatch", "--pathspec-from-file=-", "--pathspec-file-nul"],
            string.Concat(BuildLiteralPathspecs(paths).Select(path => path + "\0")), timeout);

    private GitProcessResult AddPaths(string gitRoot, string mode, IReadOnlyList<string> paths, TimeSpan timeout) =>
        RunGitRetryingIndexLock(gitRoot, ["add", mode, "--pathspec-from-file=-", "--pathspec-file-nul"],
            string.Concat(BuildLiteralPathspecs(paths).Select(path => path + "\0")), timeout);

    // The sweep commits the index. An already staged blob can outlive its
    // working file, so inspect the changed object IDs in one Git batch.
    private List<string> FindOversizedStagedFiles(string gitRoot)
    {
        var staged = RunGit(gitRoot, ["diff", "--cached", "--raw", "-z", "--no-abbrev", "--no-renames",
            "--diff-filter=ACMRTXB"]);
        if (staged.Code != 0)
            throw new IOException($"Could not list staged artifact blobs: {staged.ErrorText}");

        var blobs = new List<(string Path, string ObjectId)>();
        var fields = GitPaths(staged);
        for (var i = 0; i < fields.Length; i += 2)
        {
            // Raw -z records have a mode/ID header followed by one literal path
            // when rename detection is disabled. Gitlinks reference commits.
            var header = fields[i].Split(' ');
            if (header[1] != "160000") blobs.Add((fields[i + 1], header[3]));
        }
        if (blobs.Count == 0) return [];

        var ids = blobs.Select(blob => blob.ObjectId).Distinct(StringComparer.Ordinal);
        var objects = RunGit(gitRoot, ["cat-file", "--batch-check=%(objectname) %(objectsize)"],
            string.Join('\n', ids) + "\n");
        if (objects.Code != 0)
            throw new IOException($"Could not measure staged artifact blobs: {objects.ErrorText}");

        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var line in objects.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fieldsForObject = line.Split(' ');
            if (!long.TryParse(fieldsForObject[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size))
                throw new IOException($"Could not measure staged artifact object {fieldsForObject[0]}");
            sizes.Add(fieldsForObject[0], size);
        }

        var refused = new List<string>();
        foreach (var (path, objectId) in blobs)
            RefuseAboveLimit(gitRoot, path, sizes[objectId], refused);
        return refused;
    }

    private List<string> FindOversizedFiles(string gitRoot, IEnumerable<string> paths)
    {
        var refused = new List<string>();
        foreach (var relative in paths.Distinct(StringComparer.Ordinal))
        {
            try
            {
                var file = new FileInfo(Path.Combine(gitRoot, relative));
                if (file.Exists) RefuseAboveLimit(gitRoot, relative, file.Length, refused);
            }
            catch (IOException ex)
            {
                _logger.LogDebug(ex, "workspace-artifact size check skipped unreadable path={Path}", relative);
            }
        }
        return refused;
    }

    private void RefuseAboveLimit(string gitRoot, string path, long size, List<string> refused)
    {
        var limit = IsSettlementJournal(path) ? 5L * 1024 * 1024 : _maximumFileBytes;
        if (size <= limit) return;
        refused.Add(path);
        var directory = ParentGitPath(path);
        var noticePath = Path.GetFileName(directory) == OrchestratorLog.JournalDirectory ? directory : path;
        if (_refusedFileNotices.TryAdd(Path.Combine(gitRoot, noticePath), 0))
            _logger.LogWarning(
                "workspace-artifact-file-refused durability=incomplete root={Root} path={Path} bytes={Bytes} maximumBytes={MaximumBytes}",
                gitRoot, path, size, limit);
    }

    internal static bool IsSettlementJournal(string path)
        => path.Replace('\\', '/').Contains("/logs/remote-review-settlement-", StringComparison.Ordinal)
           && path.EndsWith(".json", StringComparison.Ordinal);

    private GitProcessResult UnstageRefusedFiles(string gitRoot, IReadOnlyList<string> refused)
    {
        if (refused.Count == 0) return new GitProcessResult("", "", 0);
        var reset = RunGitRetryingIndexLock(gitRoot, ["reset", "-q", "--pathspec-from-file=-", "--pathspec-file-nul"],
            string.Concat(BuildLiteralPathspecs(refused).Select(path => path + "\0")));
        if (reset.Code != 0)
            _logger.LogWarning("workspace-artifact refused-file reset failed root={Root} error={Error}", gitRoot, reset.ErrorText);
        return reset;
    }

    /// <summary>
    /// Runs <c>git add -A</c> for <paramref name="pathspecs"/> minus the
    /// <paramref name="excluded"/> paths without naming any path the repository
    /// ignores (AGT-3865). Git refuses the whole add when an explicit pathspec,
    /// an exclude pathspec included, names an ignored path, so one ignored
    /// <c>results/</c> folder or rotated log used to fail the entire flush on
    /// every tick. Ignored data paths are removed from
    /// <paramref name="pathspecs"/> in place; ignored excluded paths stay out of
    /// the add and are unstaged after it, so the caller's diff and commit specs
    /// keep excluding them. When git still reports ignored paths, those are
    /// dropped and the add runs once more. Returns null when the index is
    /// staged, otherwise the result the caller returns.
    /// </summary>
    private WorkspaceArtifactCommitResult? StageSkippingIgnored(
        string gitRoot, List<string> pathspecs, IReadOnlyList<string> excluded,
        TimeSpan timeout, string scope)
    {
        var ignored = CheckIgnored(gitRoot, pathspecs.Concat(excluded).ToList());
        var addFree = new HashSet<string>(excluded.Where(ignored.Contains), StringComparer.Ordinal);
        // check-ignore normally hides tracked paths. When an excluded tracked
        // file is below an ignored folder, add -A refuses its exclude pathspec.
        // Stage tracked and untracked files separately so the refused file is
        // never hashed, even temporarily, during the retry.
        var trackedIgnoredExcludes = CheckIgnored(gitRoot, excluded, noIndex: true)
            .Except(ignored, StringComparer.Ordinal).Any();
        var dropped = pathspecs.RemoveAll(ignored.Contains);
        NoteIgnoredPaths(gitRoot, scope, ignored);
        if (pathspecs.Count == 0)
            return WorkspaceArtifactCommitResult.Skipped(dropped > 0 ? "all-paths-ignored" : "no-data-paths");

        var add = trackedIgnoredExcludes
            ? RunAddWithoutIgnoredExcludes(gitRoot, pathspecs, excluded, addFree, timeout)
            : RunAdd(gitRoot, pathspecs, excluded, addFree, timeout);
        if (add.Code != 0 && IsIgnoredPathsError(add.ErrorText))
        {
            var reported = ParseIgnoredPaths(add.ErrorText);
            bool Covered(string path) => reported.Any(ig =>
                path.Equals(ig, StringComparison.Ordinal)
                || path.StartsWith(ig.TrimEnd('/') + "/", StringComparison.Ordinal));
            var droppedPaths = pathspecs.Where(Covered).ToArray();
            var stagedDropped = droppedPaths.Any(path =>
                !string.IsNullOrWhiteSpace(RunGit(gitRoot,
                    ["diff", "--cached", "--name-only", "--", path]).Out));
            pathspecs.RemoveAll(Covered);
            // The failed add can stage tracked files below a folder which git
            // also reports as ignored. Never leave those files in the index or
            // describe their uncommitted changes as a successful skip.
            ResetPaths(gitRoot, droppedPaths);
            foreach (var path in excluded.Where(Covered)) addFree.Add(path);
            if (_ignoredFallbackNotices.TryAdd(gitRoot, 0))
                _logger.LogWarning(
                    "workspace-artifact-ignored-paths-dropped root={Root} scope={Scope} count={Count} first={First} reason=git-add-refused",
                    gitRoot, scope, reported.Count, string.Join(",", reported.Take(IgnoredPathSample)));
            if (stagedDropped)
            {
                ResetPaths(gitRoot, addFree);
                return WorkspaceArtifactCommitResult.Failed("git-add",
                    "Git refused an ignored watch path containing tracked changes.");
            }
            if (pathspecs.Count == 0)
            {
                ResetPaths(gitRoot, addFree);
                return WorkspaceArtifactCommitResult.Skipped("all-paths-ignored");
            }
            add = RunAddWithoutIgnoredExcludes(gitRoot, pathspecs, excluded, addFree, timeout);
        }
        ResetPaths(gitRoot, addFree);
        return add.Code == 0
            ? null
            : WorkspaceArtifactCommitResult.Failed("git-add", SummarizeGitError(add.ErrorText));
    }

    private GitProcessResult RunAdd(
        string gitRoot, IReadOnlyList<string> pathspecs, IReadOnlyList<string> excluded,
        IReadOnlySet<string> addFree, TimeSpan timeout)
    {
        var addArgs = new List<string> { "add", "-A", "--" };
        addArgs.AddRange(pathspecs);
        addArgs.AddRange(BuildLiteralExcludePathspecs(excluded.Where(path => !addFree.Contains(path)).ToList()));
        return RunGitRetryingIndexLock(gitRoot, addArgs, timeout: timeout);
    }

    private GitProcessResult RunAddWithoutIgnoredExcludes(
        string gitRoot, IReadOnlyList<string> pathspecs, IReadOnlyList<string> excluded,
        IReadOnlySet<string> addFree, TimeSpan timeout)
    {
        var trackedArgs = new List<string> { "add", "-u", "--" };
        trackedArgs.AddRange(pathspecs);
        trackedArgs.AddRange(BuildLiteralExcludePathspecs(excluded.Where(path => !addFree.Contains(path)).ToList()));
        var tracked = RunGitRetryingIndexLock(gitRoot, trackedArgs, timeout: timeout);
        if (tracked.Code != 0) return tracked;

        var untracked = RunGit(gitRoot, ["ls-files", "-z", "--others", "--exclude-standard", "--",
            .. pathspecs, .. BuildLiteralExcludePathspecs(excluded)]);
        if (untracked.Code != 0) return untracked;
        var files = GitPaths(untracked);
        if (files.Length == 0) return tracked;
        var input = string.Concat(files.Select(file => $":(literal){file}\0"));
        return RunGitRetryingIndexLock(gitRoot,
            ["add", "-A", "--pathspec-from-file=-", "--pathspec-file-nul"], input, timeout);
    }

    // An ignored excluded path may already be staged by another writer.
    // Reset it after the add without ever adding an oversized tracked file.
    private void ResetPaths(string gitRoot, IReadOnlyCollection<string> paths)
    {
        if (paths.Count == 0) return;
        var reset = RunGit(gitRoot, ["reset", "-q", "--", .. BuildLiteralPathspecs(paths)]);
        if (reset.Code != 0)
            _logger.LogDebug("workspace-artifact ignored-path reset non-zero root={Root} error={Error}", gitRoot, reset.ErrorText);
    }

    /// <summary>The subset of <paramref name="paths"/> the repository ignores,
    /// from <c>git check-ignore --stdin</c>. Tracked files count only when
    /// <paramref name="noIndex"/> is true. A failing check returns an empty
    /// set, leaving the add-time fallback in <see cref="StageSkippingIgnored"/>
    /// to recover.</summary>
    private HashSet<string> CheckIgnored(string gitRoot, IReadOnlyList<string> paths, bool noIndex = false)
    {
        var ignored = new HashSet<string>(StringComparer.Ordinal);
        if (paths.Count == 0) return ignored;
        var check = RunGit(gitRoot, noIndex
            ? ["check-ignore", "--no-index", "-z", "--stdin"]
            : ["check-ignore", "-z", "--stdin"],
            string.Concat(paths.Distinct(StringComparer.Ordinal).Select(path => path + "\0")));
        if (check.Code == 0)
            ignored.UnionWith(check.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries));
        else if (check.Code != 1)
            _logger.LogDebug("workspace-artifact check-ignore failed root={Root} error={Error}", gitRoot, check.ErrorText);
        return ignored;
    }

    // Report newly encountered ignored paths once per repo. Split buckets can
    // alternate on every flush, so comparing only the previous bucket floods
    // the log even when the repo's ignored-path set has not grown.
    private void NoteIgnoredPaths(string gitRoot, string scope, IReadOnlyCollection<string> ignored)
    {
        if (ignored.Count == 0) return;
        var seen = _ignoredPathNotices.GetOrAdd(gitRoot, _ => new HashSet<string>(StringComparer.Ordinal));
        lock (seen)
        {
            var previousCount = seen.Count;
            seen.UnionWith(ignored);
            if (seen.Count == previousCount) return;
            _logger.LogInformation(
                "workspace-artifact-ignored-paths-dropped root={Root} scope={Scope} count={Count} first={First}",
                gitRoot, scope, seen.Count, string.Join(",", seen.Order(StringComparer.Ordinal).Take(IgnoredPathSample)));
        }
    }

    private const int IgnoredPathSample = 3;
    private const string IgnoredPathsHeader = "paths are ignored by one of your .gitignore files";

    internal static bool IsIgnoredPathsError(string errorText)
        => errorText.Contains(IgnoredPathsHeader, StringComparison.OrdinalIgnoreCase);

    /// <summary>The paths listed after git's "The following paths are ignored"
    /// header, up to the first <c>hint:</c> line.</summary>
    internal static List<string> ParseIgnoredPaths(string errorText)
    {
        var paths = new List<string>();
        var inList = false;
        foreach (var raw in errorText.Split('\n'))
        {
            var line = raw.Trim();
            if (!inList)
            {
                inList = line.Contains(IgnoredPathsHeader, StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (line.Length == 0) continue;
            if (line.StartsWith("hint:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("fatal:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("error:", StringComparison.OrdinalIgnoreCase))
                break;
            paths.Add(line.Replace('\\', '/'));
        }
        return paths;
    }

    /// <summary>
    /// Compact git error text for a failure result and its log line: an
    /// ignored-paths refusal becomes the count and the first few paths, and any
    /// other error keeps its first lines (AGT-3865).
    /// </summary>
    internal static string SummarizeGitError(string errorText, int maximumLines = 3)
    {
        if (string.IsNullOrWhiteSpace(errorText)) return errorText;
        if (IsIgnoredPathsError(errorText))
        {
            var paths = ParseIgnoredPaths(errorText);
            var shown = string.Join(", ", paths.Take(maximumLines));
            var more = paths.Count > maximumLines ? $", +{paths.Count - maximumLines} more" : string.Empty;
            return $"{paths.Count} paths ignored by .gitignore ({shown}{more})";
        }
        var lines = errorText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.StartsWith("hint:", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (lines.Count <= maximumLines) return string.Join(" | ", lines);
        return string.Join(" | ", lines.Take(maximumLines)) + $" | (+{lines.Count - maximumLines} more lines)";
    }

    private WorkspaceArtifactCommitResult? UnstageSecurityStoreContent(string gitRoot)
    {
        var staged = RunGit(gitRoot,
            ["diff", "--cached", "--name-only", "-z", "--no-renames", "--diff-filter=d", "--",
                $":(top,icase){AgentStudio.Git.SecurityStorePathPolicy.DirectoryName}"]);
        if (staged.Code != 0)
            return WorkspaceArtifactCommitResult.Failed("git-diff-cached", staged.ErrorText);
        var paths = staged.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (paths.Length == 0) return null;

        var resetArgs = new List<string> { "reset", "-q", "--" };
        resetArgs.AddRange(BuildLiteralPathspecs(paths));
        var reset = RunGitRetryingIndexLock(gitRoot, resetArgs);
        if (reset.Code != 0)
            return WorkspaceArtifactCommitResult.Failed("security-store-unstage", reset.ErrorText);
        _logger.LogWarning("workspace-tracked-sweep skipped staged .security paths count={Count} root={Root}",
            paths.Length, gitRoot);
        return null;
    }

    private static List<string> BuildLiteralPathspecs(IEnumerable<string> paths) =>
        paths.Select(path => $":(top,literal){path}").ToList();

    private static List<string> BuildLiteralExcludePathspecs(IReadOnlyList<string> paths) =>
        paths.Select(path => $":(exclude,top,literal){path}").ToList();

    private static bool IsRuntimeOnlyPath(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.StartsWith("logs/bus/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(".metadata/attempt-authority", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(".metadata/move-follow-ups/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(".metadata/failure-fingerprints/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(".metadata/morning-rounds/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(".metadata/speech/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(".metadata/daily-update/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(".metadata/journal-visits/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Normalize exclude globs into git reset pathspecs (default magic,
    /// where <c>*</c> also matches <c>/</c>), dropping blanks.</summary>
    private static List<string> NormalizeExcludeGlobs(IReadOnlyList<string> excludeGlobs)
    {
        var specs = new List<string>();
        if (excludeGlobs == null) return specs;
        foreach (var glob in excludeGlobs)
        {
            if (string.IsNullOrWhiteSpace(glob)) continue;
            specs.Add(glob.Trim());
        }
        return specs;
    }

    /// <summary>Turn exclude globs into <c>:(exclude)</c> magic pathspecs (default
    /// magic, where <c>*</c> also matches <c>/</c>, so a glob matches at any depth
    /// under the staged data paths) for the partial-commit's file set. Blanks are
    /// dropped; a glob already written as an exclude pathspec is passed through.</summary>
    private static List<string> BuildExcludePathspecs(IReadOnlyList<string> excludeGlobs)
    {
        var specs = new List<string>();
        if (excludeGlobs == null) return specs;
        foreach (var glob in excludeGlobs)
        {
            if (string.IsNullOrWhiteSpace(glob)) continue;
            var trimmed = glob.Trim();
            specs.Add(trimmed.StartsWith(":", StringComparison.Ordinal) ? trimmed : $":(exclude){trimmed}");
        }
        return specs;
    }

    private GitProcessResult RunGitRetryingIndexLock(
        string gitRoot, IReadOnlyList<string> args, string? stdin = null, TimeSpan? timeout = null)
        => RunWithIndexLockRetry(
            () => RunGit(gitRoot, args, stdin, timeout),
            _indexLockRetryAttempts,
            attempt => Thread.Sleep(_indexLockRetryBackoffMs * attempt));

    /// <summary>
    /// The time limit for adding and committing <paramref name="pathspecs"/>:
    /// sized by the bytes of the files git has to hash, the modified and
    /// untracked ones (<see cref="WorkspaceAddTimeoutPolicy"/>, AGT-3409).
    /// <c>git ls-files</c> reads the index without taking its lock.
    /// </summary>
    private TimeSpan AddTimeout(string gitRoot, IReadOnlyList<string> pathspecs, IReadOnlyList<string> refusedSpecs)
    {
        long? bytes = null;
        var list = RunGit(gitRoot,
            ["ls-files", "-z", "--modified", "--others", "--exclude-standard", "--", .. pathspecs, .. refusedSpecs]);
        if (list.Code == 0)
            bytes = SumFileBytes(gitRoot, list.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries));
        else
            _logger.LogDebug("workspace-artifact add-size listing failed root={Root} error={Error}", gitRoot, list.ErrorText);
        var timeout = WorkspaceAddTimeoutPolicy.For(
            bytes, WorkspaceAddTimeoutPolicy.DefaultBase, _addBytesPerSecond, _addMaximumTimeout);
        if (timeout > WorkspaceAddTimeoutPolicy.DefaultBase)
            _logger.LogInformation(
                "workspace-artifact-add-timeout root={Root} bytes={Bytes} timeoutSeconds={Seconds}",
                gitRoot, bytes?.ToString(CultureInfo.InvariantCulture) ?? "unknown", (int)timeout.TotalSeconds);
        return timeout;
    }

    private static long SumFileBytes(string gitRoot, IEnumerable<string> relativePaths)
    {
        long total = 0;
        foreach (var relative in relativePaths.Distinct(StringComparer.Ordinal))
        {
            try
            {
                var file = new FileInfo(Path.Combine(gitRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
                if (file.Exists) total += file.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                SilentCatch.Note(ex, "WorkspaceArtifactCommitService: add-size estimate skips an unreadable path");
            }
        }
        return total;
    }

    /// <summary>
    /// Retry a git invocation while it fails on <c>.git/index.lock</c>
    /// contention. Pure over an injected <paramref name="run"/> so the retry
    /// contract is unit-testable without real git or real time (the debounce
    /// path uses virtual time; this one uses a no-op backoff).
    /// </summary>
    internal static GitProcessResult RunWithIndexLockRetry(
        Func<GitProcessResult> run,
        int attempts,
        Action<int>? backoff)
    {
        var result = run();
        var max = Math.Max(1, attempts);
        for (var attempt = 1; attempt < max && IsIndexLockContention(result.Code, result.ErrorText); attempt++)
        {
            backoff?.Invoke(attempt);
            result = run();
        }
        return result;
    }

    internal static bool IsIndexLockContention(int code, string errorText)
    {
        if (code == 0 || string.IsNullOrEmpty(errorText)) return false;
        return errorText.Contains("index.lock", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("Another git process", StringComparison.OrdinalIgnoreCase)
            || (errorText.Contains("Unable to create", StringComparison.OrdinalIgnoreCase)
                && errorText.Contains(".lock", StringComparison.OrdinalIgnoreCase));
    }

    private string? ResolveGitRoot(string workspaceRoot)
    {
        var result = RunGit(workspaceRoot, ["rev-parse", "--show-toplevel"]);
        return result.Code == 0 && !string.IsNullOrWhiteSpace(result.Out)
            ? Path.GetFullPath(result.Out.Trim())
            : null;
    }

    private static List<string> BuildPathspecs(
        string gitRoot,
        string? beforeMoveFolderPath,
        string? afterMoveFolderPath)
    {
        var result = new List<string>();
        AddPathspec(result, gitRoot, beforeMoveFolderPath);
        AddPathspec(result, gitRoot, afterMoveFolderPath);
        return result
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void AddPathspec(List<string> result, string gitRoot, string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        var full = Path.GetFullPath(folderPath);
        var rel = Path.GetRelativePath(gitRoot, full);
        if (string.IsNullOrWhiteSpace(rel)
            || rel == "."
            || rel.StartsWith("..", StringComparison.Ordinal)
            || Path.IsPathRooted(rel))
        {
            return;
        }
        result.Add(rel.Replace('\\', '/'));
    }

    private static string NormalizeVerdict(ReviewDecisionKind verdict) => verdict switch
    {
        ReviewDecisionKind.AcceptAsDone => "accept",
        ReviewDecisionKind.Reissue => "reissue",
        ReviewDecisionKind.Escalate => "escalate",
        ReviewDecisionKind.Skipped => "skipped",
        _ => verdict.ToString().ToLowerInvariant(),
    };

    private static string NormalizeToken(string value) =>
        value.Trim().Replace(' ', '-').ToLowerInvariant();

    private static string? ResolveTerminalStatusToken(JsonElement step)
    {
        if (!step.TryGetProperty("status", out var el)) return null;

        PipelineStepStatus? status = null;
        string? raw = null;
        if (el.ValueKind == JsonValueKind.String)
        {
            raw = el.GetString();
            if (!string.IsNullOrWhiteSpace(raw)
                && Enum.TryParse<PipelineStepStatus>(raw, ignoreCase: true, out var parsed))
            {
                status = parsed;
            }
        }
        else if (el.ValueKind == JsonValueKind.Number
                 && el.TryGetInt32(out var numeric)
                 && Enum.IsDefined(typeof(PipelineStepStatus), numeric))
        {
            status = (PipelineStepStatus)numeric;
        }

        return status switch
        {
            PipelineStepStatus.Passed or PipelineStepStatus.Failed or PipelineStepStatus.Skipped
                or PipelineStepStatus.NotApplicable
                or PipelineStepStatus.NeedsDecision => status.Value.ToString(),
            null when !string.IsNullOrWhiteSpace(raw) => raw,
            _ => null,
        };
    }

    private static string? GetString(JsonElement obj, string property)
        => obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static GitProcessResult RunGit(
        string cwd, IReadOnlyList<string> args, string? stdin = null, TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin != null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        var result = AgentStudio.Git.GitProcessBoundary.Run(psi, stdin, timeout ?? WorkspaceAddTimeoutPolicy.DefaultBase);
        return new GitProcessResult(result.StandardOutput, result.StandardError, result.ExitCode);
    }

    internal sealed record GitProcessResult(string Out, string Err, int Code)
    {
        public string ErrorText => string.IsNullOrWhiteSpace(Err) ? Out.Trim() : Err.Trim();
    }
}

/// <summary>
/// Outcome of one workspace commit. <see cref="Deferred"/> means git refused
/// on a lock and the commit is retried in the background: a success for the
/// caller, with the lock error kept in <see cref="Error"/> (AGT-3409).
/// </summary>
public sealed record WorkspaceArtifactCommitResult(
    bool Success,
    bool DidCommit,
    string? Sha,
    int? RunIndex,
    string? Steps,
    string? Error,
    bool Deferred = false)
{
    /// <summary>Repository-relative paths that exceeded the transport cap or blocked a complete journal publication.</summary>
    public IReadOnlyList<string> RefusedEvidencePaths { get; init; } = [];
    public bool EvidenceDurabilityIncomplete => RefusedEvidencePaths.Count > 0;

    public static WorkspaceArtifactCommitResult DeferredOnLock(string error) =>
        new(true, false, null, null, null, $"deferred: {error}", Deferred: true);

    public static WorkspaceArtifactCommitResult Committed(string? sha, int runIndex, string steps) =>
        new(true, true, sha, runIndex, steps, null);

    public static WorkspaceArtifactCommitResult Skipped(string reason) =>
        new(true, false, null, null, null, reason);

    public static WorkspaceArtifactCommitResult Failed(string phase, string error) =>
        new(false, false, null, null, null, $"{phase}: {error}");
}
