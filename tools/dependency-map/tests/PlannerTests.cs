using Xunit;

namespace AgentStudio.DependencyMap.Tests;

public sealed class PlannerTests
{
    internal static SplitConfig Config(double threshold = 0.5, IReadOnlyList<Pin>? pins = null) => new()
    {
        TestsRoot = "backend.Tests",
        ProjectName = "OrchestratorApi.{0}.Tests",
        Threshold = threshold,
        FeatureRoots = ["backend/Features/"],
        ProductionRoot = "backend/",
        GenericAreas = ["Shared", "Host"],
        Projects =
        [
            new ProjectRule { Name = "Runner", Areas = ["Runner", "runner"] },
            new ProjectRule { Name = "Tasks", Areas = ["Tasks"] },
            new ProjectRule { Name = "Cross", Areas = ["Shared", "Host"], Fallback = true },
            new ProjectRule { Name = "Guards", Guards = true },
            new ProjectRule { Name = "Support", Support = true },
        ],
        Pins = pins ?? [],
    };

    private static FileFacts File(string name, int lines = 10, int tests = 1,
        (string Area, int References)[]? areas = null, string[]? uses = null, string[]? partial = null,
        string[]? definitions = null, string[]? members = null, (string Type, string Area)[]? subjects = null,
        bool architecture = false, int guards = 0)
        => new()
        {
            Path = "backend.Tests/" + name,
            Lines = lines,
            Tests = tests,
            GuardTests = guards,
            Architecture = architecture,
            Areas = (areas ?? []).ToDictionary(entry => entry.Area, entry => new AreaUse(entry.References, 1)),
            TestDependencies = (uses ?? []).ToDictionary(path => "backend.Tests/" + path, _ => 1),
            PartialTypes = partial ?? [],
            CollectionDefinitions = definitions ?? [],
            CollectionMembers = members ?? [],
            Subjects = (subjects ?? []).ToDictionary(entry => entry.Type, entry => entry.Area),
        };

    private static Placement Of(Plan plan, string name) => plan.Files.Single(file => file.Path == "backend.Tests/" + name);

    [Fact]
    public void A_test_class_named_after_a_production_type_goes_to_that_types_area()
    {
        var plan = new Planner(Config()).Build(
            [File("LeaseTests.cs", areas: [("Tasks", 9), ("Runner", 1)], subjects: [("Lease", "Runner")])]);

        var placement = Of(plan, "LeaseTests.cs");
        Assert.Equal("Runner", placement.Project);
        Assert.Equal("subject type Lease (Runner)", placement.Reason);
        Assert.Equal(0.1, placement.Score);
    }

    [Fact]
    public void The_main_area_needs_the_threshold_share_of_feature_area_references()
    {
        var plan = new Planner(Config(threshold: 0.6)).Build(
        [
            File("Clear.cs", areas: [("Runner", 6), ("Tasks", 4), ("Shared", 90)]),
            File("Unclear.cs", areas: [("Runner", 5), ("Tasks", 5)]),
        ]);

        Assert.Equal("Runner", Of(plan, "Clear.cs").Project);
        Assert.Equal(0.6, Of(plan, "Clear.cs").Score);
        var unclear = Of(plan, "Unclear.cs");
        Assert.Equal("Cross", unclear.Project);
        Assert.Null(unclear.MainArea);
        Assert.StartsWith("unclear: top project Runner has 50", unclear.Reason);
    }

    [Fact]
    public void A_file_that_uses_only_generic_areas_goes_to_their_project()
    {
        var plan = new Planner(Config()).Build([File("Clock.cs", areas: [("Shared", 3), ("Host", 1)])]);

        Assert.Equal("Cross", Of(plan, "Clock.cs").Project);
        Assert.Equal("Shared", Of(plan, "Clock.cs").MainArea);
    }

