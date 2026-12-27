using System.Text;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>
/// What the Quota steward reads about a team round waiting for it (AGT-5247): the provider windows with
/// their outlook and state, the allowed moves with card titles, fit and rule ids, and the ids of the
/// rule-only plan. <see cref="OmittedMoves"/> counts allowed moves left out to stay within the lease limit.
/// </summary>
public sealed record QuotaStewardRoundGround(string RoundId, string Mode, string RuleRevision, DateTime DeadlineUtc,
    IReadOnlyList<QuotaStewardWindowGround> Windows, IReadOnlyList<QuotaStewardMoveGround> AllowedMoves,
    IReadOnlyList<string> RulePlan, int OmittedMoves);

public sealed record QuotaStewardWindowGround(string Provider, string Window, string State, double? UsedPct,
    double? ProjectedAtResetPct, DateTime? ResetAtUtc, int Ceiling, int MoveLimit);

/// <summary>
/// One allowed move. <see cref="Window"/> is the provider window it acts for, <see cref="To"/> the target
/// provider of a card or step move, <see cref="Rule"/> the distribution rule that allowed it and
/// <see cref="FitRuleIds"/> the fit table rules behind the card's <see cref="Fit"/>.
/// </summary>
public sealed record QuotaStewardMoveGround(string MoveId, string Kind, string Subject, string? Project, string? Title,
    string? StepId, string Window, string? To, string Rule, DateTime UntilUtc, string? Fit, IReadOnlyList<string>? FitRuleIds);

/// <summary>
/// The member side of a team distribution round (AGT-5247): the run trigger a waiting round raises for the
/// Quota steward, the steward's grounds, and the hand-off of its <c>distribution.plan</c> to the team
/// decision coordinator.
/// </summary>
public sealed class QuotaStewardRounds
{
    /// <summary>
    /// The round's share of the 12,000-token member lease. The runner estimates two bytes per token, and
    /// the steward's other sources shrink to <see cref="SourceBytes"/> so the whole prompt stays inside it.
    /// </summary>
    internal const int MaxGroundBytes = 8_000;
    internal const int SourceBytes = 6_000;
    private const int MaxTitleChars = 80;

    internal const string Prompt = "When distributionRound is present, choose which of its allowedMoves the round applies, " +
        "in the order they should apply. Use the last points of a window before its reset and spare a provider near its limit. " +
        "Return distributionPlan as {\"roundId\":\"<distributionRound.roundId>\",\"moves\":[{\"moveId\":\"m1\",\"reason\":\"one sentence\"}]}. " +
        "Use only moveIds from allowedMoves; any other id rejects the whole plan. Give every move one plain sentence of reason. " +
        "An empty moves array applies no move. Never move claimed cards, hard pins or Owner routes, and never ask for a tier " +
        "increase or metered spend; refer a move outside the allowed set to the Owner as a decision request. " +
        "Without an answer the round applies its rulePlan after the deadline.\n";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Func<DistributionRoundService> _rounds;
    private readonly TeamDecisionCoordinator _coordinator;
    private readonly AccessSecurityStore _security;

    internal QuotaStewardRounds(Func<DistributionRoundService> rounds, TeamDecisionCoordinator coordinator,
        AccessSecurityStore security)
    {
        _rounds = rounds;
        _coordinator = coordinator;
        _security = security;
    }

    private static bool Chooses(TeamMemberActivationV1 activation) => QuotaStewardRole.Is(activation)
        && activation.State is TeamMemberStates.Active or TeamMemberStates.Shadow
        && activation.Operations.Contains(QuotaStewardRole.Apply, StringComparer.Ordinal);

    /// <summary>
    /// The run trigger of the team round waiting for this steward. The scheduler accepts a
    /// <c>manual.run</c> whatever the descriptor's triggers are; admission and budget still decide.
    /// </summary>
    internal TeamMemberTrigger? Trigger(TeamMemberActivationV1 activation)
    {
        if (!Chooses(activation) || _rounds().AwaitingRound() is not { } round) return null;
        return new(round.At, TeamMemberSchedulingService.ManualRunTrigger, TriggerPrefix(round.Id));
    }

    internal static string TriggerPrefix(string roundId) => QuotaStewardRole.TriggerPrefix + roundId;

    /// <summary>The grounds of the round this occurrence was triggered for, while it still waits.</summary>
    internal QuotaStewardRoundGround? Grounds(TeamMemberActivationV1 activation, IReadOnlyList<string> triggerRefs)
    {
        if (!Chooses(activation)) return null;
        var round = _rounds().AwaitingRound();
        return round is not null && triggerRefs.Contains(TriggerPrefix(round.Id), StringComparer.Ordinal) ? Ground(round) : null;
    }

