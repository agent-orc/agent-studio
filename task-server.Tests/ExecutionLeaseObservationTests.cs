using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

public sealed class ExecutionLeaseObservationTests(InitializedStoreFixture fixture) : IClassFixture<InitializedStoreFixture>
{
    [Fact]
    public async Task Active_coding_and_review_leases_keep_authoritative_identities_and_expire()
    {
        using var temp = fixture.CreateDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock);
        await store.InitializeAsync();
        var subject = await RemoteReviewAuthorityTests.SeedReviewSubjectAsync(store);
        await RemoteReviewAuthorityTests.RegisterReviewerAsync(store, "reviewer", "review-instance", "shared-host");
        var review = await store.ClaimReviewAsync(new ReviewClaimRequest("reviewer", "review-instance"), "reviewer", default);
        Assert.Equal("claimed", review.Status);
        var workspace = Assert.Single(await store.ListWorkspacesAsync(default));
        var project = Assert.Single(await store.ListProjectsAsync(workspace.WorkspaceId, default));
        var card = await store.CreateTaskAsync(project.ProjectId, new CreateTaskRequest("Code card", "Do the work", "2-ready"),
            "test", default);
        await store.RegisterRunnerAsync("coder", new RegisterRunnerRequest("Coder", "shared-host", "coding-instance", "1.0",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]), "test", default);
        var run = await store.ClaimAsync(new ClaimRequest("coder", "coding-instance"), "coder", default);
        Assert.Equal("claimed", run.Status);

        var snapshot = await store.ReadExecutionLeasesAsync(default);
        Assert.False(snapshot.Truncated);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, snapshot.ObservedAt);
        Assert.Equal(2, snapshot.Attempts.Count);
        var codingBinding = snapshot.Attempts.Single(item => item.Kind == "coding");
        Assert.Equal((run.Run!.RunId, project.ProjectId, card.TaskId, card.TaskKey, "coder", "coding-instance", "shared-host"),
            (codingBinding.AttemptId, codingBinding.ProjectId, codingBinding.CardId, codingBinding.CardKey,
                codingBinding.ExecutorId, codingBinding.InstanceId, codingBinding.HostId));
        var reviewBinding = snapshot.Attempts.Single(item => item.Kind == "review");
        Assert.Equal((review.Attempt!.AttemptId, project.ProjectId, subject.TaskId, "reviewer", "review-instance", "shared-host"),
            (reviewBinding.AttemptId, reviewBinding.ProjectId, reviewBinding.CardId, reviewBinding.ExecutorId,
                reviewBinding.InstanceId, reviewBinding.HostId));

        clock.Advance(snapshot.Attempts.Max(item => item.ExpiresAt) - snapshot.ObservedAt);
        Assert.Empty((await store.ReadExecutionLeasesAsync(default)).Attempts);
    }
}
