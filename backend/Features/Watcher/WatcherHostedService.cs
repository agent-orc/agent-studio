using AgentStudio.Tasks;
using AgentStudio.TeamMembers;

namespace AgentStudio.Watcher;

/// <summary>Structured summary of one sweep, mirroring <c>AcceptanceRailSnapshot</c> for the status endpoint and the <c>watcher-run</c> log line.</summary>
public sealed record WatcherRunSnapshot
{
    public DateTime? LastRunAtUtc { get; init; }
    public string SweepId { get; init; } = "";
    public bool Enabled { get; init; }
    public int ObservationsCollected { get; init; }
    public int CasesUpdated { get; init; }
    public int ProposalsCreated { get; init; }
    public int CommentsAppended { get; init; }
    public int ContingentBlocked { get; init; }
    public int AnalysisCalls { get; init; }
    public string? Error { get; init; }

    public static WatcherRunSnapshot Idle(string reason) => new() { Error = reason };
}

/// <summary>
/// The W1+W2 hosted sweep (§7 operating model): runs every registered
/// detector probe on a fixed cadence, folds observations into durable cases,
/// and for cases that persist across
/// <see cref="WatcherOptions.PersistenceSweepsBeforeProposal"/> sweeps, drafts
/// a ticket proposal (§10.3) subject to the contingent (§10.4). Shadow mode
/// by construction: the only mutation authority this service ever exercises
/// is <see cref="WatcherProposalDraftingService"/> creating a proposal card,
/// appending a comment, or archiving its own untouched draft once the finding
/// no longer applies - never another lane move, a merge, or a Git operation.
/// Kill switch: <c>Watcher:Enabled</c>, re-read every tick like
/// <c>AcceptanceRail:Enabled</c>.
/// </summary>
public sealed class WatcherHostedService : BackgroundService
{
    private readonly IEnumerable<IWatcherSignalProbe> _probes;
    private readonly WatcherCaseEngine _engine;
    private readonly WatcherCaseStore _caseStore;
    private readonly WatcherEvidencePackBuilder _packs;
    private readonly WatcherAnalysisService _analysis;
    private readonly WatcherProposalDraftingService _drafting;
    private readonly WatcherActivityProjector _activity;
    private readonly WatcherContingentService _contingent;
    private readonly TaskScannerService _scanner;
    private readonly IConfiguration _configuration;
    private readonly ILogger<WatcherHostedService> _logger;
    private readonly TimeProvider _time;
    private readonly TeamMemberSweepCoordinator? _teamMembers;
    private readonly TeamMemberOccurrenceService? _occurrences;
    private readonly InstallationModelWatch? _modelWatch;
    private readonly InstallationChiefOfStaff? _chiefOfStaff;
    private readonly InstallationDuties? _installationDuties;
    private readonly AgentStudio.Magazine.WeeklyIssueService? _weeklyIssues;
    private readonly AgentStudio.Magazine.PresenterDeckService? _presenterDecks;

    public WatcherRunSnapshot Current { get; private set; } = WatcherRunSnapshot.Idle("Not run yet.");

