using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Integration;

public sealed partial class PostMergeIncidentService
{
    private const string SystemPrincipal = "system:post-merge";
    private const string LiftCondition = "Two consecutive covering passes in the standard envelope on tips containing the repair integration, or an owner lift.";
    private readonly TestQuarantineStore _quarantines;
    private readonly AgentStudio.TeamMembers.LineGuardianStore _guardian;
    private readonly AgentStudio.Bus.AgentMessageBusBridge? _guardianBus;
    private readonly AgentStudio.Git.GitService? _git;
    private readonly ModelRoutingPolicyRegistry _routing;
    private readonly IModelRoutingModeProvider? _routingMode;
    private readonly Func<ProjectRecord, string, string, bool>? _containsRepair;

    public void Apply(ProjectRecord project, PostMergeRunRecord run)
    {
        if (!IsTriageReceipt(run))
        {
            RecordGuardianReceipt(project, run);
            return;
        }
        lock (_gate)
        {
            ApplyPendingReceipts(project, _store.Read(project.Id), run);
            RecordMissedFaults(project);
        }
    }

    private void ApplyPendingReceipts(ProjectRecord project, PostMergeProjectState state, PostMergeRunRecord? submitted = null)
    {
        ReconcileLifted(project, state);
        CloseCompletedReviewIncidents(project);
        if (state.ActiveRun is not null) return;

        var journal = _quarantines.Read(project.Id).IncidentLog;
        var applied = journal.Where(log => log.DecisionId == log.RunId + ":legacy" || log.DecisionId == log.RunId + ":applied")
            .Select(log => log.RunId).ToHashSet(StringComparer.Ordinal);
        var runs = state.Runs.ToList();
        var latest = runs.FindLastIndex(IsTriageReceipt);
        // An unrelated terminal receipt can arrive before a persisted failure's effects finish.
        // Recover the failure in receipt order, including when the newer receipt is already journaled.
        for (var index = 0; index < latest; index++)
        {
            var pending = runs[index];
            if (pending.Status != "red" || pending.TestVerdicts is not { Count: > 0 } || applied.Contains(pending.Id)) continue;
            var laterRuns = runs.Skip(index + 1).Select(run => run.Id).ToHashSet(StringComparer.Ordinal);
            ApplyReceipt(project, pending, laterRuns);
        }
        var current = latest >= 0 ? runs[latest] : submitted;
        if (current is not null && !applied.Contains(current.Id)) ApplyReceipt(project, current);
    }

    private void ApplyReceipt(ProjectRecord project, PostMergeRunRecord run, IReadOnlySet<string>? laterRuns = null)
    {
        var state = _store.Read(project.Id);
        var quarantine = _quarantines.Read(project.Id);
        if (MonolithTransitionAdapter.PostMergeMemoryFailure(run) is { } memoryReason)
        {
            if (laterRuns is null)
                _store.SetDevelopDisposition(project.Id, state.LineStop is null ? "inconclusive" : "red", state.LineStop, run.Id);
            _quarantines.Log(project.Id, new(run.Id + ":applied", nameof(PostMergeEnvironmentFaultPolicy), "receipt.v1",
                Digest(JsonSerializer.Serialize(run)), "Environment", null, [nameof(RedTestAction.MarkInconclusive)],
                [], LiftCondition, memoryReason, run.Id, run.TipSha, "", run.Id, SystemPrincipal, _clock.GetUtcNow()));
            return;
        }
        if (run.MissingEnvelopeSignal() is { } signal)
        {
            var test = PostMergeEnvironmentFault.SignalSubject(signal);
            var facts = new RedTestTriageFacts(test, "receipt", RedTestCategory.Base)
            { EnvelopeCanary = RedTestResult.Fail, IncidentFingerprint = run.Id };
            var decision = MonolithTransitionAdapter.RedTestTriage(facts);
            var envelopeReason = decision.Decisions.Single().Reason + " " + PostMergeEnvironmentFault.SignalDetail(run, signal);
            _guardian.Evaluate(project.Id, run, facts, decision, _clock.GetUtcNow(), run.Id + ":envelope");
            if (laterRuns is null)
                _store.SetDevelopDisposition(project.Id, state.LineStop is null ? "inconclusive" : "red", state.LineStop, run.Id);
            _quarantines.Log(project.Id, new(run.Id + ":applied", nameof(RedTestTriagePolicy), "receipt.v1",
                Digest(JsonSerializer.Serialize(run)), decision.Classification.ToString(), null,
                [nameof(RedTestAction.MarkInconclusive)], [], LiftCondition, envelopeReason,
                run.Id, run.TipSha, test, run.Id, SystemPrincipal, _clock.GetUtcNow()));
            return;
        }
        if (run.TestVerdicts is not null || run.Status == "green"
            && ((state.Incidents ?? []).Any(item => item.TestId is not null
                    && (item.ResolvedAtUtc is null || ResolvedOnReceipt(item, quarantine, run)))
                || quarantine.IncidentLog.Any(log => IsReceiptDecision(run.Id, log))))
        {
            ApplyTests(project, run, laterRuns: laterRuns);
            // Per-test rows commit actions. The receipt commits after disposition and closure cleanup.
            _quarantines.Log(project.Id, new(run.Id + ":applied", nameof(PostMergeIncidentService), "receipt.v1",
                Digest(JsonSerializer.Serialize(run)), "Applied", null, [], [], LiftCondition,
                "The terminal receipt was applied.", run.Id, run.TipSha, "", "", SystemPrincipal, _clock.GetUtcNow()));
            return;
        }
        RecordGuardianReceipt(project, run);
        ApplyLegacy(project, run);
        foreach (var closed in (_store.Read(project.Id).Incidents ?? []).Where(i => i.ResolvedAtUtc is not null))
            GuardianClosed(project, GuardianIncidentKey(closed.TestId ?? "legacy", closed.Fingerprint, closed.FirstRedAtUtc));
        var reason = run.Status == "red" ? "Legacy red receipt without per-test confirmation evidence." : null;
        _store.SetDevelopDisposition(project.Id, run.Status, reason);
        _quarantines.Log(project.Id, new(run.Id + ":legacy", nameof(RedDevelopRepairPolicy), "compatibility.v1",
            Digest(JsonSerializer.Serialize(run)), "Legacy", null, [run.Status == "red" ? "LineStop" : "Close"],
            [], LiftCondition, reason ?? "Green legacy receipt.", run.Id, run.TipSha, "unknown",
            run.Failure?.Fingerprint ?? FallbackFingerprint(run), SystemPrincipal, _clock.GetUtcNow()));
    }

