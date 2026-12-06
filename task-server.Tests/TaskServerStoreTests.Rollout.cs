using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class TaskServerStoreTests
{
    [Fact]
    public async Task Rollout_replays_a_legacy_completion_once_while_a_new_runner_claims()
    {
        using var temp = _fixture.CreateDirectory();
        var original = Store(temp.Path);
        await original.InitializeAsync();
        var (_, project, task) = await SeedReadyTaskAsync(original);
        await original.RegisterRunnerAsync("runner-a", Runner("instance-a"), "runner-a", default);
        var claim = await original.ClaimAsync(new ClaimRequest("runner-a", "instance-a"), "runner-a", default);
        var lease = Assert.IsType<LeaseDto>(claim.Lease);
        var runId = claim.Run!.RunId;

        // Freeze the old wire shape before changing the server or runner cohort.
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            RunnerId = "runner-a",
            lease.InstanceId,
            lease.LeaseId,
            lease.Fence,
            Outcome = "blocked",
            IdempotencyKey = $"completion:{runId}:rollout",
            Sequence = 1,
        }, json);
        CompleteRunRequest ReadCompletion() => JsonSerializer.Deserialize<CompleteRunRequest>(payload, json)!;

        var rolledOut = Store(temp.Path);
        await rolledOut.InitializeAsync();
        await rolledOut.RegisterRunnerAsync("runner-b", Runner("instance-b") with { Name = "runner-b", HostId = "host-b" },
            "runner-b", default);
        var completed = await rolledOut.CompleteRunAsync(runId, ReadCompletion(), "runner-a", default);
        Assert.Equal("4-auto-review", (await rolledOut.GetTaskAsync(project.ProjectId, task.TaskKey, default))!.State);
        var unrelated = await rolledOut.CreateTaskAsync(project.ProjectId,
            new CreateTaskRequest("Unrelated work", "Continue the queue.", "2-ready"), "test", default);
        var next = await rolledOut.ClaimAsync(new ClaimRequest("runner-b", "instance-b"), "runner-b", default);
        Assert.Equal("claimed", next.Status);
        Assert.Equal(unrelated.TaskKey, next.Task!.TaskKey);

        var restarted = Store(temp.Path);
        await restarted.InitializeAsync();
        var replay = await restarted.CompleteRunAsync(runId, ReadCompletion(), "runner-a", default);
        Assert.Equal(completed, replay);
        Assert.Single(await restarted.ListEventsAsync(runId, 0, default), item => item.Kind == LifecycleEventKinds.RunCompleted);
        Assert.Single(await restarted.ListAuditAsync(0, default), item => item.Action == "run.completed");
        Assert.Equal("3-progress", (await restarted.GetTaskAsync(project.ProjectId, unrelated.TaskKey, default))!.State);

        var evidence = Environment.GetEnvironmentVariable("RUNTIME_ROLLOUT_COMPLETION_EVIDENCE");
        if (evidence is not null)
            File.WriteAllText(evidence, JsonSerializer.Serialize(new
            {
                wireSha256 = Convert.ToHexString(SHA256.HashData(payload)),
                binarySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(TaskServerStore).Assembly.Location))),
                runId,
                completed.Status,
                unrelatedClaim = unrelated.TaskKey,
                completionCount = 1,
            }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
