using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The stale-branch sweep against a real bare remote with a seeded mixed
/// history (AGT-2794 requirement 6). A <c>post-receive</c> hook on the bare
/// remote records one line per push, which is how "report-only never deletes"
/// and "bulk deletions run in batches of at most 100 refs per push" are proven
/// against git itself rather than against a mock.
/// </summary>
[Trait("Category", "MachineBound")]
public sealed class BranchSweepServiceBareRemoteTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-14T12:00:00Z");
    private const string Project = "Demo";

    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(), "branch-sweep-" + Guid.NewGuid().ToString("N"));

    public BranchSweepServiceBareRemoteTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch { /* best-effort */ }
    }

    [Fact]
    public void ClassifiesEveryNamespaceIncludingOrphansAndProtectedRefs()
    {
        var fixture = Seed();

        var report = fixture.Sweep.Plan(Project);

        Assert.Null(report.Error);
        Assert.Null(report.AuthorityUnavailableReason);
        var byRef = report.Candidates.ToDictionary(candidate => candidate.Ref, StringComparer.Ordinal);

        // Merged and aged: the ordinary reclaim.
        Assert.True(byRef["task/DEM-1"].Eligible);
        Assert.Equal(nameof(BranchRetentionDecision.Delete), byRef["task/DEM-1"].Decision);
        Assert.Equal("DEM-1", byRef["task/DEM-1"].TaskKey);

        // Unmerged with a live card: never a candidate, however old.
        Assert.False(byRef["task/DEM-2"].Eligible);
        Assert.Equal(TaskStates.Progress, byRef["task/DEM-2"].TaskState);

        // Archived without integration, and a ref whose card no longer exists:
        // the two cases the event-driven path can never reach.
        Assert.True(byRef["task/DEM-3"].Eligible);
        Assert.Equal(nameof(BranchRetentionDecision.AbandonedRefAged), byRef["task/DEM-3"].Decision);
        Assert.True(byRef["task/DEM-9"].Eligible);
        Assert.Null(byRef["task/DEM-9"].TaskState);

        // The orphan proof inside its abandoned window is kept.
        Assert.True(byRef["agent-studio/results/attempt-1/fence-1/aaa"].Eligible);
        Assert.False(byRef["agent-studio/results/attempt-2/fence-1/bbb"].Eligible);

        // Fresh quarantine ref is inside its 30-day window.
        Assert.False(byRef["agent-studio/quarantine/runner-1/DEM-3/attempt-1/fence-1/ccc"].Eligible);

        // Protected and unmanaged refs are reported but never candidates.
        foreach (var reference in new[] { "main", "develop", "release/1.0", "v1.0.0", "feature/experiment" })
        {
            Assert.False(byRef[reference].Eligible);
            Assert.Equal(nameof(BranchRetentionDecision.UnsupportedNamespace), byRef[reference].Decision);
        }
        Assert.Equal(BranchSweepClasses.Unmanaged, byRef["feature/experiment"].Class);
        Assert.DoesNotContain("HEAD", byRef.Keys);

        // Aggregate = sum of the visible children.
        Assert.Equal(report.Candidates.Count, report.Totals.Sum(totals => totals.Total));
        Assert.Equal(report.Candidates.Count, report.AgeHistogram.Sum(bucket => bucket.Refs));
    }

    [Fact]
    public void ReportOnlyModeWritesAReportAndNeverPushesADelete()
    {
        var fixture = Seed();
        var before = RemoteBranches(fixture.Bare);
        ResetPushLog(fixture.Bare);

        var report = fixture.Sweep.Run(Project);

        Assert.Equal(BranchSweepModes.ReportOnly, report.Mode);
        Assert.True(report.EligibleCount > 0, "the fixture must offer something to reclaim");
        Assert.Equal(0, report.DeletedCount);
        Assert.Empty(report.Deletions);
        Assert.Equal(report.RefsBefore, report.RefsAfter);
        // The hard assertion: git received no push at all in report-only mode.
        Assert.Empty(PushLog(fixture.Bare));
        Assert.Equal(before, RemoteBranches(fixture.Bare));

        var directory = Path.Combine(_tempDir, "workspace", "reports", "branch-sweep", Project);
        var stamp = BranchSweepReportBuilder.Stamp(report.StartedAtUtc);
        Assert.True(File.Exists(Path.Combine(directory, stamp + ".json")));
        var markdown = File.ReadAllText(Path.Combine(directory, stamp + ".md"));
        Assert.Contains("Mode: `report-only`", markdown, StringComparison.Ordinal);
        Assert.Contains("## Refs by class", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void ReclaimModeDeletesExactlyWhatThePolicyAllows()
    {
        var fixture = Seed();
        fixture.Settings.SetBranchSweep(Project, new BranchSweepSettings { Mode = BranchSweepModes.Reclaim });
        var expected = fixture.Sweep.Plan(Project).Candidates
            .Where(candidate => candidate.Eligible)
            .Select(candidate => candidate.Ref)
            .OrderBy(reference => reference, StringComparer.Ordinal)
            .ToList();
        ResetPushLog(fixture.Bare);

        var report = fixture.Sweep.Run(Project);

        Assert.Equal(BranchSweepModes.Reclaim, report.Mode);
        Assert.Equal(
            expected,
            report.Deletions.Where(d => d.Deleted).Select(d => d.Ref)
                .OrderBy(reference => reference, StringComparer.Ordinal).ToList());
        Assert.Equal(report.RefsBefore - expected.Count, report.RefsAfter);

        var remaining = RemoteBranches(fixture.Bare);
        Assert.DoesNotContain("task/DEM-1", remaining);
        Assert.DoesNotContain("task/DEM-3", remaining);
        Assert.Contains("task/DEM-2", remaining);
        Assert.Contains("main", remaining);
        Assert.Contains("develop", remaining);
        Assert.Contains("release/1.0", remaining);
        Assert.Contains("feature/experiment", remaining);

        // A second run finds nothing left to reclaim: the sweep is idempotent.
        var second = fixture.Sweep.Run(Project);
        Assert.Equal(0, second.DeletedCount);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("execute")]
    public async Task CancelledOperatorRequestFinishesEveryBatchAndRefusesConcurrentSweeps(string operation)
    {
        var logger = new SweepLogger();
        var fixture = Seed(logger: logger);
        var completed = SeedCard(Path.Combine(_tempDir, "workspace"), TaskStates.Completed, "complete", "DEM-5");
        const string latest = "agent-studio/results/attempt-2/fence-1/bbb";
        Assert.True(ContinuationBaseStore.Save(completed, new ContinuationBaseRecord(
            "refs/heads/" + latest, TipSha(fixture.Repo, "origin/" + latest), "continuation", "attempt-2", Now.UtcDateTime)));
        var main = TipSha(fixture.Repo, "origin/main");
        RunGit(fixture.Repo, ["push", "-q", "origin", .. Enumerable.Range(1, GitService.MaxRefsPerDeletePush + 1)
            .Select(index => $"{main}:refs/heads/task/BULK-{index}")]);
        var plan = fixture.Sweep.Plan(Project);
        Assert.Null(plan.Error);
        var items = plan.Candidates.Where(candidate => candidate.Eligible)
            .Select(candidate => new BranchSweepExecutionItem(candidate.Ref, candidate.TipSha)).ToArray();
        Assert.True(items.Length > GitService.MaxRefsPerDeletePush);
        ResetPushLog(fixture.Bare);

        var secondBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var requestCancellation = new CancellationTokenSource();
        var timeout = TimeSpan.FromSeconds(60);
        var reads = 0;
        fixture.IntegrationStatus.TestStatusOverride = card =>
        {
            // Classification, first batch, then the second batch's authority recheck.
            if (card.Key == "DEM-5" && Interlocked.Increment(ref reads) == 3)
            {
                secondBatch.TrySetResult();
                if (!release.Wait(timeout)) throw new TimeoutException("The test did not release the second batch.");
            }
            return null;
        };

        var store = new BranchSweepReportStore(fixture.Configuration, NullLogger<BranchSweepReportStore>.Instance);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(fixture.Sweep);
        builder.Services.AddSingleton(store);
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (!context.Request.Headers.ContainsKey("X-Test-First-Sweep"))
            {
                await next();
                return;
            }
            using var registration = context.RequestAborted.Register(() => aborted.TrySetResult());
            try { await next(); }
            finally { finished.TrySetResult(); }
        });
        app.MapBranchSweepEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        const string route = "/api/git/branch-sweep/";
        using var request = new HttpRequestMessage(HttpMethod.Post, route + $"{operation}?project={Project}&mode=reclaim");
        request.Headers.Add("X-Test-First-Sweep", "true");
        if (operation == "execute") request.Content = JsonContent.Create(new BranchSweepExecuteRequest(items));
        var running = client.SendAsync(request, requestCancellation.Token);

        try
        {
            await secondBatch.Task.WaitAsync(timeout);
            Assert.Equal([GitService.MaxRefsPerDeletePush], PushLog(fixture.Bare));
            requestCancellation.Cancel();
            await aborted.Task.WaitAsync(timeout);

            using var competingRun = await client.PostAsync(route + $"run?project={Project.ToUpperInvariant()}&mode=reclaim", null);
            using var competingExecute = await client.PostAsJsonAsync(route + $"execute?project={Project}", new BranchSweepExecuteRequest(items));
            foreach (var response in new[] { competingRun, competingExecute })
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Contains("already running", body.RootElement.GetProperty("error").GetString());
            }
            Assert.Null(store.Latest(Project));
            Assert.Equal([GitService.MaxRefsPerDeletePush], PushLog(fixture.Bare));
        }
        finally
        {
            release.Set();
            await finished.Task.WaitAsync(timeout);
        }
        // TestServer can defer completion of the cancelled client task until
        // the application has returned from its request handler.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(timeout));

        var report = await client.GetFromJsonAsync<BranchSweepReport>(route + $"latest?project={Project}");
        Assert.NotNull(report);
        Assert.Null(report.Error);
        Assert.Equal(items.Length, report.DeletedCount);
        Assert.Equal(items.Select(item => item.Ref).Order(), report.Deletions.Where(action => action.Deleted).Select(action => action.Ref).Order());
        Assert.Equal(items.Length, PushLog(fixture.Bare).Sum());
        Assert.Empty(RemoteBranches(fixture.Bare).Intersect(items.Select(item => item.Ref)));
        Assert.True(logger.Completed);
        Assert.Single(Directory.GetFiles(store.DirectoryFor(Project)!, "*.md"));

        // The guard is released after publication, so a later request can run.
        using var retry = await client.PostAsync(route + $"run?project={Project}&mode=report-only", null);
        retry.EnsureSuccessStatusCode();
    }

    [Fact]
    public void OriginRefreshReportsThePackedRefsTemporaryFileAndItsAge()
    {
        var fixture = Seed();
        RunGit(fixture.Repo, "pack-refs", "--all");
        RunGit(fixture.Bare, "update-ref", "-d", "refs/heads/task/DEM-1");
        var path = Path.Combine(fixture.Repo, ".git", "packed-refs.new");
        File.WriteAllText(path, "interrupted rewrite");
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime.AddMinutes(-7));

        var report = fixture.Sweep.Plan(Project);

        Assert.Contains("Origin refresh failed", report.Error);
        Assert.Contains(path, report.Error);
        Assert.Contains("age 7m", report.Error);
        Assert.True(File.Exists(path));
    }

    [Theory]
    [InlineData("run")]
    [InlineData("execute")]
    public async Task ReportWriteFailureReturnsAnErrorAfterDeletionAndAllowsAnotherSweep(string operation)
    {
        var logger = new SweepLogger();
        var fixture = Seed(logger: logger);
        var items = fixture.Sweep.Plan(Project).Candidates.Where(candidate => candidate.Eligible)
            .Select(candidate => new BranchSweepExecutionItem(candidate.Ref, candidate.TipSha)).ToArray();
        Assert.NotEmpty(items);
        var reports = Path.Combine(_tempDir, "workspace", "reports");
        File.WriteAllText(reports, "Blocks report directory creation");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(fixture.Sweep);
        await using var app = builder.Build();
        app.MapBranchSweepEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        const string route = "/api/git/branch-sweep/";
        var url = route + $"{operation}?project={Project}&mode=reclaim";
        using var response = operation == "execute"
            ? await client.PostAsJsonAsync(url, new BranchSweepExecuteRequest(items))
            : await client.PostAsync(url, null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = body.RootElement.GetProperty("error").GetString();
        Assert.Contains("report could not be written", error);
        Assert.Contains($"{items.Length} refs were deleted", error);
        if (operation == "execute")
            Assert.Equal(items.Length, body.RootElement.GetProperty("deletedCount").GetInt32());
        Assert.Empty(RemoteBranches(fixture.Bare).Intersect(items.Select(item => item.Ref)));
        Assert.True(logger.Completed);
        Assert.False(logger.ReportPersisted);
        Assert.Equal(error, logger.Error);

        File.Delete(reports);
        using var retry = await client.PostAsync(route + $"run?project={Project}&mode=report-only", null);
        retry.EnsureSuccessStatusCode();
        Assert.True(logger.ReportPersisted);
        Assert.Null(logger.Error);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(" ", false)]
    [InlineData(null, true)]
    public async Task MalformedConfirmedSelectionIsRejectedBeforeOriginRefresh(string? reference, bool missingItem)
    {
        var fixture = Seed();
        RunGit(fixture.Bare, "update-ref", "-d", "refs/heads/task/DEM-1");
        var before = TipSha(fixture.Repo, "origin/task/DEM-1");
        var malformed = missingItem ? null! : new BranchSweepExecutionItem(reference!, "");
        var request = new BranchSweepExecuteRequest([new("task/DEM-1", before), malformed]);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(fixture.Sweep);
        await using var app = builder.Build();
        app.MapBranchSweepEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync($"/api/git/branch-sweep/execute?project={Project}", request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Every sweep selection item must name a ref", await response.Content.ReadAsStringAsync());
        Assert.Equal(before, TipSha(fixture.Repo, "origin/task/DEM-1"));
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "workspace", "reports")));
    }

    [Fact]
    public void ExecuteDeletesOnlyTheConfirmedSubsetAndRejectsIneligibleRefs()
    {
        var fixture = Seed();

        var result = fixture.Sweep.Execute(Project, new BranchSweepExecuteRequest(
        [
            new BranchSweepExecutionItem("task/DEM-1", TipSha(fixture.Repo, "origin/task/DEM-1")),
            // Unmerged ref of a live card: the policy keeps it even though the
            // operator asked for it.
            new BranchSweepExecutionItem("task/DEM-2", TipSha(fixture.Repo, "origin/task/DEM-2")),
            // Protected ref, hand-crafted into the request.
            new BranchSweepExecutionItem("main", TipSha(fixture.Repo, "origin/main")),
            // Eligible ref, but the operator's tip is stale.
            new BranchSweepExecutionItem("task/DEM-3", "0000000000000000000000000000000000000000"),
        ]));

        Assert.True(result.IsRepo);
        Assert.Equal(1, result.DeletedCount);
        Assert.Equal(3, result.KeptCount);
        Assert.Contains(result.Actions, action => action.Ref == "task/DEM-1" && action.Deleted);
        Assert.Contains(result.Actions, action =>
            action.Ref == "task/DEM-3" && !action.Deleted
            && action.Reason.Contains("Tip changed", StringComparison.Ordinal));

        var remaining = RemoteBranches(fixture.Bare);
        Assert.DoesNotContain("task/DEM-1", remaining);
        Assert.Contains("task/DEM-2", remaining);
        Assert.Contains("task/DEM-3", remaining);
        Assert.Contains("main", remaining);
    }

    [Fact]
    public void DeletionRejectedByOnePushDestinationStaysRejectedAfterAnotherAccepts()
    {
        var fixture = Seed();
        const string branch = "task/DEM-1";
        var tip = TipSha(fixture.Repo, "origin/" + branch);
        var mirror = Path.Combine(_tempDir, "mirror.git");
        RunGit(_tempDir, "clone", "-q", "--bare", fixture.Bare, mirror);
        RunGit(fixture.Bare, "config", "receive.denyDeletes", "true");
        RunGit(fixture.Repo, "remote", "set-url", "--add", "--push", "origin", fixture.Bare);
        RunGit(fixture.Repo, "remote", "set-url", "--add", "--push", "origin", mirror);

        var outcome = Assert.Single(fixture.Git.DeleteRemoteBranchesAtTip(fixture.Repo, [(branch, tip)]));

        Assert.Contains(branch, RemoteBranches(fixture.Bare));
        Assert.DoesNotContain(branch, RemoteBranches(mirror));
        Assert.False(outcome.Deleted);
        Assert.Contains("rejected", outcome.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BulkDeletionsGoOutInBatchesOfAtMostOneHundredRefsPerPush()
    {
        var fixture = Seed();
        var head = TipSha(fixture.Repo, "origin/main");
        var refs = Enumerable.Range(1, 150)
            .Select(index => ($"task/BULK-{index}", head))
            .ToList();
        var createArgs = new List<string> { "push", "-q", "origin" };
        createArgs.AddRange(refs.Select(reference => $"{head}:refs/heads/{reference.Item1}"));
        RunGit(fixture.Repo, [.. createArgs]);
        RunGit(fixture.Repo, "fetch", "-q", "--prune", "origin");
        ResetPushLog(fixture.Bare);

        var outcomes = fixture.Git.DeleteRemoteBranchesAtTip(fixture.Repo, refs);

        Assert.Equal(150, outcomes.Count);
        Assert.All(outcomes, outcome => Assert.True(outcome.Deleted, outcome.Error));
        var pushes = PushLog(fixture.Bare);
        Assert.Equal(2, pushes.Count);
        Assert.All(pushes, count => Assert.True(count <= GitService.MaxRefsPerDeletePush, $"{count} refs in one push"));
        Assert.Equal(150, pushes.Sum());
        Assert.DoesNotContain("task/BULK-1", RemoteBranches(fixture.Bare));
    }

    [Fact]
    public void ProjectWindowOverrideChangesWhatTheSweepOffers()
    {
        var fixture = Seed();
        const string quarantine = "agent-studio/quarantine/runner-1/DEM-3/attempt-1/fence-1/ccc";

        Assert.False(Candidate(fixture, quarantine).Eligible);

        fixture.Settings.SetBranchSweep(Project, new BranchSweepSettings
        {
            Mode = BranchSweepModes.ReportOnly,
            QuarantineRetentionDays = 1,
        });

        Assert.True(Candidate(fixture, quarantine).Eligible);
    }

    [Theory]
    [InlineData("develop")]
    [InlineData("main")]
    [InlineData("integration")]
    public void PlanUsesTheProjectIntegrationLineAndRequiresBothLinesForTaskRefsWhenDevelopExists(string integration)
    {
        var fixture = Seed(hasDevelop: integration != "main");
        const string result = "agent-studio/results/run-integrated/fence-1/result";
        const string task = "task/DEM-10";
        Branch(fixture.Repo, result, "integrated-result.txt", Now.AddDays(-20));
        Branch(fixture.Repo, task, "integrated-task.txt", Now.AddDays(-20));
        if (integration == "integration")
        {
            RunGit(fixture.Repo, "checkout", "-q", "-b", integration);
            fixture.Settings.SetIntegrationBranch(Project, integration);
        }
        else
        {
            RunGit(fixture.Repo, "checkout", "-q", integration);
        }
        Merge(fixture.Repo, result, Now.AddDays(-19));
        Merge(fixture.Repo, task, Now.AddDays(-19));
        RunGit(fixture.Repo, "push", "-q", "origin", integration);
        RunGit(fixture.Repo, "checkout", "-q", "main");
        var workspace = Path.Combine(_tempDir, "workspace");
        SeedCard(workspace, TaskStates.Completed, "integrated", "DEM-11");
        SeedArchivedRuns(workspace, [(result, "run-integrated", "DEM-11", TipSha(fixture.Repo, "origin/" + result), 20)]);

        var report = fixture.Sweep.Plan(Project);

        Assert.Null(report.Error);
        var eligible = new List<string>
        {
            "agent-studio/results/attempt-1/fence-1/aaa", result, "task/DEM-1", "task/DEM-3", "task/DEM-9",
        };
        if (integration == "main") eligible.Add(task);
        Assert.Equal(eligible.OrderBy(reference => reference, StringComparer.Ordinal),
            report.Candidates.Where(candidate => candidate.Eligible).Select(candidate => candidate.Ref));
        var integrated = Assert.Single(report.Candidates, candidate => candidate.Ref == result);
        Assert.Equal("DEM-11", integrated.TaskKey);
        Assert.Equal(TaskStates.Completed, integrated.TaskState);
        Assert.Equal(integration == "main", integrated.ContainedInMain);
        Assert.Equal(integration == "develop", integrated.ContainedInDevelop);
        if (integration != "main")
        {
            var legacy = fixture.Retention.RunRepository(Project, fixture.Repo, Now, 7, dryRun: true);
            Assert.Equal(BranchRetentionDecision.TaskRefReferenced,
                Assert.Single(legacy.Actions, action => action.Branch == result).Decision);
        }
    }

    [Fact]
    public void PlanMapsArchivedAttemptsAndKeepsOnlyTheLatestPendingDeliveryOfACompletedCard()
    {
        var fixture = Seed();
        var workspace = Path.Combine(_tempDir, "workspace");
        var completed = SeedCard(workspace, TaskStates.Completed, "complete", "DEM-5");
        SeedCard(workspace, TaskStates.Completed, "no-integration", "DEM-6", requiresIntegration: false);
        SeedCard(workspace, TaskStates.HumanReview, "human-review", "DEM-8");
        const string old = "agent-studio/results/run-old/fence-1/old";
        const string young = "agent-studio/results/run-young/fence-1/young";
        const string latest = "agent-studio/results/run-latest/fence-1/latest";
        const string noIntegration = "agent-studio/results/run-not-required/fence-1/none";
        const string human = "agent-studio/results/run-human/fence-1/human";
        const string previousHuman = "agent-studio/results/run-human/fence-1/previous";
        const string archived = "agent-studio/results/run-archived/fence-1/archive";
        const string orphan = "agent-studio/results/run-orphan/fence-1/orphan";
        const string missingCard = "agent-studio/results/run-missing-card/fence-1/orphan";
        var attempts = new[]
        {
            (old, "run-old", "DEM-5", 70),
            (young, "run-young", "DEM-5", 20),
            (latest, "run-latest", "DEM-5", 40),
            (noIntegration, "run-not-required", "DEM-6", 40),
            (human, "run-human", "DEM-8", 100),
            (archived, "run-archived", "DEM-3", 40),
            (missingCard, "run-missing-card", "DEM-99", 95),
        };
        foreach (var (reference, id, _, age) in attempts)
            Branch(fixture.Repo, reference, id + ".txt", Now.AddDays(-age));
        Branch(fixture.Repo, previousHuman, "previous-human-result.txt", Now.AddDays(-101));
        Branch(fixture.Repo, orphan, "orphan.txt", Now.AddDays(-95));

        SeedArchivedRuns(workspace, attempts.Select(item => (
            item.Item1, item.Item2, item.Item3, TipSha(fixture.Repo, "origin/" + item.Item1), item.Item4)));
        // A continuation takes precedence over the newest indexed result (young).
        var latestSha = TipSha(fixture.Repo, "origin/" + latest);
        Assert.True(ContinuationBaseStore.Save(completed, new ContinuationBaseRecord(
            "refs/heads/" + latest, latestSha, "continuation", "run-latest", Now.UtcDateTime)));
        ReviewSubjectStore.Write(completed, new ReviewSubjectRecord
        {
            TaskKey = "DEM-5",
            RunAttemptId = "run-old",
            AttemptChainId = "run-old",
            ResultSha = TipSha(fixture.Repo, "origin/" + old),
            ImmutableResultRef = "refs/heads/" + old,
        });

        var report = fixture.Sweep.Run(Project);

        Assert.Equal(30, report.Windows.ResultDays);
        Assert.Empty(report.Deletions);
        var byRef = report.Candidates.ToDictionary(candidate => candidate.Ref);
        Assert.Equal("DEM-5", byRef[old].TaskKey);
        Assert.Equal(TaskStates.Completed, byRef[old].TaskState);
        Assert.Equal(nameof(BranchRetentionDecision.ResultRefAged), byRef[old].Decision);
        Assert.Equal(nameof(BranchRetentionDecision.ResultRefTooYoung), byRef[young].Decision);
        Assert.Equal(nameof(BranchRetentionDecision.ResultRefPending), byRef[latest].Decision);
        Assert.Equal(nameof(BranchRetentionDecision.ResultRefAged), byRef[noIntegration].Decision);
        Assert.Equal(nameof(BranchRetentionDecision.TaskRefReferenced), byRef[human].Decision);
        Assert.Equal(nameof(BranchRetentionDecision.ResultRefTaskNotTerminal), byRef[previousHuman].Decision);
        Assert.Equal(TaskStates.HumanReview, byRef[previousHuman].TaskState);
        Assert.Equal(nameof(BranchRetentionDecision.ResultRefAged), byRef[archived].Decision);
        Assert.Equal(TaskStates.Archive, byRef[archived].TaskState);
        Assert.Equal(nameof(BranchRetentionDecision.OrphanResultRefAged), byRef[orphan].Decision);
        Assert.Null(byRef[orphan].TaskKey);
        Assert.Equal(nameof(BranchRetentionDecision.OrphanResultRefAged), byRef[missingCard].Decision);
        Assert.Equal("DEM-99", byRef[missingCard].TaskKey);
        Assert.Null(byRef[missingCard].TaskState);
        Assert.Contains("DEM-99", byRef[missingCard].Reason, StringComparison.Ordinal);

        var result = fixture.Sweep.Execute(Project, new BranchSweepExecuteRequest(
            [new(old, byRef[old].TipSha), new(latest, latestSha)]));
        Assert.Equal(1, result.DeletedCount);
        Assert.Equal(1, result.KeptCount);
        Assert.Contains(latest, RemoteBranches(fixture.Bare));
        Assert.DoesNotContain(old, RemoteBranches(fixture.Bare));

        File.Delete(Path.Combine(completed, ContinuationBaseStore.FileName));
        Assert.Equal(nameof(BranchRetentionDecision.ResultRefPending), Candidate(fixture, young).Decision);
        Assert.Equal(nameof(BranchRetentionDecision.ResultRefAged), Candidate(fixture, latest).Decision);
    }

    [Theory]
    [InlineData("renew-run", true)]
    [InlineData("renew-review", true)]
    [InlineData("log-receipt", true)]
    [InlineData("lease-run", false)]
    [InlineData("pending-review", false)]
    public void SweepChecksAuthorityAcrossCompletedCardIntegrationRead(string write, bool available)
    {
        var fixture = Seed();
        var workspace = Path.Combine(_tempDir, "workspace");
        var completed = SeedCard(workspace, TaskStates.Completed, "complete", "DEM-5");
        const string latest = "agent-studio/results/attempt-2/fence-1/bbb";
        var latestSha = TipSha(fixture.Repo, "origin/" + latest);
        Assert.True(ContinuationBaseStore.Save(completed, new ContinuationBaseRecord(
            "refs/heads/" + latest, latestSha, "continuation", "attempt-2", Now.UtcDateTime)));
        var run = fixture.Attempts.AcquireRun("DEM-7", Project, null, "runner", "host", 60, "run").RunAttempt!;
        var settled = fixture.Attempts.AcquireRun("DEM-8", Project, null, "runner", "host", 60, "review-run").RunAttempt!;
        Assert.True(fixture.Attempts.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(settled.AttemptId, settled.LastFence, settled.AuthorityEpoch, "settle"),
            Outcome = "done",
            ResultSha = latestSha,
        }).Accepted);
        CreateReviewAttemptRequest ReviewRequest() => new(
            "DEM-8", Project, latestSha, settled.AttemptId, "requirements", "policy", [], "review",
            ResultRef: "refs/heads/" + latest);
        ReviewAttemptDto? review = null;
        if (write == "renew-review")
        {
            var pending = fixture.Attempts.CreateReviewAttempt(ReviewRequest()).ReviewAttempt!;
            review = fixture.Attempts.ClaimReview(pending.AttemptId, "reviewer", "host", 60, "claim").ReviewAttempt!;
        }
        var before = fixture.Attempts.ReadBoardAuthoritySnapshot();
        var invoked = false;
        fixture.IntegrationStatus.TestStatusOverride = card =>
        {
            if (card.Key != "DEM-5" || invoked) return null;
            invoked = true;
            var runWrite = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "during-sweep");
            var result = write switch
            {
                "renew-run" => fixture.Attempts.RenewRun(runWrite, "runner", 120),
                "renew-review" => fixture.Attempts.RenewReview(new AttemptWriteReference(
                    review!.AttemptId, review.LastFence, review.AuthorityEpoch, "during-sweep"), "reviewer", 120),
                "log-receipt" => fixture.Attempts.ExecuteRunWrite(runWrite, "log", "DEM-7", static () => { },
                    branchRetentionFactsUnchanged: true),
                "lease-run" => fixture.Attempts.AcquireRun("DEM-9", Project, null, "runner", "host", 60, "new-run"),
                "pending-review" => fixture.Attempts.CreateReviewAttempt(ReviewRequest()),
                _ => throw new ArgumentOutOfRangeException(nameof(write)),
            };
            Assert.Equal(AttemptWriteStatus.Accepted, result.Status);
            return null;
        };

        var plan = fixture.Sweep.Plan(Project);

        Assert.True(invoked);
        Assert.NotSame(before, fixture.Attempts.ReadBoardAuthoritySnapshot());
        var candidate = Assert.Single(plan.Candidates, item => item.Ref == "task/DEM-1");
        Assert.Equal(available ? nameof(BranchRetentionDecision.Delete) : nameof(BranchRetentionDecision.AuthorityUnavailable),
            candidate.Decision);
        Assert.Equal(available, candidate.Eligible);
        Assert.Equal(available ? null : "Board snapshot changed during collection.", plan.AuthorityUnavailableReason);
    }

    [Fact]
    public void PlanNamesCardFolderLostAfterTheCardIndexRead()
    {
        Action? remove = null;
        var fixture = Seed(() =>
        {
            remove?.Invoke();
            return Now.UtcDateTime;
        });
        fixture.Attempts.WarmArchiveIndex();
        var folder = Path.Combine(_tempDir, "workspace", "projects", Project, TaskStates.Progress, "two");
        remove = () =>
        {
            remove = null;
            Directory.Delete(folder, recursive: true);
        };

        var plan = fixture.Sweep.Plan(Project);

        Assert.Equal("Missing card folder for DEM-2.", plan.AuthorityUnavailableReason);
        Assert.Equal(nameof(BranchRetentionDecision.AuthorityUnavailable),
            Assert.Single(plan.Candidates, candidate => candidate.Ref == "task/DEM-1").Decision);
    }

    [Fact]
    public void PlanNamesPendingReviewWithUnreadableSubject()
    {
        var fixture = Seed();
        var run = fixture.Attempts.AcquireRun("DEM-8", Project, null, "runner", "host", 60, "run").RunAttempt!;
        Assert.True(fixture.Attempts.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "settle"),
            Outcome = "done",
            ResultSha = "invalid-sha",
        }).Accepted);
        var review = fixture.Attempts.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "DEM-8", Project, "invalid-sha", run.AttemptId, "requirements", "policy", [], "review")).ReviewAttempt!;
        Assert.NotNull(review);

        var plan = fixture.Sweep.Plan(Project);

        Assert.Equal($"Unreadable pending-review subject for attempt {review.AttemptId}.", plan.AuthorityUnavailableReason);
        Assert.Equal(nameof(BranchRetentionDecision.AuthorityUnavailable),
            Assert.Single(plan.Candidates, candidate => candidate.Ref == "task/DEM-1").Decision);
    }

    [Fact]
    public void ReclaimReportNamesCardIndexChangeDuringDeletionRecheck()
    {
        var fixture = Seed();
        var workspace = Path.Combine(_tempDir, "workspace");
        var completed = SeedCard(workspace, TaskStates.Completed, "complete", "DEM-5");
        const string latest = "agent-studio/results/attempt-2/fence-1/bbb";
        Assert.True(ContinuationBaseStore.Save(completed, new ContinuationBaseRecord(
            "refs/heads/" + latest, TipSha(fixture.Repo, "origin/" + latest), "continuation", "attempt-2", Now.UtcDateTime)));
        var reads = 0;
        fixture.IntegrationStatus.TestStatusOverride = card =>
        {
            if (card.Key == "DEM-5" && ++reads == 2)
                File.AppendAllText(Path.Combine(completed, "task.json"), " ");
            return null;
        };

        var report = fixture.Sweep.Run(Project, BranchSweepModes.Reclaim);

        Assert.Equal(2, reads);
        Assert.True(report.EligibleCount > 0);
        Assert.Equal(0, report.DeletedCount);
        Assert.StartsWith("Card index task.json differs for DEM-5:", report.AuthorityUnavailableReason);
        Assert.All(report.Deletions, deletion => Assert.False(deletion.Deleted));
        Assert.Contains("task/DEM-1", RemoteBranches(fixture.Bare));
    }

    [Fact]
    public void ExecuteKeepsAnAgedResultWhenItsCardReopensBetweenBatches()
    {
        var fixture = Seed();
        var workspace = Path.Combine(_tempDir, "workspace");
        var completed = SeedCard(workspace, TaskStates.Completed, "reopening", "DEM-5");
        const string result = "agent-studio/results/run-reopen/fence-1/old";
        const string latest = "agent-studio/results/run-reopen/fence-1/latest";
        Branch(fixture.Repo, result, "reopening-result.txt", Now.AddDays(-40));
        Branch(fixture.Repo, latest, "reopening-latest.txt", Now.AddDays(-20));
        var sha = TipSha(fixture.Repo, "origin/" + result);
        SeedArchivedRuns(workspace, [(latest, "run-reopen", "DEM-5", TipSha(fixture.Repo, "origin/" + latest), 20)]);
        var main = TipSha(fixture.Repo, "origin/main");
        var items = Enumerable.Range(1, GitService.MaxRefsPerDeletePush)
            .Select(index => new BranchSweepExecutionItem($"task/BULK-{index}", main)).ToArray();
        RunGit(fixture.Repo, ["push", "-q", "origin", .. items.Select(item => $"{item.TipSha}:refs/heads/{item.Ref}")]);

        var reopened = SeedCard(workspace, TaskStates.HumanReview, "reopening", "DEM-5");
        var prepared = Path.Combine(_tempDir, "prepared-card");
        var retired = Path.Combine(_tempDir, "previous-card");
        Directory.Move(reopened, prepared);
        InstallPushHook(fixture.Bare,
            $"if [ -d '{prepared}' ]; then mv '{completed}' '{retired}' && mv '{prepared}' '{reopened}'; fi\n");

        var outcome = fixture.Sweep.Execute(Project, new BranchSweepExecuteRequest([.. items, new(result, sha)]));

        Assert.Equal(items.Length, outcome.DeletedCount);
        var kept = Assert.Single(outcome.Actions, action => !action.Deleted);
        Assert.Equal(result, kept.Ref);
        Assert.Equal(sha, kept.TipSha);
        Assert.Contains($"DEM-5 ({TaskStates.HumanReview})", kept.Reason, StringComparison.Ordinal);
        Assert.Contains(result, RemoteBranches(fixture.Bare));
    }

    [Theory]
    [InlineData(BranchRetentionDecision.CurrentAttemptRef)]
    [InlineData(BranchRetentionDecision.ActiveReviewRef, "pending")]
    [InlineData(BranchRetentionDecision.ActiveReviewRef, "leased")]
    [InlineData(BranchRetentionDecision.ActiveReviewRef, "retry")]
    [InlineData(BranchRetentionDecision.CheckedOut)]
    [InlineData(BranchRetentionDecision.AuthorityUnavailable)]
    public void CompletedResultRefsStillHonorLiveProtections(BranchRetentionDecision expected, string? reviewState = null)
    {
        var fixture = Seed();
        var workspace = Path.Combine(_tempDir, "workspace");
        SeedCard(workspace, TaskStates.Completed, "complete", "DEM-5");
        var run = fixture.Attempts.AcquireRun("DEM-5", Project, null, "runner-1", "host", 60, "run").RunAttempt!;
        var result = $"agent-studio/results/{run.AttemptId}/fence-1/protected";
        Branch(fixture.Repo, result, "protected-result.txt", Now.AddDays(-400));
        var sha = TipSha(fixture.Repo, "origin/" + result);
        if (expected != BranchRetentionDecision.CurrentAttemptRef)
        {
            Assert.Equal(AttemptWriteStatus.Accepted, fixture.Attempts.SettleRun(new SettleRunAttemptRequest
            {
                Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "settle"),
                Outcome = "done",
                ResultSha = sha,
            }).Status);
        }
        if (reviewState is not null)
        {
            var review = fixture.Attempts.CreateReviewAttempt(new CreateReviewAttemptRequest(
                "DEM-5", Project, sha, run.AttemptId, "requirements", "policy", [], "review",
                ResultRef: "refs/heads/" + result));
            Assert.Equal(AttemptWriteStatus.Accepted, review.Status);
            if (reviewState is "leased" or "retry")
            {
                var claim = fixture.Attempts.ClaimReview(review.ReviewAttempt!.AttemptId, "reviewer", "host", 60, "claim");
                Assert.Equal(AttemptWriteStatus.Accepted, claim.Status);
                if (reviewState == "retry")
                {
                    var leased = claim.ReviewAttempt!;
                    Assert.True(fixture.Attempts.SettleReview(new SettleReviewAttemptRequest(
                        new AttemptWriteReference(leased.AttemptId, leased.LastFence, leased.AuthorityEpoch, "infra"),
                        sha, ReviewTerminalOutcome.InfrastructureFailure, "AspectTimeout")).Accepted);
                    Assert.True(fixture.Attempts.ScheduleReviewInfrastructureRetry(leased.AttemptId, "AspectTimeout").Accepted);
                }
            }
        }
        if (expected == BranchRetentionDecision.CheckedOut)
            RunGit(fixture.Repo, "worktree", "add", "-q", "-b", result, Path.Combine(_tempDir, "checked-out"), sha);
        if (expected == BranchRetentionDecision.AuthorityUnavailable)
            File.WriteAllText(Path.Combine(workspace, ".metadata", "attempt-authority.archive-broken.json"), "{");

        var report = fixture.Sweep.Run(Project, BranchSweepModes.Reclaim);

        var candidate = Assert.Single(report.Candidates, item => item.Ref == result);
        Assert.Equal("DEM-5", candidate.TaskKey);
        Assert.Equal(TaskStates.Completed, candidate.TaskState);
        Assert.Equal(expected.ToString(), candidate.Decision);
        Assert.Equal(expected == BranchRetentionDecision.AuthorityUnavailable
            ? $"Archive index incomplete: shard {Path.Combine(workspace, ".metadata", "attempt-authority.archive-broken.json")} is not indexed."
            : null, report.AuthorityUnavailableReason);
        Assert.False(candidate.Eligible);
        Assert.Contains(result, RemoteBranches(fixture.Bare));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanAndStoredReportExposeAuthorityReasonAndLog(bool unavailable)
    {
        var logger = new SweepLogger();
        var fixture = Seed(logger: logger);
        var workspace = Path.Combine(_tempDir, "workspace");
        if (unavailable)
        {
            var metadata = Path.Combine(workspace, ".metadata");
            Directory.CreateDirectory(metadata);
            File.WriteAllText(Path.Combine(metadata, "attempt-authority.archive-broken.json"), "{");
        }
        else
        {
            SeedArchivedRuns(workspace, [("agent-studio/results/attempt-1/fence-1/aaa", "attempt-1", "DEM-3",
                TipSha(fixture.Repo, "origin/agent-studio/results/attempt-1/fence-1/aaa"), 400)]);
            var shard = Directory.GetFiles(Path.Combine(workspace, ".metadata"), "attempt-authority.archive-*.json").Single();
            File.Copy(shard, shard + ".bak");
        }
        var expected = unavailable
            ? $"Archive index incomplete: shard {Path.Combine(workspace, ".metadata", "attempt-authority.archive-broken.json")} is not indexed."
            : null;
        var store = new BranchSweepReportStore(fixture.Configuration, NullLogger<BranchSweepReportStore>.Instance);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(fixture.Sweep);
        builder.Services.AddSingleton(store);
        await using var app = builder.Build();
        app.MapBranchSweepEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        const string route = "/api/git/branch-sweep/";

        using var plan = JsonDocument.Parse(await client.GetStringAsync(route + $"plan?project={Project}"));
        Assert.Equal(expected, plan.RootElement.GetProperty("authorityUnavailableReason").GetString());
        Assert.Null(store.Latest(Project));
        using var run = await client.PostAsync(route + $"run?project={Project}", null);
        run.EnsureSuccessStatusCode();
        using var latest = JsonDocument.Parse(await client.GetStringAsync(route + $"latest?project={Project}"));
        Assert.Equal(expected, latest.RootElement.GetProperty("authorityUnavailableReason").GetString());
        Assert.Equal(expected, store.Latest(Project)!.AuthorityUnavailableReason);
        Assert.Equal(expected, logger.AuthorityUnavailableReason);
        Assert.True(logger.Completed);
        var markdown = File.ReadAllText(Directory.GetFiles(store.DirectoryFor(Project)!, "*.md").Single());
        if (unavailable) Assert.Contains(expected!, markdown, StringComparison.Ordinal);
        else Assert.DoesNotContain("Authority unavailable", markdown, StringComparison.Ordinal);
    }

    private sealed class SweepLogger : ILogger<BranchSweepService>
    {
        public bool Completed { get; private set; }
        public bool ReportPersisted { get; private set; }
        public string? Error { get; private set; }
        public string? AuthorityUnavailableReason { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!formatter(state, exception).StartsWith("branch-sweep-complete", StringComparison.Ordinal)) return;
            var properties = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(state);
            AuthorityUnavailableReason = (string?)Assert.Single(properties,
                property => property.Key == "AuthorityUnavailableReason").Value;
            ReportPersisted = Assert.IsType<bool>(Assert.Single(properties, property => property.Key == "ReportPersisted").Value);
            Error = (string?)Assert.Single(properties, property => property.Key == "Error").Value;
            Completed = true;
        }
    }

    [Fact]
    public async Task SettingsEndpointReturnsDefaultAndPersistsResultDaysPerProject()
    {
        var fixture = Seed();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(fixture.Settings);
        builder.Services.AddSingleton(fixture.Sweep);
        await using var app = builder.Build();
        app.MapBranchSweepEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        const string route = "/api/git/branch-sweep/settings?project=";

        var original = await client.GetFromJsonAsync<BranchSweepSettingsResponse>(route + Project);
        Assert.Equal(30, original!.Windows.ResultDays);
        Assert.Equal(30, original.Defaults.ResultDays);

        using var changed = await client.PutAsJsonAsync(route + Project, new { mode = "report-only", resultDays = 0 });
        changed.EnsureSuccessStatusCode();
        Assert.Equal(1, (await changed.Content.ReadFromJsonAsync<BranchSweepSettingsResponse>())!.Windows.ResultDays);
        using var modeOnly = await client.PutAsJsonAsync(route + Project, new { mode = "report-only" });
        modeOnly.EnsureSuccessStatusCode();
        Assert.Equal(1, (await client.GetFromJsonAsync<BranchSweepSettingsResponse>(route + Project))!.Windows.ResultDays);
        Assert.Equal(30, (await client.GetFromJsonAsync<BranchSweepSettingsResponse>(route + "Other"))!.Windows.ResultDays);

        var reloaded = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, fixture.Configuration);
        Assert.Equal(1, reloaded.Get(Project).BranchSweep!.ResultDays);
        Assert.Equal(1, fixture.Sweep.Plan(Project).Windows.ResultDays);
    }

    [Fact]
    public void SalvageRefOfAnOpenCardStaysProtectedAfterItsAttemptMovedToTheArchive()
    {
        // The hot authority store keeps only recent terminal attempts. An
        // earlier attempt of a card that is still open lives in an archive
        // shard, and its salvage ref is still a recovery source.
        var fixture = Seed();
        const string salvage = "agent-studio/salvage/runner-1/DEM-2/attempt-0/fence-1/ddd";
        Branch(fixture.Repo, salvage, "salvage.txt", Now.AddDays(-400));
        RunGit(fixture.Repo, "fetch", "-q", "--prune", "origin");
        var metadata = Path.Combine(_tempDir, "workspace", ".metadata");
        Directory.CreateDirectory(metadata);
        var salvageSha = TipSha(fixture.Repo, "origin/" + salvage);
        File.WriteAllText(
            Path.Combine(metadata, $"attempt-authority.archive-{Now.AddDays(-30):yyyy-MM-dd-HH}.json"),
            System.Text.Json.JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                archivedAt = Now.AddDays(-30).UtcDateTime,
                runAttempts = new[]
                {
                    new
                    {
                        attemptId = "run-dem-2-salvaged",
                        taskKey = "DEM-2",
                        repositoryId = Project,
                        state = AttemptLifecycleState.Failed,
                        createdAt = Now.AddDays(-31).UtcDateTime,
                        terminalAt = Now.AddDays(-31).UtcDateTime,
                        resultEnvelope = new
                        {
                            repositoryId = Project,
                            sourceRunAttemptId = "run-dem-2-salvaged",
                            baseSha = salvageSha,
                            resultSha = salvageSha,
                            immutableRemoteRef = "refs/heads/" + salvage,
                            artifactManifestDigest = "manifest",
                        },
                    },
                },
                reviewAttempts = Array.Empty<object>(),
            }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));

        var candidate = Candidate(fixture, salvage);

        Assert.False(candidate.Eligible);
        Assert.Equal(nameof(BranchRetentionDecision.TaskRefReferenced), candidate.Decision);
    }

    [Fact]
    public void HostedRetentionPassKeepsOpenRecoveryRefsAndMainContainedReviewResult()
    {
        var fixture = Seed();
        const string salvage = "agent-studio/salvage/runner-1/DEM-2/attempt-0/fence-1/aaa";
        const string quarantine = "agent-studio/quarantine/runner-1/DEM-2/attempt-0/fence-1/aaa";
        const string result = "agent-studio/results/attempt-1/fence-1/aaa";
        const string terminal = "agent-studio/quarantine/runner-1/DEM-3/attempt-0/fence-1/aaa";
        Branch(fixture.Repo, salvage, "salvage.txt", Now.AddDays(-15));
        Branch(fixture.Repo, quarantine, "old-quarantine.txt", Now.AddDays(-31));
        Branch(fixture.Repo, terminal, "terminal-quarantine.txt", Now.AddDays(-31));
        var card = Path.Combine(_tempDir, "workspace", "projects", Project, TaskStates.Progress, "two");
        Assert.True(ContinuationBaseStore.Save(card, new ContinuationBaseRecord(
            "refs/heads/" + salvage, TipSha(fixture.Repo, "origin/" + salvage),
            "recovery", "attempt-0", Now.UtcDateTime)));
        ReviewSubjectStore.Write(card, new ReviewSubjectRecord
        {
            TaskKey = "DEM-2",
            RunAttemptId = "attempt-1",
            AttemptChainId = "attempt-1",
            ResultSha = TipSha(fixture.Repo, "origin/" + result),
            ImmutableResultRef = "refs/heads/" + result,
        });

        Assert.Equal(BranchSweepModes.ReportOnly, fixture.Sweep.ResolveMode(Project));
        var run = fixture.Retention.RunOnce();
        var report = Assert.Single(run.Projects);
        Assert.Null(report.Error);
        var remaining = RemoteBranches(fixture.Bare);
        Assert.Contains(salvage, remaining);
        Assert.Contains(quarantine, remaining);
        Assert.Contains(result, remaining);
        Assert.DoesNotContain(terminal, remaining);
        Assert.Contains(report.Actions, action => action.Branch == terminal && action.Deleted);
    }

    [Fact]
    public void HostedRetentionPassRechecksOwnershipWhenTheTipHasNotChanged()
    {
        var fixture = Seed();
        const string first = "agent-studio/quarantine/runner-1/DEM-0/attempt-0/fence-1/aaa";
        const string salvage = "agent-studio/salvage/runner-1/DEM-3/attempt-0/fence-1/aaa";
        Branch(fixture.Repo, first, "first-quarantine.txt", Now.AddDays(-31));
        Branch(fixture.Repo, salvage, "late-salvage.txt", Now.AddDays(-15));
        var tip = TipSha(fixture.Repo, "origin/" + salvage);
        var card = Path.Combine(_tempDir, "workspace", "projects", Project, TaskStates.Progress, "late");
        var prepared = Path.Combine(_tempDir, "prepared");
        Directory.CreateDirectory(prepared);
        File.WriteAllText(Path.Combine(prepared, "task.json"),
            $"{{\"id\":\"late\",\"title\":\"Late card\",\"key\":\"DEM-3\",\"state\":\"{TaskStates.Progress}\"}}");
        Assert.True(ContinuationBaseStore.Save(prepared, new ContinuationBaseRecord(
            "refs/heads/" + salvage, tip, "recovery", "attempt-0", Now.UtcDateTime)));
        InstallPushHook(fixture.Bare,
            $"while read old new ref; do\n" +
            $"  if [ \"$ref\" = 'refs/heads/{first}' ]; then mv '{prepared}' '{card}'; fi\n" +
            "done\n");

        var report = Assert.Single(fixture.Retention.RunOnce().Projects);

        Assert.Null(report.Error);
        Assert.Contains(report.Actions, action => action.Branch == first && action.Deleted);
        var kept = Assert.Single(report.Actions, action => action.Branch == salvage);
        Assert.Equal(tip, kept.TipSha);
        Assert.False(kept.Deleted);
        Assert.Contains(salvage, RemoteBranches(fixture.Bare));
    }

    [Fact]
    public void UnreadableReviewSubjectRetainsMainContainedResultInBothPasses()
    {
        var fixture = Seed();
        const string result = "agent-studio/results/attempt-1/fence-1/aaa";
        var card = Path.Combine(_tempDir, "workspace", "projects", Project, TaskStates.Progress, "two");
        var sidecar = ReviewSubjectStore.PathFor(card);
        Directory.CreateDirectory(Path.GetDirectoryName(sidecar)!);
        File.WriteAllText(sidecar, "{");

        var retention = fixture.Retention.RunRepository(Project, fixture.Repo, Now, retentionDays: 7);
        Assert.False(Assert.Single(retention.Actions, action => action.Branch == result).Deleted);
        var sweep = fixture.Sweep.Run(Project, BranchSweepModes.Reclaim);
        Assert.False(Assert.Single(sweep.Candidates, candidate => candidate.Ref == result).Eligible);
        Assert.Contains(result, RemoteBranches(fixture.Bare));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HostedRetentionKeepsMainContainedResultWhenCardReopensDuringFinalAuthorityRead(bool flatLayout)
    {
        Action? reopen = null;
        var fixture = Seed(() =>
        {
            reopen?.Invoke();
            return Now.UtcDateTime;
        });
        const string terminal = "agent-studio/quarantine/runner-1/DEM-0/attempt-0/fence-1/aaa";
        const string result = "agent-studio/results/attempt-1/fence-1/aaa";
        Branch(fixture.Repo, terminal, "first-quarantine.txt", Now.AddDays(-31));
        var sha = TipSha(fixture.Repo, "origin/" + result);
        var projectPath = Path.Combine(_tempDir, "workspace", "projects", Project);
        var archived = Path.Combine(projectPath, TaskStates.Archive, "three");
        var reopened = Path.Combine(projectPath, TaskStates.AutoReview, "three");
        if (flatLayout)
        {
            reopened = TaskStorageLayout.JobDir(projectPath, 3, "DEM-3");
            Directory.CreateDirectory(Path.GetDirectoryName(reopened)!);
            Directory.Move(archived, reopened);
            archived = reopened;
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(reopened)!);
        }
        File.SetLastWriteTimeUtc(Path.Combine(archived, "task.json"), Now.AddDays(-1).UtcDateTime);

        ReviewSubjectStore.Write(archived, new ReviewSubjectRecord
        {
            TaskKey = "DEM-3",
            RunAttemptId = "attempt-1",
            AttemptChainId = "attempt-1",
            ResultSha = sha,
            ImmutableResultRef = "refs/heads/" + result,
        });

        // Arm the move after the first deletion. The already-warm archive
        // index reads its clock after the final collector has visited the cards.
        var armed = Path.Combine(_tempDir, "reopen-on-authority-read");
        InstallPushHook(fixture.Bare,
            $"while read old new ref; do\n" +
            $"  if [ \"$ref\" = 'refs/heads/{terminal}' ]; then touch '{armed}'; fi\n" +
            "done\n");
        var moved = false;
        reopen = () =>
        {
            if (!File.Exists(armed)) return;
            reopen = null;
            if (!flatLayout) Directory.Move(archived, reopened);
            moved = TaskJsonFile.UpdateField(reopened, "state", TaskStates.AutoReview,
                NullLogger<TaskScannerService>.Instance);
        };

        var report = Assert.Single(fixture.Retention.RunOnce().Projects);

        Assert.Null(report.Error);
        Assert.Contains(report.Actions, action => action.Branch == terminal && action.Deleted);
        Assert.True(moved);
        var kept = Assert.Single(report.Actions, action => action.Branch == result);
        Assert.Equal(sha, kept.TipSha);
        Assert.False(kept.Deleted);
        Assert.Equal(BranchRetentionDecision.AuthorityUnavailable, kept.Decision);
        RunGit(fixture.Repo, "fetch", "--no-tags", "origin", "refs/heads/" + result);
    }

    [Fact]
    public void CurrentCodingAndReviewAttemptsProtectRefsWithoutAnOpenCard()
    {
        var fixture = Seed();
        const string result = "agent-studio/results/attempt-1/fence-1/aaa";
        var sha = TipSha(fixture.Repo, "origin/" + result);
        var run = fixture.Attempts.AcquireRun("DEM-4", Project, null, "runner-1", "host", 60, "run").RunAttempt!;
        var settled = fixture.Attempts.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "settle"),
            Outcome = "done",
            ResultSha = sha,
        });
        Assert.Equal(AttemptWriteStatus.Accepted, settled.Status);
        var review = fixture.Attempts.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "DEM-4", Project, sha, run.AttemptId, "requirements", "policy", [], "review",
            ResultRef: "refs/heads/" + result));
        Assert.Equal(AttemptWriteStatus.Accepted, review.Status);

        const string coding = "agent-studio/salvage/runner-1/DEM-3/attempt-0/fence-1/bbb";
        Assert.Equal(AttemptWriteStatus.Accepted,
            fixture.Attempts.AcquireRun("DEM-3", Project, null, "runner-1", "host", 60, "current").Status);
        Branch(fixture.Repo, coding, "current-salvage.txt", Now.AddDays(-15));

        var report = Assert.Single(fixture.Retention.RunOnce().Projects);

        Assert.Null(report.Error);
        Assert.Contains(report.Actions, action => action.Branch == result && !action.Deleted
            && action.Decision == BranchRetentionDecision.ActiveReviewRef);
        Assert.Contains(report.Actions, action => action.Branch == coding && !action.Deleted
            && action.Decision == BranchRetentionDecision.CurrentAttemptRef);
        RunGit(fixture.Repo, "fetch", "--no-tags", "origin", "refs/heads/" + result);
    }

    private static BranchSweepCandidate Candidate(Fixture fixture, string reference)
        => fixture.Sweep.Plan(Project).Candidates.Single(candidate => candidate.Ref == reference);

    // ------------------------------------------------------------------
    // Fixture
    // ------------------------------------------------------------------

    private sealed record Fixture(
        string Repo,
        string Bare,
        GitService Git,
        ProjectSettingsService Settings,
        BranchSweepService Sweep,
        GitBranchRetentionService Retention,
        AttemptAuthorityService Attempts,
        IConfiguration Configuration,
        TaskIntegrationStatusService IntegrationStatus);

    /// <summary>
    /// A bare remote plus a working clone carrying one ref per interesting
    /// class, and a task workspace whose cards make three of the task refs
    /// live, archived, and orphaned respectively.
    /// </summary>
    private Fixture Seed(Func<DateTime>? authorityUtcNow = null, bool hasDevelop = true,
        ILogger<BranchSweepService>? logger = null)
    {
        var bare = Path.Combine(_tempDir, "remote.git");
        var repo = Path.Combine(_tempDir, "repo");
        var workspace = Path.Combine(_tempDir, "workspace");
        Directory.CreateDirectory(bare);
        Directory.CreateDirectory(repo);

        RunGit(_tempDir, "init", "-q", "--bare", bare);
        InstallPushLogHook(bare);
        RunGit(_tempDir, "clone", "-q", bare, repo);
        RunGit(repo, "config", "user.email", "sweep@test.local");
        RunGit(repo, "config", "user.name", "Sweep Test");
        RunGit(repo, "checkout", "-q", "-b", "main");
        Commit(repo, "README.md", "seed", "seed", Now.AddDays(-500));
        RunGit(repo, "push", "-q", "-u", "origin", "main");

        // Merged and aged task ref: the ordinary reclaim case.
        Branch(repo, "task/DEM-1", "one.txt", Now.AddDays(-400));
        // Unmerged, live card.
        Branch(repo, "task/DEM-2", "two.txt", Now.AddDays(-400));
        // Unmerged, archived card - archived without integration.
        Branch(repo, "task/DEM-3", "three.txt", Now.AddDays(-400));
        // Unmerged, no card at all - a ref from a run whose task is gone.
        Branch(repo, "task/DEM-9", "nine.txt", Now.AddDays(-400));
        // Delivery proof already in main, and one that never landed.
        Branch(repo, "agent-studio/results/attempt-1/fence-1/aaa", "proof-a.txt", Now.AddDays(-400));
        Branch(repo, "agent-studio/results/attempt-2/fence-1/bbb", "proof-b.txt", Now.AddDays(-80));
        // Quarantined delivery, still inside its window.
        Branch(repo, "agent-studio/quarantine/runner-1/DEM-3/attempt-1/fence-1/ccc", "quarantine.txt", Now.AddDays(-2));
        // Never-candidate refs.
        Branch(repo, "release/1.0", "release.txt", Now.AddDays(-400));
        Branch(repo, "v1.0.0", "tagbranch.txt", Now.AddDays(-400));
        Branch(repo, "feature/experiment", "experiment.txt", Now.AddDays(-400));

        RunGit(repo, "checkout", "-q", "main");
        foreach (var merged in new[] { "task/DEM-1", "agent-studio/results/attempt-1/fence-1/aaa" })
            Merge(repo, merged, Now.AddDays(-380));
        if (hasDevelop) RunGit(repo, "checkout", "-q", "-b", "develop");
        RunGit(repo, "push", "-q", "--all", "origin");
        RunGit(repo, "checkout", "-q", "main");
        RunGit(repo, "fetch", "-q", "--prune", "origin");

        SeedCard(workspace, TaskStates.Progress, "two", "DEM-2");
        SeedCard(workspace, TaskStates.Archive, "three", "DEM-3");

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = workspace,
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:RootPath"] = repo,
            ["WatchPaths:0:RepositoryPath"] = repo,
            ["WatchPaths:0:Path"] = Path.Combine(workspace, "projects", Project),
        }).Build();

        var registry = new AgentStudio.Registry.ProjectRegistry(
            configuration, NullLogger<AgentStudio.Registry.ProjectRegistry>.Instance);
        var registered = registry.EnsureProjectForStorage(
            Path.Combine(workspace, "projects", Project), Project, DefaultWorkspace.Id);
        registry.SetRepositoryPath(registered.Id, repo);
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, configuration);
        var scanner = new TaskScannerService(configuration, NullLogger<TaskScannerService>.Instance, summary,
            projectRegistry: registry);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, configuration, registry: registry);
        var settings = new ProjectSettingsService(
            NullLogger<ProjectSettingsService>.Instance, configuration);
        var attempts = new AttemptAuthorityService(configuration, NullLogger<AttemptAuthorityService>.Instance,
            authorityUtcNow);
        var integrationStatus = new TaskIntegrationStatusService(git, settings,
            new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance),
            NullLogger<TaskIntegrationStatusService>.Instance, registry, attemptAuthority: attempts);
        var sweep = new BranchSweepService(
            git,
            registry,
            settings,
            scanner,
            attempts,
            new BranchSweepReportStore(configuration, NullLogger<BranchSweepReportStore>.Instance),
            logger ?? NullLogger<BranchSweepService>.Instance,
            integrationStatus,
            new FixedTimeProvider(Now),
            configuration: configuration);
        var retention = new GitBranchRetentionService(git, registry, configuration,
            NullLogger<GitBranchRetentionService>.Instance, new FixedTimeProvider(Now),
            tasks: scanner, attempts: attempts);
        return new Fixture(repo, bare, git, settings, sweep, retention, attempts, configuration, integrationStatus);
    }

    private static string SeedCard(string workspace, string state, string slug, string key, bool requiresIntegration = true)
    {
        var dir = Path.Combine(workspace, "projects", Project, state, slug);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "task.json"), JsonSerializer.Serialize(new
        {
            id = slug, title = slug, state, order = 1, agent = "claude", key,
            createdAt = "2026-01-01T00:00:00Z", requiresIntegration,
        }));
        return dir;
    }

    private static void SeedArchivedRuns(
        string workspace, IEnumerable<(string Ref, string RunId, string TaskKey, string Sha, int Age)> attempts)
    {
        var metadata = Path.Combine(workspace, ".metadata");
        Directory.CreateDirectory(metadata);
        File.WriteAllText(Path.Combine(metadata, $"attempt-authority.archive-{Now.AddDays(-1):yyyy-MM-dd-HH}.json"),
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                archivedAt = Now.AddDays(-1).UtcDateTime,
                runAttempts = attempts.Select(attempt => new
                {
                    attemptId = attempt.RunId,
                    taskKey = attempt.TaskKey,
                    repositoryId = Project,
                    state = AttemptLifecycleState.Completed,
                    createdAt = Now.AddDays(-attempt.Age).UtcDateTime,
                    terminalAt = Now.AddDays(-attempt.Age).UtcDateTime,
                    resultEnvelope = new
                    {
                        repositoryId = Project,
                        sourceRunAttemptId = attempt.RunId,
                        baseSha = attempt.Sha,
                        resultSha = attempt.Sha,
                        immutableRemoteRef = "refs/heads/" + attempt.Ref,
                        artifactManifestDigest = "manifest",
                    },
                }),
                reviewAttempts = Array.Empty<object>(),
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static void Branch(string repo, string branch, string file, DateTimeOffset at)
    {
        RunGit(repo, "checkout", "-q", "main");
        RunGit(repo, "checkout", "-q", "-b", branch);
        Commit(repo, file, branch, $"work on {branch}", at);
        RunGit(repo, "checkout", "-q", "main");
        // Local heads are irrelevant to a remote sweep; keep only the remote copy.
        RunGit(repo, "push", "-q", "origin", branch);
        RunGit(repo, "branch", "-q", "-D", branch);
    }

    private static void Merge(string repo, string branch, DateTimeOffset at)
        => Run(repo, ["merge", "-q", "--no-ff", "--no-edit", $"origin/{branch}"], Dates(at));

    private static void Commit(string repo, string path, string content, string message, DateTimeOffset at)
    {
        File.WriteAllText(Path.Combine(repo, path), content);
        RunGit(repo, "add", path);
        Run(repo, ["commit", "-q", "-m", message], Dates(at));
    }

    private static Dictionary<string, string> Dates(DateTimeOffset at) => new()
    {
        ["GIT_AUTHOR_DATE"] = at.ToString("o"),
        ["GIT_COMMITTER_DATE"] = at.ToString("o"),
    };

    private static string TipSha(string repo, string reference)
        => Run(repo, ["rev-parse", reference]).Out.Trim();

    private static IReadOnlyList<string> RemoteBranches(string bare)
        => Run(bare, ["for-each-ref", "--format=%(refname:short)", "refs/heads"]).Out
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

    // ---- push accounting on the bare remote --------------------------------

    private static string PushLogPath(string bare) => Path.Combine(bare, "push-log.txt");

    private static void InstallPushLogHook(string bare)
        => InstallPushHook(bare,
            "count=0\n"
            + "while read old new ref; do count=$((count+1)); done\n"
            + $"echo \"$count\" >> \"{PushLogPath(bare)}\"\n");

    private static void InstallPushHook(string bare, string body)
    {
        var hook = Path.Combine(bare, "hooks", "post-receive");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        File.WriteAllText(hook, "#!/bin/sh\n" + body);
        File.SetUnixFileMode(hook,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    private static void ResetPushLog(string bare)
    {
        try { File.Delete(PushLogPath(bare)); }
        catch { /* best-effort */ }
    }

    /// <summary>Ref count of every push the bare remote accepted since the last reset.</summary>
    private static IReadOnlyList<int> PushLog(string bare)
    {
        var path = PushLogPath(bare);
        if (!File.Exists(path)) return [];
        return File.ReadAllLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => int.Parse(line.Trim(), System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
    }

    // ---- git plumbing ------------------------------------------------------

    private static void RunGit(string cwd, params string[] args)
    {
        var result = Run(cwd, args);
        if (result.Code != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {result.Err}");
    }

    private static (string Out, string Err, int Code) Run(
        string cwd,
        string[] args,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        if (environment is not null)
        {
            foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        }
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit(30_000);
        return (output, error, process.ExitCode);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
