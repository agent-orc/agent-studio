namespace AgentStudio.Operator;

internal sealed class OperatorServerCheckoutFactSource(ServerCheckoutFollower follower, AgentStudio.Pipeline.PipelineHealthService? health = null) : IOperatorDecisionFactSource
{
    public IReadOnlyList<string> Types { get; } = [OperatorDecisionTypes.ServerCheckoutBehind, OperatorDecisionTypes.ServerCheckoutDamaged];

    public IReadOnlyList<OperatorDecisionFact> Collect(DateTime nowUtc)
    {
        var damage = health?.ReadCheckoutDamageAlerts().ToArray() ?? [];
        return follower.Warnings().Where(warning => !damage.Any(item => item.Project == warning.Project)
            && !AgentStudio.Git.GitService.IsCheckoutDamage(warning.Reason)).Select(warning =>
        new OperatorDecisionFact(OperatorDecisionTypes.ServerCheckoutBehind,
            $"{OperatorDecisionTypes.ServerCheckoutBehind}|{warning.Repository}|{warning.Branch}",
            warning.Project, null, warning.Describe(nowUtc), warning.ObservedAt.UtcDateTime,
            [new("Git telemetry", "/api/admin/git-telemetry")], Title: "Server checkout cannot follow origin"))
        .Concat(follower.Warnings().Where(warning => !damage.Any(item => item.Project == warning.Project)
            && AgentStudio.Git.GitService.IsCheckoutDamage(warning.Reason)).Select(warning =>
                new OperatorDecisionFact(OperatorDecisionTypes.ServerCheckoutDamaged,
                    $"{OperatorDecisionTypes.ServerCheckoutDamaged}|{warning.Project}",
                    warning.Project, null, warning.Reason, warning.ObservedAt.UtcDateTime,
                    [new("Git telemetry", "/api/admin/git-telemetry")], Title: "Server checkout damaged")))
        .Concat(damage.Select(item => new OperatorDecisionFact(OperatorDecisionTypes.ServerCheckoutDamaged,
            $"{OperatorDecisionTypes.ServerCheckoutDamaged}|{item.Project}",
            item.Project, null, item.Alert.Detail, item.Alert.DetectedAtUtc,
            [new("Pipeline health", "/api/projects/" + Uri.EscapeDataString(item.Project) + "/pipeline-health")],
            Title: item.Alert.Summary))).ToArray();
    }
}
