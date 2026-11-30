using System.Threading.Channels;
using AgentStudio.Git;
using AgentStudio.Operator;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Runner;

namespace AgentStudio.Tasks;

/// <summary>Publishes the acceptance owner's current candidates and closes old observations.</summary>
internal sealed class AcceptanceCandidateObserver(
    TaskScannerService scanner,
    AcceptanceReadinessService readiness,
    TaskTransitionService transitions,
    TaskChangeNotifier notifier,
    TaskWatcherService watcher,
    GitStateIndexService gitIndex,
    PostMergeRunStore postMerge,
    ProjectRegistry projects,
    OperatorDecisionLog events,
    TimeProvider clock,
    ILogger<AcceptanceCandidateObserver> logger) : BackgroundService
{
    private const string EventType = OperatorDecisionTypes.AcceptanceCandidateChanged;
    private static readonly TimeSpan ReconciliationInterval = TimeSpan.FromMinutes(1);
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Lock _gate = new();
    private readonly HashSet<string> _projects = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _paths = new(FileSystemPathComparer.Instance);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        transitions.OnJobMoved += OnMove;
        notifier.TaskUpdated += OnTaskChanged;
        notifier.TaskCreated += OnTaskChanged;
        notifier.TaskDeleted += OnTaskChanged;
        notifier.TaskMoved += OnNotifierMove;
        watcher.OnPathChanged += OnPath;
        gitIndex.RepositoryIndexed += OnRepositoryIndexed;
        postMerge.GreenRecorded += WakeProject;
        try
        {
            await scanner.WaitForFirstPublicationAsync(stoppingToken);
            var reconcileAt = DateTimeOffset.MinValue;
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = clock.GetUtcNow();
                var all = now >= reconcileAt;
                try
                {
                    Reconcile(all, stoppingToken);
                    if (all)
                    {
                        events.AcceptanceReconciled = true;
                        reconcileAt = now + ReconciliationInterval;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Acceptance candidate reconciliation failed.");
                    events.AcceptanceReconciled = false;
                    reconcileAt = now + TimeSpan.FromSeconds(5);
                }

                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var delay = reconcileAt - clock.GetUtcNow();
                if (delay > TimeSpan.Zero)
                    await Task.WhenAny(_wake.Reader.WaitToReadAsync(wait.Token).AsTask(),
                        Task.Delay(delay, clock, wait.Token));
                await wait.CancelAsync();
                _wake.Reader.TryRead(out _);
            }
        }
        finally
        {
            transitions.OnJobMoved -= OnMove;
            notifier.TaskUpdated -= OnTaskChanged;
            notifier.TaskCreated -= OnTaskChanged;
            notifier.TaskDeleted -= OnTaskChanged;
            notifier.TaskMoved -= OnNotifierMove;
            watcher.OnPathChanged -= OnPath;
            gitIndex.RepositoryIndexed -= OnRepositoryIndexed;
            postMerge.GreenRecorded -= WakeProject;
        }
    }

    private void OnMove(string project, string jobId, string from, string to) => WakeProject(project);
    private void OnTaskChanged(TaskChangeEvent change) => WakeProject(change.ProjectName);
    private void OnNotifierMove(TaskMoveEvent change) => WakeProject(change.ProjectName);
    private void OnRepositoryIndexed(string project, DateTimeOffset at) => WakeProject(project);

    private void WakeProject(string project)
    {
        lock (_gate) _projects.Add(project);
        _wake.Writer.TryWrite(true);
    }

    private void OnPath(string path)
    {
        var name = Path.GetFileName(path);
        if (name is not ("task.json" or "pending-intent.json" or "pending-intent.consumed.json" or "brief-version"
            or "prompt.md" or CompletionContentEvidence.LocalAdmissionFile or ReviewSubjectStore.FileName
            or IntegrationVerificationStore.FileName or PublishedGateEvidenceStore.FileName
            or ExternalPublishedVerificationStore.FileName)
            && !RemoteReviewSettlementJournal.IsJournalFileName(name)) return;
        lock (_gate) _paths.Add(path);
        _wake.Writer.TryWrite(true);
    }

    private void Reconcile(bool all, CancellationToken ct)
    {
        string[] changedProjects;
        string[] paths;
        lock (_gate)
        {
            changedProjects = [.. _projects];
            paths = [.. _paths];
            _projects.Clear();
            _paths.Clear();
        }
        if (!all && changedProjects.Length == 0 && paths.Length == 0) return;

        var open = events.ReadOpenAcceptanceCandidates();
        var board = scanner.ScanAllAutomationJobs();
        var seen = new HashSet<(string Project, string Task)>();
        foreach (var card in board)
        {
            ct.ThrowIfCancellationRequested();
            if (!AcceptanceReadinessService.SelectCandidate(card) && open.Count == 0) continue;
            var project = projects.FindByStorageLocation(card.WatchPath);
            if (project is null) continue;
            if (!all && !changedProjects.Contains(card.ProjectName, StringComparer.OrdinalIgnoreCase)
                && !changedProjects.Contains(project.Id, StringComparer.OrdinalIgnoreCase)
                && !paths.Any(path => Affects(path, card))) continue;

            var key = (project.Id, AcceptanceReadinessService.CandidateTaskKey(card));
            seen.Add(key);
            open.TryGetValue(key, out var previous);
            if (previous is null && !AcceptanceReadinessService.SelectCandidate(card)) continue;
            var current = readiness.EvaluateCandidate(scanner, card, ct);
            if (current.Status != "unavailable")
                Publish(project.Id, previous, current);
        }

        foreach (var (key, previous) in open)
        {
            if (seen.Contains(key)) continue;
            var project = projects.FindByIdOrDisplayName(key.Project);
            if (project is null) continue;
            if (!all && !changedProjects.Contains(project.Id, StringComparer.OrdinalIgnoreCase)
                && !changedProjects.Contains(previous.ProjectName, StringComparer.OrdinalIgnoreCase)) continue;
            var card = scanner.FindJob(previous.JobId, project.StorageLocation);
            var current = card is null ? previous with
            {
                OpportunityId = null,
                Status = "superseded",
                Reason = "The observed task is no longer available.",
                ObservedAtUtc = clock.GetUtcNow().UtcDateTime,
            } : readiness.EvaluateCandidate(scanner, card, ct);
            if (current.Status != "unavailable")
                Publish(key.Project, previous, current);
        }
    }

    private static bool Affects(string path, TaskInfo card)
    {
        var name = Path.GetFileName(path);
        if (name is PublishedGateEvidenceStore.FileName or ExternalPublishedVerificationStore.FileName)
            return WatchPathComparison.PathsEqual(Path.GetDirectoryName(path), card.WatchPath);
        var relative = Path.GetRelativePath(card.FolderPath, path);
        return relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    private void Publish(string project, AcceptanceCandidate? previous, AcceptanceCandidate current)
    {
        if (current.MatchingOpportunityId(previous) is not null) return;
        if (previous is not null && (previous.Status == "available" || current.EvidenceFingerprint is null))
        {
            var status = current.Status is "missed" or "completed" ? current.Status : "superseded";
            var closed = previous with
            {
                Status = status,
                Reason = status == current.Status ? current.Reason : "The observed acceptance evidence or generation changed.",
                ObservedCutoffUtc = current.ObservedCutoffUtc ?? current.ObservedAtUtc,
                EvidenceRequest = null,
            };
            Append(project, closed);
        }
        // Evidence can recur after closure. Give each publication its own handoff ID.
        if (current.EvidenceFingerprint is { } fingerprint)
            Append(project, current with { OpportunityId = $"{Guid.NewGuid():N}.{fingerprint}" });
    }

    private void Append(string project, AcceptanceCandidate candidate)
    {
        var fact = new OperatorDecisionFact(EventType, $"{EventType}|{candidate.OpportunityId}|{candidate.Status}",
            project, candidate.TaskKey, candidate.Reason, candidate.ObservedAtUtc, [])
        { AcceptanceCandidate = candidate };
        events.Append([fact]);
    }
}
