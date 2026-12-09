extern alias Runner;

using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AgentStudio.Tests;

[Trait("Category", "MachineBound")]
public sealed class IntegrationRecoveryCompletionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "recovery-completion-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("Monolith", true, "MechanicalFallback", false, false)]
    [InlineData("Engine", true, "MechanicalFallback", false, false)]
    [InlineData("Engine", false, "MechanicalFallback", false, false)]
    [InlineData("Monolith", true, "NeedsInput", false, false)]
    [InlineData("Engine", true, "NeedsInput", false, false)]
    [InlineData("Engine", false, "MechanicalFallback", true, false)]
    [InlineData("Monolith", true, "MechanicalFallback", false, true)]
    [InlineData("Engine", true, "MechanicalFallback", false, true)]
    public async Task RecoveryCustodyIsSavedBeforeEitherAuthorityCanReleaseTheAttempt(
        string mode, bool pinned, string outcome, bool failSave, bool changedResult)
    {
        const string project = "recovery";
        const string card = "AGT-4353-fixture";
        const string runnerId = "recovery-runner";
        var watch = Path.Combine(_root, "projects", project);
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(watch, state));
        var folder = Path.Combine(watch, TaskStates.Ready, card);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), System.Text.Json.JsonSerializer.Serialize(new
        { id = card, title = "Conflict recovery", state = TaskStates.Ready, agent = "codex", kind = TaskKinds.Task }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Resolve the prepared conflict.");
        var deliverySha = new string('a', 40);
        using var gitFixture = changedResult ? new IntegrationPreparationFixtureTests() : null;
        Runner::AgentRunner.GitWorkspace? workspace = null;
        string? resolvedSha = null;
        if (gitFixture is not null)
        {
            (workspace, deliverySha, _) = await gitFixture.Fixture(conflict: true);
            await workspace.PrepareAsync(default);
            File.WriteAllText(Path.Combine(workspace.RepoPath, "shared.txt"), "delivery and target\n");
            var teardown = await workspace.TeardownAsync("MechanicalFallback", "fixture-run", default);
            resolvedSha = teardown.ResultSha;
            Assert.NotNull(resolvedSha);
        }
        var pin = new ContinuationBaseRecord("refs/heads/results/delivery", deliverySha, "continue-round-result",
            "reviewed-run", DateTime.UnixEpoch, RetainUntilIntegrated: true);
        if (pinned) Assert.True(ContinuationBaseStore.Save(folder, pin));
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root, ["WatchPaths:0:Name"] = project, ["WatchPaths:0:Path"] = watch,
                ["WatchPaths:0:RootPath"] = watch, ["WatchPaths:0:RepositoryPath"] = workspace?.SharedRepoPath ?? watch,
                ["ReviewDecisionOrchestrator:Enabled"] = "false", ["Runner:RunLiveness:Enabled"] = "false",
                ["DeliveryChain:Guarded"] = "false", ["Orchestration:Transitions:CodingCompletion"] = mode,
            }));
        });
        using var http = factory.CreateClient();
        using var client = new Runner::AgentRunner.TaskServerClient(http, runnerId);
        await client.RegisterAsync(project, "service", default);
        var lease = (await client.AcquireLeaseAsync(new AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseAcquireRequest(
            card, runnerId, project, "host", 42, "codex"), default)).Lease!;
        // Startup recovery must not see an orphan Progress card. Start its
        // lane only after the real lease exists and unrelated workers are off.
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        if (scanner.FindJob(card, watch)!.State == TaskStates.Ready)
        {
            var move = factory.Services.GetRequiredService<TaskStateMachine>().MoveJob(
                card, TaskStates.Progress, watch, expectedSourceState: TaskStates.Ready);
            Assert.Equal(MoveJobStatus.Success, move.Status);
        }
        Assert.Equal(TaskStates.Progress, scanner.FindJob(card, watch)!.State);
        var resultSha = resolvedSha ?? (pinned ? deliverySha : new string('b', 40));
        var resultRef = FencedGitRefs.ImmutableResult(lease.AttemptId!, lease.FencingToken, resultSha);
        folder = factory.Services.GetRequiredService<TaskScannerService>().FindJob(card, watch)!.FolderPath;
        if (failSave)
        {
            Assert.Null(ContinuationBaseStore.Read(folder));
            Directory.CreateDirectory(Path.Combine(folder, ContinuationBaseStore.FileName));
            Assert.False(ContinuationBaseStore.SaveAttemptResult(folder,
                new ContinuationBaseRecord(resultRef, resultSha, "mechanical-fallback", lease.AttemptId!, DateTime.UnixEpoch)));
        }
        var request = new AgentStudio.TaskServer.Contracts.RunnerWire.RemoteRunCompletionRequest(
            card, lease.LeaseId, lease.FencingToken, runnerId, outcome, ResultSha: resultSha,
            AttemptChainId: lease.LeaseId, Repository: "https://example.invalid/recovery.git",
            AttemptId: lease.AttemptId, AuthorityEpoch: lease.AuthorityEpoch, IdempotencyKey: "recovery-completion",
            BaseSha: deliverySha, ImmutableResultRef: resultRef, ArtifactManifestDigest: new string('c', 64),
            Reason: "resume-duration-ceiling", NeedsInputMessage: outcome == "NeedsInput" ? "Missing preparation." : null);
        if (failSave || changedResult)
        {
            var error = await Assert.ThrowsAsync<Runner::AgentRunner.TaskServerException>(
                () => client.CompleteRunAsync(request, default));
            Assert.Equal(503, error.StatusCode);
            Assert.Equal(TaskStates.Progress, factory.Services.GetRequiredService<TaskScannerService>().FindJob(card, watch)!.State);
            Assert.Empty(factory.Services.GetRequiredService<MonolithOrchestrationStore>().List(project, null));
            if (changedResult)
            {
                Assert.Equal(pin, ContinuationBaseStore.Read(folder));
                // The completion carries no runner-side resolution marker. Make
                // exactly its fenced ref visible before replaying the same receipt.
                await IntegrationPreparationFixtureTests.Git(workspace!.SharedRepoPath, true,
                    "push", "origin", $"{resultSha}:{resultRef}");
            }
            else
                Directory.Delete(Path.Combine(folder, ContinuationBaseStore.FileName));
        }
        var completion = await client.CompleteRunAsync(request, default);
        Assert.NotNull(completion);
        var current = factory.Services.GetRequiredService<TaskScannerService>().FindJob(card, watch)!;
        if (mode == "Engine" && outcome == "MechanicalFallback")
        {
            Assert.Equal(TaskStates.Progress, current.State);
            Assert.Single(factory.Services.GetRequiredService<MonolithOrchestrationStore>().List(project, null));
        }
        var saved = ContinuationBaseStore.Read(current.FolderPath);
        Assert.NotNull(saved);
        if (changedResult)
        {
            Assert.Equal(resultRef, saved.Ref);
            Assert.Equal(resultSha, saved.CommitSha);
            Assert.True(saved.RetainUntilIntegrated);
            Assert.Equal(pin.Reason, saved.Reason);
            Assert.Equal(saved, ContinuationBaseStore.ConsumeForClaim(current.FolderPath));
        }
        else if (pinned) Assert.Equal(pin, saved);
        else Assert.Equal(resultRef, saved.Ref);
        if (outcome == "MechanicalFallback")
            Assert.Equal("resumed-round-failed", SessionContinuationLedgerStore.PeekFreshReason(current.FolderPath));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
