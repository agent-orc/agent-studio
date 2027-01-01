using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ModelInvocationContext(
    string Kind, string? Workspace, string? Project, string? Task, string Correlation,
    string? Actor = null, string? ManifestId = null, string? ManifestRevision = null,
    string? TeamMember = null, string? Mode = null, string? SelectionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DecisionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Decider = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ModelInvocationUsage(
    long FinishedAtMs, string Outcome, bool ProcessStarted, OneShotTurnCoverage? Receipt,
    IReadOnlyList<OneShotResponseUsage> Responses, string ReceiptGranularity = "turn", bool Truncated = false);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ModelInvocationDelivery(string Id, string Runner, string Host, string Cli,
    string? Model, string? Thinking, string? PromptHash, ModelInvocationContext Context, ModelInvocationUsage Usage);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ClaimedModelInvocation(string Grant, ModelInvocationUsage Usage);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CodingModelInvocation(string Id, CodexCallLaunch Launch, string Cli,
    string? Model, string? Thinking, ModelInvocationUsage Usage, string? CardMode = null);
