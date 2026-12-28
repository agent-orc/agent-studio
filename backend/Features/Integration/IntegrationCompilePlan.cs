using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>Compile checks of the exact merge, narrowed by the repository's build scopes. Release gates keep their plans.</summary>
internal static class IntegrationCompilePlan
{
    internal const string TrainExecutor = "merge-into-develop-train-compile";

    internal static StagedVerifyPlan? TryPlan(string repository, BuildTestGateRequest request,
        VerifyPlan plan, IReadOnlyList<string>? paths)
    {
        if (!request.IntegrationPriority || request.RequiredTestLevel != TestExecutionLevels.CompileOnly) return null;
        var scope = BuildCommandScope.TrySelect(repository, plan, paths,
            path => File.Exists(Path.Combine(repository, path)));
        if (scope is null) return null;
        var selection = new StagedVerifyPlan(plan.Commands.Where(command => command.Kind == VerifyCommandKind.Build
            && scope.Builds.Contains(command.Command)).ToArray(), new TestSelectionAudit
        {
            Level = TestExecutionLevels.CompileOnly, Selector = "integration-build", DiffInput = paths!,
            Reasons = ["Repository integration build scope selects build and preparation commands for the exact merge diff."],
        }) { PreparationCommands = scope.PreparationCommands };
        return HostStartGateCheck.Apply(repository, plan, selection, paths);
    }
}
