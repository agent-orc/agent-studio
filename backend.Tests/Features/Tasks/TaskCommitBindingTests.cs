using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using AgentStudio.Git;
using AgentStudio.Pipeline;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Tests for the task -&gt; commit binding rules. Tasks regularly produce
/// more than one commit across iterations (continue-mode follow-up,
/// crash-recovery commit + repair, operator-driven steers); each new
/// commit lands on the task's <c>commits</c> chain via
/// <see cref="TaskMutationService.AppendJobCommitOnFolder"/>.
///
/// <para>
/// The rules these tests pin:
/// </para>
/// <list type="bullet">
/// <item>Appending a commit to a job with no prior commits seeds the
///   chain with one entry and updates the legacy singular <c>commit</c>
///   field.</item>
/// <item>Appending a second commit grows the chain to two entries in
///   chronological order; singular <c>commit</c> moves to the newest.</item>
/// <item>A commit that shares its SHA with an existing entry replaces
///   that entry in place rather than bloating the chain - re-stamping
///   the same SHA refreshes metadata (file count, message) without
///   re-ordering.</item>
/// <item>A legacy <c>task.json</c> that carries only the singular
///   <c>commit</c> field gets migrated to the array on the first
///   append, with the legacy entry preserved as the chain head.</item>
/// </list>
/// </summary>
public class TaskCommitBindingTests : IDisposable
{
    private readonly string _workspace;
    private readonly string _watchPath;
    private const string Project = "demo";

    public TaskCommitBindingTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "rdo-task-commit-bind-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspace, "projects", Project);
        Directory.CreateDirectory(_watchPath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void AppendCommit_OnEmptyChain_SeedsChain_AndUpdatesLegacySingular()
    {
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("alpha", "3-progress", legacyCommit: null);

        var first = MakeCommit("aaaaaaa", "feat: first", filesChanged: 2, atIso: "2026-05-09T10:00:00Z");
        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, first));

