extern alias Runner;

using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AgentStudio.Integration;
using AgentStudio.Pipeline;
using AgentStudio.Review;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

using RClient = Runner::AgentRunner.TaskServerClient;
using RClaimStatus = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimStatus;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5878: card MR-B depends on MR-A. The delivery of MR-A was integrated, then a
/// person continued MR-A, so the dependency is open again. Claim, capacity (the
/// source of <c>studio-op why</c>) and board answer the same for each round of MR-B.
/// </summary>
public sealed partial class LeasePlacementEndpointsTests
{
    private const string Dependency = "MR-A";
    private const string Dependent = "MR-B";
    private static readonly string DeliverySha = new('b', 40);

    [Fact]
    public async Task Merge_round_is_claimed_while_its_dependency_is_open_and_then_frees_the_dependency()
    {
        SeedMergeRoundCards(TaskStates.AutoReview);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareMergeRoundHostAsync(factory, http, client);
        await StartConflictRoundAsync(factory);

        Assert.Equal((false, "merge-round"), await BoardWaitAsync(http));
        Assert.DoesNotContain(await WaitBlocksAsync(http), block => block.Contains(Dependency, StringComparison.Ordinal));
        var claimed = await ClaimWithSuccessfulPreflightAsync(client, Claim("merge-round"));
        Assert.Equal(RClaimStatus.Claimed, claimed.Status);
        Assert.Equal(Dependent, claimed.JobId);

        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var timeline = factory.Services.GetRequiredService<TimelineLog>();
        var card = scanner.FindJob(Dependent, _watchPath)!;
        var row = Assert.Single(timeline.ReadAll(card.FolderPath),
            item => item.Kind == TimelineEventKinds.MergeRoundStartedWithOpenDependency);
        Assert.Equal(Dependency, row.Details!["dependencies"]);
        Assert.Contains($"{Dependency} ({TaskStates.Ready})", row.Summary, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(row.RunId));

        // MR-A delivers again and touches the reserved file: it waits until MR-B is merged.
        var dependency = scanner.FindJob(Dependency, _watchPath)!;
        var recovery = new IntegrationConflictRecovery(_ => "tip", (_, _, _) => false, _ => ["shared.cs"],
            _ => scanner.ScanAllJobs(), timeline);
        var merged = new List<string>();
        var coordinator = new RemoteDeliveryIntegrationCoordinator(request =>
        {
            merged.Add(request.JobId);
            return Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged));
        }, NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, conflictRecovery: recovery);
        var waiting = MergeRequest(dependency, new string('a', 40), DateTimeOffset.UnixEpoch.AddHours(1));
        Assert.Empty(recovery.Eligible([waiting]));
        var first = coordinator.EnqueueAsync(waiting);
        var second = coordinator.EnqueueAsync(MergeRequest(card, new string('c', 40), DateTimeOffset.UnixEpoch.AddHours(2)));
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal([Dependent, Dependency], merged);
        Assert.Null(IntegrationConflictRecovery.ReadReservation(card));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Finding_round_and_first_run_wait_for_the_open_dependency(bool findingRound)
    {
        SeedMergeRoundCards(findingRound ? TaskStates.AutoReview : TaskStates.Ready);
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        using var client = new RClient(http, RunnerId);
        await PrepareMergeRoundHostAsync(factory, http, client);
        if (findingRound)
        {
            // An earlier conflict round left its receipt; the review then sent the card back with findings.
            var reviewed = factory.Services.GetRequiredService<TaskScannerService>().FindJob(Dependent, _watchPath)!;
            Assert.Null(IntegrationConflictRecovery.PrepareQueued(
                MergeRequest(reviewed, DeliverySha, DateTimeOffset.UnixEpoch), DeliverySha, SharedFileConflict()));
            Assert.Equal(MoveJobStatus.Success, factory.Services.GetRequiredService<TaskStateMachine>().MoveJob(
                Dependent, TaskStates.Ready, _watchPath, transitionCause: LaneChangeCauses.QualityLoop).Status);
        }

        Assert.Equal((true, "delivery-integration"), await BoardWaitAsync(http));
        Assert.Contains(await WaitBlocksAsync(http), block => block.Contains($"waits for {Dependency}", StringComparison.Ordinal));
        // MR-B is first in the lane, but the claim passes it and takes its dependency.
        var claimed = await ClaimWithSuccessfulPreflightAsync(client, Claim("dependency-first"));
        Assert.Equal(RClaimStatus.Claimed, claimed.Status);
        Assert.Equal(Dependency, claimed.JobId);
    }

    private void SeedMergeRoundCards(string dependentState)
    {
        SeedTask(dependentState, Dependent, order: 1);
        SeedTask(TaskStates.Ready, Dependency, order: 2);
        var dependent = Path.Combine(_watchPath, dependentState, Dependent);
        var dependency = Path.Combine(_watchPath, TaskStates.Ready, Dependency);
        PatchCard(dependent, card =>
        {
            card["key"] = Dependent;
            card["references"] = new JsonObject { ["dependsOn"] = new JsonArray(Dependency) };
        });
        PatchCard(dependency, card => card["key"] = Dependency);
        WriteWebJson(Path.Combine(dependency, "pending-intent.json"),
            new PendingIntent { Prompt = "Add one more case.", Author = "human:local-default" });
        if (dependentState != TaskStates.AutoReview) return;
        ReviewSubjectStore.Write(dependent, new ReviewSubjectRecord
        {
            TaskKey = Dependent, RunAttemptId = "run-b", AttemptChainId = "chain-b", ResultSha = DeliverySha,
            ResultRef = "refs/heads/results/b", ImmutableResultRef = "refs/heads/results/b",
            CompletedAtUtc = DateTimeOffset.UnixEpoch,
        });
        ReviewVerificationStore.Write(dependent, new ReviewVerificationRecord
        {
            TaskKey = Dependent, Outcome = "Pass", ResultSha = DeliverySha, VerifiedAtUtc = DateTimeOffset.UnixEpoch,
        });
    }

    private static void WriteWebJson<T>(string path, T value) => File.WriteAllText(path,
        System.Text.Json.JsonSerializer.Serialize(value,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));

    private static async Task PrepareMergeRoundHostAsync(WebApplicationFactory<Program> factory, HttpClient http, RClient client)
    {
        await RegisterCodingRunnerAsync(client, http, null);
        await AssignAsync(http, ProjectName);
        await AddRepositoryUrlAsync(http, "https://github.com/example/lease-placement.git");
        factory.Services.GetRequiredService<AgentStudio.Tasks.TaskIndexCache>().ForceRefresh();
    }

    private async Task StartConflictRoundAsync(WebApplicationFactory<Program> factory)
    {
        var services = factory.Services;
        var scanner = services.GetRequiredService<TaskScannerService>();
        var round = await new IntegrationAgentRoundService(scanner, services.GetRequiredService<TaskMutationService>(),
                services.GetRequiredService<TaskStateMachine>(), services.GetRequiredService<TimelineLog>(),
                NullLogger<IntegrationAgentRoundService>.Instance)
            .TryStartAsync(MergeRequest(scanner.FindJob(Dependent, _watchPath)!, null, DateTimeOffset.UnixEpoch),
                SharedFileConflict());
        Assert.True(round.Started, round.Reason);
    }

    private RemoteDeliveryIntegrationRequest MergeRequest(TaskInfo card, string? sha, DateTimeOffset deliveredAt)
        => new(ProjectName, card.Id, card.FolderPath, _watchPath, "develop", IntegrationStrategies.DirectMerge,
            PipelineTypes.Task, deliveredAt) { ReviewedResultSha = sha };

    private static MergeIntoIntegrationResult SharedFileConflict() => new(MergeIntoIntegrationOutcome.AgentRoundRequired,
        null, "Net-change replay conflicted.", ["shared.cs"], [], new string('d', 40));

    private static async Task<(bool Waiting, string? Rule)> BoardWaitAsync(HttpClient http)
    {
        var board = JsonNode.Parse(await http.GetStringAsync("/api/tasks/grouped"))!;
        var wait = board["ready"]!.AsArray().Single(card => (string?)card!["id"] == Dependent)!["waitsOn"]!;
        return ((bool?)wait["blocked"] == true, (string?)Assert.Single(wait["items"]!.AsArray())!["fulfillmentRule"]);
    }

    private static async Task<string[]> WaitBlocksAsync(HttpClient http)
    {
        var report = JsonNode.Parse(await http.GetStringAsync("/api/operator/coding-capacity"))!;
        var cards = Assert.Single(report["projects"]!.AsArray())!["cards"]!.AsArray();
        return cards.Single(card => (string?)card!["cardKey"] == Dependent)!["blocks"]!.AsArray()
            .Select(block => block!.ToJsonString()).ToArray();
    }
}
