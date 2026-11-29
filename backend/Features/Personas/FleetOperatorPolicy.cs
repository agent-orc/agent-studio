using AgentStudio.Operator;

namespace AgentStudio.Personas;

internal static class FleetOperatorPolicy
{
    internal const string RoleId = "fleet-operator";
    internal const string ReportTemplate = "fleet-operator-v1";
    internal const string DiagnosisTrigger = "fleet.case-unresolved";
    internal const string DispatchArea = "fleet.dispatch";
    internal const string Chains = "fleet.chains";
    internal const string Recovery = "fleet.recovery";
    internal const string Guardian = "fleet.guardian";
    internal const string Gates = "fleet.gates";
    internal const string DeployArea = "fleet.deploy";
    internal const string Pressure = "fleet.pressure";
    internal const string QuotaArea = "fleet.quota";
    internal const string Acceptance = "fleet.acceptance";
    internal const string Cursor = "fleet.cursor";

    internal static bool Is(PersonaActivationV1 activation)
        => activation.Descriptor.Report.Template == ReportTemplate;

    internal static bool Observes(PersonaActivationV1 activation)
        => Is(activation) && activation.State is PersonaStates.Active or PersonaStates.Shadow;

    internal static int InputLimit(bool investigation) => investigation ? 8_000 : 6_000;
    internal static int OutputLimit(bool investigation) => investigation ? 2_000 : 1_000;
    internal static int TokenEnvelope(bool investigation) => InputLimit(investigation) + OutputLimit(investigation);
    internal static string Model(bool investigation) => investigation ? "claude-opus-5" : "claude-sonnet-4-5";

    internal static string? EventArea(string type) => type switch
    {
        OperatorDecisionTypes.CapacityUnderused or OperatorDecisionTypes.OverlapStarved
            or OperatorDecisionTypes.ProgressIdleWithReady or OperatorDecisionTypes.OperatorApprovalPending
            or OperatorDecisionTypes.DecisionCardOpened => DispatchArea,
        OperatorDecisionTypes.EscalationOpened or OperatorDecisionTypes.PushBlocked
            or OperatorDecisionTypes.ReviewRetrySchedulerStalled => Recovery,
        OperatorDecisionTypes.BatchRed or OperatorDecisionTypes.BatchIsolating
            or OperatorDecisionTypes.EnvironmentIncidentOpen or OperatorDecisionTypes.PostMergeRedIncident => Guardian,
        OperatorDecisionTypes.BatchGateStuck or OperatorDecisionTypes.BatchRunningWithoutGate
            or OperatorDecisionTypes.BatchRecordUnreadable or OperatorDecisionTypes.PostMergeRunsMissing
            or OperatorDecisionTypes.GateHostUnreachable => Gates,
        OperatorDecisionTypes.DeployCompleted => DeployArea,
        OperatorDecisionTypes.HostDiskPressure or OperatorDecisionTypes.ReviewHostDrift => Pressure,
        OperatorDecisionTypes.QuotaExhausted or OperatorDecisionTypes.QuotaFallbackActive
            or OperatorDecisionTypes.HostModelUnavailable => QuotaArea,
        OperatorDecisionTypes.AcceptanceCandidateChanged or OperatorDecisionTypes.HumanReviewReady => Acceptance,
        _ => null,
    };
}
