using System.Text.Json.Serialization;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Runner;

/// <summary>
/// Read-only cross-project projection of durable owner activity: rows of the
/// timelines and of the Dossier decisions.
/// </summary>
public static class OwnerActivityProjection
{
    public sealed record Entry(
        string Project, string? WatchPath, DateTime Ts, string Kind,
        string Topic, string Summary, string? Reasoning, string? JobId,
        string? DossierId) : IFeedRow
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Truncated { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TextId { get; init; }

        IFeedRow IFeedRow.Shortened(string summary, string? reasoning, string textId)
            => this with { Summary = summary, Reasoning = reasoning, Truncated = true, TextId = textId };
    }

    public static IEnumerable<Entry> FromTimeline(TaskInfo task, IEnumerable<TimelineEvent> events)
    {
        foreach (var evt in events)
        {
                if (!TimelineActors.IsHuman(evt.Actor) && !TimelineActors.IsHuman(evt.DelegatedBy)
                    && !(evt.Kind == TimelineEventKinds.PromptCreated
                         && evt.Details?.GetValueOrDefault("creationSource") == "human"))
                    continue;
                // Cards written before the creation actor honoured createdBy
                // still carry the owner's id on a system-created card.
                if (evt.Kind == TimelineEventKinds.PromptCreated
                    && TimelineActors.ForAutomatedCreator(evt.Details?.GetValueOrDefault("createdBy")) is not null)
                    continue;
                var topic = evt.Kind switch
                {
                    TimelineEventKinds.LaneChanged => "lane-move",
                    TimelineEventKinds.OwnerMoveRefused => "refusal",
                    TimelineEventKinds.PromptCreated => "card-created",
                    TimelineEventKinds.DecisionDecided => "decision-card",
                    _ => null,
                };
                if (topic is null) continue;
                var displayKey = task.Key ?? task.Id;
                var summary = $"{displayKey}: {evt.Summary}";
                if (evt.Kind == TimelineEventKinds.PromptCreated)
                    summary = $"Created {displayKey}: {task.Title}";
                else if (evt.Kind == TimelineEventKinds.LaneChanged
                         && evt.Details?.GetValueOrDefault("to") == TaskStates.Completed)
                    summary = $"Accepted {displayKey}: {evt.Summary}";
                else if (evt.Kind == TimelineEventKinds.LaneChanged
                         && evt.Details?.GetValueOrDefault("to") == TaskStates.Ready
                         && evt.Details?.GetValueOrDefault("from") is TaskStates.HumanReview or TaskStates.Escalated)
                    summary = $"Reissued {displayKey}: {evt.Summary}";
                yield return new Entry(task.ProjectName, task.WatchPath, evt.Ts,
                    "owner_action", topic, summary,
                    evt.Details?.GetValueOrDefault("reason") ?? evt.Details?.GetValueOrDefault("rationale"),
                    task.Id, null);
        }
    }

    public static Entry? FromDossier(string project, WorkbenchListItem dossier)
    {
        var decision = dossier.Decision;
        var at = decision?.DecidedAt ?? decision?.ConfirmedAt;
        if (decision is null || string.IsNullOrWhiteSpace(at)
            || !DateTime.TryParse(at, null, System.Globalization.DateTimeStyles.RoundtripKind, out var ts))
            return null;
        var created = decision.SpawnedTaskKeys.Length == 0 ? ""
            : $"; created {string.Join(", ", decision.SpawnedTaskKeys)}";
        return new Entry(project, null, ts.ToUniversalTime(), "owner_action",
            "dossier-decision", $"Decided {dossier.Key ?? dossier.Id}: {decision.Outcome}{created}",
            decision.Reason, null, dossier.Id);
    }
}
