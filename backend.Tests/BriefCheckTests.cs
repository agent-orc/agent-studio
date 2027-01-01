using AgentStudio.DecisionRecords;
using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using CreateTaskRequest = AgentStudio.Shared.CreateTaskRequest;

namespace AgentStudio.Tests;

/// <summary>
/// The brief check before Ready (AGT-4727), with a fake model: the entry into
/// Ready records a pending check that holds pickup; a pass makes the card
/// claimable, findings return it to Preparation, an error, an unparseable
/// verdict or a timeout leave it claimable with <c>brief-check-unavailable</c>,
/// an unchanged brief makes no second call, and "run anyway" and "skip" are
/// recorded.
/// </summary>
public sealed partial class BriefCheckTests : IDisposable
{
    private const string ProjectName = "brief-check";
    private const string PassReply = """{"verdict":"pass","findings":[]}""";
    private const string FindingsReply = """
        {"verdict":"findings","findings":[
          {"item":"3","quote":"Follow the concept.","proposal":"Write the concept's requirements into the brief."},
          {"item":"4","quote":"A follow-up card handles the rest.","proposal":"Name the follow-up card by key."}],
          "citations":[{"ref":"card","weight":"decisive","quote":"Follow the concept."},
            {"ref":"missing","weight":"cited","quote":"Reference was absent."}]}
        """;
    private const string Brief = "## Goal\n\nAdd the export button.\n\n## Why\n\nOperators asked.\n\n## Do\n\n1. Add the button.\n\n## Not in this card\n\nNothing.\n\n## Acceptance\n\n- A test clicks the button.";

    private readonly string _root = Directory.CreateTempSubdirectory("brief-check-").FullName;
    private string WatchPath => Path.Combine(_root, "projects", ProjectName);

