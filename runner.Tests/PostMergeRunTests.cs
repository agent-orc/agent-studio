using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

public sealed class PostMergeRunTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(29, false)]
    [InlineData(30, true)]
    [InlineData(31, true)]
    public void ExpiredWindowsPromoteRegardlessOfCodingOccupancy(int age, bool promoted)
        => Assert.Equal(promoted, AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.DeadlineReached(
            Now.AddMinutes(-age), 30, Now));

    [Theory]
    [InlineData(-1, 5, true)]
    [InlineData(4, 5, false)]
    [InlineData(5, 5, true)]
    [InlineData(0, 0, true)]
    public void CodingSlotsAreFullAtTheLimitOrWithAnUntrustedCount(int occupied, int slots, bool full)
        => Assert.Equal(full, AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.CodingSlotsFull(occupied, slots));

    [Theory]
    [InlineData(null, false)]
    [InlineData(0.5, false)]
    [InlineData(0.72, true)]
    [InlineData(-0.1, true)]
    [InlineData(double.NaN, true)]
    [InlineData(double.PositiveInfinity, true)]
    public void LoadIsAboveTheLimitOnlyWhenKnownAndHigherOrUntrusted(double? load, bool above)
    {
        Assert.Equal(above, AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.LoadAboveLimit(load, 0.5));
        // The server's capacity rule is the negation of both waiting conditions.
        Assert.Equal(!above, AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.CodingHostHasCapacity(2, 5, load, 0.5));
    }

    /// <summary>AGT-5344: a reservation yields after the measured bound and may reserve again one bound later.</summary>
    [Theory]
    [InlineData(49, false)]
    [InlineData(50, true)]
    [InlineData(51, true)]
    public void ReservationYieldsAfterTheBoundAndReservesAgainOneBoundLater(int heldMinutes, bool overdue)
    {
        Assert.Equal(TimeSpan.FromMinutes(50), AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.CodingReservationBound);
        Assert.Equal(overdue ? TimeSpan.FromMinutes(50) : (TimeSpan?)null,
            AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.ReservationBoundReached(Now.AddMinutes(-heldMinutes), null, Now));
        Assert.Equal(Now.AddMinutes(50), AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.YieldEnds(Now));
    }

    /// <summary>AGT-5532: the bound that is reached first ends the reservation.</summary>
    [Theory]
    [InlineData(9, 9, null)]
    [InlineData(10, 10, 10)]
    [InlineData(39, 9, null)]
    [InlineData(40, 10, 10)]
    [InlineData(50, 5, 50)]
    [InlineData(50, 10, 50)]
    public void ReservationWaitingForTheLoadAloneEndsAtTheFirstBound(int heldMinutes, int loadMinutes, int? boundMinutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(10), AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.LoadReservationBound);
        Assert.Equal(boundMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : (TimeSpan?)null,
            AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.ReservationBoundReached(
                Now.AddMinutes(-heldMinutes), Now.AddMinutes(-loadMinutes), Now));
    }

    /// <summary>AGT-5532: which condition refuses, also for a count or load that cannot be trusted.</summary>
    [Theory]
    [InlineData(2, 0.72, false, false, true)]
    [InlineData(2, 0.5, false, false, false)]
    [InlineData(2, null, false, false, false)]
    [InlineData(2, double.NaN, false, false, true)]
    [InlineData(3, 0.72, false, true, true)]
    [InlineData(5, 0.1, false, true, false)]
    [InlineData(-1, 0.72, false, true, true)]
    [InlineData(2, 0.72, true, true, true)]
    public void CapacityWaitSeparatesTheLoadFromTheOtherConditions(
        int occupied, double? load, bool memoryRefuses, bool otherRefuses, bool loadRefuses)
        => Assert.Equal(new PostMergeCapacityWait("condition", otherRefuses, loadRefuses),
            PostMergeCodingAdmission.Wait("condition", new(load, 9) { CodingSlots = occupied }, 5, memoryRefuses));

    [Fact]
    public void LoadWaitStartsWithTheLoadAloneAndOnlyAnotherConditionClearsIt()
    {
        var since = Now.AddMinutes(-4);
        DateTimeOffset? Next(DateTimeOffset? current, bool other, bool load)
            => AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.LoadWaitSince(current, other, load, Now);
        Assert.Equal(Now, Next(null, other: false, load: true));
        Assert.Equal(since, Next(since, other: false, load: true));
        Assert.Equal(since, Next(since, other: false, load: false));
        Assert.Null(Next(null, other: false, load: false));
        Assert.Null(Next(since, other: true, load: true));
    }

    [Fact]
    public void OwnerDeadlineIsThreeWindowsAndSupersessionStopsAtTestStart()
    {
        Assert.False(AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.NeedsOwner(Now.AddMinutes(-90), 30, Now));
        Assert.True(AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.NeedsOwner(Now.AddMinutes(-91), 30, Now));
        Assert.True(AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.MaySupersede("materializing"));
        Assert.False(AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.MaySupersede("running"));
    }

    [Fact]
    public void WindowClosesAtCountOrAge()
    {
        Assert.False(PostMergeRunPlan.Window(5, Now.AddMinutes(-29), Now, 6, TimeSpan.FromMinutes(30)).Close);
        Assert.True(PostMergeRunPlan.Window(6, Now.AddMinutes(-1), Now, 6, TimeSpan.FromMinutes(30)).Close);
        Assert.True(PostMergeRunPlan.Window(1, Now.AddMinutes(-30), Now, 6, TimeSpan.FromMinutes(30)).Close);
    }

    [Fact]
    public void AffectedWindowUsesSharedSelectionAndDocsRunsNoBuildOrBackendTest()
    {
        var definition = EnabledDefinition();
        Assert.Equal(["node scripts/check-public-docs.mjs"],
            PostMergeRunPlan.Build(definition, "window", ["docs/start/README.md"]));
        Assert.Equal(["bash scripts/npm-frontend.sh ci --prefer-offline", "bash scripts/npm-frontend.sh run build", "bash scripts/npm-frontend.sh run lint",
                "bash scripts/npm-frontend.sh run test:ci"],
            PostMergeRunPlan.Build(definition, "window", ["frontend/src/app/app.ts"]));
        var mixed = PostMergeRunPlan.SelectAffected(definition, ["backend/X.cs", "frontend/src/app/app.ts"]);
        Assert.Contains(definition.TestSuites.Single(suite => suite.Id == "backend-routine").Command, mixed);
        Assert.Contains(definition.TestSuites.Single(suite => suite.Id == "frontend-unit").Command, mixed);
        Assert.DoesNotContain(mixed, command => command.Contains("runner.Tests"));

        var taskServer = PostMergeRunPlan.Build(definition, "window", ["task-server/TaskServerStore.cs"]);
        Assert.Equal(["dotnet restore agent-taskboard.sln --locked-mode", "dotnet build agent-taskboard.sln --no-restore", "bash scripts/check-release-build.sh",
                .. definition.TestSuites.Where(suite => suite.Id is "backend-routine" or "backend-isolated-routine"
                    or "task-server-routine" or "orchestrator-engine-routine").Select(suite => suite.Command)],
            taskServer);
        Assert.Contains(definition.Commands.Test.Single(command => command.Contains("orchestrator-engine.Tests")),
            taskServer);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Studio_merge_window_checks_prioritize_only_the_matching_suites()
    {
        var root = RepositoryRoot.Find();
        var read = ProjectDefinitionReader.ReadWorkspace(root);
        Assert.True(read.IsValid, string.Join("; ", read.Issues.Select(issue => issue.Message)));
        var definition = read.Definition!;
        var frontendPaths = new[] { "frontend/src/app/app.spec.ts" };
        var frontendChecks = PostMergeRunPlan.ReadChecks(root, definition, frontendPaths);
        var unit = Assert.Single(frontendChecks);
        Assert.Equal("frontend-unit", unit.Id);
        var frontendBefore = PostMergeRunPlan.Build(definition, "window", frontendPaths);
        var frontendAfter = PostMergeRunPlan.Plan(definition, "window", frontendPaths, null, frontendChecks);
        Assert.Equal(frontendBefore.Order(), frontendAfter.Commands.Order());
        var frontendCommands = frontendAfter.Commands.ToList();
        Assert.True(frontendCommands.IndexOf(unit.Command) > frontendCommands.IndexOf("bash scripts/npm-frontend.sh run build"));
        Assert.True(frontendCommands.IndexOf(unit.Command) < frontendCommands.IndexOf(definition.Commands.Lint[0]));

        var backendPaths = new[] { "backend/Features/Gates/VerifyCommandPlanner.cs" };
        var backendChecks = PostMergeRunPlan.ReadChecks(root, definition, backendPaths);
        Assert.Empty(backendChecks);
        Assert.Equal(PostMergeRunPlan.Build(definition, "window", backendPaths),
            PostMergeRunPlan.Plan(definition, "window", backendPaths, null, backendChecks).Commands);

        var manifestPaths = new[] { ".agent-studio/project.yml" };
        var manifestChecks = PostMergeRunPlan.ReadChecks(root, definition, manifestPaths);
        Assert.Equal(["backend-project-definition", "runner-project-definition"], manifestChecks.Select(check => check.Id));
        Assert.Contains("FullyQualifiedName~GateHostMemoryTests", manifestChecks[0].Command);
        Assert.Contains("FullyQualifiedName~GeneratedTestProjectMapTests", manifestChecks[0].Command);
        var manifest = PostMergeRunPlan.Plan(definition, "window", manifestPaths, null, manifestChecks);
        Assert.Equal(manifestChecks.Select(check => check.Command),
            manifest.Commands.Skip(1 + definition.Commands.Build.Count).Take(manifestChecks.Count));
        Assert.All(manifestChecks, check =>
        {
            Assert.Contains(check.Id, manifest.Selection.SelectedSuites);
            Assert.DoesNotContain(check.Command, PostMergeRunPlan.Build(definition, "nightly", manifestPaths));
        });
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("task-server/TaskServerEndpoints.cs", true)]
    [InlineData("task-server.Tests/Fixtures/naming-baseline/task-server-routes.json", true)]
    [InlineData("frontend/src/app/app.spec.ts", false)]
    public void Studio_merge_window_selects_route_baseline_for_route_changes(string path, bool selected)
    {
        var root = RepositoryRoot.Find();
        var read = ProjectDefinitionReader.ReadWorkspace(root);
        Assert.True(read.IsValid, string.Join("; ", read.Issues.Select(issue => issue.Message)));
        var definition = read.Definition!;
        var suite = Assert.Single(definition.TestSuites, suite => suite.Id == "task-server-route-baseline");
        Assert.Equal("merge-window", suite.Category);
        Assert.Equal("dotnet test task-server.Tests/TaskServer.Tests.csproj --no-build --filter \"FullyQualifiedName~NamingContractRouteBaselineTests|FullyQualifiedName~RequestDelegateGeneratorCoverageTests\"",
            suite.Command);
        var checks = PostMergeRunPlan.ReadChecks(root, definition, [path]);
        var plan = PostMergeRunPlan.Plan(definition, "window", [path], null, checks);
        Assert.Equal(selected, plan.Selection.SelectedSuites.Contains(suite.Id));
        Assert.Equal(selected, plan.Commands.Contains(suite.Command));
    }

    [Fact]
    public void AnUnassignedDeclaredTestCommandCannotDisappearFromFullFallback()
    {
        var definition = EnabledDefinition();
        definition = definition with { Commands = definition.Commands with
            { Test = [.. definition.Commands.Test, "new unassigned test command"] } };
        Assert.Contains("new unassigned test command", PostMergeRunPlan.Build(definition, "window", ["docs/a.md"]));
    }

    [Theory]
    [InlineData("nightly", null)]
    [InlineData("window", PostMergeWindowSuiteModes.Routine)]
    public void FullSuitePointsKeepAllRoutineSuites(string kind, string? mode)
    {
        var definition = EnabledDefinition();
        Assert.InRange(definition.TestSuites.Where(suite => suite.Category == "base")
            .Sum(suite => suite.ExpectedDurationSeconds), 1, 600);
        var commands = PostMergeRunPlan.Build(definition, kind, ["docs/a.md"], mode);
        Assert.All(definition.TestSuites.Where(suite => suite.Category == "routine"),
            suite => Assert.Contains(suite.Command, commands));
        if (kind == "window")
            Assert.All(definition.TestSuites.Where(suite => suite.Category == "base"),
                suite => Assert.Contains(suite.Command, commands));
        Assert.Contains(definition.Commands.Test.Single(command => command.Contains("orchestrator-engine.Tests")), commands);
        Assert.All(definition.Commands.Build, command => Assert.Contains(command, commands));
        Assert.Contains(definition.Commands.Prepare, commands);
    }

    [Theory]
    [InlineData("contracts/TaskServer.Contracts/A.cs")]
    [InlineData(".agent-studio/project.yml")]
    [InlineData("global.json")]
    [InlineData("Directory.Build.props")]
    [InlineData("backend/Directory.Build.targets")]
    [InlineData("backend/Build.Common.props")]
    [InlineData("frontend/Build.Common.targets")]
    [InlineData("backend/build.proj")]
    [InlineData("frontend/affected.slnf")]
    [InlineData("Directory.Packages.props")]
    [InlineData("NuGet.config")]
    [InlineData("agent-taskboard.sln")]
    [InlineData("unknown/A.cs")]
    public void SharedOrUnmappedInputSelectsAllRoutineSuites(string path)
    {
        var definition = EnabledDefinition();
        Assert.Equal(definition.TestSuites.Where(suite => suite.Category == "routine").Select(suite => suite.Command),
            PostMergeRunPlan.SelectAffected(definition, [path]));
    }

    [Theory]
    [InlineData("true", true, true)]
    [InlineData("false", false, true)]
    [InlineData("yes", false, false)]
    public void DeliveryDeployAfterGreenWindowAcceptsOnlyTrueOrFalse(string value, bool expected, bool valid)
    {
        var read = ProjectDefinitionReader.Parse($$"""
            schemaVersion: 1
            stack: [custom]
            toolVersions:
            commands:
              prepare: .agent-studio/prepare
              build:
                - "true"
              test:
                - "true"
              lint:
            testSuites:
              - id: smoke
                category: base
                expectedDurationSeconds: 5
                command: "true"
            cachePaths:
            capabilities: [git]
            delivery:
              deployAfterGreenWindow: {{value}}
            """);
        Assert.Equal(valid, read.IsValid);
        Assert.Equal(expected, read.Parsed!.DeliveryDeployAfterGreenWindow);
        if (!valid) Assert.Contains(read.Issues, issue => issue.Path == "delivery.deployAfterGreenWindow");
    }

    [Fact]
    public void NightlyShardsUseOnlyFreeSlotsAndRetainAComplementShard()
    {
        var suite = new ProjectTestSuite("backend-routine", "routine", 1800,
            "dotnet test backend.Tests/tests.csproj --no-build --filter Category!=MachineBound")
        { Shards = ProjectTestSuite.AutoShards };
        Assert.Equal(1, PostMergeShards.Count(suite, 1, 10));
        Assert.Equal(3, PostMergeShards.Count(suite, 3, 10));
        var classes = PostMergeShards.Classes("The following Tests are available:\n  A.One.Test\n  A.Two.Test\n  A.Three.Test\n");
        var root = Path.Combine(Path.GetTempPath(), "post-merge-shards-" + Guid.NewGuid().ToString("N"));
        try
        {
            var commands = PostMergeShards.Commands(suite.Command,
                Enumerable.Range(0, 10).Select(i => $"A.Type{i}").ToArray(), 2, root);
            Assert.Contains(commands, command => command.Contains("--settings", StringComparison.Ordinal));
            Assert.Equal(2, commands.Count);
            Assert.All(commands, command => Assert.DoesNotContain("--filter", command, StringComparison.Ordinal));
            Assert.Contains(Directory.EnumerateFiles(root, "*.runsettings"), path =>
                File.ReadAllText(path).Contains("Category!=MachineBound", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DryRunPrintsPlanWithoutFetchingOrPosting()
    {
        var root = Path.Combine(Path.GetTempPath(), "post-merge-dry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, ".agent-studio"));
        try
        {
            File.WriteAllText(Path.Combine(root, ".agent-studio", "project.yml"), """
                schemaVersion: 1
                stack: [custom]
                toolVersions:
                commands:
                  prepare: .agent-studio/prepare
                  build:
                    - "true"
                  test:
                    - "true"
                  lint:
                testSuites:
                  - id: routine
                    category: routine
                    expectedDurationSeconds: 5
                    command: "true"
                cachePaths:
                capabilities: [git]
                """);
            File.WriteAllText(Path.Combine(root, ".agent-studio", "prepare"), "#!/bin/sh\ntrue\n");
            var options = new PostMergeRunOptions("Agent Studio", root, "http://invalid.invalid/",
                "develop", "origin", "missing", "nightly", 6, TimeSpan.FromMinutes(30), 1, [], true);
            var output = new StringWriter();
            using var http = new HttpClient();
            var exit = await new PostMergeRunCommand(options, output, new FixedClock(), http)
                .ExecuteAsync(CancellationToken.None);
            Assert.Equal(0, exit);
            Assert.Contains("Would fetch", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("Would run: true", output.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(root, ".git")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static ProjectExecutionDefinition NightlyDefinition()
    {
        var definition = EnabledDefinition();
        return definition with { TestSuites = [new("processes", "nightly", 900, "run processes"),
            .. definition.TestSuites, new("network", "nightly", 60, "run network")] };
    }

    [Fact]
    public void NightlyRunAddsTheNightlySuitesAfterEveryRoutineSuite()
    {
        var definition = NightlyDefinition();
        var plan = PostMergeRunPlan.Plan(definition, "nightly", [], null, []);
        Assert.Equal([.. PostMergeRunPlan.Build(EnabledDefinition(), "nightly", []), "run processes", "run network"], plan.Commands);
        Assert.Equal(["processes", "network"], plan.Selection.SelectedSuites.TakeLast(2));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(PostMergeWindowSuiteModes.Affected)]
    [InlineData(PostMergeWindowSuiteModes.Routine)]
    public void MergeWindowNeverContainsANightlySuite(string? mode)
    {
        foreach (var path in new[] { "docs/a.md", "global.json" })
        {
            var plan = PostMergeRunPlan.Plan(NightlyDefinition(), "window", [path], mode, []);
            Assert.Equal(PostMergeRunPlan.Build(EnabledDefinition(), "window", [path], mode), plan.Commands);
            Assert.DoesNotContain("processes", plan.Selection.SelectedSuites.Concat(plan.Selection.OmittedSuites));
        }
    }

    [Fact]
    public void OnlyARedTestLetsTheNightlySuitesContinue()
    {
        var definition = NightlyDefinition();
        var routine = definition.TestSuites.First(suite => suite.Category == "routine").Command;
        Assert.True(PostMergeRunPlan.RunsAfter(definition, [], routine));
        Assert.True(PostMergeRunPlan.RunsAfter(definition, [routine], "run processes"));
        Assert.True(PostMergeRunPlan.RunsAfter(definition, [routine, "run processes"], "run network"));
        Assert.False(PostMergeRunPlan.RunsAfter(definition, [routine], definition.Commands.Test[^1]));
        foreach (var command in new[] { definition.Commands.Prepare, definition.Commands.Build[^1], definition.Commands.Lint[0] })
            Assert.False(PostMergeRunPlan.RunsAfter(definition, [command], "run processes"));
    }

    [Fact]
    public void NightlySuitesShardOnlyWhenDeclared()
    {
        const string command = "dotnet test a.csproj --no-build";
        var suite = new ProjectTestSuite("processes", "nightly", 900, command);
        Assert.False(PostMergeRunPlan.MayShard("nightly", suite, command, 4));
        Assert.True(PostMergeRunPlan.MayShard("nightly", suite with { Shards = 2 }, command, 4));
        Assert.True(PostMergeRunPlan.MayShard("nightly", suite with { Category = "routine" }, command, 4));
        Assert.False(PostMergeRunPlan.MayShard("window", suite with { Category = "routine" }, command, 4));
    }

    [Fact]
    public void NightlyFailuresCompareWithTheLastGreenRunOfTheirSuite()
    {
        PostMergeRunRecord Run(string id, string status, string tip, params string[] attempted) => new(id, "demo", "nightly", tip,
            null, null, null, 0, [], [], status, Now, Now)
        { SuiteSelection = new(attempted, [], []) { AttemptedSuites = attempted } };
        var state = PostMergeProjectState.Empty("demo") with { LastGreenSha = "window",
            Runs = [Run("1", "green", "older", "processes"), Run("2", "red", "red", "processes"), Run("3", "green", "window", "backend-routine")] };
        var definition = NightlyDefinition();
        Assert.Equal("older", PostMergeRunPlan.LastGreen(state, definition, "processes"));
        Assert.Null(PostMergeRunPlan.LastGreen(state, definition, "network"));
        Assert.Equal("window", PostMergeRunPlan.LastGreen(state, definition, "backend-routine"));
        Assert.Equal("window", PostMergeRunPlan.LastGreen(state, definition, null));
    }

    [Fact]
    public void AnUnmappedNightlyFailureKeepsItsSuspects()
    {
        var definition = NightlyDefinition();
        Assert.True(PostMergeAttributor.SuiteCouldAffect(definition, ["frontend/src/app/app.ts"], "run processes"));
        var routine = definition.TestSuites.Single(suite => suite.Id == "backend-routine").Command;
        Assert.False(PostMergeAttributor.SuiteCouldAffect(definition, ["frontend/src/app/app.ts"], routine));
    }

    private static ProjectExecutionDefinition EnabledDefinition()
        => ProjectDefinitionReader.Parse(File.ReadAllText(Path.Combine(RepositoryRoot.Find(),
            "testdata/project-test-selection.project.yml"))).Definition!;

    [Fact]
    public void MissingMapKeepsTheFullPostMergeInventory()
    {
        var definition = EnabledDefinition() with { TestSelection = [] };
        Assert.Empty(definition.TestSelection);
        var selection = ProjectTestSelectionPolicy.Select(definition, ["docs/a.md"]);
        Assert.True(selection.Full);
        Assert.Contains("The project has no valid test selection map.", selection.Reasons);
        var commands = PostMergeRunPlan.Build(definition, "window", ["docs/a.md"]);
        Assert.Contains(definition.Commands.Prepare, commands);
        Assert.All(definition.Commands.Build.Concat(definition.Commands.Test),
            command => Assert.Contains(command, commands));
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
