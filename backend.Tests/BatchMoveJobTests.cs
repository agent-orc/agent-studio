using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Review;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

using Xunit;

namespace AgentStudio.Tests;

public sealed class BatchMoveJobTests : IDisposable
{
    private readonly string _watchPath = Path.Combine(
        Path.GetTempPath(),
        "atp-batch-job-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _taskRepository = Path.Combine(
        Path.GetTempPath(),
        "atp-batch-job-repository-" + Guid.NewGuid().ToString("N"));

    public BatchMoveJobTests()
    {
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        try { Directory.Delete(_watchPath, recursive: true); } catch { /* best-effort */ }
        try { Directory.Delete(_taskRepository, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task Endpoint_ReportsProgress_ContinuesAfterItemFailure_AndDoesNotBlockReviewRead()
    {
        var executor = new GatedExecutor();
        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, configuration) =>
                {
                    configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["WatchPaths:0:Name"] = "batch-job-test",
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _watchPath,
                        ["TaskRepository"] = _taskRepository,
                    });
                });
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IBatchMoveItemExecutor>();
                    services.AddSingleton<IBatchMoveItemExecutor>(executor);
                });
                // The coordinator drains the batch-move queue in the background;
                // test hosts start product workers only on request.
                builder.ConfigureTestServices(services =>
                    services.AddHostedService(provider => provider.GetRequiredService<BatchMoveJobCoordinator>()));
            });

        using var client = factory.CreateClient();
        using var warmup = await client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, warmup.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/tasks/batch-move")
        {
            Content = JsonContent.Create(new BatchMoveRequest
            {
                Items =
                [
                    new() { JobId = "alpha", WatchPath = _watchPath, TargetState = TaskStates.Archive },
                    new() { JobId = "beta", WatchPath = _watchPath, TargetState = TaskStates.Archive },
                    new() { JobId = "gamma", WatchPath = _watchPath, TargetState = TaskStates.Archive },
                ],
            }),
        };
        request.Headers.Add("X-Client-Id", "local-default");

        // A synchronous-processing regression would hang here rather than run
        // slow: item two only resumes once this test calls TrySetResult far
        // below, so if the endpoint waited for the batch to finish it would
        // never return. A generous bound tolerates a loaded CI host without
        // weakening that guarantee.
        var enqueueTimer = Stopwatch.StartNew();
        using var response = await client.SendAsync(request);
        enqueueTimer.Stop();
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(
            enqueueTimer.Elapsed < TimeSpan.FromSeconds(20),
            $"enqueue must return without waiting for the batch to finish; took {enqueueTimer.Elapsed}.");
        var accepted = await response.Content.ReadFromJsonAsync<BatchMoveJobResponse>();
        Assert.NotNull(accepted);
        Assert.Equal($"/api/tasks/batch-move/{accepted!.Id}", response.Headers.Location?.ToString());
        Assert.True(accepted.Status is BatchMoveJobStates.Queued or BatchMoveJobStates.Running);
        Assert.Equal(3, accepted.Total);

        await executor.SecondItemStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var running = await client.GetFromJsonAsync<BatchMoveJobResponse>(
            $"/api/tasks/batch-move/{accepted.Id}");
        Assert.NotNull(running);
        Assert.Equal(BatchMoveJobStates.Running, running!.Status);
        Assert.Equal(1, running.Completed);
        Assert.Equal("moved", Assert.Single(running.Results).Status);

        // The background worker is deliberately paused inside item two, and
        // stays paused until this test calls TrySetResult below. A
        // review-plane read must still complete, proving the batch does not
        // occupy the request path or hold a global task-index/lane lock: a
        // lock-holding regression would hang here (the gate never releases
        // early), not merely run slow, so a generous bound tolerates a loaded
        // CI host without weakening the guarantee.
        using var reviewCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var reviewTimer = Stopwatch.StartNew();
        using var review = await client.GetAsync(
            "/api/projects/batch-job-test/review-decisions-pending",
            reviewCts.Token);
        reviewTimer.Stop();
        Assert.Equal(HttpStatusCode.OK, review.StatusCode);
        Assert.True(
            reviewTimer.Elapsed < TimeSpan.FromSeconds(20),
            $"review read must not be blocked behind the batch job; took {reviewTimer.Elapsed}.");

        executor.ReleaseSecondItem.TrySetResult();

        BatchMoveJobResponse? completed = null;
        var completionDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < completionDeadline)
        {
            completed = await client.GetFromJsonAsync<BatchMoveJobResponse>(
                $"/api/tasks/batch-move/{accepted.Id}");
            if (completed is not null && BatchMoveJobStates.IsTerminal(completed.Status)) break;
            await Task.Delay(20);
        }

        Assert.NotNull(completed);
        Assert.Equal(BatchMoveJobStates.Completed, completed!.Status);
        Assert.Equal(3, completed.Completed);
        Assert.Equal(2, completed.Succeeded);
        Assert.Equal(1, completed.Failed);
        Assert.Equal(["moved", "conflict", "moved"], completed.Results.Select(result => result.Status).ToArray());
        Assert.Equal("simulated collision", completed.Results[1].Message);
    }

    [Fact]
    public async Task Keyed_card_with_a_live_run_needs_an_intent_and_revoke_stops_the_run()
    {
        // AGT-5439: the claim files the run under the visible key, not the storage key.
        const string id = "keyed-batch";
        const string key = "AGT-5439";
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["WatchPaths:0:Name"] = "batch-job-test",
                    ["WatchPaths:0:Path"] = _watchPath,
                    ["WatchPaths:0:RootPath"] = _watchPath,
                    ["TaskRepository"] = _taskRepository,
                }));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });
        // Start the host first: its startup may relocate or re-key cards that already exist.
        var index = factory.Services.GetRequiredService<TaskIndexCache>();
        var folder = Path.Combine(_watchPath, TaskStates.Progress, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id, key, title = "Keyed batch card", state = TaskStates.Progress, order = 1, agent = "codex",
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Brief");
        index.ForceRefresh();
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var attempt = authority.AcquireRun(key, "repo", null, "runner-a", "host-a", 120, "claim").RunAttempt!;
        var executor = factory.Services.GetRequiredService<IBatchMoveItemExecutor>();
        var item = new BatchMoveItem { JobId = id, WatchPath = _watchPath, TargetState = TaskStates.Ready };

        var refused = await executor.ExecuteAsync(item, default, "human:owner");

        Assert.Equal("rejected", refused.Status);
        Assert.Equal("run-intent-required", refused.Message);
        Assert.Equal(TaskStates.Progress, scanner.FindJob(id, _watchPath)!.State);
        Assert.Equal(AttemptLifecycleState.Leased, authority.GetRun(attempt.AttemptId)!.State);

        var moved = await executor.ExecuteAsync(item with { RunIntent = "revoke" }, default, "human:owner");

        Assert.Equal("moved", moved.Status);
        var card = scanner.FindJob(id, _watchPath)!;
        Assert.Equal(TaskStates.Ready, card.State);
        var run = authority.GetRun(attempt.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Superseded, run.State);
        Assert.Equal("operator-revoked", run.TerminalOutcome);
        Assert.Equal(attempt.AttemptId, Assert.Single(factory.Services.GetRequiredService<TimelineLog>()
            .ReadAll(card.FolderPath), entry => entry.Kind == TimelineEventKinds.RunAttemptRevoked).RunId);
    }

    private sealed class GatedExecutor : IBatchMoveItemExecutor
    {
        private int _calls;
        public TaskCompletionSource SecondItemStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecondItem { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<BatchMoveItemResult> ExecuteAsync(
            BatchMoveItem item,
            CancellationToken cancellationToken,
            string cause)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call == 2)
            {
                SecondItemStarted.TrySetResult();
                await ReleaseSecondItem.Task.WaitAsync(cancellationToken);
                return new BatchMoveItemResult
                {
                    JobId = item.JobId,
                    Status = "conflict",
                    Message = "simulated collision",
                };
            }

            return new BatchMoveItemResult { JobId = item.JobId, Status = "moved" };
        }
    }
}
