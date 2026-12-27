using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5527: the build scopes that the integration compile check and the fast review share.</summary>
public sealed class BuildCommandScopeTests : IDisposable
{
    private const string Solution = "dotnet build agent-taskboard.sln --no-restore";
    private const string Frontend = "bash scripts/npm-frontend.sh run build";
    private const string Release = BuildCommandScope.ReleaseCheck;
    private const string Guards = "dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter Category=Guard";
    private const string FrontendTest = "bash scripts/npm-frontend.sh run test:ci";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "build-command-scope-" + Guid.NewGuid().ToString("N"));

    public BuildCommandScopeTests()
    {
        foreach (var file in new[] { ".agent-studio/prepare", ".agent-studio/prepare-integration.sh", "agent-taskboard.sln",
            "backend/OrchestratorApi.csproj", "frontend/package.json", ".nvmrc", "scripts/check-release-build.sh", "scripts/npm-frontend.sh" })
            Write(file, "");
        WriteDefinition(Solution);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    // A backend change leaves the frontend build out and the Release check to integration.
    [InlineData("backend/a.cs", Guards, true, new[] { Solution }, new[] { Frontend }, new[] { Release })]
    // Without a confirmed integration run the Release check stays.
    [InlineData("backend/a.cs", Guards, false, new[] { Solution, Release }, new[] { Frontend }, new string[0])]
    // Guards read the output of the solution build.
    [InlineData("frontend/a.ts", Guards, true, new[] { Solution, Frontend }, new[] { Release }, new string[0])]
    [InlineData("frontend/a.ts", FrontendTest, true, new[] { Frontend }, new[] { Solution, Release }, new string[0])]
    public void Review_keeps_the_builds_its_paths_and_tests_need(string path, string test, bool integrationRunsRelease,
        string[] kept, string[] outOfScope, string[] leftToIntegration)
    {
        var declared = VerifyCommandPlanner.Plan(_root, null);
        var commands = declared.Commands.Where(command => command.Kind != VerifyCommandKind.Test || command.Command == test).ToArray();

        var (selected, omitted) = Select(path)!.ForReview(declared, commands, integrationRunsRelease);

        Assert.Equal([.. kept, test], selected.Select(command => command.Command));
        Assert.Equal(outOfScope.Select(command => new ReviewOmittedBuildDto(command, BuildCommandScope.OutOfScopeReason))
                .Concat(leftToIntegration.Select(command =>
                    new ReviewOmittedBuildDto(command, BuildCommandScope.IntegrationReason, RunsAtIntegration: true)))
                .OrderBy(build => build.Command, StringComparer.Ordinal),
            omitted.OrderBy(build => build.Command, StringComparer.Ordinal));
    }

    [Fact]
    public void Path_outside_every_scope_or_a_project_without_scopes_selects_nothing()
    {
        Assert.NotNull(Select("backend/a.cs"));
        Assert.Null(Select("backend/a.cs", "scripts/other.sh"));
        WriteDefinition("dotnet build other.sln");
        Assert.Null(Select("backend/a.cs"));
    }

    [Fact]
    public void Document_existence_comes_from_the_tree_under_test()
    {
        Assert.NotNull(Select(_ => true, "backend/a.cs", "docs/a.md"));
        Write("docs/a.md", "present in the checkout, deleted by the delivery");
        Assert.Null(Select(_ => false, "backend/a.cs", "docs/a.md"));
    }

    [Fact]
    public void Tests_that_read_a_build_hidden_in_a_script_keep_every_build()
    {
        VerifyCommand Command(VerifyCommandKind kind, string text) => new(VerifyEcosystem.Custom, kind, "", text);
        var declared = new VerifyPlan([Command(VerifyCommandKind.Build, "bash build-dotnet.sh"),
            Command(VerifyCommandKind.Build, Frontend), Command(VerifyCommandKind.Test, Guards)], VerifyPlan.SourceProjectDefinition);

        var (selected, omitted) = new BuildCommandScope(new HashSet<string> { Frontend }, [])
            .ForReview(declared, declared.Commands, integrationRunsReleaseCheck: true);

        Assert.Equal(declared.Commands, selected);
        Assert.Empty(omitted);
    }

    private BuildCommandScope? Select(params string[] paths) => Select(_ => false, paths);

    private BuildCommandScope? Select(Func<string, bool> documentExists, params string[] paths)
        => BuildCommandScope.TrySelect(_root, VerifyCommandPlanner.Plan(_root, null), paths, documentExists);

    private void WriteDefinition(string solutionBuild) => Write(".agent-studio/project.yml", $"""
        schemaVersion: 1
        stack: [custom]
        commands:
          prepare: .agent-studio/prepare
          build:
            - {solutionBuild}
            - {Frontend}
            - {Release}
          test:
            - {Guards}
            - {FrontendTest}
        """);

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
