using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Shared;

public sealed record ScopedRoute(string Cli, string Model, string Thinking, string Pin);

public sealed record ReviewRouteCanary(Guid RequestId, ScopedRoute Route, DateTimeOffset ExpiresAt,
    string BaselineRevision, string? Status = null,
    string? AppliedRevision = null, ReviewRouteUsageReceipt? Usage = null, string? ClaimedAttempt = null,
    string? RunnerId = null);

public sealed record ReviewRouteUsageReceipt(string AttemptId, string StepId, string RequestedCli,
    string RequestedModel, string ObservedCli, IReadOnlyList<ReviewModelUsageDto> ObservedModels, bool Succeeded);
