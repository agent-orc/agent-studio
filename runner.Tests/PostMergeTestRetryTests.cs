using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class PostMergeTestRetryTests
{
    [Theory]
    [InlineData("--filter=")]
    [InlineData("--filter ")]
    public Task RepeatPreservesLiteralShellCharactersInASingleQuotedFilter(string option)
    {
        const string literal = "DisplayName=Price $5 \"USD\"";
        return AssertRetryArguments($"{option}'{literal}'", literal);
    }

    [Theory]
    [InlineData("--filter=")]
    [InlineData("--filter ")]
    public Task RepeatPreservesEscapedQuotesInADoubleQuotedFilter(string option)
        => AssertRetryArguments($"{option}\"DisplayName=Price \\\"USD\\\" today\"",
            "DisplayName=Price \"USD\" today");

    private static async Task AssertRetryArguments(string originalFilter, string literal)
    {
        var command = $"dotnet test a.csproj {originalFilter} --no-build";
        var calls = new List<string>();
        await PostMergeTestRetry.RepeatAsync(new(command, 1, false, FailedTests: ["Product.Tests.Fails"]),
            tests => tests, retry => { calls.Add(retry); return Task.FromResult((0, false, "")); });

        var retry = Assert.Single(calls);
        var args = await ProcessRunner.RunAsync("sh", ["-c", "printf '%s\\n' " + retry], ct: default);
        Assert.True(args.Success, args.StdErr);
        Assert.Equal(["dotnet", "test", "a.csproj", "--filter", $"({literal})&(FullyQualifiedName~Product.Tests.Fails)", "--no-build"],
            args.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task RepeatUsesWholeCommandWhenFilterCombinesQuotedSegments()
    {
        const string command = "dotnet test a.csproj --filter=\"DisplayName=Price \"'$5' --no-build";
        var calls = new List<string>();
        await PostMergeTestRetry.RepeatAsync(new(command, 1, false, FailedTests: ["Product.Tests.Fails"]),
            tests => tests, retry => { calls.Add(retry); return Task.FromResult((0, false, "")); });
        Assert.Equal(command, Assert.Single(calls));
    }

    [Fact]
    public async Task RepeatNarrowsAnEqualsFilterWithoutAddingASecondFilter()
    {
        const string command = "dotnet test a.csproj --filter=\"Category!=MachineBound\"";
        var calls = new List<string>();
        await PostMergeTestRetry.RepeatAsync(new(command, 1, false, FailedTests: ["Product.Tests.Fails"]),
            tests => tests, retry => { calls.Add(retry); return Task.FromResult((0, false, "")); });
        Assert.Equal("dotnet test a.csproj --filter \"(Category!=MachineBound)&(FullyQualifiedName~Product.Tests.Fails)\"",
            Assert.Single(calls));
    }

    [Fact]
    public async Task Confirmed_failure_runs_once_in_the_reference_envelope_and_records_the_result()
    {
        var runs = new List<PostMergeTestRun>();
        var referenceCalls = 0;
        var verdict = await PostMergeTestRetry.RepeatAsync(new("dotnet test runner.Tests/Tests.csproj", 1, false,
            FailedTests: ["Runner.Tests.Example.Fails"]), tests => tests,
            _ => Task.FromResult((1, false, "")), runs.Add, new string('a', 40),
            referenceRun: _ => { referenceCalls++; return Task.FromResult((0, false, "")); });
        Assert.Equal(1, referenceCalls);
        Assert.Equal([PostMergeRunPhases.Repeat, PostMergeRunPhases.Reference], runs.Select(run => run.Phase));
        Assert.True(runs[1].Passed);
        Assert.Equal(0, verdict.ExitCode);
        Assert.Equal(["Runner.Tests.Example.Fails"], verdict.FlakyTests);
    }

    [Theory]
    [InlineData("runner", 0)]
    [InlineData("runner", 1)]
    [InlineData("backend", 0)]
    [InlineData("task-server", 0)]
    public async Task TheoryFailureIsRepeatedOnceAndOnlyRecoveryIsFlaky(string project, int repeatExit)
    {
        var tests = PostMergeAttributor.FailedTests(
            "  Failed AgentRunner.Tests.RunTargetRenderingTests.NetworkRemoval_RequiresProofOfAbsenceWhenInspectFails(listCommand: \"exit 1\", removed: False) [1 ms]");
        const string name = "AgentRunner.Tests.RunTargetRenderingTests.NetworkRemoval_RequiresProofOfAbsenceWhenInspectFails";
        Assert.Equal([name], tests);
        var commands = new List<string>();
        var verdict = await PostMergeTestRetry.RepeatAsync(new(
            $"dotnet test {project}.Tests/Tests.csproj --no-build --filter Category!=MachineBound",
            1, false, FailedTests: tests), observed => observed, command =>
        {
            commands.Add(command);
            return Task.FromResult((repeatExit, false, ""));
        });
        Assert.Contains("FullyQualifiedName~" + name, Assert.Single(commands));
        Assert.Equal(repeatExit, verdict.ExitCode);
        Assert.Equal(repeatExit == 0 ? new[] { name } : [], verdict.FlakyTests);
        Assert.True(verdict.Retried);
    }

    [Theory]
    [InlineData("bash scripts/npm-frontend.sh run test:ci", " FAIL  src/example.spec.ts > Example > renders", 0)]
    [InlineData("bash scripts/npm-frontend.sh run test:ci", " FAIL  src/example.spec.ts > Example > renders", 1)]
    [InlineData("dotnet test runner.Tests/Tests.csproj", "Test host crashed", 0)]
    public async Task EverySuiteKindRepeatsEvenWithoutAFocusedFilter(string command, string output, int repeatExit)
    {
        var calls = new List<string>();
        var verdict = await PostMergeTestRetry.RepeatAsync(new(command, 1, false, output), tests => tests,
            retry => { calls.Add(retry); return Task.FromResult((repeatExit, false, "")); });
        Assert.Equal(command, Assert.Single(calls));
        Assert.Equal(repeatExit, verdict.ExitCode);
        Assert.True(verdict.Retried);
        if (repeatExit == 0 && command.StartsWith("bash", StringComparison.Ordinal))
            Assert.Equal(["src/example.spec.ts > Example > renders"], verdict.FlakyTests);
    }

    [Fact]
    public async Task PartialRecoveryRecordsOnlyTheRecoveredTest()
    {
        var verdict = await PostMergeTestRetry.RepeatAsync(new("dotnet test runner.Tests/Tests.csproj",
            1, false, FailedTests: ["Runner.One", "Runner.Two"]), tests => tests,
            command => Task.FromResult((command.Contains("Runner.One", StringComparison.Ordinal) ? 0 : 1, false, "")));
        Assert.Equal(1, verdict.ExitCode);
        Assert.Equal(["Runner.One"], verdict.FlakyTests);
        Assert.Equal(["Runner.Two"], verdict.FailedTests);
    }

    [Fact]
    public async Task EveryRepeatIsRecordedWithItsTestsAndDuration()
    {
        var sha = new string('b', 40);
        var recorded = new List<PostMergeTestRun>();
        await PostMergeTestRetry.RepeatAsync(new("dotnet test runner.Tests/Tests.csproj",
            1, false, FailedTests: ["Runner.One", "Runner.Two"]), tests => tests,
            command => Task.FromResult((command.Contains("Runner.One", StringComparison.Ordinal) ? 0 : 1, false, "")),
            recorded.Add, sha);
        Assert.Equal([["Runner.One"], ["Runner.Two"]], recorded.Select(run => run.Tests.ToArray()));
        Assert.All(recorded, run =>
        {
            Assert.Equal(PostMergeRunPhases.Repeat, run.Phase);
            Assert.Equal(sha, run.Sha);
            Assert.True(run.DurationMs >= 0);
        });
        Assert.Equal([PostMergeTestResults.Pass, PostMergeTestResults.Fail],
            recorded.Select((run, index) => run.ResultOf(run.Tests[0])));
    }
}
