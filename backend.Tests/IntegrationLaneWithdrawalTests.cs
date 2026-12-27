using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Gates;
using AgentStudio.Integration;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5487: a delivery whose card a person or an operator took out of its lane
/// is not published. The deliveries here reach the integration lane through the
/// per-task handoff of a fast project, so they carry no review attempt and share
/// one post-merge train, as on 27.12.2026. Every test merges and pushes with
/// real Git.
/// </summary>
[Trait("Category", "MachineBound")]
public sealed class IntegrationLaneWithdrawalTests : BatchGatePilotServiceTests
{
    [Fact]
    public async Task Second_card_of_a_compiled_train_that_was_escalated_is_not_merged()
    {
        using var lane = OpenLane();
        var first = Seed(lane, "TRAIN-A", "src/a.cs");
        var second = Seed(lane, "TRAIN-B", "src/b.cs");
        // After the combined compile and before the second card's own integration.
        var moved = OnFirstPublication(lane, () => MoveAsync(lane, second.Key, TaskStates.Escalated));

        await RunTrainAsync(lane, first, second);
        await moved;

        Assert.Contains("src/a.cs", PublishedFiles());
        Assert.DoesNotContain("src/b.cs", PublishedFiles());
        Assert.Equal(TaskStates.HumanReview, Card(lane, first).State);
        AssertWithdrawn(lane, second, TaskStates.Escalated);
        // The merge of the first card is done; moving that card does not undo it.
        Assert.Contains(DeliveryLaneRule.AlreadyMergingNotice, await MoveAsync(lane, first.Key, TaskStates.Escalated));
    }

    [Fact]
    public async Task Card_that_leaves_while_its_gate_runs_is_not_pushed()
    {
        using var lane = OpenLane();
        var card = Seed(lane, "GATED", "src/gated.cs");
        var tip = RemoteTip();
        string? answer = null;
        _gate.Merge = request =>
        {
            answer ??= MoveAsync(lane, card.Key, TaskStates.Escalated).GetAwaiter().GetResult();
            return Green(request.ExpectedSha);
        };

        await RunTrainAsync(lane, card);

        Assert.Equal("", answer);
        Assert.Equal(tip, RemoteTip());
        AssertWithdrawn(lane, card, TaskStates.Escalated);
    }

    [Fact]
    public async Task Reviewed_delivery_whose_card_leaves_while_its_gate_runs_is_not_pushed()
    {
        using var lane = OpenLane();
        var card = Seed(lane, "REVIEWED", "src/reviewed.cs");
        var info = Card(lane, card);
        var tip = RemoteTip();
        var moved = 0;
        _gate.Merge = request =>
        {
            if (Interlocked.Exchange(ref moved, 1) == 0)
                MoveAsync(lane, card.Key, TaskStates.Escalated).GetAwaiter().GetResult();
            return Green(request.ExpectedSha);
        };

        // The settled review itself queues this delivery, not the handoff of the batch gate.
        var result = await lane.Get<RemoteDeliveryIntegrationCoordinator>().EnqueueAsync(
            new RemoteDeliveryIntegrationRequest(ProjectName, info.Id, info.FolderPath, info.WatchPath, "develop",
                IntegrationStrategies.DirectMerge, PipelineTypes.Task, _clock, card.ReviewAttemptId)).WaitAsync(HangGuard);

        Assert.Equal(1, moved);
        Assert.Equal(AcceptedIntegrationFailureCodes.CardLeftLane, result.FailureCode);
        Assert.Equal(tip, RemoteTip());
        AssertWithdrawn(lane, card, TaskStates.Escalated);
    }

