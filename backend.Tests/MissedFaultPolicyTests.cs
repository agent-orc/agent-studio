using AgentStudio.Gates;
using AgentStudio.Integration;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5584: the comparison of a red test with a selection audit, without a store.</summary>
public sealed class MissedFaultPolicyTests
{
    private const string Suite = "dotnet test backend.Tests/Demo.csproj";
    private const string Test = "Demo.Tests.BoardTests.Counts_lanes";
    private const string Vitest = "npm --prefix frontend run test:agent";

    [Theory]
    // The whole project, another project, and a filter that leaves the rule tests out.
    [InlineData("dotnet test backend.Tests/Demo.csproj", "", PostMergeMissedFaultReasons.SelectedAndGreen)]
    [InlineData("(backend.Tests) dotnet test Demo.csproj", "", PostMergeMissedFaultReasons.SelectedAndGreen)]
    [InlineData("dotnet test Product.sln", "", PostMergeMissedFaultReasons.SelectedAndGreen)]
    [InlineData("dotnet test runner.Tests/Demo.csproj", "", PostMergeMissedFaultReasons.NotSelected)]
    [InlineData("dotnet test backend.Tests/Demo.csproj --filter \"Category!=Guard\"", "Guard", PostMergeMissedFaultReasons.NotSelectedRuleTest)]
    [InlineData("dotnet build backend/Demo.csproj", "", PostMergeMissedFaultReasons.NotSelected)]
    // Evidence that does not decide.
    [InlineData("dotnet test backend.Tests/Demo.csproj --filter \"Name=Counts_lanes\"", "", PostMergeMissedFaultReasons.Unknown)]
    [InlineData("dotnet test backend.Tests/Demo.csproj --filter \"Category!=Guard\"", null, PostMergeMissedFaultReasons.Unknown)]
    [InlineData("dotnet test backend.Tests/Demo.csproj --filter \"FullyQualifiedName~Other\"", null, PostMergeMissedFaultReasons.Unknown)]
    public void A_dotnet_test_is_compared_by_project_and_filter(string command, string? category, string reason)
        => Assert.Equal(reason, Decide(new(Test, "backend", Suite, null, category is null ? null : category == "" ? [] : [category]), command));

    [Theory]
    [InlineData(Vitest, PostMergeMissedFaultReasons.SelectedAndGreen)]
    [InlineData(Vitest + " -- --include src/app/board.spec.ts", PostMergeMissedFaultReasons.SelectedAndGreen)]
    [InlineData(Vitest + " -- --include src/app/other.spec.ts", PostMergeMissedFaultReasons.NotSelected)]
    [InlineData("dotnet test backend.Tests/Demo.csproj", PostMergeMissedFaultReasons.NotSelected)]
    [InlineData(Vitest + " -- --shard 1/2", PostMergeMissedFaultReasons.Unknown)]
    public void A_frontend_test_is_compared_by_command_and_file(string command, string reason)
        => Assert.Equal(reason, Decide(new("src/app/board.spec.ts > Board > shows lanes", "frontend", Vitest, null, null), command));

    [Fact]
    public void The_class_list_settles_a_filter_that_cannot_be_read()
        => Assert.Equal(PostMergeMissedFaultReasons.SelectedAndGreen, MissedFaultPolicy.Decide(
            new(Test, "backend", Suite, null, null), new("review", true, new TestSelectionAudit
            {
                SelectedCommands = ["dotnet test backend.Tests/Demo.csproj --filter \"Name~Counts\""],
                SelectedTestClasses = ["BoardTests"],
            })));

    private static string Decide(MissedFaultTest test, string command)
        => MissedFaultPolicy.Decide(test, new("review", true, new TestSelectionAudit { SelectedCommands = [command] }));
}