    // Called with the per-project claim lock held, just like terminal receipt application.
    internal void ReconcileEnvelopeLineStop(ProjectRecord project)
    {
        lock (_gate)
        {
            var state = _store.ReadReceiptEvidence(project.Id);
            if (state.LineStop is null || state.ActiveRun is not null) return;
            var latestMissingEnvelope = state.Runs.LastOrDefault(run => run.Status == "red"
                && run.HasMissingEnvelopeEvidence());
            if (latestMissingEnvelope is null) return;

            // An incident that only reviews reported never stopped the line.
            var open = (state.Incidents ?? []).Where(incident => incident.ResolvedAtUtc is null
                && !OnlyReviewed(incident)).ToArray();
            var stops = open.Where(incident => incident.TestId is null || incident.LineStopReason is not null).ToArray();
            if (stops.Length == 0) return;
            var journal = _quarantines.Read(project.Id).IncidentLog;
            bool HasOnlyMissingEnvelopeEvidence(PostMergeIncident incident)
            {
                var evidence = state.Runs.Where(run => run.Status == "red"
                    && run.FinishedAtUtc >= incident.FirstRedAtUtc
                    && (run.Id == incident.LatestEvidenceRunId
                        || journal.Any(log => log.RunId == run.Id && log.IncidentFingerprint == incident.Fingerprint
                            && (incident.TestId is null || log.Test == incident.TestId))
                        || incident.TestId is null && (run.Failure?.Fingerprint ?? FallbackFingerprint(run)) == incident.Fingerprint
                        || incident.TestId is not null && run.TestVerdicts?.Any(test => test.Test == incident.TestId
                            && test.Attempts.Any(attempt => attempt.Result == PostMergeTestResults.Fail)) == true)).ToArray();
                return evidence.Any(run => run.FinishedAtUtc == incident.FirstRedAtUtc)
                    && (incident.LatestEvidenceRunId is null || evidence.Any(run => run.Id == incident.LatestEvidenceRunId))
                    && evidence.All(run => run.HasMissingEnvelopeEvidence());
            }

            var unsupported = open.Where(HasOnlyMissingEnvelopeEvidence).ToHashSet();
            if (!stops.All(unsupported.Contains)) return;
            var latest = state.Runs.Last(IsTriageReceipt);
            var inconclusiveRunId = latest.Status == "green" && !latest.HasMissingEnvelopeEvidence()
                ? null : latestMissingEnvelope.Id;
            _store.WithdrawEnvelopeLineStop(project.Id, state, latestMissingEnvelope, inconclusiveRunId, unsupported, _clock.GetUtcNow());
            foreach (var incident in unsupported)
                GuardianClosed(project, GuardianIncidentKey(incident.TestId ?? "legacy", incident.Fingerprint, incident.FirstRedAtUtc));
        }
    }

    private static bool IsTriageReceipt(PostMergeRunRecord run) => run.Status is "red" or "green" or "inconclusive";

    private static bool IsReceiptDecision(string runId, PostMergeIncidentLogEntry log)
        => log.RunId == runId && log.DecisionId == runId + ":" + log.Test + ":" + log.IncidentFingerprint;

    private PostMergeRunRecord? ClockEvidence(ProjectRecord project, PostMergeProjectState state, PostMergeIncident incident)
    {
        if (incident.LatestEvidenceRunId is { } runId)
            return state.Runs.LastOrDefault(run => run.Id == runId && !run.HasMissingEnvelopeEvidence());

        // Early typed incidents have no evidence pointer. Use their applied test journal.
        var observed = _quarantines.Read(project.Id).IncidentLog.Where(log => log.Test == incident.TestId
            && log.IncidentFingerprint == incident.Fingerprint && IsReceiptDecision(log.RunId, log))
            .Select(log => log.RunId).ToHashSet(StringComparer.Ordinal);
        return state.Runs.LastOrDefault(run => run.FinishedAtUtc >= incident.FirstRedAtUtc && observed.Contains(run.Id) && !run.HasMissingEnvelopeEvidence()
            && run.TestVerdicts?.Any(test => test.Test == incident.TestId && test.Attempts.Count > 0) == true);
    }

    private static bool ResolvedOnReceipt(PostMergeIncident incident, TestQuarantineProjectStore quarantine, PostMergeRunRecord run)
        => incident.ResolvedAtUtc is { } resolved && (incident.LineStopReason is not null && resolved >= run.FinishedAtUtc
            || quarantine.Entries.Any(entry => entry.Card == incident.RepairCardId && entry.Test == incident.TestId
                && entry.LiftedAtUtc == resolved && entry.LiftEvidence?.Contains(run.Id) == true));

    public AgentStudio.TeamMembers.GuardianOwnerItem? RequestGuardianOperation(ProjectRecord project,
        string runId, string testId, string operation)
    {
        lock (_gate)
        {
            var state = _store.Read(project.Id);
            var run = state.Runs.FirstOrDefault(r => r.Id == runId)
                ?? throw new InvalidOperationException("A persisted receipt is required.");
            var test = run.TestVerdicts?.FirstOrDefault(t => t.Test == testId)
                ?? throw new InvalidOperationException("The test is absent from the receipt.");
            // Diagnostics can change while triage retains the incident's identity.
            // Read that receipt's journal association, including older receipts.
            var fingerprint = _quarantines.Read(project.Id).IncidentLog
                .LastOrDefault(log => log.RunId == run.Id && log.Test == testId)?.IncidentFingerprint
                ?? state.Incidents?.LastOrDefault(item => item.TestId == testId
                    && item.LatestEvidenceRunId == run.Id)?.Fingerprint
                ?? Fingerprint(run, test);
            var incident = state.Incidents?.LastOrDefault(i => i.TestId == testId && i.Fingerprint == fingerprint);
            var facts = Facts(project, run, test, fingerprint, incident);
            return _guardian.Request(project.Id, GuardianIncidentKey(testId, fingerprint, incident?.FirstRedAtUtc ?? run.FinishedAtUtc ?? run.StartedAtUtc),
                new(operation, facts, incident is not null, facts.ActiveQuarantine?.Kind == RedTestQuarantineKind.Held,
                    Now: _clock.GetUtcNow()));
        }
    }

    private void RecordGuardianReceipt(ProjectRecord project, PostMergeRunRecord run)
    {
        var facts = new RedTestTriageFacts("receipt", "legacy", RedTestCategory.Routine)
        { FirstResult = RedTestResult.Unknown, IncidentFingerprint = run.Failure?.Fingerprint ?? run.Id };
        var system = new RedTestTriageDecision(RedTestClassification.Inconclusive, null, []);
        _guardian.Evaluate(project.Id, run, facts, system, _clock.GetUtcNow(), run.Id + ":receipt:" + run.Status);
    }

    private static string GuardianIncidentKey(string test, string fingerprint, DateTimeOffset firstRed)
        => test + ":" + fingerprint + ":" + firstRed.ToString("O");

    private void GuardianClosed(ProjectRecord project, string incident)
    {
        if (_guardian.Close(project.Id, incident))
            _guardianBus?.EmitLineGuardianAsync(project.Id, incident, "closed", "Red-test incident closed.")
                .GetAwaiter().GetResult();
    }

    public void CloseLifted(ProjectRecord project, ProjectTestQuarantine entry)
    {
        if (entry.LiftedAtUtc is not { } liftedAt) return;
        lock (_gate)
        {
            var incident = _store.Read(project.Id).Incidents?.LastOrDefault(item => MatchesLift(item, entry));
            GuardianClosed(project, GuardianIncidentKey(entry.Test, entry.IncidentFingerprint,
                incident?.FirstRedAtUtc ?? entry.StartedAtUtc));
            if (incident is null) return;
            _store.UpdateIncidents(project.Id, items => items.Select(item => MatchesLift(item, entry)
                ? item with { ResolvedAtUtc = liftedAt } : item).ToArray());
        }
    }