    [Fact]
    public async Task Waiting_card_that_leaves_is_out_of_the_queue_at_once()
    {
        using var lane = OpenLane();
        var card = Seed(lane, "WAITING", "src/waiting.cs");
        var coordinator = lane.Get<RemoteDeliveryIntegrationCoordinator>();
        var pilot = lane.Get<BatchGatePilotService>();
        coordinator.HoldForStartupRecovery(HangGuard);
        pilot.WaitForFlightsInTick = false;
        await pilot.TickAsync(CancellationToken.None);
        await WaitForAsync(() => coordinator.HoldsDelivery(ProjectName, card.Key));

        await MoveAsync(lane, card.Key, TaskStates.Escalated);

        // The queue still waits for its start, so nothing but the move took the delivery out.
        AssertWithdrawn(lane, card, TaskStates.Escalated);
        coordinator.ReleaseStartupRecovery();
        await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None).WaitAsync(HangGuard);
        Assert.DoesNotContain("src/waiting.cs", PublishedFiles());
    }

    [Fact]
    public async Task Red_gate_of_a_card_that_left_is_no_failure()
    {
        using var lane = OpenLane();
        var card = Seed(lane, "RED", "src/red.cs");
        var tip = RemoteTip();
        var moved = 0;
        _gate.Merge = request =>
        {
            if (Interlocked.Exchange(ref moved, 1) == 0)
                MoveAsync(lane, card.Key, TaskStates.Backlog).GetAwaiter().GetResult();
            return Green(request.ExpectedSha) with { Verdict = BuildTestGateVerdict.Fail, ExitCode = 1 };
        };

        await RunTrainAsync(lane, card);

        Assert.Equal(tip, RemoteTip());
        AssertWithdrawn(lane, card, TaskStates.Backlog);
    }

    [Fact]
    public async Task Middle_card_that_leaves_a_train_of_three_takes_only_its_own_commits_along()
    {
        using var lane = OpenLane();
        var first = Seed(lane, "THREE-A", "src/a.cs");
        var middle = Seed(lane, "THREE-B", "src/b.cs");
        var last = Seed(lane, "THREE-C", "src/c.cs");
        var moved = OnFirstPublication(lane, () => MoveAsync(lane, middle.Key, TaskStates.Escalated));

        await RunTrainAsync(lane, first, middle, last);
        await moved;

        var published = PublishedFiles();
        Assert.Contains("src/a.cs", published);
        Assert.DoesNotContain("src/b.cs", published);
        Assert.Contains("src/c.cs", published);
        Assert.DoesNotContain(middle.ResultSha, Git(_origin, "rev-list", "refs/heads/develop"));
        Assert.Equal(TaskStates.HumanReview, Card(lane, first).State);
        Assert.Equal(TaskStates.HumanReview, Card(lane, last).State);
        AssertWithdrawn(lane, middle, TaskStates.Escalated);
        // The published tree of the third card never contained the second one, so it was compiled for itself.
        Assert.Contains(_gate.Requests, request => request.ExpectedSha is { } sha
            && TreeOf(sha) == TreeOf(RemoteTip()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Move_after_the_push_started_is_told_that_the_delivery_is_merged(bool batchMove)
    {
        using var lane = OpenLane();
        var card = Seed(lane, "PUSHED", "src/pushed.cs");
        var started = Path.Combine(_workspace, "push-started");
        var release = Path.Combine(_workspace, "push-release");
        // Holds the one real push open until the move was answered.
        var hook = Path.Combine(_origin, "hooks", "pre-receive");
        File.WriteAllText(hook, $"#!/bin/sh\ntouch '{started}'\ni=0\n"
            + $"while [ ! -f '{release}' ] && [ $i -lt 600 ]; do sleep 0.05; i=$((i+1)); done\nexit 0\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var train = RunTrainAsync(lane, card);
        await WaitForAsync(() => File.Exists(started));
        var answer = batchMove
            ? (await lane.Get<TaskTransitionService>().MoveBatchItemAsync(new BatchMoveItem
                { JobId = card.Key, WatchPath = _watchPath, TargetState = TaskStates.Escalated },
                cause: "human:local-default")).Message
            : JsonDocument.Parse(await MoveAsync(lane, card.Key, TaskStates.Escalated))
                .RootElement.GetProperty("message").GetString();
        File.WriteAllText(release, "");
        await train;

        Assert.Equal("This delivery is already being merged into develop. Moving the card does not stop it.", answer);
        Assert.Contains("src/pushed.cs", PublishedFiles());
        Assert.Equal(TaskStates.Escalated, Card(lane, card).State);
        Assert.Contains(Timeline(lane, card), row => row.Kind == TimelineEventKinds.IntegrationSucceeded);
        Assert.DoesNotContain(Timeline(lane, card), row => row.Kind == TimelineEventKinds.IntegrationWithdrawn);
    }

    [Fact]
    public async Task Card_that_returns_is_merged_without_a_new_review()
    {
        using var lane = OpenLane();
        var first = Seed(lane, "BACK-A", "src/a.cs");
        var second = Seed(lane, "BACK-B", "src/b.cs");
        var moved = OnFirstPublication(lane, () => MoveAsync(lane, second.Key, TaskStates.Escalated));
        await RunTrainAsync(lane, first, second);
        await moved;
        AssertWithdrawn(lane, second, TaskStates.Escalated);
        // The queue also forgets the card while it is away.
        await TickAsync(lane);

        await MoveAsync(lane, second.Key, TaskStates.AutoReview);
        await TickAsync(lane);
        await TickAsync(lane);

        Assert.Contains("src/b.cs", PublishedFiles());
        Assert.Equal(TaskStates.HumanReview, Card(lane, second).State);
        Assert.Equal(second.ReviewAttemptId, lane.Get<AttemptAuthorityService>()
            .GetTaskProjection(second.Key).CurrentReviewAttempt!.AttemptId);
        Assert.Single(Timeline(lane, second), row => row.Kind == TimelineEventKinds.IntegrationWithdrawn);
    }

    [Theory]
    [InlineData(TaskStates.Escalated, true)]
    [InlineData(TaskStates.HumanReview, false)]
    public async Task Catalog_retry_is_merged_only_from_its_source_lane(string cardLane, bool merged)
    {
        using var lane = OpenLane();
        _clock = _clock.AddMinutes(1);
        var card = SeedMember(lane.Factory, "CATALOG", "src/catalog.cs", initialState: cardLane, settleReview: false);
        var info = Card(lane, card);

        var result = await lane.Get<RemoteDeliveryIntegrationCoordinator>().EnqueueAsync(
            new RemoteDeliveryIntegrationRequest(ProjectName, info.Id, info.FolderPath, info.WatchPath, "develop",
                IntegrationStrategies.DirectMerge, PipelineTypes.Task, _clock,
                CatalogRetrySourceLane: TaskStates.Escalated)).WaitAsync(HangGuard);

        Assert.Equal(merged, result.Outcome.IsSuccessfulIntegration());
        Assert.Equal(merged, PublishedFiles().Contains("src/catalog.cs"));
    }

    /// <summary>One entry names the move; no failure, no round, no step and no charge is recorded.</summary>
    private void AssertWithdrawn(Lane lane, SeededMember member, string target)
    {
        var card = Card(lane, member);
        Assert.Equal(target, card.State);
        var rows = Timeline(lane, member);
        var entry = Assert.Single(rows, row => row.Kind == TimelineEventKinds.IntegrationWithdrawn);
        Assert.Equal($"The card moved from {TaskStates.AutoReview} to {target} before its delivery was merged. "
            + "The delivery was not merged into develop.", entry.Summary);
        Assert.Equal("human:local-default", entry.Details!["movedBy"]);
        Assert.DoesNotContain(rows, row => row.Kind is TimelineEventKinds.IntegrationFailed
            or TimelineEventKinds.IntegrationSucceeded or TimelineEventKinds.IntegrationRecoveryQueued
            or "gate-result-superseded");
        Assert.Equal("ejected", IntegrationLaneEvents.Read(card.FolderPath)
            .Last(row => row.Outcome == DeliveryLaneRule.WithdrawnOutcome).Kind);
        Assert.DoesNotContain(lane.Get<PipelineExecutionLog>().Read(card.FolderPath)?.Steps ?? [],
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId && step.Status == PipelineStepStatus.Failed);
        Assert.False(lane.Get<RemoteDeliveryIntegrationCoordinator>().HoldsDelivery(ProjectName, member.Key));
    }

    private IReadOnlyList<TimelineEvent> Timeline(Lane lane, SeededMember member)
        => lane.Get<TimelineLog>().ReadAll(Card(lane, member).FolderPath);

    private string TreeOf(string sha)
        => Git(_repo, "rev-parse", "--verify", "-q", sha + "^{tree}").Trim();

    private static async Task TickAsync(Lane lane)
    {
        var pilot = lane.Get<BatchGatePilotService>();
        await pilot.TickAsync(CancellationToken.None);
        await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None).WaitAsync(HangGuard);
    }

    // The production store: the folder stays, so a lane move alone does not hide
    // the delivery from a merge that is already on its way.
    private protected override string SeedFolder(string state, string key)
        => TaskStorageLayout.JobDir(_watchPath, 1, key);

    private TaskInfo Card(Lane lane, SeededMember member)
        => lane.Get<TaskScannerService>().FindJob(member.Key, _watchPath)!;

    private sealed record Lane(WebApplicationFactory<Program> Factory, HttpClient Client) : IDisposable
    {
        public T Get<T>() where T : notnull => Factory.Services.GetRequiredService<T>();
        public void Dispose() { Client.Dispose(); Factory.Dispose(); }
    }

    private Lane OpenLane()
    {
        var factory = BuildFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        WithBuildStep();
        EnableBatchGate(factory, 8, "code");
        factory.Services.GetRequiredService<ProjectSettingsService>()
            .SetTestingStrategy(ProjectName, TestingStrategies.Fast);
        _gate.FallbackAsync = (request, _) => Task.FromResult(Green(request.ExpectedSha));
        _gate.Merge = request => Green(request.ExpectedSha);
        return new Lane(factory, client);
    }

    private SeededMember Seed(Lane lane, string key, string path)
    {
        _clock = _clock.AddMinutes(1);
        return SeedMember(lane.Factory, key, path);
    }

    /// <summary>Queues every card before the lane picks its first, so they share one train.</summary>
    private async Task RunTrainAsync(Lane lane, params SeededMember[] members)
    {
        var coordinator = lane.Get<RemoteDeliveryIntegrationCoordinator>();
        var pilot = lane.Get<BatchGatePilotService>();
        coordinator.HoldForStartupRecovery(HangGuard);
        pilot.WaitForFlightsInTick = false;
        await pilot.TickAsync(CancellationToken.None);
        await WaitForAsync(() => members.All(member => coordinator.HoldsDelivery(ProjectName, member.Key)));
        coordinator.ReleaseStartupRecovery();
        await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None).WaitAsync(HangGuard);
    }

    private static Task OnFirstPublication(Lane lane, Func<Task> act)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        lane.Get<MergeIntoDevelopRunner>().Published += _ =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            try
            {
                act().GetAwaiter().GetResult();
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        };
        return done.Task.WaitAsync(HangGuard);
    }

    private static async Task<string> MoveAsync(Lane lane, string key, string target)
    {
        using var response = await lane.Client.PostAsJsonAsync($"/api/tasks/{key}/move",
            new { targetState = target, reason = "The owner needs a decision first." });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return body;
    }

    private string[] PublishedFiles()
        => Git(_origin, "ls-tree", "-r", "--name-only", "refs/heads/develop").Split('\n');
}
