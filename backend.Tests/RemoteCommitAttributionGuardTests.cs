using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using AgentStudio.Shared;
using AgentStudio.Tasks;

using Xunit;

namespace AgentStudio.Tests;

public sealed class RemoteCommitAttributionGuardTests
{
    [Fact]
    public void MergeOnlyContinuation_AttributesResultMergesWhenPriorWorkNamesTheCard()
    {
        var own = Commit("1111111111111111111111111111111111111111", "AGT-3947: prior work");
        var merge = Commit("2222222222222222222222222222222222222222",
            "Merge remote-tracking branch 'origin/develop' into recovery") with
        {
            IsMerge = true,
            ParentShas = [own.Sha, new string('3', 40)],
        };
        var result = RemoteCommitAttributionGuard.Attribute("AGT-3947",
            "runner/test/AGT-3947", [own, merge],
            previousCommits: [new TaskCommitInfo { Sha = own.Sha }],
            mergeParentOnIntegration: sha => sha == new string('3', 40));

        Assert.True(result.Accepted, result.Warning);
        Assert.Equal([own.Sha, merge.Sha], result.Commits.Select(commit => commit.Sha));
    }

    [Fact]
    public void MergeOnlyContinuation_RefusesForeignNonMergeAndNamesIt()
    {
        var foreign = Commit("1111111111111111111111111111111111111111",
            "AGT-9999: foreign work");
        var merge = Commit("2222222222222222222222222222222222222222", "Merge origin/develop") with
        {
            IsMerge = true,
            ParentShas = [foreign.Sha, new string('3', 40)],
        };
        var result = RemoteCommitAttributionGuard.Attribute("AGT-3947",
            "runner/test/AGT-3947", [foreign, merge],
            previousCommits: [new TaskCommitInfo { Sha = foreign.Sha }],
            mergeParentOnIntegration: sha => sha == new string('3', 40));

        Assert.False(result.Accepted);
        Assert.Contains(foreign.ShortSha, result.Warning);
        Assert.Contains("next round", result.Warning);
    }

    [Fact]
    public void MergeOnlyContinuation_RefusesMergeFromOutsideDevelop()
    {
        var own = Commit("1111111111111111111111111111111111111111", "AGT-3947: prior work");
        var merge = Commit("2222222222222222222222222222222222222222", "Merge unrelated branch") with
        {
            IsMerge = true,
            ParentShas = [own.Sha, new string('4', 40)],
        };
        var result = RemoteCommitAttributionGuard.Attribute("AGT-3947",
            "runner/test/AGT-3947", [own, merge],
            previousCommits: [new TaskCommitInfo { Sha = own.Sha }],
            mergeParentOnIntegration: _ => false);

        Assert.False(result.Accepted);
        Assert.Contains(merge.ShortSha, result.Warning);
        Assert.Contains("merge parent is not on the integration branch", result.Warning);
    }

    /// <summary>
    /// AGT-3968 (AGT-3914): a round that changed nothing re-delivers the earlier
    /// SHA. Its widened continuation range has no new commit at all and is
    /// attributed, so the result SHA is recorded for the new attempt.
    /// </summary>
    [Fact]
    public void ContinuationRange_WithoutNewCommits_IsAttributed()
    {
        var own = Commit("1111111111111111111111111111111111111111", "AGT-3914: incident card");
        var merge = Commit("2222222222222222222222222222222222222222",
            "AGT-3914: Merge latest develop into delivery") with
        {
            IsMerge = true,
            ParentShas = [own.Sha, new string('3', 40)],
        };

        var result = RemoteCommitAttributionGuard.Attribute("AGT-3914",
            "runner/test/AGT-3914", [own, merge],
            previousCommits: [new TaskCommitInfo { Sha = own.Sha }, new TaskCommitInfo { Sha = merge.Sha }],
            mergeParentOnIntegration: sha => sha == new string('3', 40),
            continuationRange: true);

        Assert.True(result.Accepted, result.Warning);
        Assert.Equal([own.Sha, merge.Sha], result.Commits.Select(commit => commit.Sha));
    }

    [Fact]
    public void ContinuationRange_WithANewNonMergeCommit_IsRejected()
    {
        var own = Commit("1111111111111111111111111111111111111111", "AGT-3914: incident card");
        var added = Commit("4444444444444444444444444444444444444444", "AGT-3914: more work");

        var result = RemoteCommitAttributionGuard.Attribute("AGT-3914",
            "runner/test/AGT-3914", [own, added],
            previousCommits: [new TaskCommitInfo { Sha = own.Sha }],
            mergeParentOnIntegration: _ => true,
            continuationRange: true);

        Assert.False(result.Accepted);
        Assert.Contains("not integration merges", result.Warning);
    }

    /// <summary>
    /// AGT-4812 (AGT-4810 on 8 December): a repair round that changed nothing
    /// delivers the repaired card's commits and the runner's develop merge.
    /// The orphan continuation range is attributable through the repair link.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrphanContinuation_LinkedRepair_AttributesTheRepairedCardsCommits(bool ownCommit)
    {
        var range = RepairRange(ownCommit ? ["AGT-4810: resolve the conflict"] : []);

        var result = RemoteCommitAttributionGuard.Attribute("AGT-4810",
            "runner/test/AGT-4810", range,
            referencedKeys: ["AGT-4746"],
            mergeParentOnIntegration: sha => sha == DevelopTip,
            continuationRange: true,
            linkedSourceKey: "AGT-4746");

        Assert.True(result.Accepted, result.Warning);
        Assert.Equal(range.Select(commit => commit.Sha), result.Commits.Select(commit => commit.Sha));
    }

