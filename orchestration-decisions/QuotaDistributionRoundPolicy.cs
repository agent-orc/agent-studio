using AgentStudio.Cli;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>The workspace setting <c>quotaDistribution.mode</c> (AGT-5246, QD-D8 option B).</summary>
public static class QuotaDistributionModes
{
    public const string Off = "off";
    public const string Shadow = "shadow";
    public const string Rules = "rules";
    public const string Team = "team";

    public static readonly IReadOnlyList<string> All = [Off, Shadow, Rules, Team];

    public static bool IsValid(string? mode) => mode is Off or Shadow or Rules or Team;
}

/// <summary>
/// The plan of one distribution round. <paramref name="Record"/> is false for a round that writes
/// no decision record; <paramref name="SkipReason"/> then says why. <paramref name="Chooser"/>
/// names who chose <paramref name="Chosen"/> within the allowed moves. <paramref name="AwaitMember"/>
/// is true when a team member chooses within the allowed moves before the round applies (AGT-5247).
/// </summary>
public sealed record DistributionRoundPlan(bool Record, bool Apply, string? SkipReason,
    IReadOnlyList<DistributionAction> Chosen, string Chooser, bool AwaitMember = false);

/// <summary>One move of a team member's <c>distribution.plan</c>: an allowed move id and a one-sentence reason.</summary>
public sealed record DistributionPlanMove(string MoveId, string Reason);

/// <summary>An accepted move of a member plan with the allowed action its id names.</summary>
public sealed record DistributionChosenMove(string MoveId, DistributionAction Action, string Reason);

/// <summary>
/// The check of a member plan (AGT-5247). <paramref name="Refusal"/> is null when the plan is accepted;
/// <paramref name="Chosen"/> then holds the moves in the member's order. <paramref name="RejectedIds"/>
/// names the ids outside the round's allowed set.
/// </summary>
public sealed record DistributionMemberPlanCheck(string? Refusal, IReadOnlyList<DistributionChosenMove> Chosen,
    IReadOnlyList<string> RejectedIds);

/// <summary>
/// An operator event of an outlook state change for one provider window. <paramref name="Key"/>
/// identifies the occurrence; <paramref name="EmittedAt"/> is when it was first reported.
/// </summary>
public sealed record DistributionWindowSignal(string Type, string CliType, string? SubscriptionKey,
    string WindowLabel, DateTime? ResetAt, string State, DateTime EmittedAt, string Key);

/// <summary>
/// The workspace mode and the latest recorded round of a project: its id, whether its moves were
/// applied, whether it was undone, and its chosen actions for the project.
/// </summary>
public sealed record DistributionRoundTermsFacts(string? Mode, string? RoundId, bool Applied, bool Undone,
    IReadOnlyList<DistributionAction> Chosen, DateTime NowUtc);

/// <summary>
/// AGT-5246, QD-D1 option C and QD-D8 option B. Decides whether a round runs and records, what it
/// applies in each mode, which outlook state changes raise an operator event, and which order hints
/// and holds the dispatch plan reads from the latest applied round.
/// </summary>
public static class QuotaDistributionRoundPolicy
{
    public const string RuleRevision = "quota-distribution-rules.2026.12.1";
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan SignalSpacing = TimeSpan.FromHours(1);

    public const string ResetHeadroom = "quota.reset-headroom";
    public const string NearLimit = "quota.near-limit";
    public const string SingleProvider = "single-provider";
    public const string RulesChooser = "rules";
    /// <summary>Team mode when no team member chose in time (AGT-5247): the rules apply their default plan.</summary>
    public const string RulesDefaultChooser = "rules-default";
    /// <summary>The fallback reason of a team round whose member did not propose within <see cref="MemberWait"/>.</summary>
    public const string MemberTimeout = "member-timeout";
    /// <summary>A team round whose mode changed away from <c>team</c> while it waited ends without applying.</summary>
    public const string ModeChanged = "mode-changed";
    /// <summary>How long a team round waits for the member's <c>distribution.plan</c> (AGT-5247).</summary>
    public static readonly TimeSpan MemberWait = TimeSpan.FromMinutes(10);
    public const int MaxReasonLength = 300;
    public const string RoundMismatch = "round-mismatch";
    public const string MoveNotAllowed = "move-not-allowed";
    public const string MoveDuplicate = "move-duplicate";
    public const string ReasonInvalid = "reason-invalid";

    public static DistributionRoundPlan Plan(string? mode, DistributionDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (!QuotaDistributionModes.IsValid(mode) || mode == QuotaDistributionModes.Off)
            return new(false, false, QuotaDistributionModes.Off, [], RulesChooser);
        if (decision.RefusedCandidates.Any(refusal => refusal.Kind == "round" && refusal.Reason == SingleProvider))
            return new(false, false, SingleProvider, [], RulesChooser);
        return mode switch
        {
            QuotaDistributionModes.Shadow => new(true, false, null, decision.DefaultPlan, RulesChooser),
            // A team member chooses within the allowed moves; without any there is nothing to choose.
            QuotaDistributionModes.Team => new(true, true, null, decision.DefaultPlan, RulesDefaultChooser,
                AwaitMember: decision.AllowedMoves.Count > 0),
            _ => new(true, true, null, decision.DefaultPlan, RulesChooser),
        };
    }

    /// <summary>The id of the allowed move at <paramref name="index"/>, stable for the round that stored the list.</summary>
    public static string MoveId(int index) => $"m{index + 1}";

    /// <summary>The allowed move id of <paramref name="action"/>, or null when it is not one of <paramref name="allowed"/>.</summary>
    public static string? MoveId(IReadOnlyList<DistributionAction> allowed, DistributionAction action)
    {
        for (var index = 0; index < allowed.Count; index++)
            if (allowed[index] == action) return MoveId(index);
        return null;
    }