    private static bool MatchesLift(PostMergeIncident incident, ProjectTestQuarantine entry)
        => entry.LiftedAtUtc is { } liftedAt && incident.ResolvedAtUtc is null && incident.TestId == entry.Test
            && incident.Fingerprint == entry.IncidentFingerprint && incident.RepairCardId == entry.Card
            && (incident.FirstRedAtUtc <= liftedAt || incident.LatestEvidenceRunId is { } evidence && entry.EvidenceRunIds.Contains(evidence));

    private void ReconcileLifted(ProjectRecord project, PostMergeProjectState state)
    {
        var open = (state.Incidents ?? []).Where(incident => incident.TestId is not null && incident.ResolvedAtUtc is null).ToArray();
        if (open.Length == 0) return;
        foreach (var entry in _quarantines.Read(project.Id).Entries)
            if (open.Any(incident => MatchesLift(incident, entry))) CloseLifted(project, entry);
    }

    public IReadOnlyList<ProjectTestQuarantine> ActiveQuarantines(ProjectRecord project)
    {
        var repository = Repository(project);
        var active = _quarantines.Active(project.Id, repository, _clock.GetUtcNow());
        if (!active.Any(entry => entry.Kind == "held")) return active;
        var state = _store.Read(project.Id);
        return active.Select(entry => entry.Kind != "held" ? entry : entry with
        {
            TestFile = entry.TestFile ?? state.Runs.SelectMany(run => run.TestVerdicts ?? [])
                .LastOrDefault(test => test.Test == entry.Test)?.TestFile,
            SuiteAreas = entry.SuiteAreas.Count > 0 ? entry.SuiteAreas : [""],
        }).ToArray();
    }

    /// <summary>Collect graph facts on the mutation path; state reads never invoke Git.</summary>
    public ProjectTestQuarantine PrepareQuarantine(ProjectRecord project, ProjectTestQuarantine entry)
    {
        if (entry.Kind != "held") return entry;
        var repository = Repository(project);
        if (repository is null) return entry with { SuiteAreas = [""] };
        var state = _store.Read(project.Id);
        var map = GeneratedTestProjectMap.Generate(repository, VerifyCommandPlanner.Plan(repository, null));
        var command = state.Runs.SelectMany(run => run.Verdicts)
            .LastOrDefault(verdict => entry.SuiteId is not null && verdict.SuiteId == entry.SuiteId)?.Command
            ?? ProjectDefinitionReader.ReadWorkspace(repository).Definition?.TestSuites
                .FirstOrDefault(suite => suite.Id == entry.SuiteId)?.Command;
        var suites = map.SuiteCommands.Where(pair => pair.Key == entry.SuiteId || pair.Value == command)
            .Select(pair => pair.Key).Concat(map.ProjectFiles.Where(path =>
                command?.Replace('\\', '/').Contains(path, StringComparison.OrdinalIgnoreCase) == true)).ToArray();
        var areas = map.Rows.Where(row => row.TestProjects.Intersect(suites, StringComparer.Ordinal).Any())
            .Select(row => row.Folder.TrimEnd('/')).ToArray();
        return entry with { SuiteAreas = areas.Length > 0 ? areas : [""] };
    }

    public IReadOnlyList<TestQuarantineHoldFact> ActiveHolds(ProjectRecord project)
    {
        var holds = MonolithTransitionAdapter.ActiveQuarantineHolds(ActiveQuarantines(project), _clock.GetUtcNow());
        if (holds.Count == 0) return holds;
        var state = _store.Read(project.Id);
        return holds.Select(hold => hold with { AwaitedCheck = DescribeAwaitedCheck(state, hold.QuarantineId) }).ToArray();
    }

    private string? Repository(ProjectRecord project)
        => AgentStudio.Docs.ProjectRepoResolver.Resolve(project,
            _scanner.GetWatchPaths().FirstOrDefault(entry => string.Equals(entry.Path, project.StorageLocation,
                StringComparison.OrdinalIgnoreCase)));

    private static bool IsNewObservation(PostMergeProjectState state, TestQuarantineProjectStore quarantine,
        PostMergeRunRecord run, string test)
    {
        var observedAt = run.FinishedAtUtc ?? run.StartedAtUtc;
        return !(state.Incidents ?? []).Any(incident => incident.TestId == test && incident.ResolvedAtUtc is { } resolved
                && (resolved >= observedAt || incident.LatestEvidenceRunId == run.Id))
            && !quarantine.Entries.Any(entry => entry.Test == test && entry.LiftedAtUtc is { } lifted
                && (lifted >= observedAt || entry.EvidenceRunIds.Contains(run.Id)));
    }

