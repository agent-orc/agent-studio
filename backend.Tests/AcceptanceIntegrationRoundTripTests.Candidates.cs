using System.Net;
using System.Net.Http.Json;
using AgentStudio.Operator;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class AcceptanceIntegrationRoundTripTests
{
    private const string CandidateRoute = "/api/tasks/acceptance-readiness";

    [Fact]
    public async Task AcceptanceCandidate_AGT4119_a_verified_queued_round_reaches_its_owner_before_a_claim()
    {
        const string key = "AGT-4119";
        var sha = PublishCandidateDelivery(key);
        var deps = Build(sha, initialState: TaskStates.Ready, taskKey: key, guarded: true);
        var clock = CandidateClock();
        var registry = CandidateRegistry(deps);
        var log = CandidateLog(clock);
        var runs = new PostMergeRunStore(Path.Combine(_tempDir, "candidate-post-merge"));
        var watcher = new TaskWatcherService(deps.Scanner, NullLogger<TaskWatcherService>.Instance, deps.Configuration);
        using var index = CandidateGitIndex(deps, watcher, clock);
        var readiness = CandidateReadiness(deps, clock);
        using var observer = CandidateObserver(deps, readiness, watcher, index, registry, runs, log, clock);
        var card = QueueCandidate(deps);
        await observer.StartAsync(CancellationToken.None);
        await NextCandidate(log, key, "waiting");

        var start = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromSeconds(2));
        WriteVerifiedTree(card.FolderPath, sha, sha);
        watcher.HandleChange(_watchPath, IntegrationVerificationStore.PathFor(card.FolderPath), WatcherChangeTypes.Changed);
        var published = await NextCandidate(log, key, "available");
        Assert.InRange(published.Time - start.UtcDateTime, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        var candidate = Assert.IsType<AcceptanceCandidate>(published.AcceptanceCandidate);
        Assert.Equal(TaskStates.Ready, candidate.Lane);
        Assert.Equal("human-operator", candidate.RailOwner);
        Assert.Equal(sha, candidate.ResultSha);
        Assert.Equal(sha, candidate.ContainingPublication);
        Assert.NotNull(candidate.BriefVersion);
        Assert.NotNull(candidate.RunAttemptId);
        Assert.NotNull(candidate.PendingClaim);
        Assert.Null(candidate.ObservedCutoffUtc);

        await using var host = await CandidateHost(deps, registry, readiness, log);
        using var client = host.GetTestClient();
        using var legacyResponse = await client.PostAsJsonAsync(CandidateRoute, new { project = Project });
        legacyResponse.EnsureSuccessStatusCode();
        Assert.Empty((await legacyResponse.Content.ReadFromJsonAsync<AcceptanceReadinessReport>())!.Items);
        var listed = await ReadCandidates(client, new AcceptanceReadinessRequest(Project, IncludeCandidates: true));
        Assert.Equal(candidate.OpportunityId, Assert.Single(listed.Items).OpportunityId);
        var handoff = await ReadCandidates(client, Handoff(key, candidate.OpportunityId));
        Assert.Equal("current", Assert.Single(handoff.Items).HandoffStatus);
        Assert.Equal(TaskStates.Ready, deps.Scanner.FindJob(key, _watchPath)!.State);
        Assert.NotNull(deps.Scanner.FindJob(key, _watchPath)!.PendingIntent);

        var moved = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath,
            cause: TimelineActors.Human("operator"));
        Assert.Equal(MoveJobStatus.Success, moved.Status);
        await NextCandidate(log, key, "completed");
        await observer.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AcceptanceCandidate_AGT4122_claim_closes_the_old_window_even_before_the_lane_moves()
    {
        const string key = "AGT-4122";
        var sha = PublishCandidateDelivery(key);
        var clock = CandidateClock();
        var deps = Build(sha, initialState: TaskStates.Ready, taskKey: key, guarded: true,
            authorityClock: () => clock.GetUtcNow().UtcDateTime);
        var registry = CandidateRegistry(deps);
        var log = CandidateLog(clock);
        var runs = new PostMergeRunStore(Path.Combine(_tempDir, "candidate-post-merge"));
        var readiness = CandidateReadiness(deps, clock);
        var watcher = new TaskWatcherService(deps.Scanner, NullLogger<TaskWatcherService>.Instance, deps.Configuration);
        using var index = CandidateGitIndex(deps, watcher, clock);
        var card = QueueCandidate(deps);
        WriteVerifiedTree(card.FolderPath, sha, sha);
        using var first = CandidateObserver(deps, readiness, watcher, index, registry, runs, log, clock);
        await first.StartAsync(CancellationToken.None);
        var observed = (await NextCandidate(log, key, "available")).AcceptanceCandidate!;
        await first.StopAsync(CancellationToken.None);

        var oldRun = deps.Authority.GetTaskProjection(key).CurrentRunAttempt!;
        clock.Advance(TimeSpan.FromSeconds(4));
        var claim = deps.Authority.AcquireRun(key, oldRun.RepositoryId, oldRun.AttemptId, "next-runner", "fixture-host",
            60, "next-claim", briefVersion: observed.BriefVersion);
        Assert.True(claim.Accepted);
        Assert.Equal(TaskStates.Ready, deps.Scanner.FindJob(key, _watchPath)!.State);
        await using var host = await CandidateHost(deps, registry, readiness, log);
        using var client = host.GetTestClient();
        var handoff = Assert.Single((await ReadCandidates(client, Handoff(key, observed.OpportunityId))).Items);
        Assert.Equal("missed", handoff.HandoffStatus);
        Assert.Equal(claim.RunAttempt!.AttemptId, handoff.RunAttemptId);
        Assert.Null(handoff.ResultSha);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, handoff.ObservedCutoffUtc);

        var reloadedLog = CandidateLog(clock);
        using var restarted = CandidateObserver(deps, readiness, watcher, index, registry, runs, reloadedLog, clock);
        await restarted.StartAsync(CancellationToken.None);
        var missed = (await NextCandidate(reloadedLog, key, "missed")).AcceptanceCandidate!;
        Assert.Equal(observed.OpportunityId, missed.OpportunityId);
        Assert.Equal(handoff.ObservedCutoffUtc, missed.ObservedCutoffUtc);

        var nextRun = claim.RunAttempt;
        Assert.True(deps.Authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(nextRun.AttemptId, nextRun.LastFence, nextRun.AuthorityEpoch, "next-done"),
            Outcome = "done",
            ResultSha = sha,
            ResultEnvelope = oldRun.ResultEnvelope! with { SourceRunAttemptId = nextRun.AttemptId },
        }).Accepted);
        var after = Assert.Single((await ReadCandidates(client, Handoff(key, observed.OpportunityId))).Items);
        Assert.Equal("superseded", after.HandoffStatus);
        Assert.NotEqual("available", after.Status);
        Assert.Equal(nextRun.AttemptId, after.RunAttemptId);
        await restarted.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AcceptanceCandidate_AGT3820_waits_for_a_covering_green_and_rejects_an_old_brief()
    {
        const string key = "AGT-3820";
        var sha = PublishCandidateDelivery(key);
        RunGit(_repo, "checkout", "-q", "-B", "published-candidate", "origin/develop");
        RunGit(_repo, "commit", "-q", "--allow-empty", "-m", "containing publication");
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        var publication = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        var runs = new PostMergeRunStore(Path.Combine(_tempDir, "candidate-post-merge"));
        var deps = Build(sha, taskKey: key, guarded: true, postMergeRuns: runs);
        var clock = CandidateClock();
        var registry = CandidateRegistry(deps);
        var project = registry.FindByStorageLocation(_watchPath)!;
        var log = CandidateLog(clock);
        var readiness = CandidateReadiness(deps, clock);
        var watcher = new TaskWatcherService(deps.Scanner, NullLogger<TaskWatcherService>.Instance, deps.Configuration);
        using var index = CandidateGitIndex(deps, watcher, clock);
        using var observer = CandidateObserver(deps, readiness, watcher, index, registry, runs, log, clock);
        await observer.StartAsync(CancellationToken.None);
        var waiting = (await NextCandidate(log, key, "waiting")).AcceptanceCandidate!;
        Assert.Equal(AcceptanceReadinessClasses.IntegratedUnverified, waiting.Disposition);
        Assert.Equal(publication, waiting.ContainingPublication);
        Assert.Equal("candidate-verification", waiting.EvidenceRequest?.Kind);
        Assert.Equal("covering-post-merge-green", waiting.EvidenceRequest?.WaitFor);

        var adapter = new AcceptanceDispositionAdapter(deps.Scanner, readiness, deps.Transitions, log,
            new OperatorCoordinationStore(deps.Configuration, clock), clock);
        var current = deps.Scanner.FindJob(key, _watchPath)!;
        var request = new AcceptanceDispositionRequest(project.Id, key, waiting.OpportunityId!);
        var handoff = adapter.Evaluate(project, current, request, default);
        Assert.Equal(AcceptanceDispositionKind.RequestVerification, handoff.Kind);
        Assert.Null(handoff.Command);
        Assert.Equal(publication, handoff.VerificationRequest!.CandidateSha);
        Assert.Contains("startedAtUtc", handoff.VerificationRequest.RequiredFields);
        Assert.Contains("endedAtUtc", handoff.VerificationRequest.RequiredFields);
        Assert.Contains("logHash (SHA-256)", handoff.VerificationRequest.RequiredFields);

        var now = clock.GetUtcNow();
        var run = new PostMergeRunRecord("candidate-green", Project, "window", publication, null, null, null,
            1, ["full suite"], [], "running", now, null);
        Assert.NotNull(runs.Record(project.Id, run));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.NotNull(runs.Record(project.Id, run with
        {
            Status = "green", FinishedAtUtc = clock.GetUtcNow(), Verdicts = [new("full suite", 0, false)],
        }));
        var available = await NextCandidate(log, key, "available");
        Assert.InRange(available.Time - now.UtcDateTime, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.Equal("acceptance-rail", available.AcceptanceCandidate!.RailOwner);
        Assert.Equal(publication, available.AcceptanceCandidate.Verification?.Sha);

        var closedWait = await NextCandidate(log, key, "superseded");
        Assert.Equal(waiting.OpportunityId, closedWait.AcceptanceCandidate!.OpportunityId);
        Assert.Equal(AcceptanceDispositionKind.Wait, adapter.Evaluate(project, current, request, default).Kind);
        var referred = adapter.Evaluate(project, current,
            request with { OpportunityId = available.AcceptanceCandidate.OpportunityId! }, default);
        Assert.Equal(AcceptanceDispositionKind.ReferToRail, referred.Kind);
        Assert.Equal("acceptance-rail", referred.Owner);
        Assert.Null(referred.Command);

        var card = deps.Scanner.FindJob(key, _watchPath)!;
        var newBrief = BriefVersionStore.Record(card.FolderPath, "New scope for the current brief.");
        watcher.HandleChange(_watchPath, Path.Combine(card.FolderPath, ".metadata", "brief-version"), WatcherChangeTypes.Changed);
        var superseded = await NextCandidate(log, key, "superseded", available.Sequence);
        Assert.Equal(available.AcceptanceCandidate.OpportunityId, superseded.AcceptanceCandidate!.OpportunityId);
        var stale = await NextCandidate(log, key, "waiting", superseded.Sequence);
        Assert.Equal(AcceptanceReadinessClasses.VerdictStale, stale.AcceptanceCandidate!.Disposition);
        Assert.Equal(newBrief, stale.AcceptanceCandidate.BriefVersion);
        Assert.Equal("current-content-verdict", stale.AcceptanceCandidate.EvidenceRequest?.Kind);
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(key, _watchPath)!.State);
        await observer.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AcceptanceCandidate_closed_rail_handoff_cannot_be_reused_when_eligibility_returns()
    {
        var sha = PublishCandidateDelivery(TaskKey);
        var deps = Build(sha, guarded: true);
        var clock = CandidateClock();
        var registry = CandidateRegistry(deps);
        var log = CandidateLog(clock);
        var runs = new PostMergeRunStore(Path.Combine(_tempDir, "candidate-post-merge"));
        var readiness = CandidateReadiness(deps, clock);
        var watcher = new TaskWatcherService(deps.Scanner, NullLogger<TaskWatcherService>.Instance, deps.Configuration);
        using var index = CandidateGitIndex(deps, watcher, clock);
        var card = deps.Scanner.FindJob(TaskKey, _watchPath)!;
        WriteVerifiedTree(card.FolderPath, sha, sha);

        using var observer = CandidateObserver(deps, readiness, watcher, index, registry, runs, log, clock);
        await observer.StartAsync(CancellationToken.None);
        var original = (await NextCandidate(log, TaskKey, "available")).AcceptanceCandidate!;
        Assert.Equal("acceptance-rail", original.RailOwner);
        await using var host = await CandidateHost(deps, registry, readiness, log);
        using var client = host.GetTestClient();
        var originalRequest = Handoff(TaskKey, original.OpportunityId);
        Assert.Equal("current", Assert.Single((await ReadCandidates(client, originalRequest)).Items).HandoffStatus);

        deps.Configuration["AcceptanceRail:Enabled"] = "false";
        watcher.HandleChange(_watchPath, IntegrationVerificationStore.PathFor(card.FolderPath), WatcherChangeTypes.Changed);
        var closed = await NextCandidate(log, TaskKey, "superseded");
        Assert.Equal(original.OpportunityId, closed.AcceptanceCandidate!.OpportunityId);
        var manual = await NextCandidate(log, TaskKey, "available", closed.Sequence);
        Assert.Equal("human-operator", manual.AcceptanceCandidate!.RailOwner);
        await observer.StopAsync(CancellationToken.None);

        deps.Configuration["AcceptanceRail:Enabled"] = "true";
        var reloadedLog = CandidateLog(clock);
        await using var restartedHost = await CandidateHost(deps, registry, readiness, reloadedLog);
        using var restartedClient = restartedHost.GetTestClient();
        var afterRestore = Assert.Single((await ReadCandidates(restartedClient, originalRequest)).Items);
        Assert.Equal("superseded", afterRestore.HandoffStatus);
        Assert.Equal("available", afterRestore.Status);
        Assert.Null(afterRestore.OpportunityId);

        using var restarted = CandidateObserver(deps, readiness, watcher, index, registry, runs, reloadedLog, clock);
        await restarted.StartAsync(CancellationToken.None);
        var reopened = (await NextCandidate(reloadedLog, TaskKey, "available", manual.Sequence)).AcceptanceCandidate!;
        Assert.Equal("acceptance-rail", reopened.RailOwner);
        Assert.NotEqual(original.OpportunityId, reopened.OpportunityId);
        Assert.Equal(original.RunAttemptId, reopened.RunAttemptId);
        Assert.Equal(original.BriefVersion, reopened.BriefVersion);
        Assert.Equal(original.ContainingPublication, reopened.ContainingPublication);
        Assert.Equal("superseded", Assert.Single((await ReadCandidates(restartedClient, originalRequest)).Items).HandoffStatus);
        var handoff = await ReadCandidates(restartedClient, Handoff(TaskKey, reopened.OpportunityId));
        Assert.Equal("current", Assert.Single(handoff.Items).HandoffStatus);
        await restarted.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AcceptanceCandidate_scope_denial_and_missing_verdict_are_explicit()
    {
        var sha = PublishCandidateDelivery(TaskKey);
        var deps = Build(sha, seedContent: false, guarded: true);
        var clock = CandidateClock();
        var registry = CandidateRegistry(deps);
        var readiness = CandidateReadiness(deps, clock);
        await using var host = await CandidateHost(deps, registry, readiness, CandidateLog(clock));
        using var client = host.GetTestClient();
        var result = Assert.Single((await ReadCandidates(client, new AcceptanceReadinessRequest(Project,
            IncludeCandidates: true))).Items);
        Assert.Equal(AcceptanceReadinessClasses.NoContentVerdict, result.Disposition);
        Assert.Equal("current-content-verdict", result.EvidenceRequest?.Kind);

        client.DefaultRequestHeaders.Add("Fixture-Denied", "true");
        foreach (var request in new[] { new AcceptanceReadinessRequest(Project, IncludeCandidates: true),
                     Handoff(TaskKey, result.OpportunityId), Handoff("AGT-MISSING", null) })
        {
            using var response = await client.PostAsJsonAsync(CandidateRoute, request);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains("project-scope-denied", await response.Content.ReadAsStringAsync());
        }
    }

    private string PublishCandidateDelivery(string key)
    {
        var sha = PublishDelivery($"{key}-window.txt", "candidate delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{sha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        return sha;
    }

    private TaskInfo QueueCandidate(Deps deps)
    {
        Assert.NotNull(deps.Mutations.SavePendingIntent(Slug, ContinueModes.Continue, "Follow up.", "fixture", null, _watchPath));
        return deps.Scanner.FindJob(Slug, _watchPath)!;
    }

    private static FakeTimeProvider CandidateClock() => new(new DateTimeOffset(VerificationFixtureAtUtc));

    private ProjectRegistry CandidateRegistry(Deps deps)
    {
        var projects = new ProjectRegistry(deps.Configuration, NullLogger<ProjectRegistry>.Instance);
        projects.EnsureProjectForStorage(_watchPath, Project, DefaultWorkspace.Id);
        return projects;
    }

    private OperatorDecisionLog CandidateLog(TimeProvider clock)
        => new(Path.Combine(_tempDir, "candidate-events"), OperatorDecisionLog.MinimumRetention, clock);

    private static AcceptanceReadinessService CandidateReadiness(Deps deps, TimeProvider clock)
        => new(deps.Transitions, NullLogger<AcceptanceReadinessService>.Instance, deps.Authority, clock, deps.Configuration);

    private static GitStateIndexService CandidateGitIndex(Deps deps, TaskWatcherService watcher, TimeProvider clock)
        => new(deps.Scanner, watcher, new TaskListGitProjectionCache(),
            _ => throw new InvalidOperationException("Fixture does not run the Git index."),
            _ => { }, NullLogger.Instance, GitStateIndexOptions.FromConfiguration(deps.Configuration), clock);

    private static AcceptanceCandidateObserver CandidateObserver(Deps deps, AcceptanceReadinessService readiness,
        TaskWatcherService watcher, GitStateIndexService index, ProjectRegistry registry, PostMergeRunStore runs,
        OperatorDecisionLog log, TimeProvider clock)
        => new(deps.Scanner, readiness, deps.Transitions, deps.Notifier, watcher, index, runs, registry, log,
            clock, NullLogger<AcceptanceCandidateObserver>.Instance);

    private static async Task<OperatorDecisionEvent> NextCandidate(OperatorDecisionLog log, string key, string status, long after = 0)
    {
        using var timeout = new CancellationTokenSource(AsyncTestDeadline);
        while (true)
        {
            var page = log.Read(after, 100, item => item.CardKey == key && item.AcceptanceCandidate?.Status == status);
            if (page.Events.FirstOrDefault() is { } match) return match;
            await log.WaitForAppendAsync(page.Head, AsyncTestDeadline, timeout.Token);
        }
    }

    private static async Task<WebApplication> CandidateHost(Deps deps, ProjectRegistry registry,
        AcceptanceReadinessService readiness, OperatorDecisionLog log)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(deps.Scanner);
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(readiness);
        builder.Services.AddSingleton(log);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (context.Request.Headers.ContainsKey("Fixture-Denied"))
                context.Items[AccessSecurityMiddleware.RequestAccessItem] = new RequestAccess(
                    IamSubject.ForServiceAccount("out-of-scope"), [], IamPermissions.ProjectRead, (left, right) => left == right);
            await next(context);
        });
        app.MapGroup("/api/tasks").MapAcceptanceReadinessEndpoints();
        await app.StartAsync();
        return app;
    }

    private static AcceptanceReadinessRequest Handoff(string key, string? opportunity)
        => new(Project, [new(key, ExpectedOpportunityId: opportunity)], IncludeCandidates: true);

    private static async Task<AcceptanceCandidateReport> ReadCandidates(HttpClient client, AcceptanceReadinessRequest request)
    {
        using var response = await client.PostAsJsonAsync(CandidateRoute, request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AcceptanceCandidateReport>())!;
    }
}
