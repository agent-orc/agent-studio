using System.Diagnostics;
using System.Net;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Git;
using AgentStudio.Integration;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5864: the delivery read of a card and the record of its stops at the merge.</summary>
public sealed class CardDeliveryTests : IDisposable
{
    private static readonly DateTimeOffset Day = new(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "card-delivery-" + Guid.NewGuid().ToString("N"));
    private string Jobs => Path.Combine(_root, "jobs");
    private string Repo => Path.Combine(_root, "repo");
    private IConfiguration _config = null!;
    private TaskScannerService _scanner = null!;

    public CardDeliveryTests() => Directory.CreateDirectory(Repo);

    // ---- The record of stops -------------------------------------------------

    [Fact, Trait("Category", "MachineBound")]
    public void A_stop_names_the_files_and_only_the_cards_that_changed_them_after_the_base()
    {
        var (git, card, delivery) = Conflict();
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var result = git.MergeBranchIntoIntegration(Repo, "task/AGT-2", "develop");
        Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, result.Outcome);

        MergeStopLog.Record(timeline, git, card, "develop", delivery, result, NullLogger.Instance);

        var stop = Assert.Single(MergeStopLog.Read(timeline.ReadAll(card.FolderPath), null, "AGT-2"));
        Assert.Equal(["shared.cs"], stop.Files);
        // AGT-1 changed the file before the base, AGT-5 changed another file, AGT-2 is the card itself.
        Assert.Equal(["AGT-4", "AGT-3"], stop.ChangedBy);
        Assert.Equal((delivery, Git("rev-parse", "develop")), (stop.DeliverySha, stop.DevelopSha));
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task The_merge_runner_records_one_row_for_each_stop()
    {
        var (git, card, delivery) = Conflict();
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        pipeline.Begin(card.FolderPath, PipelineCatalogue.Standard, card.ProjectName, card.Id);
        var runner = new MergeIntoDevelopRunner(git, pipeline, NullLogger<MergeIntoDevelopRunner>.Instance,
            taskScanner: _scanner, timeline: timeline);
        async Task Merge() => Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, (await runner.RunAsync(
            card.ProjectName, card.Id, card.FolderPath, Jobs, "develop", CancellationToken.None)).Outcome);

        await Merge();
        await Merge();
        AssertStopRow(Assert.Single(StopRows(timeline, card.FolderPath)), delivery);