    private void ApplyTests(ProjectRecord project, PostMergeRunRecord run, string? clockTest = null,
        IReadOnlySet<string>? laterRuns = null)
    {
        var clockOnly = clockTest is not null;
        // Clock checks and older receipts only refresh the current line stop.
        var overdue = clockOnly || laterRuns is not null;
        var state = _store.Read(project.Id);
        var observations = laterRuns is null ? state.Runs : state.Runs.Where(candidate => !laterRuns.Contains(candidate.Id)).ToArray();
        if (run.Status == "green" && !clockOnly) CloseOnGreen(project, state, run);
        var tests = (run.TestVerdicts ?? []).Where(test => !clockOnly || test.Test == clockTest).ToList();
        // Green receipts carry only previously failed tests. Include unresolved entries
        // so selected-suite passes can prove a lift without inventing coverage.
        if (!clockOnly && laterRuns is null)
        {
            foreach (var incident in (state.Incidents ?? []).Where(item => item.TestId is not null && item.ResolvedAtUtc is null))
                if (tests.All(test => test.Test != incident.TestId))
                    tests.Add(new(incident.TestId!, incident.SuiteId ?? "", incident.SuiteCategory ?? "routine", [], "inconclusive"));
            if (tests.Count == 0) RecordGuardianReceipt(project, run);
        }
        var quarantine = _quarantines.Read(project.Id);
        var priorInconclusive = !clockOnly && quarantine.IncidentLog.Any(log => IsReceiptDecision(run.Id, log)
            && log.Actions.Contains(nameof(RedTestAction.MarkInconclusive)));
        var decisions = new List<RedTestTriageDecision>();
        foreach (var test in tests.DistinctBy(test => test.Test))
        {
            var incident = (state.Incidents ?? []).LastOrDefault(item => item.TestId == test.Test
                && item.ResolvedAtUtc is null);
            if (clockOnly && (incident is null || incident.LatestEvidenceRunId is { } appliedRunId && appliedRunId != run.Id)) continue;
            if (!clockOnly && quarantine.IncidentLog.Any(log => log.Test == test.Test && IsReceiptDecision(run.Id, log))) continue;
            if (laterRuns is not null && (incident?.LatestEvidenceRunId is { } newer && laterRuns.Contains(newer)
                || incident?.FirstRedAtUtc > (run.FinishedAtUtc ?? run.StartedAtUtc))) continue;
            if ((incident is null || laterRuns is not null) && !IsNewObservation(state, quarantine, run, test.Test)
                || incident is null && test.Attempts.Count == 0) continue;
            var failure = run.FailureFor(test.SuiteId);
            // Preserve incident identity when diagnostics change between receipts.
            var fingerprint = incident?.Fingerprint ?? Fingerprint(run, test);
            if (incident is not null) ReadyQueuedRepair(project, incident.RepairCardId);
            var key = run.Id + ":" + test.Test + ":" + fingerprint
                + (clockOnly ? ":ladder:" + (int)(_clock.GetUtcNow() - (incident?.FirstRedAtUtc ?? _clock.GetUtcNow())).TotalHours : "");
            if (clockOnly && quarantine.IncidentLog.Any(log => log.DecisionId == key)) continue;
            var facts = Facts(project, run, test, fingerprint, incident, observations);
            var decision = MonolithTransitionAdapter.RedTestTriage(facts);
            var comparison = _guardian.Evaluate(project.Id, run, facts, decision, _clock.GetUtcNow(), key,
                observations.LastOrDefault(previous => previous.Id != run.Id && previous.Status == "green")?.Envelope,
                GuardianIncidentKey(test.Test, fingerprint, incident?.FirstRedAtUtc ?? run.FinishedAtUtc ?? run.StartedAtUtc));
            if (!comparison.Shadow) decision = comparison.Guardian;
            var principal = comparison.Shadow ? SystemPrincipal : AgentStudio.TeamMembers.LineGuardianStore.Principal(project.Id);
            decisions.Add(decision);
            var actions = decision.Decisions;
            var needsCard = actions.Any(action => action.Action is RedTestAction.FixForward or RedTestAction.ProposeRevert
                or RedTestAction.StartHeld or RedTestAction.StartReportOnly or RedTestAction.LineStop or RedTestAction.AskOwner);
            if (needsCard && incident is null)
            {
                var card = RepairCard(project, run, test, fingerprint, facts.SinceLastLift is not null,
                    actions.Any(action => action.Action == RedTestAction.ProposeRevert), principal);
                incident = new(fingerprint, card, actions.Any(action => action.Action == RedTestAction.ProposeRevert)
                    ? "Revert" : "FixForward", run.FinishedAtUtc ?? _clock.GetUtcNow(), null,
                    decision.AttributedMerge, [test.Test], test.CoveringFolders ?? [],
                    OriginalTaskId: decision.AttributedMerge is not null && decision.AttributedMerge == failure?.AttributedMerge
                        ? failure.AttributedTaskId : null)
                { TestId = test.Test, SuiteId = test.SuiteId, SuiteCategory = test.SuiteCategory, ModelRung = nameof(RedTestModelRung.Medium), LatestEvidenceRunId = run.Id };
                _store.UpdateIncidents(project.Id, items => [.. items, incident]);
            }
            if (!clockOnly && incident is not null && incident.LatestEvidenceRunId != run.Id && test.Attempts.Count > 0)
            {
                if (!_mutations.AppendContinuationNote(incident.RepairCardId,
                        Prompt(project, run, LastGreen(state, run, test), failure,
                            incident.Action == "Revert" ? RedDevelopRepairAction.Revert : RedDevelopRepairAction.FixForward,
                            fingerprint), project.StorageLocation))
                    throw new InvalidOperationException("The red-test repair could not receive updated evidence.");
                // AGT-5584: a later run can confirm another merge as the cause.
                var confirmed = decision.Classification == RedTestClassification.Regression
                    && decision.AttributedMerge is { } cause && cause != incident.AttributedMerge ? cause : null;
                var confirmedCard = confirmed == failure?.AttributedMerge ? failure?.AttributedTaskId : null;
                _store.UpdateIncidents(project.Id, items => items.Select(item => item.TestId == incident.TestId
                    && item.Fingerprint == fingerprint && item.ResolvedAtUtc is null
                        ? item with
                        {
                            LatestEvidenceRunId = run.Id,
                            AttributedMerge = confirmed ?? item.AttributedMerge,
                            OriginalTaskId = confirmed is null ? item.OriginalTaskId : confirmedCard,
                        } : item).ToArray());
            }
            foreach (var action in actions)
                ApplyAction(project, run, test, fingerprint, incident, facts, action, principal, observations);
            if (incident is not null && facts.RepairCardLane is not null
                && actions.FirstOrDefault(action => action.ModelRung is not null)?.ModelRung is { } modelRung
                && incident.ModelRung != modelRung.ToString())
                SetRepairRung(project, incident.RepairCardId, modelRung);
            var reason = string.Join(" ", actions.Select(action => action.Reason));
            _quarantines.Log(project.Id, new(key, nameof(RedTestTriagePolicy), "rt-4.v1",
                Digest(JsonSerializer.Serialize(new { run.Id, run.TipSha, Facts = facts })),
                decision.Classification.ToString(), null, actions.Select(action => action.Action.ToString()).ToArray(),
                [], LiftCondition, reason.Length <= 280 ? reason : reason[..280], run.Id, run.TipSha, test.Test,
                fingerprint, principal, _clock.GetUtcNow()));
            state = _store.Read(project.Id);
        }
        // A failed prepare/build has no per-test ledger. Keep the compatibility
        // repair path until producers supply an explicit twice-confirmed receipt.
        var current = _store.Read(project.Id);
        foreach (var closed in (current.Incidents ?? []).Where(item => item.TestId is not null && item.ResolvedAtUtc is not null
            && (tests.Any(test => test.Test == item.TestId) || ResolvedOnReceipt(item, quarantine, run))))
        {
            CloseUnusedRepair(project, closed.RepairCardId);
            GuardianClosed(project, GuardianIncidentKey(closed.TestId!, closed.Fingerprint, closed.FirstRedAtUtc));
        }
        var openStops = (current.Incidents ?? []).Where(item => item.ResolvedAtUtc is null && item.LineStopReason is not null).ToArray();
        var lineStop = openStops.FirstOrDefault()?.LineStopReason;
        var stoppedTests = openStops.Select(item => item.TestId).Where(test => test is not null).Distinct().ToArray();
        if (stoppedTests.Length > 0) lineStop += " " + string.Join(", ", stoppedTests);
        // A retry must project the durable incident even when its decision log
        // was written before an interrupted disposition write.
        if (overdue && (lineStop == current.LineStop || lineStop is null
            && !(current.Incidents ?? []).Any(item => item.TestId is not null && item.LineStopReason is { } prior
                && current.LineStop?.StartsWith(prior, StringComparison.Ordinal) == true))) return;
        var inconclusive = decisions.Any(decision => decision.Decisions.Any(action => action.Action == RedTestAction.MarkInconclusive));
        inconclusive |= priorInconclusive;
        _store.SetDevelopDisposition(project.Id, MonolithTransitionAdapter.QuarantineDevelopState(lineStop), lineStop,
            overdue ? current.InconclusiveRunId : inconclusive ? run.Id : null);
    }