    /// <summary>
    /// AGT-5247: checks a team member's <c>distribution.plan</c> against the round it names. Every move id
    /// must name one of the round's allowed moves, once, with a reason of one line and at most
    /// <see cref="MaxReasonLength"/> characters. An empty plan is a valid choice of no moves.
    /// </summary>
    public static DistributionMemberPlanCheck CheckMemberPlan(string roundId, IReadOnlyList<DistributionAction> allowed,
        string? proposedRoundId, IReadOnlyList<DistributionPlanMove?>? moves)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        if (proposedRoundId != roundId || moves is null) return new(RoundMismatch, [], []);
        var unknown = moves.Select(move => move?.MoveId).OfType<string>()
            .Where(id => Index(id) is not { } index || index >= allowed.Count).Distinct(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0 || moves.Any(move => move?.MoveId is null)) return new(MoveNotAllowed, [], unknown);
        if (moves.Select(move => move!.MoveId).Distinct(StringComparer.Ordinal).Count() != moves.Count)
            return new(MoveDuplicate, [], []);
        if (moves.Any(move => string.IsNullOrWhiteSpace(move!.Reason) || move.Reason.Length > MaxReasonLength
                || move.Reason.Contains('\n') || move.Reason.Contains('\r')))
            return new(ReasonInvalid, [], []);
        return new(null, moves.Select(move => new DistributionChosenMove(move!.MoveId, allowed[Index(move.MoveId)!.Value],
            move.Reason.Trim())).ToArray(), []);

        static int? Index(string id) => id.Length > 1 && id[0] == 'm'
            && int.TryParse(id.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
            && number >= 1 && id == MoveId(number - 1) ? number - 1 : null;
    }

    /// <summary>True once a round waiting for its member has passed its deadline.</summary>
    public static bool MemberTimedOut(DateTime? deadline, DateTime now) => deadline is { } at && now >= at;

    /// <summary>
    /// A round is due after the interval or at once when a new operator event was raised. No round starts
    /// while an earlier team round still waits for its member (AGT-5247).
    /// </summary>
    public static bool Due(DateTime? lastRoundAt, DateTime now, bool signalled, bool awaitingMember = false) =>
        !awaitingMember && (signalled || lastRoundAt is not { } last || now - last >= Interval || now < last);

    /// <summary>
    /// The current signals. A window in its reset tail raises <see cref="ResetHeadroom"/>; a window near
    /// or at its limit raises <see cref="NearLimit"/>. An occurrence stays current while its state holds
    /// and for at least <see cref="SignalSpacing"/> after it was raised, so one provider window raises at
    /// most one event per hour. The key carries the hour it was raised in, so a restart within that
    /// hour reproduces the published key.
    /// </summary>
    public static IReadOnlyList<DistributionWindowSignal> Signals(IReadOnlyList<DistributionWindow> windows,
        IReadOnlyList<DistributionWindowSignal> previous, DateTime now)
    {
        var result = new List<DistributionWindowSignal>();
        var seen = new HashSet<(string, string?, string)>();
        foreach (var window in windows)
        {
            var outlook = window.Outlook;
            var identity = (outlook.CliType, outlook.SubscriptionKey, outlook.WindowLabel);
            if (!seen.Add(identity)) continue;
            var type = window.State switch
            {
                "use-before-reset" => ResetHeadroom,
                "near-limit" or "blocked" => NearLimit,
                _ => null,
            };
            var prior = previous.FirstOrDefault(signal => Same(signal, identity));
            if (prior is not null && (prior.Type == type || now < prior.EmittedAt + SignalSpacing))
            {
                result.Add(prior);
                continue;
            }
            if (type is null) continue;
            var hour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
            result.Add(new(type, outlook.CliType, outlook.SubscriptionKey, outlook.WindowLabel, outlook.ResetAt,
                window.State, now, $"{type}|{outlook.CliType}|{outlook.SubscriptionKey}|{outlook.WindowLabel}|{hour:yyyy-MM-ddTHH}"));
        }
        // A window without a reading keeps its signal until the spacing has passed.
        result.AddRange(previous.Where(signal => !seen.Contains((signal.CliType, signal.SubscriptionKey, signal.WindowLabel))
            && now < signal.EmittedAt + SignalSpacing));
        return result;
    }

    /// <summary>
    /// The quota order hints and holds of the latest recorded round. Only an applied round that was not
    /// undone contributes, and only while the mode applies rounds; a later shadow round, switching the
    /// mode to <c>shadow</c> or <c>off</c>, an undo or the window's reset ends them.
    /// </summary>
    public static (IReadOnlyList<QuotaOrderHint> Hints, IReadOnlyList<QuotaHold> Holds) DispatchTerms(
        DistributionRoundTermsFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.Mode is not (QuotaDistributionModes.Rules or QuotaDistributionModes.Team)
            || facts.RoundId is null || !facts.Applied || facts.Undone) return ([], []);
        var live = facts.Chosen.Where(action => action.Until > facts.NowUtc
            && action.Window.ResetAt is { } reset && reset > facts.NowUtc).ToArray();
        return (live.Where(action => action.Kind == "order")
                .Select(action => new QuotaOrderHint(action.Subject, action.Window, action.Reason, Utc(action.Until))).ToArray(),
            live.Where(action => action.Kind == "hold")
                .Select(action => new QuotaHold(action.Subject, action.Window, Utc(action.Until), facts.RoundId)).ToArray());
    }

    private static bool Same(DistributionWindowSignal signal, (string CliType, string? SubscriptionKey, string WindowLabel) identity) =>
        signal.CliType == identity.CliType && signal.SubscriptionKey == identity.SubscriptionKey
        && signal.WindowLabel == identity.WindowLabel;

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
