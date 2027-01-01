using AgentStudio.Cli;

namespace AgentStudio.OrchestrationDecisions;

public sealed record DistributionFacts(
    IReadOnlyList<QuotaOutlookWindow> Windows,
    IReadOnlyList<DistributionCard> Cards,
    IReadOnlyList<DistributionReviewStep> ReviewSteps,
    IReadOnlyList<DistributionAction> ActiveMoves,
    DistributionLimits Limits,
    DateTime NowUtc);

public sealed record DistributionLimits(int MaxMoves, decimal OwnerCostCap = 0, decimal CostGuardFactor = 2m);

/// <summary>Resolved route attributes from the published catalogue and account binding.</summary>
public sealed record DistributionRoute(
    SelectionRoute Route, string? SubscriptionKey, int TierRank, int ThinkingRank,
    string CapabilityClass, decimal? PricePerMTok);

public sealed record DistributionEquivalent(
    DistributionRoute Target, bool HasFreshHost, bool Metered = false, decimal? EstimatedCost = null);

public sealed record DistributionCard(
    string CardKey, string Lane, bool Claimed, DistributionRoute StoredRoute,
    SelectionPinMode PinMode, string? LatestRouteChangedActor, ProviderFitResult Fit,
    IReadOnlyList<DistributionEquivalent> Equivalents, DateTime ReadyEntry,
    int PriorityClass = 0, bool OwnerOrderPinned = false, bool Urgent = false,
    bool Continuation = false, int HoldRenewals = 0);

public sealed record DistributionReviewStep(
    string Project, string PipelineType, string StepId, DistributionRoute Route,
    SelectionPinMode PinMode, IReadOnlyList<DistributionEquivalent> Equivalents);

public sealed record DistributionWindow(QuotaOutlookWindow Outlook, string State, int EffectiveCeiling, int MoveLimit);

/// <summary>Subject is the card key, or the project for a review step. Window identifies the exact account and reset.</summary>
public sealed record DistributionAction(
    string Kind, string Subject, string Reason, DateTime Until,
    QuotaOutlookWindow Window, DistributionRoute? Target = null,
    string? PipelineType = null, string? StepId = null, int? Rank = null,
    int? Ceiling = null, decimal EstimatedCost = 0);

public sealed record DistributionRefusal(
    string Kind, string Subject, string Reason, string? TargetProvider = null,
    string? PipelineType = null, string? StepId = null);

public sealed record DistributionDecision(
    IReadOnlyList<DistributionWindow> Windows, IReadOnlyList<DistributionAction> AllowedMoves,
    IReadOnlyList<DistributionRefusal> RefusedCandidates, IReadOnlyList<DistributionAction> DefaultPlan);