    /// <summary>Builds the steward's view of a round within <see cref="MaxGroundBytes"/>.</summary>
    internal static QuotaStewardRoundGround Ground(DistributionRound round)
    {
        var windows = round.Windows.Select(window =>
        {
            var reading = round.Readings.FirstOrDefault(item => item.CliType == window.CliType
                && item.SubscriptionKey == window.SubscriptionKey && item.WindowLabel == window.WindowLabel);
            return new QuotaStewardWindowGround(window.CliType, window.WindowLabel, window.State, reading?.UsedPct,
                reading?.ProjectedAtResetPct, window.ResetAt, window.EffectiveCeiling, window.MoveLimit);
        }).ToArray();
        var notes = (round.MoveNotes ?? []).ToDictionary(note => note.MoveId, StringComparer.Ordinal);
        var moves = round.AllowedMoves.Select((action, index) =>
        {
            var id = AgentStudio.Runner.MonolithTransitionAdapter.DistributionMoveId(index);
            var note = notes.GetValueOrDefault(id);
            var title = note?.Title is { Length: > MaxTitleChars } text ? text[..MaxTitleChars] : note?.Title;
            return new QuotaStewardMoveGround(id, action.Kind, action.Subject, note?.Project, title, action.StepId,
                $"{action.Window.CliType} {action.Window.WindowLabel}".TrimEnd(), action.Target?.Route.CliType, action.Reason,
                action.Until, note?.Fit, note?.FitRuleIds);
        }).ToArray();
        var plan = (round.RulePlan ?? []).Select(move => move.AllowedId).OfType<string>().ToArray();
        var ground = new QuotaStewardRoundGround(round.Id, round.Mode, round.RuleRevision,
            round.MemberDeadline ?? round.At, windows, moves, plan, 0);
        // Keep the earliest moves; the rules list them in the order they would apply.
        var kept = moves.Length;
        while (kept > 0 && Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(ground, Json)) > MaxGroundBytes)
        {
            kept--;
            var shown = moves.Take(kept).Select(move => move.MoveId).ToHashSet(StringComparer.Ordinal);
            ground = ground with
            {
                AllowedMoves = moves[..kept], RulePlan = plan.Where(shown.Contains).ToArray(), OmittedMoves = moves.Length - kept,
            };
        }
        return ground;
    }

    /// <summary>
    /// The latest recorded rounds as report sources of the steward's area: who chose, how many of the allowed
    /// moves applied, and whether the rules fell back after a timeout.
    /// </summary>
    internal IReadOnlyList<TeamMemberGroundsSourceV1> Sources(TeamMemberActivationV1 activation)
    {
        if (!QuotaStewardRole.Is(activation) || !activation.Scope.Areas.Contains(QuotaStewardRole.Area, StringComparer.Ordinal))
            return [];
        return _rounds().Rounds(10).Where(round => round.Status != DistributionRoundStatus.Skipped).Select(round =>
            new TeamMemberGroundsSourceV1("distribution-round:" + round.Id, QuotaStewardRole.SourceKind, null, 100,
                $"Round {round.At:yyyy-MM-dd HH:mm}Z ({round.Mode}): {round.Status}, chosen by {round.Chooser}"
                + (round.FallbackReason is { } fallback ? $" after {fallback}" : "")
                + $"; {round.ChosenMoves.Count(move => move.IsApplied)} applied of {round.AllowedMoves.Count} allowed moves.",
                true, ObservedAtUtc: round.At) { Area = QuotaStewardRole.Area }).ToArray();
    }

    /// <summary>Rejects a plan when the occurrence was not given a round, or names another round.</summary>
    internal static string? Validate(TeamDistributionPlanProposal? plan, QuotaStewardRoundGround? ground) =>
        plan is null ? null
        : ground is null ? "distribution-plan-not-granted"
        : plan.RoundId != ground.RoundId || plan.Moves is null ? "distribution-plan-invalid"
        : null;

    /// <summary>
    /// Hands the steward's plan to the team decision coordinator. Returns the coordinator's refusal, or
    /// null when the round applied it. An occurrence inside the shadow period only records the plan.
    /// </summary>
    internal string? Propose(TeamMemberActivationV1 activation, string workspaceId, TeamDistributionPlanProposal plan,
        bool shadowPeriod)
    {
        if (_security.OperatorKillRequested
            || !_security.HasLiveTeamMemberGrant(workspaceId, activation.InstanceId ?? activation.TeamMemberId))
            return TeamDecisionCoordinator.DistributionPlanNotGranted;
        return _coordinator.ProposeDistributionPlan(activation, plan, shadowPeriod).Error;
    }
}
