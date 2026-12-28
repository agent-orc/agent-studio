using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Gates;

/// <summary>
/// The build commands that the repository's path scopes select for a diff.
/// The integration compile check and the fast review both call
/// <see cref="TrySelect"/>, so they agree on which build a path needs.
/// </summary>
internal sealed record BuildCommandScope(IReadOnlySet<string> Builds, IReadOnlyList<string> PreparationCommands)
{
    internal const string ReleaseCheck = "bash scripts/check-release-build.sh";
    internal const string OutOfScopeReason = "No changed path belongs to a scope that selects this build.";
    internal const string IntegrationReason = "The integration step runs this check for the same changed paths.";

    /// <summary>
    /// Null when the scopes cannot bound the diff; the caller then keeps every
    /// declared build. <paramref name="documentExists"/> answers for the tree
    /// under test, which is not always the checkout at <paramref name="repository"/>.
    /// </summary>
    internal static BuildCommandScope? TrySelect(string repository, VerifyPlan plan,
        IReadOnlyList<string>? paths, Func<string, bool> documentExists)
    {
        if (plan.Source != VerifyPlan.SourceProjectDefinition || paths is not { Count: > 0 }) return null;
        var read = ProjectDefinitionReader.ReadWorkspace(repository);
        if (!read.IsValid || read.Definition is not { } definition) return null;
        var rows = definition.IntegrationBuild.Count > 0
            ? definition.IntegrationBuild : RepositoryDefaults(repository, definition);
        if (rows.Count == 0) return null;
        if (rows.Any(row => row.Paths.Count == 0 || row.Paths.Any(path => string.IsNullOrWhiteSpace(path)
                || path.StartsWith('/') || path.Contains('\\') || path.Split('/').Contains(".."))
            || row.Build.Count == 0 || row.Build.Any(index => index < 0 || index >= definition.Commands.Build.Count)
            || row.Prepare.Count == 0)) return null;
        var selected = new List<ProjectTestSelectionArea>();
        foreach (var path in paths)
        {
            // Every path needs a repository-owned scope; unknown/shared inputs keep the full build.
            // A document outside every row selects no build. A deleted one keeps the full build,
            // because some documents are embedded in assemblies.
            var matches = rows.Where(row => row.Paths.Any(prefix => ProjectTestSelectionPolicy.Matches(path, prefix))).ToArray();
            if (matches.Length == 0 && !(DocsOnlyDeliveryPolicy.IsDocsPath(path) && documentExists(path))) return null;
            selected.AddRange(matches);
        }
        if (selected.Count == 0) return null;
        return new(selected.SelectMany(row => row.Build).Distinct()
                .Select(index => definition.Commands.Build[index]).ToHashSet(StringComparer.Ordinal),
            selected.SelectMany(row => row.Prepare).Distinct(StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// Narrows the final commands of a review. A <c>dotnet test --no-build</c>
    /// command reads the output of the solution build, so that build stays even
    /// when no changed path selects it. The Release check is left out only when
    /// <paramref name="integrationRunsReleaseCheck"/> confirms who runs it.
    /// </summary>
    internal (IReadOnlyList<VerifyCommand> Commands, IReadOnlyList<ReviewOmittedBuildDto> Omitted) ForReview(
        VerifyPlan declared, IReadOnlyList<VerifyCommand> commands, bool integrationRunsReleaseCheck)
    {
        var declaredBuilds = declared.Commands.Where(command => command.Kind == VerifyCommandKind.Build)
            .Select(command => command.Command).ToHashSet(StringComparer.Ordinal);
        var testsReadBuildOutput = commands.Any(command => command.Kind == VerifyCommandKind.Test
            && command.Command.Contains("dotnet test", StringComparison.Ordinal)
            && command.Command.Contains("--no-build", StringComparison.Ordinal));
        // A build behind a wrapper script cannot be told apart from an unrelated one.
        if (testsReadBuildOutput && !declaredBuilds.Any(IsDotNetBuild)) return (commands, []);

        var kept = new List<VerifyCommand>();
        var omitted = new List<ReviewOmittedBuildDto>();
        foreach (var command in commands)
        {
            var inScope = Builds.Contains(command.Command);
            if (command.Kind != VerifyCommandKind.Build || !declaredBuilds.Contains(command.Command)
                || (testsReadBuildOutput && IsDotNetBuild(command.Command))
                || (inScope && !(integrationRunsReleaseCheck && command.Command == ReleaseCheck)))
                kept.Add(command);
            else
                omitted.Add(new(command.Command, inScope ? IntegrationReason : OutOfScopeReason, RunsAtIntegration: inScope));
        }
        return (kept, omitted);
    }

    private static bool IsDotNetBuild(string command) => command.Contains("dotnet build", StringComparison.Ordinal);

    // Until every run host understands integrationBuild, this repository ships without the field.
    // Exact commands and owned entry points fence the default to the supported repository layout.
    private static IReadOnlyList<ProjectTestSelectionArea> RepositoryDefaults(string repository,
        ProjectExecutionDefinition definition)
    {
        string[] commands = ["dotnet build agent-taskboard.sln --no-restore",
            ReleaseCheck, "bash scripts/npm-frontend.sh run build"];
        string[] files = ["agent-taskboard.sln", "backend/OrchestratorApi.csproj", "frontend/package.json",
            ".nvmrc", "scripts/check-release-build.sh", "scripts/npm-frontend.sh", ".agent-studio/prepare-integration.sh"];
        var declared = definition.Commands.Build.ToArray();
        // Full gates may place the frontend build alongside solution
        // compilation. Resolve the same three known commands by identity so
        // the compile-only selection survives either repository ordering.
        if (declared.Length != commands.Length
            || !declared.ToHashSet(StringComparer.Ordinal).SetEquals(commands)
            || files.Any(file => !File.Exists(Path.Combine(repository, file)))) return [];
        var solutionIndex = Array.IndexOf(declared, commands[0]);
        var releaseIndex = Array.IndexOf(declared, commands[1]);
        var frontendIndex = Array.IndexOf(declared, commands[2]);
        return
        [
            new(["frontend/", ".nvmrc", "scripts/npm-frontend.sh"], [], [frontendIndex], [])
            { Prepare = ["bash .agent-studio/prepare-integration.sh frontend"] },
            new(["global.json", "NuGet.config", "Directory.Build.props", "Directory.Build.targets",
                "Directory.Packages.props", "agent-taskboard.sln", "backend/", "backend.Tests/", "runner/",
                "runner.Tests/", "task-server/", "task-server.Tests/", "contracts/", "orchestration-decisions/",
                "orchestrator-engine/", "orchestrator-engine.Tests/", "studio-bff/", "update-service/",
                "cli-hosting/", "gate-slots/", "testsupport/", "retention/", "retention.Tests/", "setup/", "setup.Tests/",
                "demo-replay-runner/", "demo-replay-runner.Tests/", "operations-server/", "operations-server.Tests/",
                "operations-agent/", "tools/SilentCatchAnalyzer/"], [], [solutionIndex, releaseIndex], [])
            { Prepare = ["bash .agent-studio/prepare-integration.sh backend"] },
        ];
    }
}
