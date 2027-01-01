using System.Globalization;
using AgentStudio.DecisionRecords;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-4980: what the Organisation department does with its team's change records in each run
/// (owner decisions E58, E59). A change event gets the expected effect once the change has a
/// measured area; a closed window gets the verdict; the outcome "worse" also gets an open revert
/// proposal addressed to whoever made the change. The department calls no model: it derives its
/// expectation from the kind of change and its changed fields. It holds no right to revert or to
/// change any watched object; only the addressee answers a proposal.
/// </summary>
internal sealed class OrganisationChangeWatch(StudioDecisionStore decisions, TeamMemberActivationStore activations)
{
    /// <summary>Handles the team's pending events. Returns the number of steps and proposals written.</summary>
    internal int Run(TeamScope scope, TeamMemberActivationV1 member, StudioDataSnapshot snapshot, DateTime now)
    {
        var team = StudioVersionIdentity.TeamId(scope);
        var definition = TeamDefinitionEditor.Definition(snapshot, scope);
        var members = definition?.Members.ToHashSet(StringComparer.Ordinal) ?? [];
        var author = member.InstanceId!;
        var written = 0;
        foreach (var watched in decisions.PendingWatchEvents(team, now - ChangeEffectService.Horizon))
        {
            if (decisions.Read(watched.DecisionId) is not { } record || StudioDecisionStore.Entry(record) is not { } entry)
            {
                decisions.FinishWatch(watched, team, "not-a-change");
                continue;
            }
            // The area comes from the measured effect; until the first measurement the event waits.
            if (decisions.Effect(record.Id) is not { } effect) continue;
            if (!InArea(effect.Area, team, members))
            {
                decisions.FinishWatch(watched, team, "outside-team");
                continue;
            }
            // The department watches the changes made while it is part of the team.
            if (entry.AtUtc < member.ActivatedAt)
            {
                decisions.FinishWatch(watched, team, "before-department");
                continue;
            }
            if (watched.Kind == StudioChangeWatch.ChangeEvent)
            {
                var expected = Expect(record, entry, effect, team, author, now);
                decisions.FinishWatch(watched, team, "expected", Step(StudioChangeWatch.ExpectedEffectKind, now, author,
                    expected.Reason) with { ExpectedEffect = expected });
                written++;
            }
            else if (watched.Kind == StudioChangeWatch.WindowClosedEvent && effect.Closed)
            {
                var expectation = record.Timeline.LastOrDefault(step => step.ExpectedEffect?.Team == team)?.ExpectedEffect;
                var verdict = Judge(effect, expectation, team, author, now);
                var proposal = verdict.Recommendation == StudioChangeRecommendations.Revert
                    ? Proposal(record, entry, effect, verdict, definition, scope, author, now) : null;
                decisions.FinishWatch(watched, team, verdict.Recommendation,
                    Step(StudioChangeWatch.VerdictKind, now, author, verdict.Reason, verdict.Recommendation) with { Verdict = verdict },
                    proposal);
                written += proposal is null ? 1 : 2;
            }
            else if (watched.Kind != StudioChangeWatch.WindowClosedEvent)
            {
                decisions.FinishWatch(watched, team, "unknown-event");
            }
        }
        written += ResolveReverted(team, now);
        return written;
    }

    /// <summary>A change belongs to the team when its area names the team or one of its members.</summary>
    internal static bool InArea(StudioEffectArea area, string team, IReadOnlySet<string> members) =>
        area.TeamIds.Contains(team, StringComparer.Ordinal) || area.TeamMemberIds.Any(members.Contains);