        Commit("task/AGT-2", "shared.cs", "second delivery\n", "AGT-2: next round");
        await Merge();
        var rows = StopRows(timeline, card.FolderPath);
        Assert.Equal(2, rows.Length);
        AssertStopRow(rows[1], Git("rev-parse", "task/AGT-2"));
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task The_agent_round_records_one_row_for_a_conflict_it_receives()
    {
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(Jobs, state));
        var (git, card, delivery) = Conflict(TaskStates.AutoReview);
        ReviewSubjectStore.Write(card.FolderPath, Subject(card) with { ResultSha = delivery });
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var notifier = new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance);
        var mutations = new TaskMutationService(_scanner,
            new ClientIdentityStore(_config, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(_config, NullLogger<ProjectRegistry>.Instance), notifier,
            NullLogger<TaskMutationService>.Instance);
        var states = new TaskStateMachine(_scanner, NullLogger<TaskStateMachine>.Instance, notifier: notifier, timeline: timeline);
        var service = new IntegrationAgentRoundService(_scanner, mutations, states, timeline,
            NullLogger<IntegrationAgentRoundService>.Instance, git: git);
        var request = new RemoteDeliveryIntegrationRequest(card.ProjectName, card.Id, card.FolderPath, Jobs,
            "develop", IntegrationStrategies.DirectMerge, PipelineTypes.Task, Day);
        // The queued-delivery precheck hands over a conflict that the merge runner never saw.
        var conflict = git.MergeBranchIntoIntegration(Repo, "task/AGT-2", "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, conflict.Outcome);

        var started = await service.TryStartAsync(request, conflict);
        Assert.True(started.Started, started.Reason);
        // The same conflict again, as after a restart, starts no second round and records no second stop.
        Assert.False((await service.TryStartAsync(request, conflict)).Started);

        AssertStopRow(Assert.Single(StopRows(timeline, _scanner.FindJob(card.Id, Jobs)!.FolderPath)), delivery);
    }

    private static TimelineEvent[] StopRows(TimelineLog timeline, string folder)
        => timeline.ReadAll(folder).Where(row => row.Kind == TimelineEventKinds.MergeStopped).ToArray();

    private void AssertStopRow(TimelineEvent row, string delivery)
    {
        Assert.Equal("shared.cs", row.Details!["files"]);
        Assert.Equal("AGT-4, AGT-3", row.Details["changedBy"]);
        Assert.Equal((delivery, Git("rev-parse", "develop")), (row.Details["resultSha"], row.Details["integrationTipSha"]));
    }

    [Fact, Trait("Category", "MachineBound")]
    public void A_retry_adds_no_second_stop_also_after_develop_moved()
    {
        var (git, card, delivery) = Conflict();
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        void Merge(string sha) => MergeStopLog.Record(timeline, git, card, "develop", sha,
            git.MergeBranchIntoIntegration(Repo, "task/AGT-2", "develop"), NullLogger.Instance);
        Merge(delivery);
        Merge(delivery);
        // An unrelated change moves develop. The same lines still clash.
        Commit("develop", "other.cs", "moved\n", "AGT-6: another file");
        Merge(delivery);
        Assert.Single(StopRows(timeline, card.FolderPath));

        Commit("task/AGT-2", "shared.cs", "second delivery\n", "AGT-2: next round");
        Merge(Git("rev-parse", "task/AGT-2"));
        Assert.Equal(2, StopRows(timeline, card.FolderPath).Length);
    }

    [Fact]
    public void A_retry_of_the_same_delivery_with_the_same_result_adds_no_second_stop()
    {
        var card = Seed("AGT-2", TaskStates.HumanReview, []);
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        void Merge(char delivery, char tip, params string[] files) => MergeStopLog.Record(timeline, null, card, "develop", Sha(delivery),
            MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Conflict) with
                { PreviousIntegrationSha = Sha(tip), ConflictedFiles = files }, NullLogger.Instance);
        int Stops() => MergeStopLog.Read(timeline.ReadAll(card.FolderPath), null, "AGT-2").Count;
        Merge('a', 'b', "a.cs", "b.cs");
        Merge('a', 'b', "b.cs", "a.cs");
        Merge('a', 'c', "a.cs", "b.cs");
        Assert.Equal(1, Stops());
        Merge('a', 'c', "a.cs");
        Merge('d', 'c', "a.cs");
        Assert.Equal(3, timeline.ReadAll(card.FolderPath).Count(row => row.Kind == TimelineEventKinds.MergeStopped));
        Assert.Equal(3, Stops());
        // A merge that did not stop is no stop.
        MergeStopLog.Record(timeline, null, card, "develop", Sha('e'),
            MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged), NullLogger.Instance);
        Assert.Equal(3, Stops());
    }

    [Fact]
    public void A_stop_whose_write_failed_is_recorded_by_the_next_attempt()
    {
        var card = Seed("AGT-2", TaskStates.HumanReview, []);
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        void Merge() => MergeStopLog.Record(timeline, null, card, "develop", Sha('a'),
            MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Conflict) with
                { PreviousIntegrationSha = Sha('b'), ConflictedFiles = ["a.cs"] }, NullLogger.Instance);
        var logs = Path.Combine(card.FolderPath, "logs");
        Directory.Delete(logs, recursive: true);
        File.WriteAllText(logs, "a file where the folder belongs");
        Merge();
        Assert.Empty(timeline.ReadAll(card.FolderPath));

        File.Delete(logs);
        Merge();
        Assert.Single(timeline.ReadAll(card.FolderPath));
    }

    [Fact, Trait("Category", "MachineBound")]
    public void A_stop_whose_range_cannot_be_read_keeps_its_files_and_names_no_cards()
    {
        var (git, card, _) = Conflict();
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        MergeStopLog.Record(timeline, git, card, "develop", Sha('f'),
            MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Conflict) with
                { PreviousIntegrationSha = Git("rev-parse", "develop"), ConflictedFiles = ["shared.cs"] }, NullLogger.Instance);
        var stop = Assert.Single(MergeStopLog.Read(timeline.ReadAll(card.FolderPath), null, "AGT-2"));
        Assert.Equal(["shared.cs"], stop.Files);
        Assert.Null(stop.ChangedBy);
    }

    [Fact]
    public void Older_stops_come_from_the_recovery_rows_and_the_conflict_reports()
    {
        TimelineEvent Row(int hour, string kind, params (string Key, string Value)[] details) => new()
        {
            Ts = Day.AddHours(hour).UtcDateTime, Kind = kind, Actor = "system", Summary = "x",
            Details = details.ToDictionary(item => item.Key, item => item.Value),
        };
        TimelineEvent[] ledger =
        [
            Row(1, TimelineEventKinds.IntegrationRecoveryQueued, ("resultSha", Sha('a')), ("integrationTipSha", Sha('b')),
                ("conflictedFiles", "a.cs, b.cs"), ("involvedCards", "AGT-3, AGT-2")),
            Row(5, TimelineEventKinds.IntegrationFailed, ("reason", "merge-conflict")),
            Row(9, TimelineEventKinds.IntegrationFailed, ("reason", "gate-red")),
        ];
        var pipeline = new PipelineExecutionRecord
        {
            Steps = [new PipelineStepExecution
            {
                StepId = "merge", CompletedAt = Day.AddHours(1).AddMinutes(2).UtcDateTime,
                ConflictReport = new() { DeliverySha = Sha('a'), IntegrationTipSha = Sha('b'),
                    IntegrationBranch = "develop", ConflictedFiles = ["a.cs", "b.cs"] },
            }],
        };
        var stops = MergeStopLog.Read(ledger, pipeline, "AGT-2");
        Assert.Equal(2, stops.Count);
        Assert.Equal(["a.cs", "b.cs"], stops[0].Files);
        Assert.Equal(["AGT-3"], stops[0].ChangedBy);
        Assert.Null(stops[1].Files);
        Assert.Null(stops[1].ChangedBy);
    }

    // ---- The read ------------------------------------------------------------

    [Fact]
    public async Task Two_stops_and_a_repair_card_are_read_with_files_cards_and_the_merge_time()
    {
        var card = Seed("AGT-20", TaskStates.HumanReview, [
            Stop(1, 'a', "src/a.cs\nsrc/b.cs", "AGT-31, AGT-32, AGT-33, AGT-34, AGT-35, AGT-36, AGT-37, AGT-38"),
            Stop(5, 'b', "src/a.cs", "AGT-40"),
        ]);
        var repair = Seed("AGT-21", TaskStates.Completed, [Row(11, TimelineEventKinds.IntegrationSucceeded)],
            IntegrationConflictOwnership.SourceFor(card, "develop"));
        IntegrationConflictOwnership.WriteQuarantine(card, new QuarantinedIntegrationDelivery(1, "repair-recorded",
            Subject(card), MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Conflict) with { PreviousIntegrationSha = Sha('c') },
            "develop", ["src/a.cs"], repair.Id, repair.CreationSource!, null));

        await using var factory = Factory();
        var data = await Read(factory, "AGT-20", IntegrationStatuses.Integrated);

        var lanes = data.GetProperty("lanes").EnumerateArray().ToArray();
        Assert.Equal(["AGT-20", "AGT-21"], lanes.Select(lane => lane.GetProperty("key").GetString()));
        Assert.True(lanes[1].GetProperty("repair").GetBoolean());
        var stops = lanes[0].GetProperty("stops").EnumerateArray().ToArray();
        Assert.Equal(2, stops.Length);
        Assert.Equal(["src/a.cs", "src/b.cs"], Strings(stops[0], "files"));
        Assert.Equal(["AGT-31", "AGT-32", "AGT-33", "AGT-34", "AGT-35", "AGT-36"], Strings(stops[0], "changedBy"));
        Assert.Equal(2, stops[0].GetProperty("moreCards").GetInt32());
        Assert.Equal(["AGT-40"], Strings(stops[1], "changedBy"));
        var merge = data.GetProperty("merge");
        Assert.Equal("AGT-21", merge.GetProperty("throughKey").GetString());
        Assert.Equal(Day.AddHours(11), merge.GetProperty("at").GetDateTimeOffset());
    }

    [Fact]
    public async Task A_card_without_a_delivery_and_a_document_card_read_without_invented_steps()
    {
        Seed("AGT-22", TaskStates.Ready, []);
        Seed("AGT-23", TaskStates.HumanReview, [Row(3, TimelineEventKinds.IntegrationSucceeded)], mode: "concept");
        await using var factory = Factory();

        var never = await Read(factory, "AGT-22", null);
        Assert.Equal(JsonValueKind.Null, Kind(never, "deliveredAt"));
        Assert.Equal(JsonValueKind.Null, Kind(never, "merge"));
        Assert.Equal(JsonValueKind.Null, Kind(never, "fullCheck"));
        Assert.Equal(JsonValueKind.Null, Kind(never, "deploys"));
        Assert.Empty(never.GetProperty("lanes")[0].GetProperty("attempts").EnumerateArray());

        var document = await Read(factory, "AGT-23", IntegrationStatuses.Integrated);
        Assert.True(document.GetProperty("document").GetBoolean());
        Assert.Equal(Day.AddHours(3), document.GetProperty("merge").GetProperty("at").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, Kind(document, "fullCheck"));
    }

    [Fact]
    public async Task A_deploy_to_an_environment_that_is_not_Production_does_not_count()
    {
        Seed("AGT-24", TaskStates.Ready, []);
        await using var factory = Factory();
        var records = factory.Services.GetRequiredService<DeployRecordStore>();
        DeployRecordReport Report(string id, string? environment) => new()
        {
            Id = id, Project = "Core Project", EnvironmentId = environment, ToCommit = Sha('e'), Outcome = "succeeded",
            StartedAtUtc = Day.AddHours(1), EndedAtUtc = Day.AddHours(2),
        };
        records.RecordFinished(Report("1", "stage"), "fixture");
        Assert.Equal(JsonValueKind.Null, Kind(await Read(factory, "AGT-24", null), "deploys"));

        records.RecordFinished(Report("2", null), "fixture");
        var deploys = (await Read(factory, "AGT-24", null)).GetProperty("deploys");
        Assert.Equal("2", Assert.Single(deploys.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
        Assert.False(deploys.GetProperty("next").GetProperty("containsCard").GetBoolean());
    }

    // ---- The policy ----------------------------------------------------------

    [Fact]
    public void A_merged_card_waits_for_the_next_deploy_until_a_deploy_ships_it()
    {
        var merge = new CardDeliveryMerge(Day.AddHours(11), null, "AGT-21");
        string[] keys = ["AGT-20", "AGT-21"];
        DeployRecord[] before = [Deploy("41", 4, ["AGT-1"]), Deploy("42", 8, ["AGT-2", "AGT-3"])];
        var installation = new CardDeliveryInstallation(["AGT-20", "AGT-50", "AGT-51"], [], Day.AddHours(8), new Dictionary<string, DateTimeOffset>());

        var waits = CardDeliveryPolicy.Deploys(keys, merge, Day, before, PostMergeProjectState.Empty("P"), installation);
        Assert.False(waits.Live);
        Assert.Equal(new CardDeliveryNextDeploy(true, 3), waits.Next);
        Assert.Equal(["42", "41"], waits.Items.Select(item => item.Name));
        Assert.Equal(2, waits.Items[0].Cards);
        Assert.All(waits.Items, item => Assert.False(item.ContainsCard));

        // The commit of the repair card carries the change.
        var live = CardDeliveryPolicy.Deploys(keys, merge, Day, [.. before, Deploy("43", 12, ["AGT-21"])],
            PostMergeProjectState.Empty("P"), installation);
        Assert.True(live.Live);
        Assert.Equal("43", live.LiveId);
        Assert.Null(live.Next);
        Assert.Equal(Day.AddHours(12).AddMinutes(9), live.Items[0].LiveSince);
        Assert.True(live.Items[0].ContainsCard);

        var back = CardDeliveryPolicy.Deploys(keys, merge, Day,
            [Deploy("43", 12, ["AGT-21"]) with { Outcome = "rolled-back" }], PostMergeProjectState.Empty("P"), installation);
        Assert.False(back.Live);
        Assert.Null(back.Items[0].LiveSince);
    }

    [Fact]
    public void Only_four_older_deploys_remain_outside_the_time_span_of_the_card()
    {
        var records = Enumerable.Range(1, 9).Select(index => Deploy($"{index}", index, [])).ToArray();
        var shown = CardDeliveryPolicy.Deploys(["AGT-20"], null, Day.AddHours(20), records, PostMergeProjectState.Empty("P"), null);
        Assert.Equal(["9", "8", "7", "6", "5"], shown.Items.Select(item => item.Name));
        Assert.Equal(new CardDeliveryNextDeploy(false, null), shown.Next);
        Assert.Equal(7, CardDeliveryPolicy.Deploys(["AGT-20"], null, Day.AddHours(3), records,
            PostMergeProjectState.Empty("P"), null).Items.Count);
    }

    [Theory]
    [InlineData(IntegrationStatuses.Integrated, 11)]
    [InlineData(null, 11)]
    [InlineData(IntegrationStatuses.Partial, null)]
    [InlineData(IntegrationStatuses.ConflictSkipped, null)]
    public void The_merge_is_the_first_integration_after_the_last_stop(string? status, int? hour)
    {
        var merge = CardDeliveryPolicy.Merge(status is null ? null : new TaskIntegrationStatus { Status = status },
            Day.AddHours(2), Day.AddHours(5), [Day.AddHours(1), Day.AddHours(14)], [("AGT-21", true, [Day.AddHours(11)])]);
        Assert.Equal(hour is { } at ? Day.AddHours(at) : null, merge?.At);
        Assert.Equal(hour is null ? null : "AGT-21", merge?.ThroughKey);
    }

    [Fact]
    public void The_full_check_counts_only_a_run_whose_window_closed_after_the_merge()
    {
        var merge = new CardDeliveryMerge(Day.AddHours(11), null, null);
        PostMergeRunRecord Run(int closed, string status) => new($"run-{closed}", "P", "post-merge", Sha('d'), null,
            null, Day.AddHours(closed), 1, [], [], status, Day.AddHours(closed), Day.AddHours(closed + 1));
        CardDeliveryCheck? Check(CardDeliveryMerge? merged, bool configured, params PostMergeRunRecord[] runs)
            => CardDeliveryPolicy.Check(merged, null, PostMergeProjectState.Empty("P") with { Runs = runs }, null, configured);

        Assert.Null(Check(merge, false));
        Assert.Equal("waiting", Check(null, true, Run(12, "green"))!.State);
        Assert.Equal("waiting", Check(merge, true, Run(10, "green"))!.State);
        Assert.Equal(new("red", Day.AddHours(13)), Check(merge, true, Run(12, "red")));
        Assert.Equal(new("green", Day.AddHours(15)), Check(merge, true, Run(12, "red"), Run(14, "green"), Run(16, "green")));
    }

    [Fact]
    public void A_full_check_after_the_merge_can_still_run_or_be_proven_by_the_live_deploy()
    {
        var merge = new CardDeliveryMerge(Day.AddHours(11), null, null);
        var empty = PostMergeProjectState.Empty("P");
        PostMergeRunRecord Active(int closed) => new("run", "P", "post-merge", Sha('d'), null,
            null, Day.AddHours(closed), 1, [], [], "running", Day.AddHours(closed), null);
        Assert.Equal(new("running", Day.AddHours(12)), CardDeliveryPolicy.Check(merge, null, empty with { ActiveRun = Active(12) }, null, true));
        Assert.Equal("waiting", CardDeliveryPolicy.Check(merge, null, empty with { ActiveRun = Active(10) }, null, true)!.State);
        var live = new DeployRecord(new DeployRecordReport
        {
            Id = "43", StartedAtUtc = Day.AddHours(12), EndedAtUtc = Day.AddHours(13), ToCommit = Sha('e'), Outcome = "succeeded",
            Steps = [new("Full verification", Day.AddHours(12), Day.AddHours(12.5), "succeeded", null)],
        });
        Assert.Equal(new("green", Day.AddHours(12.5)), CardDeliveryPolicy.Check(merge, null, empty, live, true));
    }

    [Theory]
    [InlineData(TaskStates.HumanReview, 5, 3, 5)]
    [InlineData(TaskStates.HumanReview, null, 3, 3)]
    [InlineData(TaskStates.Completed, null, 3, 3)]
    [InlineData(TaskStates.Completed, null, null, null)]
    [InlineData(TaskStates.Progress, null, 3, null)]
    [InlineData(TaskStates.Ready, null, 3, null)]
    public void A_delivery_has_the_time_of_its_subject_or_of_its_handover(string state, int? subject, int? handover, int? expected)
    {
        DateTimeOffset? At(int? hour) => hour is { } value ? Day.AddHours(value) : null;
        Assert.Equal(At(expected), CardDeliveryPolicy.DeliveredAt(state, At(subject), At(handover)));
        if (subject is null)
            Assert.Equal(At(expected), CardDeliveryPolicy.DeliveredAt(state, default(DateTimeOffset), At(handover)));
    }

    [Fact]
    public void Only_the_claimed_review_of_a_card_in_review_still_runs()
    {
        var claims = new Dictionary<string, DateTimeOffset> { ["r1"] = Day.AddHours(1), ["lost"] = Day.AddHours(3), ["r2"] = Day.AddHours(5) };
        (string, DateTimeOffset?, string?)[] reports = [("r1", Day.AddHours(2), "changes"), ("unclaimed", Day.AddHours(4), "pass"), ("timeless", null, "pass")];
        CardDeliveryReview[] done = [new(1, Day.AddHours(1), Day.AddHours(2), "changes"), new(2, null, Day.AddHours(4), "pass")];
        Assert.Equal([.. done, new(3, Day.AddHours(5), null, null)], CardDeliveryPolicy.Reviews(TaskStates.AutoReview, "r2", claims, reports));
        Assert.Equal(done, CardDeliveryPolicy.Reviews(TaskStates.HumanReview, "r2", claims, reports));
        Assert.Equal(done, CardDeliveryPolicy.Reviews(TaskStates.AutoReview, "r1", claims, reports));
        Assert.Equal(done, CardDeliveryPolicy.Reviews(TaskStates.AutoReview, null, claims, reports));
    }

    // ---- Fixtures ------------------------------------------------------------

    private static string Sha(char digit) => new(digit, 40);
    private static JsonValueKind Kind(JsonElement data, string name)
        => data.TryGetProperty(name, out var value) ? value.ValueKind : JsonValueKind.Null;
    private static string?[] Strings(JsonElement data, string name)
        => data.GetProperty(name).EnumerateArray().Select(item => item.GetString()).ToArray();

    private static DeployRecord Deploy(string id, int hour, string[] cards) => new(new DeployRecordReport
    {
        Id = id, StartedAtUtc = Day.AddHours(hour), EndedAtUtc = Day.AddHours(hour).AddMinutes(10), ToCommit = Sha('e'),
        Outcome = "succeeded",
        Steps = [new("Server switch", Day.AddHours(hour).AddMinutes(8), Day.AddHours(hour).AddMinutes(9), "succeeded", null)],
    }) { CardsInRange = cards };

    private static object Row(int hour, string kind, object? details = null)
        => new { ts = Day.AddHours(hour).UtcDateTime, kind, actor = "system", summary = kind, details };

    private static object Stop(int hour, char delivery, string files, string changedBy)
        => Row(hour, TimelineEventKinds.MergeStopped, new { stopId = $"{hour}", integrationBranch = "develop",
            resultSha = Sha(delivery), integrationTipSha = Sha('c'), files, changedBy });

    private static ReviewSubjectRecord Subject(TaskInfo card) => new()
    {
        TaskKey = card.TaskKey, RunAttemptId = "run-1", AttemptChainId = "chain-1", ResultSha = Sha('b'),
        ImmutableResultRef = "refs/heads/results/original",
    };

    private TaskInfo Seed(string id, string state, object[] rows, string? source = null, string mode = "coding")
    {
        var folder = Path.Combine(Jobs, state, id);
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id, key = id, title = $"Card {id}", state, order = 10, mode, creationSource = source, ownerClientId = "local-default",
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Fixture");
        File.WriteAllLines(Path.Combine(folder, "logs", "timeline.jsonl"), rows.Select(row => JsonSerializer.Serialize(row)));
        return new TaskInfo
        {
            Id = id, Key = id, TaskKey = TaskIdentity.CreateKey(Jobs, id), FolderPath = folder, WatchPath = Jobs,
            ProjectName = "Core Project", State = state, CreationSource = source,
        };
    }

    private WebApplicationFactory<Program> Factory() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Test");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
            ["WatchPaths:0:Name"] = "Core Project", ["WatchPaths:0:Path"] = Jobs, ["WatchPaths:0:RootPath"] = Repo,
        }));
        builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
    });

    private async Task<JsonElement> Read(WebApplicationFactory<Program> factory, string id, string? integration)
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByStorageLocation(Jobs)!;
        var index = factory.Services.GetRequiredService<TaskIndexCache>();
        for (var wait = 0; index.GetCore(id, Jobs).Warming && wait < 300; wait++)
            await (index.RefreshInFlight ?? Task.Delay(TimeSpan.FromMilliseconds(50)));
        if (integration is not null)
        {
            var info = index.GetDetailFacts(id, Jobs).Info!;
            factory.Services.GetRequiredService<TaskListGitProjectionCache>().SetSnapshot(Jobs, TaskListGitProjection.Empty with
            {
                Integration = new Dictionary<string, TaskIntegrationStatus>(StringComparer.Ordinal)
                    { [info.TaskKey] = new() { Status = integration, IntegrationBranch = "develop" } },
                Signatures = new Dictionary<string, string>(StringComparer.Ordinal) { [info.TaskKey] = TaskGitSignature.For(info) },
            }, factory.Services.GetRequiredService<TimeProvider>().GetUtcNow(), "test");
        }
        using var response = await client.GetAsync($"/api/tasks/{id}/details/delivery?project={project.Id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("delivery", body.RootElement.GetProperty("resource").GetString());
        return body.RootElement.GetProperty("data").Clone();
    }

    /// <summary>AGT-2 leaves develop after AGT-1; AGT-3 and AGT-4 then change the same file, AGT-5 another one.</summary>
    private (GitService Git, TaskInfo Card, string Delivery) Conflict(string state = TaskStates.HumanReview)
    {
        Git("init", "-q", "-b", "develop");
        Git("config", "user.name", "Test");
        Git("config", "user.email", "test@example.invalid");
        File.WriteAllText(Path.Combine(Repo, "shared.cs"), "start\n");
        Git("add", ".");
        Git("commit", "-qm", "AGT-1: before the base");
        Git("branch", "task/AGT-2");
        Commit("task/AGT-2", "shared.cs", "delivery\n", "AGT-2: delivery");
        Commit("develop", "shared.cs", "third\n", "AGT-3: same lines");
        Commit("develop", "other.cs", "fifth\n", "AGT-5: another file");
        Commit("develop", "shared.cs", "fourth\n", "AGT-4: same lines");
        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Dispatch:StoragePath"] = Path.Combine(_root, "dispatch"),
            ["WatchPaths:0:Name"] = "Core Project", ["WatchPaths:0:Path"] = Jobs, ["WatchPaths:0:RootPath"] = Repo,
        }).Build();
        _scanner = new TaskScannerService(_config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, _config));
        return (new GitService(NullLogger<GitService>.Instance, _scanner, _config),
            Seed("AGT-2", state, []), Git("rev-parse", "task/AGT-2"));
    }

    private void Commit(string branch, string file, string content, string subject)
    {
        Git("checkout", "-q", branch);
        File.WriteAllText(Path.Combine(Repo, file), content);
        Git("add", ".");
        Git("commit", "-qm", subject);
        Git("checkout", "-q", "develop");
    }

    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = Repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output.Trim();
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException ex) { SilentCatch.Note(ex, "Watcher disposal may complete after the test."); }
    }
}
