extern alias Runner;

using System.Net.Http.Json;
using AgentStudio.Cli;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;
using Wire = AgentStudio.TaskServer.Contracts.RunnerWire;

namespace AgentStudio.Tests;

public sealed partial class LeasePlacementEndpointsTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Automatic_round_rechecks_the_cards_route_after_a_fallback(bool recovered, bool workerLost)
    {
        const string key = "LP-FALLBACK";
        SeedCodexTask(key, 1);
        PatchCard(Path.Combine(_watchPath, TaskStates.Ready, key), card =>
        {
            card["model"] = ModelIds.Gpt62Sol;
            card["thinkingLevel"] = "high";
            card["modelExplicit"] = true;
            card["thinkingLevelExplicit"] = false;
        });
        var codexUsage = 98;
        using var factory = BuildFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IModelSelectionService>(sp => new RoundQuota(
                sp.GetRequiredService<ModelSelectionService>(), sp.GetRequiredService<TimeProvider>(), () => codexUsage));
        }));
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareSignInHostAsync(client, http, factory);
        await AdvertiseSignInsAsync(http, client, RunnerId, "ok");
        var first = await ClaimWithSuccessfulPreflightAsync(client, Claim("first"));
        Assert.Equal(key, KeyOf(first));
        Assert.Equal((CliTypes.Claude, ModelIds.ClaudeSonnet5), (first.RunSpec!.CliType, first.RunSpec.Model));
        Assert.Contains(ModelIds.ClaudeSonnet5, LatestRun(key).RouteChange);
        AssertRoute();
        var clock = _hostClock!;
        var lease = first.Lease!;
        var sha = new string('a', 40);
        var branch = $"agent-studio/salvage/host/{key}/fence-1";
        var evidence = new Contract.SessionContinuationLedgerEntry(lease.AttemptId!, lease.TaskKey,
            first.RunSpec.CliType!, "repo", "/worktree", "branch", branch, sha, "context", null,
            "fallback-session", "fresh-run", null, false, 0, null, null, null, null, null,
            clock.GetUtcNow().UtcDateTime, Model: first.RunSpec.Model, ThinkingLevel: first.RunSpec.ThinkingLevel);
        if (workerLost)
        {
            // A lost worker has no completion receipt. The previous fallback session
            // remains the newest evidence when salvage queues the next round.
            SessionContinuationLedgerStore.Append(Path.Combine(_watchPath, TaskStates.Progress, key),
                evidence with { AttemptId = "earlier", RouteOrigin = new(new(CliTypes.Codex, ModelIds.Gpt62Sol, "high"), true) });
            (await http.PostAsJsonAsync("/api/runner/lease/release", new Wire.RunLeaseReleaseRequest(
                lease.TaskKey, lease.LeaseId, lease.FencingToken, RunnerId, lease.AttemptId, lease.AuthorityEpoch,
                "release-lost", "worker-lost", SalvageBranch: branch, SalvageCommitSha: sha))).EnsureSuccessStatusCode();
        }
        else
        {
            // The start log can be missing on restart. Only admission can attest the route.
            File.Delete(TaskPaths.SessionEventsLog(Path.Combine(_watchPath, TaskStates.Progress, key)));
            evidence = evidence with { RouteOrigin = new(new(CliTypes.Claude, first.RunSpec.Model, "high"), false) };
            var request = new Wire.RemoteRunCompletionRequest(
                lease.TaskKey, lease.LeaseId, lease.FencingToken, RunnerId, "unknown", "Timeout",
                Source: ProjectName, AttemptId: lease.AttemptId, AuthorityEpoch: lease.AuthorityEpoch,
                IdempotencyKey: "timeout-round", SalvageBranch: branch, SalvageCommitSha: sha,
                ResultSha: sha, BaseSha: new string('b', 40), AttemptChainId: lease.LeaseId,
                ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(lease.AttemptId!, lease.FencingToken, sha),
                ArtifactManifestDigest: new string('d', 64), SessionContinuation: evidence);
            if (recovered)
            {
                var ledger = Path.Combine(_watchPath, TaskStates.Progress, key, SessionContinuationLedgerStore.LedgerFileName);
                Directory.CreateDirectory(ledger);
                try
                {
                    using var refused = await http.PostAsJsonAsync("/api/runner/completion", request);
                    Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, refused.StatusCode);
                    Assert.Equal(TaskStates.Progress, (string?)ReadCard(key)["state"]);
                }
                finally { Directory.Delete(ledger); }
            }
            var completed = await client.CompleteRunAsync(request, CancellationToken.None);
            Assert.True(completed?.TargetState == TaskStates.Ready, completed?.Message);
        }
        AssertRoute();
        var ready = factory.Services.GetRequiredService<TaskScannerService>().FindJob(key, _watchPath)!;
        Assert.Equal(TaskStates.Ready, ready.State);
        var local = CodingSelectionCalls.For(ready, ProjectName, 0, clock.GetUtcNow().UtcDateTime, null);
        var recorded = SessionContinuationLedgerStore.Latest(ready.FolderPath)!;
        Assert.True(recorded.RouteOrigin?.IsFallback);
        Assert.Equal(new Contract.SelectionRoute(CliTypes.Codex, ModelIds.Gpt62Sol, "high"),
            recorded.RouteOrigin!.CardRoute);
        if (recovered) codexUsage = 1;
        var next = await client.ClaimAsync(Claim("automatic"), CancellationToken.None);
        Assert.Equal(key, KeyOf(next));
        Assert.Equal(recovered ? ModelIds.Gpt62Sol : ModelIds.ClaudeSonnet5, next.RunSpec!.Model);
        Assert.Equal(recovered ? null : "fallback-session", next.PreviousSession?.CapturedSessionId);
        Assert.Null(local.Request.Continuation);
        Assert.Equal(ModelIds.Gpt62Sol, local.Request.Pins.Model);
        AssertRoute();

        void AssertRoute()
        {
            var card = ReadCard(key);
            Assert.Equal((CliTypes.Codex, ModelIds.Gpt62Sol, "high"),
                ((string?)card["cliType"], (string?)card["model"], (string?)card["thinkingLevel"]));
            Assert.True((bool)card["modelExplicit"]!);
            Assert.False((bool)card["thinkingLevelExplicit"]!);
        }
    }

    private sealed class RoundQuota(ModelSelectionService selection, TimeProvider clock, Func<int> usage)
        : IModelSelectionService
    {
        public bool IsOperatorSwitchActive(string? cliType) => selection.IsOperatorSwitchActive(cliType);

        public ModelSelectionDecision Select(ModelSelectionCall call) => selection.Select(call with
        {
            // Each claim sees the supplied quota without a previous switch hold.
            Preview = true,
            SnapshotOverride = cli => new QuotaSnapshot
            {
                CliType = cli!, FetchedAt = clock.GetUtcNow().UtcDateTime,
                Windows = [new QuotaWindow { Label = "Weekly", UsedPct = cli == CliTypes.Codex ? usage() : 10,
                    ResetAt = clock.GetUtcNow().UtcDateTime.AddDays(3) }],
            },
        });
    }
}
