using System.Globalization;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Cli;

/// <summary>Names the last quota reading and the last failed try when a provider has no current evidence.</summary>
internal static class QuotaRecoveryText
{
    public static string Facts(string cli, QuotaSnapshot? reading, QuotaSnapshot? failedTry, DateTime nowUtc)
    {
        var name = cli.ToLowerInvariant() switch
        {
            CliTypes.Claude => "Claude",
            CliTypes.Codex => "Codex",
            _ => cli,
        };
        var windows = reading?.Windows.Select(window =>
            new HostQuotaWindowDto(window.Label, window.UsedPct, window.ResetAt, window.ResetLabel)).ToArray() ?? [];
        var facts = reading is null
            ? $"There is no {name} quota reading yet."
            : $"The last {name} quota reading is from {Time(reading.FetchedAt, nowUtc)} ({HostQuotaText.Headline(windows)}).";
        if (failedTry?.ProbeFailedAt is not { } failedAt) return facts;
        var host = string.IsNullOrWhiteSpace(failedTry.ProbeFailedHostId) ? "" : $" on {failedTry.ProbeFailedHostId}";
        return $"{facts} The last try failed at {Time(failedAt, nowUtc)}{host}.";
    }

    private static string Time(DateTime at, DateTime nowUtc)
        => at.ToString(at.Date == nowUtc.Date ? "HH:mm" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
}