    /// <summary>A normal card, or a repair without its link, carrying another card's commits stays rejected.</summary>
    [Fact]
    public void OrphanContinuation_WithoutTheRepairLink_StillRejectsTheSourceCommits()
    {
        var range = RepairRange([]);

        var result = RemoteCommitAttributionGuard.Attribute("AGT-4810",
            "runner/test/AGT-4810", range,
            referencedKeys: ["AGT-4746"],
            mergeParentOnIntegration: sha => sha == DevelopTip,
            continuationRange: true);

        Assert.False(result.Accepted);
        Assert.Contains("commits lacking task attribution", result.Warning);
        Assert.Contains(range[0].ShortSha, result.Warning);
    }

    [Fact]
    public void OrphanContinuation_LinkedRepair_StillRejectsAThirdCardsCommit()
    {
        var range = RepairRange(["AGT-9999: unrelated work"]);
        var third = range.Single(commit => commit.Subject.StartsWith("AGT-9999", StringComparison.Ordinal));

        var result = RemoteCommitAttributionGuard.Attribute("AGT-4810",
            "runner/test/AGT-4810", range,
            referencedKeys: ["AGT-4746"],
            mergeParentOnIntegration: sha => sha == DevelopTip,
            continuationRange: true,
            linkedSourceKey: "AGT-4746");

        Assert.False(result.Accepted);
        Assert.Contains(third.ShortSha, result.Warning);
        Assert.DoesNotContain(range[0].ShortSha, result.Warning);
    }

    [Fact]
    public void LinkedRepair_ForeignKeyOutsideTheLink_IsStillRejectedOnTheExactRange()
    {
        var source = Commit(new string('5', 40), "AGT-4746: studio-op: route cards");
        var foreign = Commit(new string('6', 40), "AGT-9999: unrelated work");

        var result = RemoteCommitAttributionGuard.Attribute("AGT-4810",
            "runner/test/AGT-4810", [source, foreign],
            linkedSourceKey: "AGT-4746");

        Assert.False(result.Accepted);
        Assert.Contains("foreign task 'AGT-9999'", result.Warning);
    }

    [Fact]
    public void LinkedRepair_MergeFromOutsideTheIntegrationBranch_IsStillRejected()
    {
        var range = RepairRange([]);

        var result = RemoteCommitAttributionGuard.Attribute("AGT-4810",
            "runner/test/AGT-4810", range,
            mergeParentOnIntegration: _ => false,
            continuationRange: true,
            linkedSourceKey: "AGT-4746");

        Assert.False(result.Accepted);
        Assert.Contains("merge parent is not on the integration branch", result.Warning);
    }

    private static readonly string DevelopTip = new('3', 40);

    // AGT-4746's two commits, optional further commits, then the runner's develop merge.
    private static List<GitCommitInfo> RepairRange(IReadOnlyList<string> more)
    {
        var range = new List<GitCommitInfo>
        {
            Commit("57b19ade9a" + new string('1', 30), "AGT-4746: studio-op: route cards"),
            Commit("36df17c89b" + new string('1', 30), "AGT-4746: studio-op: follow-up"),
        };
        range.AddRange(more.Select((subject, index) => Commit(new string((char)('7' + index), 40), subject)));
        range.Add(Commit(new string('2', 40), "Merge origin/develop into delivery") with
        {
            IsMerge = true,
            ParentShas = [range[^1].Sha, DevelopTip],
        });
        return range;
    }

    [Fact]
    public void CoversDelivery_AcceptsTheResultCommitRecordedInTheAttemptsGeneration()
    {
        var resultSha = new string('5', 40);
        var inherited = new TaskCommitInfo
        {
            Sha = resultSha, RunAttemptId = "run-old", ResultSha = resultSha,
            DeliveryAttemptId = "run-new",
        };
        var olderWork = new TaskCommitInfo
        {
            Sha = new string('6', 40), RunAttemptId = "run-old", ResultSha = resultSha,
            DeliveryAttemptId = "run-new",
        };

        Assert.True(RemoteCommitAttributionGuard.CoversDelivery([inherited], "run-new", resultSha));
        Assert.False(RemoteCommitAttributionGuard.CoversDelivery([olderWork], "run-new", resultSha));
        Assert.False(RemoteCommitAttributionGuard.CoversDelivery([inherited with { DeliveryAttemptId = "run-old" }],
            "run-new", resultSha));
        Assert.True(RemoteCommitAttributionGuard.CoversDelivery(
            [new TaskCommitInfo { Sha = new string('7', 40), RunAttemptId = "run-new", ResultSha = resultSha }],
            "run-new", resultSha));
    }

