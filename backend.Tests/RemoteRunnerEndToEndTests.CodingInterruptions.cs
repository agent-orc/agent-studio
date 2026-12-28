extern alias Runner;

using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;
using RRelease = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseReleaseRequest;
using RClaim = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimRequest;
using RClaimResponse = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimResponse;
using RClaimStatus = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimStatus;
using RRemoteComplete = AgentStudio.TaskServer.Contracts.RunnerWire.RemoteRunCompletionRequest;

namespace AgentStudio.Tests;

/// <summary>AGT-5627: a host that was down releases its dead run after the lease expired.</summary>
public sealed partial class RemoteRunnerEndToEndTests
{
    private const string SavedSha = "c0ffee00c0ffee00c0ffee00c0ffee00c0ffee00";
    private const string SavedBranch = $"agent-studio/salvage/{RunnerId}/{TaskKey}/attempt/fence-1/{SavedSha}";

    [Theory]
    [InlineData("authority-deadline-exhausted")]
    [InlineData("worker-lost")]
    public async Task Work_saved_by_a_dead_host_reaches_the_next_run_until_a_run_delivers(string outcome)
    {
        SeedTask(TaskStates.Ready, TaskKey, "Interrupted run", "Implement the task.");
        // Only the lease authority moves forward: the host is down past its deadline.
        var outage = TimeSpan.Zero;
        DateTime Now() => WallClockNow() + outage;
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 0, authorityNow: Now, leaseNow: Now);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var request = new RClaim(RunnerId, ProjectName, "dead-host", 1, "remote-runner", ActiveTaskKeys: []);
        var interrupted = await ClaimWithSuccessfulPreflightAsync(client, request);
        Assert.Equal(RClaimStatus.Claimed, interrupted.Status);
        Assert.DoesNotContain(AgentStudio.Runner.InterruptedRunWork.Heading, interrupted.RunSpec!.ModeFraming ?? "");

        outage = TimeSpan.FromMinutes(20);
        var release = InterruptedRelease(interrupted, outcome) with
        {
            SalvageBranch = SavedBranch, SalvageCommitSha = SavedSha, SalvageChangedFiles = 35,
        };
        Assert.Equal("Expired", (await client.ReleaseLeaseAsync(release, default)).Outcome);
        Assert.Equal("Expired", (await client.ReleaseLeaseAsync(release, default)).Outcome);

        var next = await ClaimOnOtherHostAsync(client, request);
        var saved = Assert.Single(ReadTimelineAt(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)),
            row => row.GetProperty("kind").GetString() == TimelineEventKinds.InterruptedWorkSaved);
        Assert.Contains(SavedSha, saved.GetProperty("summary").GetString());
        Assert.Equal("dead-host", saved.GetProperty("details").GetProperty("host").GetString());
        // The run starts from the integration branch and only reads about the work.
        Assert.Null(next.ContinuationBaseRef);
        var framing = next.RunSpec!.ModeFraming!;
        Assert.Contains(AgentStudio.Runner.InterruptedRunWork.Heading, framing);
        Assert.Contains($"refs/heads/{SavedBranch}", framing);
        Assert.Contains(SavedSha, framing);
        Assert.Contains("35 changed files", framing);

        var baseSha = new string('a', 40);
        var resultSha = new string('b', 40);
        var completed = await client.CompleteRunAsync(new RRemoteComplete(
            next.TaskKey!, next.Lease!.LeaseId, next.Lease.FencingToken, RunnerId, "Done",
            ResultSha: resultSha, AttemptChainId: next.Lease.LeaseId,
            Repository: "https://example.invalid/agent-studio.git",
            AttemptId: next.Lease.AttemptId, AuthorityEpoch: next.Lease.AuthorityEpoch,
            IdempotencyKey: "deliver-after-interruption", BaseSha: baseSha,
            ImmutableResultRef: Contract.FencedGitRefs.ImmutableResult(
                next.Lease.AttemptId!, next.Lease.FencingToken, resultSha),
            ArtifactManifestDigest: new string('d', 64)), default);
        Assert.Equal(TaskStates.AutoReview, completed!.TargetState);
        Assert.Equal(MoveJobStatus.Success, factory.Services.GetRequiredService<TaskStateMachine>()
            .MoveJob(TaskKey, TaskStates.Ready, _watchPath, TimelineActors.Human("operator")).Status);

        var afterDelivery = await ClaimOnOtherHostAsync(client, request);
        Assert.DoesNotContain(AgentStudio.Runner.InterruptedRunWork.Heading, afterDelivery.RunSpec!.ModeFraming ?? "");
    }

    [Fact]
    public async Task A_dead_run_without_saved_work_returns_to_Ready_without_a_section()
    {
        SeedTask(TaskStates.Ready, TaskKey, "Interrupted run", "Implement the task.");
        // Only the lease authority moves forward: the host is down past its deadline.
        var outage = TimeSpan.Zero;
        DateTime Now() => WallClockNow() + outage;
        using var factory = BuildFactory(remoteRequeueGraceSeconds: 0, authorityNow: Now, leaseNow: Now);
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await RegisterCodingRunnerAsync(client, http);
        await AssignRemoteAsync(http);
        await AddRepositoryUrlAsync(http, "https://example.invalid/agent-studio.git");
        var request = new RClaim(RunnerId, ProjectName, "dead-host", 1, "remote-runner", ActiveTaskKeys: []);
        var interrupted = await ClaimWithSuccessfulPreflightAsync(client, request);

        outage = TimeSpan.FromMinutes(20);
        Assert.Equal("Expired", (await client.ReleaseLeaseAsync(
            InterruptedRelease(interrupted, "authority-deadline-exhausted"), default)).Outcome);
        var next = await ClaimOnOtherHostAsync(client, request);

        Assert.DoesNotContain(AgentStudio.Runner.InterruptedRunWork.Heading, next.RunSpec!.ModeFraming ?? "");
        Assert.DoesNotContain(ReadTimelineAt(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)),
            row => row.GetProperty("kind").GetString() == TimelineEventKinds.InterruptedWorkSaved);

        // The dead host answers late with work: its attempt is superseded by now.
        await client.ReleaseLeaseAsync(InterruptedRelease(interrupted, "authority-deadline-exhausted") with
        {
            IdempotencyKey = "late-release", SalvageBranch = SavedBranch, SalvageCommitSha = SavedSha,
        }, default);
        Assert.DoesNotContain(ReadTimelineAt(Path.Combine(_watchPath, TaskStates.Progress, TaskKey)),
            row => row.GetProperty("kind").GetString() == TimelineEventKinds.InterruptedWorkSaved);
    }

    /// <summary>Polls like a daemon: one poll may return the dead run's card to Ready, a later one claims it.</summary>
    private static async Task<RClaimResponse> ClaimOnOtherHostAsync(RClient client, RClaim request)
    {
        for (var poll = 1; ; poll++)
        {
            var claim = await client.ClaimAsync(request with { Hostname = "other-host" }, default);
            if (claim.Status == RClaimStatus.Claimed) return claim;
            Assert.True(poll < 50, $"{claim.Status}: {claim.Message} {claim.AdmissionReason}");
            await Task.Delay(100);
        }
    }

    private static RRelease InterruptedRelease(RClaimResponse claim, string outcome) => new(
        claim.TaskKey!, claim.Lease!.LeaseId, claim.Lease.FencingToken, RunnerId, claim.Lease.AttemptId,
        claim.Lease.AuthorityEpoch, "interrupted-release", outcome);
}
