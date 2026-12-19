using System.Diagnostics;
using CodexCliRelease = AgentStudio.TaskServer.Contracts.CodexCliRelease;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

public partial class ReviewDecisionOrchestratorTests
{
    [Fact]
    public void BuildDiffSummary_EmptyHeadCommitWithPriorNonEmptyCommits_ReportsRealChangeset()
    {
        // Regression for the 2026-05-11 false positive: an empty
        // crash-recovery commit landed on HEAD on top of three real
        // commits with ~7 files / ~400 lines of work. The aspect runner
        // was reading only HEAD (via TaskInfo.Commit) and reporting
        // "Files changed: 0", which led every aspect reviewer to BLOCK
        // with "no work landed". The aggregator-backed summary must
        // surface the union across all run-window commits so the LLM
        // sees the real changeset.
        var t = DateTime.UtcNow;
        var emptyAutoCommit = new TaskCommitInfo
        {
            Sha = "empty-head",
            ShortSha = "emptyh",
            Message = "chore(crash-recovery): collect leftover state",
            FilesChanged = 0,
            At = t.AddMinutes(1)
        };
        var aggregate = new TaskCommitsAggregate
        {
            Count = 3,
            TotalFilesChanged = 7,
            TotalAdded = 380,
            TotalRemoved = 60,
            Commits = new List<TaskCommitRecord>
            {
                new() { Sha = "empty-head", ShortSha = "emptyh", AuthorDateUtc = t.AddMinutes(1), Subject = "chore(crash-recovery): collect leftover state", FilesChanged = 0, Added = 0, Removed = 0 },
                new() { Sha = "real-two",   ShortSha = "rl2",    AuthorDateUtc = t,                Subject = "feat: token aggregation phase 2",            FilesChanged = 3, Added = 180, Removed = 25 },
                new() { Sha = "real-one",   ShortSha = "rl1",    AuthorDateUtc = t.AddMinutes(-5), Subject = "refactor: single source of truth",            FilesChanged = 4, Added = 200, Removed = 35 }
            }
        };

        var summary = ReviewDecisionOrchestrator.BuildDiffSummary(aggregate, emptyAutoCommit);

        // The aggregate-level header must surface the real numbers; an LLM
        // reading the prompt must NOT see "Files changed: 0".
        Assert.Contains("Commits attributed to this task: 3", summary);
        Assert.Contains("Total files changed", summary);
        Assert.Contains("7", summary);
        Assert.Contains("380", summary);
        Assert.Contains("60", summary);

        // Every commit (including the empty recovery one) is enumerated so
        // the reviewer can see context, but the empty one no longer
        // dominates the prompt.
        Assert.Contains("rl2", summary);
        Assert.Contains("rl1", summary);
        Assert.Contains("feat: token aggregation phase 2", summary);
        Assert.Contains("refactor: single source of truth", summary);

        // Critical assertion: the false-positive substring from the
        // pre-fix view must not appear.
        Assert.DoesNotContain("Files changed: 0\r", summary);
        Assert.DoesNotContain("Files changed: 0\n", summary);
    }

    [Fact]
    public void BuildDiffSummary_TrulyNoCommits_StatesItExplicitly()
    {
        // No runs and no auto-commit: the aspect runner must be told
        // unambiguously that nothing landed rather than receiving a
        // misleading "Commit: " line or an empty string.
        var summary = ReviewDecisionOrchestrator.BuildDiffSummary(
            new TaskCommitsAggregate { Count = 0, Commits = [] },
            legacyAutoCommit: null);

        Assert.Contains("No commits attributed to this task", summary);
    }

