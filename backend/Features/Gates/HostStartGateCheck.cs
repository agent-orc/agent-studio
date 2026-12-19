namespace AgentStudio.Gates;

/// <summary>One application-host startup test for scoped Studio backend verification.</summary>
internal static class HostStartGateCheck
{
    internal const string Project = "backend.Tests/Cross/OrchestratorApi.Cross.Tests.csproj";
    private const string LegacyProject = "backend.Tests/OrchestratorApi.Tests.csproj";
    internal const string TestClass = "AgentStudio.Tests.TaskArchiveEndpointTests";
    internal const string TestMethod = TestClass + ".Host_starts_with_instance_deploy_worker_without_task_repository";
    internal const string Reason = "host start test: backend code changed";
    internal const string Scope = "host-start";

    internal static StagedVerifyPlan Apply(string repository, VerifyPlan declared, StagedVerifyPlan selection,
        IReadOnlyList<string>? paths, IReadOnlyDictionary<string, string>? statuses = null)
    {
        if (selection.Audit.Level == TestExecutionLevels.Full || selection.Audit.FullSuiteRequired
            || selection.Audit.Reasons.Contains(Reason) || paths?.Any(TouchesBackend) != true
            || !File.Exists(Path.Combine(repository, "agent-taskboard.sln"))) return selection;

        var project = File.Exists(Path.Combine(repository, Project)) ? Project : LegacyProject;
        if (!File.Exists(Path.Combine(repository, project))) return selection;

        var built = DotNetBuiltProjects.Read(repository, declared with { Commands = selection.Commands });
        var invocation = DeterministicTestScope.DotNetProjectCommand(declared, built, project, [TestMethod]);
        if (invocation is null) return selection;
        var command = invocation with
        {
            Command = built.Builds(project) ? invocation.Command : invocation.Command.Replace(" --no-build", "", StringComparison.Ordinal),
            TestScope = Scope,
            BlocksWorkPackage = true,
            SelectionReason = Reason,
        };
        var commands = selection.Commands.ToList();
        var firstTest = commands.FindIndex(item => item.Kind == VerifyCommandKind.Test);
        commands.Insert(firstTest < 0 ? commands.Count : firstTest, command);
        return DeterministicTestScope.WithDigest(selection with
        {
            Commands = commands,
            Audit = selection.Audit with
            {
                SelectedCommands = [.. selection.Audit.SelectedCommands, TestSelectionPlanner.Describe(command)],
                SelectedTestClasses = selection.Audit.SelectedTestClasses.Append(TestClass).Distinct(StringComparer.Ordinal).ToArray(),
                Reasons = [.. selection.Audit.Reasons, Reason],
            },
        }, statuses);
    }

    private static bool TouchesBackend(string path)
    {
        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        return normalized.StartsWith("backend/", StringComparison.OrdinalIgnoreCase)
            && (normalized.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("backend/Policies/", StringComparison.OrdinalIgnoreCase));
    }
}
