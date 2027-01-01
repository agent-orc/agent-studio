using System.Diagnostics;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5527: a fast review runs the build commands its changed paths and
/// selected tests need, and leaves the Release check to the integration step.
/// These tests build the plan from a real repository;
/// <see cref="BuildCommandScopeTests"/> covers the rules without a process.
/// </summary>
public sealed class ReviewBuildScopeTests : IDisposable
{
    private const string Solution = "dotnet build agent-taskboard.sln --no-restore";
    private const string Frontend = "bash scripts/npm-frontend.sh run build";
    private const string Release = "bash scripts/check-release-build.sh";
    private const string BackendTest = "dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter Category!=MachineBound";
    private const string FrontendTest = "bash scripts/npm-frontend.sh run test:ci";
    private const string BackendPath = "backend/FooService.cs";
    private const string FrontendPath = "frontend/src/app.ts";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "review-build-scope-" + Guid.NewGuid().ToString("N"));
    private readonly string _repo;
    private readonly string _task;

    public ReviewBuildScopeTests()
    {
        _repo = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        _task = Directory.CreateDirectory(Path.Combine(_root, "task")).FullName;
        File.WriteAllText(Path.Combine(_task, "prompt.md"), "Change the product.\n");
        Git("init", "-q", "-b", "develop");
        Git("config", "user.email", "build-scope@example.invalid");
        Git("config", "user.name", "Build Scope");
        Git("config", "core.autocrlf", "false");
        Write(".agent-studio/prepare", "#!/bin/sh\nexit 0\n");
        Write(".agent-studio/prepare-integration.sh", "#!/bin/sh\nexit 0\n");
        WriteDefinition(Solution);
        Write(".nvmrc", "22\n");
        Write("scripts/npm-frontend.sh", "#!/bin/sh\nexit 0\n");
        Write("scripts/check-release-build.sh", "#!/bin/sh\nexit 0\n");
        Write("scripts/other.sh", "#!/bin/sh\nexit 0\n");
        Write("docs/old.md", "Old.\n");
        Write("frontend/package.json", """{"scripts":{"build":"ng build","test:ci":"ng test"}}""");
        Write(FrontendPath, "export const app = 1;\n");
        Write("agent-taskboard.sln", string.Concat(new[] { "backend\\OrchestratorApi.csproj", "backend.Tests\\OrchestratorApi.Tests.csproj" }
            .Select(project => "Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Project\", "
                + $"\"{project}\", \"{{{Guid.NewGuid()}}}\"\nEndProject\n")));
        Write("backend/OrchestratorApi.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        Write(BackendPath, "namespace AgentStudio;\npublic sealed class FooService { }\n");
        Write("backend.Tests/OrchestratorApi.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n"
            + "  <ItemGroup><ProjectReference Include=\"..\\backend\\OrchestratorApi.csproj\" /></ItemGroup>\n</Project>\n");
        Write("backend.Tests/FooServiceTests.cs", "namespace AgentStudio.Tests;\npublic sealed class FooServiceTests\n{\n"
            + "    [Fact]\n    public void Runs() => _ = new FooService();\n}\n");
        Git("add", ".");
        Git("commit", "-qm", "base");
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Backend_change_runs_the_solution_build_and_lists_both_omitted_builds()
    {
        var plan = Review(TestingStrategies.Fast, Deliver(BackendPath), BackendPath);

        Assert.Equal([Solution], Builds(plan));
        Assert.Contains(Shells(plan), shell => shell.StartsWith("dotnet test", StringComparison.Ordinal));
        Assert.Equal(
            [
                new ReviewOmittedBuildDto(Frontend, BuildCommandScope.OutOfScopeReason),
                new ReviewOmittedBuildDto(Release, BuildCommandScope.IntegrationReason, RunsAtIntegration: true),
            ], plan.SuiteSelection!.OmittedBuilds!);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Frontend_change_with_selected_dotnet_tests_keeps_the_solution_build()
    {
        var settings = new ProjectSettings
        {
            Testing = new ProjectTestingSettings { Strategy = TestingStrategies.Fast },
            TestExecution = new TestExecutionPolicy
            {
                FolderToTestProjects = [new TestFolderMapping
                {
                    Folder = "frontend", TestProjects = ["backend.Tests/OrchestratorApi.Tests.csproj"],
                }],
            },
        };

        var plan = Review(settings, Deliver(FrontendPath), FrontendPath);

        Assert.Contains(Shells(plan), shell => shell.StartsWith("dotnet test", StringComparison.Ordinal)
            && shell.Contains("--no-build", StringComparison.Ordinal));
        Assert.Equal([Solution, Frontend], Builds(plan));
        Assert.Equal([new ReviewOmittedBuildDto(Release, BuildCommandScope.OutOfScopeReason)],
            plan.SuiteSelection!.OmittedBuilds!);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Frontend_change_without_dotnet_tests_runs_only_the_frontend_build()
    {
        var plan = Review(TestingStrategies.Fast, Deliver(FrontendPath), FrontendPath);

        Assert.DoesNotContain(Shells(plan), shell => shell.StartsWith("dotnet test", StringComparison.Ordinal));
        Assert.Equal([Frontend], Builds(plan));
        Assert.Equal([Solution, Release], plan.SuiteSelection!.OmittedBuilds!.Select(build => build.Command));
        Assert.DoesNotContain(plan.SuiteSelection.OmittedBuilds!, build => build.RunsAtIntegration);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(TestingStrategies.Fast, "scripts/other.sh")]
    [InlineData(TestingStrategies.Balanced, null)]
    [InlineData(TestingStrategies.Strict, null)]
    public void Unscoped_path_and_other_strategies_keep_every_build(string strategy, string? extraPath)
    {
        string[] paths = extraPath is null ? [BackendPath] : [BackendPath, extraPath];

        var plan = Review(strategy, Deliver(paths), paths);

        Assert.Equal([Solution, Frontend, Release], Builds(plan));
        Assert.Null(plan.SuiteSelection?.OmittedBuilds);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Project_without_scopes_keeps_every_build()
    {
        const string build = "dotnet build agent-taskboard.sln";
        WriteDefinition(build);
        Git("commit", "-qam", "a layout without built-in scopes");

        var plan = Review(TestingStrategies.Fast, Deliver(BackendPath), BackendPath);

        Assert.Equal([build, Frontend, Release], Builds(plan));
        Assert.Null(plan.SuiteSelection?.OmittedBuilds);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public void Document_beside_code_is_looked_up_in_the_delivery(bool deleted)
    {
        var document = deleted ? "docs/old.md" : "docs/new.md";
        Git("switch", "-qc", "agent-studio/results/task");
        File.AppendAllText(Path.Combine(_repo, BackendPath), "// changed\n");
        if (deleted) File.Delete(Path.Combine(_repo, document));
        else Write(document, "New.\n");
        var sha = CommitAndReturn();

        var plan = Review(TestingStrategies.Fast, sha, BackendPath, document);

        Assert.Equal(deleted ? [Solution, Frontend, Release] : new[] { Solution }, Builds(plan));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Batched_review_keeps_the_release_check()
    {
        var settings = new ProjectSettings
        {
            Testing = new ProjectTestingSettings { Strategy = TestingStrategies.Fast },
            BatchGate = new(Enabled: true, Scope: "code", ReviewTestLevel: "build-only"),
        };

        var plan = Review(settings, Deliver(BackendPath), BackendPath);

        Assert.True(plan.BuildTestDeferredToBatch);
        Assert.Equal([Solution, Release], Builds(plan));
        Assert.DoesNotContain(plan.SuiteSelection!.OmittedBuilds!, build => build.RunsAtIntegration);
    }

    /// <summary>The path from the review plan to the gate: a green review must not stand in for the check it left out.</summary>
    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(BackendPath, false)]
    [InlineData(FrontendPath, true)]
    public void Settled_review_is_reused_only_when_it_left_no_build_to_integration(string path, bool reused)
    {
        var sha = Deliver(path);
        var plan = Review(TestingStrategies.Fast, sha, path);
        var tree = Git("rev-parse", $"{sha}^{{tree}}").Trim();
        var at = new DateTime(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc);
        var review = new AgentStudio.Shared.ReviewAttemptDto("review", "task", "repo", "run", null,
            new AgentStudio.Shared.ReviewSubjectDto("subject", "repo", sha, "run", new string('d', 64), "policy", [], at, Plan: plan),
            AttemptLifecycleState.Completed, null, 1, 0, at, at, ReviewTerminalOutcome.Pass, null, null, null, []);
        var report = new ReviewReportRequest("reviewer", "instance", "lease", 1, "key", "Pass", null, null,
            new ReviewWorkspaceProofDto("repo", sha, sha, tree, false, false, "workspace", "ns", IntegrationRef: "develop"),
            new ReviewEnvironmentDto("host", "reviewer", "instance", "linux", "x64", "10.0",
                new Dictionary<string, string>(), new Dictionary<string, string>()), [], [], []);

        V1ReviewPlaneEndpoints.WriteReviewVerification(new TaskInfo { Id = "task", FolderPath = _task },
            review, report, RemoteBuildTestGateClass.Passed, at);
        var decision = IntegrationGateReusePolicy.Decide(new(true, ReviewVerificationStore.Read(_task), "develop",
            null, true, false, tree, CompileOnlyRequired: true));

        Assert.Equal(reused, decision.Reused);
        if (!reused) Assert.Contains(Release, decision.Reason);
    }

    private ReviewPlanDto Review(string strategy, string sha, params string[] paths)
        => Review(new ProjectSettings { Testing = new ProjectTestingSettings { Strategy = strategy } }, sha, paths);

    private ReviewPlanDto Review(ProjectSettings settings, string sha, params string[] paths)
    {
        var config = new ConfigurationBuilder().Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var builder = new RemoteReviewPlanBuilder(
            new AspectRunnerService(new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance),
                NullLogger<AspectRunnerService>.Instance),
            config, new GitService(NullLogger<GitService>.Instance, scanner, config), new FakeTimeProvider(), null);
        return builder.Build(new TaskInfo
        {
            Id = "task", TaskKey = "task", ProjectName = "project", WatchPath = _repo, FolderPath = _task,
            State = TaskStates.AutoReview, Mode = TaskModes.Coding,
        }, _repo, settings, "develop", sha, paths, "refs/heads/agent-studio/results/task");
    }

    private static string[] Shells(ReviewPlanDto plan) => plan.Commands
        .Where(command => command.Arguments.Count == 2).Select(command => command.Arguments[1]).ToArray();

    private static string[] Builds(ReviewPlanDto plan) => Shells(plan)
        .Where(shell => shell is Frontend or Release || shell.StartsWith("dotnet build", StringComparison.Ordinal)).ToArray();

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
            - {BackendTest}
            - {FrontendTest}
        testSuites:
          - id: frontend-unit
            category: routine
            expectedDurationSeconds: 1
            command: {FrontendTest}
        """);

    private string Deliver(params string[] paths)
    {
        Git("switch", "-qc", "agent-studio/results/task");
        foreach (var path in paths) File.AppendAllText(Path.Combine(_repo, path), path.EndsWith(".sh", StringComparison.Ordinal) ? "# changed\n" : "// changed\n");
        return CommitAndReturn();
    }

    private string CommitAndReturn()
    {
        Git("add", "-A");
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
            WorkingDirectory = _repo, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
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