    [Fact]
    public void BuildBranchDiffSummary_SteerFollowupEmptyWorkingDiff_ShowsBranchCommits()
    {
        // AGT-2022 test 3: a steer follow-up run leaves an empty working diff, but
        // the task branch still carries its commits vs the base branch. The aspect
        // reviewers must see that branch range so they never false-BLOCK the task
        // as "deliverables missing".
        var commits = new List<GitCommitInfo>
        {
            new("sha2222222", "sha2", DateTime.UtcNow, "dev", "feat: wire the endpoint", 3, 40, 5),
            new("sha1111111", "sha1", DateTime.UtcNow.AddMinutes(-10), "dev", "feat: add the service", 2, 120, 0),
        };

        var summary = ReviewDecisionOrchestrator.BuildBranchDiffSummary("develop", "task/AGT-2022", commits);

        Assert.Contains("task/AGT-2022", summary);
        Assert.Contains("develop", summary);
        Assert.Contains("2 commit(s) ahead", summary);
        Assert.Contains("Total files changed: 5", summary);
        Assert.Contains("+160/-5", summary);
        Assert.Contains("feat: wire the endpoint", summary);
        Assert.Contains("feat: add the service", summary);
        Assert.Contains("Do NOT treat an empty working diff as missing work", summary);
    }

    [Fact]
    public void SelectGradeDiff_EmptyWorkingDiff_FallsBackToBranchRange_AndLabelsIt()
    {
        // AGT-2022 fallback selection: post-squash/merge or steer follow-up leaves
        // the run-window working diff empty. The grade must fall back to the
        // task-branch-vs-base range so it never mis-grades a real, landed change as
        // an empty diff, and the label must name the fallback source.
        var branchSummary = "Task branch `task/AGT-2022` vs base `main`: 2 commit(s) ahead.";
        var (diff, label) = ReviewDecisionOrchestrator.SelectGradeDiff(
            workingDiff: "   ", scopeLabel: "abc1234", branchDiffFactory: () => branchSummary);

        Assert.Equal(branchSummary, diff);
        Assert.Equal("abc1234 (branch range vs base)", label);
    }

    [Fact]
    public void SelectGradeDiff_NonEmptyWorkingDiff_WinsAndNeverConsultsBranchRange()
    {
        // The guard that keeps a normal run cheap and correct: a non-empty working
        // diff is graded on exactly what the run changed, and the git-backed branch
        // range is never resolved (the factory must not be called).
        var (diff, label) = ReviewDecisionOrchestrator.SelectGradeDiff(
            workingDiff: "diff --git a/x b/x\n+real change",
            scopeLabel: "HEAD",
            branchDiffFactory: () => throw new InvalidOperationException("branch range must not be resolved for a non-empty working diff"));

        Assert.Contains("+real change", diff);
        Assert.Equal("HEAD", label);
    }

    [Fact]
    public void SelectGradeDiff_EmptyWorkingDiff_NoBranchRange_StaysEmpty()
    {
        // Genuinely empty deliverable: the working diff is blank AND no branch
        // range exists (git unwired / no task branch / empty range). The diff
        // selection stays empty and keeps the original scope label - the results/
        // inventory and card-mode framing carry the read-only case in the prompt,
        // not this fallback.
        var (diff, label) = ReviewDecisionOrchestrator.SelectGradeDiff(
            workingDiff: "", scopeLabel: "HEAD", branchDiffFactory: () => null);

        Assert.Equal("", diff);
        Assert.Equal("HEAD", label);
    }

    [Fact]
    public void ComposeAspectDiffSummary_AppendsBranchRange_WhenPresent()
    {
        // The aspect diff summary always carries the branch range appended to the
        // run-window summary so an empty run-window view still shows the real
        // change set (AGT-2022).
        var composed = ReviewDecisionOrchestrator.ComposeAspectDiffSummary(
            baseSummary: "No commits attributed to this task.",
            branchSummary: "Task branch `task/AGT-2022` vs base `main`: 2 commit(s) ahead.");

        Assert.Contains("No commits attributed to this task.", composed);
        Assert.Contains("Task branch `task/AGT-2022` vs base `main`", composed);
        // The two evidence blocks are kept as separate paragraphs.
        Assert.Contains("task.\n\nTask branch", composed);
    }

