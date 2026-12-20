using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Operator;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class AcceptanceIntegrationRoundTripTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task GuardedRail_OptInIsLiveAndRecordsAcceptanceEvidence()
    {
        var sha = PublishDelivery("feature.cs", "class Feature {}");
        RunGit(_repo, "push", "-q", "origin", $"{sha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(sha, guarded: true, reviewedPaths: ["feature.cs"]);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        WriteVerifiedTree(card.FolderPath, sha, sha);
        var logger = new RecordingLogger<AcceptanceRailHostedService>();
        var records = new StudioDecisionStore(deps.Configuration,
            new ProjectRegistry(deps.Configuration, NullLogger<ProjectRegistry>.Instance));
        var decisionLog = new OperatorDecisionLog(null, TimeSpan.FromDays(1), decisions: records);
        var routine = Assert.Single(decisionLog.Append(OperatorDecisionFacts.FromTasks([card], _ => null)));
        Assert.NotNull(routine.DecisionId);
        Assert.Equal(StudioDecisionStatuses.Open, records.Read(routine.DecisionId!)!.Status);
        var rail = GuardedRail(deps, logger: logger, records: records);
        ParkedBlockerMarker.Write(card.FolderPath, ParkedBlockerCatalog.Build(TaskStates.HumanReview,
            RemoteDeliveryParkReason.CompletedReviewPark, VerificationFixtureAtUtc,
            LaneChangeCauses.ReviewVerdict, "Pass")!);
        deps.Scanner.InvalidateCache();
        deps.Settings.SetAcceptanceRail("Other project", true, 10);

        Assert.Equal(1, (await rail.RunOnceAsync()).Held);
        deps.Settings.SetAcceptanceRail(Project, true, 10);
        var ownerQuestion = records.Create("owner-question", Project, "Decide the product scope", [],
            new StudioDecisionPlaces { CardKeys = [TaskKey] },
            new StudioDecisionStep("requested", VerificationFixtureAtUtc, StudioDecisionStatuses.Open, null, null, []))!;
        Assert.Equal(1, (await rail.RunOnceAsync()).Held);
        records.ResolveOpen(ownerQuestion, new StudioDecisionStep("resolved", VerificationFixtureAtUtc,
            StudioDecisionStatuses.Decided, "approved", null, []));
        var accepted = await rail.RunOnceAsync();
        Assert.True(accepted.Accepted == 1, string.Join("\n", logger.Snapshot()));
        var moved = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Completed, moved.State);
        var entry = Assert.Single(deps.Timeline.ReadAll(moved.FolderPath),
            row => row.Kind == TimelineEventKinds.AcceptanceRailActed);
        Assert.Equal("acceptance-rail", entry.Actor);
        Assert.Equal(deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!.AttemptId, entry.Details!["reviewId"]);
        Assert.Equal(sha, entry.Details["integrationSha"]);
        Assert.Equal("acceptance-rail", moved.CompletionClaim!.Actor);
        if (Environment.GetEnvironmentVariable("JOB_RESULTS_DIR") is { } results)
        {
            Directory.CreateDirectory(results);
            File.WriteAllText(Path.Combine(results, "automatic-accept-timeline.json"),
                JsonSerializer.Serialize(entry, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("concept")]
    [InlineData("research")]
    [InlineData("docs")]
    [InlineData("stale")]
    [InlineData("stale-review")]
    [InlineData("tag")]
    [InlineData("unintegrated")]
    [InlineData("unverified")]
    [InlineData("owner-decision")]
    [InlineData("shortened-paths")]
    public async Task GuardedRail_IneligibleDeliveryStaysInHumanReview(string scenario)
    {
        var path = scenario == "docs" ? "README.md" : "feature.cs";
        var sha = PublishDelivery(path, "delivery");
        if (scenario != "unintegrated")
        {
            RunGit(_repo, "push", "-q", "origin", $"{sha}:refs/heads/develop");
            RunGit(_repo, "fetch", "-q", "origin", "develop");
        }
        var reviewedPaths = scenario == "shortened-paths"
            ? Enumerable.Range(0, 3673).Select(index => $"src/{index:D4}/" + new string('x', 160)).ToArray()
            : new[] { path };
        var deps = Build(sha, guarded: true, reviewedPaths: reviewedPaths,
            mode: scenario is "concept" or "research" ? scenario : TaskModes.Coding);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        if (scenario != "unverified") WriteVerifiedTree(card.FolderPath, sha, sha);
        if (scenario == "stale") BriefVersionStore.Record(card.FolderPath, "A new brief.");
        if (scenario == "stale-review")
        {
            var review = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;
            var pending = deps.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(TaskKey,
                "PROJ-FIXTURE", sha, review.SourceRunAttemptId, review.Subject.TaskRequirementsHash,
                review.Subject.ReviewPolicyHash, [], "fresh-review"));
            Assert.True(pending.Accepted, pending.Message);
            deps.Authority.SupersedeOpenReviewAttempts(_ => "The earlier review was superseded.");
        }
        if (scenario == "tag")
            TaskJsonFile.UpdateField(card.FolderPath, "tags", new[] { "hold-pilot" }, NullLogger.Instance);
        if (scenario == "owner-decision")
            ParkedBlockerMarker.Write(card.FolderPath, new ParkedBlockerRecord
            {
                BlockerType = ParkedBlockerCatalog.OperatorDecision,
                Condition = ParkedBlockerCatalog.ConditionFor(ParkedBlockerCatalog.OperatorDecision),
                Lane = TaskStates.HumanReview,
                ParkedAt = VerificationFixtureAtUtc,
                Reason = "Waiting for the owner.",
            });
        deps.Configuration["AcceptanceRail:HoldList:0"] = "hold-pilot";
        deps.Scanner.InvalidateCache();
        deps.Settings.SetAcceptanceRail(Project, true, 10);

        var snapshot = await GuardedRail(deps).RunOnceAsync();
        Assert.Equal(0, snapshot.Accepted);
        if (scenario != "unverified") Assert.Equal(1, snapshot.Held);
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.Equal(0, deps.Settings.Get(Project).AcceptanceRailUsedToday);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task GuardedRail_DailyCapSurvivesRestartAndOptOutTakesEffectNextPass()
    {
        var sha = PublishDelivery("feature.cs", "class Feature {}");
        RunGit(_repo, "push", "-q", "origin", $"{sha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        Deps deps = null!;
        for (var index = 0; index < 11; index++)
        {
            var slug = $"cap-{index:D2}";
            deps = Build(sha, guarded: true, slug: slug, taskKey: $"AGT-{9000 + index}",
                reviewedPaths: ["feature.cs"]);
            WriteVerifiedTree(deps.Scanner.FindJob(slug, _watchPath)!.FolderPath, sha, sha);
        }
        deps.Settings.SetAcceptanceRail(Project, true, 10);
        var logger = new RecordingLogger<AcceptanceRailHostedService>();
        var rail = GuardedRail(deps, logger: logger);
        var snapshot = await rail.RunOnceAsync();
        Assert.True(snapshot.Accepted == 10, string.Join("\n", logger.Snapshot()));
        Assert.Equal(1, snapshot.Held);
        Assert.Contains(logger.Snapshot(), row => row.Message.Contains("Daily acceptance cap of 10 reached"));
        var restartedSettings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, deps.Configuration);
        var restarted = GuardedRail(deps, restartedSettings);
        Assert.Equal(1, (await restarted.RunOnceAsync()).Held);
        Assert.Equal(10, restartedSettings.Get(Project).AcceptanceRailUsedToday);

        restartedSettings.SetAcceptanceRail(Project, false, 11);
        Assert.Equal(1, (await restarted.RunOnceAsync()).Held);
        restartedSettings.SetAcceptanceRail(Project, true, 11);
        Assert.Equal(1, (await restarted.RunOnceAsync()).Accepted);
    }

    private AcceptanceRailHostedService GuardedRail(Deps deps, ProjectSettingsService? settings = null,
        ILogger<AcceptanceRailHostedService>? logger = null, StudioDecisionStore? records = null)
        => new(deps.Scanner, deps.Integration, deps.Transitions,
            new TaskIntegrationRecoveryService(deps.Scanner, deps.Mutations, deps.States, deps.Timeline,
                NullLogger<TaskIntegrationRecoveryService>.Instance),
            new HumanReviewEscalation(deps.States, deps.Transitions, deps.Configuration,
                NullLogger<HumanReviewEscalation>.Instance, deps.Scanner),
            deps.Timeline, deps.Configuration, logger ?? NullLogger<AcceptanceRailHostedService>.Instance,
            attemptAuthority: deps.Authority, projectSettings: settings ?? deps.Settings, decisionRecords: records);
}