    [Fact]
    public void Architecture_files_and_guard_tests_go_to_the_guards_project()
    {
        var plan = new Planner(Config()).Build(
        [
            File("Architecture/LayerTests.cs", areas: [("Runner", 5)], architecture: true),
            File("MixedTests.cs", tests: 4, guards: 1, areas: [("Runner", 5)]),
        ]);

        Assert.Equal("Guards", Of(plan, "Architecture/LayerTests.cs").Project);
        Assert.Equal("backend.Tests/Guards/Architecture/LayerTests.cs", Of(plan, "Architecture/LayerTests.cs").TargetPath);
        Assert.Equal("1 of 4 tests are Category=Guard", Of(plan, "MixedTests.cs").Reason);
    }

    [Fact]
    public void A_file_with_global_usings_must_be_shared()
    {
        var file = File("Usings.cs", tests: 0) with { GlobalUsings = 1 };
        var plan = new Planner(Config()).Build([file]);
        Assert.Equal("declares global usings, which apply to its whole project; list it under shared",
            Assert.Single(plan.Unplaced).Reason);

        var shared = new Planner(Config() with { Shared = ["backend.Tests/Usings.cs"] }).Build(
            [file, File("UsesIt.cs", areas: [("Runner", 5)]), File("Helper.cs", tests: 0, areas: [("Tasks", 5)])]);
        Assert.Empty(shared.Unplaced);
        Assert.Equal(["backend.Tests/Usings.cs"], shared.Shared);
        Assert.DoesNotContain(shared.Files, placement => placement.Path == "backend.Tests/Usings.cs");
    }

    [Fact]
    public void What_a_shared_source_uses_goes_to_support()
    {
        var plan = new Planner(Config() with { Shared = ["backend.Tests/Module.cs"] }).Build(
        [
            File("Module.cs", tests: 0, uses: ["Bootstrap.cs"]),
            File("Bootstrap.cs", tests: 0, areas: [("Runner", 5)], uses: ["Clock.cs"]),
            File("Clock.cs", tests: 0, areas: [("Tasks", 5)]),
        ]);

        Assert.Equal(("Support", "used by shared source backend.Tests/Module.cs"),
            (Of(plan, "Bootstrap.cs").Project, Of(plan, "Bootstrap.cs").Reason));
        Assert.Equal("Support", Of(plan, "Clock.cs").Project);
    }

    [Fact]
    public void An_area_outside_the_cut_leaves_the_file_unplaced()
    {
        var plan = new Planner(Config()).Build([File("DeployTests.cs", areas: [("Deploy", 5)])]);

        Assert.Empty(plan.Files);
        Assert.Equal("backend.Tests/DeployTests.cs", Assert.Single(plan.Unplaced).Path);
    }

    [Fact]
    public void Parts_of_a_partial_type_and_a_collection_stay_in_the_project_with_most_lines()
    {
        var plan = new Planner(Config()).Build(
        [
            File("Big.cs", lines: 300, areas: [("Runner", 5)], partial: ["T.Big"]),
            File("Big.Part.cs", lines: 20, areas: [("Tasks", 5)], partial: ["T.Big"]),
            File("SerialDefinition.cs", lines: 10, tests: 0, areas: [("Runner", 1)], definitions: ["serial"]),
            File("TaskA.cs", lines: 100, areas: [("Tasks", 5)], members: ["serial"]),
            File("TaskB.cs", lines: 100, areas: [("Tasks", 5)], members: ["serial"]),
        ]);

        Assert.Equal("Runner", Of(plan, "Big.Part.cs").Project);
        Assert.StartsWith("kept with partial type T.Big", Of(plan, "Big.Part.cs").Reason);
        Assert.Equal("Tasks", Of(plan, "SerialDefinition.cs").Project);
        var collection = Assert.Single(plan.Collections);
        Assert.Equal(("serial", "Tasks"), (collection.Name, collection.Project));
        Assert.Equal(2, collection.Members.Count);
    }