    [Fact]
    public void InspectRemoteDeliveryCommitRange_ExcludesTwoDevelopMergesButRejectsForeignTaskWork()
    {
        var root = Path.Combine(Path.GetTempPath(), "remote-integration-range-" + Guid.NewGuid().ToString("N"));
        var remote = Path.Combine(root, "origin.git");
        var repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(root);
        try
        {
            RunGit(root, $"init -q --bare \"{remote}\"");
            RunGit(root, $"clone -q \"{remote}\" \"{repo}\"");
            RunGit(repo, "config user.email test@example.com");
            RunGit(repo, "config user.name Test");
            RunGit(repo, "checkout -q -b develop");
            File.WriteAllText(Path.Combine(repo, "base.txt"), "base");
            RunGit(repo, "add -A");
            RunGit(repo, "commit -q -m base");
            var baseSha = RunGit(repo, "rev-parse HEAD");
            RunGit(repo, "push -q origin develop");
            RunGit(repo, "checkout -q -b runner/test/AGT-3786");
            File.WriteAllText(Path.Combine(repo, "own-one.txt"), "own one");
            RunGit(repo, "add -A");
            RunGit(repo, "commit -q -m \"test(AGT-3786): first\"");
            var ownOne = RunGit(repo, "rev-parse HEAD");
            string? resolutionMerge = null;
            string? cleanMerge = null;
            for (var index = 1; index <= 2; index++)
            {
                RunGit(repo, "checkout -q develop");
                File.WriteAllText(Path.Combine(repo, $"foreign-{index}.txt"), "foreign");
                RunGit(repo, "add -A");
                RunGit(repo, $"commit -q -m \"fix(AGT-3784): integrated {index}\"");
                RunGit(repo, "push -q origin develop");
                RunGit(repo, "checkout -q runner/test/AGT-3786");
                RunGit(repo, index == 1
                    ? "merge -q --no-ff -s ours develop -m \"Merge origin/develop\""
                    : "merge -q --no-ff develop -m \"Merge origin/develop\"");
                if (index == 1) resolutionMerge = RunGit(repo, "rev-parse HEAD");
                else cleanMerge = RunGit(repo, "rev-parse HEAD");
                File.WriteAllText(Path.Combine(repo, $"own-{index + 1}.txt"), "own");
                RunGit(repo, "add -A");
                RunGit(repo, $"commit -q -m \"test(AGT-3786): own {index + 1}\"");
            }
            var tip = RunGit(repo, "rev-parse HEAD");
            RunGit(repo, "push -q origin runner/test/AGT-3786");
            var config = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["WatchPaths:0:Name"] = "Fixture",
                    ["WatchPaths:0:RootPath"] = repo,
                    ["WatchPaths:0:RepositoryPath"] = repo,
                    ["WatchPaths:0:Path"] = Path.Combine(repo, ".orchestrator", "jobs"),
                }).Build();
            var scanner = new TaskScannerService(config,
                NullLogger<TaskScannerService>.Instance,
                new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
            var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
            var range = git.InspectRemoteDeliveryCommitRange(repo,
                "runner/test/AGT-3786", tip, "refs/heads/develop", baseSha);
            Assert.True(range.Success, range.Warning);
            Assert.Equal(5, range.Commits.Count);
            Assert.Contains(range.Commits, commit => commit.Sha == ownOne);
            Assert.Contains(range.Commits, commit => commit.Sha == resolutionMerge
                && commit.IsMerge && commit.FilesChanged == 1 && commit.ParentShas.Count == 2);
            Assert.Contains(range.Commits, commit => commit.Sha == cleanMerge
                && commit.IsMerge && commit.FilesChanged == 0 && commit.ParentShas.Count == 2);
            Assert.DoesNotContain(range.Commits, commit => commit.Subject.Contains("AGT-3784"));
            Assert.True(RemoteCommitAttributionGuard.Attribute("AGT-3786",
                "runner/test/AGT-3786", range.Commits).Accepted);

            RunGit(repo, "push -q origin HEAD:develop");
            var publishedRange = git.InspectRemoteDeliveryCommitRange(repo,
                "runner/test/AGT-3786", tip, "refs/heads/develop", baseSha);
            Assert.True(publishedRange.Success, publishedRange.Warning);
            Assert.Equal(range.Commits.Select(commit => commit.Sha),
                publishedRange.Commits.Select(commit => commit.Sha));

            File.WriteAllText(Path.Combine(repo, "foreign-work.txt"), "not integrated");
            RunGit(repo, "add -A");
            RunGit(repo, "commit -q -m \"fix(AGT-3784): foreign task work\"");
            var foreignTip = RunGit(repo, "rev-parse HEAD");
            RunGit(repo, "push -q origin runner/test/AGT-3786");
            var foreignRange = git.InspectRemoteDeliveryCommitRange(repo,
                "runner/test/AGT-3786", foreignTip, "refs/heads/develop", baseSha);
            Assert.True(foreignRange.Success, foreignRange.Warning);
            Assert.False(RemoteCommitAttributionGuard.Attribute("AGT-3786",
                "runner/test/AGT-3786", foreignRange.Commits).Accepted);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Attribute_ExactRunnerBranch_PersistsEveryBranchCommitAsAutomatic()
    {
        var commits = new[]
        {
            Commit("1111111111111111111111111111111111111111", "feat: first change"),
            Commit("2222222222222222222222222222222222222222", "test(AGT-2389): cover the change"),
        };

        var result = RemoteCommitAttributionGuard.Attribute(
            "AGT-2389",
            "runner/agent-runner-01/AGT-2389",
            commits,
            "https://github.com/example/runner.git");

        Assert.True(result.Accepted, result.Warning);
        Assert.Equal(2, result.Commits.Count);
        Assert.All(result.Commits, commit =>
        {
            Assert.Equal(CommitAttributionKinds.Automatic, commit.Attribution);
            Assert.Equal(1.0, commit.Confidence);
            Assert.Equal("https://github.com/example/runner.git", commit.Repository);
            Assert.Equal("runner/agent-runner-01/AGT-2389", commit.Branch);
        });
        Assert.Equal(commits.Select(commit => commit.Sha), result.Commits.Select(commit => commit.Sha));
    }

    [Fact]
    public void Attribute_ImmutableResultEnvelopeRef_IsAcceptedAsTaskNeutral()
    {
        // The envelope ref carries the run id + result SHA, never the task key.
        // Its identity is the fenced result SHA the caller verified, so the
        // task-key suffix rule must not reject it (AGT-2434/AGT-2445: every
        // canonical remote card lost its attributed commits).
        var result = RemoteCommitAttributionGuard.Attribute(
            "AGT-2445",
            "refs/heads/agent-studio/results/run_26f460aab3b64600837bd8a54745bd37/fence-42/3cd7da14403e934f1fc00a4782a24bb799a398a1",
            [Commit("3cd7da14403e934f1fc00a4782a24bb799a398a1", "docs: link research convention")]);

        Assert.True(result.Accepted, result.Warning);
        Assert.Single(result.Commits);
        Assert.Equal(CommitAttributionKinds.Automatic, result.Commits[0].Attribution);
    }

    [Fact]
    public void Attribute_ImmutableResultEnvelopeRef_StillRejectsForeignTaskSubjects()
    {
        var result = RemoteCommitAttributionGuard.Attribute(
            "AGT-2445",
            "agent-studio/results/run_26f460aab3b64600837bd8a54745bd37/3cd7da14403e934f1fc00a4782a24bb799a398a1",
            [Commit("1111111111111111111111111111111111111111", "fix(AGT-9999): foreign change")]);

        Assert.False(result.Accepted);
        Assert.Contains("AGT-9999", result.Warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// AGT-2494 - a divergent salvage parks the run's result on
    /// <c>&lt;card-branch&gt;-collision-&lt;local&gt;-&lt;remote&gt;</c>. Rejecting
    /// that branch as "another task's" is why the reviewed AGT-2220 delivery
    /// arrived with an empty <c>commits[]</c>.
    /// </summary>
    [Fact]
    public void Attribute_DivergentCollisionBranchOfTheSameCard_IsAttributed()
    {
        const string collision =
            "runner/agent-runner-01/AGT-2220"
            + "-collision-f538f896f538f896f538f896f538f896f538f896"
            + "-744deb892744deb892744deb892744deb892744d";

        var result = RemoteCommitAttributionGuard.Attribute(
            "AGT-2220",
            collision,
            [Commit("f538f896f538f896f538f896f538f896f538f896", "feat(AGT-2220): salvaged work")]);

        Assert.True(result.Accepted, result.Warning);
        Assert.Single(result.Commits);
        // The commit is recorded on the branch that actually holds it.
        Assert.Equal(collision, result.Commits[0].Branch);
    }

    [Fact]
    public void Attribute_CollisionBranchOfAnotherCard_IsStillRejected()
    {
        var result = RemoteCommitAttributionGuard.Attribute(
            "AGT-2220",
            "runner/agent-runner-01/AGT-2387"
            + "-collision-f538f896f538f896f538f896f538f896f538f896"
            + "-744deb892744deb892744deb892744deb892744d",
            [Commit("1111111111111111111111111111111111111111", "feat: change")]);

        Assert.False(result.Accepted);
        Assert.Empty(result.Commits);
    }

    /// <summary>
    /// Only the reconciliation's own <c>-collision-&lt;sha&gt;-&lt;sha&gt;</c> shape
    /// is stripped. A hand-made branch that merely mentions the card key must not
    /// inherit the card's attribution.
    /// </summary>
    [Theory]
    [InlineData("runner/agent-runner-01/AGT-2220-collision")]
    [InlineData("runner/agent-runner-01/AGT-2220-collision-f538f896")]
    [InlineData("runner/agent-runner-01/AGT-2220-experiment")]
    public void Attribute_BranchThatOnlyLooksLikeACollisionBranch_IsRejected(string branch)
    {
        var result = RemoteCommitAttributionGuard.Attribute(
            "AGT-2220",
            branch,
            [Commit("1111111111111111111111111111111111111111", "feat: change")]);

        Assert.False(result.Accepted);
        Assert.Empty(result.Commits);
    }

    [Fact]
    public void Attribute_ForeignTaskKeyInAnySubject_RejectsTheWholeRange()
    {
        var result = RemoteCommitAttributionGuard.Attribute(
            "AGT-2242",
            "runner/agent-runner-01/AGT-2242",
            [
                Commit("1111111111111111111111111111111111111111", "fix(AGT-2242): own change"),
                Commit("2222222222222222222222222222222222222222", "docs(AGT-2240): foreign change"),
            ]);

        Assert.False(result.Accepted);
        Assert.Empty(result.Commits);
        Assert.Contains("AGT-2240", result.Warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// AGT-3717: the Deploy 38 runner wrote the card title into its salvage
    /// subject. Playthrough slices and follow-up cards name other keys there.
    /// </summary>
    [Theory]
    [InlineData("AGT-3702: CP-9 · Guided playthrough slice")]
    [InlineData("AGT-3702: Follow-up: review findings in AGT-3591")]
    public void Attribute_OwnRunnerSalvageCommitWithKeyShapedTitle_IsAttributed(string subject)
    {
        var commits = new[]
        {
            Commit("1111111111111111111111111111111111111111", "fix(AGT-3702): agent change"),
            Commit("2222222222222222222222222222222222222222", subject,
                SalvageMessage(subject, "AGT-3702")),
        };

        var result = RemoteCommitAttributionGuard.Attribute(
            "AGT-3702", "runner/agent-runner-01/AGT-3702", commits);

        Assert.True(result.Accepted, result.Warning);
        Assert.Equal(commits.Select(commit => commit.Sha), result.Commits.Select(commit => commit.Sha));
    }

    [Fact]
    public void Attribute_ForeignKeyInAgentCommit_IsRejectedNextToTheOwnSalvageCommit()
    {
        const string salvage = "AGT-3702: CP-9 · Guided playthrough slice";
        var result = RemoteCommitAttributionGuard.Attribute(
            "AGT-3702",
            "runner/agent-runner-01/AGT-3702",
            [
                Commit("1111111111111111111111111111111111111111", "docs(CP-9): foreign change"),
                Commit("2222222222222222222222222222222222222222", salvage,
                    SalvageMessage(salvage, "AGT-3702")),
            ]);

        Assert.False(result.Accepted);
        Assert.Empty(result.Commits);
        Assert.Contains("CP-9", result.Warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// Only the salvage commit of the expected card is exempt. One that a
    /// runner made for another card, or a message without the salvage
    /// trailer, is scanned like every agent commit. The subject carries no
    /// own key here: since AGT-3854 a subject naming the card's own key is
    /// the card's work.
    /// </summary>
    [Theory]
    [InlineData("Agent-Studio-Task: AGT-3591\nAgent-Studio-Salvage: teardown")]
    [InlineData("Agent-Studio-Task: AGT-3702")]
    [InlineData("Agent-Studio-Salvage: teardown")]
    public void Attribute_SalvageTrailersOfAnotherCardOrIncomplete_StillScanTheSubject(string trailers)
    {
        const string subject = "CP-9 · Guided playthrough slice";
        var result = RemoteCommitAttributionGuard.Attribute(
            "AGT-3702",
            "runner/agent-runner-01/AGT-3702",
            [Commit("2222222222222222222222222222222222222222", subject,
                $"{subject}\n\nRunner committed changes the agent left uncommitted (outcome Done).\n\n"
                + trailers)]);

        Assert.False(result.Accepted);
        Assert.Contains("CP-9", result.Warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// AGT-3808 (16.11.2026): one commit per playthrough finding, each subject
    /// named by its draft id. The range was rejected as foreign work.
    /// </summary>
    [Fact]
    public void Attribute_AGT3808FindingIdSubjects_AreAttributed()
    {
        var commits = new[]
        {
            Commit("56d5a68f3611111111111111111111111111111a",
                "AGT-3794-F13: keep per-run tokens and cost in the narrow Overview pane"),
            Commit("2222222222222222222222222222222222222222",
                "AGT-3794-F14: second finding of the playthrough"),
            Commit("3333333333333333333333333333333333333333",
                "AGT-3794-F15: third finding of the playthrough"),
        };

        var result = RemoteCommitAttributionGuard.Attribute(
            "AGT-3808", "runner/agent-runner-01/AGT-3808", commits);

        Assert.True(result.Accepted, result.Warning);
        Assert.Equal(commits.Select(commit => commit.Sha), result.Commits.Select(commit => commit.Sha));
    }

    [Theory]
    [InlineData("AGT-3794-F13: keep per-run tokens")]
    [InlineData("fix(AGT-3796-D9): draft follow-up")]
    [InlineData("AGT-3794-13b: numbered finding")]
    public void ForeignKeyInSubject_FindingOrDraftId_IsNotATaskKey(string subject)
        => Assert.Null(RemoteCommitAttributionGuard.ForeignKeyInSubject(subject, "AGT-3808"));

    [Theory]
    [InlineData("AGT-3794: playthrough fix", "AGT-3794")]
    [InlineData("fix(AGT-3794) - trailing dash text", "AGT-3794")]
    [InlineData("AGT-3794-F13 and AGT-2240", "AGT-2240")]
    public void ForeignKeyInSubject_PlainKey_IsStillATaskKey(string subject, string expected)
        => Assert.Equal(expected, RemoteCommitAttributionGuard.ForeignKeyInSubject(subject, "AGT-3808"));

    [Fact]
    public void Attribute_KeyTheCardReferences_IsAllowed()
    {
        var result = RemoteCommitAttributionGuard.Attribute(
            "AGT-3808",
            "runner/agent-runner-01/AGT-3808",
            [
                Commit("1111111111111111111111111111111111111111", "feat: builds on AGT-3593"),
                Commit("2222222222222222222222222222222222222222", "docs(AGT-3794): playthrough notes"),
            ],
            referencedKeys: ["AGT-3593", "AGT-3794"]);

        Assert.True(result.Accepted, result.Warning);
        Assert.Equal(2, result.Commits.Count);
    }

    [Fact]
    public void Attribute_SubjectNamingTheOwnKey_IsAttributedNextToAnotherKey()
    {
        var result = RemoteCommitAttributionGuard.Attribute(
            "AGT-3808",
            "runner/agent-runner-01/AGT-3808",
            [Commit("1111111111111111111111111111111111111111", "fix(AGT-3808): align with AGT-2240")]);

        Assert.True(result.Accepted, result.Warning);
        Assert.Single(result.Commits);
    }

    [Fact]
    public void Attribute_SubjectNamingOnlyAnUnreferencedForeignKey_StillRejectsTheRange()
    {
        var result = RemoteCommitAttributionGuard.Attribute(
            "AGT-3808",
            "runner/agent-runner-01/AGT-3808",
            [
                Commit("1111111111111111111111111111111111111111", "AGT-3794-F13: own finding"),
                Commit("2222222222222222222222222222222222222222", "feat: builds on AGT-3593 and AGT-2240"),
            ],
            referencedKeys: ["AGT-3593", "AGT-3794"]);

        Assert.False(result.Accepted);
        Assert.Empty(result.Commits);
        Assert.Contains("names foreign task 'AGT-2240'", result.Warning, StringComparison.Ordinal);
    }

    [Fact]
    public void CardReferencedKeys_ReadsRelationsTitleAndBrief()
    {
        var folder = Path.Combine(Path.GetTempPath(), "card-referenced-keys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "prompt.md"),
                "Fix AGT-3794-F13, AGT-3794-F14 and AGT-3794-F15 for AGT-3808.");
            File.WriteAllText(Path.Combine(folder, "prompt-2.md"), "Also see AGT-3700.");
            var task = new TaskInfo
            {
                Id = "AGT-3808",
                Key = "AGT-3808",
                Title = "Overview pane follow-up of AGT-3790",
                FolderPath = folder,
                References = new TaskReferences
                {
                    DependsOn = [new TaskDependencyReference("AGT-3593")],
                    RelatedTo = ["AGT-3601"],
                },
            };

            var keys = RemoteCommitAttributionGuard.CardReferencedKeys(task);

            Assert.Equal(
                ["AGT-3593", "AGT-3601", "AGT-3700", "AGT-3790", "AGT-3794"],
                keys.Select(key => key.ToUpperInvariant()).Order(StringComparer.Ordinal));
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Attribute_BranchForAnotherTask_RejectsTheWholeRange()
    {
        var result = RemoteCommitAttributionGuard.Attribute(
            "AGT-2386",
            "runner/agent-runner-01/AGT-2387",
            [Commit("1111111111111111111111111111111111111111", "feat: change")]);

        Assert.False(result.Accepted);
        Assert.Empty(result.Commits);
        Assert.Contains("AGT-2386", result.Warning, StringComparison.Ordinal);
    }

    [Fact]
    public void InspectRemoteDeliveryCommitRange_FetchesExactMergeBaseToPushedTip()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "remote-attribution-range-" + Guid.NewGuid().ToString("N"));
        var remote = Path.Combine(root, "origin.git");
        var repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(root);
        try
        {
            RunGit(root, $"init -q --bare \"{remote}\"");
            RunGit(root, $"clone -q \"{remote}\" \"{repo}\"");
            RunGit(repo, "config user.email test@example.com");
            RunGit(repo, "config user.name Test");
            RunGit(repo, "checkout -q -b main");
            File.WriteAllText(Path.Combine(repo, "base.txt"), "base");
            RunGit(repo, "add -A");
            RunGit(repo, "commit -q -m \"chore: base\"");
            var baseSha = RunGit(repo, "rev-parse HEAD");
            RunGit(repo, "push -q origin main");
            RunGit(repo, "checkout -q -b develop");
            RunGit(repo, "push -q origin develop");
            RunGit(repo, "checkout -q -b runner/agent-runner-01/AGT-2389 main");
            File.WriteAllText(Path.Combine(repo, "first.txt"), "first");
            RunGit(repo, "add -A");
            RunGit(repo, "commit -q -m \"feat: first\"");
            var first = RunGit(repo, "rev-parse HEAD");
            File.WriteAllText(Path.Combine(repo, "second.txt"), "second");
            RunGit(repo, "add -A");
            RunGit(repo, "commit -q -m \"AGT-2389: second delivery\" -m \"Runner committed changes the agent left uncommitted (outcome Done).\" -m \"Agent-Studio-Salvage: teardown\"");
            var tip = RunGit(repo, "rev-parse HEAD");
            RunGit(repo, "push -q origin runner/agent-runner-01/AGT-2389");

            var config = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["WatchPaths:0:Name"] = "Fixture",
                    ["WatchPaths:0:RootPath"] = repo,
                    ["WatchPaths:0:RepositoryPath"] = repo,
                    ["WatchPaths:0:Path"] = Path.Combine(repo, ".orchestrator", "jobs"),
                }).Build();
            var summary = new SummaryGenerationService(
                NullLogger<SummaryGenerationService>.Instance,
                config);
            var scanner = new TaskScannerService(
                config,
                NullLogger<TaskScannerService>.Instance,
                summary);
            var git = new GitService(NullLogger<GitService>.Instance, scanner, config);

            var range = git.InspectRemoteDeliveryCommitRange(
                repo,
                "runner/agent-runner-01/AGT-2389",
                tip,
                "refs/heads/main");

            Assert.True(range.Success, range.Warning);
            Assert.Equal("refs/heads/main", range.IntegrationBranch);
            Assert.Equal(baseSha, range.MergeBaseSha);
            Assert.Equal(tip, range.TipSha);
            Assert.Equal([first, tip], range.Commits.Select(commit => commit.Sha));
            Assert.Contains("Agent-Studio-Salvage: teardown", range.Commits[1].Body);
            var attributed = RemoteCommitAttributionGuard.Attribute(
                "AGT-2389", "runner/agent-runner-01/AGT-2389", range.Commits);
            Assert.True(attributed.Accepted, attributed.Warning);
            Assert.Contains("Agent-Studio-Salvage: teardown", attributed.Commits[1].Message);

            // TE/CAC release tasks can fast-forward main themselves before the
            // remote completion reaches Agent Studio. A live merge-base then is
            // the result itself and the legacy range collapses to zero commits.
            RunGit(repo, "push -q origin HEAD:main");
            var collapsed = git.InspectRemoteDeliveryCommitRange(
                repo,
                "runner/agent-runner-01/AGT-2389",
                tip,
                "refs/heads/main");
            Assert.True(collapsed.Success, collapsed.Warning);
            Assert.Empty(collapsed.Commits);

            var exactEnvelopeRange = git.InspectRemoteDeliveryCommitRange(
                repo,
                "runner/agent-runner-01/AGT-2389",
                tip,
                "refs/heads/main",
                baseSha);
            Assert.True(exactEnvelopeRange.Success, exactEnvelopeRange.Warning);
            Assert.Equal(baseSha, exactEnvelopeRange.MergeBaseSha);
            Assert.Equal([first, tip], exactEnvelopeRange.Commits.Select(commit => commit.Sha));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void InspectRemoteDeliveryCommitRange_RebasedPastUntransferredRunnerMerge_UsesOwnedHistory()
    {
        var root = Path.Combine(Path.GetTempPath(), "remote-rebased-base-" + Guid.NewGuid().ToString("N"));
        var remote = Path.Combine(root, "origin.git");
        var runner = Path.Combine(root, "runner");
        var server = Path.Combine(root, "server");
        Directory.CreateDirectory(root);
        try
        {
            RunGit(root, $"init -q --bare \"{remote}\"");
            RunGit(root, $"clone -q \"{remote}\" \"{runner}\"");
            RunGit(runner, "config user.email test@example.com");
            RunGit(runner, "config user.name Test");
            RunGit(runner, "checkout -q -b develop");
            File.WriteAllText(Path.Combine(runner, "base.txt"), "base");
            RunGit(runner, "add -A");
            RunGit(runner, "commit -q -m \"chore: base\"");
            var original = RunGit(runner, "rev-parse HEAD");
            RunGit(runner, "push -q origin develop");
            RunGit(runner, "checkout -q -b runner/test/AGT-2389");
            File.WriteAllText(Path.Combine(runner, "old.txt"), "old");
            RunGit(runner, "add -A");
            RunGit(runner, "commit -q -m \"docs: previous result\"");
            var previous = RunGit(runner, "rev-parse HEAD");
            RunGit(runner, "checkout -q develop");
            File.WriteAllText(Path.Combine(runner, "develop.txt"), "develop");
            RunGit(runner, "add -A");
            RunGit(runner, "commit -q -m \"docs: develop moves\"");
            var develop = RunGit(runner, "rev-parse HEAD");
            RunGit(runner, "push -q origin develop");
            RunGit(runner, "checkout -q runner/test/AGT-2389");
            RunGit(runner, "merge -q --no-ff develop -m \"Merge remote-tracking branch 'origin/develop' into runner/test/AGT-2389\"");
            var fencedBase = RunGit(runner, "rev-parse HEAD");
            Assert.Equal($"{fencedBase} {previous} {develop}",
                RunGit(runner, "rev-list --parents -n 1 HEAD"));
            // The new result is rebased onto develop, so the runner merge is
            // absent from the pushed result and from the server object store.
            RunGit(runner, "reset -q --hard develop");
            File.WriteAllText(Path.Combine(runner, "delivery.txt"), "delivery");
            RunGit(runner, "add -A");
            RunGit(runner, "commit -q -m \"feat: own delivery\" -m \"Agent-Studio-Task: AGT-2389\"");
            var tip = RunGit(runner, "rev-parse HEAD");
            RunGit(runner, $"push -q origin {tip}:refs/heads/runner/test/AGT-2389");
            RunGit(root, $"clone -q \"{remote}\" \"{server}\"");
            var config = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["WatchPaths:0:Name"] = "Fixture",
                    ["WatchPaths:0:RootPath"] = server,
                    ["WatchPaths:0:RepositoryPath"] = server,
                    ["WatchPaths:0:Path"] = Path.Combine(server, ".orchestrator", "jobs"),
                }).Build();
            var scanner = new TaskScannerService(config,
                NullLogger<TaskScannerService>.Instance,
                new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
            var git = new GitService(NullLogger<GitService>.Instance, scanner, config);

            var range = git.InspectRemoteDeliveryCommitRange(server,
                "runner/test/AGT-2389", tip, "refs/heads/develop", fencedBase,
                taskKey: "AGT-2389");

            Assert.True(range.Success, range.Warning);
            Assert.Equal(develop, range.MergeBaseSha);
            Assert.Equal([tip], range.Commits.Select(commit => commit.Sha));
            Assert.Contains(fencedBase[..8], range.Warning);
            Assert.True(RemoteCommitAttributionGuard.Attribute("AGT-2389",
                "runner/test/AGT-2389", range.Commits).Accepted);
            Assert.NotEqual(original, develop);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Windows MAX_PATH regression behind the AGT-2494 fixture failures, in both
    /// manifestations. First, git disambiguates every revision argument against
    /// the working tree, and the <c>lstat</c> of the literal
    /// <c>&lt;sha&gt;..&lt;ref&gt;</c> fails with "Filename too long" instead of
    /// "not found" once checkout path plus argument exceed 260 characters -
    /// <c>rev-list --count</c> then dies with exit 128 on a perfectly valid
    /// range. Second, fetching the ref writes
    /// <c>.git/refs/remotes/origin/&lt;branch&gt;.lock</c>, and once that path
    /// crosses the same limit the fetch dies with "cannot lock ref" unless the
    /// spawn runs with <c>core.longpaths=true</c>. The delivery ref below is
    /// sized so that the range argument AND the remote-tracking loose ref cross
    /// the limit from this fixture's checkout while the refs the fixture itself
    /// writes stay below it; the delivery must still verify and attribute. On
    /// other platforms the test simply exercises a long ref.
    /// </summary>
    [Fact]
    public void InspectRemoteDeliveryCommitRange_LongDeliveryRef_IsNotDisambiguatedAgainstTheWorkingTree()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "remote-attribution-long-ref-" + Guid.NewGuid().ToString("N"));
        var remote = Path.Combine(root, "origin.git");
        var repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(root);
        try
        {
            // "<sha>..refs/remotes/origin/<branch>" is the argument git stats.
            const int rangeArgumentOverhead = 40 + 2 + 20;
            // "\.git\refs\remotes\origin\<branch>.lock" is written by the product's fetch.
            const int remoteTrackingRefOverhead = 26 + 5;
            // "\.git\refs\heads\<branch>.lock" is written by the fixture's own git.
            const int localHeadsRefOverhead = 17 + 5;
            const string prefix = "runner/agent-runner-01/AGT-2494-collision-";
            var branchLength = Math.Max(prefix.Length + 8, 233 - repo.Length);
            var branch = prefix + new string('f', branchLength - prefix.Length);
            Assert.True(
                repo.Length + 1 + rangeArgumentOverhead + branch.Length > 260,
                "the fixture must push the range argument past MAX_PATH");
            Assert.True(
                repo.Length + remoteTrackingRefOverhead + branch.Length > 260,
                "the fixture must push the fetched remote-tracking ref past MAX_PATH");
            Assert.True(
                repo.Length + localHeadsRefOverhead + branch.Length <= 259,
                "the fixture must keep the refs its own git writes below MAX_PATH");

            RunGit(root, $"init -q --bare \"{remote}\"");
            RunGit(root, $"clone -q \"{remote}\" \"{repo}\"");
            RunGit(repo, "config user.email test@example.com");
            RunGit(repo, "config user.name Test");
            RunGit(repo, "checkout -q -b main");
            File.WriteAllText(Path.Combine(repo, "base.txt"), "base");
            RunGit(repo, "add -A");
            RunGit(repo, "commit -q -m \"chore: base\"");
            var baseSha = RunGit(repo, "rev-parse HEAD");
            RunGit(repo, "push -q origin main");
            RunGit(repo, $"checkout -q -b {branch} main");
            File.WriteAllText(Path.Combine(repo, "result.txt"), "result");
            RunGit(repo, "add -A");
            RunGit(repo, "commit -q -m \"feat(AGT-2494): the delivered result\"");
            var tip = RunGit(repo, "rev-parse HEAD");
            RunGit(repo, $"push -q origin {branch}");
            RunGit(repo, "checkout -q main");

            var config = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["WatchPaths:0:Name"] = "Fixture",
                    ["WatchPaths:0:RootPath"] = repo,
                    ["WatchPaths:0:RepositoryPath"] = repo,
                    ["WatchPaths:0:Path"] = Path.Combine(repo, ".orchestrator", "jobs"),
                }).Build();
            var summary = new SummaryGenerationService(
                NullLogger<SummaryGenerationService>.Instance,
                config);
            var scanner = new TaskScannerService(
                config,
                NullLogger<TaskScannerService>.Instance,
                summary);
            var git = new GitService(NullLogger<GitService>.Instance, scanner, config);

            var range = git.InspectRemoteDeliveryCommitRange(repo, branch, tip, "refs/heads/main");

            Assert.True(range.Success, range.Warning);
            Assert.Equal(DeliveryVerificationStatus.Verified, range.Verification);
            Assert.Equal(baseSha, range.MergeBaseSha);
            Assert.Equal(tip, range.TipSha);
            Assert.Equal([tip], range.Commits.Select(commit => commit.Sha));

            // The same range through the batch helper the board uses.
            Assert.Equal(
                [tip],
                git.GetReachableShaSet(repo, baseSha, $"refs/remotes/origin/{branch}"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static GitCommitInfo Commit(string sha, string subject, string? body = null) =>
        new(
            sha,
            sha[..8],
            DateTime.SpecifyKind(new DateTime(2026, 7, 28), DateTimeKind.Utc),
            "Agent Studio Runner",
            subject,
            1,
            1,
            0,
            body);

    private static string SalvageMessage(string subject, string taskKey) =>
        $"{subject}\n\nRunner committed changes the agent left uncommitted (outcome Done).\n\n"
        + $"Agent-Studio-Task: {taskKey}\nAgent-Studio-Run: run_fixture\n"
        + "Agent-Studio-Salvage: teardown\nAgent-Studio-Outcome: Done";

    private static string RunGit(string cwd, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "git",
            Arguments = arguments,
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {arguments} failed: {error}");
        return output.Trim();
    }
}
