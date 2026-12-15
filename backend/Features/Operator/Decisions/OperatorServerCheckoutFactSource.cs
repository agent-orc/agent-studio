namespace AgentStudio.Operator;

internal sealed class OperatorServerCheckoutFactSource(ServerCheckoutFollower follower) : IOperatorDecisionFactSource
{
    public IReadOnlyList<string> Types { get; } = [OperatorDecisionTypes.ServerCheckoutBehind];

    public IReadOnlyList<OperatorDecisionFact> Collect(DateTime nowUtc) => follower.Warnings().Select(warning =>
        new OperatorDecisionFact(OperatorDecisionTypes.ServerCheckoutBehind,
            $"{OperatorDecisionTypes.ServerCheckoutBehind}|{warning.Repository}|{warning.Branch}",
            warning.Project, null, warning.Describe(nowUtc), warning.ObservedAt.UtcDateTime,
            [new("Git telemetry", "/api/admin/git-telemetry")], Title: "Server checkout cannot follow origin")).ToArray();
}