        var info = scanner.FindJob("alpha", _watchPath);
        Assert.NotNull(info);
        Assert.Single(info!.Commits);
        Assert.Equal("aaaaaaa", info.Commits[0].ShortSha);
        Assert.NotNull(info.Commit);
        Assert.Equal("aaaaaaa", info.Commit!.ShortSha);
    }

    [Fact]
    public void AppendCommit_PersistenceBoundaryRoundTripsGitDerivedFileMetadata()
    {
        var sha = SeedGitCommit("delivered.txt", "delivered");
        var (scanner, mutations) = Build(withGit: true);
        var jobDir = SeedJobFolder("git-roundtrip", "3-progress", legacyCommit: null);

        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, new TaskCommitInfo
        {
            Sha = sha,
            ShortSha = sha[..7],
            Message = "wip(runner): salvage before teardown - outcome Done",
            FilesChanged = 0,
            Files = [],
            At = DateTime.UtcNow,
        }));

        var persisted = scanner.FindJob("git-roundtrip", _watchPath);
        Assert.NotNull(persisted);
        var commit = Assert.Single(persisted!.Commits);
        Assert.Equal(1, commit.FilesChanged);
        Assert.Equal(["delivered.txt"], commit.Files);

        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(jobDir, "task.json")));
        var rawCommit = Property(json.RootElement, "commits").EnumerateArray().Single();
        Assert.Equal(1, Property(rawCommit, "filesChanged").GetInt32());
        Assert.Equal("delivered.txt", Property(rawCommit, "files").EnumerateArray().Single().GetString());
    }

    [Fact]
    public void BackfillMissingCommitMetadata_RepairsLiveCardOnceFromGit()
    {
        var sha = SeedGitCommit("backfilled.txt", "backfilled");
        var (_, mutations) = Build(withGit: true);
        var jobDir = SeedJobFolder("metadata-backfill", "5-human-review", legacyCommit: null);
        var archivedJobDir = SeedJobFolder("archived-metadata", "7-archive", legacyCommit: null);
        File.WriteAllText(Path.Combine(jobDir, "task.json"), $$"""
            {
              "id": "metadata-backfill",
              "title": "Fixture",
              "state": "5-human-review",
              "agent": "claude",
              "createdAt": "2026-05-09T08:00:00Z",
              "commits": [
                {
                  "sha": "{{sha}}",
                  "shortSha": "{{sha[..7]}}",
                  "message": "wip(runner): salvage before teardown - outcome Done",
                  "at": "2026-08-03T08:00:00Z"
                }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(archivedJobDir, "task.json"), $$"""
            {
              "id": "archived-metadata",
              "title": "Archived fixture",
              "state": "7-archive",
              "agent": "claude",
              "createdAt": "2026-05-09T08:00:00Z",
              "commits": [
                {
                  "sha": "{{sha}}",
                  "shortSha": "{{sha[..7]}}",
                  "message": "wip(runner): salvage before teardown - outcome Done",
                  "at": "2026-08-03T08:00:00Z"
                }
              ]
            }
            """);

        var first = mutations.BackfillMissingCommitMetadata();
        var second = mutations.BackfillMissingCommitMetadata();

        Assert.Equal(1, first.RepairedTasks);
        Assert.Equal(1, first.RepairedCommits);
        Assert.Equal(0, first.UnresolvedTasks);
        Assert.Equal(0, second.RepairedTasks);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(jobDir, "task.json")));
        var rawCommit = Property(json.RootElement, "commits").EnumerateArray().Single();
        Assert.Equal(1, Property(rawCommit, "filesChanged").GetInt32());
        Assert.Equal("backfilled.txt", Property(rawCommit, "files").EnumerateArray().Single().GetString());
        using var archivedJson = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(archivedJobDir, "task.json")));
        var archivedCommit = Property(archivedJson.RootElement, "commits").EnumerateArray().Single();
        Assert.DoesNotContain(
            archivedCommit.EnumerateObject(),
            property => string.Equals(
                property.Name,
                "filesChanged",
                StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BackfillLegacyCommitRepositories_PersistsMessagePrefixOnce()
    {
        var (_, mutations) = Build();
        var legacy = MakeCommit(
            "abc1234",
            "[runner] feat: publish remote runner",
            filesChanged: 2,
            atIso: "2026-08-04T10:00:00Z");
        var jobDir = SeedJobFolder("repository-backfill", "5-human-review", legacy);

        Assert.Equal(1, mutations.BackfillLegacyCommitRepositories());
        Assert.Equal(0, mutations.BackfillLegacyCommitRepositories());

        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(jobDir, "task.json")));
        var rawCommit = Property(json.RootElement, "commits").EnumerateArray().Single();
        Assert.Equal("runner", Property(rawCommit, "repository").GetString());
        Assert.Equal(legacy.Message, Property(rawCommit, "message").GetString());
    }

    [Fact]
    public void AppendCommit_TwiceWithDifferentShas_GrowsChain_LegacyTracksNewest()
    {
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("beta", "3-progress", legacyCommit: null);

        var first  = MakeCommit("aaaaaaa", "feat: first",  filesChanged: 1, atIso: "2026-05-09T10:00:00Z");
        var second = MakeCommit("bbbbbbb", "fix: follow-up", filesChanged: 3, atIso: "2026-05-09T10:30:00Z");

        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, first));
        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, second));

        var info = scanner.FindJob("beta", _watchPath);
        Assert.NotNull(info);
        Assert.Equal(2, info!.Commits.Count);
        Assert.Equal("aaaaaaa", info.Commits[0].ShortSha);
        Assert.Equal("bbbbbbb", info.Commits[1].ShortSha);
        Assert.NotNull(info.Commit);
        Assert.Equal("bbbbbbb", info.Commit!.ShortSha);
    }

    [Fact]
    public void RecordMechanicalRebase_PreservesOldShaAndAppendsAttributedReplacement()
    {
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("rebased", "3-progress", legacyCommit: null);
        var original = MakeCommit(
            "aaaaaaa",
            "feat: delivered work",
            filesChanged: 2,
            atIso: "2026-05-09T10:00:00Z") with
        {
            RunAttemptId = "round-1",
            SupersededByAttempt = "historical-attempt",
        };
        var replacementSha = Pad("bbbbbbb");
        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, original));

        Assert.True(mutations.RecordMechanicalRebaseOnFolder(
            jobDir,
            [new RebasedCommitReplacement(original.Sha, replacementSha)]));

        var info = scanner.FindJob("rebased", _watchPath);
        Assert.NotNull(info);
        Assert.Equal(2, info!.Commits.Count);
        Assert.Equal(replacementSha, info.Commits[0].SupersededBySha);
        Assert.Equal("historical-attempt", info.Commits[0].SupersededByAttempt);
        Assert.Equal(replacementSha, info.Commits[1].Sha);
        Assert.Equal(original.Message, info.Commits[1].Message);
        Assert.Equal(original.FilesChanged, info.Commits[1].FilesChanged);
        Assert.Equal("round-1", info.Commits[1].RunAttemptId);
        Assert.Null(info.Commits[1].SupersededBySha);
        Assert.Null(info.Commits[1].SupersededByAttempt);
        Assert.Equal(replacementSha, info.Commit!.Sha);
    }

    [Fact]
    public void RecordMechanicalRebase_ManyDeliveryCommitsToOnePublishedCommit_AcceptanceReadsOneActiveSha()
    {
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("net-change", "3-progress", legacyCommit: null);
        var first = MakeCommit("aaaaaaa", "feat: delivery", 1, "2026-05-09T10:00:00Z");
        var result = MakeCommit("bbbbbbb", "Merge develop into delivery", 1, "2026-05-09T10:10:00Z");
        var published = Pad("ccccccc");
        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, first));
        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, result));

        Assert.True(mutations.RecordMechanicalRebaseOnFolder(jobDir,
        [
            new RebasedCommitReplacement(first.Sha, published),
            new RebasedCommitReplacement(result.Sha, published),
        ]));

        var card = scanner.FindJob("net-change", _watchPath);
        Assert.NotNull(card);
        Assert.Equal(3, card!.Commits.Count);
        Assert.Equal(published, card.Commits[0].SupersededBySha);
        Assert.Equal(published, card.Commits[1].SupersededBySha);
        Assert.Equal(published, card.Commits[2].Sha);
        Assert.Equal([published], TaskIntegrationStatusService.AttributedCommits(card));
    }

    /// <summary>
    /// AGT-4695 (AGT-4640): attempt 1 delivered A and B, attempt 2 only merged
    /// develop and reported that sync merge's head as its base. With an empty
    /// persisted chain the completion used to find no attributable commit and
    /// the later mechanical rebase failed with rebase-attribution-failed. The
    /// widened continuation range now attributes A and B (and the sync merge
    /// as the result commit), and the mechanical rebase persists.
    /// </summary>
    [Fact]
    [Trait("Category", "MachineBound")]
    public void UnchangedRedelivery_WithEmptyChain_AttributesEarlierCommits_AndMechanicalRebasePersists()
    {
        var (scanner, mutations) = Build(withGit: true);
        const string key = "AGT-4640";
        const string branch = "runner/runner_test/AGT-4640";
        var origin = Path.Combine(_workspace, "origin.git");
        SeedGitCommit("base.txt", "base");
        RunGit("init", "-q", "--bare", origin);
        RunGit("remote", "add", "origin", origin);
        RunGit("push", "-q", "origin", "main");
        RunGit("checkout", "-q", "-b", "develop");
        RunGit("push", "-q", "origin", "develop");
        RunGit("checkout", "-q", "-b", branch);
        var a = CommitFile("a.txt", "AGT-4640: first part");
        var b = CommitFile("b.txt", "AGT-4640: second part");
        RunGit("checkout", "-q", "develop");
        var foreign = CommitFile("d.txt", "AGT-9999: other card on develop");
        RunGit("push", "-q", "origin", "develop");
        RunGit("checkout", "-q", branch);
        RunGit("merge", "-q", "--no-ff", "--no-edit", "develop");
        var result = RunGit("rev-parse", "HEAD").Trim();
        RunGit("push", "-q", "origin", branch);
        var jobDir = SeedJobFolder(key, "4-auto-review", legacyCommit: null);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, BuildConfig());

        var pickup = git.InspectRemoteDeliveryCommitRange(_watchPath, branch, result, "develop",
            expectedBaseSha: result, CancellationToken.None, taskKey: key);
        Assert.True(pickup.Success, pickup.Warning);
        Assert.Empty(pickup.Commits);
        var chain = scanner.FindJob(key, _watchPath)!.Commits;
        Assert.Empty(chain);
        Assert.True(RemoteCommitAttributionGuard.NeedsContinuationRange(pickup.Commits, chain));

        var widened = git.InspectRemoteDeliveryCommitRange(_watchPath, branch, result, "develop",
            expectedBaseSha: null, CancellationToken.None, taskKey: key);
        Assert.True(widened.Success, widened.Warning);
        var attribution = RemoteCommitAttributionGuard.Attribute(key, branch, widened.Commits,
            previousCommits: chain,
            mergeParentOnIntegration: parent => git.IsAncestor(_watchPath, parent, "refs/remotes/origin/develop"),
            continuationRange: true);
        Assert.True(attribution.Accepted, attribution.Warning);
        Assert.Equal([a, b, result], attribution.Commits.Select(commit => commit.Sha));
        Assert.DoesNotContain(attribution.Commits, commit => commit.Sha == foreign);
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(
            jobDir, "run-2", "runner-1", result, attribution.Commits));

        var published = Pad("eeeeeee");
        Assert.True(mutations.RecordMechanicalRebaseOnFolder(jobDir,
        [
            new RebasedCommitReplacement(a, published),
            new RebasedCommitReplacement(b, published),
            new RebasedCommitReplacement(result, published),
        ]));
        var card = scanner.FindJob(key, _watchPath);
        Assert.NotNull(card);
        Assert.Equal([published], TaskIntegrationStatusService.AttributedCommits(card!));
    }

    [Fact]
    public void ContinuationRange_WithEmptyChainAndOnlySyncMerges_HasNoBasis()
    {
        var merge = new GitCommitInfo(new string('2', 40), "2222222", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), "runner",
            "Merge commit 'develop' into runner/test/AGT-4640", 1, 0, 0, IsMerge: true)
        {
            ParentShas = [new string('1', 40), new string('3', 40)],
        };

        Assert.True(RemoteCommitAttributionGuard.NeedsContinuationRange([merge], []));
        Assert.False(RemoteCommitAttributionGuard.NeedsContinuationRange([merge],
            [new TaskCommitInfo { Sha = new string('1', 40) }]));
        var attribution = RemoteCommitAttributionGuard.Attribute("AGT-4640", "runner/test/AGT-4640",
            [merge], previousCommits: [], mergeParentOnIntegration: _ => true, continuationRange: true);
        Assert.True(attribution.Accepted, attribution.Warning);
        Assert.Empty(attribution.Commits);
    }

    /// <summary>
    /// AGT-4695: an empty chain at integration time keeps the green gate. The
    /// replaced originals of the current reviewed delivery seed the chain and
    /// the rebased commit becomes its active replacement.
    /// </summary>
    [Fact]
    public void RecordMechanicalRebase_EmptyChain_SeedsFromCurrentReviewedDelivery()
    {
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("empty-chain", "4-auto-review", legacyCommit: null);
        var first = Pad("aaaaaaa");
        var result = Pad("ccccccc");
        var published = Pad("ddddddd");
        ReviewSubjectStore.Write(jobDir, new ReviewSubjectRecord
        {
            TaskKey = "empty-chain",
            RunAttemptId = "run-2",
            AttemptChainId = "chain-1",
            Executor = "runner-1",
            ResultSha = result,
            Repository = "https://example.invalid/repo.git",
            ImmutableResultRef = "agent-studio/results/run_" + new string('1', 32) + "/fence-2/" + result,
        });
        RebasedCommitReplacement[] replacements =
        [
            new(first, published),
            new(result, published),
        ];

        Assert.False(mutations.RecordMechanicalRebaseOnFolder(jobDir, replacements));
        Assert.False(mutations.RecordMechanicalRebaseOnFolder(jobDir, [new(first, published)],
            seedEmptyChainFor: ReviewSubjectStore.Read(jobDir)));
        Assert.True(mutations.RecordMechanicalRebaseOnFolder(jobDir, replacements,
            seedEmptyChainFor: ReviewSubjectStore.Read(jobDir)));

        var card = scanner.FindJob("empty-chain", _watchPath);
        Assert.NotNull(card);
        Assert.Equal([first, result, published], card!.Commits.Select(commit => commit.Sha));
        Assert.All(card.Commits, commit =>
        {
            Assert.Equal("run-2", commit.RunAttemptId);
            Assert.Equal(result, commit.ResultSha);
            Assert.True(commit.RecoveredAttribution);
        });
        Assert.Equal([published], TaskIntegrationStatusService.AttributedCommits(card));
        Assert.True(RemoteCommitAttributionGuard.CoversDelivery(card.Commits, "run-2", result));
    }

    /// <summary>
    /// AGT-4802: a refused attribution names its refusal and the record that
    /// refused it. Only a store error is transient; a chain without the
    /// replaced commits will refuse the same way on every retry.
    /// </summary>
    [Fact]
    public void TryRecordMechanicalRebase_NamesTheRefusalTheStoreAndTheException()
    {
        var writer = new ThrowingCommitWriter();
        var (_, mutations) = Build(writer: writer);
        var jobDir = SeedJobFolder("refused", "4-auto-review", legacyCommit: null);
        var original = MakeCommit("aaaaaaa", "feat: original", filesChanged: 1, atIso: "2026-05-09T10:00:00Z");
        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, original));
        var published = Pad("ddddddd");

        var unrelated = mutations.TryRecordMechanicalRebaseOnFolder(jobDir, [new(Pad("bbbbbbb"), published)]);
        Assert.False(unrelated.Persisted);
        Assert.Equal(MechanicalRebaseAttributionRefusals.NoChainCommitReplaced, unrelated.Refusal);
        Assert.Equal(MechanicalRebaseAttributionStores.TaskCommits, unrelated.Store);
        Assert.False(unrelated.Transient);

        writer.Fail = true;
        var refused = mutations.TryRecordMechanicalRebaseOnFolder(jobDir, [new(original.Sha, published)]);
        Assert.False(refused.Persisted);
        Assert.Equal(MechanicalRebaseAttributionRefusals.CommitStateWriteFailed, refused.Refusal);
        Assert.IsType<IOException>(refused.Error);
        Assert.True(refused.Transient);
        Assert.Equal(
            $"{MechanicalRebaseAttributionRefusals.CommitStateWriteFailed} in {MechanicalRebaseAttributionStores.TaskCommits}: "
            + "IOException: task.json is locked by another writer.",
            refused.Describe());

        writer.Fail = false;
        Assert.True(mutations.TryRecordMechanicalRebaseOnFolder(jobDir, [new(original.Sha, published)]).Persisted);
        Assert.False(mutations.TryRecordMechanicalRebaseOnFolder(
            Path.Combine(_workspace, "nope"), [new(original.Sha, published)]).Persisted);
    }

    private sealed class ThrowingCommitWriter : IAtomicJsonFileWriter
    {
        private readonly AtomicJsonFileWriter _inner = new();
        public bool Fail { get; set; }
        public void Write(string path, string content) => ReplaceExisting(path, content);
        public void ReplaceExisting(string path, string content)
        {
            if (Fail) throw new IOException("task.json is locked\nby another writer.");
            _inner.ReplaceExisting(path, content);
        }
    }

    [Fact]
    public void AppendCommit_WithExistingSha_ReplacesInPlace_DoesNotDuplicate()
    {
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("gamma", "3-progress", legacyCommit: null);

        var first  = MakeCommit("aaaaaaa", "feat: first",  filesChanged: 1, atIso: "2026-05-09T10:00:00Z");
        var second = MakeCommit("bbbbbbb", "fix: follow",  filesChanged: 1, atIso: "2026-05-09T10:10:00Z");
        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, first));
        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, second));

        // Re-stamp the second commit with refreshed metadata. Some flows
        // re-derive the file list from `git show --name-status` after the
        // initial stamp; the chain must show the latest numbers without
        // adding a duplicate row.
        var refreshed = MakeCommit("bbbbbbb", "fix: follow (refreshed)", filesChanged: 5, atIso: "2026-05-09T10:11:00Z");
        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, refreshed));

        var info = scanner.FindJob("gamma", _watchPath);
        Assert.NotNull(info);
        Assert.Equal(2, info!.Commits.Count);
        Assert.Equal(5, info.Commits[1].FilesChanged);
        Assert.Equal("fix: follow (refreshed)", info.Commits[1].Message);
    }

    [Fact]
    public void AppendCommit_OverLegacySingularOnly_MigratesToChain_PreservingLegacyAsHead()
    {
        // A job with the pre-migration shape (only the singular `commit`
        // object on disk, no `commits` array). The first append after the
        // migration must preserve the legacy entry as the chain head and
        // grow from there. Anything else would drop history the moment a
        // continuation lands.
        var legacy = MakeCommit("9999999", "chore: pre-migration", filesChanged: 4, atIso: "2026-05-09T09:00:00Z");
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("delta", "3-progress", legacyCommit: legacy);

        var followup = MakeCommit("ddddddd", "feat: post-migration", filesChanged: 2, atIso: "2026-05-09T10:00:00Z");
        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, followup));

        var info = scanner.FindJob("delta", _watchPath);
        Assert.NotNull(info);
        Assert.Equal(2, info!.Commits.Count);
        Assert.Equal("9999999", info.Commits[0].ShortSha);
        Assert.Equal("ddddddd", info.Commits[1].ShortSha);
        Assert.NotNull(info.Commit);
        Assert.Equal("ddddddd", info.Commit!.ShortSha);
    }

    [Fact]
    public void AppendJobCommit_FailsCleanly_OnMissingFolder()
    {
        var (_, mutations) = Build();
        var nonexistent = Path.Combine(_workspace, "nope");
        var commit = MakeCommit("aaaaaaa", "feat: x", filesChanged: 1, atIso: "2026-05-09T10:00:00Z");
        Assert.False(mutations.AppendJobCommitOnFolder(nonexistent, commit));
    }

    [Fact]
    public void SetCommitAttribution_EmptyOverNonEmptyPersisted_RefusesWipe()
    {
        // A run that crashes seconds into a resume can drive the attribution
        // post-step with an empty result; the replace-all write must NOT erase
        // the task's already-landed commit metadata.
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("epsilon", "3-progress", legacyCommit: null);

        var landed = MakeCommit("aaaaaaa", "feat: landed", filesChanged: 2, atIso: "2026-05-09T10:00:00Z");
        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, landed));

        Assert.False(mutations.SetCommitAttributionOnFolder(jobDir, new List<TaskCommitInfo>()));

        var info = scanner.FindJob("epsilon", _watchPath);
        Assert.NotNull(info);
        Assert.Single(info!.Commits);
        Assert.Equal("aaaaaaa", info.Commits[0].ShortSha);
        Assert.NotNull(info.Commit);
        Assert.Equal("aaaaaaa", info.Commit!.ShortSha);
    }

    [Fact]
    public void SetCommitAttribution_NonEmpty_ReplacesChain()
    {
        // The guard only blocks the empty-over-non-empty wipe; a real
        // attribution result still rewrites the chain.
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("zeta", "3-progress", legacyCommit: null);

        var seed = MakeCommit("aaaaaaa", "feat: seed", filesChanged: 1, atIso: "2026-05-09T10:00:00Z");
        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, seed));

        var attributed = new List<TaskCommitInfo>
        {
            MakeCommit("aaaaaaa", "feat: seed",  filesChanged: 1, atIso: "2026-05-09T10:00:00Z"),
            MakeCommit("bbbbbbb", "fix: second", filesChanged: 2, atIso: "2026-05-09T10:30:00Z"),
        };
        Assert.True(mutations.SetCommitAttributionOnFolder(jobDir, attributed));

        var info = scanner.FindJob("zeta", _watchPath);
        Assert.NotNull(info);
        Assert.Equal(2, info!.Commits.Count);
        Assert.Equal("bbbbbbb", info.Commit!.ShortSha);
    }

    [Fact]
    public void SetCommitAttribution_EmptyOverEmptyPersisted_FailsOpen()
    {
        // Nothing to protect: an empty write over an empty chain is a no-op
        // that must not be mistaken for a refused wipe.
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("eta", "3-progress", legacyCommit: null);

        Assert.True(mutations.SetCommitAttributionOnFolder(jobDir, new List<TaskCommitInfo>()));

        var info = scanner.FindJob("eta", _watchPath);
        Assert.NotNull(info);
        Assert.Empty(info!.Commits);
    }

    [Fact]
    public void SetRemoteCommitAttribution_TwoGenerations_PersistsTheirUnionWithProducerIdentity()
    {
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("theta", "3-progress", legacyCommit: null);
        var first = MakeCommit(
            "aaaaaaaa", "feat(AGT-2462): first generation", 1,
            "2026-07-30T10:00:00Z") with
        {
            Repository = "https://github.com/example/agent-studio.git",
            Branch = "agent-studio/results/run_first/result-a",
        };
        var second = MakeCommit(
            "bbbbbbbb", "fix(AGT-2462): second generation", 2,
            "2026-07-30T11:00:00Z") with
        {
            Repository = "https://github.com/example/runner.git",
            Branch = "agent-studio/results/run_second/result-b",
        };

        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(
            jobDir, "run-first", "runner-a", first.Sha, [first]));
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(
            jobDir, "run-second", "runner-b", second.Sha, [second]));

        // The ordinary transition attribution pass may subsequently refresh
        // commit metadata. It must not strip the remote generation proof.
        Assert.True(mutations.SetCommitAttributionOnFolder(
            jobDir,
            [first with { Branch = null }, second with { Branch = null }]));

        var info = scanner.FindJob("theta", _watchPath);
        Assert.NotNull(info);
        Assert.Equal([first.Sha, second.Sha], info!.Commits.Select(commit => commit.Sha));
        Assert.Equal("run-first", info.Commits[0].RunAttemptId);
        Assert.Equal("runner-a", info.Commits[0].RunnerId);
        Assert.Equal(first.Sha, info.Commits[0].ResultSha);
        Assert.Equal(first.Repository, info.Commits[0].Repository);
        Assert.Equal(first.Branch, info.Commits[0].Branch);
        Assert.Equal("run-second", info.Commits[1].RunAttemptId);
        Assert.Equal("runner-b", info.Commits[1].RunnerId);
        Assert.Equal(second.Sha, info.Commits[1].ResultSha);
        Assert.Equal(second.Repository, info.Commits[1].Repository);
        Assert.Equal(second.Branch, info.Commits[1].Branch);
        Assert.Equal(second.Sha, info.Commit!.Sha);
    }

    [Fact]
    public void RemoteGenerations_KeepInheritedCurrentWorkAndReplayIdempotently()
    {
        var (scanner, mutations) = Build();
        var folder = SeedJobFolder("numbered", TaskStates.HumanReview, legacyCommit: null);
        var old = MakeCommit("aaaaaaa", "old", 1, "2026-09-13T10:00:00Z");
        var inherited = MakeCommit("bbbbbbb", "inherited", 1, "2026-09-14T10:00:00Z");
        var current = MakeCommit("ccccccc", "current", 1, "2026-09-18T10:00:00Z") with
        { Branch = "agent-studio/results/current" };
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(folder, "run-1", "runner", inherited.Sha, [old, inherited]));
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(folder, "run-2", "runner", current.Sha, [inherited, current]));
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(folder, "run-2", "runner", current.Sha, [inherited, current]));
        var commits = scanner.FindJob("numbered", _watchPath)!.Commits;
        Assert.Equal([1, 2, 2], commits.Select(commit => commit.DeliveryGeneration));
        Assert.Equal("run-1", commits[1].RunAttemptId);
        Assert.Equal("run-2", commits[1].DeliveryAttemptId);
        Assert.Equal(current.Branch, commits[2].DeliveryRef);
    }

    [Fact]
    public void RemoteGeneration_RequeuedInheritedCommit_RemainsACurrentExpectation()
    {
        var (scanner, mutations) = Build();
        var folder = SeedJobFolder("requeued-inherited", TaskStates.HumanReview, legacyCommit: null);
        var inherited = MakeCommit("aaaaaaa", "inherited", 1, "2026-09-13T10:00:00Z");
        var current = MakeCommit("bbbbbbb", "current", 1, "2026-09-18T10:00:00Z");
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(folder, "run-1", "runner", inherited.Sha, [inherited]));
        Assert.True(mutations.SupersedeCurrentDeliveryOnFolder(folder, TaskCommitSupersession.PendingAttempt).Succeeded);
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(folder, "run-2", "runner", current.Sha, [inherited, current]));

        var commits = scanner.FindJob("requeued-inherited", _watchPath)!.Commits;
        var decisions = DeliveryGenerationPolicy.Evaluate(commits, sha => sha == current.Sha, _ => false, _ => false);

        Assert.Equal(CommitIntegrationRules.Missing, decisions[0].IntegrationRule);
        Assert.False(TaskCommitSupersession.IsSuperseded(commits[0]));
        Assert.Equal([inherited.Sha, current.Sha], commits.Select(commit => commit.Sha));
        Assert.Equal("run-1", commits[0].RunAttemptId);
        Assert.Equal(2, commits[0].DeliveryGeneration);
    }

    [Fact]
    public void Reconciliation_PersistsEveryRuleByRepositoryWithoutDroppingHistory()
    {
        var (scanner, mutations) = Build();
        var folder = SeedJobFolder("reconciled", TaskStates.HumanReview, legacyCommit: null);
        var first = MakeCommit("aaaaaaa", "studio", 1, "2026-09-13T10:00:00Z") with { Repository = "studio" };
        var second = MakeCommit("bbbbbbb", "runner", 1, "2026-09-18T10:00:00Z") with { Repository = "runner" };
        Assert.True(mutations.SetCommitAttributionOnFolder(folder, [first, second]));
        var task = scanner.FindJob("reconciled", _watchPath)!;
        var status = new TaskIntegrationStatus
        {
            Repositories =
            [
                new() { Repository = "studio", Commits = [new() { Sha = first.Sha, Repository = first.Repository, IntegrationRule = CommitIntegrationRules.Ancestor }] },
                new() { Repository = "runner", Commits = [new() { Sha = second.Sha, Repository = second.Repository, IntegrationRule = CommitIntegrationRules.Missing }] },
            ],
        };
        var sweep = new IntegrationGenerationReconcileSweep(mutations);
        Assert.True(sweep.Reconcile(task, status));
        var commits = scanner.FindJob("reconciled", _watchPath)!.Commits;
        Assert.Equal([first.Sha, second.Sha], commits.Select(commit => commit.Sha));
        Assert.Equal([CommitIntegrationRules.Ancestor, CommitIntegrationRules.Missing], commits.Select(commit => commit.IntegrationRule));
        var persisted = File.ReadAllText(Path.Combine(folder, "task.json"));
        using var document = JsonDocument.Parse(persisted);
        Assert.Equal("missing", document.RootElement.GetProperty("commits")[1].GetProperty("integrationRule").GetString());
        Assert.True(sweep.Reconcile(task, status));
        Assert.Equal(persisted, File.ReadAllText(Path.Combine(folder, "task.json")));
        Assert.Equal(task.EnteredLaneAt, scanner.FindJob("reconciled", _watchPath)!.EnteredLaneAt);
    }

    [Fact]
    public void RequeueSupersession_PreservesHistory_AndResolvesToNextRunAttempt()
    {
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("supersession", "5-human-review", legacyCommit: null);
        var fence = MakeCommit(
            "aaaaaaaa",
            "wip(runner): salvage before teardown - outcome Done",
            2,
            "2026-08-09T10:00:00Z") with { RunAttemptId = "round-1" };
        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, fence));

        var marked = mutations.SupersedeCurrentDeliveryOnFolder(
            jobDir,
            TaskCommitSupersession.PendingAttempt);

        Assert.True(marked.Succeeded);
        Assert.Equal(1, marked.MarkedCommits);
        var pending = scanner.FindJob("supersession", _watchPath);
        Assert.NotNull(pending);
        Assert.Equal(TaskCommitSupersession.PendingAttempt, pending!.Commits[0].SupersededByAttempt);

        var replacement = MakeCommit(
            "bbbbbbbb",
            "feat(AGT-2533): complete replacement delivery",
            2,
            "2026-08-09T11:00:00Z");
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(
            jobDir,
            "round-2",
            "runner-b",
            replacement.Sha,
            [replacement]));

        var persisted = scanner.FindJob("supersession", _watchPath);
        Assert.NotNull(persisted);
        Assert.Equal([fence.Sha, replacement.Sha], persisted!.Commits.Select(commit => commit.Sha));
        Assert.Equal("round-2", persisted.Commits[0].SupersededByAttempt);
        Assert.Null(persisted.Commits[1].SupersededByAttempt);
        Assert.Equal("round-2", persisted.Commits[1].RunAttemptId);
    }

    [Fact]
    public void AppendCommit_RefreshDoesNotEraseSupersessionMarker()
    {
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("supersession-refresh", "5-human-review", legacyCommit: null);
        var original = MakeCommit(
            "aaaaaaaa",
            "wip(runner): salvage before teardown - outcome Done",
            1,
            "2026-08-09T10:00:00Z") with { SupersededByAttempt = "round-2" };
        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, original));

        Assert.True(mutations.AppendJobCommitOnFolder(
            jobDir,
            original with { Message = "refreshed metadata", SupersededByAttempt = null }));

        var persisted = scanner.FindJob("supersession-refresh", _watchPath);
        Assert.NotNull(persisted);
        Assert.Equal("round-2", Assert.Single(persisted!.Commits).SupersededByAttempt);
    }

    [Fact]
    public void SetRemoteCommitAttribution_LocalThenRemote_PreservesBothGenerations()
    {
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("theta-mixed", "3-progress", legacyCommit: null);
        var local = MakeCommit(
            "aaaaaaaa", "feat(AGT-2462): local generation", 1,
            "2026-07-30T10:00:00Z") with { Branch = "task/AGT-2462" };
        var remote = MakeCommit(
            "bbbbbbbb", "fix(AGT-2462): remote continuation", 2,
            "2026-07-30T11:00:00Z") with { Branch = "runner/runner-b/AGT-2462" };

        Assert.True(mutations.AppendJobCommitOnFolder(jobDir, local));

        var guardedRemote = RemoteCommitAttributionGuard.Attribute(
            "AGT-2462",
            remote.Branch!,
            [new GitCommitInfo(
                remote.Sha,
                remote.ShortSha,
                remote.At,
                "Runner B",
                remote.Message,
                remote.FilesChanged,
                1,
                0)]);
        Assert.True(guardedRemote.Accepted);
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(
            jobDir,
            "run-remote",
            "runner-b",
            remote.Sha,
            guardedRemote.Commits));

        var info = scanner.FindJob("theta-mixed", _watchPath);
        Assert.NotNull(info);
        Assert.Equal([local.Sha, remote.Sha], info!.Commits.Select(commit => commit.Sha));
        Assert.Null(info.Commits[0].RunAttemptId);
        Assert.Equal(local.Branch, info.Commits[0].Branch);
        Assert.Equal("run-remote", info.Commits[1].RunAttemptId);
        Assert.Equal("runner-b", info.Commits[1].RunnerId);
        Assert.Equal(remote.Sha, info.Commits[1].ResultSha);
    }

    [Fact]
    public void SetRemoteCommitAttribution_ReplayedGeneration_ReplacesOnlyThatGeneration()
    {
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("theta-replay", "3-progress", legacyCommit: null);
        var first = MakeCommit(
            "aaaaaaaa", "feat(AGT-2462): first generation", 1,
            "2026-07-30T10:00:00Z");
        var staleSecond = MakeCommit(
            "bbbbbbbb", "fix(AGT-2462): stale second result", 1,
            "2026-07-30T11:00:00Z");
        var replayedSecond = MakeCommit(
            "cccccccc", "fix(AGT-2462): corrected second result", 1,
            "2026-07-30T11:30:00Z");

        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(
            jobDir, "run-first", "runner-a", first.Sha, [first]));
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(
            jobDir, "run-second", "runner-b", staleSecond.Sha, [staleSecond]));
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(
            jobDir, "run-second", "runner-b", replayedSecond.Sha, [replayedSecond]));

        var info = scanner.FindJob("theta-replay", _watchPath);
        Assert.NotNull(info);
        Assert.Equal(
            [first.Sha, replayedSecond.Sha],
            info!.Commits.Select(commit => commit.Sha));
        Assert.Equal("run-first", info.Commits[0].RunAttemptId);
        Assert.Equal("run-second", info.Commits[1].RunAttemptId);
        Assert.Equal(replayedSecond.Sha, info.Commits[1].ResultSha);
    }

    [Fact]
    public void SetRemoteCommitAttribution_InheritedCommit_KeepsItsOriginalGeneration()
    {
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("iota", "3-progress", legacyCommit: null);
        var inherited = MakeCommit(
            "aaaaaaaa", "feat(AGT-2462): inherited work", 1,
            "2026-07-30T10:00:00Z") with { Branch = "runner/runner-a/AGT-2462" };
        var continuation = MakeCommit(
            "bbbbbbbb", "fix(AGT-2462): continuation", 1,
            "2026-07-30T11:00:00Z") with { Branch = "runner/runner-b/AGT-2462" };

        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(
            jobDir, "run-first", "runner-a", inherited.Sha, [inherited]));
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(
            jobDir, "run-second", "runner-b", continuation.Sha, [inherited, continuation]));

        var info = scanner.FindJob("iota", _watchPath);
        Assert.NotNull(info);
        Assert.Equal(2, info!.Commits.Count);
        Assert.Equal("run-first", info.Commits[0].RunAttemptId);
        Assert.Equal("runner-a", info.Commits[0].RunnerId);
        Assert.Equal("run-second", info.Commits[1].RunAttemptId);
        Assert.Equal("runner-b", info.Commits[1].RunnerId);
    }

    [Fact]
    public void SetRemoteCommitAttribution_EmptyRejectedGeneration_DoesNotErasePriorGenerations()
    {
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("kappa", "3-progress", legacyCommit: null);
        var first = MakeCommit(
            "aaaaaaaa", "feat(AGT-2462): safe generation", 1,
            "2026-07-30T10:00:00Z") with { Branch = "runner/runner-a/AGT-2462" };

        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(
            jobDir, "run-first", "runner-a", first.Sha, [first]));

        var rejected = RemoteCommitAttributionGuard.Attribute(
            "AGT-2462",
            "runner/runner-b/AGT-2462",
            [new GitCommitInfo(
                new string('f', 40),
                "ffffffff",
                DateTime.Parse("2026-07-30T11:00:00Z"),
                "Runner B",
                "fix(AGT-9999): foreign task work",
                1,
                1,
                0)]);
        Assert.False(rejected.Accepted);
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(
            jobDir, "run-foreign", "runner-b", new string('f', 40), rejected.Commits));

        var info = scanner.FindJob("kappa", _watchPath);
        Assert.NotNull(info);
        Assert.Single(info!.Commits);
        Assert.Equal(first.Sha, info.Commits[0].Sha);
        Assert.Equal("run-first", info.Commits[0].RunAttemptId);
    }

    [Fact]
    public void SetRemoteCommitAttribution_LegacyBackfill_CanReplaceUnscopedForeignEvidence()
    {
        var legacy = MakeCommit(
            "ffffffff", "fix(AGT-9999): legacy foreign work", 1,
            "2026-07-29T10:00:00Z");
        var (scanner, mutations) = Build();
        var jobDir = SeedJobFolder("lambda", "3-progress", legacy);

        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(
            jobDir,
            "legacy-backfill:AGT-2462",
            "runner-a",
            new string('f', 40),
            [],
            replaceUnscopedLegacyAttribution: true));

        var info = scanner.FindJob("lambda", _watchPath);
        Assert.NotNull(info);
        Assert.Empty(info!.Commits);
        Assert.Null(info.Commit);
    }

    [Theory]
    [InlineData("membership")]
    [InlineData("supersession")]
    [InlineData("push")]
    [InlineData("rebase")]
    [InlineData("remote-attribution")]
    public void AppendAgainstConcurrentEvidence_PreservesBothEffects(string mutation)
    {
        var (_, mutations) = Build();
        var first = MakeCommit("first", "first", 1, "2026-05-09T10:00:00Z") with
        {
            RunAttemptId = "original-attempt", Repository = "studio",
        };
        var next = MakeCommit("second", "second", 2, "2026-05-09T11:00:00Z");
        var folder = SeedJobFolder("race", "3-progress", null);
        Assert.True(mutations.AppendJobCommitOnFolder(folder, first));
        bool Evidence() => mutation switch
        {
            "membership" => mutations.RecordCommitIntegrationOnFolder(folder,
                [new() { Sha = first.Sha, Repository = "studio", IntegrationRule = CommitIntegrationRules.Ancestor }]),
            "supersession" => mutations.MarkCommitsSupersededOnFolder(folder,
                new Dictionary<string, string> { [first.Sha] = "replacement-attempt" }).Succeeded,
            "push" => mutations.MarkCommitPushOutcomesOnFolder(folder,
                new Dictionary<string, CommitPushOutcome> { [first.Sha] = CommitPushOutcome.Rejected(3, "rejected") }),
            "rebase" => mutations.RecordMechanicalRebaseOnFolder(folder, [new(first.Sha, Pad("rebased"))]),
            _ => mutations.SetRemoteCommitAttributionOnFolder(folder, "new-attempt", "runner", next.Sha,
                [MakeCommit("third", "third", 1, "2026-05-09T12:00:00Z")]),
        };
        TaskMutationRace.AtFileGate(folder,
            () => mutations.AppendJobCommitOnFolder(folder, next), Evidence);
        var chain = ReadChainAndAssertLegacyMirror(folder);
        Assert.Contains(chain, commit => commit.Sha == next.Sha);
        var original = Assert.Single(chain, commit => commit.Sha == first.Sha);
        Assert.Equal("original-attempt", original.RunAttemptId);
        switch (mutation)
        {
            case "membership": Assert.Equal(CommitIntegrationRules.Ancestor, original.IntegrationRule); break;
            case "supersession": Assert.Equal("replacement-attempt", original.SupersededByAttempt); break;
            case "push": Assert.Equal(3, original.PushAttempts); Assert.Equal("rejected", original.PushError); break;
            case "rebase": Assert.Equal(Pad("rebased"), original.SupersededBySha); break;
            default: Assert.Contains(chain, commit => commit.RunAttemptId == "new-attempt"); break;
        }
    }

    [Fact]
    public void CommitState_EveryAtomicReplacementContainsBothFields()
    {
        var writer = new CommitWriteObserver();
        var (_, mutations) = Build(writer: writer);
        var folder = SeedJobFolder("atomic", "3-progress", null);
        Assert.True(TaskJsonFile.UpdateField(folder, "excludedCommits", new[] { "obsolete" },
            NullLogger<TaskMutationService>.Instance));
        Assert.True(mutations.AppendJobCommitOnFolder(folder,
            MakeCommit("first", "first", 1, "2026-05-09T10:00:00Z")));
        TaskMutationRace.AtFileGate(folder,
            () => mutations.AppendJobCommitOnFolder(folder,
                MakeCommit("second", "second", 1, "2026-05-09T11:00:00Z")),
            () => mutations.AppendJobCommitOnFolder(folder,
                MakeCommit("third", "third", 1, "2026-05-09T12:00:00Z")));
        Assert.Equal(3, writer.Writes);
        Assert.Equal(3, ReadChainAndAssertLegacyMirror(folder).Count);
    }

    [Theory]
    [InlineData("append")]
    [InlineData("set")]
    [InlineData("membership")]
    [InlineData("supersession")]
    [InlineData("push")]
    [InlineData("remote-attribution")]
    public void CommitState_WriteFailure_IsNotPublished(string mutation)
    {
        var writer = new ControllableAtomicJsonFileWriter { ShouldFail = (_, _) => true };
        var (scanner, mutations) = Build(writer: writer);
        var commit = MakeCommit("first", "first", 1, "2026-05-09T10:00:00Z");
        var folder = SeedJobFolder("failure", "3-progress", commit);
        // Read the resident publication counter synchronously.
        var index = new TaskIndexCache(scanner, NullLogger<TaskIndexCache>.Instance, BuildConfig());
        scanner.SetIndexCache(index);
        index.GetSnapshot();
        var before = File.ReadAllText(Path.Combine(folder, "task.json"));
        var generation = scanner.SnapshotGeneration;
        Assert.True(generation > 0);
        var written = mutation switch
        {
            "set" => mutations.SetJobCommitOnFolder(folder, commit),
            "membership" => mutations.RecordCommitIntegrationOnFolder(folder,
                [new() { Sha = commit.Sha, IntegrationRule = CommitIntegrationRules.Ancestor }], commit.At),
            "supersession" => mutations.MarkCommitsSupersededOnFolder(folder,
                new Dictionary<string, string> { [commit.Sha] = "successor" }).Succeeded,
            "push" => mutations.MarkCommitPushOutcomesOnFolder(folder,
                new Dictionary<string, CommitPushOutcome> { [commit.Sha] = CommitPushOutcome.Rejected(3, "rejected") }),
            "remote-attribution" => mutations.SetRemoteCommitAttributionOnFolder(folder,
                "attempt", "runner", commit.Sha, [commit]),
            _ => mutations.AppendJobCommitOnFolder(folder, commit),
        };
        Assert.False(written);
        Assert.Equal(before, File.ReadAllText(Path.Combine(folder, "task.json")));
        Assert.Equal(generation, scanner.SnapshotGeneration);
    }

    [Fact]
    public void RestampingCommit_PreservesCurrentAttributionSupersessionAndPushReceipt()
    {
        var (_, mutations) = Build();
        var folder = SeedJobFolder("restamp", "3-progress", null);
        var first = MakeCommit("first", "first", 1, "2026-05-09T10:00:00Z") with
        {
            RunAttemptId = "attempt", RunnerId = "runner", ResultSha = "result",
            Attribution = "attributed", Confidence = 0.9, IntegrationRule = CommitIntegrationRules.Ancestor,
            SupersededByAttempt = "successor", PushAttempts = 3, PushStatus = "rejected", PushError = "receipt",
        };
        Assert.True(mutations.AppendJobCommitOnFolder(folder, first));
        Assert.True(mutations.AppendJobCommitOnFolder(folder,
            MakeCommit("first", "refreshed", 2, "2026-05-09T10:00:00Z")));
        var actual = Assert.Single(ReadChainAndAssertLegacyMirror(folder));
        Assert.Equal(first with { Message = "refreshed", FilesChanged = 2, Files = actual.Files }, actual);
    }

    [Theory]
    [InlineData(false, "push")]
    [InlineData(true, "push")]
    [InlineData(false, "membership")]
    [InlineData(true, "membership")]
    [InlineData(false, "supersession")]
    [InlineData(true, "supersession")]
    [InlineData(false, "pending")]
    [InlineData(true, "pending")]
    public void RemoteAttributionReplayAgainstEvidence_PreservesReceiptAndDelivery(bool inherited, string evidence)
    {
        var (_, mutations) = Build();
        var folder = SeedJobFolder("replay-evidence", "3-progress", null);
        var commit = MakeCommit("first", "first", 1, "2026-05-09T10:00:00Z");
        if (inherited)
            Assert.True(mutations.SetRemoteCommitAttributionOnFolder(folder, "original", "runner", commit.Sha, [commit]));
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(folder, "attempt", "runner", commit.Sha, [commit]));
        bool UpdateEvidence() => evidence switch
        {
            "membership" => mutations.RecordCommitIntegrationOnFolder(folder,
                [new() { Sha = commit.Sha, IntegrationRule = CommitIntegrationRules.Ancestor }]),
            "supersession" or "pending" => mutations.MarkCommitsSupersededOnFolder(folder,
                new Dictionary<string, string> { [commit.Sha] = evidence == "pending"
                    ? TaskCommitSupersession.PendingAttempt : "successor" }).Succeeded,
            _ => mutations.MarkCommitPushOutcomesOnFolder(folder,
                new Dictionary<string, CommitPushOutcome> { [commit.Sha] = CommitPushOutcome.Rejected(3, "receipt") }),
        };
        TaskMutationRace.AtFileGate(folder,
            () => mutations.SetRemoteCommitAttributionOnFolder(folder, "attempt", "runner", commit.Sha, [commit]),
            UpdateEvidence);
        var actual = Assert.Single(ReadChainAndAssertLegacyMirror(folder));
        Assert.Equal("attempt", actual.DeliveryAttemptId);
        Assert.Equal(inherited ? "original" : "attempt", actual.RunAttemptId);
        switch (evidence)
        {
            case "membership": Assert.Equal(CommitIntegrationRules.Ancestor, actual.IntegrationRule); break;
            case "supersession": Assert.Equal("successor", actual.SupersededByAttempt); break;
            case "pending": Assert.Equal(TaskCommitSupersession.PendingAttempt, actual.SupersededByAttempt); break;
            default: Assert.Equal(3, actual.PushAttempts); Assert.Equal("receipt", actual.PushError); break;
        }
    }

    [Theory]
    [InlineData("membership")]
    [InlineData("push")]
    [InlineData("supersession")]
    [InlineData("resolve-pending")]
    [InlineData("mark-current")]
    [InlineData("repository-backfill")]
    [Trait("Category", "MachineBound")]
    public void CommitEvidenceWrites_RefreshReachableGitFileMetadata(string mutation)
    {
        var sha = SeedGitCommit("metadata.txt", "changed");
        var (_, mutations) = Build(withGit: true);
        var commit = MakeCommit(sha, "[studio] fixture", 99, "2026-05-09T10:00:00Z");
        if (mutation == "resolve-pending")
            commit = commit with { SupersededByAttempt = TaskCommitSupersession.PendingAttempt };
        var folder = SeedJobFolder("metadata-refresh", "3-progress", null);
        // Simulate legacy or external stale file dimensions while preserving
        // the immutable SHA. Every chain writer must re-derive these from Git.
        Assert.True(TaskJsonFile.UpdateFields(folder, new Dictionary<string, object>
        {
            ["commits"] = new[] { commit }, ["commit"] = commit,
        }, NullLogger<TaskMutationService>.Instance));
        var written = mutation switch
        {
            "membership" => mutations.RecordCommitIntegrationOnFolder(folder,
                [new() { Sha = sha, Repository = "studio", IntegrationRule = CommitIntegrationRules.Ancestor }]),
            "push" => mutations.MarkCommitPushOutcomesOnFolder(folder,
                new Dictionary<string, CommitPushOutcome> { [sha] = CommitPushOutcome.Rejected(3, "receipt") }),
            "supersession" => mutations.MarkCommitsSupersededOnFolder(folder,
                new Dictionary<string, string> { [sha] = "successor" }).Succeeded,
            "resolve-pending" => mutations.ResolvePendingSupersessionOnFolder(folder, _ => true).Succeeded,
            "mark-current" => mutations.SupersedeCurrentDeliveryOnFolder(folder, "successor").Succeeded,
            _ => mutations.BackfillLegacyCommitRepositories() == 1,
        };
        Assert.True(written);
        var actual = Assert.Single(ReadChainAndAssertLegacyMirror(folder));
        Assert.Equal(1, actual.FilesChanged);
        Assert.Equal(["metadata.txt"], actual.Files);
    }

    private static List<TaskCommitInfo> ReadChainAndAssertLegacyMirror(string folder)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "task.json")));
        AssertMirror(document.RootElement);
        return Property(document.RootElement, "commits").Deserialize<List<TaskCommitInfo>>(TaskJsonFile.ReadOpts)!;
    }

    private static void AssertMirror(JsonElement root)
    {
        var chain = Property(root, "commits");
        Assert.Equal(chain.GetArrayLength() == 0 ? "null" : JsonSerializer.Serialize(chain[chain.GetArrayLength() - 1]),
            JsonSerializer.Serialize(Property(root, "commit")));
    }

    private sealed class CommitWriteObserver : IAtomicJsonFileWriter
    {
        private readonly AtomicJsonFileWriter _inner = new();
        public int Writes { get; private set; }
        public void Write(string path, string content) => ReplaceExisting(path, content);
        public void ReplaceExisting(string path, string content)
        {
            using var incoming = JsonDocument.Parse(content);
            AssertMirror(incoming.RootElement);
            Assert.False(incoming.RootElement.TryGetProperty("excludedCommits", out _));
            if (Writes > 0)
            {
                using var previous = JsonDocument.Parse(File.ReadAllText(path));
                AssertMirror(previous.RootElement);
            }
            _inner.ReplaceExisting(path, content);
            Writes++;
        }
    }

    private string SeedJobFolder(string id, string lane, TaskCommitInfo? legacyCommit)
    {
        var laneDir = Path.Combine(_watchPath, lane);
        Directory.CreateDirectory(laneDir);
        var jobDir = Path.Combine(laneDir, id);
        Directory.CreateDirectory(jobDir);
        var jobJson = legacyCommit == null
            ? $$"""
                {
                  "id": "{{id}}",
                  "title": "Fixture",
                  "state": "{{lane}}",
                  "agent": "claude",
                  "createdAt": "2026-05-09T08:00:00Z"
                }
                """
            : $$"""
                {
                  "id": "{{id}}",
                  "title": "Fixture",
                  "state": "{{lane}}",
                  "agent": "claude",
                  "createdAt": "2026-05-09T08:00:00Z",
                  "commit": {
                    "sha": "{{Pad(legacyCommit.Sha)}}",
                    "shortSha": "{{legacyCommit.ShortSha}}",
                    "message": "{{legacyCommit.Message}}",
                    "filesChanged": {{legacyCommit.FilesChanged}},
                    "files": [],
                    "at": "{{legacyCommit.At:o}}"
                  }
                }
                """;
        File.WriteAllText(Path.Combine(jobDir, "task.json"), jobJson);
        File.WriteAllText(Path.Combine(jobDir, "prompt.md"), "fixture");
        return jobDir;
    }

    private static TaskCommitInfo MakeCommit(string shortSha, string message, int filesChanged, string atIso)
    {
        var fullSha = Pad(shortSha);
        return new TaskCommitInfo
        {
            Sha = fullSha,
            ShortSha = shortSha,
            Message = message,
            FilesChanged = filesChanged,
            Files = new List<string>(),
            At = DateTime.Parse(atIso, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal)
        };
    }

    private static string Pad(string s) => s.Length >= 40 ? s : s + new string('0', 40 - s.Length);

    private (TaskScannerService scanner, TaskMutationService mutations) Build(bool withGit = false, IAtomicJsonFileWriter? writer = null)
    {
        var config = BuildConfig();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = withGit ? new GitService(NullLogger<GitService>.Instance, scanner, config) : null;
        var mutations = new TaskMutationService(scanner, new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance), new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance), new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance), NullLogger<TaskMutationService>.Instance, git: git, fileWriter: writer);
        return (scanner, mutations);
    }

    private string SeedGitCommit(string path, string contents)
    {
        RunGit("init", "-q", "-b", "main");
        RunGit("config", "user.email", "test@example.com");
        RunGit("config", "user.name", "test");
        File.WriteAllText(Path.Combine(_watchPath, path), contents);
        RunGit("add", "--", path);
        RunGit("commit", "-q", "-m", "fixture commit");
        return RunGit("rev-parse", "HEAD").Trim();
    }

    private string CommitFile(string path, string subject)
    {
        File.WriteAllText(Path.Combine(_watchPath, path), subject);
        RunGit("add", "--", path);
        RunGit("commit", "-q", "-m", subject);
        return RunGit("rev-parse", "HEAD").Trim();
    }

    private string RunGit(params string[] args)
    {
        var start = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = _watchPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} failed: {error}");
        return output;
    }

    private static JsonElement Property(JsonElement element, string name)
        => element.EnumerateObject()
            .Single(property => string.Equals(
                property.Name,
                name,
                StringComparison.OrdinalIgnoreCase))
            .Value;

    private IConfiguration BuildConfig() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _watchPath,
            })
            .Build();
}