    private RedTestTriageFacts Facts(ProjectRecord project, PostMergeRunRecord run, PostMergeTestVerdict test,
        string fingerprint, PostMergeIncident? incident, IReadOnlyList<PostMergeRunRecord>? observations = null)
    {
        var now = _clock.GetUtcNow();
        var state = _store.Read(project.Id);
        var failure = run.FailureFor(test.SuiteId);
        observations ??= state.Runs;
        var entries = _quarantines.Read(project.Id).Entries;
        var entry = entries.LastOrDefault(item => item.Test == test.Test && item.IncidentFingerprint == fingerprint
            && item.LiftedAtUtc is null);
        var lastLift = entries.Where(item => item.Test == test.Test && item.LiftedAtUtc <= now)
            .MaxBy(item => item.LiftedAtUtc)?.LiftedAtUtc;
        var controls = test.Attempts.Where(attempt => attempt.Phase == PostMergeRunPhases.Control)
            .Select(attempt => Result(attempt.Result)).Take(2).ToArray();
        var points = (failure?.Attribution?.Points ?? []).Where(point => point.ParentResults?.Count == 2)
            .Select(point => new RedTestBisectPoint(point.Sha, Pair(point.Results), Pair(point.ParentResults!))).ToArray();
        var lane = incident is null ? null : _scanner.FindJob(incident.RepairCardId, project.StorageLocation)?.State;
        return new(test.Test, test.SuiteId, test.SuiteCategory == "base" ? RedTestCategory.Base : RedTestCategory.Routine)
        {
            IncidentFingerprint = fingerprint,
            FirstResult = test.Attempts.Count == 0 && run.Status == "green" ? RedTestResult.Pass
                : Result(test.Attempts.FirstOrDefault(attempt => attempt.Phase == PostMergeRunPhases.Initial
                    && attempt.Sha == run.TipSha)?.Result),
            SameShaRepeat = Result(test.Attempts.LastOrDefault(attempt => attempt.Phase == PostMergeRunPhases.Repeat
                && attempt.Sha == run.TipSha)?.Result),
            // RT-6 supplies measured canary/reference facts. Older receipts remain
            // compatible unless an explicit negative fact contradicts their envelope.
            // AGT-4760: a failed canary anywhere in the receipt is environment evidence for every test.
            EnvelopeCanary = PostMergeEnvironmentFault.CanaryFailed(run) ? RedTestResult.Fail : RedTestResult.Pass,
            // AGT-4760: older red receipts recorded the missing envelope without the measured fact.
            FingerprintMatchesReference = run.FingerprintMatchesReference is null && run.Status != "green"
                && PostMergeEnvironmentFault.EnvelopeUnavailable(run) ? false
                : EnvelopeMatches(run, observations.FirstOrDefault(previous =>
                previous.Id == entry?.EvidenceRunIds.FirstOrDefault())
                ?? observations.LastOrDefault(previous => previous.Id != run.Id && previous.Status == "green")),
            ReferenceEnvelopeRepeat = Result(test.Attempts.LastOrDefault(attempt => attempt.Phase == PostMergeRunPhases.Reference)?.Result),
            LastGreenControlResults = controls,
            BisectPoints = points,
            ProjectQuarantines = ActiveQuarantines(project).Select(item => new RedTestQuarantine(item.Test,
                item.IncidentFingerprint, item.Kind == "held" ? RedTestQuarantineKind.Held : RedTestQuarantineKind.ReportOnly)).ToArray(),
            ActiveQuarantine = entry is null ? null : new(entry.Kind == "held" ? RedTestQuarantineKind.Held
                : RedTestQuarantineKind.ReportOnly, now - entry.StartedAtUtc, entry.Renewals),
            DistinctFlakyRuns14Days = (state.FlakyHistory ?? []).Where(item => item.Test == test.Test
                && item.AtUtc >= now.AddDays(-14) && item.AtUtc <= now).Select(item => item.RunId)
                .Concat(_quarantines.Read(project.Id).IncidentLog.Where(log => log.Test == test.Test
                    && log.Class == nameof(RedTestClassification.Flaky) && log.AtUtc >= now.AddDays(-14)
                    && log.AtUtc <= now).Select(log => log.RunId)).Append(run.Id).Distinct().Count(),
            EnvironmentOccurrences = _quarantines.Read(project.Id).IncidentLog.Where(log => log.Test == test.Test
                && log.Class == nameof(RedTestClassification.Environment)).Select(log => log.RunId)
                .Append(run.Id).Distinct().Count(),
            SinceLastLift = lastLift is null ? null : now - lastLift,
            RepairCardLane = lane,
            IncidentAge = incident is null ? TimeSpan.Zero : now - incident.FirstRedAtUtc,
            LineStopAge = incident?.LineStopReason is null ? TimeSpan.Zero : now - incident.FirstRedAtUtc,
            LineStopActive = incident?.LineStopReason is not null,
            IncidentOpen = incident is not null,
            RevertAppliesCleanly = failure?.RevertAppliesCleanly == true,
            LaterMergeCoupled = failure?.LaterMergeDependsOnSuspect == true,
            AreaHasNewFailure = observations.Where(candidate => candidate.FinishedAtUtc > incident?.FirstRedAtUtc)
                .Any(candidate => (candidate.TestVerdicts ?? []).Any(other =>
                    (other.Test == test.Test || (other.CoveringFolders ?? []).Intersect(test.CoveringFolders ?? [],
                        StringComparer.OrdinalIgnoreCase).Any())
                    && Result(other.Attempts.LastOrDefault(attempt => attempt.Sha == candidate.TipSha
                        && attempt.Phase is PostMergeRunPhases.Initial or PostMergeRunPhases.Repeat)?.Result) == RedTestResult.Fail)),
            LiftRuns = entry is not null ? CoveringRuns(project, entry, run, observations).Select(item => item.Fact).ToArray()
                : incident is null ? [] : CoveringRuns(project, new("line-stop", test.Test, incident.RepairCardId,
                    DateOnly.MaxValue, null, null, "held", SystemPrincipal, incident.FirstRedAtUtc, DateTimeOffset.MaxValue,
                    fingerprint, [], []), run, observations).Select(item => item.Fact).ToArray(),
        };
    }