    [Fact]
    public void A_helper_follows_its_only_user_project_and_a_shared_helper_goes_to_support_with_what_it_uses()
    {
        var plan = new Planner(Config()).Build(
        [
            File("RunnerA.cs", areas: [("Runner", 5)], uses: ["OnlyRunner.cs", "Shared.cs"]),
            File("TaskA.cs", areas: [("Tasks", 5)], uses: ["Shared.cs"]),
            File("OnlyRunner.cs", tests: 0, areas: [("Tasks", 5)]),
            File("Shared.cs", tests: 0, areas: [("Tasks", 5)], uses: ["Builder.cs"]),
            File("Builder.cs", tests: 0, areas: [("Tasks", 5)]),
        ]);

        Assert.Equal(("Runner", "helper used only by Runner"),
            (Of(plan, "OnlyRunner.cs").Project, Of(plan, "OnlyRunner.cs").Reason));
        Assert.Equal(("Support", "helper used by Runner, Tasks"),
            (Of(plan, "Shared.cs").Project, Of(plan, "Shared.cs").Reason));
        Assert.Equal(("Support", "used by support file backend.Tests/Shared.cs"),
            (Of(plan, "Builder.cs").Project, Of(plan, "Builder.cs").Reason));
    }

    [Fact]
    public void A_file_that_uses_a_test_class_joins_its_project_or_guards_when_it_uses_several()
    {
        var plan = new Planner(Config()).Build(
        [
            File("RunnerA.cs", areas: [("Runner", 5)], uses: ["TaskTestsWithFake.cs"]),
            File("TaskTestsWithFake.cs", tests: 3, areas: [("Tasks", 5)]),
            File("Inventory.cs", areas: [("Runner", 5)], uses: ["TaskTestsWithFake.cs", "RunnerTests.cs"]),
            File("RunnerTests.cs", tests: 2, areas: [("Runner", 5)]),
            File("Architecture/LayerTests.cs", areas: [("Tasks", 5)], uses: ["TaskTestsWithFake.cs"], architecture: true),
        ]);

        Assert.Equal(("Tasks", "uses TaskTestsWithFake.cs of Tasks"), (Of(plan, "RunnerA.cs").Project, Of(plan, "RunnerA.cs").Reason));
        Assert.Equal(("Guards", "uses tests of Runner, Tasks"), (Of(plan, "Inventory.cs").Project, Of(plan, "Inventory.cs").Reason));
        // The guards project sees every project, so its use moves nothing.
        Assert.Equal("Tasks", Of(plan, "TaskTestsWithFake.cs").Project);
    }

    [Fact]
    public void A_test_class_whose_user_cannot_move_becomes_support()
    {
        var plan = new Planner(Config(pins: [new Pin("backend.Tests/RunnerA.cs", "Runner", "reviewed")])).Build(
        [
            File("RunnerA.cs", areas: [("Runner", 5)], uses: ["TaskTestsWithFake.cs"]),
            File("TaskTestsWithFake.cs", tests: 3, areas: [("Tasks", 5)]),
        ]);

        Assert.Equal(("Support", "used by backend.Tests/RunnerA.cs in Runner, which cannot move"),
            (Of(plan, "TaskTestsWithFake.cs").Project, Of(plan, "TaskTestsWithFake.cs").Reason));
    }