    /// <summary>
    /// The figures a change of this kind is meant to move. A deliberate change aims at better
    /// decisions; cost follows the weekly cost change of a team change and the changed fields of
    /// team member settings. Only figures the effect measures are named, so the verdict can compare.
    /// </summary>
    internal static StudioExpectedEffect Expect(StudioDecisionRecord record, StudioChangeEntry entry, StudioChangeEffect effect,
        string team, string author, DateTime now)
    {
        var figures = new List<StudioExpectedFigure>();
        var measured = effect.Figures.ToDictionary(figure => figure.Figure, StringComparer.Ordinal);
        void Add(string figure, string direction, string reason)
        {
            if (measured.TryGetValue(figure, out var known) && figures.All(item => item.Figure != figure))
                figures.Add(new(figure, known.Label, direction, reason));
        }
        var fields = entry.Change?.Diff.Fields ?? [];
        bool Changed(string word) => fields.Any(field => field.Contains(word, StringComparison.OrdinalIgnoreCase));
        if (effect.Area.Level == "team")
        {
            var cost = entry.WeeklyCostChangeUsd ?? 0;
            var action = record.Timeline[0].TeamChange?.Action;
            Add(TeamFigures.Cost, cost > 0 ? StudioEffectMovements.Worse : cost < 0 ? StudioEffectMovements.Better : "unchanged",
                cost == 0 ? "The change keeps the weekly cost of the team."
                    : string.Create(CultureInfo.InvariantCulture, $"The change moves the weekly cost of the team by USD {cost:0.##}."));
            switch (action)
            {
                case "hire":
                    Add(TeamFigures.Overrides, StudioEffectMovements.Better, "A new member brings expertise the team decides with.");
                    Add(TeamFigures.EffectP50, StudioEffectMovements.Better, "A new member adds capacity, so decisions take effect sooner.");
                    break;
                case "retire":
                    Add(TeamFigures.Overrides, "unchanged", "The remaining members keep deciding as before.");
                    break;
                default:
                    Add(TeamFigures.Overrides, StudioEffectMovements.Better, "A changed team definition aims at decisions the owner overrides less.");
                    Add(TeamFigures.EscalatedToOwner, StudioEffectMovements.Better, "Changed relations and rights aim at fewer escalations to the owner.");
                    break;
            }
        }
        else
        {
            Add(MemberFigures.Acceptance, StudioEffectMovements.Better, "A deliberate change aims at decisions the owner accepts.");
            Add(MemberFigures.Overrides, StudioEffectMovements.Better, "A deliberate change aims at fewer owner overrides.");
            if (effect.Area.ObjectKind == StudioVersionKinds.TeamMember && (Changed("model") || Changed("thinking")))
                Add(MemberFigures.CostPerRun, StudioEffectMovements.Worse, "A changed model or thinking level changes the cost of each run; the department expects it to rise.");
            else if (effect.Area.ObjectKind == StudioVersionKinds.TeamMember && Changed("budget"))
                Add(MemberFigures.CostPerRun, StudioEffectMovements.Better, "A changed budget aims at a lower cost per run.");
            else
                Add(MemberFigures.CostPerRun, "unchanged", "The change does not touch model, thinking level or budget.");
            Add(MemberFigures.LaterErrors, "unchanged", "The change should not cause later errors.");
        }
        var late = now - entry.AtUtc > StudioChangeWatch.LateExpectation;
        var reason = $"Expected after the {StudioChanges.Label(effect.Area.ObjectKind)} change"
            + (fields.Count > 0 ? $" of {string.Join(", ", fields.Take(5))}" : "")
            + $": {string.Join("; ", figures.Select(figure => $"{figure.Label} {Word(figure.Direction)}"))}."
            + (late ? " Expectation written after the change." : "");
        return new(team, author, figures, reason, now, late);
    }

