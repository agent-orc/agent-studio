using System.Globalization;
using System.Text.Json;
using AgentStudio.MorningRound;

namespace AgentStudio.Tests;

/// <summary>
/// The figures of the board for the answers the round page reads. The recorded answers hold them to
/// <c>round-figures.ts</c>, and the answers of a running host hold the board route to them.
/// </summary>
internal static class MorningRoundPageFigures
{
    internal static RoundHeadline Questions(JsonElement answer, string projectId, RoundClock clock) => ChiefOfStaffBoard.OpenQuestions(new(
        [.. answer.GetProperty("items").EnumerateArray().Where(item => Text(item, "group") == "questions" && (Text(item, "project") ?? projectId) == projectId)
            .Select(item => new WaitingQuestion(Text(item, "subjectKey")!, Text(item, "title")!, Time(item, "waitingSince")!.Value, null))],
        answer.GetProperty("unread").GetInt32()), clock);

    internal static RoundHeadline Deploys(JsonElement succeeded, JsonElement failed, RoundClock clock)
    {
        IEnumerable<DeployRun> Runs(JsonElement page, bool good) => page.GetProperty("items").EnumerateArray().Select(run =>
            new DeployRun(Text(run, "environmentId")!, false, good, Time(run, "createdAtUtc")!.Value, null, Time(run, "finishedAtUtc"), null));
        return ReleaseManagerBoard.DeploysOfAWeek(new([.. Runs(succeeded, true), .. Runs(failed, false)]), clock);
    }

    internal static RoundHeadline Environments(JsonElement answer) => HostingBoard.SystemsRunning(new([.. answer.GetProperty("environments").EnumerateArray()
        .Select(row => new ObservedSystem(Text(row.GetProperty("environment"), "name")!,
            Object(row, "runtimeIncident") is { } incident && Text(incident, "endedAt") is null ? Text(incident, "kind")!
                : Object(row, "observed") is { } observed ? Text(observed, "state")! : "unknown"))]));

    internal static RoundHeadline Bugs(JsonElement answer) => QualityLeadBoard.OpenBugs(new([.. answer.GetProperty("days").EnumerateArray().Select(day =>
        new BugDay(DateOnly.Parse(Text(day, "date")!, CultureInfo.InvariantCulture), Count(day, "openBugCards"), Count(day, "bugCardsOpened")))]));

    internal static RoundHeadline Review(JsonElement answer)
    {
        var stage = answer.GetProperty("aggregates").EnumerateArray().Single(row => Text(row, "stage") == "reviewWait");
        return ReviewLeadBoard.MedianWait(new(stage.GetProperty("count").GetInt32(),
            Number(stage, "p50") is { } median ? TimeSpan.FromSeconds(median) : null, new Dictionary<string, TimeSpan>()));
    }

    /// <summary>The trusted subscriptions of the answer, through the selection the board uses.</summary>
    internal static RoundHeadline Quota(JsonElement answer, RoundClock clock)
    {
        var report = new QuotaReport
        {
            TtlSeconds = answer.GetProperty("clis")[0].GetProperty("ttlSeconds").GetInt32(),
            Snapshots = [.. answer.GetProperty("clis").EnumerateArray().Select(cli => new Shared.QuotaSnapshot
            {
                CliType = Text(cli, "cliId")!, SubscriptionKey = Text(cli, "subscriptionKey"), FetchedAt = Time(cli, "fetchedAt") ?? default,
                Suspicious = cli.GetProperty("suspicious").GetBoolean(), ProbeFailedAt = Time(cli, "probeFailedAt"),
                Windows = [.. cli.GetProperty("windows").EnumerateArray().Select(window => new QuotaWindow
                {
                    Label = Text(window, "label")!, UsedPct = Number(window, "usedPct"), ResetAt = Time(window, "resetAtUtc"),
                    ProjectionSuspiciousReason = Text(window, "suspiciousReason"),
                })],
            })],
        };
        return CostControllerBoard.WeekQuotaUsed(RoundQuotaSource.Quota(report, clock, (_, _) => []), clock);
    }

    internal static DateTime? Time(JsonElement item, string name) => Text(item, name) is { } text
        ? DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal) : null;

    private static string? Text(JsonElement item, string name) => Object(item, name) is { } value ? value.GetString() : null;
    private static double? Number(JsonElement item, string name) => Object(item, name) is { } value ? value.GetDouble() : null;
    private static int Count(JsonElement item, string name) => item.GetProperty(name).GetProperty("count").GetInt32();
    private static JsonElement? Object(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? value : null;
}
