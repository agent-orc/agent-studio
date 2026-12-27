using System.Text.Json.Serialization;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts.RunnerWire;

namespace AgentStudio.Runner;

/// <summary>One journal or steering row of <c>GET /api/runner/orchestrator-feed</c>.</summary>
internal sealed record OrchestratorFeedRow(
    string? Project, string? WatchPath, DateTime Ts, string Kind, string Topic, string Summary, string? Reasoning,
    string? JobId) : IFeedRow
{
    public string? ParticipantId { get; init; }
    public OrchestratorTokenUsage? TokenUsage { get; init; }
    public OrchestratorIntervention? UserOverride { get; init; }
    public long? TestingUndoSequence { get; init; }
    public string? CommandId { get; init; }
    public string? AttemptId { get; init; }
    public string? IncidentId { get; init; }
    public string? SettlementId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Truncated { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TextId { get; init; }

    IFeedRow IFeedRow.Shortened(string summary, string? reasoning, string textId)
        => this with { Summary = summary, Reasoning = reasoning, Truncated = true, TextId = textId };

    /// <summary>A journal entry of a project, or of the workspace when <paramref name="project"/> is null.</summary>
    public static OrchestratorFeedRow From(string? project, string? watchPath, OrchestratorLogEntry entry)
        => new(project, watchPath, entry.Ts, entry.Kind, entry.Topic, entry.Summary, entry.Reasoning, entry.JobId)
        {
            ParticipantId = entry.ParticipantId,
            TokenUsage = entry.TokenUsage,
            UserOverride = entry.UserOverride,
            TestingUndoSequence = entry.TestingUndoSequence,
            AttemptId = project is null ? null : entry.ResultPush?.AttemptId,
            IncidentId = project is null ? null : entry.IncidentId,
        };

    /// <summary>
    /// Folds feedback facts into receipt rows. A route incident can join cards
    /// of several projects, so <paramref name="histories"/> must already be
    /// limited to what the reader may see: the counts are part of the text.
    /// Only the current unresolved generation is acute; a repeated route
    /// observation keeps one incident identity in the feed.
    /// </summary>
    public static IEnumerable<OrchestratorFeedRow> FromSteering(
        IEnumerable<(TaskInfo Task, SteeringHistory History)> histories)
        => histories
            .SelectMany(item => item.History.Facts.Select(fact => (item.Task, Fact: fact)))
            .GroupBy(item => item.Fact.IncidentId is { Length: > 0 } incident
                ? $"incident:{incident}" : $"{item.Task.TaskKey}:{item.Fact.Identity}")
            .Select(group =>
            {
                var (task, fact) = group.OrderByDescending(item => item.Fact.AtUtc).First();
                var incident = group.Key.StartsWith("incident:", StringComparison.Ordinal);
                var affected = group.Select(item => item.Fact.AttemptId).Where(id => id is not null).Distinct().Count();
                var unresolved = group.Count(item => item.Fact.State == "unresolved" && item.Fact.Current);
                var recovered = group.Count(item => item.Fact.State == "recovered");
                var quarantined = group.Count(item => item.Fact.State == "quarantined" && item.Fact.Current);
                return new OrchestratorFeedRow(task.ProjectName, task.WatchPath, fact.AtUtc,
                    // The current facts of a single receipt are counted above, so the counts decide for both forms.
                    unresolved > 0 || quarantined > 0 ? "alert" : "observation",
                    "steering-receipt",
                    incident ? $"Route incident: {affected} affected attempt(s)" : $"{fact.Kind}: {fact.State}",
                    incident
                        ? $"{unresolved} unresolved, {recovered} recovered, {quarantined} quarantined. {fact.Reason}"
                        : fact.Reason,
                    task.Id)
                {
                    CommandId = fact.CommandId,
                    AttemptId = fact.AttemptId,
                    IncidentId = fact.IncidentId,
                    SettlementId = fact.SettlementId,
                };
            });
}

/// <summary>A team change the owner reads in the workspace feed.</summary>
internal sealed record TeamChangeFeedRow(
    string? Project, DateTime Ts, string Kind, string Topic, string Summary, string? Reasoning, string DecisionId) : IFeedRow
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Truncated { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TextId { get; init; }

    IFeedRow IFeedRow.Shortened(string summary, string? reasoning, string textId)
        => this with { Summary = summary, Reasoning = reasoning, Truncated = true, TextId = textId };
}

/// <summary>Full text of one feed row, for a row the list marked <c>truncated</c>.</summary>
internal sealed record OrchestratorFeedEntryResponse(
    string? Project, DateTime Ts, string Topic, string Summary, string? Reasoning);