    /// <summary>The verdict: outcome, each expected figure against its movement, the overlaps and one recommendation.</summary>
    internal static StudioChangeVerdict Judge(StudioChangeEffect effect, StudioExpectedEffect? expectation, string team,
        string author, DateTime now)
    {
        var outcome = effect.Outcome ?? StudioChangeOutcomes.NoVisibleEffect;
        var movements = effect.Figures.ToDictionary(figure => figure.Figure, StringComparer.Ordinal);
        var comparison = (expectation?.Figures ?? []).Select(figure =>
        {
            var movement = movements.GetValueOrDefault(figure.Figure)?.Movement ?? StudioEffectMovements.Unknown;
            var result = movement == StudioEffectMovements.Unknown ? "unknown"
                : figure.Direction == "unchanged" ? movement == StudioEffectMovements.WithinVariation ? "met" : "missed"
                    : movement == figure.Direction ? "met" : "missed";
            return new StudioVerdictComparison(figure.Figure, figure.Label, figure.Direction, movement, result);
        }).ToArray();
        var recommendation = outcome switch
        {
            StudioChangeOutcomes.Worse => StudioChangeRecommendations.Revert,
            StudioChangeOutcomes.NotAttributable => StudioChangeRecommendations.WatchLonger,
            _ when comparison.Length > 0 && comparison.All(item => item.Result == "unknown") => StudioChangeRecommendations.WatchLonger,
            _ => StudioChangeRecommendations.Keep,
        };
        var moved = effect.Figures.Where(figure => figure.Movement is StudioEffectMovements.Better or StudioEffectMovements.Worse)
            .Select(figure => $"{figure.Label} {figure.Movement}").ToArray();
        var others = effect.Overlaps.GroupBy(overlap => overlap.Kind)
            .Select(group => $"{group.Count().ToString(CultureInfo.InvariantCulture)} {OverlapWord(group.Key, group.Count())}")
            .ToArray();
        var reason = $"Outcome {OutcomeWord(outcome)}"
            + (moved.Length > 0 ? $" ({string.Join(", ", moved)})" : "") + ". "
            + (expectation is null ? "No expectation was written for this change. "
                : string.Create(CultureInfo.InvariantCulture,
                    $"Of {comparison.Length} expected figures {comparison.Count(item => item.Result == "met")} were met, {comparison.Count(item => item.Result == "missed")} missed and {comparison.Count(item => item.Result == "unknown")} not measurable. "))
            + (others.Length > 0 ? $"Also in the window: {string.Join(", ", others)}. " : "Nothing else changed in the window. ")
            + $"Recommendation: {RecommendationWord(recommendation)}.";
        return new(team, author, outcome, comparison, effect.Overlaps, recommendation, reason, now);
    }

    /// <summary>
    /// The open revert proposal (E59), addressed to the actor of the change: the team top when it
    /// made the change and still holds <c>team.edit</c>, the owner otherwise. Null when the change
    /// has no version to return to.
    /// </summary>
    private StudioDecisionWrite? Proposal(StudioDecisionRecord record, StudioChangeEntry entry, StudioChangeEffect effect,
        StudioChangeVerdict verdict, TeamDefinition? definition, TeamScope scope, string author, DateTime now)
    {
        var change = entry.Change;
        var teamChange = record.Timeline[0].TeamChange;
        var action = teamChange is not null ? StudioRevertActions.UndoTeamChange : StudioRevertActions.RestoreVersion;
        if (teamChange is null && change?.BeforeVersion is null) return null;
        var (addresseeKind, addressee) = Addressee(entry, definition, scope);
        var proposal = new StudioRevertProposal(record.Id, change?.ObjectKind ?? effect.Area.ObjectKind,
            change?.ObjectId ?? effect.Area.ObjectId, teamChange is null ? change!.BeforeVersion : teamChange.BeforeVersion,
            action, addresseeKind, addressee, verdict.Team, verdict.Outcome,
            effect.Figures.Where(figure => figure.Movement != StudioEffectMovements.Unknown).ToArray());
        var step = new StudioDecisionStep(StudioChangeWatch.RevertProposalKind, now, StudioDecisionStatuses.Open, null,
            verdict.Reason, [new("team-member", "team-member:" + author, StudioChangeRecommendations.Revert, now)])
            { RevertProposal = proposal };
        var memberIds = new[] { author, addresseeKind == StudioChangeActorKinds.TeamMember ? addressee["team-member:".Length..] : null }
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        // A member or instruction change names no project; its proposal belongs to the team's project.
        return new(StudioChangeWatch.RevertSource(record.Id), record.Project ?? scope.ProjectId, "Revert: " + record.Question,
            [new("revert", "Revert the change", action == StudioRevertActions.UndoTeamChange
                    ? "Undo the team change." : $"Make version {proposal.RestoreVersion} current again."),
                new("keep", "Keep the change")],
            new StudioDecisionPlaces { TeamMemberIds = memberIds }, step);
    }