    [Fact]
    public void A_previous_plan_keeps_placements_and_marks_new_and_changed_files()
    {
        var previous = new Dictionary<string, string>
        {
            ["backend.Tests/Kept.cs"] = "Tasks",
            ["backend.Tests/Forced.cs"] = "Tasks",
            ["backend.Tests/Agreed.cs"] = "Runner",
        };
        var plan = new Planner(Config()).Build(
        [
            File("Kept.cs", areas: [("Runner", 5)]),
            File("Forced.cs", areas: [("Runner", 5)], architecture: true),
            File("Added.cs", areas: [("Runner", 5)]),
            File("Agreed.cs", areas: [("Runner", 5)]),
        ], previous);

        Assert.Equal("Runner (Runner) has 100 % of feature-area references", Of(plan, "Agreed.cs").Reason.Replace('\u00a0', ' '));

        // A kept placement keeps the reviewed reason, so a re-run writes the same plan.
        var replanned = new Planner(Config()).Build([File("Kept.cs", areas: [("Runner", 5)])],
            previous, new Dictionary<string, string> { ["backend.Tests/Kept.cs"] = "helper used by Tasks" });
        Assert.Equal(("Tasks", "helper used by Tasks"), (Of(replanned, "Kept.cs").Project, Of(replanned, "Kept.cs").Reason));
        Assert.Equal(("Tasks", "previous plan; computed Runner: Runner (Runner) has 100 % of feature-area references"),
            (Of(plan, "Kept.cs").Project, Of(plan, "Kept.cs").Reason.Replace('\u00a0', ' ')));
        Assert.Equal(("Guards", "Tasks"), (Of(plan, "Forced.cs").Project, Of(plan, "Forced.cs").PreviousProject));
        Assert.True(Of(plan, "Added.cs").New);
        Assert.False(Of(plan, "Kept.cs").New);
    }

    [Fact]
    public void A_pin_wins_and_conflicting_pins_in_one_group_leave_the_group_unplaced()
    {
        var plan = new Planner(Config(pins:
        [
            new Pin("backend.Tests/A.cs", "Tasks", "reviewed"),
            new Pin("backend.Tests/B.cs", "Runner", "reviewed"),
            new Pin("backend.Tests/Solo.cs", "Tasks", "reviewed"),
        ])).Build(
        [
            File("A.cs", areas: [("Runner", 5)], members: ["x"]),
            File("B.cs", areas: [("Runner", 5)], members: ["x"]),
            File("Solo.cs", areas: [("Runner", 5)]),
        ]);

        Assert.Equal(("Tasks", "pinned: reviewed"), (Of(plan, "Solo.cs").Project, Of(plan, "Solo.cs").Reason));
        Assert.Equal(["backend.Tests/A.cs", "backend.Tests/B.cs"], plan.Unplaced.Select(entry => entry.Path));
    }

    [Theory]
    [InlineData("backend.Tests/X.cs", "backend.Tests/Runner/X.cs")]
    [InlineData("backend.Tests/GitFacts/X.cs", "backend.Tests/Runner/GitFacts/X.cs")]
    [InlineData("backend.Tests/Tasks/GitFacts/X.cs", "backend.Tests/Runner/GitFacts/X.cs")]
    public void The_target_path_keeps_the_path_inside_the_tests_root_without_a_project_folder(string path, string target)
        => Assert.Equal(target, new Planner(Config()).TargetPath(path, "Runner"));

    [Fact]
    public void The_config_rejects_an_area_in_two_projects_and_a_missing_role()
    {
        var twice = Config() with
        {
            Projects = [.. Config().Projects, new ProjectRule { Name = "Other", Areas = ["Tasks"] }],
        };
        Assert.Contains("Area Tasks maps to Tasks and Other",
            Assert.Throws<InvalidDataException>(twice.Validate).Message);

        var noSupport = Config() with { Projects = Config().Projects.Where(rule => !rule.Support).ToList() };
        Assert.Contains("Exactly one project must set support",
            Assert.Throws<InvalidDataException>(noSupport.Validate).Message);
    }

    [Theory]
    [InlineData("backend/Features/Runner/Lease.cs", "Runner")]
    [InlineData("backend/Features/Lease.cs", "Host")]
    [InlineData("backend/Shared/Clock.cs", "Shared")]
    [InlineData("backend/Program.cs", "Host")]
    [InlineData("runner/RunnerHost.cs", "runner")]
    [InlineData("contracts/TaskServer.Contracts/Dto.cs", "contracts")]
    [InlineData("backend.Tests/LeaseTests.cs", null)]
    [InlineData("../elsewhere/X.cs", null)]
    [InlineData("README.cs", null)]
    public void Areas_come_from_the_feature_folder_the_production_root_or_the_top_folder(string path, string? area)
        => Assert.Equal(area, new AreaClassifier(Config()).Classify(path));
}