    [Fact]
    public void ComposeAspectDiffSummary_NoBranchRange_ReturnsBaseUnchanged()
    {
        // Sequential runs never create a task branch, and an empty range yields
        // no summary: the base run-window summary passes through untouched.
        const string baseSummary = "Commits attributed to this task: 1\nTotal files changed: 3";
        Assert.Equal(baseSummary, ReviewDecisionOrchestrator.ComposeAspectDiffSummary(baseSummary, null));
        Assert.Equal(baseSummary, ReviewDecisionOrchestrator.ComposeAspectDiffSummary(baseSummary, "   "));
    }

    [Fact]
    public void BuildDiffSummary_AggregateEmptyButLegacyCommitPresent_FallsBackToLegacyView()
    {
        // Defensive fallback path: the aggregator could not be wired
        // (test / missing deps). With a legacy auto-commit on hand we
        // still emit the old single-commit view so the prompt is not
        // empty.
        var legacy = new TaskCommitInfo
        {
            Sha = "abc123",
            ShortSha = "abc123",
            Message = "feat: legacy single-commit\n\nbody",
            FilesChanged = 4,
            At = DateTime.UtcNow
        };
        var summary = ReviewDecisionOrchestrator.BuildDiffSummary(
            new TaskCommitsAggregate { Count = 0, Commits = [] }, legacy);

        Assert.Contains("abc123", summary);
        Assert.Contains("feat: legacy single-commit", summary);
        Assert.Contains("Files changed: 4", summary);
    }

    [Fact]
    public void EnrichLineStats_PersistedChainCommitsWithoutLines_BackfillsRealChangeset()
    {
        // ASS-770 regression. The run-window SHA range produced no commits, so
        // the aggregator surfaced the work only from the persisted task.json
        // chain - which stores a file count but hardcodes +0/-0. Pre-fix the
        // aspect reviewer saw "7 files, +0/-0" and false-BLOCKed a real,
        // tested commit (a9af3aa: +771/-28 over 7 files). EnrichLineStats must
        // re-derive the genuine line counts per SHA and rebuild the totals.
        var t = DateTime.UtcNow;
        var aggregate = new TaskCommitsAggregate
        {
            Count = 2,
            TotalFilesChanged = 7,
            TotalAdded = 0,
            TotalRemoved = 0,
            Commits = new List<TaskCommitRecord>
            {
                new() { Sha = "a9af3aa", ShortSha = "a9af3aa", AuthorDateUtc = t,                Subject = "feat(orchestrator): post-core gate", FilesChanged = 5, Added = 0, Removed = 0 },
                new() { Sha = "e4bb834", ShortSha = "e4bb834", AuthorDateUtc = t.AddMinutes(-3), Subject = "feat(models): thinking level",        FilesChanged = 2, Added = 0, Removed = 0 }
            }
        };

        var stats = new Dictionary<string, (int, int, int)>
        {
            ["a9af3aa"] = (5, 600, 20),
            ["e4bb834"] = (2, 171, 8)
        };
        var enriched = ReviewDecisionOrchestrator.EnrichLineStats(aggregate, sha => stats[sha]);

        Assert.Equal(771, enriched.TotalAdded);
        Assert.Equal(28, enriched.TotalRemoved);
        Assert.Equal(7, enriched.TotalFilesChanged);

        var summary = ReviewDecisionOrchestrator.BuildDiffSummary(enriched, legacyAutoCommit: null);
        Assert.Contains("Total lines added: 771", summary);
        Assert.Contains("Total lines removed: 28", summary);
        Assert.Contains("+600, -20", summary);
        // The false-positive cue must be gone: no per-commit +0/-0 line.
        Assert.DoesNotContain("+0, -0", summary);
        Assert.DoesNotContain("could not be computed", summary);
    }

