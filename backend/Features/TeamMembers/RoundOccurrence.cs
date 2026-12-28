using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.TeamMembers;

/// <summary>What a session does after the texts of a run are written (AGT-5547).</summary>
internal static class RoundSteps
{
    /// <summary>The member may object to one colleague.</summary>
    internal const string Objection = "objection";
    /// <summary>Nobody objected: the quality lead looks for the weakest proof.</summary>
    internal const string Proof = "proof";
}

/// <summary>
/// The run a round session belongs to. <paramref name="OverLimit"/> lets the run pass the token limit of the day;
/// <paramref name="Step"/> is null for a session that writes a text, else one of <see cref="RoundSteps"/>.
/// </summary>
internal sealed record RoundReference(string ProjectId, DateOnly Date, string RunId, bool OverLimit = false, string? Step = null)
{
    private const string Prefix = "round";
    private const string Over = "over";

    public override string ToString() => string.Join(':', new[] { Prefix, ProjectId,
        Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), RunId }.Concat(OverLimit ? [Over] : []).Concat(Step is null ? [] : [Step]));

    internal static RoundReference? Parse(string? text) => text?.Split(':') switch
    {
        [Prefix, { Length: > 0 } project, var date, { Length: > 0 } run, .. var rest]
            when rest is [] or [Over] or [RoundSteps.Objection or RoundSteps.Proof] or [Over, RoundSteps.Objection or RoundSteps.Proof]
            && DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            => new(project, day, run, rest is [Over, ..], rest is [.., not Over and var step] ? step : null),
        _ => null,
    };
}

/// <summary>
/// The sessions of the morning round (AGT-5544). They run outside the weekly allowance of their member and
/// within the pool of the workspace; <see cref="TokensPerDay"/> limits them per project and local day.
/// </summary>
internal static class RoundOccurrence
{
    internal const string Daily = "round.daily";
    internal const string Manual = "round.manual";

    /// <summary>The token limit of all runs of one project and day.</summary>
    internal const long TokensPerDay = 120_000;
    /// <summary>What a session is expected to use, before it has reported its tokens.</summary>
    internal const long SessionTokens = 13_500;
    /// <summary>The same for a session that may object to a colleague.</summary>
    internal const long ObjectionTokens = 3_500;
    /// <summary>A session that no host has taken this long after its start time does not start any more.</summary>
    internal static readonly TimeSpan StartWithin = TimeSpan.FromMinutes(20);

    internal const string LimitReason = "over-limit";
    internal const string NoHost = "no-host";
    internal const string SwitchedOff = "round-switched-off";
    internal const string TextRefused = "round-text-refused";
    internal const string ObjectionRefused = "round-objection-refused";
    /// <summary>The round has to be ready, so no objection starts any more.</summary>
    internal const string TimeOver = "round-time-over";

    internal static bool IsRound(string? cause) => cause is Daily or Manual;

    internal static bool IsRoundDay(DateOnly day, bool everyDay)
        => everyDay || day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    /// <summary>The start in UTC. When the clock skips the hour, the round starts at the first time after the gap.</summary>
    internal static DateTime StartAt(DateOnly day, TimeOnly start, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(start);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(15);
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    internal static DateTime StartsBefore(TeamMemberOccurrenceReceipt receipt) => receipt.WindowEndUtc + StartWithin;

    internal static RoundReference? Target(TeamMemberOccurrenceReceipt receipt) => IsRound(receipt.WakeCause)
        ? receipt.TriggerRefs.Select(RoundReference.Parse).FirstOrDefault(round => round is not null) : null;

    /// <summary>One session per member and run; a daily run is named after its day. Neither the time nor the member's version matters.</summary>
    internal static string Key(string workspaceId, string member, string cause, string reference) =>
        "round:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{workspaceId}|{member}|{cause}|{reference}")));

    internal static long TokensUsed(string projectId, DateOnly date, IEnumerable<TeamMemberOccurrenceReceipt> receipts)
        => Sessions(projectId, date, receipts).Sum(row => row.BudgetTokens);

    /// <summary>Whether one more session would pass the limit of the day; a started one counts with at least its expected tokens.</summary>
    internal static bool PassesLimit(RoundReference round, IEnumerable<TeamMemberOccurrenceReceipt> receipts) =>
        !round.OverLimit && ExpectedTokens(round) + Sessions(round.ProjectId, round.Date, receipts).Sum(row =>
            row.State is TeamMemberOccurrenceStates.Admitted or TeamMemberOccurrenceStates.Claimed
                ? Math.Max(row.BudgetTokens, ExpectedTokens(Target(row)!)) : row.BudgetTokens) > TokensPerDay;

    private static long ExpectedTokens(RoundReference round) => round.Step is null ? SessionTokens : ObjectionTokens;

    /// <summary>Why a session that never started ends: no host took it, or the condition that held it back.</summary>
    internal static string UnstartedReason(TeamMemberOccurrenceReceipt receipt) => receipt.State == TeamMemberOccurrenceStates.Waiting
        && receipt.Reason is { } reason and not ("runner-slot-unavailable" or "team-member-occurrence-open"
            or "workspace-occurrences-full" or "ready-card-waiting" or "model-route-wait") ? reason : NoHost;

    private static IEnumerable<TeamMemberOccurrenceReceipt> Sessions(string projectId, DateOnly date,
        IEnumerable<TeamMemberOccurrenceReceipt> receipts) =>
        receipts.Where(row => Target(row) is { } round && round.ProjectId == projectId && round.Date == date);
}
