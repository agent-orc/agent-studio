using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>A bounded model turn. Selection and quota admission remain with Studio.</summary>
public sealed record OneShotJobRequest(string Cli, string Model, string Prompt,
    string? ThinkingLevel, int TimeoutSeconds, int MaxOutputBytes,
    IReadOnlyList<OneShotJobImage>? Images = null, int? ClaudeMaxOutputTokens = null,
    OneShotLedgerContext? Ledger = null, bool Heavy = false);

public sealed record OneShotJobImage(string Base64, string MediaType);

public sealed record OneShotJobDto(string JobId, string Status, string Capability,
    string? Text = null, string? Error = null, OneShotJobUsage? Usage = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cause = null);

public sealed record OneShotJobUsage(long InputTokens, long OutputTokens,
    long CacheReadTokens, long CacheCreationTokens, string? Model, int? ReasoningTokens = null);

public sealed record OneShotJobClaimRequest(string RunnerId, string InstanceId);
public sealed record OneShotJobWork(string JobId, string ClaimToken, OneShotJobRequest Request,
    bool CaptureUsage = false, string? UsageGrant = null);
public sealed record OneShotJobCapacityUpdate(string RunnerId, string InstanceId, string JobId, string ClaimToken,
    string? Reason);
public sealed record OneShotJobCompletion(string RunnerId, string InstanceId, string JobId, string ClaimToken,
    bool Success, string? Text, string? Error, OneShotJobUsage? Usage,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cause = null);

public static class OneShotJobErrors
{
    public const string TurnLimit = "One-shot reached the turn limit.";
    public const string OutputTokenLimit = "One-shot output reached the token limit.";
    public const string OutputByteLimit = "one-shot output exceeds the byte cap";
    public const string RawOutputByteLimit = "one-shot raw output exceeds the byte cap";
}

/// <summary>Attribution supplied by the Studio dispatcher. Task Server resolves canonical scope.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OneShotLedgerContext(string Step, string? Project, string? Task, string? CreationId,
    string? Template, string? Consumer, string? Workspace = null, string? Actor = null,
    string? CardClass = null, string? CardMode = null, ModelInvocationContext? Invocation = null);

/// <summary>Usage-only delivery. Reply text, prompt and stderr are excluded.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OneShotLedgerDelivery(string RunnerId, string InstanceId, string JobId, string ClaimToken,
    long FinishedAtMs, string Outcome, bool ProcessStarted, OneShotTurnCoverage? TurnUsage,
    IReadOnlyList<OneShotResponseUsage> Responses);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OneShotTurnCoverage(long? PromptTokens, long? FreshInput, long? CachedInput,
    long? CacheWrite, long? Output, long? Reasoning, string? Model);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OneShotResponseUsage(string Alias, string? Model, long? FreshInput, long? CachedInput,
    long? CacheWrite, long? Output, long? Reasoning = null, string? ServiceTier = null,
    string? CacheWritePolicy = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SingleRequest = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? PromptTokens = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? RequestStartedAtMs = null);

public sealed record OneShotLedgerAck(string Disposition);

public sealed record OneShotCallSource(string JobId, string RunnerId, string HostId, string Cli,
    string RequestedModel, string? RequestedThinkingLevel, string Step, string? Consumer, string Actor,
    string PromptHash, string? Template, string? CreationId, string Outcome, string? CardClass = null,
    string? CardMode = null, ModelInvocationContext? Invocation = null, ModelCallProvenance? CodingProvenance = null, bool Truncated = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ModelCallTrigger? DecisionTrigger = null);

public sealed record OneShotCoverageRow(string InvocationId, string? TaskId, string? Card, long FinishedAtMs,
    OneShotCallSource Source, string Granularity, OneShotTurnCoverage? TurnUsage, int ObservedResponses, int Quarantined);
