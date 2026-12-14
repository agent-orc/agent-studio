namespace AgentStudio.Shared;

public sealed record BatchGateFormationOptions(
    bool Enabled = false, int CloseSize = 4, int MaximumSize = 8,
    int DeadlineMinutes = 15, int PressureSize = 2, int ReviewQueuePressure = 12,
    bool DocumentationOnly = true,
    string Scope = "documentation", string Planner = "threshold",
    int MinimumSize = 2, int LookAheadMinutes = 45,
    IReadOnlyList<string>? UrgentTags = null, string RiskPolicy = "balanced",
    string Overlap = "adjacent", string ReviewTestLevel = "work-package",
    int GateTimeoutMinutes = 150, BatchGateAdvisorOptions? Advisor = null,
    bool? PreCheckEnabled = null, string Calibration = "empirical",
    string Stacking = "off",
    int MaximumWaitMinutes = AgentStudio.OrchestrationDecisions.BatchGateStartPolicy.DefaultMaximumWaitMinutes,
    int FlightLeaseDeadlineMinutes = AgentStudio.OrchestrationDecisions.BatchGateStartPolicy.DefaultFlightLeaseDeadlineMinutes)
{
    public bool PreCheckFor(string project) => PreCheckEnabled
        ?? string.Equals(project, "Agent Studio", StringComparison.OrdinalIgnoreCase);
    public string EffectiveScope => !DocumentationOnly || Scope == "code" ? "code" : Scope;
    public IReadOnlyList<string> EffectiveUrgentTags => UrgentTags ?? ["urgent"];
    public string? InvalidField =>
        EffectiveScope is not ("documentation" or "code") ? "scope" :
        Planner is not ("threshold" or "look-ahead") ? "planner" :
        MinimumSize is < 1 or > 8 ? "minimumSize" :
        MaximumSize < MinimumSize || MaximumSize > 8 ? "maximumSize" :
        Planner == "threshold" && (CloseSize < 1 || CloseSize > MaximumSize) ? "closeSize" :
        DeadlineMinutes is < 1 or > 1440 ? "deadlineMinutes" :
        LookAheadMinutes is < 0 or > 1440 ? "lookAheadMinutes" :
        Planner == "threshold" && (PressureSize < 1 || PressureSize > CloseSize) ? "pressureSize" :
        ReviewQueuePressure < 1 ? "reviewQueuePressure" :
        RiskPolicy is not ("conservative" or "balanced" or "aggressive") ? "riskPolicy" :
        Calibration is not ("legacy" or "empirical") ? "calibration" :
        Stacking is not ("off" or "1") ? "stacking" :
        Overlap is not ("adjacent" or "separate") ? "overlap" :
        ReviewTestLevel is not ("work-package" or "build-only") ? "reviewTestLevel" :
        GateTimeoutMinutes is < 1 or > 360 ? "gateTimeoutMinutes" :
        MaximumWaitMinutes is < 1 or > 1440 ? "maximumWaitMinutes" :
        FlightLeaseDeadlineMinutes is < 1 or > 1440 ? "flightLeaseDeadlineMinutes" :
        UrgentTags is { Count: > 32 } || UrgentTags?.Any(tag => string.IsNullOrWhiteSpace(tag) || tag.Length > 64) == true ? "urgentTags" :
        (Advisor ?? new()).InvalidField;
    public bool IsValid => InvalidField is null;
}

public sealed record BatchGateAdvisorOptions(
    string Mode = "off", string CliType = "codex", string? Model = null,
    int TimeoutSeconds = 45)
{
    public string? InvalidField =>
        Mode is not ("off" or "advise" or "enforce") ? "advisor.mode" :
        CliType is not ("codex" or "claude") ? "advisor.cliType" :
        Model is { Length: > 100 } ? "advisor.model" :
        TimeoutSeconds is < 5 or > 300 ? "advisor.timeoutSeconds" : null;
}
