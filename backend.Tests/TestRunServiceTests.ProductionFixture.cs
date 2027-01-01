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
    [InlineData(0, "C5DAB59DD7DC56B862DAB2FEE352D58F4488858805E4B71F7131DEE4EFA42450", 49)]
    [InlineData(20, "68D05E858C438A405D6D8F1A27914F29123A643C7BC8D9B0EF9E840CF65C8542", 89)]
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

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_KnownPairs_AreNotWalkedAgain()
    {
        const int cardCount = 2_000;
        const int reportCount = 5_000;
        const int firstCard = 8_000;
        var stack = BuildStack();
        var commits = ImportMergedHistory(stack.Repo, mainCommits: 10_835);
        Assert.True(int.Parse(Git(stack.Repo, "rev-list", "--count", "develop")) >= 13_000);
        var jobs = Enumerable.Range(0, cardCount)
            .Select(index => Task($"reviewed-{index}", stack.Storage, commits[firstCard + index], DateTime.UnixEpoch) with
            {
                Key = $"DEM-{index}",
                IntegrationBranch = "develop",
                FolderPath = Path.Combine(stack.Storage, $"reviewed-{index}"),
            })
            .ToArray();
        foreach (var job in jobs) Directory.CreateDirectory(job.FolderPath);
        int[] offsets = [1, 0, -2];
        for (var report = 0; report < reportCount; report++)
        {
            // First a review of a later commit, then of the card commit, then of an earlier one.
            // No two cards ask for the two directions of the same pair.
            var card = report % cardCount;
            WriteReport(jobs[card], report, commits[firstCard + card + offsets[report / cardCount]]);
        }

        var first = stack.Service.BuildLookup(jobs);
        Assert.Equal(2, first[jobs[0].TaskKey].Sources.Count);
        Assert.Equal("proven", first[jobs[0].TaskKey].EvidenceState);
        var walks = stack.Service.AncestryComputations;
        // At most one walk per open pair; pairs of the same review commit share a walk.
        Assert.InRange(walks, 1, 3_000);
        var readings = stack.Service.BoundedCaches().ToArray();
        Assert.Equal(3_000, readings.Sum(reading => reading.Entries));
        Assert.All(readings, reading => Assert.True(reading.EstimatedBytes <= 400 * reading.Entries));
        Assert.Equal(16L * 1024 * 1024, readings.Sum(reading => reading.LimitBytes));

        jobs[1] = jobs[1] with { State = TaskStates.Completed };
        var moved = stack.Service.BuildLookup(jobs);
        Assert.NotSame(first[jobs[1].TaskKey], moved[jobs[1].TaskKey]);
        Assert.Equal(walks, stack.Service.AncestryComputations);

        WriteReport(jobs[7], reportCount, commits[firstCard + 500]);
        var reviewed = stack.Service.BuildLookup(jobs);
        Assert.Equal(3, reviewed[jobs[7].TaskKey].Sources.Count);
        Assert.Equal(walks + 1, stack.Service.AncestryComputations);

        Git(stack.Repo, "pack-refs", "--all");
        var packed = Path.Combine(stack.Repo, ".git", "packed-refs");
        var content = File.ReadAllText(packed);
        stack.Service.BuildLookup(jobs);
        File.WriteAllText(packed, content);
        File.SetLastWriteTimeUtc(packed, DateTime.UnixEpoch.AddDays(20_000));
        var rewritten = stack.Service.BuildLookup(jobs);
        Assert.NotSame(reviewed[jobs[7].TaskKey], rewritten[jobs[7].TaskKey]);
        Assert.Equal(walks + 1, stack.Service.AncestryComputations);
    }

    private static void WriteReport(TaskInfo job, int report, string commit) => File.WriteAllText(
        Path.Combine(job.FolderPath, $"remote-review-grade-review-{report}.md"),
        $"""
         ---
         type: remote-review-grade
         attemptId: "review-{report}"
         receivedAt: 2026-07-29T20:41:22Z
         outcome: "Pass"
         actualHead: "{commit}"
         ---

         ## Aspect verdicts

         | Aspect | Status | Classification | Summary |
         | --- | --- | --- | --- |
         | build-tests | pass | CommandPassed | Review command passed. |
         """);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_NewReplaceRef_ComputesThePairAgain(bool packedRef)
    {
        var stack = BuildStack();
        var root = RevParse(stack.Repo, "HEAD");
        Commit(stack.Repo, "card.txt", "card", "Card revision");
        var card = RevParse(stack.Repo, "HEAD");
        Commit(stack.Repo, "between.txt", "between", "Between");
        Commit(stack.Repo, "tested.txt", "tested", "Tested revision");
        var tested = RevParse(stack.Repo, "HEAD");
        var folder = Path.Combine(stack.Storage, "replaced");
        Directory.CreateDirectory(folder);
        var job = Task("replaced", stack.Storage, card) with { FolderPath = folder };
        WriteReport(job, 1, tested);
        Assert.Equal(2, stack.Service.BuildLookup([job])[job.TaskKey].Distance);
        Assert.Equal(1, stack.Service.AncestryComputations);

        // The replacement takes the card commit out of the history of the tested commit.
        var replacement = Git(stack.Repo, "commit-tree", $"{tested}^{{tree}}", "-p", root, "-m", "Replacement").Trim();
        if (packedRef)
        {
            File.WriteAllText(Path.Combine(stack.Repo, ".git", "packed-refs"),
                $"# pack-refs with: peeled fully-peeled sorted \n{replacement} refs/replace/{tested}\n");
        }
        else
        {
            Git(stack.Repo, "update-ref", $"refs/replace/{tested}", replacement);
        }

        var replaced = stack.Service.BuildLookup([job])[job.TaskKey];
        Assert.Empty(replaced.Sources);
        Assert.Equal(2, stack.Service.AncestryComputations);

        if (packedRef) return;
        // Packing the same replace ref does not change the history.
        Git(stack.Repo, "pack-refs", "--all");
        Assert.Empty(stack.Service.BuildLookup([job])[job.TaskKey].Sources);
        Assert.Equal(2, stack.Service.AncestryComputations);
    }

    private static string[] ImportMergedHistory(string repo, int mainCommits = 10_000)
    {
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
