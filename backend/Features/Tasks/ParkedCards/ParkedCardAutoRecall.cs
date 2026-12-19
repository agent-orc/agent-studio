using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>Card-local evidence and the rolling project budget for automatic recall.</summary>
internal sealed class ParkedCardAutoRecall(TimelineLog timeline, TaskScannerService scanner)
{
    internal const string Actor = "studio-recall";
    internal const string ConfigurationKey = "ParkedCards:AutoRecall";
    internal const string Dispatching = "dispatching";
    internal const string WouldSend = "would send";
    internal const string Sent = "sent";
    internal const string Saved = "saved";
    internal const string Failed = "failed";
    internal const int ProjectHourlyLimit = 5;

    internal static string Mode(IConfiguration? configuration)
        => (configuration?[ConfigurationKey] ?? StallInterventionModes.Act).Trim().ToLowerInvariant() switch
        {
            StallInterventionModes.Act => StallInterventionModes.Act,
            StallInterventionModes.Observe => StallInterventionModes.Observe,
            _ => StallInterventionModes.Off,
        };

    internal static string CauseKey(TaskInfo task, ParkedBlockerRecord record)
        => AiOperatorDecisionGateway.FactsSubjectKey(Actor, task.Id, new
        {
            record.ParkedAt,
            record.BlockerType,
            record.Condition.Kind,
            Parameters = record.Condition.Parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
        });

    internal static bool IsReceipt(TimelineEvent row)
        => row.Kind == TimelineEventKinds.StallInterventionRecorded && row.Actor == Actor;

    internal bool HasReceipt(TaskInfo task, string causeKey, string status)
        => timeline.ReadHistory(task.FolderPath, IsReceipt).Any(row =>
            row.Details?.GetValueOrDefault("subject") == causeKey
            && row.Details.GetValueOrDefault("status") == status);

    internal bool HasBudget(string project, DateTime now)
        => scanner.ScanAllAutomationJobsWithArchive()
            .Where(task => task.ProjectName == project)
            .SelectMany(task => timeline.ReadHistory(task.FolderPath, row =>
                IsReceipt(row) && row.Ts > now.AddHours(-1)
                && row.Details?.GetValueOrDefault("status") == Dispatching))
            .Take(ProjectHourlyLimit).Count() < ProjectHourlyLimit;

    internal static string RoundText(ParkedBlockerRecord record, ParkedBlockerEvaluation evaluation)
        => $"The recorded {record.Condition.Kind} condition was: {ConditionDescription(record).TrimEnd('.')}. "
            + $"The recall probe verified recovery at {evaluation.At:O}: {evaluation.Detail.TrimEnd('.')}. "
            + "Resume the card through its normal delivery and review path.";

    private static string ConditionDescription(ParkedBlockerRecord record)
        => string.IsNullOrWhiteSpace(record.Condition.Description) ? record.Reason : record.Condition.Description;

    internal void Record(TaskInfo task, string causeKey, string action, string status,
        ParkedBlockerRecord record, ParkedBlockerEvaluation evaluation, DateTime now, string? outcome = null)
    {
        var summary = $"Studio recall (A1), {status} {action}. {RoundText(record, evaluation)}";
        if (outcome is not null) summary += $" Outcome: {outcome}.";
        var entry = new TimelineEvent
        {
            Ts = now,
            Kind = TimelineEventKinds.StallInterventionRecorded,
            Actor = Actor,
            Summary = summary,
            Details = new()
            {
                ["subject"] = causeKey,
                ["action"] = action,
                ["autonomy"] = "A1",
                ["status"] = status,
                ["conditionKind"] = record.Condition.Kind,
                ["condition"] = ConditionDescription(record),
                ["probeEvidence"] = evaluation.Detail,
                ["probeAt"] = evaluation.At.ToString("O"),
            },
        };
        if (!timeline.Append(task.FolderPath, entry, row => IsReceipt(row)
            && row.Details?.GetValueOrDefault("subject") == causeKey
            && row.Details.GetValueOrDefault("status") == status))
            throw new IOException($"Could not record automatic recall for {task.TaskKey}.");
    }
}
