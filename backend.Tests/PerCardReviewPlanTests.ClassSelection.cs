using System.Text.Json;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Shared;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class PerCardReviewPlanTests
{
    [Theory]
    [InlineData(1, 15, null)]
    [InlineData(33, 15, "file budget")]
    [InlineData(16, 1100, "filter budget")]
    public void Reference_measurement_leaves_the_frozen_plan_alone_and_retains_named_checks(
        int optionalCount, int classNameLength, string? overflow)
    {
        ReviewBaseInventory(mapped: true);
        Write(ReviewBaseChecks.InventoryPath, """
            [{ "suite": "backend-routine", "paths": ["*"], "requiredClasses": ["Example.ContractTests"] }]
            """);
        Write("backend.Tests/ContractTests.cs", """
            namespace Example;
            public sealed class ContractTests
            {
                [Theory, InlineData(1), InlineData(2)]
                public void Runs(int value) { }
            }
            """);
        for (var index = 0; index < optionalCount; index++)
            Write($"backend.Tests/Probe{index}.cs", TestSource($"Probe{index}_{new string('X', classNameLength)}", "FooService"));
        Git("add", ".");
        Git("commit", "-qm", "pilot test inventory");
        const string path = "backend/FooService.cs";
        var sha = Commit(path);
        var capture = new PilotLogger();

        var current = Build(Settings(TestingStrategies.Fast), sha, path);
        var measured = Build(Settings(TestingStrategies.Fast), sha, path, measurement: capture);

        Assert.Equal(Json(current), Json(measured));
        using var document = JsonDocument.Parse(Assert.Single(capture.Payloads));
        var evidence = document.RootElement;
        var matches = evidence.GetProperty("Matches").EnumerateArray().ToArray();
        Assert.Equal(optionalCount, matches.Length);
        Assert.All(matches, match =>
        {
            Assert.Equal("FooService", Assert.Single(match.GetProperty("Tokens").EnumerateArray()).GetString());
            var omission = match.GetProperty("Omission").GetString();
            if (overflow is null) Assert.Null(omission);
            else Assert.StartsWith(overflow, omission);
        });
        var tests = evidence.GetProperty("Tests").EnumerateArray().ToArray();
        Assert.DoesNotContain(tests, test => ReviewBaseChecks.HasWholeProjectFilter(test.GetProperty("Command").GetString()!));
        Assert.Single(tests, test => test.GetProperty("RequiredTests").ValueKind != JsonValueKind.Null);
        var estimate = evidence.GetProperty("Pilot");
        Assert.Equal(overflow is null ? optionalCount : 0, estimate.GetProperty("OptionalCases").GetInt32());
        Assert.Equal((overflow is null ? optionalCount : 0) + 3, estimate.GetProperty("Cases").GetInt32());
        var backend = Assert.Single(estimate.GetProperty("Projects").EnumerateArray(), project =>
            project.GetProperty("Project").GetString() == "backend.Tests/OrchestratorApi.Tests.csproj");
        Assert.Equal(2, backend.GetProperty("RequiredMethods").GetProperty("Example.ContractTests.Runs").GetInt32());
    }

    private sealed class PilotLogger : ILogger<RemoteReviewPlanBuilder>
    {
        internal List<string> Payloads { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            const string prefix = "remote-review-dotnet-pilot ";
            var message = formatter(state, exception);
            if (message.StartsWith(prefix, StringComparison.Ordinal))
                Payloads.Add(message[prefix.Length..]);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Fast_review_plans_only_affected_classes_that_can_run(bool ordinary, bool pilot)
    {
        ReviewBaseInventory(mapped: true);
        var tests = new Dictionary<string, string>
        {
            ["backend.Tests/Architecture/ArchitectureOnlyTests.cs"] =
                "namespace Example.Architecture;\n" + TestSource("ArchitectureOnlyTests"),
            ["backend.Tests/GuardOnlyTests.cs"] =
                "[Trait(\"Category\", \"Guard\")]\n" + TestSource("GuardOnlyTests"),
            ["backend.Tests/ReviewBaseOnlyTests.cs"] = TestSource("ReviewBaseOnlyTests").Replace(
                "[Fact]", "[Fact]\n    [Trait(\"Category\", \"ReviewBase\")]", StringComparison.Ordinal),
            ["backend.Tests/MachineOnlyTests.cs"] = TestSource("MachineOnlyTests").Replace(
                "[Fact]", "[Trait(\"Category\", \"MachineBound\")]\n    [Fact]", StringComparison.Ordinal),
        };
        if (ordinary)
            tests["backend.Tests/OrdinaryTests.cs"] = TestSource("OrdinaryTests").Replace(
                "    [Fact]", "    [Fact]\n    [Trait(\"Category\", \"Guard\")]\n    public void Guard() { }\n    [Fact]",
                StringComparison.Ordinal);
        Git("add", ".");
        Git("commit", "-qm", "fixed review inventory");
        Git("switch", "-qc", "agent-studio/results/task");
        foreach (var (path, source) in tests) Write(path, source);
        Git("add", ".");
        Git("commit", "-qm", "affected test delivery");
        var sha = Git("rev-parse", "HEAD").Trim();
        Git("switch", "-q", "develop");

        var commands = Build(Settings(TestingStrategies.Fast), sha, tests.Keys.First(), pilot: pilot)
            .Commands.SelectMany(command => command.Arguments).ToArray();

        Assert.Single(commands, command => command.Contains(
            "FullyQualifiedName~.Architecture.|Category=Guard|Category=ReviewBase", StringComparison.Ordinal));
        var selected = commands.Where(command => command.Contains("Category!=Guard", StringComparison.Ordinal)).ToArray();
        if (ordinary)
            Assert.EndsWith("--filter \"((Category!=MachineBound)&(FullyQualifiedName~OrdinaryTests))"
                + "&(Category!=Guard&FullyQualifiedName!~.Architecture.&Category!=ReviewBase)\"", Assert.Single(selected));
        else
            Assert.Empty(selected);
    }


    [Theory]
    [InlineData("public class Sibling { [Fact] public void ExercisesGuardOnlyTests() { } }")]
    [InlineData("namespace Other { public class GuardOnlyTests { [Fact] public void Runs() { } } }")]
    [InlineData("public class CustomFactAttribute : FactAttribute { } public partial class GuardOnlyTests { [CustomFact] public void Additional() { } }")]
    public void Affected_substring_keeps_runnable_cases_outside_the_known_excluded_methods(string otherSource)
    {
        ReviewBaseInventory(mapped: true);
        Write("backend.Tests/Sibling.cs", otherSource);
        const string path = "backend.Tests/GuardOnlyTests.cs";
        Write(path, TestSource("GuardOnlyTests").Replace("sealed class", "partial class")
            .Replace("[Fact]", "[Fact, Trait(\"Category\", \"Guard\")]"));
        Git("add", ".");
        Git("commit", "-qm", "mixed VSTest selection");

        var plan = Build(Settings(TestingStrategies.Fast), Commit(path), path);

        Assert.Contains(plan.Commands, command => command.Arguments.Any(argument =>
            argument.Contains("FullyQualifiedName~GuardOnlyTests)", StringComparison.Ordinal)
            && argument.Contains("Category!=Guard", StringComparison.Ordinal)));
    }

    [Fact]
    public void Affected_selector_survives_when_the_project_compiles_linked_tests()
    {
        ReviewBaseInventory(mapped: true);
        const string path = "backend.Tests/GuardOnlyTests.cs";
        Write(path, "[Trait(\"Category\", \"Guard\")]\n" + TestSource("GuardOnlyTests"));
        Write("shared/Linked.cs", "namespace Other;\n" + TestSource("GuardOnlyTests"));
        Write("backend.Tests/Directory.Build.targets", """
            <Project><ItemGroup><Compile Include="../shared/Linked.cs" /></ItemGroup></Project>
            """);
        Git("add", ".");
        Git("commit", "-qm", "linked test inputs");

        var plan = Build(Settings(TestingStrategies.Fast), Commit(path), path);

        Assert.Contains(plan.Commands, command => command.Arguments.Any(argument =>
            argument.Contains("FullyQualifiedName~GuardOnlyTests)", StringComparison.Ordinal)
            && argument.Contains("Category!=Guard", StringComparison.Ordinal)));
    }
}
