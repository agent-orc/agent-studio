using System.Diagnostics;
using System.Text.Json;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3310: <c>testing.perCard</c> on the Remote Review plan, derived from
/// <c>testing.strategy</c> since AGT-3965. Strict (full) and balanced T1 fallback
/// keep the full plan; fast fallback without a fixed inventory keeps routine tests; fast and balanced run
/// build, lint, the touched-area fast checks and the tests the generated
/// project map selects.
/// </summary>
[Trait("Category", "MachineBound")]
public sealed partial class PerCardReviewPlanTests : IDisposable
{
    private const string ResultRef = "refs/heads/agent-studio/results/task";
    private const string BackendTest =
        "dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter Category!=MachineBound";
    private const string FrontendUnit = "bash scripts/npm-frontend.sh run test:ci";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "per-card-plan-" + Guid.NewGuid().ToString("N"));
    private readonly string _repo;
    private readonly string _folder;
    private readonly ITestOutputHelper _output;

    public PerCardReviewPlanTests(ITestOutputHelper output)
    {
        _output = output;
        _repo = Path.Combine(_root, "repo");
        _folder = Path.Combine(_root, "task");
        Directory.CreateDirectory(_repo);
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "prompt.md"), "Change the backend.\n");
        Repository();
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public void Library_review_keeps_declared_or_discovered_tests_when_no_class_matches(
        bool dotNet, bool node, bool explicitTest)
    {
        Git("rm", "-r", ".");
        const string spec = "projects/library/src/conversation.component.spec.ts";
        const string source = "src/Library/Feature.cs";
        if (dotNet)
        {
            Write("Library.slnx", """
                <Solution><Project Path="src/Library/Library.csproj" />
                <Project Path="tests/Library.Tests/Library.Tests.csproj" /></Solution>
                """);
            Write("src/Library/Library.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write(source, "public sealed class Feature { }");
            Write("tests/Library.Tests/Library.Tests.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../../src/Library/Library.csproj" /></ItemGroup>
                </Project>
                """);
            Write("tests/Library.Tests/OtherTests.cs", "public sealed class OtherTests { [Fact] public void Runs() { } }");
        }
        if (node)
        {
            Write("package.json", """{"scripts":{"build":"ng build library","test":"vitest run"}}""");
            Write(spec, "it('renders conversation', () => expect(true).toBe(true));");
        }
        if (explicitTest)
        {
            Write(".agent-studio/prepare", "#!/bin/sh\nexit 0\n");
            Write(".agent-studio/project.yml", """
                schemaVersion: 1
                stack: [node]
                toolVersions:
                commands:
                  prepare: .agent-studio/prepare
                  build: [npm run build]
                  test: [npx ng test]
                  lint: []
                testSuites: []
                cachePaths: []
                capabilities: [git]
                environment: {}
                """);
            Assert.True(Contract.ProjectDefinitionReader.ReadWorkspace(_repo).IsValid);
        }
        Git("add", ".");
        Git("commit", "-qm", "library baseline");
        var changed = node ? spec : source;
        var plan = Build(Settings(TestingStrategies.Fast), Commit(changed), changed);
        var shells = plan.Commands.Where(command => command.Aspect == "build-tests")
            .Select(command => command.Arguments[1]).ToArray();
        _output.WriteLine("Library review commands: " + string.Join(" | ", shells));

        if (dotNet)
        {
            Assert.Contains(shells, command => command.StartsWith("dotnet build", StringComparison.Ordinal));
            Assert.Contains(shells, command => command.StartsWith("dotnet test", StringComparison.Ordinal));
        }
        if (node)
        {
            Assert.Contains("npm run build", shells);
            Assert.Contains(explicitTest ? "npx ng test" : "npm test", shells);
        }
        if (explicitTest) Assert.DoesNotContain("npm test", shells);
    }

    [Fact]
    public void Build_WithDeveloperCheckoutAhead_FreezesPublishedCommitAndCommandInventory()
    {
        var result = Commit("backend/FooService.cs");
        var published = Git("rev-parse", "develop").Trim();
        var origin = Path.Combine(_root, "origin.git");
        Git("clone", "--bare", ".", origin);
        Git("remote", "add", "origin", origin);

        var definition = Path.Combine(_repo, ".agent-studio", "project.yml");
        File.WriteAllText(definition, File.ReadAllText(definition).Replace("echo build", "echo unpublished-build"));
        Git("add", ".agent-studio/project.yml");
        Git("commit", "-qm", "unpublished developer edit");
        var local = Git("rev-parse", "HEAD").Trim();
        File.WriteAllText(definition, File.ReadAllText(definition).Replace("unpublished-build", "dirty-build"));

        var plan = Build(Settings(TestingStrategies.Strict), result, "backend/FooService.cs");

        Assert.Null(plan.PublishedPlanWaitReason);
        Assert.Equal(published, plan.PlanCommitSha);
        Assert.Equal("develop", plan.IntegrationRef);
        Assert.Contains("echo build", plan.Commands.SelectMany(command => command.Arguments));
        Assert.DoesNotContain(plan.Commands, command => command.Arguments.Any(arg => arg.Contains("dirty-build")));
        Assert.Equal(local, Git("rev-parse", "HEAD").Trim());
        Assert.Equal(published, Git("rev-parse", "refs/remotes/origin/develop").Trim());
        Assert.Contains("dirty-build", File.ReadAllText(definition));
        Assert.Single(Git("worktree", "list", "--porcelain").Split('\n').Where(line => line.StartsWith("worktree ")));
    }

    [Theory]
    [InlineData("backend/FooService.cs")]
    [InlineData("global.json")]
    public void StrictAndBalancedFallbackKeepTheFullPlan(string changed)
    {
        var resultSha = Commit(changed);
        // AGT-3965: the plan before testing.strategy existed is the plan
        // without per-card selection; strict reproduces it byte for byte.
        var today = Json(Build(null, resultSha, changed));

        Assert.Equal(today, Json(Build(Settings(TestingStrategies.Strict), resultSha, changed)));
        if (changed == "global.json")
        {
            Assert.Equal(today, Json(Build(Settings(TestingStrategies.Balanced), resultSha, changed)));
            foreach (var settings in new[] { Settings(TestingStrategies.Fast), new ProjectSettings() })
            {
                var plan = Build(settings, resultSha, changed);
                Assert.Equal(TestExecutionLevels.Full, plan.TestLevel);
                Assert.Contains(plan.Commands, command => command.Arguments.Contains(BackendTest));
                Assert.Contains(plan.Commands, command => command.Arguments.Contains(FrontendUnit));
                Assert.Contains(plan.Commands, command => command.Arguments.Contains("echo build"));
            }
        }
        else
            Assert.NotEqual(today, Json(Build(new ProjectSettings(), resultSha, changed)));
    }

    [Theory]
    [InlineData("fast", "frontend/src/app.ts", "frontend", "work-package")]
    [InlineData("balanced", "frontend/src/app.ts", "frontend", "work-package")]
    [InlineData("strict", "frontend/src/app.ts", "frontend", "work-package")]
    [InlineData("fast", "docs/notes.md", "docs", "work-package")]
    [InlineData("balanced", "docs/notes.md", "docs", "work-package")]
    [InlineData("strict", "docs/notes.md", "docs", "work-package")]
    [InlineData("fast", "global.json", "all", "full")]
    [InlineData("balanced", "global.json", "all", "full")]
    [InlineData("strict", "global.json", "all", "full")]
    public void DeclaredImpactMapControlsCoverageAndLevelInEveryStrategy(
        string strategy, string changed, string expectedSuite, string expectedLevel)
    {
        Write(".agent-studio/project.yml", """
            schemaVersion: 1
            stack: [custom]
            commands:
              prepare: .agent-studio/prepare
              build: [echo backend-build, echo frontend-build]
              test: [echo backend-test, echo frontend-test, echo docs-test]
              lint: [echo frontend-lint]
            testSuites:
              - id: backend
                category: routine
                expectedDurationSeconds: 1
                command: echo backend-test
              - id: frontend
                category: routine
                expectedDurationSeconds: 1
                command: echo frontend-test
              - id: docs
                category: routine
                expectedDurationSeconds: 1
                command: echo docs-test
            testSelection:
              - paths: [backend/]
                suites: [backend]
                build: [0]
              - paths: [frontend/]
                suites: [frontend]
                build: [1]
                lint: [0]
              - paths: [docs/]
                suites: [docs]
            """);
        Write("docs/notes.md", "Notes.\n");
        Git("add", ".");
        Git("commit", "-qm", "impact map baseline");
        var sha = Commit(changed);

        var plan = Build(Settings(strategy), sha, changed);

        Assert.Equal(expectedLevel, plan.TestLevel);
        Assert.NotNull(plan.SuiteSelection);
        Assert.Equal(expectedSuite == "all" ? ["backend", "frontend", "docs"] : new[] { expectedSuite },
            plan.SuiteSelection.SelectedSuites);
        foreach (var suite in plan.SuiteSelection.SelectedSuites)
            Assert.Contains(plan.Commands, command => command.Arguments.Contains($"echo {suite}-test"));
        foreach (var suite in plan.SuiteSelection.OmittedSuites)
            Assert.DoesNotContain(plan.Commands, command => command.Arguments.Contains($"echo {suite}-test"));
        if (expectedSuite == "docs")
            Assert.DoesNotContain(plan.Commands, command => command.Arguments.Any(argument =>
                argument.Contains("backend-build", StringComparison.Ordinal)
                || argument.Contains("frontend-build", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fast_defers_a_mapped_whole_test_project_command_only_with_fixed_checks(bool fixedChecks)
    {
        if (fixedChecks)
        {
            ReviewBaseInventory(mapped: false);
            Git("add", ".");
            Git("commit", "-qm", "fixed review inventory");
        }
        var resultSha = Commit("backend/FooService.cs");
        var settings = Settings(TestingStrategies.Fast) with
        {
            TestExecution = new TestExecutionPolicy
            {
                MappedSourceRoots = ["backend"],
                FolderToTestProjects = [new TestFolderMapping
                {
                    Folder = "backend", Module = "backend",
                    TestProjects = ["backend.Tests/OrchestratorApi.Tests.csproj"],
                }],
            },
        };
        var plan = Build(settings, resultSha, "backend/FooService.cs");
        Assert.Equal(!fixedChecks, plan.Commands.Any(command => command.Arguments.Contains(BackendTest)));
        Assert.Contains(plan.Commands, command => command.Arguments.Contains("echo build"));
        Assert.Equal(fixedChecks, plan.Commands.Any(command => command.Arguments.Any(argument =>
            argument.Contains("Category=ReviewBase", StringComparison.Ordinal))));
    }

    [Theory]
    [InlineData(false, "backend/FooService.cs", false)]
    [InlineData(true, "backend/FooService.cs", false)]
    [InlineData(false, "backend/Program.cs", false)]
    [InlineData(true, "unmapped/Unknown.cs", false)]
    [InlineData(false, "runner/Changed.cs", true)]
    [InlineData(true, "contracts/Changed.cs", true)]
    [InlineData(true, "orchestrator-engine/Changed.cs", true)]
    [InlineData(false, "orchestration-decisions/Changed.cs", true)]
    [InlineData(true, "task-server/Changed.cs", true)]
    public void Fast_review_keeps_fixed_checks_through_mapped_legacy_and_broad_fallback(
        bool mapped, string changed, bool cutover)
    {
        ReviewBaseInventory(mapped);
        if (changed != "backend/FooService.cs") Write(changed, "// composition or unmapped input\n");
        Git("add", ".");
        Git("commit", "-qm", "fixed review inventory");
        var sha = Commit(changed);

        var plan = Build(Settings(TestingStrategies.Fast), sha, changed);
        var shells = plan.Commands.SelectMany(command => command.Arguments).ToArray();
        _output.WriteLine("fixed-review-selection: " + JsonSerializer.Serialize(new
        {
            mapped, changed,
            selected = shells.Where(command => command.StartsWith("dotnet test", StringComparison.Ordinal)),
            attempted = Array.Empty<string>(),
            note = "Planner evidence only; test execution receipts establish attempted and missing evidence.",
        }));
        var fixedCommand = Assert.Single(shells, command => command.Contains("Category=ReviewBase", StringComparison.Ordinal));
        Assert.Contains("(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard|Category=ReviewBase)", fixedCommand);
        Assert.Contains("dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build", fixedCommand);
        // No second guard invocation for the backend: both RDG profiles remain Guard.
        Assert.Single(shells, command => command.Contains("backend.Tests/OrchestratorApi.Tests.csproj", StringComparison.Ordinal)
            && command.Contains("Category=Guard", StringComparison.Ordinal));
        Assert.Equal(cutover, shells.Any(command => command.Contains("FullyQualifiedName~Example.CutoverTests", StringComparison.Ordinal)));
        Assert.DoesNotContain(BackendTest, shells);
        Assert.DoesNotContain("dotnet test engine.Tests/Engine.Tests.csproj --no-build --filter Category!=MachineBound", shells);
        Assert.NotNull(plan.TestSelectionDigest);
        if (mapped)
        {
            Assert.NotNull(plan.SuiteSelection);
            Assert.DoesNotContain("backend-routine", plan.SuiteSelection.SelectedSuites);
            Assert.Contains("backend-routine", plan.SuiteSelection.OmittedSuites);
        }
    }

    [Fact]
    public void Fast_review_of_new_execution_route_requires_route_inventory_tests()
    {
        var root = RepositoryRoot.Find();
        Write(".agent-studio/project.yml", File.ReadAllText(Path.Combine(root,
            "testdata/project-test-selection.project.yml")));
        foreach (var path in new[] { ".agent-studio/review-base.json", ".nvmrc", "global.json",
                     "backend/packages.lock.json", "frontend/package-lock.json" })
            Write(path, File.ReadAllText(Path.Combine(root, path)));
        Git("add", ".");
        Git("commit", "-qm", "production review inventory");

        const string changed = "backend/FreshExecutionEndpoints.cs";
        Git("switch", "-qc", "agent-studio/results/task");
        Write(changed, """
            public static class FreshExecutionEndpoints
            {
                public static void Register(WebApplication app)
                    => app.MapPost("/fresh-execution", () => Results.Ok())
                        .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);
            }
            """);
        Git("add", ".");
        Git("commit", "-qm", "add execution route without changing inventory");
        var sha = Git("rev-parse", "HEAD").Trim();
        Git("switch", "-q", "develop");

        var plan = Build(Settings(TestingStrategies.Fast), sha, changed);
        var inventory = Assert.Single(plan.Commands, command => command.RequiredTests is not null
            && command.Arguments.Any(argument => argument.Contains(BackendTest.Split(" --filter")[0],
                StringComparison.Ordinal)));
        Assert.True(inventory.Required);
        Assert.True(inventory.CompareToBaseline);
        foreach (var type in new[]
        {
            typeof(PublicDemoExecutionProfileTests),
            typeof(NamingContractRouteBaselineTests),
            typeof(V1ReviewPlaneRouteSnapshotTests),
            typeof(NetworkedCutoverContractTests),
        })
        {
            Assert.Contains(type.FullName!, inventory.RequiredTests!.Classes);
            Assert.Contains($"FullyQualifiedName~{type.FullName}.", inventory.RequiredTests.Filter);
        }
        Assert.Contains(plan.Commands, command => command.Arguments.Any(argument =>
            argument.Contains("task-server.Tests/TaskServer.Tests.csproj", StringComparison.Ordinal)
            && argument.Contains("Category=Guard", StringComparison.Ordinal)));
    }

    [Fact]
    public void Fast_review_with_activation_candidate_keeps_fixed_checks_and_the_changed_engine_test()
    {
        var root = RepositoryRoot.Find();
        Write(".agent-studio/project.yml", File.ReadAllText(Path.Combine(root,
            "testdata/project-test-selection.project.yml")));
        foreach (var path in new[] { ".agent-studio/review-base.json", ".nvmrc", "global.json",
                     "backend/packages.lock.json", "frontend/package-lock.json" })
            Write(path, File.ReadAllText(Path.Combine(root, path)));
        var read = Contract.ProjectDefinitionReader.ReadWorkspace(_repo);
        Assert.True(read.IsValid, string.Join("; ", read.Issues.Select(issue => issue.Message)));
        Write("orchestrator-engine.Tests/OrchestratorEngine.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        const string changed = "orchestrator-engine.Tests/SelectedEngineTests.cs";
        Write(changed, """
            namespace OrchestratorEngine.Tests;
            public sealed class SelectedEngineTests { [Fact] public void Runs() { } }
            """);
        Git("add", ".");
        Git("commit", "-qm", "activation candidate and engine test");

        var plan = Build(Settings(TestingStrategies.Fast), Commit(changed), changed);
        var commands = plan.Commands.SelectMany(command => command.Arguments).ToArray();
        Assert.Contains(commands, command => command.Contains("Category=ReviewBase", StringComparison.Ordinal));
        Assert.Contains(commands, command => command.Contains(
            "FullyQualifiedName~OrchestratorEngine.Tests.StandaloneReviewLoopCutoverTests", StringComparison.Ordinal));
        var engineSlice = Assert.Single(commands, command => command.Contains(
            "FullyQualifiedName~SelectedEngineTests", StringComparison.Ordinal));
        Assert.StartsWith("dotnet test orchestrator-engine.Tests/OrchestratorEngine.Tests.csproj --no-build", engineSlice);
        Assert.DoesNotContain(BackendTest, commands);
        Assert.DoesNotContain("dotnet test orchestrator-engine.Tests/OrchestratorEngine.Tests.csproj --no-build --filter Category!=MachineBound",
            commands);
        Assert.NotNull(plan.TestSelectionDigest);
    }

    [Theory]
    [InlineData("docs/notes.md", null)]
    [InlineData("backend/FooService.cs", "research")]
    public void Fixed_checks_leave_documentation_and_report_only_reviews_unchanged(string changed, string? mode)
    {
        ReviewBaseInventory(mapped: false);
        if (changed.StartsWith("docs/", StringComparison.Ordinal)) Write(changed, "Notes.\n");
        Git("add", ".");
        Git("commit", "-qm", "fixed review inventory");
        var sha = Commit(changed);

        var plan = Build(Settings(TestingStrategies.Fast), sha, changed, mode);

        Assert.DoesNotContain(plan.Commands, command => command.Arguments.Any(argument =>
            argument.Contains("Category=ReviewBase", StringComparison.Ordinal)
            || argument.Contains("Example.CutoverTests", StringComparison.Ordinal)));
    }

    [Fact]
    public void Fixed_check_audit_distinguishes_selection_from_execution_and_leaves_full_plans_alone()
    {
        ReviewBaseInventory(mapped: false);
        var verify = VerifyCommandPlanner.Plan(_repo, null);
        var ordinary = PerCardVerifyPlanner.Plan(_repo, verify, ["backend/Program.cs"], null, null, null);
        var selected = PerCardVerifyPlanner.WithReviewBase(_repo, verify, ordinary, ["backend/Program.cs"]);

        Assert.Contains(selected.Audit.SelectedCommands, command => command.Contains("Category=ReviewBase", StringComparison.Ordinal));
        Assert.Empty(selected.Audit.AttemptedTestCommands);
        Assert.Contains(selected.Audit.Reasons, reason => reason.Contains("not attempted", StringComparison.Ordinal));
        Assert.DoesNotContain(ordinary.Commands, command => command.Command.Contains("Category=ReviewBase", StringComparison.Ordinal));
        Assert.Contains(selected.Audit.OmittedTestCommands, command => command.Contains(BackendTest, StringComparison.Ordinal));
        Assert.NotEqual(ordinary.Audit.Digest, selected.Audit.Digest);
    }

    [Theory]
    [InlineData("strict")]
    [InlineData("balanced")]
    public void Fixed_inventory_does_not_change_other_review_strategies(string strategy)
    {
        ReviewBaseInventory(mapped: false);
        Git("add", ".");
        Git("commit", "-qm", "fixed review inventory");
        var sha = Commit("backend/FooService.cs");
        var plan = Build(Settings(strategy), sha, "backend/FooService.cs");

        Assert.DoesNotContain(plan.Commands, command => command.Arguments.Any(argument =>
            argument.Contains("Category=ReviewBase", StringComparison.Ordinal)
            || argument.Contains("Example.CutoverTests", StringComparison.Ordinal)));
    }

    [Fact]
    public void Deferred_fast_review_also_keeps_fixed_checks()
    {
        ReviewBaseInventory(mapped: false);
        Git("add", ".");
        Git("commit", "-qm", "fixed review inventory");
        var sha = Commit("backend/FooService.cs");
        var settings = Settings(TestingStrategies.Fast) with
        {
            BatchGate = new(Enabled: true, Scope: "code", ReviewTestLevel: "build-only"),
        };

        var plan = Build(settings, sha, "backend/FooService.cs");

        Assert.Contains(plan.Commands, command => command.Arguments.Any(argument =>
            argument.Contains("Category=ReviewBase", StringComparison.Ordinal)));
    }

    [Fact]
    public void Repository_inventory_selects_the_four_methods_and_keeps_Rdg_in_Guard()
    {
        var expected = new[]
        {
            (typeof(TaskCoreEndpointTests), "DurableMutations_AreVisibleToTheNextDetailRequest", 1),
            (typeof(BoardReadMutationTests), "Mutations_replace_cached_board_bytes_and_validator", 14),
            (typeof(BatchGatePilotRecoveryTests), "Batch_deferred_actionable_concern_waits_for_a_fix_before_admission", 1),
            (typeof(MonolithOrchestrationEndpointTests), "Engine_switch_holds_coding_and_review_reports_until_each_decision_is_applied", 4),
        };
        var tagged = typeof(TaskCoreEndpointTests).Assembly.GetTypes().SelectMany(type => type.GetMethods())
            .Where(method => HasCategory(method, "ReviewBase")).ToArray();
        Assert.Equal(expected.Select(item => item.Item2).Order(), tagged.Select(method => method.Name).Order());
        foreach (var (type, name, rows) in expected)
        {
            var method = type.GetMethod(name)!;
            Assert.Equal(rows, Math.Max(1, method.GetCustomAttributes(typeof(InlineDataAttribute), false).Length));
        }
        var rdg = typeof(RequestDelegateGeneratorCoverageTests);
        Assert.True(HasCategory(rdg, "Guard"));
        Assert.False(HasCategory(rdg, "ReviewBase"));

        var root = RepositoryRoot.Find();
        var verify = VerifyCommandPlanner.Plan(root, null);
        var selection = new StagedVerifyPlan([], new TestSelectionAudit());
        var plan = PerCardVerifyPlanner.WithReviewBase(root, verify, selection, ["contracts/TaskServer.Contracts/ReviewPlan.cs"]);
        Assert.Single(plan.Commands, command => command.Command.Contains("Category=ReviewBase", StringComparison.Ordinal));
        Assert.Single(plan.Commands, command => command.Command.Contains(
            "FullyQualifiedName~OrchestratorEngine.Tests.StandaloneReviewLoopCutoverTests", StringComparison.Ordinal));
        Assert.Contains("OrchestratorEngine.Tests.StandaloneReviewLoopCutoverTests", plan.Audit.SelectedTestClasses);
        Assert.All(plan.Commands, command => Assert.Contains("Category!=MachineBound", command.Command));

        static bool HasCategory(System.Reflection.MemberInfo member, string category)
            => member.CustomAttributes.Any(attribute => attribute.AttributeType == typeof(TraitAttribute)
                && Equals(attribute.ConstructorArguments[0].Value, "Category")
                && Equals(attribute.ConstructorArguments[1].Value, category));
    }

    [Fact]
    public void Fixed_checks_exclude_their_cases_from_retained_class_commands()
    {
        ReviewBaseInventory(mapped: false);
        var verify = VerifyCommandPlanner.Plan(_repo, null);
        var classes = DeterministicTestScope.DotNetProjectCommand(verify, DotNetBuiltProjects.Read(_repo, verify),
            "backend.Tests/OrchestratorApi.Tests.csproj", ["BoardReadMutationTests", "RequestDelegateGeneratorCoverageTests"])!;
        var selected = PerCardVerifyPlanner.WithReviewBase(_repo, verify,
            new StagedVerifyPlan([classes], new TestSelectionAudit()), ["backend/FooService.cs"]);

        var retained = Assert.Single(selected.Commands, command => command.Command.Contains(
            "FullyQualifiedName~BoardReadMutationTests", StringComparison.Ordinal));
        Assert.Contains("Category!=ReviewBase", retained.Command);
        Assert.Contains("Category!=Guard", retained.Command);
        Assert.Contains("FullyQualifiedName!~.Architecture.", retained.Command);
        Assert.Single(selected.Commands, command => command.Command.Contains("Category=ReviewBase", StringComparison.Ordinal));
    }

    [Fact]
    public void Fixed_check_exclusions_stay_with_the_invocation_that_runs_the_cases()
    {
        ReviewBaseInventory(mapped: false);
        var verify = VerifyCommandPlanner.Plan(_repo, null);
        var backend = DeterministicTestScope.DotNetProjectCommand(verify, DotNetBuiltProjects.Read(_repo, verify),
            "backend.Tests/OrchestratorApi.Tests.csproj", ["Example.CutoverTests"])!;
        var engine = DeterministicTestScope.DotNetProjectCommand(verify, DotNetBuiltProjects.Read(_repo, verify),
            "engine.Tests/Engine.Tests.csproj", ["Example.CutoverTests"])!;
        var selected = PerCardVerifyPlanner.WithReviewBase(_repo, verify,
            new StagedVerifyPlan([backend, engine], new TestSelectionAudit()), ["contracts/Changed.cs"]);

        var retainedBackend = Assert.Single(selected.Commands, command => command.Command.StartsWith(
            "dotnet test backend.Tests/", StringComparison.Ordinal) && command.TestScope != ReviewBaseChecks.Scope);
        var retainedEngine = Assert.Single(selected.Commands, command => command.Command.StartsWith(
            "dotnet test engine.Tests/", StringComparison.Ordinal) && command.TestScope != ReviewBaseChecks.Scope);
        Assert.Contains("Category!=ReviewBase", retainedBackend.Command);
        Assert.DoesNotContain("FullyQualifiedName!~Example.CutoverTests", retainedBackend.Command);
        Assert.Contains("FullyQualifiedName!~Example.CutoverTests", retainedEngine.Command);
        Assert.DoesNotContain("Category!=ReviewBase", retainedEngine.Command);
        Assert.All(new[] { retainedBackend, retainedEngine }, command => Assert.Contains("Category!=Guard", command.Command));
        Assert.Contains(TestSelectionPlanner.Describe(retainedBackend), selected.Audit.SelectedCommands);
        Assert.Contains(TestSelectionPlanner.Describe(retainedEngine), selected.Audit.SelectedCommands);
        Assert.Empty(selected.Audit.AttemptedTestCommands);
    }

    [Theory]
    [InlineData("project")]
    [InlineData("directory")]
    [InlineData("options")]
    public void Fixed_checks_preserve_cases_without_a_matching_replacement_invocation(string difference)
    {
        ReviewBaseInventory(mapped: false);
        var verify = VerifyCommandPlanner.Plan(_repo, null);
        var retained = DeterministicTestScope.DotNetProjectCommand(verify, DotNetBuiltProjects.Read(_repo, verify),
            "backend.Tests/OrchestratorApi.Tests.csproj", ["Example.CutoverTests"])!;
        retained = difference switch
        {
            "project" => retained with { Command = retained.Command.Replace("backend.Tests/OrchestratorApi.Tests.csproj", "other.Tests/Other.Tests.csproj", StringComparison.Ordinal) },
            "directory" => retained with { WorkingSubdir = "other" },
            _ => retained with { Command = retained.Command + " --configuration Release" },
        };
        var selected = PerCardVerifyPlanner.WithReviewBase(_repo, verify,
            new StagedVerifyPlan([retained], new TestSelectionAudit()), ["contracts/Changed.cs"]);

        Assert.Contains(retained, selected.Commands);
        Assert.Contains(TestSelectionPlanner.Describe(retained), selected.Audit.SelectedCommands);
    }

    [Theory]
    [InlineData("Category!=ReviewFlaky", "work-package")]
    [InlineData("Category!=ReviewFlaky", "guard")]
    [InlineData("Category!=ReviewFlaky", "review-base")]
    [InlineData("(Category!=MachineBound)|(Category=Guard)", "work-package")]
    [InlineData("(Category!=MachineBound)&(FullyQualifiedName~Example.Tests)|Category=Guard", "work-package")]
    [InlineData(null, "work-package")]
    public void Fixed_checks_preserve_same_project_cases_outside_the_replacement_filter(string? filter, string scope)
    {
        ReviewBaseInventory(mapped: false);
        var verify = VerifyCommandPlanner.Plan(_repo, null);
        var retained = verify.Commands.Single(command => command.Command == BackendTest) with
        {
            Command = "dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build"
                + (filter is null ? "" : $" --filter \"{filter}\""),
            TestScope = scope,
        };
        var selected = PerCardVerifyPlanner.WithReviewBase(_repo, verify,
            new StagedVerifyPlan([retained], new TestSelectionAudit()), ["backend/Changed.cs"]);

        // These selections may include MachineBound Guard/ReviewBase cases.
        // The fixed invocation excludes those cases, so it cannot replace them.
        Assert.Contains(retained, selected.Commands);
        Assert.Contains(TestSelectionPlanner.Describe(retained), selected.Audit.SelectedCommands);
    }

    [Theory]
    [InlineData("FullyQualifiedName~Example.SelectedTests")]
    [InlineData("Category=Selected")]
    [InlineData("(Category!=MachineBound)&(FullyQualifiedName~Example.SelectedTests)")]
    [InlineData("Category!=ReviewFlaky")]
    public void Fixed_checks_preserve_explicitly_filtered_declared_commands(string filter)
    {
        ReviewBaseInventory(mapped: false);
        var declaredCommand = BackendTest.Replace("Category!=MachineBound", $"\"{filter}\"", StringComparison.Ordinal);
        var definition = File.ReadAllText(Path.Combine(_repo, ".agent-studio/project.yml"));
        Write(".agent-studio/project.yml", definition.Replace(BackendTest, declaredCommand, StringComparison.Ordinal));
        var verify = VerifyCommandPlanner.Plan(_repo, null);
        var retained = verify.Commands.Single(command => command.Command == declaredCommand);

        var selected = PerCardVerifyPlanner.WithReviewBase(_repo, verify,
            new StagedVerifyPlan([retained], new TestSelectionAudit()), ["backend/Changed.cs"]);

        var remaining = Assert.Single(selected.Commands, command => command.Kind == VerifyCommandKind.Test
            && command.TestScope != ReviewBaseChecks.Scope);
        Assert.Contains($"({filter})", remaining.Command);
        Assert.Contains("Category!=Guard", remaining.Command);
        Assert.Contains("Category!=ReviewBase", remaining.Command);
        Assert.Contains(TestSelectionPlanner.Describe(remaining), selected.Audit.SelectedCommands);
        Assert.Empty(selected.Audit.AttemptedTestCommands);
    }

    [Theory]
    [InlineData("FullyQualifiedName~Example.SelectedTests", true, true)]
    [InlineData("Category=Selected", true, true)]
    [InlineData("FullyQualifiedName~Example.SelectedTests", false, true)]
    [InlineData("Category=Selected", false, false)]
    public void Fast_mapped_review_preserves_explicitly_filtered_declared_commands(
        string filter, bool sharedMap, bool fixedChecks)
    {
        if (fixedChecks) ReviewBaseInventory(mapped: sharedMap);
        var declaredCommand = BackendTest.Replace("Category!=MachineBound", $"\"{filter}\"", StringComparison.Ordinal);
        var definition = File.ReadAllText(Path.Combine(_repo, ".agent-studio/project.yml"));
        Write(".agent-studio/project.yml", definition.Replace(BackendTest, declaredCommand, StringComparison.Ordinal));
        Git("add", ".");
        Git("commit", "-qm", "filtered review routine");
        var sha = Commit("backend/FooService.cs");
        var settings = Settings(TestingStrategies.Fast) with
        {
            TestExecution = new TestExecutionPolicy
            {
                MappedSourceRoots = ["backend"],
                FolderToTestProjects = [new TestFolderMapping
                {
                    Folder = "backend", Module = "backend",
                    TestProjects = ["backend.Tests/OrchestratorApi.Tests.csproj"],
                }],
            },
        };

        var plan = Build(settings, sha, "backend/FooService.cs");

        Assert.Equal(TestExecutionLevels.WorkPackage, plan.TestLevel);
        var shells = plan.Commands.SelectMany(command => command.Arguments).ToArray();
        if (fixedChecks)
        {
            Assert.Contains(shells, command => command.Contains($"({filter})", StringComparison.Ordinal)
                && command.Contains("Category!=Guard", StringComparison.Ordinal)
                && command.Contains("Category!=ReviewBase", StringComparison.Ordinal));
            Assert.Single(shells, command => command.Contains("Category=ReviewBase", StringComparison.Ordinal));
        }
        else
            Assert.Contains(declaredCommand, shells);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Same_project_declared_filter_variants_do_not_overwrite_replacement_coverage(bool reverse)
    {
        ReviewBaseInventory(mapped: false);
        var verify = VerifyCommandPlanner.Plan(_repo, null);
        var routine = verify.Commands.Single(command => command.Command == BackendTest);
        var variant = routine with { Command = BackendTest.Replace("Category!=MachineBound",
            "Category!=ReviewFlaky", StringComparison.Ordinal) };
        VerifyCommand[] variants = reverse ? [variant, routine] : [routine, variant];
        verify = verify with { Commands = verify.Commands.Where(command => command != routine).Concat(variants).ToArray() };
        var retained = variant with
        {
            Command = variant.Command.Replace("Category!=ReviewFlaky",
                "\"(Category!=ReviewFlaky)&(FullyQualifiedName~BoardReadMutationTests)\"", StringComparison.Ordinal),
        };
        var selected = PerCardVerifyPlanner.WithReviewBase(_repo, verify,
            new StagedVerifyPlan([retained], new TestSelectionAudit()), ["backend/Changed.cs"]);

        var remaining = Assert.Single(selected.Commands, command => command.Command.Contains(
            "FullyQualifiedName~BoardReadMutationTests", StringComparison.Ordinal));
        // The variant covers its own guards, but only the routine covers ReviewBase.
        Assert.Contains("Category!=Guard", remaining.Command);
        Assert.DoesNotContain("Category!=ReviewBase", remaining.Command);
        Assert.Equal(2, selected.Commands.Count(command => command.TestScope == ReviewBaseChecks.Scope
            && command.Command.Contains("backend.Tests/", StringComparison.Ordinal)));
    }

    [Fact]
    public void Fixed_dotnet_checks_preserve_selected_other_ecosystem_commands()
    {
        ReviewBaseInventory(mapped: true);
        var verify = VerifyCommandPlanner.Plan(_repo, null);
        string[] changed = ["backend/FooService.cs", "frontend/src/app.ts"];
        var affected = PerCardVerifyPlanner.Plan(_repo, verify, changed, null, null, null);
        var selected = PerCardVerifyPlanner.WithReviewBase(_repo, verify,
            affected, changed);

        Assert.Contains(selected.Commands, command => command.Command == FrontendUnit);
        Assert.Contains("frontend-unit", selected.Audit.SelectedSuites);
        Assert.DoesNotContain(selected.Audit.OmittedTestCommands, command => command.Contains(FrontendUnit, StringComparison.Ordinal));
        Assert.DoesNotContain(selected.Commands, command => command.Command == BackendTest);
    }

    [Fact]
    public void Future_inventory_fields_warn_and_keep_known_checks_in_the_review_plan()
    {
        ReviewBaseInventory(mapped: false);
        Write(ReviewBaseChecks.InventoryPath, """
            [{ "suite": "backend-routine", "paths": ["*"], "category": "ReviewBase",
               "requiredClasses": ["Example.ContractTests"], "futureSelector": true }]
            """);
        var plan = Build(Settings(TestingStrategies.Fast), new string('a', 40), null);
        Assert.Contains(plan.Commands, command => command.RequiredTests?.Classes.Contains("Example.ContractTests") == true);
        Assert.Contains(plan.SuiteSelection!.Reasons, message => message.Contains("futureSelector")
            && message.Contains(ReviewBaseChecks.InventoryPath) && message.Contains("version"));
    }

    [Fact]
    public void Candidate_compatibility_reads_the_merge_SHA_and_unreadable_checks_reach_the_review_report()
    {
        ReviewRepositoryCompatibilityFixture.Write(_repo, "futureOption");
        Git("add", ".");
        Git("commit", "-qm", "future declarations");
        var commit = Git("rev-parse", "HEAD").Trim();
        Write(ReviewBaseChecks.InventoryPath, "[null]");
        var config = new ConfigurationBuilder().Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var warnings = RepositoryFileCompatibility.CandidateWarnings(git, _repo, commit,
            [ReviewBaseChecks.InventoryPath, Contract.ProjectPreparationPaths.Definition, Contract.TestQuarantineFile.RelativePath]);
        foreach (var file in new[] { "review-base.json", "project.yml", "test-quarantine.json" })
            Assert.Contains(warnings, warning => warning.Contains(file) && warning.Contains("futureOption"));
        Assert.DoesNotContain(warnings, warning => warning.Contains("A valid project definition is required."));

        var definitionPath = Path.Combine(_repo, Contract.ProjectPreparationPaths.Definition);
        File.WriteAllText(definitionPath, File.ReadAllText(definitionPath).Replace("id: checks", "id: renamed"));
        Git("add", Contract.ProjectPreparationPaths.Definition);
        Git("commit", "-qm", "rename routine suite");
        var renamed = Git("rev-parse", "HEAD").Trim();
        Assert.Contains(RepositoryFileCompatibility.CandidateWarnings(git, _repo, renamed,
            [Contract.ProjectPreparationPaths.Definition]), warning => warning.Contains(ReviewBaseChecks.InventoryPath)
                && warning.Contains("Invalid routine suite 'checks'"));

        var plan = Build(Settings(TestingStrategies.Fast), new string('a', 40), null);
        Assert.Contains(plan.SkippedAspects!, item => item.Aspect == ReviewBaseChecks.Scope
            && item.Reason.Contains("Fixed check set unreadable") && item.Reason.Contains("reader version"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Inventory_only_validation_warns_when_the_candidate_definition_cannot_run(bool missingPrepareFile)
    {
        ReviewRepositoryCompatibilityFixture.Write(_repo, "futureOption");
        var prepare = Path.Combine(_repo, ".agent-studio", "prepare");
        var definition = Path.Combine(_repo, Contract.ProjectPreparationPaths.Definition);
        var yaml = File.ReadAllText(definition);
        if (missingPrepareFile)
            File.Delete(prepare);
        else
            File.WriteAllText(definition, yaml + "\nrequiredCapabilities: [future.commands]\n");
        var runtime = Contract.ProjectDefinitionReader.ReadWorkspace(_repo);
        Assert.False(runtime.IsValid);
        Assert.NotNull(runtime.Parsed);

        Git("add", "-A");
        Git("commit", "-qm", "unusable project definition");
        var candidate = Git("rev-parse", "HEAD").Trim();
        ReviewRepositoryCompatibilityFixture.Write(_repo, "futureOption");
        Assert.True(Contract.ProjectDefinitionReader.ReadWorkspace(_repo).IsValid);

        var config = new ConfigurationBuilder().Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        Assert.Contains(RepositoryFileCompatibility.CandidateWarnings(git, _repo, candidate,
            [ReviewBaseChecks.InventoryPath]), warning => warning.Contains(ReviewBaseChecks.InventoryPath)
                && warning.Contains("A valid project definition is required."));
    }

    [Theory]
    [InlineData("Bad|Category=Guard")]
    [InlineData("Bad\"; echo unsafe")]
    public void Fixed_checks_reject_filter_operators_in_selector_names(string category)
    {
        ReviewBaseInventory(mapped: false);
        Write(ReviewBaseChecks.InventoryPath, JsonSerializer.Serialize(new[]
        {
            new { suite = "backend-routine", paths = new[] { "*" }, category },
        }));
        var verify = VerifyCommandPlanner.Plan(_repo, null);
        var selection = new StagedVerifyPlan([], new TestSelectionAudit());

        var plan = PerCardVerifyPlanner.WithReviewBase(_repo, verify, selection, ["backend/FooService.cs"]);
        Assert.Empty(plan.Commands);
        Assert.Contains(plan.Audit.Reasons, reason => reason.Contains("Fixed check set unreadable"));
    }

    private void ReviewBaseInventory(bool mapped)
    {
        var definition = File.ReadAllText(Path.Combine(_repo, ".agent-studio/project.yml"))
            .Replace($"    - {BackendTest}\n", $"    - {BackendTest}\n    - dotnet test engine.Tests/Engine.Tests.csproj --no-build --filter Category!=MachineBound\n", StringComparison.Ordinal)
            .Replace("testSuites:\n", $"testSuites:\n  - id: backend-routine\n    category: routine\n    expectedDurationSeconds: 1\n    command: {BackendTest}\n  - id: engine-routine\n    category: routine\n    expectedDurationSeconds: 1\n    command: dotnet test engine.Tests/Engine.Tests.csproj --no-build --filter Category!=MachineBound\n", StringComparison.Ordinal);
        if (mapped) definition += """

            testSelection:
              - paths: [backend/, backend.Tests/]
                suites: [backend-routine]
                build: [0, 1]
              - paths: [runner/, contracts/, task-server/, orchestrator-engine/, orchestration-decisions/]
                suites: [engine-routine]
              - paths: [frontend/]
                suites: [frontend-unit]
                lint: [0]
            """;
        Write(".agent-studio/project.yml", definition);
        Write("engine.Tests/Engine.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
        Write(ReviewBaseChecks.InventoryPath, """
            [
              { "suite": "backend-routine", "paths": ["*"], "category": "ReviewBase" },
              { "suite": "engine-routine", "paths": ["runner/", "contracts/", "task-server/", "orchestrator-engine/", "orchestration-decisions/"], "classes": ["Example.CutoverTests"] }
            ]
            """);
    }

    [Fact]
    public void FastAndBalancedKeepTheSameCommandsWhenTheTrialFindsNoAdditionalTests()
    {
        var resultSha = Commit("backend/FooService.cs");

        var fast = Build(Settings(TestingStrategies.Fast), resultSha, "backend/FooService.cs");

        var balanced = Build(Settings(TestingStrategies.Balanced), resultSha, "backend/FooService.cs");
        // The fast plan also records the mandatory companion for the tab, even
        // when the trial adds no command. Compare every other selection field.
        var suites = Assert.IsType<Contract.ReviewSuiteSelectionDto>(fast.SuiteSelection);
        var audit = Assert.IsType<Contract.ImpactedTestSelectionAudit>(suites.ImpactedTests);
        var companion = Assert.Single(audit.Files);
        Assert.Equal("backend.Tests/FooServiceTests.cs", companion.Path);
        Assert.True(companion.Selected);
        Assert.False(companion.ChangedSource);
        Assert.Equal(JsonSerializer.Serialize(new Contract.ReviewSuiteSelectionDto([], [], [])),
            JsonSerializer.Serialize(suites with { ImpactedTests = null }));
        Assert.Null(balanced.SuiteSelection);
        Assert.Equal(Json(fast with { TestSelectionDigest = null, SuiteSelection = null }),
            Json(balanced with { TestSelectionDigest = null }));
        Assert.Equal(Json(fast), Json(Build(new ProjectSettings(), resultSha, "backend/FooService.cs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Broad_fast_review_retains_new_tests_and_the_review_base(bool pilot)
    {
        ReviewBaseInventory(mapped: true);
        for (var index = 0; index < 33; index++)
            Write($"backend.Tests/Caller{index}.cs", TestSource($"Caller{index}", "FooService"));
        Git("add", ".");
        Git("commit", "-qm", "wide reference baseline");
        Git("switch", "-qc", "agent-studio/results/task");
        Write("backend.Tests/ProductStartupFixtureTests.cs", TestSource("ProductStartupFixtureTests"));
        File.AppendAllText(Path.Combine(_repo, "backend/FooService.cs"), "// changed\n");
        Git("add", ".");
        Git("commit", "-qm", "wide delivery with a new fixture");
        var sha = Git("rev-parse", "HEAD").Trim();
        Git("switch", "-q", "develop");

        var plan = Build(Settings(TestingStrategies.Fast), sha, "backend/FooService.cs", pilot: pilot);
        var shells = plan.Commands.SelectMany(command => command.Arguments).ToArray();
        Assert.Contains(shells, command => command.Contains("Category=ReviewBase", StringComparison.Ordinal));
        var slice = Assert.Single(shells, command => command.Contains("FullyQualifiedName~ProductStartupFixtureTests", StringComparison.Ordinal));
        Assert.Contains("FullyQualifiedName~FooServiceTests", slice);
        Assert.Contains("Category!=MachineBound", slice);
        Assert.Contains(shells, command => command.Contains("FullyQualifiedName~Caller0", StringComparison.Ordinal));
        Assert.DoesNotContain(BackendTest, shells);
        Assert.Contains(plan.SuiteSelection!.Reasons, reason => reason.Contains("33 optional files", StringComparison.Ordinal)
            && reason.Contains("0 deferred", StringComparison.Ordinal));
    }

    [Fact]
    public void Shadow_preserves_a_stronger_prior_class_filter_until_the_pilot_is_enabled()
    {
        for (var index = 0; index < 33; index++)
            Write($"backend.Tests/Caller{index}.cs", TestSource($"Caller{index}", "FooService")
                .Replace("[Fact]", "[Theory]" + string.Concat(Enumerable.Repeat("[InlineData(0)]", 100)), StringComparison.Ordinal));
        for (var index = 0; index < 70; index++)
            Write($"backend.Tests/Other{index}.cs", TestSource($"Other{index}"));
        Git("add", ".");
        Git("commit", "-qm", "wide reference baseline");
        var sha = Commit("backend/FooService.cs");

        var shadow = Build(Settings(TestingStrategies.Fast), sha, "backend/FooService.cs");
        var capture = new PilotLogger();
        var pilot = Build(Settings(TestingStrategies.Fast), sha, "backend/FooService.cs", pilot: true, measurement: capture);

        using var evidence = JsonDocument.Parse(Assert.Single(capture.Payloads));
        var matches = evidence.RootElement.GetProperty("Matches").EnumerateArray().ToArray();
        Assert.Equal(30, matches.Count(match => match.GetProperty("Omission").ValueKind == JsonValueKind.Null));
        Assert.Equal(3, matches.Count(match => match.GetProperty("Omission").GetString()?.StartsWith("time budget", StringComparison.Ordinal) == true));
        Assert.Contains(shadow.Commands, command => command.Arguments.Any(argument =>
            argument.Contains("FullyQualifiedName~Caller9", StringComparison.Ordinal)));
        Assert.DoesNotContain(pilot.Commands, command => command.Arguments.Any(argument =>
            argument.Contains("FullyQualifiedName~Caller9", StringComparison.Ordinal)));
        Assert.Contains(shadow.SuiteSelection!.Reasons, reason => reason.Contains("33 optional files (estimated 660.0 s)", StringComparison.Ordinal)
            && reason.Contains("0 deferred to the post-merge routine suite (estimated 0.0 s)", StringComparison.Ordinal));
        Assert.Contains(pilot.SuiteSelection!.Reasons, reason => reason.Contains("30 optional files (estimated 600.0 s)", StringComparison.Ordinal)
            && reason.Contains("3 deferred to the post-merge routine suite (estimated 60.0 s)", StringComparison.Ordinal));
        Assert.All(new[] { shadow, pilot }, plan => Assert.Contains(plan.Commands, command =>
            command.Arguments.Any(argument => argument.Contains("FullyQualifiedName~FooServiceTests", StringComparison.Ordinal))));
    }

    [Fact]
    public void Docs_only_fix_round_still_selects_tests_from_the_unintegrated_delivery()
    {
        Git("switch", "-qc", "agent-studio/results/task");
        Write("backend.Tests/NewDeliveryTests.cs", TestSource("NewDeliveryTests"));
        Git("add", ".");
        Git("commit", "-qm", "pending delivery");
        Write("docs/fix.md", "Documentation fix.\n");
        Git("add", ".");
        Git("commit", "-qm", "fix round");
        var sha = Git("rev-parse", "HEAD").Trim();
        Git("switch", "-q", "develop");

        var plan = Build(Settings(TestingStrategies.Fast), sha, "docs/fix.md");
        var rebuilt = Build(Settings(TestingStrategies.Fast), sha, null);

        Assert.Contains(plan.Commands, command => command.Arguments.Any(argument =>
            argument.Contains("FullyQualifiedName~NewDeliveryTests", StringComparison.Ordinal)));
        Assert.Equal(Json(plan), Json(rebuilt));
        Assert.Equal(TestExecutionLevels.WorkPackage, plan.TestLevel);
    }

    [Fact]
    public void Unavailable_delivery_diff_keeps_routine_tests_without_fixed_checks()
    {
        var plan = Build(Settings(TestingStrategies.Fast), new string('a', 40), null);

        Assert.Contains(plan.Commands, command => command.Arguments.Contains("echo build"));
        Assert.Contains(plan.Commands, command => command.Arguments.Contains(BackendTest));
        Assert.Equal(TestExecutionLevels.Full, plan.TestLevel);
    }

    [Theory]
    [InlineData(false, "unmapped/Unknown.cs", true)]
    [InlineData(true, "backend/FooService.cs", true)]
    [InlineData(true, null, true)]
    [InlineData(true, "docs/notes.md", false)]
    public void Fast_review_freezes_required_classes_through_selection_and_fallback(bool mapped, string? changed, bool required)
    {
        ReviewBaseInventory(mapped);
        Write(ReviewBaseChecks.InventoryPath, """
            [{ "suite": "backend-routine", "paths": ["*"], "category": "ReviewBase",
               "requiredClasses": ["Example.ContractTests", "Example.ContractTests", "Example.ScannerTests"] }]
            """);
        if (changed is "unmapped/Unknown.cs" or "docs/notes.md") Write(changed, "Fixture.\n");
        Git("add", ".");
        Git("commit", "-qm", "required review inventory");
        var sha = changed is null ? new string('a', 40) : Commit(changed);

        var plan = Build(Settings(TestingStrategies.Fast), sha, changed);

        if (!required)
        {
            Assert.DoesNotContain(plan.Commands, command => command.RequiredTests is not null);
            return;
        }
        var command = Assert.Single(plan.Commands, command => command.RequiredTests is not null);
        Assert.Equal("build-tests", command.Aspect);
        Assert.True(command.CompareToBaseline);
        Assert.Equal(Contract.ReviewBaselineModes.TestFailures, command.BaselineMode);
        Assert.Equal(["Example.ContractTests", "Example.ScannerTests"], command.RequiredTests!.Classes);
        Assert.Equal(command.RequiredTests.Filter, Contract.ReviewRequiredTestPolicy.Filter(command.Arguments));
        Assert.Contains(plan.Commands, command => command.Arguments.Any(argument =>
            argument.Contains("Category=ReviewBase", StringComparison.Ordinal)
            && argument.Contains("FullyQualifiedName!~Example.ContractTests.", StringComparison.Ordinal)));
        Assert.DoesNotContain(plan.Commands, command => command.Arguments.Any(argument =>
            argument.Contains("engine.Tests/", StringComparison.Ordinal)
            && argument.Contains("Example.ContractTests", StringComparison.Ordinal)));

        var selected = new VerifyCommand(VerifyEcosystem.DotNet, VerifyCommandKind.Test,
            command.WorkingSubdir, command.Arguments[1])
        {
            TestScope = ReviewBaseChecks.Scope,
            RequiredTests = command.RequiredTests,
        };
        var lint = new VerifyCommand(VerifyEcosystem.Node, VerifyCommandKind.Lint, "", "npm run lint");
        var shifted = V1ReviewPlaneEndpoints.FallbackPlan(_root, null, null, changedFiles: null,
            verifyOverride: new VerifyPlan([lint, selected], VerifyPlan.SourceProjectDefinition));
        Assert.Equal(command.StepId, Assert.Single(shifted.Commands, step => step.RequiredTests is not null).StepId);
    }

    [Fact]
    public void Affected_selection_drops_a_slice_wholly_covered_by_the_required_command()
    {
        ReviewBaseInventory(mapped: false);
        Write(ReviewBaseChecks.InventoryPath, """
            [{ "suite": "backend-routine", "paths": ["*"], "requiredClasses": ["Example.ContractTests"] }]
            """);
        var declared = VerifyCommandPlanner.Plan(_repo, null);
        var affected = DeterministicTestScope.DotNetProjectCommand(declared, DotNetBuiltProjects.Read(_repo, declared),
            "backend.Tests/OrchestratorApi.Tests.csproj", ["Example.ContractTests."])!;

        var plan = PerCardVerifyPlanner.WithReviewBase(_repo, declared,
            new StagedVerifyPlan([affected], new TestSelectionAudit()), ["backend.Tests/ContractTests.cs"]);

        Assert.Single(plan.Commands, command => command.Command == affected.Command && command.RequiredTests is not null);
        Assert.DoesNotContain(plan.Commands, command => command.Kind == VerifyCommandKind.Test
            && command.TestScope != ReviewBaseChecks.Scope);
    }

    [Fact]
    public void Fast_review_retains_an_affected_class_with_the_same_short_name_as_a_required_class()
    {
        ReviewBaseInventory(mapped: false);
        Write(ReviewBaseChecks.InventoryPath, """
            [{ "suite": "backend-routine", "paths": ["*"], "requiredClasses": ["Example.ContractTests"] }]
            """);
        Write("backend.Tests/Required/ContractTests.cs", "namespace Example;\n" + TestSource("ContractTests"));
        const string affectedPath = "backend.Tests/Affected/ContractTests.cs";
        Write(affectedPath, "namespace Another;\n" + TestSource("ContractTests"));
        Git("add", ".");
        Git("commit", "-qm", "required and affected test classes");

        var plan = Build(Settings(TestingStrategies.Fast), Commit(affectedPath), affectedPath);

        var required = Assert.Single(plan.Commands, command => command.RequiredTests is not null);
        Assert.Equal(["Example.ContractTests"], required.RequiredTests!.Classes);
        Assert.Contains("FullyQualifiedName~Example.ContractTests.", required.RequiredTests.Filter);
        var affected = Assert.Single(plan.Commands, command => command.Arguments.Any(argument =>
            argument.Contains("FullyQualifiedName~ContractTests)", StringComparison.Ordinal)));
        Assert.Contains(affected.Arguments, argument => argument.Contains(
            "FullyQualifiedName!~Example.ContractTests.", StringComparison.Ordinal));
        Assert.Equal("build-tests", affected.Aspect);
    }

    [Fact]
    public void Affected_selection_retains_a_qualified_substring_that_can_match_a_longer_class_name()
    {
        ReviewBaseInventory(mapped: false);
        Write(ReviewBaseChecks.InventoryPath, """
            [{ "suite": "backend-routine", "paths": ["*"], "requiredClasses": ["Example.ContractTests"] }]
            """);
        var declared = VerifyCommandPlanner.Plan(_repo, null);
        var affected = DeterministicTestScope.DotNetProjectCommand(declared, DotNetBuiltProjects.Read(_repo, declared),
            "backend.Tests/OrchestratorApi.Tests.csproj", ["Example.ContractTests"])!;

        var plan = PerCardVerifyPlanner.WithReviewBase(_repo, declared,
            new StagedVerifyPlan([affected], new TestSelectionAudit()), ["backend.Tests/ContractTests.cs"]);

        var retained = Assert.Single(plan.Commands, command => command.Kind == VerifyCommandKind.Test
            && command.TestScope != ReviewBaseChecks.Scope);
        Assert.Contains("FullyQualifiedName~Example.ContractTests)", retained.Command);
        Assert.Contains("FullyQualifiedName!~Example.ContractTests.", retained.Command);
    }

    [Fact]
    public void Renamed_source_uses_both_names_and_test_sources_from_the_pinned_tree()
    {
        ReviewBaseInventory(mapped: true);
        Write("backend.Tests/RenamedServiceTests.cs", TestSource("RenamedServiceTests"));
        Git("add", ".");
        Git("commit", "-qm", "companion tests");
        Git("switch", "-qc", "agent-studio/results/task");
        Git("mv", "backend/FooService.cs", "backend/RenamedService.cs");
        Write("backend/RenamedService.cs", "namespace AgentStudio;\npublic sealed class RenamedService { }\n");
        Git("add", ".");
        Git("commit", "-qm", "source rename");
        var sha = Git("rev-parse", "HEAD").Trim();
        Git("switch", "-q", "develop");
        Write("backend.Tests/CheckoutOnlyTests.cs", TestSource("CheckoutOnlyTests", "FooService"));

        var commands = Build(Settings(TestingStrategies.Fast), sha, "backend/RenamedService.cs")
            .Commands.SelectMany(command => command.Arguments).ToArray();

        var slice = Assert.Single(commands, command => command.Contains("FullyQualifiedName~FooServiceTests", StringComparison.Ordinal));
        Assert.Contains("FullyQualifiedName~RenamedServiceTests", slice);
        Assert.DoesNotContain(commands, command => command.Contains("CheckoutOnlyTests", StringComparison.Ordinal));
    }

    private static string TestSource(string name, string? reference = null)
        => $"public sealed class {name}\n{{\n    [Fact]\n    public void Runs() {{ "
            + (reference is null ? "" : $"_ = typeof({reference});") + " }\n}\n";

    /// <summary>
    /// AGT-4988 (AGT-4860): the remote review receives a synthesized command that
    /// builds a test project outside the solution the declared build builds, and
    /// keeps <c>--no-build</c> for an undeclared test project inside it.
    /// </summary>
    [Fact]
    public void Review_plan_builds_a_test_project_outside_the_built_solution()
    {
        var definition = Path.Combine(_repo, ".agent-studio", "project.yml");
        File.WriteAllText(definition, File.ReadAllText(definition)
            .Replace("    - echo build\n", "    - dotnet build app.sln --no-restore\n", StringComparison.Ordinal));
        Write("app.sln", string.Concat(new[]
        {
            "backend\\OrchestratorApi.csproj", "backend.Tests\\OrchestratorApi.Tests.csproj",
            "runner\\AgentRunner.csproj", "runner.Tests\\AgentRunner.Tests.csproj",
        }.Select(project => "Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Project\", "
            + $"\"{project}\", \"{{{Guid.NewGuid().ToString().ToUpperInvariant()}}}\"\nEndProject\n")));
        Write("runner/RunnerService.cs", "namespace AgentStudio;\npublic sealed class RunnerService { }\n");
        Write("runner.Tests/AgentRunner.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n"
            + "  <ItemGroup><ProjectReference Include=\"..\\runner\\AgentRunner.csproj\" /></ItemGroup>\n</Project>\n");
        Write("runner.Tests/RunnerServiceTests.cs",
            "namespace AgentStudio.Tests;\n" + TestSource("RunnerServiceTests", "AgentStudio.RunnerService"));
        Write("tools/dependency-map/src/DependencyMap.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        Write("tools/dependency-map/src/Planner.cs", "namespace DependencyMap;\npublic sealed class Planner { }\n");
        Write("tools/dependency-map/tests/DependencyMap.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n"
            + "  <ItemGroup><ProjectReference Include=\"..\\src\\DependencyMap.csproj\" /></ItemGroup>\n</Project>\n");
        Write("tools/dependency-map/tests/PlannerTests.cs",
            "namespace DependencyMap.Tests;\n" + TestSource("PlannerTests", "DependencyMap.Planner"));
        Git("add", ".");
        Git("commit", "-qm", "solution build and a tool outside it");
        string[] changed = ["runner/RunnerService.cs", "tools/dependency-map/src/Planner.cs"];
        Git("switch", "-qc", "agent-studio/results/task");
        foreach (var path in changed) File.AppendAllText(Path.Combine(_repo, path), "// changed\n");
        Git("add", ".");
        Git("commit", "-qm", "delivery");
        var resultSha = Git("rev-parse", "HEAD").Trim();
        Git("switch", "-q", "develop");

        var plan = Builder().Build(new TaskInfo
        {
            Id = "task", TaskKey = "task", ProjectName = "project",
            WatchPath = _repo, FolderPath = _folder, State = TaskStates.AutoReview, Mode = TaskModes.Coding,
        }, _repo, Settings(TestingStrategies.Fast), "develop", resultSha, changed, ResultRef);

        var shells = plan.Commands.Where(command => command.Arguments.Count == 2)
            .Select(command => command.Arguments[1]).ToList();
        Assert.Contains(shells, shell => shell.StartsWith(
            "dotnet test \"runner.Tests/AgentRunner.Tests.csproj\" --no-build --filter ", StringComparison.Ordinal));
        // The class selection and the fast .NET review slice both name the project.
        var dependencyMap = shells.Where(shell => shell.Contains("DependencyMap.Tests.csproj", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(dependencyMap);
        Assert.All(dependencyMap, shell =>
        {
            Assert.StartsWith("dotnet test \"tools/dependency-map/tests/DependencyMap.Tests.csproj\" --filter ", shell);
            Assert.DoesNotContain("--no-build", shell);
        });
    }

    [Fact]
    public void AffectedBackendDiffRunsTheReferencingClassesBuildAndLint()
    {
        var resultSha = Commit("backend/FooService.cs");

        var plan = Build(Settings(TestingStrategies.Fast), resultSha, "backend/FooService.cs");

        var shells = plan.Commands.Where(command => command.Arguments.Count == 2)
            .Select(command => command.Arguments[1]).ToList();
        Assert.Contains("echo build", shells);
        Assert.Contains("bash scripts/npm-frontend.sh run lint", shells);
        Assert.Contains("dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter "
            + "\"(Category!=MachineBound)&(FullyQualifiedName~FooServiceTests)\"", shells);
        Assert.Contains("dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter "
            + "\"(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard)\"", shells);
        Assert.DoesNotContain(BackendTest, shells);
        Assert.DoesNotContain(FrontendUnit, shells);
        Assert.DoesNotContain("bash scripts/npm-frontend.sh run typecheck", shells);
        Assert.Equal(TestExecutionLevels.WorkPackage, plan.TestLevel);
        Assert.Matches("^[0-9a-f]{64}$", plan.TestSelectionDigest!);
        Assert.False(plan.BuildTestDeferredToBatch);
    }

    [Theory]
    [InlineData("backend/OrchestratorApi.csproj")]
    [InlineData("runner/AgentRunner.csproj")]
    public void PackageReferenceDeliveryKeepsReleaseBuildInReviewPlans(string project)
    {
        Git("switch", "-qc", "agent-studio/results/task");
        Write(project, "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>"
            + "<PackageReference Include=\"Example\" Version=\"2.0\" />"
            + "</ItemGroup></Project>\n");
        Git("add", ".");
        Git("commit", "-qm", "package reference change");
        var sha = Git("rev-parse", "HEAD").Trim();
        Git("switch", "-q", "develop");

        var affected = Build(Settings(TestingStrategies.Fast), sha, project);
        var batch = Build(new ProjectSettings
        {
            BatchGate = new(Enabled: true, Scope: "code", ReviewTestLevel: "build-only"),
        }, sha, project);

        foreach (var plan in new[] { affected, batch })
        {
            var release = Assert.Single(plan.Commands, command => command.Arguments.Contains(
                "bash scripts/check-release-build.sh"));
            Assert.Contains(release.Aspect, new[] { "build-tests", "review-verification" });
            Assert.Equal(Contract.ReviewBaselineModes.ExitStatus, release.BaselineMode);
        }
    }

    [Fact]
    public void BackendReviewRunsDeclaredGuardsWhenClassSelectionFindsNoTest()
    {
        var verify = VerifyCommandPlanner.Plan(_repo, null);
        var selected = verify with
        {
            Commands = verify.Commands.Where(command => command.Kind != VerifyCommandKind.Test).ToArray(),
        };

        var plan = V1ReviewPlaneEndpoints.FallbackPlan(_repo, null, "develop",
            ["backend/FooService.cs"], selected);

        Assert.Contains(plan.Commands, command => command.Arguments.Contains(
            "dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter "
            + "\"(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard)\""));
        Assert.DoesNotContain(plan.Commands, command => command.Arguments.Contains(BackendTest));
    }

    [Fact]
    public void ResultsEvidenceChangeChangesSealedAspectDigest()
    {
        var resultSha = Commit("backend/FooService.cs");
        var results = Path.Combine(_folder, "results");
        Directory.CreateDirectory(results);
        var report = Path.Combine(results, "duration-comparison.md");
        File.WriteAllText(report, "Before 120 seconds, after 80 seconds.\n");
        var first = Contract.ReviewLibraryStepPolicy.Seal(
            Build(new ProjectSettings(), resultSha, "backend/FooService.cs"), resultSha);
        File.WriteAllText(report, "Before 120 seconds, after 60 seconds.\n");
        var second = Contract.ReviewLibraryStepPolicy.Seal(
            Build(new ProjectSettings(), resultSha, "backend/FooService.cs"), resultSha);

        var firstAspect = Assert.Single(first.Commands, command => command.Aspect == "requirement-fit");
        var secondAspect = Assert.Single(second.Commands, command => command.Aspect == "requirement-fit");
        Assert.Contains("Before 120 seconds, after 80 seconds", firstAspect.Prompt);
        Assert.NotEqual(firstAspect.LibraryStep!.Digest, secondAspect.LibraryStep!.Digest);
    }

    [Fact]
    public void BackendReviewRunsGuardsWhenThePlanBuilderResolvesTheDiff()
    {
        var resultSha = Commit("backend/FooService.cs");
        var plan = Builder().Build(new TaskInfo
        {
            Id = "task", TaskKey = "task", ProjectName = "project",
            WatchPath = _repo, FolderPath = _folder, State = TaskStates.AutoReview,
        }, _repo, new ProjectSettings(), "develop", resultSha,
            changedFiles: null, immutableResultRef: ResultRef);

        Assert.Contains(plan.Commands, command => command.Arguments.Contains(
            "dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter "
            + "\"(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard)\""));
    }

    [Theory]
    [InlineData("merge", 0, 4)]
    [InlineData("code", 4, 0)]
    [InlineData("status", 2, 2)]
    public void PassedDeliveryOwnChangeControlsContentReview(
        string round, int expectedAgentCommands, int expectedCarriedVerdicts)
    {
        var previousSha = Commit("backend/FooService.cs");
        var previousBase = Git("merge-base", "develop", previousSha).Trim();
        RecordPassedReview(previousSha, previousBase);

        Write("backend/Unrelated.cs", "namespace AgentStudio; public class Unrelated { }\n");
        Git("add", ".");
        Git("commit", "-qm", "integration change");
        Git("switch", "-q", "agent-studio/results/task");
        Git("merge", "-q", "develop");
        if (round == "code")
        {
            File.AppendAllText(Path.Combine(_repo, "backend/FooService.cs"), "// another line\n");
            Git("add", ".");
            Git("commit", "-qm", "change card code");
        }
        else if (round == "status")
        {
            Write("status.md", "Delivery evidence updated.\n");
            Git("add", ".");
            Git("commit", "-qm", "update status");
        }
        var resultSha = Git("rev-parse", "HEAD").Trim();
        Git("switch", "-q", "develop");

        var plan = Builder().Build(new TaskInfo
        {
            Id = "task", TaskKey = "task", ProjectName = "project",
            WatchPath = _repo, FolderPath = _folder, State = TaskStates.AutoReview,
        }, _repo, new ProjectSettings(), "develop", resultSha, null, ResultRef);

        var agents = plan.Commands.Where(command =>
            Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind)).ToArray();
        Assert.Equal(expectedAgentCommands, agents.Length);
        Assert.Equal(expectedCarriedVerdicts, plan.CarriedVerdicts?.Count ?? 0);
        if (round == "status")
            Assert.Equal(["requirement-fit", "tests-and-evidence"],
                agents.Select(command => command.Aspect).Order(StringComparer.Ordinal).ToArray());
        if (round == "merge")
            Assert.All(plan.CarriedVerdicts!, verdict => Assert.Equal("review-1", verdict.CarriedOverFrom));
        Assert.Contains(plan.Commands, command => command.Aspect == "build-tests");
    }

    /// <summary>
    /// AGT-3968: after a passing review, a round whose new commits are only a
    /// merge of develop plus its conflict resolution reviews the resolution.
    /// One aspect reviews the resolved files; the aspects that passed on the
    /// unchanged work are carried over; build and tests still run.
    /// </summary>
    [Fact]
    public void MergeOnlyRoundAfterAPassReviewsOnlyTheResolution()
    {
        var previousSha = Commit("backend/FooService.cs");
        var previousBase = Git("merge-base", "develop", previousSha).Trim();
        RecordPassedReview(previousSha, previousBase);

        File.AppendAllText(Path.Combine(_repo, "backend/FooService.cs"), "// develop line\n");
        Write("backend/Unrelated.cs", "namespace AgentStudio; public class Unrelated { }\n");
        Git("add", ".");
        Git("commit", "-qm", "integration change in the same place");
        Git("switch", "-q", "agent-studio/results/task");
        var merge = Process.Start(new ProcessStartInfo("git", ["merge", "-q", "develop"])
        {
            WorkingDirectory = _repo, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        merge.WaitForExit();
        Assert.NotEqual(0, merge.ExitCode);
        var resolved = File.ReadAllLines(Path.Combine(_repo, "backend/FooService.cs"))
            .Where(line => !line.StartsWith("<<<<<<<", StringComparison.Ordinal)
                && !line.StartsWith("=======", StringComparison.Ordinal)
                && !line.StartsWith(">>>>>>>", StringComparison.Ordinal))
            .Select(line => line == "// changed" ? "// changed, kept next to develop" : line);
        File.WriteAllLines(Path.Combine(_repo, "backend/FooService.cs"), resolved);
        Git("add", ".");
        Git("commit", "-qm", "merge develop and resolve");
        var resultSha = Git("rev-parse", "HEAD").Trim();
        Git("switch", "-q", "develop");

        var plan = Builder().Build(new TaskInfo
        {
            Id = "task", TaskKey = "task", ProjectName = "project",
            WatchPath = _repo, FolderPath = _folder, State = TaskStates.AutoReview,
        }, _repo, new ProjectSettings(), "develop", resultSha, null, ResultRef);

        var agent = Assert.Single(plan.Commands, command =>
            Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind));
        Assert.Equal(RemoteReviewPlanBuilder.MergeResolutionAspect, agent.Aspect);
        Assert.Contains("## Merge resolution to review", agent.Prompt);
        Assert.Contains("backend/FooService.cs", agent.Prompt);
        Assert.DoesNotContain("backend/Unrelated.cs", agent.Prompt![agent.Prompt.IndexOf("## Merge resolution", StringComparison.Ordinal)..]);
        Assert.Equal(["documentation-impact", "requirement-fit", "tests-and-evidence"],
            plan.CarriedVerdicts!.Select(verdict => verdict.Aspect).Order(StringComparer.Ordinal).ToArray());
        Assert.All(plan.CarriedVerdicts!, verdict => Assert.Equal("review-1", verdict.CarriedOverFrom));
        Assert.Contains(plan.Commands, command => command.Aspect == "build-tests");

        // The same delivery with an own commit after the merge is reviewed in full.
        Git("switch", "-q", "agent-studio/results/task");
        Write("backend/Other.cs", "namespace AgentStudio; public class Other { }\n");
        Git("add", ".");
        Git("commit", "-qm", "more card work");
        var withWork = Git("rev-parse", "HEAD").Trim();
        Git("switch", "-q", "develop");
        var full = Builder().Build(new TaskInfo
        {
            Id = "task", TaskKey = "task", ProjectName = "project",
            WatchPath = _repo, FolderPath = _folder, State = TaskStates.AutoReview,
        }, _repo, new ProjectSettings(), "develop", withWork, null, ResultRef);
        Assert.Equal(4, full.Commands.Count(command => Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind)));
        Assert.Empty(full.CarriedVerdicts ?? []);
    }

    [Theory]
    [InlineData("empty", "echo backend-build", "echo backend-test")]
    [InlineData("merge", "echo backend-build", "echo backend-test")]
    [InlineData("own", "echo frontend-build", "echo frontend-test")]
    public void RedeliveryPlansBuildAndTestsForTheCardChange(
        string round, string expectedBuild, string expectedTest)
    {
        Write(".agent-studio/project.yml", """
            schemaVersion: 1
            stack: [custom]
            commands:
              prepare: .agent-studio/prepare
              build: [echo backend-build, echo frontend-build]
              test: [echo backend-test, echo frontend-test]
            testSuites:
              - id: backend
                category: routine
                expectedDurationSeconds: 1
                command: echo backend-test
              - id: frontend
                category: routine
                expectedDurationSeconds: 1
                command: echo frontend-test
            testSelection:
              - paths: [backend/]
                suites: [backend]
                build: [0]
              - paths: [frontend/]
                suites: [frontend]
                build: [1]
            """);
        Git("add", ".");
        Git("commit", "-qm", "declare affected suites");

        const string backendPath = "backend/FooService.cs";
        const string frontendPath = "frontend/src/app.ts";
        var previousSha = Commit(backendPath);
        var previousBase = Git("rev-parse", "develop").Trim();
        var settings = Settings(TestingStrategies.Strict);
        var firstPlan = Build(settings, previousSha, backendPath);
        Assert.Equal(["echo backend-build", "echo backend-test"], GateCommands(firstPlan));
        RecordPassedReview(previousSha, previousBase);

        if (round == "merge")
        {
            // Publish the card's content without making its original commit an ancestor.
            Git("cherry-pick", "-x", previousSha);
            Write(frontendPath, "export const app = 2;\n");
            Git("add", ".");
            Git("commit", "-qm", "advance integration independently");
        }
        else
            Git("merge", "--ff-only", previousSha);

        Git("switch", "-q", "agent-studio/results/task");
        if (round == "merge")
            Git("merge", "-q", "develop");
        else if (round == "own")
        {
            Write(frontendPath, "export const app = 3;\n");
            Git("add", ".");
            Git("commit", "-qm", "change card code");
        }
        else
            Git("commit", "--allow-empty", "-qm", "deliver again");
        var resultSha = Git("rev-parse", "HEAD").Trim();
        Git("switch", "-q", "develop");

        if (round == "merge")
            Assert.Empty(RemoteReviewPlanBuilder.ReadMergeOnlyRound(_repo, previousSha, resultSha, "develop")!
                .ResolutionFiles);
        Assert.Equal(round == "own" ? frontendPath : "", Git("diff", "--name-only", $"develop...{resultSha}").Trim());

        var deliverySettings = round == "own" ? settings
            : settings with { BatchGate = new(Enabled: true, Scope: "code") };
        var plan = Build(deliverySettings, resultSha, round == "own" ? frontendPath : null);

        Assert.Equal([expectedBuild, expectedTest], GateCommands(plan));
        Assert.Contains("build-tests", plan.RequiredAspects);
        Assert.False(plan.BuildTestDeferredToBatch);
        Assert.DoesNotContain(plan.CarriedVerdicts ?? [], verdict => verdict.Aspect == "build-tests");

        static string[] GateCommands(Contract.ReviewPlanDto plan)
            => plan.Commands.Where(command => command.Aspect == "build-tests")
                .SelectMany(command => command.Arguments.Skip(1)).ToArray();
    }

    private void RecordPassedReview(string resultSha, string mergeBase)
    {
        var report = new Contract.ReviewReportRequest(
            "executor", "instance", "lease", 1, "report-1", "Pass", null, null,
            new Contract.ReviewWorkspaceProofDto("repo", resultSha, resultSha, resultSha,
                false, false, "workspace", "namespace", MergeBaseSha: mergeBase),
            new Contract.ReviewEnvironmentDto("host", "executor", "instance", "linux", "x64", "test",
                new Dictionary<string, string>(), new Dictionary<string, string>()),
            [], [],
            new[] { "build-tests", "requirement-fit", "code-quality", "documentation-impact", "tests-and-evidence" }
                .Select(aspect => new Contract.ReviewVerdictDto(aspect, "pass", "clean", "Passed."))
                .ToArray(),
            BriefSha256: BriefVersionStore.ReadOrCreate(_folder));
        RemoteReviewSettlementJournal.Write(_folder, new RemoteReviewSettlementEntry
        {
            AttemptId = "review-1", TaskKey = "task", IdempotencyKey = "report-1",
            ReportSha256 = RemoteReviewSettlementJournal.Hash(report), Report = report,
            ReceivedAtUtc = new DateTime(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc),
        });
    }

    [Fact]
    public void AgentStudioTestOnlyDiffRunsTheChangedClassAndBuild()
    {
        Write("backend.Tests/Delivery/FocusedTests.cs",
            "namespace AgentStudio.Tests;\npublic sealed class FocusedTests { [Fact] public void Runs() { } }\n");
        Git("add", ".");
        Git("commit", "-qm", "focused test baseline");
        var sha = Commit("backend.Tests/Delivery/FocusedTests.cs");

        var plan = Build(Settings(TestingStrategies.Fast), sha,
            "backend.Tests/Delivery/FocusedTests.cs");

        Assert.Contains(plan.Commands, command => command.Aspect == "build-tests"
            && command.Arguments.Contains("echo build"));
        Assert.Contains(plan.Commands, command => command.Arguments.Any(argument =>
            argument.Contains("FullyQualifiedName~FocusedTests", StringComparison.Ordinal)));
        Assert.False(plan.BuildTestDeferredToBatch);
    }

    [Theory]
    [InlineData("fast")]
    [InlineData("strict")]
    public void SharedTestHelperRunsFullProjectSuiteWithoutFixedChecks(string strategy)
    {
        Write("backend.Tests/SharedFixtureTests.cs", "namespace AgentStudio.Tests;\npublic sealed class SharedFixtureTests { }\n");
        Git("add", ".");
        Git("commit", "-qm", "shared test fixture");
        var sha = Commit("backend.Tests/SharedFixtureTests.cs");

        var plan = Build(Settings(strategy), sha,
            "backend.Tests/SharedFixtureTests.cs");

        Assert.Contains(plan.Commands, command => command.Arguments.Contains(BackendTest));
        Assert.Contains(plan.Commands, command => command.Arguments.Contains("echo build"));
    }

    [Theory]
    [InlineData("tests/TokenEconomy.Tests/WebsiteCostFrontierDataTests.cs")]
    [InlineData("tests/TokenEconomy.Tests/TokenEconomy.Tests.csproj")]
    public void LibraryTestDiffKeepsRoutineProjectSuiteAndBuild(string changed)
    {
        Write("src/TokenEconomy/TokenEconomy.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        Write("tests/TokenEconomy.Tests/TokenEconomy.Tests.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>"
            + "<ItemGroup><ProjectReference Include=\"../../src/TokenEconomy/TokenEconomy.csproj\" /></ItemGroup></Project>\n");
        Write("tests/TokenEconomy.Tests/WebsiteCostFrontierDataTests.cs",
            "namespace TokenEconomy.Tests;\npublic sealed class WebsiteCostFrontierDataTests { [Fact] public void Runs() { } }\n");
        Write(".agent-studio/project.yml",
            "schemaVersion: 1\nstack: [dotnet]\ntoolVersions:\ncommands:\n"
            + "  prepare: .agent-studio/prepare\n  build: []\n  test:\n"
            + "    - dotnet test tests/TokenEconomy.Tests/TokenEconomy.Tests.csproj --no-build --filter Category!=MachineBound\n"
            + "  lint: []\ntestSuites: []\ncachePaths: []\ncapabilities: [git]\nenvironment: {}\n");
        Git("add", ".");
        Git("commit", "-qm", "token economy project definition");
        var sha = Commit(changed);

        var plan = Build(Settings(TestingStrategies.Fast), sha, changed);

        Assert.Contains(plan.Commands, command => command.Arguments.Contains(
            "dotnet test tests/TokenEconomy.Tests/TokenEconomy.Tests.csproj --no-build --filter Category!=MachineBound"));
        Assert.Contains(plan.Commands, command => command.Arguments.Any(argument =>
            argument.Contains("dotnet build", StringComparison.Ordinal)));
    }

    [Fact]
    public void DocumentationOnlyDiffDoesNotSynthesizeACompiledBuild()
    {
        Write("docs/notes.md", "Notes.\n");
        Git("add", ".");
        Git("commit", "-qm", "documentation baseline");
        var sha = Commit("docs/notes.md");

        var plan = Build(Settings(TestingStrategies.Fast), sha, "docs/notes.md");

        Assert.DoesNotContain(plan.Commands, command => command.Arguments.Any(argument =>
            argument.StartsWith("dotnet build", StringComparison.Ordinal)));
    }

    [Fact]
    public void AffectedFrontendDiffKeepsTypeCheckAndUnnarrowedUnitSuite()
    {
        var resultSha = Commit("frontend/src/app.ts");

        var plan = Build(Settings(TestingStrategies.Fast), resultSha, "frontend/src/app.ts");

        var typecheck = Assert.Single(plan.Commands, command =>
            command.Arguments.Contains("bash scripts/npm-frontend.sh run typecheck"));
        Assert.Equal("lint", typecheck.Aspect);
        Assert.Equal(Contract.ReviewBaselineModes.ExitStatus, typecheck.BaselineMode);
        Assert.Contains(plan.Commands, command => command.Arguments.Contains(FrontendUnit));
        Assert.DoesNotContain(plan.Commands, command =>
            command.Arguments.Any(argument => argument.StartsWith("dotnet test", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Fast_review_selects_the_pinned_template_owner_and_barrel_consumer(bool deferred, bool mapped)
    {
        Write("frontend/package.json", """{"scripts":{"test:ci":"node scripts/run-unit-tests.mjs"}}""");
        Write("frontend/src/app/child/child.component.ts", """
            @Component({templateUrl: './view.html'}) export class Child {}
            """);
        Write("frontend/src/app/child/view.html", "<p>Old</p>");
        Write("frontend/src/app/child/child.component.spec.ts", "it('renders', () => {});");
        Write("frontend/src/app/child/lazy.ts", "export { Child as PublicChild } from './child.component';");
        Write("frontend/src/app/parent/parent.ts", "import { PublicChild as Rendered } from '../child/lazy'; export class Parent {}");
        Write("frontend/src/app/parent/parent.spec.ts", "it('renders', () => {});");
        Write("frontend/src/app/app.spec.ts", "it('app', () => {});");
        Write("frontend/src/app/features/studio-shell/studio-shell.component.spec.ts", "it('shell', () => {});");
        Write("frontend/src/app/features/task-detail/task-detail.spec.ts", "it('detail', () => {});");
        if (mapped)
            File.AppendAllText(Path.Combine(_repo, ".agent-studio/project.yml"), """

                testSelection:
                  - paths: [frontend/]
                    suites: [frontend-unit]
                    build: [0]
                    lint: [0]
                """);
        Git("add", ".");
        Git("commit", "-qm", "frontend baseline");
        Git("switch", "-qc", "agent-studio/results/task");
        Git("mv", "frontend/src/app/child/child.component.ts", "frontend/src/app/child/renamed.component.ts");
        Git("mv", "frontend/src/app/child/child.component.spec.ts", "frontend/src/app/child/renamed.component.spec.ts");
        Write("frontend/src/app/child/lazy.ts", "export { Child as PublicChild } from './renamed.component';");
        Write("frontend/src/app/parent/result-only.spec.ts", "import { PublicChild } from '../child/lazy'; it('uses child', () => {});");
        Git("add", ".");
        Git("commit", "-qm", "rename child");
        var sha = Git("rev-parse", "HEAD").Trim();
        Git("switch", "-q", "develop");
        var changed = new[] { "frontend/src/app/child/child.component.ts", "frontend/src/app/child/renamed.component.ts",
            "frontend/src/app/child/child.component.spec.ts", "frontend/src/app/child/renamed.component.spec.ts",
            "frontend/src/app/child/view.html", "frontend/src/app/child/lazy.ts" };
        var settings = Settings(TestingStrategies.Fast);
        if (deferred) settings = settings with
        {
            BatchGate = new(Enabled: true, Scope: "code", ReviewTestLevel: "build-only"),
        };
        var plan = Builder().Build(new TaskInfo
        {
            Id = "task", TaskKey = "task", ProjectName = "project", WatchPath = _repo,
            FolderPath = _folder, State = TaskStates.AutoReview, Mode = TaskModes.Coding,
        }, _repo, settings, "develop", sha, changed, ResultRef);
        var angular = Assert.Single(plan.Commands, command => command.Arguments.Any(argument => argument.Contains("--include=")));
        var shell = string.Join(" ", angular.Arguments);
        foreach (var spec in new[] { "src/app/child/renamed.component.spec.ts", "src/app/parent/parent.spec.ts",
                     "src/app/parent/result-only.spec.ts", "src/app/app.spec.ts",
                     "src/app/features/studio-shell/studio-shell.component.spec.ts", "src/app/features/task-detail/task-detail.spec.ts" })
            Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(shell, System.Text.RegularExpressions.Regex.Escape(spec)).Count);
        Assert.Contains("npm run test:ci --", shell);
        Assert.DoesNotContain("child/child.component.spec.ts", shell);
        Assert.DoesNotContain(plan.Commands, command => command.Arguments.Contains(FrontendUnit));
        Assert.Equal(TestExecutionLevels.WorkPackage, plan.TestLevel);
    }

    [Fact]
    public void Strict_frontend_review_keeps_the_declared_unit_suite()
    {
        Write("frontend/src/app/app.spec.ts", "it('app', () => {});");
        var sha = Commit("frontend/src/app.ts");
        var plan = Build(Settings(TestingStrategies.Strict), sha, "frontend/src/app.ts");
        Assert.Contains(plan.Commands, command => command.Arguments.Contains(FrontendUnit));
        Assert.DoesNotContain(plan.Commands, command => command.Arguments.Any(argument => argument.Contains("--include=")));
    }

    [Theory]
    [InlineData("docs/notes.md", null)]
    [InlineData("frontend/README.md", null)]
    [InlineData("frontend/src/app/app.spec.ts", TaskModes.Research)]
    public void Documentation_and_report_only_deliveries_do_not_add_an_Angular_slice(string changed, string? mode)
    {
        Write("frontend/src/app/app.spec.ts", "it('app', () => {});");
        Git("add", ".");
        Git("commit", "-qm", "Angular test baseline");
        Write(changed, "Notes");
        var sha = Commit(changed);
        var plan = Build(Settings(TestingStrategies.Fast), sha, changed, mode);
        Assert.DoesNotContain(plan.Commands, command => command.Arguments.Any(argument => argument.Contains("--include=")));
        if (mode is null) Assert.DoesNotContain(plan.Commands, command => command.Arguments.Contains(FrontendUnit));
    }

    [Fact]
    public void FastChecksFollowTheTouchedPackages()
    {
        var verify = VerifyCommandPlanner.Plan(_repo, null);

        var backend = FastCheckPlanner.Plan(_repo, verify, ["backend/FooService.cs"]);
        Assert.Empty(backend.Commands);
        Assert.Contains("fast check type check: the build commands compile the touched .NET projects", backend.Reasons);
        Assert.Contains("fast check format: no .NET format check is declared", backend.Reasons);

        var frontend = FastCheckPlanner.Plan(_repo, verify, ["frontend/src/app.ts"]);
        var command = Assert.Single(frontend.Commands);
        Assert.Equal("bash scripts/npm-frontend.sh run typecheck", command.Command);
        Assert.Equal(VerifyCommandKind.Lint, command.Kind);
        Assert.Equal("", command.WorkingSubdir);
        Assert.Contains("fast check format: frontend/ declares no 'format:check' script", frontend.Reasons);

        // A package without a declared invocation runs its own scripts in place.
        Write("web/package.json",
            "{\"scripts\":{\"lint\":\"eslint .\",\"typecheck\":\"tsc\",\"format:check\":\"prettier --check .\"}}");
        Git("add", "web/package.json");
        var web = FastCheckPlanner.Plan(_repo, verify with { Commands = [] }, ["web/index.ts"]);
        Assert.Equal(["npm run lint", "npm run typecheck", "npm run format:check"],
            web.Commands.Select(item => item.Command));
        Assert.All(web.Commands, item => Assert.Equal("web", item.WorkingSubdir));
    }

    private Contract.ReviewPlanDto Build(ProjectSettings? settings, string resultSha, string? changed, string? mode = null,
        bool pilot = false, Microsoft.Extensions.Logging.ILogger<RemoteReviewPlanBuilder>? measurement = null)
        => Builder(pilot, measurement).Build(new TaskInfo
        {
            Id = "task", TaskKey = "task", ProjectName = "project",
            WatchPath = _repo, FolderPath = _folder, State = TaskStates.AutoReview,
            Mode = mode ?? TaskModes.Coding,
        }, _repo, settings, "develop", resultSha, changed is null ? null : [changed], ResultRef);

    private static ProjectSettings Settings(string strategy)
        => new() { Testing = new ProjectTestingSettings { Strategy = strategy } };

    // The deep-review receipt names its own attempt; the rest of the plan is
    // the byte-identity subject.
    private static string Json(Contract.ReviewPlanDto plan)
        => JsonSerializer.Serialize(plan with { DeepReviewDecision = null });

    private static RemoteReviewPlanBuilder Builder(bool pilot = false,
        Microsoft.Extensions.Logging.ILogger<RemoteReviewPlanBuilder>? measurement = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RemoteReview:UseBudgetedDotNetScope"] = pilot.ToString(),
            ["RemoteReview:MeasureDotNetReferenceSelection"] = (measurement is not null).ToString(),
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var aspects = new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance);
        return new RemoteReviewPlanBuilder(aspects, config, git, new FakeTimeProvider(), measurement);
    }

    private void Repository()
    {
        Git("init", "-q", "-b", "develop");
        Git("config", "user.email", "per-card@example.invalid");
        Git("config", "user.name", "Per Card");
        Git("config", "core.autocrlf", "false");
        Write(".agent-studio/prepare", "#!/bin/sh\nexit 0\n");
        Write(".agent-studio/project.yml",
            "schemaVersion: 1\nstack: [custom]\ntoolVersions:\ncommands:\n"
            + "  prepare: .agent-studio/prepare\n  build:\n    - echo build\n"
            + "    - bash scripts/check-release-build.sh\n  test:\n"
            + $"    - {BackendTest}\n    - {FrontendUnit}\n"
            + "  lint:\n    - bash scripts/npm-frontend.sh run lint\n"
            + "testSuites:\n  - id: frontend-unit\n    category: routine\n    expectedDurationSeconds: 360\n"
            + $"    command: {FrontendUnit}\n"
            + "cachePaths:\ncapabilities: [linux]\nenvironment:\n");
        Write("scripts/npm-frontend.sh", "#!/bin/sh\nexit 0\n");
        Write("scripts/check-release-build.sh", "#!/bin/sh\nexit 0\n");
        Write("frontend/package.json",
            "{\"scripts\":{\"lint\":\"ng lint\",\"typecheck\":\"tsc --noEmit\",\"test:ci\":\"ng test\"}}");
        Write("frontend/src/app.ts", "export const app = 1;\n");
        Write("global.json", "{}\n");
        Write("backend/OrchestratorApi.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        Write("runner/AgentRunner.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        Write("backend/FooService.cs", "namespace AgentStudio;\npublic sealed class FooService { }\n");
        Write("backend.Tests/OrchestratorApi.Tests.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n"
            + "  <ItemGroup><ProjectReference Include=\"..\\backend\\OrchestratorApi.csproj\" /></ItemGroup>\n"
            + "</Project>\n");
        Write("backend.Tests/FooServiceTests.cs",
            "namespace AgentStudio.Tests;\npublic sealed class FooServiceTests\n{\n"
            + "    [Fact]\n    public void Runs() => _ = new FooService();\n}\n");
        foreach (var name in new[] { "BarTests", "BazTests", "QuxTests" })
            Write($"backend.Tests/{name}.cs",
                $"namespace AgentStudio.Tests;\npublic sealed class {name}\n{{\n    [Fact]\n    public void Runs() {{ }}\n}}\n");
        Git("add", ".");
        Git("commit", "-qm", "base");
    }

    /// <summary>Commits a change to <paramref name="path"/> on the result branch and returns to develop.</summary>
    private string Commit(string path)
    {
        Git("switch", "-qc", "agent-studio/results/task");
        File.AppendAllText(Path.Combine(_repo, path), path.EndsWith(".json", StringComparison.Ordinal)
            ? "\n" : path.EndsWith(".csproj", StringComparison.Ordinal) ? "<!-- changed -->\n" : "// changed\n");
        Git("add", ".");
        Git("commit", "-qm", "delivery");
        var sha = Git("rev-parse", "HEAD").Trim();
        Git("switch", "-q", "develop");
        return sha;
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_repo, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private string Git(params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {error}");
        return output;
    }
}
