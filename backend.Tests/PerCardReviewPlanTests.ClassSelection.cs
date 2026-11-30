using AgentStudio.Shared;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class PerCardReviewPlanTests
{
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
