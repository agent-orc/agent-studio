using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class RemoteReviewAuthorityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Aged_fleet_model_blocker_replans_the_same_delivery_with_the_current_route(bool studioSuppliesRoute)
    {
        using var temp = _fixture.CreateDirectory();
        var clock = new ManualTimeProvider(CheckoutFixtureAt);
        var store = Store(temp.Path, clock);
        await store.InitializeAsync();
        const string rejected = "gpt-model-unavailable";
        const string accepted = "gpt-model-ready";
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto("aspect-visual-review", "visual", "codex", [],
                ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: "Review this delivery.",
                CliType: "codex", Model: rejected, RequiresCheckoutReads: false)],
            ["visual"], IntegrationRef: "refs/heads/develop", LibraryVersion: ReviewLibraryStepPolicy.Version);
        var subject = await SeedReviewSubjectAsync(store, plan: plan);
        await RegisterReviewerAsync(store, "review-a", "instance-a", "host-a");
        await RegisterReviewerAsync(store, "review-b", "instance-b", "host-b");

        await Observe(1, "ready");
        Assert.Empty(await store.ListReviewCapabilityBlockersAsync("Project", default));
        clock.Advance(TimeSpan.FromMinutes(5));
        await Observe(2, "unavailable");
        clock.Advance(TimeSpan.FromMinutes(29));
        await Observe(3, "unavailable");
        Assert.Empty(await store.ListReviewCapabilityBlockersAsync("Project", default));
        clock.Advance(TimeSpan.FromMinutes(1));
        await Observe(4, "unavailable");
        var blocker = Assert.Single(await store.ListReviewCapabilityBlockersAsync("Project", default));
        Assert.Equal([CapabilityProtocol.ModelAcceptance("codex", rejected)], blocker.MissingCapabilities);

        // An accepted model clears the fleet-wide observation and starts a
        // new wait if every host subsequently stops accepting it.
        await Observe(5, "ready");
        Assert.Empty(await store.ListReviewCapabilityBlockersAsync("Project", default));
        await Observe(6, "unavailable");
        Assert.Empty(await store.ListReviewCapabilityBlockersAsync("Project", default));
        clock.Advance(TimeSpan.FromMinutes(30));
        await Observe(7, "unavailable");

        var current = plan with
        {
            Commands = [plan.Commands[0] with { Model = accepted, ThinkingLevel = "medium" }],
        };
        if (!studioSuppliesRoute)
        {
            var workspace = Assert.Single(await store.ListWorkspacesAsync(default));
            var project = Assert.Single(await store.ListProjectsAsync(workspace.WorkspaceId, default));
            await store.UpsertProjectReviewPlanAsync(project.ProjectId, new(null, "policy-v1", current), "operator", default);
        }
        var replacement = await store.ReplanBlockedReviewAsync("Project", blocker.AttemptId,
            new(studioSuppliesRoute ? current : null), "operator", default);

        Assert.NotEqual(blocker.AttemptId, replacement.AttemptId);
        Assert.Equal("queued", replacement.Status);
        Assert.Equal("superseded", (await store.GetReviewAttemptAsync(blocker.AttemptId, default))!.Status);
        var replacedSubject = await store.GetReviewSubjectAsync(replacement.SubjectId, default);
        Assert.Equal(subject.SourceRunId, replacedSubject!.SourceRunId);
        Assert.Equal(subject.ExpectedResultSha, replacedSubject.ExpectedResultSha);
        Assert.Equal(subject.ResultRef, replacedSubject.ResultRef);
        var command = Assert.Single(replacedSubject.Plan.Commands);
        Assert.Equal(accepted, command.Model);
        Assert.Equal("medium", command.ThinkingLevel);
        Assert.True(ReviewLibraryStepPolicy.ValidPlan(replacedSubject.Plan, subject.ExpectedResultSha));
        Assert.Empty(await store.ListReviewCapabilityBlockersAsync("Project", default));
        await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.ReplanBlockedReviewAsync("Project", blocker.AttemptId, new(), "operator", default));

        async Task Observe(long generation, string secondHostStatus)
        {
            await Advertise("review-a", "instance-a", "unavailable");
            await Advertise("review-b", "instance-b", secondHostStatus);
            await store.ObserveReviewCapabilityBlockersAsync(default);

            async Task Advertise(string runner, string instance, string status)
            {
                await store.AdvertiseCapabilitiesAsync(new(runner, instance, CapabilityProtocol.CurrentSchemaVersion,
                    clock.GetUtcNow().UtcDateTime, 300, generation,
                    [
                        new(CapabilityProtocol.ReviewExecutor, "executor", "ready"),
                        new(CapabilityProtocol.ModelAcceptance("codex", rejected), "model-acceptance", status),
                        new(CapabilityProtocol.ModelAcceptance("codex", accepted), "model-acceptance", "ready"),
                    ]), runner, default);
            }
        }
    }
}
