using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Security;
using AgentStudio.DecisionRecords;

namespace AgentStudio.Tasks;

/// <summary>The result of "run anyway" or "skip" on a card.</summary>
public sealed record BriefCheckActionResult(bool Ok, int StatusCode, string? Error, BriefCheckRecord? Record);

/// <summary>
/// Runs the brief check of every card that entered Ready (AGT-4727) and applies
/// its verdict. A card with a pending record is checked once; a pass leaves it
/// claimable, findings return it to Preparation through the AI Operator decider
/// <c>brief-check-routing</c>, and a failed or timed-out check leaves it
/// claimable and records <c>brief-check-unavailable</c>. The pickup hold of
/// <see cref="BriefCheckGate"/> ends after <see cref="BriefCheckGate.HoldLimit"/>
/// even when this worker stops, so the check never stops the fleet.
/// </summary>
public sealed class BriefCheckService(
    TaskScannerService scanner,
    TaskStateMachine states,
    BriefCheckEntry entry,
    BriefCheckRunner runner,
    AiOperatorDecisionGateway decisions,
    ILogger<BriefCheckService> logger,
    StudioDecisionStore decisionRecords,
    TimelineLog? timeline = null,
    OrchestratorLog? feed = null,
    TaskChangeNotifier? notifier = null,
    LaneMutexRegistry? laneMutex = null,
    TimeProvider? clock = null,
    CardStewardCheck? steward = null) : BackgroundService
{
    internal static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(5);
    internal const int MaxConcurrentChecks = 4;
    internal const string ReturnDetail = "brief-check-findings";
    internal const string RunAnywayDetail = "brief-check-run-anyway";
    internal const string DisagreeDetail = "brief-check-disagree";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly LaneMutexRegistry _laneMutex = laneMutex ?? LaneMutexRegistry.NullSingleton;
    private readonly ConcurrentDictionary<string, Task> _inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _awaitingEngine = new(StringComparer.Ordinal);

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!entry.Enabled)
        {
            logger.LogInformation("Brief check is disabled on this host ({Key}=false)", BriefCheckEntry.EnabledKey);
            return;
        }
        try
        {
            await scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
            RecoverInterrupted();
            entry.SetWorkerRunning(true);
            while (!stoppingToken.IsCancellationRequested)
            {
                try { Tick(stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Brief check tick failed");
                }
                await Task.Delay(TickInterval, _clock, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (stoppingToken.IsCancellationRequested)
        {
            SilentCatch.Note(ex, "Brief check worker stopped with the host.");
        }
        finally
        {
            entry.SetWorkerRunning(false);
            if (steward is not null)
                await steward.DrainAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Starts queued Shadow reviews and scans the Ready lane for checks to
    /// start, settle or route. Returns the work it started.
    /// </summary>
    internal IReadOnlyList<Task> Tick(CancellationToken ct)
    {
        var started = new List<Task>(steward?.StartPendingHolds(ct) ?? []);
        foreach (var card in scanner.ScanAllAutomationJobs())
        {
            if (card.Fixture || card.State != TaskStates.Ready || card.BriefCheck is not { } record
                || _inFlight.ContainsKey(card.TaskKey)) continue;
            switch (record.Status)
            {
                case BriefCheckStatuses.Pending when Now - record.UpdatedAt.ToUniversalTime() >= BriefCheckGate.HoldLimit:
                    SettleUnavailable(card, BriefCheckUnavailableReasons.NotStarted,
                        $"The check did not start within {BriefCheckGate.HoldLimit.TotalMinutes:0} minutes.");
                    break;
                case BriefCheckStatuses.Pending when _inFlight.Count < MaxConcurrentChecks:
                    started.Add(Start(card, ct));
                    break;
                case BriefCheckStatuses.Running:
                    SettleUnavailable(card, BriefCheckUnavailableReasons.Interrupted,
                        "The check stopped before it returned a verdict.");
                    break;
                case BriefCheckStatuses.Findings:
                    Route(card, record);
                    break;
            }
        }
        return started;
    }

    private Task Start(TaskInfo card, CancellationToken ct)
    {
        var run = Task.Run(() => RunAsync(card, ct), CancellationToken.None);
        _inFlight[card.TaskKey] = run;
        _ = run.ContinueWith(_ => _inFlight.TryRemove(card.TaskKey, out var _), TaskScheduler.Default);
        return run;
    }

    private async Task RunAsync(TaskInfo card, CancellationToken ct)
    {
        try
        {
            string? summary = null, brief = null;
            var pilot = steward?.HoldPilotProject(card.WatchPath);
            var running = Change(card, (current, raw, folder) =>
            {
                if (current?.Status != BriefCheckStatuses.Pending) return null;
                summary = BriefCheckEntry.ReadString(raw, "summary");
                brief = BriefCheckEntry.ReadBrief(folder);
                return new BriefCheckRecord
                {
                    Status = BriefCheckStatuses.Running,
                    DecisionId = current.DecisionId ?? decisionRecords.Open(
                        $"brief-check:{card.TaskKey}:{current.UpdatedAt.Ticks}", card.ProjectName,
                        $"Should {card.Key ?? card.Id} run after brief check?", Now, card.Key ?? card.Id,
                        options: pilot is null ? BriefCheckOptions : [.. BriefCheckOptions, new("edited", "Recheck edited brief")]),
                    Hash = BriefCheckGate.Hash(summary, brief),
                    UpdatedAt = Now,
                };
            });
            if (running is null) return;
            var input = new BriefCheckInput(card.ProjectName, summary, brief ?? "",
                card.Key ?? card.Id, card.CliType, card.Mode, Folder(card), card.WatchPath)
            {
                DecisionId = running.DecisionId,
                Decider = "brief-check",
                TaskId = card.Id,
            };
            var stewardship = pilot is null ? steward?.Start(input, ct) : null;
            var outcome = await runner.CheckAsync(input, ct).ConfigureAwait(false);
            var guide = outcome;
            var stewardOutcome = stewardship is { IsCompletedSuccessfully: true } ? stewardship.Result : null;
            // The guide verdict closes admission. A late advisory call cannot delay or change pickup.
            if (stewardOutcome is { Findings.Count: > 0 })
                outcome = outcome with
                {
                    Status = BriefCheckStatuses.Findings,
                    Findings = [.. outcome.Findings, .. stewardOutcome.Findings],
                    Reason = null,
                    Detail = null,
                };
            else if (stewardship is { IsCompleted: false })
                logger.LogDebug("The Card steward did not return before the brief check for {Card}", input.CardKey);
            Apply(card, running, outcome, guide, stewardOutcome, pilot, input);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            // Host shutdown: the running record is settled as interrupted on the next start.
            SilentCatch.Note(ex, "Brief check call cancelled by host shutdown.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Brief check of {Card} failed", card.Key ?? card.Id);
            SettleUnavailable(card, BriefCheckUnavailableReasons.ModelError, ex.Message);
        }
    }

    /// <summary>Records a verdict, unless the brief changed or the check was skipped meanwhile.</summary>
    private void Apply(TaskInfo card, BriefCheckRecord running, BriefCheckOutcome outcome,
        BriefCheckOutcome guide, BriefCheckOutcome? stewardOutcome, ProjectRecord? pilot,
        BriefCheckInput input)
    {
        string? currentHash = null;
        var written = Change(card, (current, raw, folder) =>
        {
            if (current?.Status != BriefCheckStatuses.Running || current.UpdatedAt != running.UpdatedAt
                || current.Hash != running.Hash || scanner.FindJob(card.Id, card.WatchPath)?.State != TaskStates.Ready)
                return null;
            currentHash = BriefCheckGate.Hash(BriefCheckEntry.ReadString(raw, "summary"), BriefCheckEntry.ReadBrief(folder));
            // The brief changed during the call: check the new text instead.
            if (currentHash != outcome.Hash)
                return current with { Status = BriefCheckStatuses.Pending, Hash = currentHash, UpdatedAt = Now };
            return new BriefCheckRecord
            {
                Status = outcome.Status,
                DecisionId = current.DecisionId,
                Hash = outcome.Hash,
                UpdatedAt = Now,
                CheckedAt = Now,
                Findings = outcome.Findings,
                Reason = outcome.Reason,
                Detail = outcome.Detail,
                CliType = outcome.CliType,
                Model = outcome.Model,
                ThinkingLevel = outcome.ThinkingLevel,
                GuideVersion = outcome.GuideVersion,
                InputTokens = outcome.InputTokens,
                OutputTokens = outcome.OutputTokens,
                CostUsd = outcome.CostUsd,
                DurationMs = outcome.DurationMs,
            };
        }, guide: guide, stewardOutcome: stewardOutcome, pilot: pilot, input: input);
        if (written is null || written.Status == BriefCheckStatuses.Pending) return;

        var cost = written.CostUsd is { } usd ? "$" + usd.ToString("0.0000", CultureInfo.InvariantCulture) : "cost unknown";
        var details = new Dictionary<string, string>
        {
            ["model"] = $"{written.CliType}/{written.Model} ({written.ThinkingLevel})",
            ["cost"] = cost,
            ["guideVersion"] = written.GuideVersion ?? "",
            ["durationMs"] = (written.DurationMs ?? 0).ToString(CultureInfo.InvariantCulture),
        };
        AddDecisionId(written, details);
        switch (written.Status)
        {
            case BriefCheckStatuses.Pass:
                timeline?.Append(Folder(card), TimelineEventKinds.BriefCheckPassed, TimelineActors.System,
                    $"Brief check passed ({written.Model}, {cost}).", details: details);
                break;
            case BriefCheckStatuses.Findings:
                details["items"] = string.Join(", ", written.Findings.Select(finding => finding.Item));
                for (var index = 0; index < Math.Min(written.Findings.Count, 10); index++)
                    details[$"finding{index + 1}"] = $"{written.Findings[index].Item}: {written.Findings[index].Proposal}";
                timeline?.Append(Folder(card), TimelineEventKinds.BriefCheckFindings, TimelineActors.System,
                    $"Brief check found {written.Findings.Count} problem(s); the card returns to Preparation.",
                    details: details);
                if (scanner.FindJob(card.Id, card.WatchPath) is { State: TaskStates.Ready } ready)
                    Route(ready, written);
                break;
            default:
                ReportUnavailable(card, written, details);
                break;
        }
    }

    /// <summary>
    /// Records a check without a verdict. The condition is checked again on
    /// the current record, so a card that entered Ready again since the scan
    /// keeps its new pending check.
    /// </summary>
    private void SettleUnavailable(TaskInfo card, string reason, string detail)
    {
        var written = Change(card, (current, _, _) => current is not null && Settles(current, reason, card)
            ? current with { Status = BriefCheckStatuses.Unavailable, Reason = reason, Detail = detail, UpdatedAt = Now }
            : null);
        if (written is not null) ReportUnavailable(card, written, new Dictionary<string, string>());
    }

    private bool Settles(BriefCheckRecord current, string reason, TaskInfo card) => reason switch
    {
        BriefCheckUnavailableReasons.NotStarted => current.Status == BriefCheckStatuses.Pending
            && Now - current.UpdatedAt.ToUniversalTime() >= BriefCheckGate.HoldLimit,
        BriefCheckUnavailableReasons.Interrupted => current.Status == BriefCheckStatuses.Running
            && !_inFlight.ContainsKey(card.TaskKey),
        _ => current.Status == BriefCheckStatuses.Running,
    };

    private void ReportUnavailable(TaskInfo card, BriefCheckRecord record, Dictionary<string, string> details)
    {
        AddDecisionId(record, details);
        details["cause"] = record.Reason ?? "";
        details["detail"] = record.Detail ?? "";
        timeline?.Append(Folder(card), TimelineEventKinds.BriefCheckUnavailable, TimelineActors.System,
            $"Brief check unavailable ({record.Reason}); the card runs anyway.", details: details);
        feed?.Append(card.WatchPath, new OrchestratorLogEntry
        {
            Ts = Now,
            Kind = OrchestratorLogKinds.Alert,
            Topic = OrchestratorLogTopics.BriefCheckUnavailable,
            Summary = $"Brief check unavailable for {card.Key ?? card.Id} ({record.Reason}); the card runs anyway.",
            Reasoning = record.Detail,
            JobId = card.Id,
        });
    }

    /// <summary>Asks the AI Operator decider whether findings return the card to Preparation.</summary>
    private void Route(TaskInfo card, BriefCheckRecord record)
    {
        var key = $"{card.TaskKey}|{record.Hash}|{record.UpdatedAt.Ticks}";
        if (_awaitingEngine.ContainsKey(key)) return;
        var facts = new BriefCheckOperatorFacts(record.Status, record.Findings.Count, record.Hash);
        var submission = decisions.Submit(new AiOperatorDecisionRequest(card.ProjectName, card.Id, TaskStates.Ready,
            new AiOperatorDecisionPayload(AiOperatorDeciders.BriefCheckRouting,
                BriefCheckRoutingEffect.SubjectKey(card.Id, facts), BriefCheckRouting: facts), Period: null));
        if (submission.WaitsForEngine)
            _awaitingEngine[key] = 0;
        else if (submission.MonolithDecision?.Effect == AiOperatorEffects.ReturnToPreparation)
            ReturnToPreparation(states, card, facts, logger);
    }

    /// <summary>
    /// The effect of <c>return-to-preparation</c>, shared by the in-process
    /// decision and the engine receipt. It re-checks that the card still has
    /// the same open findings in Ready before it moves the card.
    /// </summary>
    internal static void ReturnToPreparation(TaskStateMachine states, TaskInfo card, BriefCheckOperatorFacts facts,
        ILogger logger)
    {
        if (card.State != TaskStates.Ready
            || !HasOpenFindings(card))
            return;
        var moved = states.MoveJob(card.Id, TaskStates.Preparation, card.WatchPath, cause: TimelineActors.System,
            expectedSourceState: TaskStates.Ready, reason: "The brief check found problems in the brief.",
            transitionCause: LaneChangeCauses.SystemMove, transitionDetail: ReturnDetail,
            beforeMove: current => HasOpenFindings(current) ? null : new(MoveJobStatus.SourceStateMismatch));
        if (moved.Status is not (MoveJobStatus.Success or MoveJobStatus.SourceStateMismatch))
            logger.LogWarning("Brief check could not return {Card} to Preparation: {Status} {Message}",
                card.Key ?? card.Id, moved.Status, moved.Message);

        bool HasOpenFindings(TaskInfo current) =>
            current.BriefCheck is { Status: BriefCheckStatuses.Findings } record && record.Hash == facts.BriefHash;
    }

    /// <summary>
    /// "Run anyway": an owner or operator releases a card with findings. The
    /// release covers the current summary and brief and is recorded; a card in
    /// Preparation moves to Ready.
    /// </summary>
    public BriefCheckActionResult RunAnyway(TaskInfo card, string actor, string? reason, string? deciderKind = null)
    {
        if (card.State is not (TaskStates.Preparation or TaskStates.Ready))
            return new(false, StatusCodes.Status409Conflict, "Run anyway applies to a card in Preparation or Ready.", null);
        if (card.State == TaskStates.Preparation && card.BriefCheck is
            { Status: BriefCheckStatuses.Released, ActorAction: "run-anyway" } released
            && released.Actor == actor && released.ActorReason == Reason(reason)
            && released.Hash == BriefCheckGate.Hash(card.Summary, BriefCheckEntry.ReadBrief(Folder(card))))
            return MoveReleased(card, released, actor, RunAnywayDetail, "Run anyway after brief check findings.");
        var written = Change(card, (current, raw, folder) => current?.Status == BriefCheckStatuses.Findings
            ? current with
            {
                Status = BriefCheckStatuses.Released,
                Hash = BriefCheckGate.Hash(BriefCheckEntry.ReadString(raw, "summary"), BriefCheckEntry.ReadBrief(folder)),
                UpdatedAt = Now,
                Actor = actor,
                ActorAction = "run-anyway",
                ActorReason = Reason(reason),
                ActorAt = Now,
            }
            : null, deciderKind: deciderKind);
        if (written is null)
            return new(false, StatusCodes.Status409Conflict, "The brief check has no open findings on this card.", null);
        var details = new Dictionary<string, string> { ["reason"] = written.ActorReason ?? "",
            ["findingCount"] = written.Findings.Count.ToString(CultureInfo.InvariantCulture) };
        AddDecisionId(written, details);
        timeline?.Append(Folder(card), TimelineEventKinds.BriefCheckReleased, actor,
            "Run anyway: the card runs despite the brief check findings.", details: details);
        return MoveReleased(card, written, actor, RunAnywayDetail, "Run anyway after brief check findings.");
    }

    /// <summary>Queues a lesson before releasing the objection. Retries reuse the same queued lesson.</summary>
    public BriefCheckActionResult Disagree(TaskInfo card, string actor, string? reason)
    {
        reason = reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > 500)
            return new(false, StatusCodes.Status400BadRequest, "A reason of 1 to 500 characters is required.", null);

        using var lane = _laneMutex.TryAcquireStrict(card.WatchPath);
        if (lane is null || scanner.FindJob(card.Id, card.WatchPath) is not { } current
            || current.State is not (TaskStates.Preparation or TaskStates.Ready))
            return DisagreementConflict("Disagree applies to a card in Preparation or Ready.");

        var record = current.BriefCheck;
        var hash = BriefCheckGate.Hash(current.Summary, BriefCheckEntry.ReadBrief(Folder(current)));
        if (record?.Status == BriefCheckStatuses.Released && record.ActorAction == "disagree"
            && record.Actor == actor && record.ActorReason == reason && record.Hash == hash)
            return MoveReleased(current, record, actor, DisagreeDetail, "Owner disagreed with the Card steward.");
        var instance = record?.Findings.Select(finding => finding.TeamMemberInstanceId).OfType<string>().FirstOrDefault();
        if (steward is null || record?.Status != BriefCheckStatuses.Findings || instance is null || record.Hash != hash)
            return DisagreementConflict("The current brief has no open Card steward objection.");

        try
        {
            var objection = $"{current.Id}:{record.Hash}:{record.CheckedAt?.Ticks ?? record.UpdatedAt.Ticks}";
            steward.RecordDisagreement(current, instance, objection, reason, Now);
        }
        catch (SecurityOperationException ex)
        {
            return new(false, ex.Status, ex.Message, record);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Card steward disagreement could not be recorded for {Card}", current.Key ?? current.Id);
            return DisagreementConflict("The lesson could not be recorded. Retry the disagreement.");
        }

        var written = Change(current, (latest, _, _) => latest?.Status == BriefCheckStatuses.Findings && latest.Hash == hash
            ? latest with
            {
                Status = BriefCheckStatuses.Released,
                UpdatedAt = Now,
                Actor = actor,
                ActorAction = "disagree",
                ActorReason = reason,
                ActorAt = Now,
            }
            : null);
        if (written is null) return DisagreementConflict("The release could not be saved. Retry the disagreement.");
        var details = new Dictionary<string, string> { ["reason"] = reason, ["action"] = "disagree" };
        AddDecisionId(written, details);
        timeline?.Append(Folder(current), TimelineEventKinds.BriefCheckReleased, actor,
            "The owner disagreed with the Card steward and released the card.", details: details);
        return MoveReleased(current, written, actor, DisagreeDetail, "Owner disagreed with the Card steward.");
    }

    private static BriefCheckActionResult DisagreementConflict(string message) =>
        new(false, StatusCodes.Status409Conflict, message, null);

    private BriefCheckActionResult MoveReleased(TaskInfo card, BriefCheckRecord record, string actor,
        string detail, string reason)
    {
        if (card.State == TaskStates.Preparation)
        {
            var moved = states.MoveJob(card.Id, TaskStates.Ready, card.WatchPath, cause: actor,
                expectedSourceState: TaskStates.Preparation, reason: reason,
                transitionCause: LaneChangeCauses.OperatorMove, transitionDetail: detail);
            if (moved.Status != MoveJobStatus.Success)
                return new(false, StatusCodes.Status409Conflict,
                    $"The release is recorded, but the card could not move to Ready: {moved.Message ?? moved.Status.ToString()}",
                    record);
        }
        return new(true, StatusCodes.Status200OK, null, record);
    }

    /// <summary>"Skip": an owner or operator exempts this card from the brief check from now on.</summary>
    public BriefCheckActionResult Skip(TaskInfo card, string actor, string? reason, string? deciderKind = null)
    {
        if (card.State is TaskStates.Completed or TaskStates.Archive)
            return new(false, StatusCodes.Status409Conflict, "The card is closed.", null);
        var written = Change(card, (current, raw, folder) => current?.Status == BriefCheckStatuses.Skipped
            ? null
            : (current ?? new BriefCheckRecord
            {
                Hash = BriefCheckGate.Hash(BriefCheckEntry.ReadString(raw, "summary"), BriefCheckEntry.ReadBrief(folder)),
            }) with
            {
                Status = BriefCheckStatuses.Skipped,
                DecisionId = current?.Status is BriefCheckStatuses.Findings or BriefCheckStatuses.Pending or BriefCheckStatuses.Running
                    ? current.DecisionId : null,
                ActorAction = null,
                UpdatedAt = Now,
                Actor = actor,
                ActorReason = Reason(reason),
                ActorAt = Now,
            }, deciderKind: deciderKind);
        if (written is null)
            return new(false, StatusCodes.Status409Conflict, "The brief check is already skipped for this card.", null);
        var details = new Dictionary<string, string> { ["reason"] = written.ActorReason ?? "" };
        AddDecisionId(written, details);
        timeline?.Append(Folder(card), TimelineEventKinds.BriefCheckSkipped, actor,
            "The brief check is skipped for this card.", details: details);
        return new(true, StatusCodes.Status200OK, null, written);
    }

    /// <summary>Settles checks a previous process left running: the card runs without a verdict.</summary>
    internal void RecoverInterrupted()
    {
        foreach (var card in scanner.ScanAllAutomationJobs())
            if (card.BriefCheck?.Status == BriefCheckStatuses.Running && !_inFlight.ContainsKey(card.TaskKey))
                SettleUnavailable(card, BriefCheckUnavailableReasons.Interrupted,
                    "The host restarted while the check ran.");
    }

    /// <summary>
    /// Reads and rewrites the record under the lane lock, so an entry into
    /// Ready and a verdict cannot overwrite each other. Returns the written
    /// record, or null when <paramref name="change"/> made no change.
    /// </summary>
    private BriefCheckRecord? Change(TaskInfo card, Func<BriefCheckRecord?, JsonElement, string, BriefCheckRecord?> change,
        string? deciderKind = null, BriefCheckOutcome? guide = null, BriefCheckOutcome? stewardOutcome = null,
        ProjectRecord? pilot = null, BriefCheckInput? input = null)
    {
        BriefCheckRecord? next;
        string folder;
        using (_laneMutex.Acquire(card.WatchPath))
        {
            folder = Folder(card);
            var path = Path.Combine(folder, "task.json");
            if (!File.Exists(path)) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var previous = BriefCheckGate.Read(document.RootElement);
            next = change(previous, document.RootElement, folder);
            if (next is null) return null;
            var candidate = next;
            bool Link(string? id)
            {
                next = candidate with { DecisionId = id };
                return TaskJsonFile.UpdateField(folder, BriefCheckGate.Field, BriefCheckGate.ToJson(next), logger);
            }

            var written = next.Status is BriefCheckStatuses.Pending or BriefCheckStatuses.Running
                ? Link(next.DecisionId)
                : RecordDecision(card, previous, next, guide, stewardOutcome, deciderKind, Link, pilot, input);
            if (!written) return null;
        }
        scanner.InvalidateCache(changedPath: Path.Combine(folder, "task.json"));
        var current = scanner.FindJob(card.Id, card.WatchPath);
        scanner.PublishCoreFromFolder(folder, card.WatchPath, card.ProjectName, current?.State ?? card.State);
        notifier?.PublishUpdated(card.ProjectName, card.Id, card.WatchPath);
        return next;
    }

    private static readonly StudioDecisionOption[] BriefCheckOptions =
    [
        new("pass", "Pass"), new("findings", "Hold for findings"), new("released", "Run anyway"),
        new("skipped", "Skip brief check"), new("unavailable", "Proceed without a verdict"),
    ];

    private bool RecordDecision(TaskInfo card, BriefCheckRecord? previous, BriefCheckRecord next,
        BriefCheckOutcome? guide, BriefCheckOutcome? stewardOutcome, string? deciderKind, Func<string, bool> link,
        ProjectRecord? pilot, BriefCheckInput? input)
    {
        var cardKey = card.Key ?? card.Id;
        var time = next.ActorAt ?? next.CheckedAt ?? next.UpdatedAt;
        var open = next.Status == BriefCheckStatuses.Findings;
        var people = new List<StudioDecisionDecider>();
        var stewardIds = next.Findings.Select(finding => finding.TeamMemberInstanceId).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToArray();
        if (next.Actor is { } actor)
            people.Add(new(deciderKind ?? StudioDecisionDecider.ActorKind(actor), actor, next.ActorAction ?? next.Status, time));
        else
        {
            var check = new StudioDecisionDecider("engine", next.Model is { } model ? $"Brief check ({model})" : "Brief check",
                guide?.Status ?? next.Status, time);
            people.Add(check.WithSources(guide?.ReadSources ?? [], guide?.Citations).WithRun(guide?.VersionRun) with
            { Model = next.Model, ThinkingLevel = guide?.ThinkingLevel });
            if (stewardOutcome is not null)
                people.AddRange(stewardIds.Select(id => new StudioDecisionDecider("team-member", id, "findings", time)
                    .WithSources(stewardOutcome.ReadSources, stewardOutcome.Citations).WithRun(stewardOutcome.VersionRun) with
                    { Model = stewardOutcome.Model, ThinkingLevel = stewardOutcome.ThinkingLevel }));
        }

        var operation = $"brief-check:{card.TaskKey}:{previous?.UpdatedAt.Ticks ?? 0}:{next.Status}";
        var reasons = next.Actor is not null ? next.ActorReason : open
            ? string.Join("\n", next.Findings.Select(finding => finding.Reason ?? finding.Proposal))
            : next.Detail;
        var hold = open && pilot is not null && input is not null ? steward?.PrepareHold(pilot, input, next) : null;
        var step = new StudioDecisionStep(next.ActorAction ?? next.Status, time,
            open ? StudioDecisionStatuses.Open : StudioDecisionStatuses.Decided, next.Status, reasons, people)
        {
            BriefHold = open && pilot is not null ? BriefHoldReview.Evidence(next.Hash, next.Findings) : null,
        };
        if (next.DecisionId is { } id)
            return decisionRecords.Append(id, operation, step, link,
                teamMembers: hold is null ? stewardIds : [hold.InstanceId], hold: hold);
        return decisionRecords.Create(operation, card.ProjectName, $"Should {cardKey} run after brief check?",
            BriefCheckOptions,
            new StudioDecisionPlaces { CardKeys = [cardKey], TeamMemberIds = stewardIds }, step, link) is not null;
    }

    private static void AddDecisionId(BriefCheckRecord record, Dictionary<string, string> details)
    {
        if (record.DecisionId is { } id) details["decisionId"] = id;
    }

    /// <summary>The card folder now; a legacy lane move changes it.</summary>
    private string Folder(TaskInfo card) =>
        Directory.Exists(card.FolderPath) ? card.FolderPath
            : scanner.FindJob(card.Id, card.WatchPath)?.FolderPath ?? card.FolderPath;

    private static string? Reason(string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? null : reason.Trim().Length <= 500 ? reason.Trim() : reason.Trim()[..500];
}
