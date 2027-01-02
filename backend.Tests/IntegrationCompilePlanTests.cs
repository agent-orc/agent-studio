using AgentStudio.Pipeline;
using AgentStudio.TestSupport;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

[Trait("Category", "Guard")]
public sealed class IntegrationCompilePlanTests
{
    [Theory]
    [InlineData("backend/Features/Deploy/Instance/InstanceDeployWorker.cs", true)]
    [InlineData("backend/Policies/task-policy.json", true)]
    [InlineData("frontend/src/app/app.ts", false)]
    public void Studio_integration_compile_selects_host_start_only_for_backend_code(string path, bool expected)
    {
        var root = RepositoryRoot.Find();
        var declared = VerifyCommandPlanner.Plan(root, null);
        var selected = IntegrationCompilePlan.TryPlan(root, Request(), declared, [path]);
        Assert.NotNull(selected);
        AssertHostStart(selected, expected);
        if (expected)
            Assert.Contains("--no-build", selected.Commands.Single(command => command.TestScope == HostStartGateCheck.Scope).Command);
    }

    [Theory]
    [InlineData(TestExecutionLevels.CompileOnly)]
    [InlineData(TestExecutionLevels.BuildOnly)]
    [InlineData(TestExecutionLevels.BatchPreCheck)]
    [InlineData(TestExecutionLevels.Continuous)]
    [InlineData(TestExecutionLevels.WorkPackage)]
    public void Scoped_gate_selects_host_start_for_backend_changes_in_each_mode(string level)
    {
        var root = RepositoryRoot.Find();
        var declared = VerifyCommandPlanner.Plan(root, null);
        var map = GeneratedTestProjectMap.Generate(root, declared);
        var path = "backend/Features/Deploy/Instance/InstanceDeployWorker.cs";
        var selected = DeterministicTestScope.Plan(root, declared, [path], null, null,
            "integration", level, map, new DotNetReferenceSelection());
        AssertHostStart(selected, true);
        AssertHostStart(DeterministicTestScope.Plan(root, declared, ["frontend/src/app/app.ts"], null, null,
            "integration", level, map), false);
        AssertHostStart(DeterministicTestScope.Plan(root, declared, ["docs/start/README.md"], null, null,
            "integration", level, map), false);
    }

    [Fact]
    public void Deferred_review_reference_selection_also_keeps_the_host_start_test()
    {
        var root = RepositoryRoot.Find();
        var declared = VerifyCommandPlanner.Plan(root, null);
        var path = "backend/Features/Deploy/Instance/InstanceDeployWorker.cs";
        var selected = TestSelectionPlanner.Plan(root, declared, [path], null,
            "remote-review", TestExecutionLevels.WorkPackage, new DotNetReferenceSelection());
        AssertHostStart(selected, true);
    }

    [Fact]
    public void Full_gate_keeps_the_declared_suite()
    {
        var root = RepositoryRoot.Find();
        var declared = VerifyCommandPlanner.Plan(root, null);
        var selected = DeterministicTestScope.Plan(root, declared,
            ["backend/Features/Deploy/Instance/InstanceDeployWorker.cs"], null, null, "integration", TestExecutionLevels.Full);
        AssertHostStart(selected, false);
        Assert.Equal(declared.Commands.Where(command => command.Kind == VerifyCommandKind.Test).Select(command => command.Command),
            selected.Commands.Where(command => command.Kind == VerifyCommandKind.Test).Select(command => command.Command));
    }

