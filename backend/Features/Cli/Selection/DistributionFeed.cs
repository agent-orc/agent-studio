using AgentStudio.Runner;
using AgentStudio.Tasks;

namespace AgentStudio.Cli;

/// <summary>
/// Writes the <c>distribution_step_move</c> and <c>distribution_allowance</c> operator feed
/// events of quota distribution (AGT-5244) into the project's feed, once per receipt.
/// </summary>
public sealed class DistributionFeed(TaskScannerService scanner, OrchestratorLog log)
{
    internal string? Project(string name) => scanner.GetWatchPaths()
        .FirstOrDefault(path => path.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Name;

    /// <summary>True once the event is in the feed; a replay of the same receipt adds nothing.</summary>
    internal bool Record(string project, string topic, string receipt, bool failure, DateTime at, string summary,
        string reasoning)
    {
        var watch = scanner.GetWatchPaths()
            .FirstOrDefault(path => path.Name.Equals(project, StringComparison.OrdinalIgnoreCase))?.Path;
        if (string.IsNullOrWhiteSpace(watch)) return false;
        var receiptId = $"{topic}:{receipt}";
        return log.Append(watch, new OrchestratorLogEntry
        {
            Ts = at,
            Kind = failure ? OrchestratorLogKinds.Alert : OrchestratorLogKinds.Action,
            Topic = topic,
            Summary = summary,
            Reasoning = reasoning,
            ReceiptId = receiptId,
        }, existing => existing.ReceiptId == receiptId);
    }
}
