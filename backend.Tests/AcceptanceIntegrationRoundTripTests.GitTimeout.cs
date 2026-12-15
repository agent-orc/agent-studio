using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class AcceptanceIntegrationRoundTripTests
{
    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public async Task Integration_git_timeout_recovers_the_same_merge_without_parking(
        bool netChange, bool completedBeforeTimeout, bool verificationTimesOut)
    {
        var delivery = PublishDelivery("delivery-timeout.txt", "reviewed change\n");
        if (netChange)
        {
            var side = Git(_repo, "rev-parse", "origin/develop").Out.Trim();
            var tree = Git(_repo, "rev-parse", $"{delivery}^{{tree}}").Out.Trim();
            delivery = Git(_repo, "commit-tree", tree, "-p", delivery, "-p", side, "-m", "Merge back target").Out.Trim();
            RunGit(_repo, "push", "-q", "origin", $"{delivery}:refs/heads/{DeliveryRef}");
            PublishLaterCommit("integration-tip-advanced.txt");
        }
        var starts = new List<(TimeSpan Timeout, string Target)>();
        var verificationStarts = new List<TimeSpan>();
        Deps? deps = null;
        deps = Build(delivery, initialState: TaskStates.AutoReview, guarded: true,
            reviewPlan: OwnBuildTestPlan(), reviewVerdicts: OwnBuildTestVerdicts(),
            authorityClock: () => VerificationFixtureAtUtc,
            integrationGit: (start, stdin, timeout, ct) =>
            {
                if (verificationTimesOut && start.ArgumentList is ["rev-list", "--parents", "-n", "1", _])
                {
                    verificationStarts.Add(timeout);
                    Assert.Equal(TaskStates.AutoReview, deps!.Scanner.FindJob(Slug, _watchPath)!.State);
                    if (verificationStarts.Count == 1) return SimulatedGitTimeout();
                }
                var flag = netChange ? "--ff-only" : "--no-ff";
                if (GitProcessBoundary.CommandLabel(start) != "merge" || !start.ArgumentList.Contains(flag))
                    return GitProcessBoundary.Run(start, stdin, timeout, ct);

                starts.Add((timeout, start.ArgumentList.Last()));
                Assert.Equal(TaskStates.AutoReview, deps!.Scanner.FindJob(Slug, _watchPath)!.State);
                var interruptedFile = Path.Combine(start.WorkingDirectory, "delivery-timeout.txt");
                if (starts.Count == 1)
                {
                    if (completedBeforeTimeout)
                    {
                        var merged = GitProcessBoundary.Run(start, stdin, timeout, ct);
                        Assert.True(merged.Success, merged.StandardError);
                    }
                    else File.WriteAllText(interruptedFile, "written before Git installed its new index\n");
                    return SimulatedGitTimeout();
                }
                Assert.False(File.Exists(interruptedFile));
                return GitProcessBoundary.Run(start, stdin, timeout, ct);
            });
        deps.Configuration["GitNetwork:IntegrationCommandTimeoutSeconds"] = "45";

        await StrandingFixture(deps).Watchdog.RunOnceAsync();

        Assert.Equal(completedBeforeTimeout ? new[] { 45d } : new[] { 45d, 90d },
            starts.Select(item => item.Timeout.TotalSeconds));
        Assert.Equal(verificationTimesOut ? new[] { 45d, 90d } : [],
            verificationStarts.Select(item => item.TotalSeconds));
        Assert.Single(starts.Select(item => item.Target).Distinct());
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, card.State);
        Assert.DoesNotContain(deps.Timeline.ReadAll(card.FolderPath), item => item.Kind == TimelineEventKinds.IntegrationFailed);
        Assert.Equal("reviewed change", Git(_repo, "show", $"{GitService.IntegrationLaneRef("develop")}:delivery-timeout.txt").Out.Trim());
        Assert.Single(deps.Authority.GetTaskProjection(TaskKey).RunAttempts);
        Assert.Single(deps.Authority.GetTaskProjection(TaskKey).ReviewAttempts);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exhausted_integration_git_timeouts_park_once_and_the_retry_endpoint_replays_the_passed_delivery(
        bool verificationTimesOut)
    {
        var delivery = PublishDelivery("parked-timeout.txt", "reviewed change\n");
        var starts = new List<TimeSpan>();
        var mergeStarts = 0;
        var timeoutEnabled = true;
        var deps = Build(delivery, initialState: TaskStates.AutoReview, guarded: true,
            reviewPlan: OwnBuildTestPlan(), reviewVerdicts: OwnBuildTestVerdicts(),
            authorityClock: () => VerificationFixtureAtUtc,
            integrationGit: (start, stdin, timeout, ct) =>
            {
                if (timeoutEnabled)
                {
                    if (GitProcessBoundary.CommandLabel(start) == "merge" && start.ArgumentList.Contains("--no-ff"))
                    {
                        mergeStarts++;
                        if (verificationTimesOut)
                        {
                            var merged = GitProcessBoundary.Run(start, stdin, timeout, ct);
                            Assert.True(merged.Success, merged.StandardError);
                            return SimulatedGitTimeout();
                        }
                        starts.Add(timeout);
                        return SimulatedGitTimeout();
                    }
                    if (verificationTimesOut && start.ArgumentList is ["rev-list", "--parents", "-n", "1", _])
                    {
                        starts.Add(timeout);
                        return SimulatedGitTimeout();
                    }
                }
                return GitProcessBoundary.Run(start, stdin, timeout, ct);
            });
        await StrandingFixture(deps).Watchdog.RunOnceAsync();
        var reconciler = new DeliveryChainReconciler(deps.Scanner, deps.Integration, deps.Transitions,
            deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance, timeline: deps.Timeline);
        await reconciler.RunOnceAsync();
        Assert.Equal(0, await reconciler.RunOnceAsync());

        Assert.Equal(new[] { 30d, 60d, 120d }, starts.Select(item => item.TotalSeconds));
        Assert.Equal(verificationTimesOut ? 1 : 3, mergeStarts);
        var parked = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Escalated, parked.State);
        Assert.Equal(AcceptedIntegrationFailureCodes.GitCommandTimeout, parked.ParkedBlocker?.BlockerType);
        var command = verificationTimesOut ? "rev-list" : "merge --no-ff";
        Assert.Contains($"git {command} timed out after", parked.ParkedBlocker?.Reason);
        Assert.Contains("host load average", parked.ParkedBlocker?.Reason);
        Assert.Contains("Retry integration", parked.ParkedBlocker?.Reason);
        var events = deps.Timeline.ReadAll(parked.FolderPath);
        Assert.Single(events, item => item.Kind == TimelineEventKinds.IntegrationFailed);
        Assert.Single(events, item => item.Kind == TimelineEventKinds.LaneChanged
            && item.Details?.GetValueOrDefault("to") == TaskStates.Escalated);
        var failure = deps.Integration.BuildLookup([parked])[parked.TaskKey].Failure;
        Assert.Equal(AcceptedIntegrationFailureCodes.GitCommandTimeout, failure?.Code);
        Assert.Equal(RunFailureClass.Infrastructure, failure?.FailureClass);
        Assert.True(failure?.ReplayAvailable);
        Assert.False(failure?.RebaseRecoveryAvailable);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", delivery, GitService.IntegrationLaneRef("develop")).Code);

        var retries = new GateEnvironmentRetryService(deps.Scanner, deps.Settings, deps.Integration,
            deps.Pipeline, deps.Merge, deps.Timeline, deps.Authority, deps.Provenance, deps.Configuration,
            NullLogger<GateEnvironmentRetryService>.Instance);
        Assert.Equal(0, (await retries.RunOnceAsync()).Candidates);
        timeoutEnabled = false;
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddConfiguration(deps.Configuration)
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Security:Profile"] = "local" }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<GateEnvironmentRetryService>();
                services.AddSingleton(retries);
                services.RemoveAll<TaskTransitionService>();
                services.AddSingleton(deps.Transitions);
            });
        });
        using var client = factory.CreateClient();
        var token = factory.Services.GetRequiredService<AccessSecurityStore>()
            .Bootstrap(new BootstrapRequest("retry.owner", "correct horse battery staple!", null)).SessionToken;
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={token}");
        client.DefaultRequestHeaders.Add("Origin", "http://localhost");
        using var response = await client.PostAsync($"/api/tasks/{Slug}/integration/retry?watchPath={Uri.EscapeDataString(_watchPath)}", null);
        Assert.True(response.StatusCode == System.Net.HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        var replay = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("queued", replay.GetProperty("status").GetString());
        Assert.Equal(delivery, replay.GetProperty("deliverySha").GetString());
        Assert.True(replay.GetProperty("reviewReused").GetBoolean());
        await WaitUntilAsync(() => !retries.IsReplayInFlight(parked));
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.Single(deps.Authority.GetTaskProjection(TaskKey).RunAttempts);
        Assert.Single(deps.Authority.GetTaskProjection(TaskKey).ReviewAttempts);
    }

    private static GitProcessResult SimulatedGitTimeout()
        => new(-1, "", "git operation timed out", GitProcessFailureKind.TimedOut);
}