    public BriefCheckTests()
    {
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(WatchPath, state));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task Pass_makes_the_card_claimable_after_one_call()
    {
        var h = Build(PassReply);
        var id = h.CreateInPreparation();

        Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.Ready).Status);
        var pending = h.Card(id);
        Assert.Equal(BriefCheckStatuses.Pending, pending.BriefCheck!.Status);
        Assert.True(BriefCheckGate.Holds(pending));
        Assert.False(RemoteDispatchEligibility.IsAssignedAndRoutable(pending, RemoteProject, "runner-1", null,
            TaskReferenceIndex.Build([pending])));
        var refused = h.Move(id, TaskStates.Progress);
        Assert.Equal(MoveJobStatus.Failure, refused.Status);
        Assert.StartsWith("brief-check-pending", refused.Message);

        await h.TickAsync();

        var card = h.Card(id);
        Assert.Equal(TaskStates.Ready, card.State);
        Assert.Equal(BriefCheckStatuses.Pass, card.BriefCheck!.Status);
        Assert.False(BriefCheckGate.Holds(card));
        Assert.True(RemoteDispatchEligibility.IsAssignedAndRoutable(card, RemoteProject, "runner-1", null,
            TaskReferenceIndex.Build([card])));
        Assert.Equal(("codex", "gpt-6.2-sol", "medium"), (card.BriefCheck.CliType, card.BriefCheck.Model, card.BriefCheck.ThinkingLevel));
        Assert.Equal(1, h.Model.Calls);

        var request = h.Model.Last!;
        Assert.True(request.IsExplicitPin);
        Assert.Equal(("brief-check", "brief-check", card.Key), (request.Source, request.StepId, request.JobId));
        Assert.Equal(BriefCheckGate.CallTimeout, request.Timeout);
        Assert.Contains("--skip-git-repo-check", request.ExtraArgs!);
        Assert.NotEqual(_root, request.WorkingDirectory);
        Assert.False(Directory.Exists(request.WorkingDirectory), "the empty working directory is removed after the call");
        Assert.Contains("Does the summary say", request.Prompt);
        Assert.Contains("Add the export button.", request.Prompt);
        Assert.Contains("`wait-for-builds`", request.Prompt);
        Assert.Single(h.Timeline(id), item => item.Kind == TimelineEventKinds.BriefCheckPassed);
        Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.Progress).Status);
    }

    [Fact]
    public void First_entry_from_backlog_checks_a_new_card()
    {
        var h = Build(PassReply);
        var id = h.Create(TaskStates.Backlog, creationSource: null);
        Assert.Null(h.Card(id).BriefCheck);

        Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.Ready, TimelineActors.Human("owner")).Status);

        Assert.Equal(BriefCheckStatuses.Pending, h.Card(id).BriefCheck!.Status);
        Assert.True(BriefCheckGate.Holds(h.Card(id)));
    }

    [Theory]
    [InlineData(LaneChangeCauses.IntegrationRecovery, "AgentRoundRequired")]
    [InlineData(LaneChangeCauses.QualityLoop, "code-quality")]
    [InlineData(LaneChangeCauses.GateFailure, "gate-failure")]
    [InlineData(LaneChangeCauses.ClaimEnvironmentRetry, "1/3")]
    [InlineData(LaneChangeCauses.RunnerRequeue, "spawn-failure")]
    [InlineData(LaneChangeCauses.LeaseRecovery, null)]
    [InlineData(LaneChangeCauses.ReviewInfrastructure, null)]
    [InlineData(LaneChangeCauses.AcceptanceIntegrationFailed, null)]
    public void Excluded_moves_are_claimable_without_a_brief_check(string cause, string? detail)
    {
        var h = Build(PassReply);
        // Even a card with no claim or check history bypasses the check for these causes.
        var id = h.CreateInPreparation();

        Assert.Equal(1, h.States.PromoteToReadyTop(id, WatchPath, TimelineActors.System,
            transitionCause: cause, transitionDetail: detail));

        var card = h.Card(id);
        Assert.Equal(TaskStates.Ready, card.State);
        Assert.Null(card.BriefCheck);
        Assert.True(RemoteDispatchEligibility.IsAssignedAndRoutable(card, RemoteProject, "runner-1", null,
            TaskReferenceIndex.Build([card])));
        Assert.Empty(h.Service.Tick(CancellationToken.None));
        Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.Progress).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_continue_round_on_a_previously_claimed_card_skips_the_check(bool previouslyChecked)
    {
        var h = Build(PassReply);
        h.Entry.SetWorkerRunning(previouslyChecked);
        var id = h.CreateInPreparation();
        Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.Ready).Status);
        await h.TickAsync();
        var previousCheck = h.Card(id).BriefCheck;
        Assert.Equal(previouslyChecked ? BriefCheckStatuses.Pass : null, previousCheck?.Status);
        Assert.Equal(MoveJobStatus.Success, h.States.MoveJob(id, TaskStates.Progress, WatchPath,
            transitionCause: LaneChangeCauses.Claimed).Status);
        Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.AutoReview).Status);
        h.Entry.SetWorkerRunning(true);
        Assert.True(h.Mutations.UpdateJobFile(id, "prompt.md", Brief + "\n- Continue with the export format.", WatchPath));

        var position = h.States.PromoteToReadyTop(id, WatchPath,
            transitionCause: LaneChangeCauses.ForOperatorMove(TaskStates.AutoReview, TaskStates.Ready),
            transitionDetail: "follow-up-queued-project-busy");

        Assert.Equal(1, position);
        Assert.Equal(previousCheck?.Hash, h.Card(id).BriefCheck?.Hash);
        Assert.Equal(previousCheck?.Status, h.Card(id).BriefCheck?.Status);
        Assert.Empty(h.Service.Tick(CancellationToken.None));
        Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.Progress).Status);
    }

    [Theory]
    [InlineData("human:owner")]
    [InlineData("operator-agent:ops/session:1")]
    public async Task An_edited_brief_from_preparation_is_rechecked_when_a_person_or_operator_moves_it(string actor)
    {
        var h = Build(PassReply);
        var id = h.CreateInPreparation();
        Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.Ready).Status);
        await h.TickAsync();
        var previousHash = h.Card(id).BriefCheck!.Hash;
        Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.Preparation).Status);
        Assert.True(h.Mutations.UpdateJobFile(id, "prompt.md", Brief + "\n- Export as CSV.", WatchPath,
            TimelineActors.Human("owner")));

        Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.Ready, TimelineActors.System).Status);
        Assert.Equal(previousHash, h.Card(id).BriefCheck?.Hash);
        Assert.Empty(h.Service.Tick(CancellationToken.None));

        Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.Preparation).Status);
        Assert.Equal(MoveJobStatus.Success, h.States.MoveJob(id, TaskStates.Ready, WatchPath, actor,
            transitionCause: LaneChangeCauses.IntegrationRecovery).Status);
        Assert.Equal(previousHash, h.Card(id).BriefCheck?.Hash);

        Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.Preparation).Status);
        Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.Ready, actor).Status);
        Assert.Equal(BriefCheckStatuses.Pending, h.Card(id).BriefCheck!.Status);
        Assert.NotEqual(previousHash, h.Card(id).BriefCheck?.Hash);
        await h.TickAsync();
        Assert.Equal(2, h.Model.Calls);
        Assert.Equal(BriefCheckStatuses.Pass, h.Card(id).BriefCheck!.Status);
    }

    [Fact]
    public async Task Findings_return_the_card_to_preparation_with_the_findings()
    {
        var h = Build(FindingsReply);
        var id = h.CreateInPreparation();
        h.Move(id, TaskStates.Ready);

        await h.TickAsync();

        var card = h.Card(id);
        Assert.Equal(TaskStates.Preparation, card.State);
        Assert.Equal(BriefCheckStatuses.Findings, card.BriefCheck!.Status);
        Assert.Equal(["3", "4"], card.BriefCheck.Findings.Select(finding => finding.Item));
        Assert.Equal("Follow the concept.", card.BriefCheck.Findings[0].Quote);
        Assert.Equal("Name the follow-up card by key.", card.BriefCheck.Findings[1].Proposal);
        var timeline = h.Timeline(id);
        var findings = Assert.Single(timeline, item => item.Kind == TimelineEventKinds.BriefCheckFindings);
        Assert.Equal("3, 4", findings.Details!["items"]);
        var move = timeline.Last(item => item.Kind == TimelineEventKinds.LaneChanged);
        Assert.Equal((LaneChangeCauses.SystemMove, BriefCheckService.ReturnDetail),
            (move.Details![LaneChangeCauses.DetailKey], move.Details[LaneChangeCauses.DetailQualifierKey]));
    }

    [Fact]
    public async Task An_edited_card_promoted_by_a_service_account_records_why_it_was_not_rechecked()
    {
        var h = Build(FindingsReply);
        var id = h.CreateInPreparation();
        h.Move(id, TaskStates.Ready);
        await h.TickAsync();
        Assert.True(h.Mutations.UpdateJobFile(id, "prompt.md", Brief + "\n- Export as CSV.", WatchPath));

        h.Move(id, TaskStates.Ready, TimelineActors.ServiceAccount("automation"));
        await h.TickAsync();

        Assert.Equal((TaskStates.Preparation, 1), (h.Card(id).State, h.Model.Calls));
        var promotion = h.Timeline(id).Last(item => item.Kind == TimelineEventKinds.LaneChanged
            && item.Details?["to"] == TaskStates.Ready);
        Assert.Equal(BriefCheckEntry.IneligibleActorDetail, promotion.Details![LaneChangeCauses.DetailQualifierKey]);
    }

    [Theory]
    [InlineData("error", BriefCheckUnavailableReasons.ModelError)]
    [InlineData("garbage", BriefCheckUnavailableReasons.UnparseableVerdict)]
    [InlineData("""{"verdict":"pass","findings":[{"item":"1","quote":"x","proposal":"y"}]}""", BriefCheckUnavailableReasons.UnparseableVerdict)]
    [InlineData("timeout", BriefCheckUnavailableReasons.Timeout)]
    public async Task A_failed_check_leaves_the_card_claimable_and_records_the_event(string reply, string reason)
    {
        var h = Build(reply, timeout: TimeSpan.FromMilliseconds(200));
        var id = h.CreateInPreparation();
        h.Move(id, TaskStates.Ready);

        await h.TickAsync();

        var card = h.Card(id);
        Assert.Equal(TaskStates.Ready, card.State);
        Assert.Equal((BriefCheckStatuses.Unavailable, reason), (card.BriefCheck!.Status, card.BriefCheck.Reason));
        Assert.False(BriefCheckGate.Holds(card));
        var unavailable = Assert.Single(h.Timeline(id), item => item.Kind == TimelineEventKinds.BriefCheckUnavailable);
        Assert.Equal(reason, unavailable.Details!["cause"]);
        var alert = Assert.Single(h.Feed.Read(WatchPath), entry => entry.Topic == OrchestratorLogTopics.BriefCheckUnavailable);
        Assert.Equal((OrchestratorLogKinds.Alert, id), (alert.Kind, alert.JobId));
        Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.Progress).Status);
    }

    [Fact]
    public async Task An_unchanged_brief_makes_no_second_call_and_a_changed_one_does()
    {
        var h = Build(PassReply);
        var id = h.CreateInPreparation();
        h.Move(id, TaskStates.Ready);
        await h.TickAsync();

        h.Move(id, TaskStates.Preparation);
        h.Move(id, TaskStates.Ready);
        Assert.Equal(BriefCheckStatuses.Pass, h.Card(id).BriefCheck!.Status);
        Assert.Empty(h.Service.Tick(CancellationToken.None));
        Assert.Equal(1, h.Model.Calls);

        h.Move(id, TaskStates.Preparation);
        Assert.True(h.Mutations.UpdateJobFile(id, "prompt.md", Brief + "\n- The button has a label.", WatchPath));
        h.Move(id, TaskStates.Ready, TimelineActors.Human("owner"));
        Assert.Equal(BriefCheckStatuses.Pending, h.Card(id).BriefCheck!.Status);
        await h.TickAsync();
        Assert.Equal(2, h.Model.Calls);
        Assert.Equal(BriefCheckStatuses.Pass, h.Card(id).BriefCheck!.Status);
    }

    [Fact]
    public async Task Unchanged_findings_return_the_card_again_without_a_call()
    {
        var h = Build(FindingsReply);
        var id = h.CreateInPreparation();
        h.Move(id, TaskStates.Ready);
        await h.TickAsync();

        h.Move(id, TaskStates.Ready);
        Assert.True(BriefCheckGate.Holds(h.Card(id)));
        await h.TickAsync();

        Assert.Equal(TaskStates.Preparation, h.Card(id).State);
        Assert.Equal(1, h.Model.Calls);
    }

    [Fact]
    public async Task Run_anyway_releases_the_card_and_is_recorded()
    {
        var h = Build(FindingsReply);
        var id = h.CreateInPreparation();
        h.Move(id, TaskStates.Ready);
        await h.TickAsync();

        var heldCard = h.Card(id);
        var hold = Assert.Single(h.Records.List("card", heldCard.Key ?? heldCard.Id));
        Assert.Equal(heldCard.BriefCheck!.DecisionId, hold.Id);
        Assert.Equal("open", hold.Status);
        Assert.Equal("model-requested", hold.Timeline[0].Kind);
        Assert.Equal(hold.Id, h.Model.DecisionId);
        var check = Assert.Single(hold.Deciders);
        Assert.Equal("findings", check.Verdict);
        Assert.Equal(heldCard.BriefCheck.Hash, Assert.Single(check.ReadSources!, source => source.Ref == "card").Revision);
        Assert.Equal("decisive", Assert.Single(check.Citations!, citation => !citation.MissingFromReadList).Weight);
        Assert.Equal("missing", Assert.Single(check.Citations!, citation => citation.MissingFromReadList).Ref);

        var result = h.Service.RunAnyway(h.Card(id), "human:owner", "The concept is attached as a file.");

        Assert.True(result.Ok, result.Error);
        var card = h.Card(id);
        Assert.Equal(TaskStates.Ready, card.State);
        Assert.Equal(BriefCheckStatuses.Released, card.BriefCheck!.Status);
        Assert.Equal(("human:owner", "The concept is attached as a file."), (card.BriefCheck.Actor, card.BriefCheck.ActorReason));
        Assert.Equal(2, card.BriefCheck.Findings.Count);
        var decision = Assert.Single(h.Records.List("card", card.Key ?? card.Id));
        Assert.Equal((hold.Id, hold.Id, "decided", 3),
            (decision.Id, card.BriefCheck.DecisionId, decision.Status, decision.Timeline.Count));
        Assert.Equal(["engine", "owner"], decision.Deciders.Select(decider => decider.Kind));
        Assert.False(BriefCheckGate.Holds(card));
        var released = Assert.Single(h.Timeline(id), item => item.Kind == TimelineEventKinds.BriefCheckReleased);
        Assert.Equal(("human:owner", "The concept is attached as a file."), (released.Actor, released.Details!["reason"]));
        Assert.Empty(h.Service.Tick(CancellationToken.None));
        Assert.Equal(1, h.Model.Calls);

        Assert.False(h.Service.RunAnyway(h.Card(id), "human:owner", null).Ok);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Skip_or_a_passing_revision_closes_the_same_hold(bool skip)
    {
        var h = Build(FindingsReply);
        var id = h.CreateInPreparation();
        h.Move(id, TaskStates.Ready);
        await h.TickAsync();
        var held = h.Card(id);
        var decisionId = Assert.IsType<string>(held.BriefCheck!.DecisionId);

        if (skip)
            Assert.True(h.Service.Skip(held, "human:owner", "Exempt this card.").Ok);
        else
        {
            h.Model.Reply = PassReply;
            Assert.True(h.Mutations.UpdateJobFile(id, "prompt.md", Brief + "\n- Name the follow-up card.", WatchPath));
            Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.Ready, TimelineActors.Human("owner")).Status);
            Assert.Equal(BriefCheckStatuses.Pending, h.Card(id).BriefCheck!.Status);
            await h.TickAsync();
        }

        var card = h.Card(id);
        Assert.Equal(decisionId, card.BriefCheck!.DecisionId);
        var decision = Assert.Single(h.Records.List("card", card.Key ?? card.Id));
        Assert.Equal((decisionId, "decided", 3), (decision.Id, decision.Status, decision.Timeline.Count));
        Assert.Equal(skip ? "skipped" : "pass", decision.Choice);
    }

    [Fact]
    public async Task Skip_exempts_the_card_and_is_recorded()
    {
        var h = Build(PassReply);
        var id = h.CreateInPreparation();
        h.Move(id, TaskStates.Ready);
        Assert.True(BriefCheckGate.Holds(h.Card(id)));

        var result = h.Service.Skip(h.Card(id), "human:operator", "Hotfix");

        Assert.True(result.Ok, result.Error);
        var card = h.Card(id);
        Assert.Equal((BriefCheckStatuses.Skipped, "human:operator", "Hotfix"),
            (card.BriefCheck!.Status, card.BriefCheck.Actor, card.BriefCheck.ActorReason));
        Assert.False(BriefCheckGate.Holds(card));
        Assert.Single(h.Timeline(id), item => item.Kind == TimelineEventKinds.BriefCheckSkipped);
        await h.TickAsync();
        Assert.Equal(0, h.Model.Calls);

        h.Move(id, TaskStates.Preparation);
        h.Mutations.UpdateJobFile(id, "prompt.md", Brief + "\n- Changed.", WatchPath);
        h.Move(id, TaskStates.Ready);
        Assert.Equal(BriefCheckStatuses.Skipped, h.Card(id).BriefCheck!.Status);
    }

    [Fact]
    public async Task A_card_created_in_ready_is_checked_and_system_cards_are_exempt()
    {
        var h = Build(PassReply);
        var created = h.Create(TaskStates.Ready, creationSource: null);
        var system = h.Create(TaskStates.Ready, creationSource: "environment-health");

        Assert.Equal(BriefCheckStatuses.Pending, h.Card(created).BriefCheck!.Status);
        Assert.Null(h.Card(system).BriefCheck);
        await h.TickAsync();
        Assert.Equal(1, h.Model.Calls);
        Assert.Equal(BriefCheckStatuses.Pass, h.Card(created).BriefCheck!.Status);
    }

    [Fact]
    public void No_record_is_written_without_a_running_worker_or_with_the_project_switch_off()
    {
        var h = Build(PassReply);
        h.Entry.SetWorkerRunning(false);
        var first = h.CreateInPreparation();
        h.Move(first, TaskStates.Ready);
        Assert.Null(h.Card(first).BriefCheck);

        h.Entry.SetWorkerRunning(true);
        h.Settings.SetBriefCheck(ProjectName, new BriefCheckSetting(Enabled: false));
        var second = h.CreateInPreparation();
        h.Move(second, TaskStates.Ready);
        Assert.Null(h.Card(second).BriefCheck);
    }

    [Fact]
    public async Task The_project_setting_selects_the_model()
    {
        var h = Build(PassReply, cli: CliTypes.Claude);
        h.Settings.SetBriefCheck(ProjectName, new BriefCheckSetting(CliType: CliTypes.Claude, Model: "claude-sonnet-5-5", ThinkingLevel: "low"));
        var id = h.CreateInPreparation();
        h.Move(id, TaskStates.Ready);

        await h.TickAsync();

        Assert.Equal((CliTypes.Claude, "claude-sonnet-5-5", "low"), (h.Model.Last!.CliType, h.Model.Last.Model, h.Model.Last.ThinkingLevel));
        Assert.Equal(["--tools", ""], h.Model.Last.ExtraArgs);
    }

    [Fact]
    public void Stale_records_are_settled_so_the_card_runs()
    {
        var h = Build(PassReply);
        var interrupted = h.CreateInPreparation();
        var stale = h.CreateInPreparation();
        h.Move(interrupted, TaskStates.Ready);
        h.Move(stale, TaskStates.Ready);
        h.WriteRecord(interrupted, h.Card(interrupted).BriefCheck! with { Status = BriefCheckStatuses.Running });
        // clock-independent: a pending record from 1 January 2026 is older than the hold limit on every host.
        h.WriteRecord(stale, h.Card(stale).BriefCheck! with { UpdatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        Assert.False(BriefCheckGate.Holds(h.Card(stale)));

        h.Service.RecoverInterrupted();
        Assert.Empty(h.Service.Tick(CancellationToken.None));

        Assert.Equal((BriefCheckStatuses.Unavailable, BriefCheckUnavailableReasons.Interrupted),
            (h.Card(interrupted).BriefCheck!.Status, h.Card(interrupted).BriefCheck!.Reason));
        Assert.Equal((BriefCheckStatuses.Unavailable, BriefCheckUnavailableReasons.NotStarted),
            (h.Card(stale).BriefCheck!.Status, h.Card(stale).BriefCheck!.Reason));
        Assert.Equal(0, h.Model.Calls);
    }

    [Fact]
    public async Task The_board_explains_the_hold()
    {
        var h = Build(PassReply);
        var id = h.CreateInPreparation();
        h.Move(id, TaskStates.Ready);
        var card = h.Card(id);

        var hold = PickupHoldPolicy.Evaluate(new PickupHoldFacts(card, null, false, null, null,
            card.BriefCheck!.UpdatedAt.AddSeconds(1)));

        Assert.Equal(PickupHoldMechanisms.BriefCheck, hold!.Mechanism);
        await h.TickAsync();
        card = h.Card(id);
        Assert.Null(PickupHoldPolicy.Evaluate(new PickupHoldFacts(card, null, false, null, null,
            card.BriefCheck!.UpdatedAt.AddSeconds(1))));
    }

    [Fact]
    public async Task Engine_receipt_returns_the_card_only_while_the_findings_are_open()
    {
        var h = Build(FindingsReply);
        var id = h.CreateInPreparation();
        h.Move(id, TaskStates.Ready);
        await h.TickAsync();
        h.Move(id, TaskStates.Ready);
        var record = h.Card(id).BriefCheck!;
        var facts = new BriefCheckOperatorFacts(record.Status, record.Findings.Count, record.Hash);
        var payload = new AiOperatorDecisionPayload(AiOperatorDeciders.BriefCheckRouting,
            BriefCheckRoutingEffect.SubjectKey(id, facts), BriefCheckRouting: facts);
        var decision = AiOperatorDecisionPolicy.Decide(payload);
        var effect = new BriefCheckRoutingEffect(h.Scanner, h.States, NullLogger<BriefCheckRoutingEffect>.Instance);
        var stale = payload with { BriefCheckRouting = facts with { BriefHash = "other" } };

        await effect.ApplyAsync(Application(id, stale, decision), CancellationToken.None);
        Assert.Equal(TaskStates.Ready, h.Card(id).State);
        await effect.ApplyAsync(Application(id, payload, decision), CancellationToken.None);
        Assert.Equal(TaskStates.Preparation, h.Card(id).State);

        Assert.True(h.Mutations.UpdateJobFile(id, "prompt.md", Brief + "\n- Export as CSV.", WatchPath));
        Assert.Equal(MoveJobStatus.Success, h.Move(id, TaskStates.Ready, TimelineActors.Human("owner")).Status);
        BriefCheckService.ReturnToPreparation(h.States, h.Card(id) with { BriefCheck = record }, facts,
            NullLogger<BriefCheckService>.Instance);
        var edited = h.Card(id);
        Assert.Equal((TaskStates.Ready, BriefCheckStatuses.Pending), (edited.State, edited.BriefCheck!.Status));
    }

    [Fact]
    public void The_decider_returns_findings_to_preparation_and_holds_everything_else()
    {
        static AiOperatorDecision Decide(BriefCheckOperatorFacts facts) => AiOperatorDecisionPolicy.Decide(
            new AiOperatorDecisionPayload(AiOperatorDeciders.BriefCheckRouting, "brief-check:card", BriefCheckRouting: facts));

        var findings = Decide(new("findings", 2, "hash"));
        Assert.Equal((AiOperatorDisposition.Act, AutonomyClass.A1, AiOperatorEffects.ReturnToPreparation),
            (findings.Disposition, findings.Autonomy, findings.Effect));
        foreach (var verdict in new[] { "pass", "unavailable", "released" })
            Assert.Equal(AiOperatorDisposition.Hold, Decide(new(verdict, 0, "hash")).Disposition);
        Assert.Contains(AiOperatorDeciders.BriefCheckRouting, AiOperatorDeciders.All);
    }

    [Theory]
    [InlineData("""{"verdict":"pass","findings":[]}""", true, "pass", 0)]
    [InlineData("""{"verdict":"pass"}""", true, "pass", 0)]
    [InlineData("```json\n{\"verdict\":\"findings\",\"findings\":[{\"item\":5,\"quote\":\"\",\"proposal\":\"Add the key.\"}]}\n```", true, "findings", 1)]
    [InlineData("""{"verdict":"findings","findings":[]}""", false, "", 0)]
    [InlineData("""{"verdict":"maybe","findings":[]}""", false, "", 0)]
    [InlineData("""{"verdict":"findings","findings":[{"item":"1","quote":"x"}]}""", false, "", 0)]
    [InlineData("""{"verdict":"findings","findings":"none"}""", false, "", 0)]
    [InlineData("The brief looks fine.", false, "", 0)]
    public void The_verdict_parser_is_strict(string reply, bool ok, string verdict, int count)
    {
        Assert.Equal(ok, BriefCheckRunner.TryParse(reply, out var parsed, out var findings, out var error));
        Assert.Equal((verdict, count), (parsed, findings.Count));
        Assert.Equal(ok, error is null);
    }

    [Fact]
    public async Task An_evaluation_checks_a_brief_without_a_card()
    {
        var h = Build(FindingsReply);

        var outcome = await h.Runner.CheckAsync(new BriefCheckInput(ProjectName, "Adds the button.", Brief), CancellationToken.None);

        Assert.Equal((BriefCheckStatuses.Findings, 2), (outcome.Status, outcome.Findings.Count));
        Assert.Null(h.Model.Last!.JobId);
        Assert.Equal(BriefCheckGate.Hash("Adds the button.", Brief), outcome.Hash);
        Assert.Equal(25, outcome.InputTokens);
        Assert.Empty(h.Scanner.ScanAllAutomationJobs());
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void System_creation_sources_match_the_card_writing_guide()
    {
        var guide = File.ReadAllText(Path.Combine(AgentStudio.TestSupport.RepositoryRoot.Find(),
            "docs", "system", "contracts", "card-writing-guide.md"));
        var section = guide[guide.IndexOf("## System card builder", StringComparison.Ordinal)..];
        section = section[..section.IndexOf("\n## ", 5, StringComparison.Ordinal)];
        foreach (var source in CardBrief.SystemCreationSources)
        {
            Assert.Contains($"`{source}`", section);
            Assert.True(BriefCheckGate.IsExempt(source), source);
        }
        Assert.False(BriefCheckGate.IsExempt("human"));
        Assert.False(BriefCheckGate.IsExempt(null));
    }

    [Theory]
    [InlineData("integration-conflict-repair:abc123", true)]
    [InlineData("integration-conflict-repairX", false)]
    [InlineData("operator-agent", false)]
    public void Ready_creation_holds_only_cards_that_need_a_brief_check(string source, bool exempt)
    {
        var h = Build(FindingsReply);
        var id = h.Create(TaskStates.Ready, source);
        var card = h.Card(id);

        Assert.Equal(exempt, BriefCheckGate.IsExempt(card.CreationSource));
        Assert.Equal(exempt ? null : BriefCheckStatuses.Pending, card.BriefCheck?.Status);
        Assert.Equal(!exempt, BriefCheckGate.Holds(card));
    }

    private static readonly ProjectSettings RemoteProject = new()
    {
        PickupMode = PickupModes.Auto,
        ExecutionLocation = "runner-1",
    };

    private static AiOperatorApplication Application(string id, AiOperatorDecisionPayload payload, AiOperatorDecision decision)
        => new("run-1", ProjectName, id, TaskStates.Ready, "write-1", payload, decision, id, 0, 0);

    private Harness Build(string reply, TimeSpan? timeout = null, string cli = CliTypes.Codex)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = ProjectName,
            ["WatchPaths:0:Path"] = WatchPath,
            ["WatchPaths:0:RootPath"] = _root,
            ["TaskRepository"] = _root,
            ["Security:Profile"] = "local",
            [BriefCheckEntry.EnabledKey] = "true",
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var entry = new BriefCheckEntry(config, settings, NullLogger<BriefCheckEntry>.Instance, timeline);
        entry.SetWorkerRunning(true);
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance, timeline: timeline, briefCheck: entry);
        var mutations = new TaskMutationService(scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance, timeline, briefCheck: entry);
        var model = new FakeModel(cli, reply);
        var runner = new BriefCheckRunner(new CliOneShotRegistry([model]),
            new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance), settings,
            NullLogger<BriefCheckRunner>.Instance) { Timeout = timeout ?? BriefCheckGate.CallTimeout };
        var feed = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, config);
        var records = new StudioDecisionStore(config, new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));
        var service = new BriefCheckService(scanner, states, entry, runner, AiOperatorDecisionGateway.ForTestHost(config),
            NullLogger<BriefCheckService>.Instance, records, timeline, feed);
        return new Harness(this, scanner, states, mutations, settings, entry, runner, service, model, timeline, feed, records);
    }

    private sealed record Harness(BriefCheckTests Test, TaskScannerService Scanner, TaskStateMachine States,
        TaskMutationService Mutations, ProjectSettingsService Settings, BriefCheckEntry Entry, BriefCheckRunner Runner,
        BriefCheckService Service, FakeModel Model, TimelineLog Log, OrchestratorLog Feed, StudioDecisionStore Records)
    {
        private int _cards;

        public string CreateInPreparation() => Create(TaskStates.Preparation, creationSource: null);

        public string Create(string lane, string? creationSource) => Mutations.CreateJob(new CreateTaskRequest
        {
            Title = $"Export button {++_cards}",
            Summary = "Adds the export button for operators.",
            PromptMarkdown = Brief,
            TargetState = lane,
            WatchPath = Test.WatchPath,
            Agent = CliTypes.Codex,
            CliType = CliTypes.Codex,
            CreationSource = creationSource,
        }) ?? throw new InvalidOperationException("The card was not created.");

        public MoveJobOutcome Move(string id, string lane, string? actor = null) =>
            States.MoveJob(id, lane, Test.WatchPath, cause: actor);

        public TaskInfo Card(string id)
        {
            Scanner.InvalidateCache();
            return Scanner.FindJob(id, Test.WatchPath) ?? throw new InvalidOperationException($"Card {id} is missing.");
        }

        public IReadOnlyList<TimelineEvent> Timeline(string id) => Log.ReadAll(Card(id).FolderPath);

        public void WriteRecord(string id, BriefCheckRecord record)
        {
            var path = Path.Combine(Card(id).FolderPath, "task.json");
            var json = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(path))!;
            json[BriefCheckGate.Field] = BriefCheckGate.ToJson(record);
            File.WriteAllText(path, JsonSerializer.Serialize(json));
        }

        public async Task TickAsync()
        {
            await Task.WhenAll(Service.Tick(CancellationToken.None));
            // Findings are routed on the tick after the verdict when the card stays in Ready.
            await Task.WhenAll(Service.Tick(CancellationToken.None));
        }
    }

    private sealed class FakeModel(string cli, string reply) : ICliOneShot
    {
        public string CliType => cli;
        public string Reply { get; set; } = reply;
        public int Calls;
        public CliOneShotRequest? Last;
        public string? DecisionId;

        public async Task<CliOneShotResult> RunAsync(CliOneShotRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            Last = request;
            DecisionId = ModelInvocationPublisher.Current?.DecisionId;
            switch (Reply)
            {
                case "timeout":
                    await Task.Delay(Timeout.Infinite, ct);
                    break;
                case "error":
                    return new CliOneShotResult(false, 1, "", "provider error", TimeSpan.Zero, "", null, null, new(null, null),
                        "provider error");
            }
            return new CliOneShotResult(true, 0, Reply, "", TimeSpan.Zero, Reply,
                new OrchestratorTokenUsage { Model = request.Model, InputTokens = 25, OutputTokens = 7 }, null,
                new(null, null), null);
        }
    }
}
