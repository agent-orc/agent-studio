using System.Globalization;
using AgentStudio.Runner;

namespace AgentStudio.Deploy;

/// <summary>AGT-5539: what a message says about a card and a backup, and how it stands in the activity feed.</summary>
internal static class StudioVersionMessagePolicy
{
    /// <summary>Texts for older versions are not needed any more.</summary>
    internal const int KeptSummaries = 20;

    /// <summary>Only a feature is news for the Owner. The message counts everything else as a repair.</summary>
    internal static StudioVersionMessageCardResponse Card(string title, string? text, string? taskType)
        => new(title, text, TaskTypes.Normalize(taskType) != TaskTypes.Feature);

    /// <summary>Null when the time cannot be read, because the message names it.</summary>
    internal static StudioVersionMessageBackupResponse? Backup(string? createdAt, string? verification)
        => DateTimeOffset.TryParse(createdAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? new(at, verification == "verified") : null;

    /// <summary>One text for each commit, newest last.</summary>
    internal static StudioVersionState WithSummary(StudioVersionState state, StudioVersionSummary summary)
        => state with
        {
            Summaries = [.. state.Summaries.Where(item => item.Commit != summary.Commit).TakeLast(KeptSummaries - 1), summary],
        };

    /// <summary>The first line is the summary, the rest the reason. Only a version that is live needs no attention.</summary>
    internal static OrchestratorLogEntry Entry(StudioVersionMessage message)
    {
        var lines = message.Text.Split('\n', 2);
        return new()
        {
            Ts = message.AtUtc.UtcDateTime,
            Kind = message.Event == "live" ? OrchestratorLogKinds.Observation : OrchestratorLogKinds.Alert,
            Topic = OrchestratorLogTopics.StudioVersion,
            Summary = lines[0].Trim(),
            Reasoning = lines.Length > 1 ? lines[1].Trim() : null,
            ReceiptId = message.Id,
        };
    }
}