    private void ApplyAction(ProjectRecord project, PostMergeRunRecord run, PostMergeTestVerdict test,
        string fingerprint, PostMergeIncident? incident, RedTestTriageFacts facts, RedTestDecision action, string principal,
        IReadOnlyList<PostMergeRunRecord> observations)
    {
        var now = _clock.GetUtcNow();
        var entry = _quarantines.Read(project.Id).Entries.LastOrDefault(item => item.Test == test.Test
            && item.IncidentFingerprint == fingerprint && item.LiftedAtUtc is null);
        switch (action.Action)
        {
            case RedTestAction.StartHeld:
            case RedTestAction.StartReportOnly:
                var expires = now + action.Duration!.Value;
                _quarantines.Start(project.Id, PrepareQuarantine(project, new(Guid.NewGuid().ToString("N"), test.Test, incident!.RepairCardId,
                    DateOnly.FromDateTime(expires.UtcDateTime), null, action.Reason,
                    action.Action == RedTestAction.StartHeld ? "held" : "report-only", principal, now, expires,
                    fingerprint, [run.Id], test.CoveringFolders ?? [])
                    {
                        SuiteId = test.SuiteId, TestFile = test.TestFile,
                        ConfirmedSuspectPaths = incident.AttributedMerge is not null
                            ? run.FailureFor(test.SuiteId)?.FailingPaths ?? [] : [],
                        AttributedRevertCardId = incident.Action == "Revert" ? incident.RepairCardId : null,
                    }), ActiveQuarantines(project));
                break;
            case RedTestAction.Renew when entry is not null:
                _quarantines.Renew(project.Id, entry.Id, principal, false, facts.RepairCardLane, now);
                break;
            case RedTestAction.Lift when entry is not null:
                var covering = CoveringRuns(project, entry, run, observations).TakeLast(2).ToArray();
                var lifted = _quarantines.Lift(project.Id, entry.Id, principal, false,
                    covering.Select(item => item.Fact).ToArray(), covering.Select(item => item.RunId).ToArray(), now);
                CloseLifted(project, lifted);
                break;
            case RedTestAction.WithdrawAttribution when incident is not null:
                _store.UpdateIncidents(project.Id, items => items.Select(item => item.Fingerprint == fingerprint
                    && item.TestId == test.Test && item.ResolvedAtUtc is null
                        ? item with { AttributedMerge = null, OriginalTaskId = null, FailingPaths = test.CoveringFolders ?? [] } : item).ToArray());
                break;
            case RedTestAction.ResolveLineStop when incident is not null:
            case RedTestAction.ResolveIncident when incident is not null:
                _store.UpdateIncidents(project.Id, items => items.Select(item => item.Fingerprint == fingerprint
                    && item.TestId == test.Test && item.ResolvedAtUtc is null ? item with { ResolvedAtUtc = now } : item).ToArray());
                break;
            case RedTestAction.LineStop when incident is not null:
                _store.UpdateIncidents(project.Id, items => items.Select(item => item.Fingerprint == fingerprint
                    && item.TestId == test.Test && item.ResolvedAtUtc is null ? item with { LineStopReason = action.Reason } : item).ToArray());
                break;
            case RedTestAction.AskOwner when incident is not null && action.Question is { } question:
                var asked = new PostMergeOwnerQuestion(question.Options.Select(option => option.ToString()).ToArray(),
                    question.Recommended.ToString(), question.RecommendationReason, run.Id, run.TipSha)
                    { Reason = question.Reason.ToString(), AskedAtUtc = now };
                _store.UpdateIncidents(project.Id, items => items.Select(item => item.Fingerprint == fingerprint
                    && item.TestId == test.Test && item.ResolvedAtUtc is null
                    && item.OwnerQuestions.All(existing => existing.Reason != asked.Reason)
                        ? item with { OwnerQuestions = [.. item.OwnerQuestions, asked] } : item).ToArray());
                break;
        }
    }

    internal sealed record RecoveryRed(PostMergeRunRecord Run, string Test, string? Repair, string? Baseline);