    private (string Kind, string Identity) Addressee(StudioChangeEntry entry, TeamDefinition? definition, TeamScope scope)
    {
        if (entry.ActorKind == StudioChangeActorKinds.TeamMember && definition?.Top() is { } top
            && StudioDecisionContext.MemberKey(entry.Actor) is var key
            && (key == top || activations.FindByRecordKey(scope.WorkspaceId, key)?.InstanceId == top)
            && activations.FindInstance(scope.WorkspaceId, top) is { } holder && TeamAuthority.Holds(definition, holder, TeamAuthority.Edit))
            return (StudioChangeActorKinds.TeamMember, "team-member:" + top);
        return (StudioChangeActorKinds.Owner, entry.ActorKind == StudioChangeActorKinds.Owner ? entry.Actor : "owner");
    }

    /// <summary>
    /// A proposal whose change was undone or whose version is current again is decided as reverted:
    /// the addressee reverted through the change record or the object's own save.
    /// </summary>
    private int ResolveReverted(string team, DateTime now)
    {
        var resolved = 0;
        foreach (var record in decisions.RevertProposals())
        {
            if (record.Status != StudioDecisionStatuses.Open || record.Timeline[0].RevertProposal is not { } proposal
                || proposal.Team != team) continue;
            var reverted = proposal.Action == StudioRevertActions.UndoTeamChange
                ? decisions.Read(proposal.ChangeDecisionId) is { Status: StudioDecisionStatuses.Overridden, Choice: "undo" }
                : proposal.RestoreVersion is { } version && decisions.IsCurrentVersion(proposal.ObjectKind, proposal.ObjectId, version);
            if (!reverted) continue;
            var reason = proposal.Action == StudioRevertActions.UndoTeamChange
                ? "The team change was undone on its change record."
                : $"Version {proposal.RestoreVersion} is current again.";
            if (decisions.DecideRevert(record, StudioDecisionWriter.Step(StudioChangeWatch.RevertDecisionKind, now, "revert",
                    reason, StudioChangeActorKinds.Engine, StudioChangeActorKinds.Engine)))
                resolved++;
        }
        return resolved;
    }

    private static StudioDecisionStep Step(string kind, DateTime now, string author, string reason, string? choice = null) =>
        new(kind, now, StudioDecisionStatuses.Decided, choice, reason, [new("team-member", "team-member:" + author, choice ?? kind, now)]);

    private static string Word(string direction) => direction switch
    {
        StudioEffectMovements.Better => "better",
        StudioEffectMovements.Worse => "worse",
        _ => "unchanged",
    };

    internal static string OutcomeWord(string outcome) => outcome switch
    {
        StudioChangeOutcomes.NoVisibleEffect => "no visible effect",
        StudioChangeOutcomes.NotAttributable => "not attributable",
        _ => outcome,
    };

    internal static string RecommendationWord(string recommendation) => recommendation switch
    {
        StudioChangeRecommendations.WatchLonger => "watch longer",
        _ => recommendation,
    };

    private static string OverlapWord(string kind, int count) => (kind, count == 1) switch
    {
        ("change", true) => "other change",
        ("change", false) => "other changes",
        ("platform", true) => "platform deploy",
        ("platform", false) => "platform deploys",
        ("model", true) => "new model",
        ("model", false) => "new models",
        _ => kind,
    };
}
