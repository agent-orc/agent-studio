using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: The fixed dates are fixture commit and evidence data.
public sealed partial class TestRunServiceTests
{
    [Theory]
    [InlineData(0, "C5DAB59DD7DC56B862DAB2FEE352D58F4488858805E4B71F7131DEE4EFA42450", 50)]
    [InlineData(20, "68D05E858C438A405D6D8F1A27914F29123A643C7BC8D9B0EF9E840CF65C8542", 2_069)]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_ProductionFixture(int runCount, string baselineDigest, int expectedComputations)
    {
        const int cardCount = 2_000;
        const int firstCard = 8_000;
        var stack = BuildStack();
        var commits = ImportMergedHistory(stack.Repo);
        var jobs = Enumerable.Range(firstCard, cardCount)
            .Select(index => Task($"fixture-{index}", stack.Storage, commits[index], DateTime.UnixEpoch)
                with { Key = $"DEM-{index}", IntegrationBranch = "develop" })
            .ToArray();
        for (var index = 0; index < 50; index++)
        {
            var card = index * 40;
            var folder = Path.Combine(stack.Storage, jobs[card].Id);
            var postSteps = Path.Combine(folder, "post-steps");
            var source = commits[firstCard + card + (index == 0 ? 0 : 1)];
            Directory.CreateDirectory(postSteps);
            File.WriteAllText(Path.Combine(postSteps, "build-test-gate-1.log"),
                $"verdict=Ok testedSha={source} completedAtUtc=2026-07-29T20:40:00Z\n");
            jobs[card] = jobs[card] with { FolderPath = folder };
        }

        var store = new TestRunStore(stack.Configuration);
        for (var index = 0; index < runCount; index++)
        {
            var state = (index % 4) switch
            {
                0 => TestRunStates.Planned,
                1 => TestRunStates.Running,
                _ => TestRunStates.Completed,
            };
            store.Add(stack.Project.Id, new TestRunRecord
            {
                Id = $"TR-fixture-{index}",
                ProjectId = stack.Project.Id,
                Commit = commits[firstCard + index * 90],
                Branch = "develop",
                State = state,
                Result = state == TestRunStates.Completed ? TestRunResults.Passed : null,
                PlannedOrder = index + 1,
                CreatedAt = DateTime.UnixEpoch.AddSeconds(index),
            });
        }

        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        var evidence = stack.Service.BuildLookup(jobs);
        var elapsed = Stopwatch.GetElapsedTime(start);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        Assert.Equal(cardCount, evidence.Count);
        var sorted = new SortedDictionary<string, TaskTestRunEvidence>(evidence, StringComparer.Ordinal);
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(sorted)));
        output.WriteLine(FormattableString.Invariant(
            $"{runCount} runs: {elapsed.TotalMilliseconds:F3} ms, {allocated} bytes, evidence SHA-256 {digest}"));
        // The baseline serializes every evidence field and source in ordinal card-key order.
        Assert.Equal(baselineDigest, digest);
        Assert.Equal(expectedComputations, stack.Service.AncestryComputations);

        jobs[1] = jobs[1] with { State = TaskStates.Completed };
        var afterStateChange = stack.Service.BuildLookup(jobs);
        Assert.NotSame(evidence[jobs[1].TaskKey], afterStateChange[jobs[1].TaskKey]);
        Assert.Equal(expectedComputations, stack.Service.AncestryComputations);
    }

    private static string[] ImportMergedHistory(string repo)
    {
        const int mainCommits = 10_000;
        const string main = "refs/heads/fixture";
        const string side = "refs/heads/fixture-side";
        const string committer = "committer Fixture <fixture@example.invalid> 1793100580 +0000\n";
        var import = new StringBuilder();
        var mainMark = 0;
        for (var index = 0; index < mainCommits; index++)
        {
            var merge = index % 5 == 4;
            var nextMainMark = index * 2 + 2;
            if (merge)
            {
                import.Append($"commit {side}\nmark :{nextMainMark - 1}\n{committer}")
                    .Append($"data 4\nside\nfrom :{mainMark}\n\n");
            }
            import.Append($"commit {main}\nmark :{nextMainMark}\n{committer}data 4\nmain\n");
            if (merge) import.Append($"merge :{nextMainMark - 1}\n");
            import.Append('\n');
            mainMark = nextMainMark;
        }
        GitWithInput(repo, import.ToString(), "fast-import", "--quiet");
        Git(repo, "update-ref", "refs/heads/develop", main);
        return Git(repo, "rev-list", "--first-parent", "--reverse", "develop")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
