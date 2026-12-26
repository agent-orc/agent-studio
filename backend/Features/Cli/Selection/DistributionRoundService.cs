using AgentStudio.DecisionRecords;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using static AgentStudio.Cli.DistributionRoundStatus;

namespace AgentStudio.Cli;

/// <summary>The result of a round undo; <see cref="Error"/> is null when every applied move is undone.</summary>
public sealed record DistributionRoundUndo(DistributionRound? Round, string? Error);

/// <summary>
/// The answer to a team member's <c>distribution.plan</c> (AGT-5247). <see cref="Error"/> is null when the
/// round applied the plan; <see cref="RejectedIds"/> names move ids outside the round's allowed set.
/// </summary>
public sealed record DistributionMemberPlanResult(DistributionRound? Round, string? Error, IReadOnlyList<string> RejectedIds);

/// <summary>
/// AGT-5246, QD-D1 option C, QD-D6 option B and QD-D8 option B. Runs a distribution round every 15
/// minutes and when an outlook state change raises <c>quota.reset-headroom</c> or <c>quota.near-limit</c>.
/// A round evaluates <see cref="QuotaDistributionPolicy"/>, records one decision record and, in a mode
/// that applies, applies the chosen moves through the AGT-5243 to AGT-5245 appliers with the round and
/// record ids. Each step is durable before the next, so a restart finishes an interrupted round.
/// In <c>team</c> mode (AGT-5247) a round with allowed moves waits up to 10 minutes for the Quota
/// steward's <c>distribution.plan</c> and then applies the rule-only plan with <c>member-timeout</c>.
/// </summary>
public sealed class DistributionRoundService(CardMoveStore store, ModelSelectionPolicyStore policy,
    IDistributionRoundInputs inputs, IDistributionMoveApplier applier, StudioDecisionStore decisions,
    TimeProvider clock, ILogger<DistributionRoundService> logger)
{
    internal const string Actor = "system:quota-distribution";
    internal const string Engine = "quota-distribution-rules";
    internal const string ScheduleTrigger = "schedule";
    private static readonly TimeSpan Retention = TimeSpan.FromDays(8);
    private readonly object _gate = new();
    // Pickup reads the dispatch terms on every decision; the cache keeps that read off the round gate and the disk.
    private readonly object _cacheGate = new();
    private IReadOnlyList<DistributionWindowSignal>? _signals;
    private DistributionRound? _latest;
    private DistributionRound? _latestRecorded;
    private bool _latestLoaded;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>The current outlook signals; null until the first tick read the outlook.</summary>
    public IReadOnlyList<DistributionWindowSignal>? Signals => _signals;

    /// <summary>
    /// One timer tick: refreshes the outlook signals, finishes rounds a restart interrupted and runs a
    /// round when one is due. Returns the round it ran, if any.
    /// </summary>
    public DistributionRound? Tick()
    {
        lock (_gate)
        {
            var now = Now;
            var previous = _signals ?? [];
            var states = MonolithTransitionAdapter.QuotaDistribution(new(inputs.Windows(now), [], [], [], new(0), now)).Windows;
            var signals = MonolithTransitionAdapter.DistributionSignals(states, previous, now);
            var raised = signals.FirstOrDefault(signal => previous.All(prior => prior.Key != signal.Key));
            _signals = signals;
            var awaiting = ReconcileRounds();
            if (!MonolithTransitionAdapter.DistributionRoundDue(Cached().Latest?.At, now, raised is not null, awaiting)) return null;
            return Run(raised?.Type ?? ScheduleTrigger);
        }
    }

    /// <summary>Runs one round now. Returns null in mode <c>off</c>, which records nothing.</summary>
    public DistributionRound? Run(string trigger)
    {
        lock (_gate)
        {
            var now = Now;
            var mode = QuotaDistributionSetting.Of(policy.Get());
            if (mode == QuotaDistributionModes.Off) return null;
            var input = inputs.Collect(now);
            var decision = MonolithTransitionAdapter.QuotaDistribution(input.Facts);
            var plan = MonolithTransitionAdapter.DistributionRound(mode, decision);
            if (!plan.Record)
                return plan.SkipReason == QuotaDistributionModes.Off ? null : Skip(now, trigger, mode, input, decision, plan);

            var chosen = plan.Chosen.Select(action => new DistributionRoundMove(action, ProjectOf(action, input),
                AllowedId: plan.AwaitMember ? MonolithTransitionAdapter.DistributionMoveId(decision.AllowedMoves, action) : null)).ToArray();
            var round = new DistributionRound(NewId(now), now, trigger, mode, Recording,
                QuotaDistributionRoundPolicy.RuleRevision, plan.Chooser, plan.Apply, input.Facts.Windows,
                decision.Windows.Select(State).ToArray(), decision.AllowedMoves, decision.RefusedCandidates, chosen);
            if (plan.AwaitMember)
                round = round with
                {
                    RulePlan = chosen, MoveNotes = Notes(decision.AllowedMoves, input),
                    MemberDeadline = now + QuotaDistributionRoundPolicy.MemberWait,
                };
            Save(round);
            store.PruneRounds(now - Retention);
            return Advance(round);
        }
    }

    /// <summary>
    /// Finishes rounds left in <c>recording</c> or <c>applying</c>, for example by a restart, and applies the
    /// rule-only plan of a team round whose member did not answer in time.
    /// </summary>
    public void Reconcile() => ReconcileRounds();

    /// <summary>Returns true while a team round still waits for its member.</summary>
    private bool ReconcileRounds()
    {
        lock (_gate)
        {
            var awaiting = false;
            foreach (var round in store.ReadRounds(20).Where(round => round.Status is Recording or AwaitingMember or Applying).Reverse())
            {
                try
                {
                    awaiting |= Advance(round).Status == AwaitingMember;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                    or Microsoft.Data.Sqlite.SqliteException)
                {
                    // One round that cannot finish yet must not stop the next rounds; the next tick retries it.
                    logger.LogError(error, "Distribution round {RoundId} could not be finished", round.Id);
                    awaiting |= round.Status == AwaitingMember;
                }
            }
            return awaiting;
        }
    }

    /// <summary>The team round waiting for its member, if any (AGT-5247).</summary>
    public DistributionRound? AwaitingRound() =>
        store.ReadRounds(20).FirstOrDefault(round => round.Status == AwaitingMember
            && !MonolithTransitionAdapter.DistributionMemberTimedOut(round.MemberDeadline, Now));

    public DistributionRound? Round(string id) => store.ReadRound(id);

    /// <summary>
    /// Applies a team member's <c>distribution.plan</c> to the team round waiting for it (AGT-5247). The
    /// plan is checked against the round's allowed set; a refused plan leaves the round waiting and adds a
    /// <c>distribution-plan-rejected</c> step to its record. An accepted plan replaces the chosen moves in
    /// the member's order with its reasons and keeps the rule-only plan next to them. Repeating an
    /// accepted plan returns the round unchanged. A <paramref name="shadow"/> member's valid plan is only
    /// recorded as a shadow step; the round keeps waiting and applies the rule-only plan at its deadline.
    /// </summary>
    public DistributionMemberPlanResult ApplyMemberPlan(string roundId, string memberId, string? proposedRoundId,
        IReadOnlyList<DistributionPlanMove?>? moves, bool shadow = false)
    {
        lock (_gate)
        {
            var round = store.ReadRound(roundId);
            if (round is null) return new(null, "round-not-found", []);
            var trimmed = moves?.Select(move => move is null ? null : move with { Reason = move.Reason?.Trim() ?? "" }).ToArray();
            if (round.Member is { } accepted && accepted.MemberId == memberId && trimmed is not null
                && accepted.Moves.SequenceEqual(trimmed)) return new(round, null, []);
            if (round.Status != AwaitingMember) return new(round, "round-not-awaiting-member", []);
            var now = Now;
            if (MonolithTransitionAdapter.DistributionMemberTimedOut(round.MemberDeadline, now))
                return new(Advance(round), QuotaDistributionRoundPolicy.MemberTimeout, []);
            if (QuotaDistributionSetting.Of(policy.Get()) != QuotaDistributionModes.Team)
                return new(Advance(round), "round-not-awaiting-member", []);

            var check = MonolithTransitionAdapter.DistributionMemberPlan(round.Id, round.AllowedMoves, proposedRoundId, moves);
            if (check.Refusal is { } refusal)
            {
                var reason = $"The plan of {memberId} was rejected: {refusal}"
                    + (check.RejectedIds.Count == 0 ? "." : $" ({string.Join(", ", check.RejectedIds)} not in the allowed set).")
                    + " The round keeps waiting until its deadline.";
                // Keyed by the plan's content, so a replayed publication records one rejection.
                var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(trimmed))))[..16];
                decisions.Append(round.DecisionRecordId!, $"member-plan-rejected:{memberId}:{digest}",
                    StudioDecisionWriter.Step("distribution-plan-rejected", now, "rejected", reason, memberId, "team-member",
                        StudioDecisionStatuses.Open));
                return new(round, refusal, check.RejectedIds);
            }
            if (shadow)
            {
                var would = string.Join(" ", check.Chosen.Select(move => $"{move.MoveId}: {move.Reason}"));
                decisions.Append(round.DecisionRecordId!, $"member-shadow-plan:{memberId}", StudioDecisionWriter.Step(
                    "distribution-member-shadow-plan", now, "member-plan",
                    $"{memberId} would choose {check.Chosen.Count} of {round.AllowedMoves.Count} allowed moves. {would}".TrimEnd(),
                    memberId, "team-member", shadow: true));
                return new(round, "member-shadow", []);
            }

            var projects = (round.MoveNotes ?? []).ToDictionary(note => note.MoveId, note => note.Project, StringComparer.Ordinal);
            var chosen = check.Chosen.Select(move => new DistributionRoundMove(move.Action,
                projects.GetValueOrDefault(move.MoveId), AllowedId: move.MoveId, Reason: move.Reason)).ToArray();
            var choice = new DistributionMemberChoice(memberId, now,
                check.Chosen.Select(move => new DistributionPlanMove(move.MoveId, move.Reason)).ToArray());
            round = Update(round.Id, current => current with
            {
                ChosenMoves = chosen, Chooser = memberId, Member = choice, Status = Applying,
            });
            return new(Advance(round), null, []);
        }
    }

    public IReadOnlyList<DistributionRound> Rounds(int limit) => store.ReadRounds(limit);

    /// <summary>
    /// Undoes every applied move of an applied round. <paramref name="ownerId"/> is the Owner's user id
    /// when the Owner undoes it; the record then receives an <c>owner-override</c> step. A move that
    /// cannot be undone yet keeps the round applied, and a repeated undo retries it.
    /// </summary>
    public DistributionRoundUndo Undo(string id, string actor, string? ownerId = null)
    {
        lock (_gate)
        {
            var round = store.ReadRound(id);
            if (round is null) return new(null, "round-not-found");
            if (round.Status == Undone) return new(round, null);
            if (round.Status != Applied) return new(round, "round-not-applied");

            for (var index = 0; index < round.ChosenMoves.Count; index++)
            {
                var move = round.ChosenMoves[index];
                if (move.Undo is not null && !move.UndoFailed) continue;
                var undone = move.IsApplied ? SafeUndo(move, actor) : move with { Undo = "not-applied" };
                round = ReplaceMove(round, index, undone);
            }
            if (round.ChosenMoves.Any(move => move.UndoFailed)) return new(round, "round-undo-incomplete");

            var now = Now;
            var owner = ownerId is not null;
            var reason = owner ? $"The Owner undid distribution round {round.Id}."
                : $"{actor} undid distribution round {round.Id}.";
            var step = StudioDecisionWriter.Step(owner ? "owner-override" : "distribution-round-undone", now, "undo", reason,
                owner ? "human:" + ownerId : actor, owner ? "owner" : StudioDecisionDecider.ActorKind(actor),
                owner ? StudioDecisionStatuses.Overridden : StudioDecisionStatuses.Decided) with
            {
                OverrideReference = owner ? "round-undo:" + round.Id : null,
                DistributionRound = round with { Status = Undone, UndoneAt = now, UndoneBy = actor },
            };
            decisions.Append(round.DecisionRecordId!, "round-undo", step);
            round = Update(round.Id, current => current with { Status = Undone, UndoneAt = now, UndoneBy = actor });
            return new(round, null);
        }
    }

    /// <summary>
    /// The quota order hints and holds of <paramref name="project"/>, or of every project when it is null,
    /// from the latest recorded round (AGT-5245 terms). A shadow round, an undone round or the mode
    /// <c>off</c> fills nothing.
    /// </summary>
    public (IReadOnlyList<QuotaOrderHint> Hints, IReadOnlyList<QuotaHold> Holds) DispatchTerms(string? project, DateTimeOffset now)
    {
        DistributionRound? latest;
        try
        {
            latest = Cached().Recorded;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            // Pickup must not fail on an unreadable round; without a round there are no quota terms.
            logger.LogWarning(error, "Distribution rounds could not be read; dispatch runs without quota terms");
            return ([], []);
        }
        if (latest is null) return ([], []);
        var chosen = latest.ChosenMoves.Where(move => move.IsApplied
                && (project is null || string.Equals(move.Project, project, StringComparison.OrdinalIgnoreCase)))
            .Select(move => move.Action).ToArray();
        return MonolithTransitionAdapter.DistributionDispatchTerms(new(QuotaDistributionSetting.Of(policy.Get()),
            latest.Id, latest.Status is Applied or Undone && latest.Applied, latest.Status == Undone, chosen, now.UtcDateTime));
    }

    private DistributionRound Advance(DistributionRound round)
    {
        if (round.Status == Recording)
        {
            var applying = round.Applies;
            var step = StudioDecisionWriter.Step("distribution-round", round.At, applying ? "default-plan" : "recorded",
                Summary(round), Engine, "engine", applying ? StudioDecisionStatuses.Open : StudioDecisionStatuses.Decided,
                shadow: !applying) with { DistributionRound = round };
            var recordId = decisions.Create(StudioDecisionWriter.Source("quota-distribution-round", round.Id), null,
                $"Quota distribution round {round.At:yyyy-MM-dd HH:mm}Z ({round.Mode})", [],
                new StudioDecisionPlaces { CardKeys = CardKeys(round) }, step)
                ?? throw new InvalidOperationException("The decision record store is not configured.");
            round = Update(round.Id, current => current with
            {
                DecisionRecordId = recordId,
                Status = !current.Applies ? Recorded : current.MemberDeadline is null ? Applying : AwaitingMember,
            });
        }
        if (round.Status == AwaitingMember)
        {
            if (QuotaDistributionSetting.Of(policy.Get()) is var mode && mode != QuotaDistributionModes.Team)
            {
                // The Owner left team mode while the round waited: it ends as recorded and applies nothing.
                decisions.Append(round.DecisionRecordId!, QuotaDistributionRoundPolicy.ModeChanged, StudioDecisionWriter.Step(
                    "distribution-round-ended", Now, QuotaDistributionRoundPolicy.ModeChanged,
                    $"The mode changed to {mode} while the round waited for its member; nothing was applied.", Engine, "engine"));
                return Update(round.Id, current => current with
                {
                    Status = Recorded, Applies = false, FallbackReason = QuotaDistributionRoundPolicy.ModeChanged,
                });
            }
            if (!MonolithTransitionAdapter.DistributionMemberTimedOut(round.MemberDeadline, Now)) return round;
            // The rule-only plan is already the chosen moves; the round only records why it applies.
            round = Update(round.Id, current => current with
            {
                Status = Applying, FallbackReason = QuotaDistributionRoundPolicy.MemberTimeout,
            });
        }
        if (round.Status != Applying) return round;
        RecordChooser(round);

        for (var index = 0; index < round.ChosenMoves.Count; index++)
        {
            if (round.ChosenMoves[index].Result is not null) continue;
            DistributionRoundMove answered;
            try
            {
                answered = applier.Apply(round, round.ChosenMoves[index]);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // The appliers are idempotent per round and record, so the next tick replays this move.
                logger.LogError(error, "Distribution round {RoundId} could not apply move {Kind} {Subject}",
                    round.Id, round.ChosenMoves[index].Action.Kind, round.ChosenMoves[index].Action.Subject);
                return round;
            }
            round = ReplaceMove(round, index, answered);
        }

        var applied = round with { Status = Applied, Applied = true };
        decisions.Append(round.DecisionRecordId!, "round-applied", StudioDecisionWriter.Step("distribution-round-applied",
            Now, "applied", Summary(applied), Engine, "engine") with { DistributionRound = applied });
        return Update(round.Id, current => current with { Status = Applied, Applied = true });
    }

    /// <summary>
    /// Writes the team member's choice, or the timeout fallback, next to the rule-only plan before the round
    /// applies. The operation key makes the step idempotent, so a restart repeats it safely.
    /// </summary>
    private void RecordChooser(DistributionRound round)
    {
        if (round.RulePlan is null) return;
        if (round.Member is { } member)
        {
            var reasons = string.Join(" ", round.ChosenMoves.Select(move => $"{move.AllowedId}: {move.Reason}"));
            var step = StudioDecisionWriter.Step("distribution-member-plan", member.At, "member-plan",
                $"{member.MemberId} chose {round.ChosenMoves.Count} of {round.AllowedMoves.Count} allowed moves; "
                + $"the rule-only plan had {round.RulePlan.Count}. {reasons}".TrimEnd(),
                member.MemberId, "team-member") with { DistributionRound = round };
            decisions.Append(round.DecisionRecordId!, "member-plan", step, teamMembers: [member.MemberId]);
        }
        else if (round.FallbackReason is { } fallback)
            decisions.Append(round.DecisionRecordId!, fallback, StudioDecisionWriter.Step("distribution-member-timeout",
                round.MemberDeadline ?? Now, fallback,
                $"No team member proposed a plan within {QuotaDistributionRoundPolicy.MemberWait.TotalMinutes:0} minutes; "
                + "the rule-only plan applies.", Engine, "engine") with { DistributionRound = round });
    }

    private DistributionRound Skip(DateTime now, string trigger, string mode, DistributionRoundInput input,
        DistributionDecision decision, DistributionRoundPlan plan)
    {
        // Consecutive skips for the same reason share one round, so a Codex-only installation keeps one file.
        var latest = Cached().Latest;
        if (latest is { Status: Skipped } && latest.SkipReason == plan.SkipReason && latest.Mode == mode
            && store.ReadRound(latest.Id) is not null)
            return Update(latest.Id, current => current with
            {
                At = now, Trigger = trigger, Repeats = current.Repeats + 1, Readings = input.Facts.Windows,
                Windows = decision.Windows.Select(State).ToArray(),
            });
        var round = new DistributionRound(NewId(now), now, trigger, mode, Skipped, QuotaDistributionRoundPolicy.RuleRevision,
            plan.Chooser, false, input.Facts.Windows, decision.Windows.Select(State).ToArray(), [], decision.RefusedCandidates,
            [], plan.SkipReason);
        Save(round);
        return round;
    }

    private DistributionRoundMove SafeUndo(DistributionRoundMove move, string actor)
    {
        try
        {
            return applier.Undo(move, actor);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogError(error, "Distribution move {MoveId} could not be undone", move.MoveId);
            return move with { Undo = DistributionRoundMove.FailedPrefix + "io-error" };
        }
    }

    private DistributionRound ReplaceMove(DistributionRound round, int index, DistributionRoundMove move) =>
        Update(round.Id, current => current with
        {
            ChosenMoves = current.ChosenMoves.Select((item, position) => position == index ? move : item).ToArray(),
        });

    private void Save(DistributionRound round)
    {
        store.WriteRound(round);
        Remember(round);
    }

    private DistributionRound Update(string id, Func<DistributionRound, DistributionRound> change)
    {
        var updated = store.TransactRound(id, change);
        Remember(updated);
        return updated;
    }

    private void Remember(DistributionRound round)
    {
        lock (_cacheGate)
        {
            Load();
            if (_latest is null || string.CompareOrdinal(round.Id, _latest.Id) >= 0) _latest = round;
            if (Counts(round) && (_latestRecorded is null || string.CompareOrdinal(round.Id, _latestRecorded.Id) >= 0))
                _latestRecorded = round;
        }
    }

    /// <summary>
    /// A round whose terms the dispatch plan reads. A team round waiting for its member leaves the previous
    /// round's terms in place until it applies (AGT-5247).
    /// </summary>
    private static bool Counts(DistributionRound round) => round.Status != Skipped
        && !(round.MemberDeadline is not null && round.Status is Recording or AwaitingMember);

    /// <summary>The newest round and the newest round that was neither skipped nor waiting for its member.</summary>
    private (DistributionRound? Latest, DistributionRound? Recorded) Cached()
    {
        lock (_cacheGate)
        {
            Load();
            return (_latest, _latestRecorded);
        }
    }

    private void Load()
    {
        if (_latestLoaded) return;
        // Consecutive skips share one file, so the newest recorded round is among the newest few.
        var rounds = store.ReadRounds(50);
        _latest = rounds.FirstOrDefault();
        _latestRecorded = rounds.FirstOrDefault(Counts);
        _latestLoaded = true;
    }

    private static string NewId(DateTime now) => $"{now:yyyyMMdd'T'HHmmss'Z'}-{Guid.NewGuid():N}"[..29];

    private static DistributionWindowState State(DistributionWindow window) => new(window.Outlook.CliType,
        window.Outlook.SubscriptionKey, window.Outlook.WindowLabel, window.Outlook.ResetAt, window.State,
        window.EffectiveCeiling, window.MoveLimit);

    private static string? ProjectOf(DistributionAction action, DistributionRoundInput input) => action.Kind switch
    {
        "card-move" or "order" or "hold" => input.CardProjects.GetValueOrDefault(action.Subject),
        "step-move" => action.Subject,
        _ => input.FeedProject,
    };

    /// <summary>The team member's input per allowed move: id, project, card title and the card's fit (AGT-5247).</summary>
    private static IReadOnlyList<DistributionMoveNote> Notes(IReadOnlyList<DistributionAction> allowed, DistributionRoundInput input)
    {
        var fits = input.Facts.Cards.GroupBy(card => card.CardKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Fit, StringComparer.OrdinalIgnoreCase);
        return allowed.Select((action, index) =>
        {
            var card = action.Kind is "card-move" or "order" or "hold";
            var fit = card ? fits.GetValueOrDefault(action.Subject) : null;
            return new DistributionMoveNote(MonolithTransitionAdapter.DistributionMoveId(index), ProjectOf(action, input),
                card ? input.CardTitles?.GetValueOrDefault(action.Subject) : null, fit?.Fit,
                fit is null ? null : fit.RuleIds);
        }).ToArray();
    }

    private static IReadOnlyList<string> CardKeys(DistributionRound round) => round.ChosenMoves
        .Where(move => move.Action.Kind is "card-move" or "order" or "hold")
        .Select(move => move.Action.Subject).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string Summary(DistributionRound round)
    {
        var kinds = round.ChosenMoves.GroupBy(move => move.Action.Kind)
            .Select(group => $"{group.Count()} {group.Key}").ToArray();
        var applied = round.ChosenMoves.Count(move => move.IsApplied);
        var windows = string.Join(", ", round.Windows.Select(window =>
            $"{window.CliType} {window.WindowLabel} {window.State}"));
        return $"Mode {round.Mode}, rules {round.RuleRevision}, chosen by {round.Chooser}: "
            + $"{(kinds.Length == 0 ? "no moves" : string.Join(", ", kinds))}"
            + (round.Status == Applied || round.Applied ? $", {applied} applied" : "")
            + $"; {round.AllowedMoves.Count} allowed, {round.RefusedCandidates.Count} refused. Windows: {windows}.";
    }
}
