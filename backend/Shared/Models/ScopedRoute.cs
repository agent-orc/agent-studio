using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Shared;

public sealed record ScopedRoute(string Cli, string Model, string Thinking, string Pin);

public sealed record ReviewRouteCanary(Guid RequestId, ScopedRoute Route, DateTimeOffset ExpiresAt,
    string BaselineRevision, string? Status = null,
    string? AppliedRevision = null, ReviewRouteUsageReceipt? Usage = null, string? ClaimedAttempt = null,
    string? RunnerId = null);

public sealed record ReviewRouteUsageReceipt(string AttemptId, string StepId, string RequestedCli,
    string RequestedModel, string ObservedCli, IReadOnlyList<ReviewModelUsageDto> ObservedModels, bool Succeeded);

/// <summary>
/// AGT-4746: one operator change of review step routes in one project, kept
/// so <c>routing undo</c> can restore the values it replaced. Each item holds
/// the step setting and step selection before the change and the step route
/// revision the change left; undo restores an item only while that revision
/// is still current, and puts back the step's revision token it replaced.
/// </summary>
public sealed record StepRouteChange(string Id, DateTimeOffset At, string Actor, ScopedRoute Route,
    IReadOnlyList<StepRouteChangeItem> Steps, string? Reason = null, DateTimeOffset? UndoneAt = null, string? UndoneBy = null);

public sealed record StepRouteChangeItem(string PipelineType, string StepId, PipelineStepSetting? BeforeSetting,
    ModelSelectionOverride? BeforeSelection, string AppliedRevision, Guid? BeforeToken = null);
