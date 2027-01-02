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
/// The run a round session belongs to. <paramref name="OverLimit"/> records manual approval to exceed weekly budgets;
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

/// <summary>Round sessions spend their member's weekly tokens without using a weekly session.</summary>
internal static class RoundOccurrence
{
    internal const string Daily = "round.daily";
    internal const string Manual = "round.manual";

    /// <summary>What a session is expected to use, before it has reported its tokens.</summary>
    internal const long SessionTokens = 13_500;
    /// <summary>The same for a session that may object to a colleague.</summary>
    internal const long ObjectionTokens = 3_500;
    /// <summary>A session that no host has taken this long after its start time does not start any more.</summary>
    internal static readonly TimeSpan StartWithin = TimeSpan.FromMinutes(20);

    internal const string WeeklyBudgetUsedUp = "weekly-budget-used-up";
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

    internal static long ExpectedTokens(RoundReference round) => round.Step is null ? SessionTokens : ObjectionTokens;

    /// <summary>Why a session that never started ends: no host took it, or the condition that held it back.</summary>
    internal static string UnstartedReason(TeamMemberOccurrenceReceipt receipt) => receipt.State == TeamMemberOccurrenceStates.Waiting
        && receipt.Reason is { } reason and not ("runner-slot-unavailable" or "team-member-occurrence-open"
            or "workspace-occurrences-full" or "ready-card-waiting" or "model-route-wait") ? reason : NoHost;
}
