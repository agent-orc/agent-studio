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
/// names who chose <paramref name="Chosen"/> within the allowed moves.
/// </summary>
public sealed record DistributionRoundPlan(bool Record, bool Apply, string? SkipReason,
    IReadOnlyList<DistributionAction> Chosen, string Chooser);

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
    /// <summary>Team mode before a team member chooses (AGT-5247): the rules apply their default plan.</summary>
    public const string RulesDefaultChooser = "rules-default";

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
            QuotaDistributionModes.Team => new(true, true, null, decision.DefaultPlan, RulesDefaultChooser),
            _ => new(true, true, null, decision.DefaultPlan, RulesChooser),
        };
    }

    /// <summary>A round is due after the interval or at once when a new operator event was raised.</summary>
    public static bool Due(DateTime? lastRoundAt, DateTime now, bool signalled) =>
        signalled || lastRoundAt is not { } last || now - last >= Interval || now < last;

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
