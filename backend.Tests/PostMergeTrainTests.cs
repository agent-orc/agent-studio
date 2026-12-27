using System.Diagnostics;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4020: in strategy fast a reviewed card integrates behind a compile of the
/// merged tree only; the cards waiting for integration compile once, together,
/// and a red combined compile is searched one card at a time.
/// </summary>
public sealed class PostMergeTrainTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 15, 41, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "post-merge-train-" + Guid.NewGuid().ToString("N"));

    public PostMergeTrainTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task SixReviewedFastDeliveriesIntegrateWithoutStartingATestCommand()
    {
        var fixture = CreateFixture();
        var jobs = Enumerable.Range(1, 6).Select(index => $"AGT-90{index:00}").ToArray();
        foreach (var job in jobs) fixture.Deliver(job, $"src/{job}.txt");
        var windowFrom = fixture.CompleteWindowRun();

        var plan = await fixture.Runner.PlanPostMergeTrainAsync("Fixture", fixture.Repo, "develop",
            jobs.Select(job => new PostMergeTrainRequest(job, fixture.JobFolder(job), null)).ToArray(),
            CancellationToken.None);

        Assert.NotNull(plan);
        Assert.Single(plan!.Compiles);
        Assert.All(plan.Entries, entry => Assert.Equal(PostMergeTrainStatuses.Covered, entry.Status));
        foreach (var job in jobs)
        {
            var outcome = await fixture.Runner.RunAsync("Fixture", job, fixture.JobFolder(job), fixture.Repo,
                "develop", CancellationToken.None);
            Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
            Assert.True(outcome.GateVerdictReused);
        }

        // One gate run for six cards, and it ran no test command.
        var request = Assert.Single(fixture.Gate.Requests);
        Assert.Equal(TestExecutionLevels.CompileOnly, request.RequiredTestLevel);
        Assert.Equal(plan.Compiles[0].Sha, request.ExpectedSha);

        // Each card has its own merge commit on the lane, in queue order.
        var lane = GitService.IntegrationLaneRef("develop");
        var firstParent = Git(fixture.Repo, "rev-list", "--first-parent", "--reverse", $"{windowFrom}..{lane}")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(jobs.Length, firstParent.Length);
        for (var index = 0; index < jobs.Length; index++)
            Assert.Equal(fixture.Tip($"task/{jobs[index]}"), Git(fixture.Repo, "rev-parse", firstParent[index] + "^2").Trim());

        // Every card names the merge-window run that tests it after integration.
        foreach (var job in jobs)
        {
            var coverage = PostMergeWindowCoverage.Read(fixture.JobFolder(job));
            Assert.NotNull(coverage);
            Assert.Equal(windowFrom, coverage!.WindowFromSha);
            Assert.Equal(TestExecutionLevels.CompileOnly, coverage.PreMergeLevel);
            Assert.Equal(PostMergeWindowSuites.Affected, coverage.WindowSuites);
            Assert.Equal(plan.TrainId, coverage.TrainId);
        }
        var laneTip = fixture.Tip(lane);
        var state = fixture.CompleteWindowRun(laneTip, "window-after-train");
        foreach (var job in jobs)
        {
            var covering = PostMergeWindowCoverage.Read(fixture.JobFolder(job))!.CoveringRun(state,
                (merged, tip) => fixture.IsAncestor(merged, tip));
            Assert.Equal("window-after-train", covering?.Id);
        }
    }

    [Fact]
    public async Task ACardWhoseMergeDiffersFromTheTrainCompilesOnItsOwnAtCompileOnly()
    {
        var fixture = CreateFixture();
        fixture.Deliver("AGT-9101", "src/a.txt");
        fixture.Deliver("AGT-9102", "src/b.txt");
        await fixture.Runner.PlanPostMergeTrainAsync("Fixture", fixture.Repo, "develop",
            [new("AGT-9101", fixture.JobFolder("AGT-9101"), null), new("AGT-9102", fixture.JobFolder("AGT-9102"), null)],
            CancellationToken.None);
        // develop moves before the train lands: the planned trees no longer match.
        fixture.AdvanceDevelop("src/other.txt");

        foreach (var job in new[] { "AGT-9101", "AGT-9102" })
        {
            var outcome = await fixture.Runner.RunAsync("Fixture", job, fixture.JobFolder(job), fixture.Repo,
                "develop", CancellationToken.None);
            Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        }

        Assert.Equal(3, fixture.Gate.Requests.Count);
        Assert.All(fixture.Gate.Requests, request =>
            Assert.Equal(TestExecutionLevels.CompileOnly, request.RequiredTestLevel));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task ACardThatLandsWithThePlannedTreeAndAnotherSecondParentUsesTheTrain()
    {
        var fixture = CreateFixture();
        var plan = await PlanPair(fixture, "src/a.txt", "src/b.txt");
        Assert.NotNull(plan);
        // The same content as another commit, as the lane publishes a net change.
        Git(fixture.Repo, "checkout", "-q", $"task/{Second}");
        Git(fixture.Repo, "commit", "-q", "--amend", "-m", "Integrate net change");
        Git(fixture.Repo, "checkout", "-q", "develop");
        Assert.NotEqual(plan!.Entries[1].DeliverySha, fixture.Tip($"task/{Second}"));

        await Land(fixture, First, reused: true);
        var second = await Land(fixture, Second, reused: true);

        Assert.Equal(fixture.Tip($"task/{Second}"), fixture.Tip(second.MergedSha + "^2"));
        Assert.Single(fixture.Gate.Requests);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task ADocumentAddedAfterTheTrainKeepsItsProof()
    {
        var fixture = CreateFixture();
        await PlanPair(fixture, "src/a.txt", "src/b.txt");
        fixture.AdvanceDevelop("docs/a.md");
        // The planning accepts the same difference as the gate.
        Assert.Null(await Plan(fixture));

        foreach (var job in new[] { First, Second })
        {
            var outcome = await Land(fixture, job, reused: true);
            Assert.EndsWith("in strategy fast; since then only documents changed (1 files).", GateReason(fixture, job, outcome));
        }

        Assert.Single(fixture.Gate.Requests);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task ADocumentDeletedAfterTheTrainCountsAsCode()
    {
        var fixture = CreateFixture();
        fixture.AdvanceDevelop("docs/old.md");
        await PlanPair(fixture, "src/a.txt", "src/b.txt");
        Git(fixture.Repo, "rm", "-q", "docs/old.md");
        Git(fixture.Repo, "commit", "-qm", "docs: remove a document");

        await Land(fixture, First, reused: false);
        await Land(fixture, Second, reused: false);

        Assert.Equal(3, fixture.Gate.Requests.Count);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task APlannedTreeGitCannotReadProvesNothing()
    {
        var fixture = CreateFixture();
        var plan = await PlanPair(fixture, "src/a.txt", "src/b.txt");
        PostMergeTrainEntryStore.Write(fixture.JobFolder(First),
            plan!.Entries[0] with { MergedTreeSha = new string('d', 40) });

        await Land(fixture, First, reused: false);

        Assert.Equal(2, fixture.Gate.Requests.Count);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task WaitingCardsGetOneNewTrainWhenCodeLandedAfterTheOldOne()
    {
        var log = new CapturingLogger();
        var fixture = CreateFixture(logger: log);
        var old = await PlanPair(fixture, "src/a.txt", "src/b.txt");
        fixture.AdvanceDevelop("src/other.txt");

        var plan = await Plan(fixture);

        Assert.NotNull(plan);
        Assert.NotEqual(old!.TrainId, plan!.TrainId);
        Assert.Equal([First, Second], plan.Entries.Select(entry => entry.JobId).ToArray());
        await Land(fixture, First, reused: true);
        await Land(fixture, Second, reused: true);
        Assert.Equal(2, fixture.Gate.Requests.Count);
        var replanned = Assert.Single(log.Messages, message => message.StartsWith("post-merge-train replanned", StringComparison.Ordinal));
        Assert.StartsWith($"post-merge-train replanned project=Fixture train={old.TrainId} reason=", replanned);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task ATrainThatStillProvesItsHeadIsNotPlannedAgain()
    {
        var fixture = CreateFixture();
        await PlanPair(fixture, "src/a.txt", "src/b.txt");

        Assert.Null(await Plan(fixture));

        Assert.Single(fixture.Gate.Requests);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task ATrainOfDocumentsRunsNoBuild()
    {
        var fixture = CreateFixture();
        var plan = await PlanPair(fixture, "docs/a.md", "docs/b.md");

        const string reason = "no build ran: the train changes only documents (2 files)";
        Assert.Equal(reason, Assert.Single(plan!.Compiles).Reason);
        foreach (var job in new[] { First, Second })
        {
            var entry = PostMergeTrainEntryStore.Read(fixture.JobFolder(job))!;
            Assert.Equal((PostMergeTrainStatuses.Covered, reason, 0), (entry.Status, entry.Reason, entry.CompileCount));
            var outcome = await Land(fixture, job, reused: true);
            var receipt = GateReason(fixture, job, outcome);
            Assert.StartsWith("Covered by post-merge train", receipt);
            Assert.Contains(reason, receipt);
        }
        Assert.Empty(fixture.Gate.Requests);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task ARedTrainStillCompilesItsDocumentCardInTheSearch()
    {
        var fixture = CreateFixture();
        fixture.Gate.Respond = request => new BuildTestGateResult(BuildTestGateVerdict.Fail, 1, 10, "", "CS0103", true, false)
            { FailureKind = BuildTestGateFailureKind.Code, ExpectedSha = request.ExpectedSha, TestedSha = request.ExpectedSha };

        var plan = await PlanPair(fixture, "docs/a.md", "src/b.txt");

        Assert.Equal(3, plan!.Compiles.Count);
        Assert.All(plan.Entries, entry => Assert.Equal(PostMergeTrainStatuses.CompileRed, entry.Status));
        Assert.Null(await Plan(fixture));
    }

    [Theory]
    [InlineData("A", "docs/a.md", true)]
    [InlineData("M", "docs/a.md", true)]
    [InlineData("D", "docs/a.md", false)]
    [InlineData("T", "docs/a.md", false)]
    [InlineData("M", "src/a.md", false)]
    public void OnlyAddedOrModifiedDocumentsKeepAProof(string status, string path, bool expected)
    {
        Assert.Equal(expected ? 2 : null,
            PostMergeTrainProof.DocumentsOnly([new("A", "README.md"), new(status, path)]));
        Assert.Null(PostMergeTrainProof.DocumentsOnly([]));
        Assert.Null(PostMergeTrainProof.DocumentsOnly(null));
    }

    private const string First = "AGT-9401";
    private const string Second = "AGT-9402";

    private static async Task<PostMergeTrainPlan?> PlanPair(Fixture fixture, string firstPath, string secondPath)
    {
        fixture.Deliver(First, firstPath);
        fixture.Deliver(Second, secondPath);
        return await Plan(fixture);
    }

    private static Task<PostMergeTrainPlan?> Plan(Fixture fixture)
        => fixture.Runner.PlanPostMergeTrainAsync("Fixture", fixture.Repo, "develop",
            [new(First, fixture.JobFolder(First), null), new(Second, fixture.JobFolder(Second), null)],
            CancellationToken.None);

    private static async Task<MergeIntoIntegrationResult> Land(Fixture fixture, string job, bool reused)
    {
        var outcome = await fixture.Runner.RunAsync("Fixture", job, fixture.JobFolder(job), fixture.Repo,
            "develop", CancellationToken.None);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal(reused, outcome.GateVerdictReused);
        return outcome;
    }

    private static string GateReason(Fixture fixture, string job, MergeIntoIntegrationResult outcome)
        => IntegrationGateReceipts.ReadExact(fixture.JobFolder(job), IntegrationGateJournal.PreDevelopBuildGateStep,
            outcome.MergedSha!)!.Reason;

    private sealed class CapturingLogger : ILogger<MergeIntoDevelopRunner>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Messages) Messages.Add(formatter(state, exception));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BackendPilotFencesTrainPublication(bool enabled, bool missingResult)
    {
        var fixture = CreateFixture(enableBackendPilot: enabled);
        fixture.Deliver("AGT-9201", "src/ordinary.txt");
        fixture.Deliver("AGT-9202", "backend/Scanner.cs");
        var plan = await fixture.Runner.PlanPostMergeTrainAsync("Fixture", fixture.Repo, "develop",
            [new("AGT-9201", fixture.JobFolder("AGT-9201"), null), new("AGT-9202", fixture.JobFolder("AGT-9202"), null)],
            CancellationToken.None);
        Assert.NotNull(plan);
        Assert.Equal(enabled, Assert.Single(fixture.Gate.Requests).CaptureBackendGuardBuild);

        var unaffected = await fixture.Runner.RunAsync("Fixture", "AGT-9201", fixture.JobFolder("AGT-9201"),
            fixture.Repo, "develop", CancellationToken.None);
        Assert.True(unaffected.GateVerdictReused);
        Assert.Single(fixture.Gate.Requests);
        var anchor = fixture.Tip(GitService.IntegrationLaneRef("develop"));

        fixture.Gate.OmitBackendGuardResult = missingResult;
        var affectedFolder = fixture.JobFolder("AGT-9202");
        var affected = await fixture.Runner.RunAsync("Fixture", "AGT-9202", affectedFolder,
            fixture.Repo, "develop", CancellationToken.None);

        if (!enabled)
        {
            Assert.True(affected.GateVerdictReused);
            Assert.Single(fixture.Gate.Requests);
            return;
        }

        var request = Assert.Single(fixture.Gate.Requests.Skip(1));
        Assert.True(request.UseBackendGuardBuild);
        Assert.Equal(plan.Entries[1].MergedTreeSha, request.BackendGuardTree);
        var receipt = IntegrationGateReceipts.ReadExact(affectedFolder, IntegrationGateJournal.PreDevelopBuildGateStep,
            request.ExpectedSha!);
        Assert.NotNull(receipt);
        if (missingResult)
        {
            Assert.Equal(MergeIntoIntegrationOutcome.GateEnvironmentFailure, affected.Outcome);
            Assert.Equal(anchor, fixture.Tip(GitService.IntegrationLaneRef("develop")));
            Assert.Equal(BuildTestGateVerdict.Fail, receipt!.Verdict);
        }
        else
        {
            Assert.Equal(MergeIntoIntegrationOutcome.Merged, affected.Outcome);
            Assert.Equal(request.ExpectedSha, affected.MergedSha);
            Assert.True(IntegrationBackendGuardCheck.HasProof(receipt!, request.BackendGuardTree!, "fixture-toolchain"));
            Assert.Equal(PostMergeWindowSuites.Affected, PostMergeWindowCoverage.Read(affectedFolder)!.WindowSuites);
        }
    }

    [Fact]
    public async Task UnknownPublicationPathsRefuseTrainCompileReuseAndRollBack()
    {
        var fixture = CreateFixture(enableBackendPilot: true);
        const string job = "AGT-9301";
        const string nextJob = "AGT-9302";
        fixture.Deliver(job, "backend/Scanner.cs");
        fixture.Deliver(nextJob, "src/ordinary.txt");
        var folder = fixture.JobFolder(job);
        var plan = await fixture.Runner.PlanPostMergeTrainAsync("Fixture", fixture.Repo, "develop",
            [new(job, folder, null), new(nextJob, fixture.JobFolder(nextJob), null)], CancellationToken.None);
        Assert.NotNull(plan);
        Assert.Equal(PostMergeTrainStatuses.Covered, plan.Entries[0].Status);
        var anchor = fixture.Tip("develop");
        fixture.Runner.ReadPublicationPaths = (_, _, _) => null;

        var outcome = await fixture.Runner.RunAsync("Fixture", job, folder, fixture.Repo,
            "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.GateFailed, outcome.Outcome);
        Assert.Contains("changed-file set", outcome.Error);
        Assert.Equal(anchor, fixture.Tip(GitService.IntegrationLaneRef("develop")));
        Assert.Null(IntegrationGateJournal.Read(folder));
        Assert.Single(fixture.Gate.Requests);
    }

    [Fact]
    public async Task UnknownPublicationPathsRefuseCompileReceiptForContainedUnpublishedDelivery()
    {
        var fixture = CreateFixture(enableBackendPilot: true);
        const string job = "AGT-9303";
        fixture.Deliver(job, "backend/Scanner.cs");
        var folder = fixture.JobFolder(job);
        var candidate = fixture.Tip($"task/{job}");
        var lane = GitService.IntegrationLaneRef("develop");
        Git(fixture.Repo, "update-ref", lane, candidate);
        IntegrationGateReceipts.Record(folder, IntegrationGateJournal.PreDevelopBuildGateStep,
            new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 10, "", "compile passed", true, false)
            { ExpectedSha = candidate, TestedSha = candidate });
        fixture.Runner.ReadPublicationPaths = (_, _, _) => null;

        var outcome = await fixture.Runner.RunAsync("Fixture", job, folder, fixture.Repo,
            "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.GateFailed, outcome.Outcome);
        Assert.Contains("changed-file set", outcome.Error);
        Assert.Equal(candidate, fixture.Tip(lane));
        Assert.Empty(fixture.Gate.Requests);
    }

    [Fact]
    public async Task ARedCombinedCompileFindsTheCardByAddingThemOneAtATime()
    {
        var members = new[] { "A", "B", "C", "D", "E" }
            .Select(id => new PostMergeTrainMember(id, "/jobs/" + id, new string(char.ToLowerInvariant(id[0]), 40)))
            .ToArray();
        var compiled = new List<IReadOnlyList<string>>();
        var plan = await PostMergeTrainSearch.RunAsync("train-1", "base", members,
            (tip, member) => ($"{tip}+{member.JobId}", $"tree:{tip}+{member.JobId}", false, null),
            (sha, ids) =>
            {
                compiled.Add(ids);
                return Task.FromResult(ids.Contains("C") ? (false, "CS0103 in C", false) : (true, "build passed", false));
            },
            Now);

        Assert.Equal(
            ["A,B,C,D,E", "A", "A,B", "A,B,C", "A,B,D", "A,B,D,E"],
            compiled.Select(ids => string.Join(",", ids)).ToArray());
        Assert.Equal(
            [PostMergeTrainStatuses.Covered, PostMergeTrainStatuses.Covered, PostMergeTrainStatuses.CompileRed,
             PostMergeTrainStatuses.Covered, PostMergeTrainStatuses.Covered],
            plan.Entries.Select(entry => entry.Status).ToArray());
        var culprit = plan.Entries.Single(entry => entry.JobId == "C");
        Assert.Contains("CS0103 in C", culprit.Reason);
        Assert.Null(culprit.CompiledSha);
        // D and E are planned on the tree without C, which is how they will merge.
        Assert.Equal("tree:base+A+B+D", plan.Entries.Single(entry => entry.JobId == "D").MergedTreeSha);
        Assert.Equal("base+A+B+D+E", plan.Entries.Single(entry => entry.JobId == "E").CompiledSha);
    }

    [Fact]
    public async Task AConflictingCardLeavesTheTrainAndTheRestStayInOrder()
    {
        var members = new[] { "A", "B", "C" }
            .Select(id => new PostMergeTrainMember(id, "/jobs/" + id, new string('a', 40))).ToArray();
        var plan = await PostMergeTrainSearch.RunAsync("train-2", "base", members,
            (tip, member) => member.JobId == "B"
                ? (null, null, true, "conflict")
                : ($"{tip}+{member.JobId}", $"tree:{tip}+{member.JobId}", false, null),
            (_, _) => Task.FromResult((true, "ok", false)),
            Now);

        Assert.Single(plan.Compiles);
        Assert.Equal(["A", "C"], plan.Compiles[0].JobIds);
        Assert.Equal(PostMergeTrainStatuses.Conflict, plan.Entries[1].Status);
        Assert.Equal("tree:base+A+C", plan.Entries[2].MergedTreeSha);
    }

    [Fact]
    public async Task AStalledCombinedCompileMarksNoCardRedAndRunsNoSearch()
    {
        var members = new[] { "A", "B", "C" }
            .Select(id => new PostMergeTrainMember(id, "/jobs/" + id, new string('a', 40))).ToArray();
        var compiled = 0;
        var plan = await PostMergeTrainSearch.RunAsync("train-3", "base", members,
            (tip, member) => ($"{tip}+{member.JobId}", $"tree:{tip}+{member.JobId}", false, null),
            (_, _) =>
            {
                compiled++;
                return Task.FromResult((false, "stage-stalled: `bash scripts/npm-frontend.sh run build` made no progress", true));
            },
            Now);

        Assert.Equal(1, compiled);
        Assert.True(Assert.Single(plan.Compiles).EnvironmentFailure);
        Assert.All(plan.Entries, entry =>
        {
            Assert.Equal(PostMergeTrainStatuses.EnvironmentFailure, entry.Status);
            Assert.Null(entry.CompiledSha);
            Assert.Contains("stage-stalled", entry.Reason);
        });
        Assert.DoesNotContain(plan.Entries, entry => entry.Status == PostMergeTrainStatuses.CompileRed);
    }

    [Fact]
    public async Task AnEnvironmentFailureDuringTheSearchStopsItWithoutBlamingTheCard()
    {
        var members = new[] { "A", "B", "C", "D" }
            .Select(id => new PostMergeTrainMember(id, "/jobs/" + id, new string('a', 40))).ToArray();
        var compiled = new List<string>();
        var plan = await PostMergeTrainSearch.RunAsync("train-4", "base", members,
            (tip, member) => ($"{tip}+{member.JobId}", $"tree:{tip}+{member.JobId}", false, null),
            (_, ids) =>
            {
                compiled.Add(string.Join(",", ids));
                return Task.FromResult(ids.Count == 4 ? (false, "CS0103 somewhere", false)
                    : ids.Contains("B") ? (false, "stage-stalled: `dotnet build` made no progress", true)
                    : (true, "build passed", false));
            },
            Now);

        Assert.Equal(["A,B,C,D", "A", "A,B"], compiled);
        Assert.Equal(
            [PostMergeTrainStatuses.Covered, PostMergeTrainStatuses.EnvironmentFailure,
             PostMergeTrainStatuses.EnvironmentFailure, PostMergeTrainStatuses.EnvironmentFailure],
            plan.Entries.Select(entry => entry.Status).ToArray());
    }

    /// <summary>
    /// AGT-5337 (finding 5 of AGT-5323): a full gate queue during the train
    /// returned a Timeout that read as a red compile, so every card was
    /// searched one at a time under the merge lock and marked compile-red.
    /// </summary>
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task AFullGateQueueDuringTheTrainMarksNoCardRedAndRunsNoSearch()
    {
        var fixture = CreateFixture();
        var jobs = new[] { "AGT-9101", "AGT-9102", "AGT-9103" };
        foreach (var job in jobs) fixture.Deliver(job, $"src/{job}.txt");
        fixture.CompleteWindowRun();
        fixture.Gate.Respond = request => QueueOverrun(request.ExpectedSha);

        var plan = await fixture.Runner.PlanPostMergeTrainAsync("Fixture", fixture.Repo, "develop",
            jobs.Select(job => new PostMergeTrainRequest(job, fixture.JobFolder(job), null)).ToArray(),
            CancellationToken.None);

        Assert.NotNull(plan);
        // One compile, its three bounded admission attempts, and no search.
        Assert.True(Assert.Single(plan!.Compiles).EnvironmentFailure);
        Assert.Equal(3, fixture.Gate.Requests.Count);
        Assert.All(fixture.Gate.Requests, request => Assert.Equal(
            BatchIntegrationReservationService.IntegrationGateQueueCap, request.QueueWaitTimeout));
        Assert.All(plan.Entries, entry =>
        {
            Assert.Equal(PostMergeTrainStatuses.EnvironmentFailure, entry.Status);
            Assert.Contains(PostMergeTrainSearch.NoFreeSlot, entry.Reason);
        });
        Assert.All(jobs, job => Assert.NotEqual(PostMergeTrainStatuses.CompileRed,
            PostMergeTrainEntryStore.Read(fixture.JobFolder(job))?.Status));
    }

    [Theory]
    [InlineData(BuildTestGateFailureKind.Code, false)]
    [InlineData(BuildTestGateFailureKind.None, false)]
    [InlineData(BuildTestGateFailureKind.Timeout, true)]
    [InlineData(BuildTestGateFailureKind.Environment, true)]
    [InlineData(BuildTestGateFailureKind.Cancellation, true)]
    [InlineData(BuildTestGateFailureKind.MissingSource, true)]
    public void OnlyACompileThatFailedOnTheCodeIsRed(BuildTestGateFailureKind kind, bool environment)
    {
        var gate = new BuildTestGateResult(BuildTestGateVerdict.Fail, 1, 10, "", "gate failed", true, false)
            { FailureKind = kind };

        var outcome = PostMergeTrainSearch.CompileOutcome(green: false, gate);

        Assert.False(outcome.Green);
        Assert.Equal(environment, outcome.EnvironmentFailure);
        Assert.Equal("gate failed", outcome.Reason);
        Assert.StartsWith(PostMergeTrainSearch.NoFreeSlot,
            PostMergeTrainSearch.CompileOutcome(green: false, QueueOverrun(new string('a', 40))).Reason);
    }

    private static BuildTestGateResult QueueOverrun(string? sha)
        => new(BuildTestGateVerdict.Fail, null, 0, "",
            "machine build/test gate queue wait violated machine-gate-queue budget "
            + "(limit=120000ms, consumed=120004ms, phase=queue)", false, false)
        {
            FailureKind = BuildTestGateFailureKind.Timeout,
            ViolatedBudget = new("machine-gate-queue", 120000, 120004, "queue"),
            ExpectedSha = sha,
        };

    [Theory]
    [InlineData(TestingStrategies.Fast, TestExecutionLevels.CompileOnly)]
    [InlineData(TestingStrategies.Balanced, TestExecutionLevels.WorkPackage)]
    public void FastNeverRunsATestProjectBeforeTheMergeBalancedKeepsTheOverlapRule(string strategy, string expected)
    {
        var review = new ReviewVerificationRecord
        {
            Outcome = "Pass",
            BuildTestGate = ReviewBuildTestGateClasses.Passed,
            IntegrationTipSha = new string('a', 40),
        };
        // develop moved over a path of the delivery, and the merge was not replayed.
        Assert.Equal(expected, PostMergeIntegrationPolicy.ForStrategy(strategy, review, new string('b', 40),
            ["backend/Shared.cs"], ["backend/Shared.cs"], replayedOrResolved: false));
        // Missing review evidence or a replayed merge is no reason for a test run in fast either.
        Assert.Equal(strategy == TestingStrategies.Fast ? TestExecutionLevels.CompileOnly : TestExecutionLevels.WorkPackage,
            PostMergeIntegrationPolicy.ForStrategy(strategy, null, null, null, null, replayedOrResolved: true));
        Assert.Equal(strategy != TestingStrategies.Fast, PostMergeIntegrationPolicy.NeedsPathEvidence(strategy));
    }

    private Fixture CreateFixture(bool enableBackendPilot = false,
        ILogger<MergeIntoDevelopRunner>? logger = null)
    {
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        Git(repo, "config", "user.email", "test@example.com");
        Git(repo, "config", "user.name", "test");
        Git(repo, "config", "maintenance.auto", "false");
        File.WriteAllText(Path.Combine(repo, "README.md"), "seed");
        var guardProject = Path.Combine(repo, IntegrationBackendGuardCheck.Project);
        Directory.CreateDirectory(Path.GetDirectoryName(guardProject)!);
        File.WriteAllText(guardProject, "<Project />");
        Git(repo, "add", "-A");
        Git(repo, "commit", "-qm", "seed");
        Git(repo, "checkout", "-qb", "develop");

        var values = new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "Fixture",
            ["WatchPaths:0:RootPath"] = repo,
            ["WatchPaths:0:RepositoryPath"] = repo,
            ["WatchPaths:0:Path"] = Path.Combine(repo, ".orchestrator", "jobs"),
            ["TaskRepository"] = Path.Combine(_root, "store"),
        };
        if (enableBackendPilot) values[IntegrationBackendGuardCheck.ConfigKey] = "true";
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var log = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var clock = new FakeTimeProvider(Now);
        var projects = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var project = projects.EnsureProjectForStorage(Path.Combine(_root, "store", "Fixture"), "Fixture",
            DefaultWorkspace.Id, clock);
        var runs = new PostMergeRunStore(Path.Combine(_root, "post-merge"));
        var mode = new PostMergeModeService(projects, runs);
        var gate = new RecordingGate();
        var runner = new MergeIntoDevelopRunner(git, log, logger ?? NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gate) { CapacityRetryDelay = TimeSpan.Zero }, postMergeMode: mode,
            configuration: config);
        return new Fixture(repo, Path.Combine(_root, "jobs"), log, runner, gate, runs, project.Id);
    }

    private sealed record Fixture(string Repo, string Jobs, PipelineExecutionLog Log, MergeIntoDevelopRunner Runner,
        RecordingGate Gate, PostMergeRunStore Runs, string ProjectId)
    {
        public string JobFolder(string job) => Path.Combine(Jobs, job);

        public void Deliver(string job, string path)
        {
            Git(Repo, "checkout", "-qb", $"task/{job}", "develop");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Repo, path))!);
            File.WriteAllText(Path.Combine(Repo, path), job + "\n");
            Git(Repo, "add", "-A");
            Git(Repo, "commit", "-qm", "feat: " + job);
            Git(Repo, "checkout", "-q", "develop");
            Directory.CreateDirectory(JobFolder(job));
            Log.Begin(JobFolder(job), PipelineCatalogue.Standard, "Fixture", job);
        }

        public void AdvanceDevelop(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Repo, path))!);
            File.WriteAllText(Path.Combine(Repo, path), "moved\n");
            Git(Repo, "add", "-A");
            Git(Repo, "commit", "-qm", "chore: develop moved");
        }

        public string Tip(string reference) => Git(Repo, "rev-parse", reference).Trim();

        public bool IsAncestor(string ancestor, string tip)
            => Run(Repo, "merge-base", "--is-ancestor", ancestor, tip).Code == 0;

        /// <summary>Records a green merge-window run on <paramref name="tip"/> (develop when null).</summary>
        public string CompleteWindowRun() { CompleteWindowRun(Tip("develop"), "window-before-train"); return Tip("develop"); }

        public PostMergeProjectState CompleteWindowRun(string tip, string id)
        {
            var started = Now.AddMinutes(Runs.Read(ProjectId).Runs.Count);
            var running = new PostMergeRunRecord(id, "Fixture", "window", tip, null, started, started, 1,
                ["dotnet test"], [], "running", started, null);
            Assert.NotNull(Runs.Record(ProjectId, running));
            return Runs.Record(ProjectId, running with
            {
                Verdicts = [new PostMergeCommandVerdict("dotnet test", 0, false)],
                Status = "green",
                FinishedAtUtc = started.AddMinutes(5),
            })!;
        }
    }

    private sealed class RecordingGate : IBuildTestGateRunner
    {
        public List<BuildTestGateRequest> Requests { get; } = [];
        public bool OmitBackendGuardResult { get; set; }
        /// <summary>When set, the result of every request instead of a green compile.</summary>
        public Func<BuildTestGateRequest, BuildTestGateResult>? Respond { get; set; }

        public Task<BuildTestGateResult> RunAsync(BuildTestGateRequest request, IReadOnlyList<string>? changedFiles,
            BuildProfile? profile, PostStepMode mode, TimeSpan timeout, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request);
            if (Respond is { } respond) return Task.FromResult(respond(request));
            return Task.FromResult(new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 10, string.Empty,
                "compile passed", true, false)
            {
                ExpectedSha = request.ExpectedSha,
                TestedSha = request.ExpectedSha,
                ToolchainIdentity = "fixture-toolchain",
                BackendGuards = request.BackendGuardTree is { } tree && !OmitBackendGuardResult
                    ? new(tree, IntegrationBackendGuardCheck.Filter, "fixture-toolchain", "train", 5,
                        new GateTestCounts(11, 11, 0, 0),
                        [typeof(CliInvocationCentralizationGuardTests).FullName!, typeof(WikiPathCentralizationGuardTests).FullName!],
                        [], true) : null,
            });
        }
    }

    private static string Git(string cwd, params string[] args)
    {
        var result = Run(cwd, args);
        Assert.True(result.Code == 0, $"git {string.Join(' ', args)} failed: {result.Err}");
        return result.Out;
    }

    private static (string Out, string Err, int Code) Run(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (output, error, process.ExitCode);
    }
}
