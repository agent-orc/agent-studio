namespace AgentStudio.Tokens;

/// <summary>Observed usage for one completed request. Input excludes cache reads and writes.</summary>
public sealed record TokenCallPricingRequest(
    string? Model, DateTime RespondedAt, DateTime? RequestStartedAt, string? ServiceTier,
    long? PromptTokens, long? Input, long? CacheRead, long? Output,
    long CacheWrite = 0, string? CacheWritePolicy = null, string? CacheWriteSemantics = null);