    [Fact]
    public void EnrichLineStats_RangeCommitsAlreadyCarryLines_LeftUntouched()
    {
        // A commit that came from the SHA-range path already has +/- counts.
        // The lookup must not be consulted for it (and a thrown lookup must
        // not corrupt the result), so the aggregate passes through unchanged.
        var aggregate = new TaskCommitsAggregate
        {
            Count = 1,
            TotalFilesChanged = 3,
            TotalAdded = 120,
            TotalRemoved = 15,
            Commits = new List<TaskCommitRecord>
            {
                new() { Sha = "rng1", ShortSha = "rng1", Subject = "feat: real", FilesChanged = 3, Added = 120, Removed = 15 }
            }
        };

        var enriched = ReviewDecisionOrchestrator.EnrichLineStats(
            aggregate, _ => throw new InvalidOperationException("lookup must not be called"));

        Assert.Equal(120, enriched.TotalAdded);
        Assert.Equal(15, enriched.TotalRemoved);
        Assert.Equal(3, enriched.TotalFilesChanged);
    }

    [Fact]
    public void EnrichLineStats_LookupUnavailable_KeepsFilesAndTriggersDefensiveNote()
    {
        // Worst case: commits exist with a file count but git cannot re-derive
        // line stats (lookup returns all-zero - e.g. an unresolvable worktree).
        // We must NOT invent numbers; the file count stays, and BuildDiffSummary
        // appends the defensive note so the reviewer does not read +0/-0 as
        // "corrupted / no work".
        var aggregate = new TaskCommitsAggregate
        {
            Count = 1,
            TotalFilesChanged = 4,
            TotalAdded = 0,
            TotalRemoved = 0,
            Commits = new List<TaskCommitRecord>
            {
                new() { Sha = "deadbee", ShortSha = "deadbee", Subject = "feat: work", FilesChanged = 4, Added = 0, Removed = 0 }
            }
        };

        var enriched = ReviewDecisionOrchestrator.EnrichLineStats(aggregate, _ => (0, 0, 0));
        Assert.Equal(4, enriched.TotalFilesChanged);

        var summary = ReviewDecisionOrchestrator.BuildDiffSummary(enriched, legacyAutoCommit: null);
        Assert.Contains("do NOT treat the zero line totals as missing, empty, or corrupted", summary);
        Assert.Contains("4 files", summary);
    }

    // --- branch-diff fallback: real git, end to end -------------------------

    [Fact]
    public void BranchDiffFallback_SteerFollowupCleanWorkingTree_SurfacesRealBranchCommits()
    {
        // AGT-2022 test scenario 3, end to end against a real repository: a steer
        // follow-up run leaves the working tree clean (`git diff` is empty), yet
        // the task branch still carries its commits vs the base branch. This test
        // closes the gap the code-review named - the git-backed fallback was
        // exercised only through its pure renderer. Here we drive the exact
        // GitService primitives TryBuildBranchDiffSummary depends on
        // (BranchExists / ResolveIntegrationBranch / GetCommitsInRangeAtRoot)
        // against a seeded repo, prove the working diff really is empty, and
        // assert the branch range still surfaces the real, landed change set so
        // the reviewer never false-BLOCKs the task as "deliverables missing".
        var repo = SeedBranchDiffRepo("steer-followup", commitCount: 2);
        var git = BuildGitServiceForRepo(repo);

        // Precondition of the fallback: the current run's working diff is empty.
        var (workingDiff, _, _) = RunGit(repo, "diff HEAD");
        Assert.True(string.IsNullOrWhiteSpace(workingDiff),
            "seed must leave a clean working tree so this exercises the empty-working-diff fallback");

        // The real primitives the orchestrator's fallback resolves lazily.
        const string taskBranch = "task/steer-followup";
        Assert.True(git.BranchExists(repo, taskBranch));
        var baseBranch = git.ResolveIntegrationBranch(repo, "develop");
        Assert.Equal("develop", baseBranch);

        var commits = git.GetCommitsInRangeAtRoot(repo, baseBranch, taskBranch);
        Assert.Equal(2, commits.Count);

        // The renderer fed by real git output produces the evidence block that
        // rides into every aspect / review prompt.
        var summary = ReviewDecisionOrchestrator.BuildBranchDiffSummary(baseBranch, taskBranch, commits);

        Assert.Contains("task/steer-followup", summary);
        Assert.Contains("develop", summary);
        Assert.Contains("2 commit(s) ahead", summary);
        Assert.Contains("feat: wire the endpoint", summary);
        Assert.Contains("feat: add the service", summary);
        // The line counts are real git shortstat numbers, not hand-authored.
        Assert.Contains("lines +", summary);
        Assert.Contains("Do NOT treat an empty working diff as missing work", summary);
    }

