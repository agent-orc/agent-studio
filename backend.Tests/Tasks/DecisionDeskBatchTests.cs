using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Operator;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4309 - the Decision Desk previews a same-kind group, freezes each
/// member's revision and submits it through the ordinary batch move. The
/// server refuses tampered members, applies each member only while its card
/// still has the previewed revision, carries reason and correlation into
/// every receipt, and returns the same job to a resubmitted key.
/// </summary>
public sealed class DecisionDeskBatchTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan BatchCompletionDeadline = TimeSpan.FromMinutes(3);
    private readonly SemaphoreSlim _claimGate = new(1, 1);
    private readonly string _watchPath = Path.Combine(Path.GetTempPath(), "atp-desk-batch-" + Guid.NewGuid().ToString("N"));
    private readonly string _repository = Path.Combine(Path.GetTempPath(), "atp-desk-batch-repo-" + Guid.NewGuid().ToString("N"));

    public DecisionDeskBatchTests()
    {
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        _claimGate.Dispose();
        try { Directory.Delete(_watchPath, recursive: true); } catch { /* best-effort */ }
        try { Directory.Delete(_repository, recursive: true); } catch { /* best-effort */ }
    }

    [Theory]
    [InlineData(AcceptanceReadinessClasses.Ready, true, DecisionBatchAuthorities.Routine)]
    [InlineData(AcceptanceReadinessClasses.ReviewConcerns, true, DecisionBatchAuthorities.ApprovalSheet)]
    [InlineData(AcceptanceReadinessClasses.IntegratedUnverified, true, DecisionBatchAuthorities.ApprovalSheet)]
    // A missing research report or the batch gate forbids every override: hard refusal.
    [InlineData(AcceptanceReadinessClasses.ReviewConcerns, false, DecisionBatchAuthorities.Refused)]
    [InlineData(AcceptanceReadinessClasses.VerdictStale, true, DecisionBatchAuthorities.Refused)]
    [InlineData(AcceptanceReadinessClasses.NotIntegrated, true, DecisionBatchAuthorities.Refused)]
    [InlineData(AcceptanceReadinessClasses.Blocked, true, DecisionBatchAuthorities.Refused)]
    [InlineData(AcceptanceReadinessClasses.OwnerDecision, true, DecisionBatchAuthorities.HumanOnly)]
    [InlineData(AcceptanceReadinessClasses.WaitingDeploy, true, DecisionBatchAuthorities.HumanOnly)]
    public void Authority_keeps_exceptions_and_refusals_out_of_routine_acceptance(string readiness, bool overrideAllowed, string expected)
    {
        Assert.Equal(expected, DecisionBatchPreviewPolicy.Authority(TaskStates.HumanReview, Readiness(readiness, overrideAllowed)));
        // Only a Human Review card is answerable at all.
        Assert.Equal(DecisionBatchAuthorities.Refused,
            DecisionBatchPreviewPolicy.Authority(TaskStates.Completed, Readiness(readiness, overrideAllowed)));
    }

    [Fact]
    public void Coordinator_returns_the_same_job_for_a_resubmitted_key_of_the_same_actor_only()
    {
        var coordinator = new BatchMoveJobCoordinator(new RecordingExecutor(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<BatchMoveJobCoordinator>.Instance);
        BatchMoveItem[] items = [new() { JobId = "alpha", TargetState = TaskStates.Archive }];

        var first = coordinator.EnqueueOnce(items, ["p"], "human:owner", "desk-1");
        var again = coordinator.EnqueueOnce(items, ["p"], "human:owner", "desk-1");
        var other = coordinator.EnqueueOnce(items, ["p"], "human:someone-else", "desk-1");
        var unkeyed = coordinator.EnqueueOnce(items, ["p"], "human:owner", null);

        Assert.False(first.Replayed);
        Assert.True(again.Replayed);
        Assert.Equal(first.Job.Id, again.Job.Id);
        Assert.NotEqual(first.Job.Id, other.Job.Id);
        Assert.NotEqual(first.Job.Id, unkeyed.Job.Id);
        Assert.True(coordinator.TryGetIdempotent("human:owner", " desk-1 ", out var found));
        Assert.Equal(first.Job.Id, found!.Id);
        Assert.False(coordinator.TryGetIdempotent("human:owner", null, out _));
    }

    [Fact]
    public async Task Five_submitted_one_changed_before_execution_applies_four_and_skips_one_with_cause()
    {
        string[] slugs = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta"];
        foreach (var slug in slugs) WriteCard(TaskStates.Archive, slug);
        using var factory = Factory();
        using var client = Client(factory);

        var preview = await Preview(client, slugs);
        Assert.Equal(6, preview.Members.Count);
        Assert.All(preview.Members, member =>
        {
            Assert.Equal(OperatorCoordinationStore.Revision(Path.Combine(_watchPath, TaskStates.Archive, member.JobId)), member.Revision);
            // An archived card is not a Human Review decision: never routine.
            Assert.Equal(DecisionBatchAuthorities.Refused, member.Authority);
            Assert.Equal("occ-" + member.JobId, member.Correlation);
        });

        // Zeta is deselected; the five others are submitted with their frozen revisions.
        var submitted = preview.Members.Where(member => member.JobId != "zeta").ToArray();
        var request = new BatchMoveRequest
        {
            IdempotencyKey = "desk-batch-1",
            Items = submitted.Select(member => new BatchMoveItem
            {
                JobId = member.JobId, WatchPath = _watchPath, TargetState = TaskStates.Ready,
                ExpectedRevision = member.Revision, Correlation = member.Correlation,
                Reason = $"Requeue {member.JobId} after the outage.",
            }).ToList(),
        };
        var accepted = await Submit(client, request, HttpStatusCode.Accepted);

        // Epsilon changes after submission and before the worker runs.
        var changed = Path.Combine(_watchPath, TaskStates.Archive, "epsilon", "task.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(changed))!;
        node["title"] = "epsilon, retitled after the preview";
        File.WriteAllText(changed, node.ToJsonString());
        Assert.NotEqual(submitted.Single(member => member.JobId == "epsilon").Revision,
            OperatorCoordinationStore.Revision(Path.GetDirectoryName(changed)!));
        // Test hosts do not start product workers; start the batch worker now.
        var worker = factory.Services.GetRequiredService<BatchMoveJobCoordinator>();
        var completion = worker.GetCompletion(accepted.Id);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await completion.WaitAsync(BatchCompletionDeadline);
        }
        finally
        {
            using var stopDeadline = new CancellationTokenSource(Deadline);
            await worker.StopAsync(stopDeadline.Token);
        }

        var done = (await client.GetFromJsonAsync<BatchMoveJobResponse>($"/api/tasks/batch-move/{accepted.Id}")
            .WaitAsync(Deadline))!;
        Assert.Equal(BatchMoveJobStates.Completed, done.Status);
        Assert.Equal((5, 4, 1, 0), (done.Total, done.Succeeded, done.Skipped, done.Failed));
        var skipped = Assert.Single(done.Results, result => result.Status == BatchMoveItemStatuses.Skipped);
        Assert.Equal("epsilon", skipped.JobId);
        Assert.StartsWith(BatchMoveItemStatuses.RevisionChanged, skipped.Message);
        Assert.All(done.Results, result =>
        {
            Assert.Equal("occ-" + result.JobId, result.Correlation);
            Assert.Equal($"Requeue {result.JobId} after the outage.", result.Reason);
        });
        Assert.All(["alpha", "beta", "gamma", "delta"], slug =>
            Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, slug)), slug));
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Archive, "epsilon")));
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Archive, "zeta")));

        // The response was lost: the same key returns the same job, it moves nothing again.
        var replayed = await Submit(client, request, HttpStatusCode.Accepted);
        Assert.Equal(accepted.Id, replayed.Id);
        Assert.Equal(4, replayed.Succeeded);
        var reopened = await client.GetFromJsonAsync<BatchMoveJobResponse>($"/api/tasks/batch-move/{accepted.Id}");
        Assert.Equal(done.Results.Select(result => (result.JobId, result.Status)),
            reopened!.Results.Select(result => (result.JobId, result.Status)));
    }

    [Fact]
    public async Task Tampered_member_key_or_revision_is_refused_before_anything_is_queued()
    {
        WriteCard(TaskStates.Archive, "alpha");
        WriteCard(TaskStates.Archive, "beta");
        using var factory = Factory();
        using var client = Client(factory);
        var preview = await Preview(client, ["alpha", "beta"]);
        var alpha = preview.Members.Single(member => member.JobId == "alpha");

        using var tampered = await client.PostAsJsonAsync("/api/tasks/batch-move", new BatchMoveRequest
        {
            Items =
            [
                new() { JobId = "alpha", WatchPath = _watchPath, TargetState = TaskStates.Ready, ExpectedRevision = alpha.Revision },
                new() { JobId = "beta", WatchPath = _watchPath, TargetState = TaskStates.Ready, ExpectedRevision = "\"0000\"" },
                new() { JobId = "ghost", WatchPath = _watchPath, TargetState = TaskStates.Ready, ExpectedRevision = alpha.Revision },
            ],
        }).WaitAsync(Deadline);
        Assert.Equal(HttpStatusCode.Conflict, tampered.StatusCode);
        var body = await tampered.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("batch-members-stale", body.GetProperty("error").GetString());
        var members = body.GetProperty("members").EnumerateArray()
            .Select(member => (member.GetProperty("jobId").GetString(), member.GetProperty("error").GetString()))
            .ToArray();
        Assert.Equal([("beta", "member-revision-mismatch"), ("ghost", "member-not-found")], members);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Archive, "alpha")));
    }

    private WebApplicationFactory<Program> Factory() => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = "desk-batch-test",
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _watchPath,
                ["TaskRepository"] = _repository,
            }));
            builder.ConfigureServices(services =>
            {
                // This host has its own workspace and runs no other lease writers.
                // Keep the real executor without waiting behind unrelated test hosts.
                services.RemoveAll<IBatchMoveItemExecutor>();
                services.AddSingleton<IBatchMoveItemExecutor>(provider => new BatchMoveItemExecutor(
                    provider.GetRequiredService<TaskTransitionService>(),
                    provider.GetRequiredService<TaskScannerService>(),
                    provider.GetRequiredService<RunLeaseService>(),
                    provider.GetRequiredService<AttemptAuthorityService>(),
                    provider.GetRequiredService<TimelineLog>(),
                    provider.GetRequiredService<BatchIsolationGuard>())
                {
                    ClaimGate = _claimGate,
                });
            });
        });

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        return client;
    }

    private static async Task<DecisionBatchPreview> Preview(HttpClient client, IEnumerable<string> slugs)
    {
        using var response = await client.PostAsJsonAsync("/api/tasks/batch-move/preview",
            new DecisionBatchPreviewRequest(slugs.Select(slug => new DecisionBatchPreviewItem(slug, null, "occ-" + slug)).ToArray()))
            .WaitAsync(Deadline);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<DecisionBatchPreview>())!;
    }

    private static async Task<BatchMoveJobResponse> Submit(HttpClient client, BatchMoveRequest request, HttpStatusCode expected)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/tasks/batch-move") { Content = JsonContent.Create(request) };
        using var response = await client.SendAsync(message).WaitAsync(Deadline);
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<BatchMoveJobResponse>())!;
    }

    private void WriteCard(string state, string slug)
    {
        var folder = Path.Combine(_watchPath, state, slug);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"),
            $"{{\"id\":\"{slug}\",\"title\":\"{slug}\",\"state\":\"{state}\",\"order\":10,\"agent\":\"copilot\"}}");
    }

    private static AcceptanceReadinessItem Readiness(string readiness, bool overrideAllowed) => new(
        "alpha", "p/alpha", "AGT-1", "p", "Alpha", readiness, "Headline", "Reason", "content", "Refusal",
        null, null, null, null, null, null, overrideAllowed);

    private sealed class RecordingExecutor : IBatchMoveItemExecutor
    {
        public Task<BatchMoveItemResult> ExecuteAsync(BatchMoveItem item, CancellationToken cancellationToken, string cause)
            => Task.FromResult(new BatchMoveItemResult { JobId = item.JobId, Status = BatchMoveItemStatuses.Moved });
    }
}