    public WatcherHostedService(
        IEnumerable<IWatcherSignalProbe> probes,
        WatcherCaseEngine engine,
        WatcherCaseStore caseStore,
        WatcherEvidencePackBuilder packs,
        WatcherAnalysisService analysis,
        WatcherProposalDraftingService drafting,
        WatcherActivityProjector activity,
        WatcherContingentService contingent,
        TaskScannerService scanner,
        IConfiguration configuration,
        ILogger<WatcherHostedService> logger,
        TimeProvider? time = null,
        TeamMemberSweepCoordinator? teamMembers = null, TeamMemberOccurrenceService? occurrences = null,
        AgentStudio.Magazine.WeeklyIssueService? weeklyIssues = null,
        AgentStudio.Magazine.PresenterDeckService? presenterDecks = null, InstallationModelWatch? modelWatch = null,
        InstallationDuties? installationDuties = null, InstallationChiefOfStaff? chiefOfStaff = null)
    {
        _probes = probes;
        _engine = engine;
        _caseStore = caseStore;
        _packs = packs;
        _analysis = analysis;
        _drafting = drafting;
        _activity = activity;
        _contingent = contingent;
        _scanner = scanner;
        _configuration = configuration;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _teamMembers = teamMembers;
        _modelWatch = modelWatch;
        _installationDuties = installationDuties;
        _chiefOfStaff = chiefOfStaff;
        _occurrences = occurrences;
        _weeklyIssues = weeklyIssues;
        _presenterDecks = presenterDecks;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            var options = WatcherOptions.FromConfiguration(_configuration);
            try
            {
                if (options.Enabled || options.OperationalMonitoringEnabled)
                    await RunOnceAsync(options, stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _logger.LogWarning(ex, "Watcher sweep failed"); }

            options = WatcherOptions.FromConfiguration(_configuration);
            try { await Task.Delay(TimeSpan.FromSeconds(options.IntervalSeconds), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Pure-enough, testable single sweep. Same shape as <c>AcceptanceRailHostedService.RunOnceAsync</c>.</summary>
    public async Task<WatcherRunSnapshot> RunOnceAsync(WatcherOptions? optionsOverride = null, CancellationToken ct = default)
    {
        await _scanner.WaitForFirstPublicationAsync(ct).ConfigureAwait(false);
        var workspaceRoot = _configuration["TaskRepository"];
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            Current = WatcherRunSnapshot.Idle("TaskRepository not configured.");
            return Current;
        }

        var options = optionsOverride ?? WatcherOptions.FromConfiguration(_configuration);
        var budgets = WatcherContingentBudgets.FromConfiguration(_configuration);
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        // Wall-clock plus a random suffix, not an in-memory counter: a
        // counter resets to zero on every process restart and would collide
        // with the prior process's last sweep id, silently losing the "two
        // distinct sweeps" signal the durable case store is supposed to
        // survive a restart for.
        var sweepId = $"{nowUtc:O}-{Guid.NewGuid():N}";

        var observations = new List<WatcherSignalObservation>();
        var operationalProbeSucceeded = false;
        var everyProbeSucceeded = options.Enabled;
        var contradictionProbeSucceeded = false;
        foreach (var probe in _probes.Where(p => options.Enabled
            || options.OperationalMonitoringEnabled && p is OperationalStallProbe))
        {
            try
            {
                observations.AddRange(probe.Collect(workspaceRoot, nowUtc));
                if (probe is OperationalStallProbe) operationalProbeSucceeded = true;
                if (probe.Name == TaskLaneIntegrationContradictionProbe.ProbeName) contradictionProbeSucceeded = true;
            }
            catch (Exception ex)
            {
                everyProbeSucceeded = false;
                _logger.LogWarning(ex, "watcher-probe-failed probe={Probe}", probe.Name);
            }
        }

        // Team member admission is part of the same Watcher sweep. It only writes
        // occurrence receipts; PT-4 owns the model call and publication.
        if (_teamMembers is not null)
            try
            {
                var receipts = await _teamMembers.SweepAsync(nowUtc, observations, ct);
                if (_occurrences is not null)
                {
                    await _occurrences.PublishRefusalsAsync(receipts, nowUtc, ct);
                    await _occurrences.ResumeReportPublicationsAsync(ct);
                    await _occurrences.RunWardenAsync(nowUtc, ct);
                    await _occurrences.RecomputeAllOpenAsync(nowUtc, ct);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { _logger.LogWarning(ex, "Team member admission sweep failed"); }

        if (_modelWatch is not null)
            try { await _modelWatch.SweepAsync(nowUtc, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { _logger.LogWarning(ex, "Installation model watch sweep failed"); }

        if (_installationDuties is not null)
            try { await _installationDuties.SweepAsync(nowUtc, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { _logger.LogWarning(ex, "Installation duty sweep failed"); }

        if (_chiefOfStaff is not null)
            try { await _chiefOfStaff.SweepAsync(nowUtc, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { _logger.LogWarning(ex, "Installation Chief of staff sweep failed"); }

        if (_weeklyIssues is not null)
            try { await _weeklyIssues.ComposeDueAllAsync(nowUtc, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "Weekly issue composition failed"); }
        if (_presenterDecks is not null)
            try { await _presenterDecks.ComposeDueAllAsync(nowUtc, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "Presenter deck composition failed"); }

        var ingest = _engine.Ingest(workspaceRoot, observations, sweepId, options, nowUtc);

        // Noise rule (§4): a brand-new fingerprint raises one Problem entry,
        // and so does a closed case that comes back. A recurring one only
        // updates the durable case counters.
        var reopened = ingest.Reopened.Select(c => c.Fingerprint).ToHashSet(StringComparer.Ordinal);
        foreach (var freshCase in ingest.UpdatedCases.Where(c => c.OccurrenceCount == 1 || reopened.Remove(c.Fingerprint)))
            _activity.ProjectFindingRaised(freshCase, _packs.Build(freshCase));

        if (operationalProbeSucceeded)
            foreach (var cleared in _engine.ResolveClearedOperationalCases(workspaceRoot, observations, nowUtc))
                _activity.ProjectResolved(cleared);
        // Only a sweep in which every detector probe ran proves a finding gone.
        if (everyProbeSucceeded)
            foreach (var cleared in _engine.ResolveClearedCases(workspaceRoot, observations, nowUtc))
                _activity.ProjectResolved(cleared);

        if (contradictionProbeSucceeded)
        {
            foreach (var cleared in _engine.ResolveClearedContradictionCases(workspaceRoot, observations, nowUtc))
                _activity.ProjectResolved(cleared);
            // Every sweep retries the withdrawal, so a draft whose archive move
            // failed or was interrupted by a restart is withdrawn later.
            foreach (var cleared in _caseStore.All(workspaceRoot).Where(x => x.State == WatcherCaseStates.Resolved
                && x.ClearedReason is not null && x.ProposalId is not null))
            {
                try
                {
                    var withdrawn = await _drafting.WithdrawUntouchedDraftAsync(workspaceRoot, cleared, nowUtc, ct);
                    if (!ReferenceEquals(withdrawn, cleared)) _caseStore.Save(workspaceRoot, withdrawn);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                { _logger.LogWarning(ex, "Withdrawing the draft of Watcher case {CaseId} failed", cleared.Id); }
            }
        }

        var proposalsCreated = 0;
        var commentsAppended = 0;
        var contingentBlocked = 0;
        var analysisCalls = 0;

        foreach (var readyCase in ingest.ReadyForProposal.Where(_ => options.Enabled))
        {
            // Every draft needs the proposal budget. Without it the analysis
            // would only be repeated on every sweep and thrown away; the case
            // stays open and is analysed once the budget allows a draft.
            if (!_contingent.CanCreateProposal(workspaceRoot, budgets, nowUtc))
            {
                contingentBlocked++;
                continue;
            }

            var pack = _packs.Build(readyCase);
            WatcherAnalysisReceipt? analysis = null;

            if (_analysis.NeedsAnalysis(readyCase.DetectorClass) && _contingent.CanCallModel(workspaceRoot, budgets, nowUtc))
            {
                analysis = await _analysis.AnalyzeAsync(readyCase, pack, ct);
                _contingent.RecordModelCall(workspaceRoot, analysis.InputTokens + analysis.OutputTokens, nowUtc);
                analysisCalls++;
                _activity.ProjectAnalysisComplete(readyCase, analysis);
            }

            var draft = _drafting.Draft(workspaceRoot, readyCase, pack, analysis, budgets, nowUtc);
            switch (draft.Outcome)
            {
                case WatcherDraftOutcome.Created:
                    proposalsCreated++;
                    var created = readyCase with
                    {
                        State = WatcherCaseStates.DecisionRequired,
                        ProposalId = draft.Proposal!.Id,
                        ProposalJobId = draft.Proposal.JobId,
                        EvidenceDigest = pack.DigestSha256,
                    };
                    _caseStore.Save(workspaceRoot, created);
                    _activity.ProjectDecisionRequired(created, draft.Proposal);
                    break;

                case WatcherDraftOutcome.Commented:
                    commentsAppended++;
                    var commented = readyCase with { ProposalId = draft.Proposal!.Id, IsCommentOnly = true, EvidenceDigest = pack.DigestSha256 };
                    _caseStore.Save(workspaceRoot, commented);
                    _activity.ProjectDecisionRequired(commented, draft.Proposal);
                    break;

                case WatcherDraftOutcome.ContingentExhausted:
                    // Stays Open: the backlog is visible via the cases listing
                    // and will draft on a later sweep once the contingent
                    // resets. Not a terminal - a budget window is transient.
                    contingentBlocked++;
                    break;

                case WatcherDraftOutcome.CreationFailed:
                    break;
            }
        }

        Current = new WatcherRunSnapshot
        {
            LastRunAtUtc = nowUtc,
            SweepId = sweepId,
            Enabled = options.Enabled,
            ObservationsCollected = observations.Count,
            CasesUpdated = ingest.UpdatedCases.Count,
            ProposalsCreated = proposalsCreated,
            CommentsAppended = commentsAppended,
            ContingentBlocked = contingentBlocked,
            AnalysisCalls = analysisCalls,
        };

        _logger.LogInformation(
            "watcher-run observations={Observations} casesUpdated={CasesUpdated} proposals={Proposals} comments={Comments} contingentBlocked={ContingentBlocked} analysisCalls={AnalysisCalls} lastRunAtUtc={LastRunAtUtc}",
            Current.ObservationsCollected, Current.CasesUpdated, Current.ProposalsCreated, Current.CommentsAppended,
            Current.ContingentBlocked, Current.AnalysisCalls, Current.LastRunAtUtc);

        return Current;
    }
}