    [Fact]
    public void BranchDiffFallback_NoTaskBranch_YieldsNoRange()
    {
        // Sequential runs never create a task branch: the fallback must resolve
        // no range (BranchExists false, empty commit list) so a genuinely empty
        // deliverable is not dressed up with a phantom branch diff.
        var repo = SeedBranchDiffRepo("no-branch", commitCount: 0, createTaskBranch: false);
        var git = BuildGitServiceForRepo(repo);

        Assert.False(git.BranchExists(repo, "task/no-branch"));
        Assert.Empty(git.GetCommitsInRangeAtRoot(repo, "develop", "task/no-branch"));
    }

    /// <summary>
    /// Seed a throwaway repo shaped like a live task worktree: <c>main</c> seed
    /// commit, a <c>develop</c> integration branch, and (optionally) a
    /// <c>task/&lt;name&gt;</c> branch carrying <paramref name="commitCount"/>
    /// committed changes with a clean working tree - the steer-follow-up state
    /// where the run-window working diff is empty but the branch holds the work.
    /// </summary>
    private string SeedBranchDiffRepo(string name, int commitCount, bool createTaskBranch = true)
    {
        var repo = Path.Combine(_workspace, "branchdiff-" + name);
        Directory.CreateDirectory(repo);
        RunGit(repo, "init -q -b main");
        RunGit(repo, "config user.email test@example.com");
        RunGit(repo, "config user.name test");
        RunGit(repo, "config commit.gpgsign false");
        File.WriteAllText(Path.Combine(repo, "README.md"), "seed");
        RunGit(repo, "add -A");
        RunGit(repo, "commit -q -m seed");
        RunGit(repo, "checkout -q -b develop");

        if (createTaskBranch)
        {
            RunGit(repo, $"checkout -q -b task/{name}");
            // Newest-first order in the summary means the last commit ("wire the
            // endpoint") is the higher one; keep the two assertion subjects fixed.
            var subjects = new[] { "feat: add the service", "feat: wire the endpoint" };
            for (var i = 0; i < commitCount; i++)
            {
                File.WriteAllText(Path.Combine(repo, $"work{i}.txt"),
                    string.Join("\n", Enumerable.Range(0, (i + 1) * 5).Select(n => $"line {n}")) + "\n");
                RunGit(repo, "add -A");
                var subject = i < subjects.Length ? subjects[i] : $"feat: work {i}";
                RunGit(repo, $"commit -q -m \"{subject}\"");
            }
        }
        return repo;
    }

    private string SeedCitedReviewRepository(string taskId, string changedPath)
    {
        var repository = SeedBranchDiffRepo(taskId, commitCount: 0);
        var file = Path.Combine(repository, changedPath);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "// Delivery under review.\n");
        RunRequiredGit(repository, "add -A");
        RunRequiredGit(repository, "commit -q -m delivery");
        return repository;
    }

    private static string RunRequiredGit(string repository, string args)
    {
        var (output, error, exitCode) = RunGit(repository, args);
        Assert.True(exitCode == 0, $"git {args} exited with {exitCode}: {error}");
        return output.Trim();
    }

    private static GitService BuildGitServiceForRepo(string repo)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = "demo",
                ["WatchPaths:0:RootPath"] = repo,
                ["WatchPaths:0:RepositoryPath"] = repo,
                ["WatchPaths:0:Path"] = Path.Combine(repo, ".orchestrator", "jobs"),
            })
            .Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        return new GitService(NullLogger<GitService>.Instance, scanner, config);
    }

    private static (string Out, string Err, int Code) RunGit(string cwd, string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            Arguments = args,
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEnd();
        var se = p.StandardError.ReadToEnd();
        p.WaitForExit(15_000);
        return (so, se, p.ExitCode);
    }
}