    internal RecoveryRed? FindRecoveryRed(ProjectRecord project, string? id, string? testedSha, string? name)
    {
        var state = _store.Read(project.Id);
        var run = state.Runs.LastOrDefault(item => item.Status is "red" or "green");
        if (run is null || run.Id != id || !string.Equals(run.TipSha, testedSha, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(name)) return null;

        var test = run.TestVerdicts?.FirstOrDefault(item => item.Test == name);
        if (test?.Quarantined == true) return null;
        // Only a test that failed on this tip of the current run is named
        // evidence; a verdict whose attempts all passed is not.
        var named = test?.Attempts.Any(item => item.Result == PostMergeTestResults.Fail
                && (item.Sha is null || string.Equals(item.Sha, run.TipSha, StringComparison.OrdinalIgnoreCase))) == true
            || run.Failure?.FailingTests.Contains(name) == true;
        var repair = (state.Incidents ?? []).LastOrDefault(item => item.ResolvedAtUtc is null
            && (item.TestId == name || item.TestId is null && item.FailingTests.Contains(name))
            && _scanner.FindJob(item.RepairCardId, project.StorageLocation) is { } card
            && MonolithTransitionAdapter.RecurringRepairCard(card.State) != RecurringRepairCardAction.CreateNew);
        var repeat = test?.Attempts.Any(item => item.Sha == run.TipSha && item.Phase == PostMergeRunPhases.Repeat
            && item.Result == PostMergeTestResults.Fail) == true;
        var regression = _guardian.Read(project.Id).Decisions.Any(item => item.Log.RunId == run.Id
            && item.Log.Test == name && item.Applied.Classification == RedTestClassification.Regression);
        if (!MonolithTransitionAdapter.ConfirmedRedHandoff(state.DevelopState == "red" && run.Status == "red"
                && run.FinishedAtUtc is not null && run.Failure?.AllFailuresQuarantined != true,
                run.Id == id, named, repeat, regression, repair is not null))
            return null;
        return new(run, name, repair?.RepairCardId, state.LastGreenSha);
    }

    internal AgentStudio.TeamMembers.GuardianRecoveryHandoff? HandoffRecovery(ProjectRecord project, string key,
        RecoveryRed red, string? dependency, string evidence)
    {
        lock (_gate)
        {
            if (_guardian.Read(project.Id).RecoveryHandoffs.FirstOrDefault(item => item.Key == key) is { } prior)
                return prior;
            var current = FindRecoveryRed(project, red.Run.Id, red.Run.TipSha, red.Test);
            if (current is null) return null;
            var draftId = RecoveryDraftId(project, current.Run.TipSha, current.Test);
            if (_guardian.IsWithdrawnDraft(project.Id, draftId) && current.Repair is null) return null;
            var principal = AgentStudio.TeamMembers.LineGuardianStore.Principal(project.Id);
            var repair = current.Repair ?? _scanner.FindJob(draftId, project.StorageLocation)?.Id
                ?? CreateTestRepair(project, draftId, TestRepairTitle(current.Test), principal, MonolithTransitionAdapter.RedRepairDraftLane,
                    new CardBrief(
                        Summary: $"The line guardian found test {current.Test} red on develop at {current.Run.TipSha} and drafted this repair. "
                            + "Reproduce the failure with the recorded command and baseline, then repair it. "
                            + "Changes stay scoped to the named failure.",
                        Goal: $"Bring test {current.Test} back to green on develop.",
                        Why: evidence,
                        Do: $"Reproduce and repair {current.Test} using the recorded command and baseline. Keep changes scoped to the named failure.",
                        NotInThisCard: "Other failing tests; each keeps its own repair card.",
                        Acceptance: $"- Test {current.Test} passes on develop with the recorded command.\n"
                            + "- The change is delivered through the normal review and integration pipeline."));
            return _guardian.RecordRecovery(project.Id, new(key, repair, current.Run.Id, dependency,
                "linked", _clock.GetUtcNow(), Draft: repair == draftId));
        }
    }

    internal AgentStudio.TeamMembers.GuardianRecoveryHandoff? ReconcileRecovery(ProjectRecord project, string key,
        AgentStudio.Operator.FailureRecoveryEvidence evidence)
    {
        lock (_gate)
        {
            if (_guardian.Read(project.Id).RecoveryHandoffs.FirstOrDefault(item => item.Key == key) is { } prior)
                return prior;
            if (evidence is not { TestedSha: { } tip, Test: { } test, ResultRef: { } run }) return null;
            var draftId = RecoveryDraftId(project, tip, test);
            var card = _scanner.FindJob(draftId, project.StorageLocation);
            if (card?.CreationSource != HumanReviewEscalationCategories.PostMergeRepairCreationSource) return null;
            return _guardian.RecordRecovery(project.Id, new(key, draftId, run, evidence.Dependency,
                "linked", _clock.GetUtcNow(), Draft: true));
        }
    }

    private static string RecoveryDraftId(ProjectRecord project, string tip, string test) =>
        "post-merge-draft-" + Digest(JsonSerializer.Serialize(new { project.Id, Tip = tip, Test = test }))[..24];

    internal AgentStudio.TeamMembers.GuardianRecoveryHandoff? WithdrawRecovery(ProjectRecord project, string key)
    {
        lock (_gate)
        {
            var handoff = _guardian.Read(project.Id).RecoveryHandoffs.FirstOrDefault(item => item.Key == key);
            if (handoff is null) return null;
            var card = _scanner.FindJob(handoff.Repair, project.StorageLocation);
            var run = card is null ? null : _attempts?.GetTaskProjection(TaskIdentity.AuthorityKey(card)).CurrentRunAttempt;
            // An existing incident keeps its repair. A draft can be withdrawn
            // while it is still in Preparation and has never been picked up.
            return _guardian.WithdrawRecovery(project.Id, key,
                started: !handoff.Draft || card?.State != TaskStates.Preparation || run is not null, _clock.GetUtcNow());
        }
    }

    private string RepairCard(ProjectRecord project, PostMergeRunRecord run, PostMergeTestVerdict test,
        string fingerprint, bool relapse, bool proposeRevert, string principal)
    {
        // A relapse needs its own card. Recover that exact card if creation
        // succeeded before the new incident could record its card ID.
        var repairId = relapse ? "post-merge-repair-" + Digest(JsonSerializer.Serialize(new { project.Id, Run = run.Id, test.Test }))[..24] : "";
        if (relapse && _scanner.FindJob(repairId, project.StorageLocation) is { } created
            && created.CreationSource == HumanReviewEscalationCategories.PostMergeRepairCreationSource)
        {
            ReadyQueuedRepair(project, created.Id);
            return created.Id;
        }
        var failure = run.FailureFor(test.SuiteId);
        // Quarantines and incident clocks remain per test; overlapping red sets share the coding repair.
        // Separately attributed suites of one run get separate repairs.
        var related = relapse ? null : (_store.Read(project.Id).Incidents ?? [])
            .Where(item => item.ResolvedAtUtc is null && (item.LatestEvidenceRunId == run.Id && run.FailureFor(item.SuiteId) == failure
                || MonolithTransitionAdapter.SameRedRepair(item.FailingTests,
                    failure?.FailingTests ?? [test.Test])))
            .Select(item => _scanner.FindJob(item.RepairCardId, project.StorageLocation))
            .FirstOrDefault(card => card is not null
                && MonolithTransitionAdapter.RecurringRepairCard(card.State) != RecurringRepairCardAction.CreateNew);
        if (related is not null)
        {
            ReadyQueuedRepair(project, related.Id);
            return related.Id;
        }
        var title = TestRepairTitle(test.Test);
        var prior = relapse ? null : _scanner.ScanAllJobsWithArchive().FirstOrDefault(card => card.ProjectName == project.DisplayName
            && card.Title == title && card.CreationSource == HumanReviewEscalationCategories.PostMergeRepairCreationSource
            && !_guardian.IsWithdrawnDraft(project.Id, card.Id)
            && MonolithTransitionAdapter.RecurringRepairCard(card.State) != RecurringRepairCardAction.CreateNew);
        if (prior is not null)
        {
            ReadyQueuedRepair(project, prior.Id);
            return prior.Id;
        }
        var cardId = CreateTestRepair(project, repairId, title, principal, MonolithTransitionAdapter.RedRepairCreationLane,
            Brief(project, run, LastGreen(_store.Read(project.Id), run, test), failure,
                proposeRevert ? RedDevelopRepairAction.Revert : RedDevelopRepairAction.FixForward, fingerprint, test.Test));
        _states.SetOrderInLane(cardId, project.StorageLocation, 0);
        return cardId;
    }

    private static string TestRepairTitle(string test) => "Repair red test: " + test;

    private string CreateTestRepair(ProjectRecord project, string id, string title, string principal,
        string lane, CardBrief brief)
    {
        var route = RepairRoute(project, RedTestModelRung.Medium);
        return _mutations.CreatePostMergeTestRepair(project.Id, brief.Apply(new AgentStudio.Shared.CreateTaskRequest
        {
            Id = id, Title = title, TargetState = lane, TaskType = TaskTypes.Bug,
            Order = 0, CreatedBy = principal,
            CliType = route.Cli, Agent = route.Cli, Model = route.Model, ThinkingLevel = route.Thinking,
            ModelExplicit = true, ThinkingLevelExplicit = true,
        })) ?? throw new InvalidOperationException("The red-test repair card could not be created.");
    }

    private ModelRoutingTier RepairTier(RedTestModelRung rung)
    {
        var rank = rung == RedTestModelRung.Medium ? 3 : 4;
        if (_routingMode?.EconomyMode == true) rank = Math.Max(2, rank - _routing.Policy.EconomyMode.DowngradeSteps);
        return _routing.Policy.Tiers.Where(tier => tier.Rank <= rank).MaxBy(tier => tier.Rank)!;
    }

    private (string Cli, string Model, string? Thinking) RepairRoute(ProjectRecord project,
        RedTestModelRung rung, string? existingCli = null)
    {
        var tier = RepairTier(rung);
        var cli = existingCli ?? project.CliDefault ?? CliTypes.Codex;
        if (rung == RedTestModelRung.Medium)
            return (cli, project.ModelDefault ?? ModelMetadataRegistry.DefaultForCli(cli) ?? tier.Model, "medium");
        if (cli == CliTypes.Claude && tier.VendorOverrides.TryGetValue("anthropic", out var vendor))
            return (cli, vendor.Model, vendor.ThinkingLevel);
        return (CliTypes.Codex, tier.Model, tier.ThinkingLevel);
    }

    private void SetRepairRung(ProjectRecord project, string cardId, RedTestModelRung rung)
    {
        var card = _scanner.FindJob(cardId, project.StorageLocation);
        if (card?.State is not (TaskStates.Preparation or TaskStates.Ready)) return;
        rung = MonolithTransitionAdapter.SharedRedRepairRung(rung,
            (_store.Read(project.Id).Incidents ?? []).Where(item => item.RepairCardId == cardId && item.ResolvedAtUtc is null)
                .Select(item => Enum.TryParse<RedTestModelRung>(item.ModelRung, out var active) ? active : RedTestModelRung.Medium));
        var route = RepairRoute(project, rung, card.CliType);
        _store.UpdateIncidents(project.Id, items => items.Select(item => item.RepairCardId == cardId
            && item.ResolvedAtUtc is null ? item with { ModelRung = rung.ToString() } : item).ToArray());
        if (card.Model != route.Model) _mutations.SetJobModel(cardId, route.Model, project.StorageLocation);
        if (card.ThinkingLevel != route.Thinking) _mutations.SetJobThinkingLevel(cardId, route.Thinking, project.StorageLocation);
        _states.SetOrderInLane(cardId, project.StorageLocation, 0);
    }

    public IReadOnlyList<(string RunId, RedTestLiftRun Fact)> CoveringRuns(ProjectRecord project,
        ProjectTestQuarantine entry, PostMergeRunRecord? current = null)
        => CoveringRuns(project, entry, current, null);

    private IReadOnlyList<(string RunId, RedTestLiftRun Fact)> CoveringRuns(ProjectRecord project,
        ProjectTestQuarantine entry, PostMergeRunRecord? current, IReadOnlyList<PostMergeRunRecord>? observations)
    {
        var state = _store.Read(project.Id);
        observations ??= state.Runs;
        // One repair card can serve tests of several suites; the incident of this test names its suite.
        var repaired = (state.Incidents ?? []).Where(item => item.RepairCardId == entry.Card).ToArray();
        var suite = entry.SuiteId ?? (repaired.LastOrDefault(item => item.TestId == entry.Test)
            ?? repaired.LastOrDefault())?.SuiteId;
        var baseSuite = suite is not null && ((state.Incidents ?? []).Any(item => item.SuiteId == suite
                && item.SuiteCategory == ProjectTestSuiteCategories.Base)
            || observations.Any(run => run.TestVerdicts?.Any(test => test.SuiteId == suite
                && test.SuiteCategory == ProjectTestSuiteCategories.Base) == true));
        var runs = observations.Concat(current is null ? [] : [current]).DistinctBy(run => run.Id)
            .Where(run => run.FinishedAtUtc >= entry.StartedAtUtc && run.Status is "green" or "red" or "inconclusive")
            .OrderByDescending(run => run.FinishedAtUtc);
        var result = new List<(string, RedTestLiftRun)>();
        foreach (var run in runs)
        {
            if (MeasuredResult(run, entry.Test, suite, baseSuite) is not { } outcome) continue;
            result.Add((run.Id, new(outcome, !run.HasMissingEnvelopeEvidence() && EnvelopeMatches(run,
                observations.FirstOrDefault(previous => previous.Id == entry.EvidenceRunIds.FirstOrDefault())),
                ContainsRepair(project, entry.Card, run.TipSha))));
            if (result.Count == 2) break;
        }
        result.Reverse();
        return result;
    }

    /// <summary>
    /// The run's result for one test, or null when the run did not cover it. Base suites run without being
    /// selected, so an executed verdict covers a <paramref name="baseSuite"/>; any other suite must be selected.
    /// </summary>
    private static RedTestResult? MeasuredResult(PostMergeRunRecord run, string testId, string? suite, bool baseSuite = false)
    {
        var test = run.TestVerdicts?.FirstOrDefault(test => test.Test == testId);
        var selected = run.SuiteSelection;
        var command = suite is not null && selected?.SuiteCommands.TryGetValue(suite, out var suiteCommand) == true
            ? suiteCommand : null;
        var suiteVerdicts = run.Verdicts.Where(verdict => suite is not null && verdict.SuiteId == suite
            || verdict.SuiteId is null && command is not null && (verdict.Command == command
                || verdict.Command.StartsWith(command + " ", StringComparison.Ordinal))).ToArray();
        var covered = test is not null || suite is not null && suiteVerdicts.Length > 0
            && (baseSuite || selected?.SelectedSuites.Contains(suite, StringComparer.Ordinal) == true);
        if (!covered) return null;
        return test is not null ? Result(test.Attempts.LastOrDefault(attempt => attempt.Sha == run.TipSha
                && attempt.Phase is PostMergeRunPhases.Initial or PostMergeRunPhases.Repeat)?.Result)
            : suiteVerdicts.All(verdict => verdict.ExitCode == 0) ? RedTestResult.Pass : RedTestResult.Unknown;
    }

    private bool ContainsRepair(ProjectRecord project, string cardId, string tip)
    {
        if (_containsRepair is not null) return _containsRepair(project, cardId, tip);
        var card = _scanner.FindJob(cardId, project.StorageLocation);
        if (card is null) return false;
        var integration = IntegrationVerificationStore.Read(card.FolderPath);
        var sha = integration is null ? PassedRepairDelivery(card) : integration.Sha;
        if (sha is null) return false;
        if (_history is not null) return Contains(project, tip, sha);
        return Repository(project) is { } root && _git?.IsAncestor(root, sha, tip) == true;
    }

    // A repair already on develop can reach Human Review without an integration commit.
    private string? PassedRepairDelivery(TaskInfo card)
    {
        if (_attempts is null || card.State is not (TaskStates.HumanReview or TaskStates.Completed or TaskStates.Archive))
            return null;
        var attempts = _attempts.GetTaskProjection(TaskIdentity.AuthorityKey(card));
        var review = AutoReviewStrandingWatchdog.ReviewForCurrentDelivery(
            attempts.CurrentReviewAttempt, attempts.CurrentRunAttempt);
        return review is { State: AttemptLifecycleState.Completed, Outcome: ReviewTerminalOutcome.Pass }
            ? review.TestedResultSha : null;
    }

    private static bool EnvelopeMatches(PostMergeRunRecord run, PostMergeRunRecord? reference)
    {
        if (run.FingerprintMatchesReference is { } measured) return measured;
        if (run.Envelope is not { } actual || reference?.Envelope is not { } expected) return true;
        return TestEnvelope.MatchesReference(actual, expected);
    }

    /// <summary>The runner names the last green tip that attempted a nightly suite.</summary>
    private static string? LastGreen(PostMergeProjectState state, PostMergeRunRecord run, PostMergeTestVerdict test)
        => test.SuiteCategory == ProjectTestSuiteCategories.Nightly
            ? run.FailureFor(test.SuiteId)?.Attribution?.LastGreenSha : state.LastGreenSha;

    private static string Fingerprint(PostMergeRunRecord run, PostMergeTestVerdict test)
        => run.FailureFor(test.SuiteId)?.Fingerprint ?? FailureOutputNormalizer.PostMergeFingerprint(
            [], test.Test, string.Join("\n", run.Verdicts.Where(verdict => verdict.ExitCode != 0)
                .Select(verdict => verdict.OutputTail)));
    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static RedTestRunPair Pair(IReadOnlyList<string> results)
        => new(Result(results.ElementAtOrDefault(0)), Result(results.ElementAtOrDefault(1)));
    private static RedTestResult Result(string? result) => result switch
    { "pass" => RedTestResult.Pass, "fail" => RedTestResult.Fail, _ => RedTestResult.Unknown };
}