    private static void AssertHostStart(StagedVerifyPlan plan, bool expected)
    {
        const string reason = "host start test: backend code changed";
        var method = typeof(TaskArchiveEndpointTests).FullName + "."
            + nameof(TaskArchiveEndpointTests.Host_starts_with_instance_deploy_worker_without_task_repository);
        Assert.Equal(expected, plan.Audit.Reasons.Contains(reason));
        Assert.Equal(expected, plan.Audit.SelectedCommands.Any(command => command.Contains(method, StringComparison.Ordinal)));
        var commands = GuardFirstGatePlan.Apply(plan.Commands);
        var selected = commands.Where(command => command.Command.Contains(method, StringComparison.Ordinal)).ToArray();
        if (expected)
        {
            var command = Assert.Single(selected);
            Assert.Equal(reason, command.SelectionReason);
            Assert.True(command.BlocksWorkPackage);
            Assert.Contains("AgentStudio.Tests.TaskArchiveEndpointTests", plan.Audit.SelectedTestClasses);
        }
        else Assert.Empty(selected);
    }

    [Theory]
    [InlineData("frontend/src/app/app.ts", 1, "frontend")]
    [InlineData("backend/Features/Gates/RemoteGateWorker.cs", 2, "backend")]
    [InlineData("backend/OrchestratorApi.csproj", 2, "backend")]
    [InlineData("global.json", 2, "backend")]
    public void Compile_check_uses_only_the_changed_stack(string path, int commands, string stack)
    {
        using var fixture = new DefinitionFixture();
        var root = fixture.Root;
        var selected = IntegrationCompilePlan.TryPlan(root, Request(), VerifyCommandPlanner.Plan(root, null), [path]);
        Assert.NotNull(selected);
        Assert.Equal(commands, selected.Commands.Count);
        Assert.All(selected.PreparationCommands!, command => Assert.EndsWith(stack, command));
        Assert.All(selected.Commands, command => Assert.Equal(stack == "frontend",
            command.Command.Contains("npm-frontend", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(".agent-studio/project.yml")]
    [InlineData("scripts/check-release-build.sh")]
    [InlineData("unknown.txt")]
    public void Shared_or_unmapped_input_keeps_the_complete_declared_build(string path)
    {
        using var fixture = new DefinitionFixture();
        var root = fixture.Root;
        Assert.Null(IntegrationCompilePlan.TryPlan(root, Request(), VerifyCommandPlanner.Plan(root, null), [path]));
    }

    [Theory]
    [InlineData("backend/Features/Gates/RemoteGateWorker.cs", "docs/system/domains/pipeline.md", 2, "backend")]
    [InlineData("frontend/src/app/app.ts", "docs/a.md", 1, "frontend")]
    public void A_document_beside_code_selects_no_build(string code, string document, int builds, string stack)
    {
        using var fixture = new DefinitionFixture();
        var root = fixture.Root;
        fixture.Add(code, document);

        var selected = IntegrationCompilePlan.TryPlan(root, Request(), VerifyCommandPlanner.Plan(root, null), [document, code]);

        Assert.NotNull(selected);
        Assert.Equal(builds, selected.Commands.Count(command => command.Kind == VerifyCommandKind.Build));
        Assert.EndsWith(stack, Assert.Single(selected.PreparationCommands!));
    }

    [Theory]
    [InlineData("backend/a.cs", "docs/missing.md")]
    [InlineData("docs/a.md", "scripts/check-release-build.sh")]
    [InlineData("prompts/runtime/a.md", null)]
    [InlineData("docs/a.md", null)]
    public void A_deleted_document_a_script_a_prompt_or_documents_alone_keep_the_complete_build(string first, string? second)
    {
        using var fixture = new DefinitionFixture();
        var root = fixture.Root;
        string[] paths = second is null ? [first] : [first, second];
        fixture.Add(paths.Where(path => path != "docs/missing.md").ToArray());

        Assert.Null(IntegrationCompilePlan.TryPlan(root, Request(), VerifyCommandPlanner.Plan(root, null), paths));
    }

    [Fact]
    public void A_declared_documentation_row_keeps_its_own_build()
    {
        using var fixture = new DefinitionFixture();
        var root = fixture.Root;
        var definition = Path.Combine(root, ".agent-studio/project.yml");
        var yaml = File.ReadAllText(definition);
        var declared = yaml.Replace("frontend/, ", "frontend/, docs/, ", StringComparison.Ordinal);
        Assert.NotEqual(yaml, declared);
        File.WriteAllText(definition, declared);
        fixture.Add("docs/a.md");

        var selected = IntegrationCompilePlan.TryPlan(root, Request(), VerifyCommandPlanner.Plan(root, null), ["docs/a.md"]);

        Assert.EndsWith("frontend", Assert.Single(selected!.PreparationCommands!));
    }

    [Fact]
    public void Other_gate_requests_do_not_use_the_integration_plan()
    {
        using var fixture = new DefinitionFixture();
        var root = fixture.Root;
        var plan = VerifyCommandPlanner.Plan(root, null);
        Assert.Null(IntegrationCompilePlan.TryPlan(root, Request() with { IntegrationPriority = false }, plan, ["frontend/a.ts"]));
        Assert.Null(IntegrationCompilePlan.TryPlan(root, Request() with { RequiredTestLevel = TestExecutionLevels.Full }, plan, ["frontend/a.ts"]));
        var both = IntegrationCompilePlan.TryPlan(root, Request(), plan, ["frontend/a.ts", "runner/b.cs"]);
        Assert.Equal(3, both!.Commands.Count);
    }

    [Theory]
    [InlineData("frontend/a.ts")]
    [InlineData(".nvmrc")]
    [InlineData("scripts/npm-frontend.sh")]
    [InlineData("backend/a.cs")]
    [InlineData("gate-slots/MachineGateSlots.cs")]
    [InlineData("Directory.Build.props")]
    [InlineData("tools/SilentCatchAnalyzer/Analyzer.cs")]
    public void Absent_map_uses_the_same_scope_for_the_known_repository_layout(string path)
    {
        using var fixture = new DefinitionFixture();
        using var absent = new DefinitionFixture(includeMap: false, knownLayout: true);
        var root = absent.Root;
        Assert.Empty(ProjectDefinitionReader.ReadWorkspace(root).Definition!.IntegrationBuild);
        var expected = IntegrationCompilePlan.TryPlan(fixture.Root, Request(),
            VerifyCommandPlanner.Plan(fixture.Root, null), [path]);
        var actual = IntegrationCompilePlan.TryPlan(root, Request(), VerifyCommandPlanner.Plan(root, null), [path]);
        Assert.NotNull(actual);
        Assert.Equal(expected!.Commands, actual.Commands);
        Assert.Equal(expected.PreparationCommands, actual.PreparationCommands);
    }

    [Fact]
    public void Absent_map_preserves_selected_build_order_for_either_declaration()
    {
        using var fixture = new DefinitionFixture(includeMap: false, knownLayout: true);
        var root = fixture.Root;
        var path = Path.Combine(root, ".agent-studio/project.yml");
        const string solution = "dotnet build agent-taskboard.sln --no-restore";
        const string release = "bash scripts/check-release-build.sh";
        const string frontend = "bash scripts/npm-frontend.sh run build";
        var yaml = File.ReadAllText(path);
        foreach (var buildOrder in new[] { new[] { solution, release, frontend }, new[] { solution, frontend, release } })
        {
            File.WriteAllText(path, yaml.Replace($"    - {release}\n    - {frontend}",
                $"    - {buildOrder[1]}\n    - {buildOrder[2]}", StringComparison.Ordinal));
            var plan = VerifyCommandPlanner.Plan(root, null);
            Assert.Equal(buildOrder, plan.Commands.Select(command => command.Command));

            var backend = IntegrationCompilePlan.TryPlan(root, Request(), plan, ["backend/a.cs"]);
            Assert.NotNull(backend);
            Assert.Equal(new[] { solution, release }, backend.Commands.Where(command => command.Kind == VerifyCommandKind.Build)
                .Select(command => command.Command));
            var front = IntegrationCompilePlan.TryPlan(root, Request(), plan, ["frontend/a.ts"]);
            Assert.NotNull(front);
            Assert.Equal(frontend, Assert.Single(front.Commands).Command);
            var both = IntegrationCompilePlan.TryPlan(root, Request(), plan, ["frontend/a.ts", "backend/a.cs"]);
            Assert.NotNull(both);
            Assert.Equal(buildOrder, both.Commands.Where(command => command.Kind == VerifyCommandKind.Build)
                .Select(command => command.Command));
        }
    }

    [Fact]
    public void Absent_map_with_a_different_layout_or_build_keeps_the_full_build()
    {
        using var fixture = new DefinitionFixture(includeMap: false);
        var definition = Path.Combine(fixture.Root, ".agent-studio/project.yml");
        Assert.Null(IntegrationCompilePlan.TryPlan(fixture.Root, Request(),
            VerifyCommandPlanner.Plan(fixture.Root, null), ["frontend/a.ts"]));
        foreach (var file in new[] { "agent-taskboard.sln", "backend/OrchestratorApi.csproj", "frontend/package.json",
            ".nvmrc", "scripts/check-release-build.sh", "scripts/npm-frontend.sh", ".agent-studio/prepare-integration.sh" })
        {
            var target = Path.Combine(fixture.Root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, "");
        }
        File.WriteAllText(definition, File.ReadAllText(definition).Replace(
            "dotnet build agent-taskboard.sln --no-restore", "dotnet build other.sln"));
        Assert.Null(IntegrationCompilePlan.TryPlan(fixture.Root, Request(),
            VerifyCommandPlanner.Plan(fixture.Root, null), ["frontend/a.ts"]));
    }

    [Theory]
    [InlineData(".agent-studio/project.yml")]
    [InlineData("scripts/check-release-build.sh")]
    [InlineData("unknown.txt")]
    public void Absent_map_keeps_the_full_build_for_shared_inputs(string path)
    {
        using var fixture = new DefinitionFixture(includeMap: false, knownLayout: true);
        var root = fixture.Root;
        Assert.Null(IntegrationCompilePlan.TryPlan(root, Request(), VerifyCommandPlanner.Plan(root, null), [path]));
    }

    private sealed class DefinitionFixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "integration-plan-" + Guid.NewGuid().ToString("N"));

        internal DefinitionFixture(bool includeMap = true, bool knownLayout = false)
        {
            Directory.CreateDirectory(Path.Combine(Root, ".agent-studio"));
            var yaml = File.ReadAllText(Path.Combine(RepositoryRoot.Find(), "testdata/project-integration-build.project.yml"));
            if (!includeMap) yaml = yaml[..yaml.IndexOf("# Only merge", StringComparison.Ordinal)];
            File.WriteAllText(Path.Combine(Root, ".agent-studio/project.yml"), yaml);
            if (knownLayout)
                foreach (var file in new[] { "agent-taskboard.sln", "backend/OrchestratorApi.csproj", "frontend/package.json",
                    "scripts/check-release-build.sh", "scripts/npm-frontend.sh", ".agent-studio/prepare-integration.sh" })
                {
                    var target = Path.Combine(Root, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.WriteAllText(target, "");
                }
            foreach (var file in new[] { ".agent-studio/prepare", ".nvmrc", "global.json" })
                File.Copy(Path.Combine(RepositoryRoot.Find(), file), Path.Combine(Root, file));
            var read = ProjectDefinitionReader.ReadWorkspace(Root);
            Assert.True(read.IsValid, string.Join("; ", read.Issues.Select(issue => issue.Message)));
        }

        internal void Add(params string[] files)
        {
            foreach (var file in files)
            {
                var target = Path.Combine(Root, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllText(target, "");
            }
        }

        public void Dispose() => Directory.Delete(Root, true);
    }

    private static BuildTestGateRequest Request() => new("repo", new string('a', 40), "merge")
    { IntegrationPriority = true, RequiredTestLevel = TestExecutionLevels.CompileOnly };
}
