using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Theory]
    [InlineData("act", "accept", "accept", TaskStates.Completed, null)]
    [InlineData("act", "reject", "reject", TaskStates.Ready, null)]
    [InlineData("act", "accept", "reject", TaskStates.HumanReview, null)]
    [InlineData(null, "accept", "accept", TaskStates.HumanReview, null)]
    [InlineData("shadow", "reject", "reject", TaskStates.HumanReview, null)]
    [InlineData("act", "accept", "accept", TaskStates.HumanReview, "owner-kept")]
    [InlineData("act", "accept", "accept", TaskStates.HumanReview, "failed-gate")]
    [InlineData("act", "accept", "accept", TaskStates.HumanReview, "unintegrated")]
    public async Task Held_acceptance_runs_the_blind_team_flow_and_applies_only_agreement_in_act(
        string? mode, string first, string second, string expectedState, string? guard)
    {
        var model = new AcceptanceAnswers(first, second);
        using var factory = BuildAcceptanceFactory(model);
        using var owner = await OwnerClientAsync(factory);
        var services = factory.Services;
        var (project, holder, _, folder) = await HoldCardAsync(factory, owner, mode,
            ownerKept: guard == "owner-kept" ? ["planning"] : null, unintegrated: guard == "unintegrated",
            legacyLaneEntry: expectedState == TaskStates.Completed);
        if (guard == "failed-gate")
        {
            var pipeline = services.GetRequiredService<PipelineExecutionLog>();
            pipeline.Begin(folder, PipelineCatalogue.Standard, project.DisplayName, "acceptance-card");
            pipeline.RecordStep(folder, new PipelineStepExecution
            {
                StepId = PipelineCatalogue.BuildTestGateStepId,
                Kind = StepKind.Tool, Status = PipelineStepStatus.Failed,
                Verdict = "fail", StartedAt = _clock.GetUtcNow().UtcDateTime, CompletedAt = _clock.GetUtcNow().UtcDateTime,
            });
        }
        var scanner = services.GetRequiredService<TaskScannerService>();
        scanner.InvalidateCache();
        TaskInfo ReadCard() => scanner.FindJob("acceptance-card", project.StorageLocation)!;
        var records = services.GetRequiredService<StudioDecisionStore>();
        var decisions = services.GetRequiredService<AcceptanceTeamDecisions>();
        var rail = services.GetRequiredService<AcceptanceRailHostedService>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await rail.RunOnceAsync(deadline.Token);
        Assert.Equal(expectedState, ReadCard().State);
        if (guard is not null)
        {
            Assert.Empty(records.List("card", "ALP-456"));
            Assert.Empty(model.Prompts);
            return;
        }
        var record = Assert.Single(records.List("card", "ALP-456"));
        var verdicts = record.Timeline.Where(step => step.TeamDecision?.Role is
            TeamDecisionCoordinator.First or TeamDecisionCoordinator.SecondOpinion).ToArray();
        Assert.Equal(2, verdicts.Length);
        Assert.Contains(verdicts, step => step.Choice == first && step.Reasons == AcceptanceAnswers.FirstReason);
        Assert.Contains(verdicts, step => step.Choice == second && step.Reasons == AcceptanceAnswers.SecondReason);
        Assert.Equal(first == second ? "agree" : "split",
            Assert.Single(record.Timeline, step => step.TeamDecision?.Role == TeamDecisionCoordinator.Comparison).TeamDecision!.Comparison);
        Assert.Equal(2, model.Prompts.Count);
        Assert.All(model.Prompts, prompt =>
        {
            Assert.Contains("Deliver a plan for the next release.", prompt);
            Assert.DoesNotContain(AcceptanceAnswers.FirstReason, prompt);
            Assert.DoesNotContain(AcceptanceAnswers.SecondReason, prompt);
        });
        await rail.RunOnceAsync(deadline.Token);
        Assert.Equal(2, model.Prompts.Count);
        Assert.Single(records.List("card", "ALP-456"));

        if (expectedState == TaskStates.Completed)
        {
            Assert.Equal("team-member:" + holder.InstanceId, ReadCard().CompletionClaim!.Actor);
            Assert.Equal("accept", records.Read(record.Id)!.Choice);
        }
        else if (expectedState == TaskStates.Ready)
        {
            var pending = ReadCard().PendingIntent!;
            Assert.Contains(AcceptanceAnswers.FirstReason, pending.Prompt);
            Assert.Contains(AcceptanceAnswers.SecondReason, pending.Prompt);
            Assert.Equal("team-member:" + holder.InstanceId, pending.Author);
            Assert.Equal(record.Id, pending.IntentId);
            Assert.Equal("reject", records.Read(record.Id)!.Choice);
        }
        else
        {
            Assert.Equal(StudioDecisionStatuses.Open, record.Status);
            Assert.Null(ReadCard().PendingIntent);
            Assert.Null(ReadCard().CompletionClaim);
            if (mode == "act")
            {
                var final = Assert.Single(record.Timeline, step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome);
                Assert.Null(final.Choice);
                Assert.Contains("owner", final.Reasons);
                WriteAcceptanceEvidence("split.json", record);
            }
            else
            {
                var move = await services.GetRequiredService<TaskTransitionService>().MoveAsync(
                    ReadCard().Id, TaskStates.Completed, project.StorageLocation, deadline.Token,
                    cause: "human:owner", reason: "The owner reviewed the release plan.", operatorOverride: true);
                Assert.Equal(MoveJobStatus.Success, move.Status);
                decisions.ReconcilePending();
                var compared = records.Read(record.Id)!;
                Assert.Equal("accept", compared.Choice);
                Assert.Contains(compared.Timeline, step => step.Kind == "acceptance-human-outcome"
                    && step.Reasons!.Contains(first == "accept" ? "agrees" : "differs"));
                if (mode is null) WriteAcceptanceEvidence("shadow-comparison.json", compared);
            }
        }
        Assert.Contains(services.GetRequiredService<TimelineLog>().ReadAll(ReadCard().FolderPath),
            row => row.Details?.GetValueOrDefault("action") == "team-verdicts"
                && row.Summary.Contains(AcceptanceAnswers.FirstReason) && row.Summary.Contains(AcceptanceAnswers.SecondReason));
    }

    [Fact]
    public async Task A_capacity_refusal_keeps_one_question_open_until_both_verdicts_are_there()
    {
        var model = new ScriptedAnswers { First = ScriptedAnswers.NoQuota, Second = ScriptedAnswers.NoQuota };
        using var factory = BuildAcceptanceFactory(model);
        using var owner = await OwnerClientAsync(factory);
        var (_, holder, giver, folder) = await HoldCardAsync(factory, owner, "act");
        var records = factory.Services.GetRequiredService<StudioDecisionStore>();

        for (var pass = 0; pass < 10; pass++)
        {
            await PassAsync(factory);
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Equal(20, model.Prompts.Count);
        var waiting = Assert.Single(records.List("card", "ALP-456"));
        Assert.Equal((StudioDecisionStatuses.Open, (string?)null), (waiting.Status, waiting.Choice));
        Assert.DoesNotContain(waiting.Timeline, step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome);
        var missing = waiting.Timeline.Where(step => step.TeamDecision?.Missing is not null).ToArray();
        Assert.Equal(2, missing.Length);
        Assert.All(missing, step =>
        {
            Assert.Equal(0, step.TeamDecision!.Missing!.FailedAttempts);
            Assert.Equal(TimeSpan.FromMinutes(9), step.AtUtc - step.TeamDecision.Missing.SinceUtc);
        });
        var row = Assert.Single(AcceptanceRows(factory, folder));
        Assert.Equal(AcceptanceTeamDecisions.MissingVerdictAction, row.Details!["action"]);
        foreach (var member in new[] { holder, giver })
            Assert.Contains($"{member.Name}: no verdict yet, no Claude account with a current usage reading", row.Summary);
        WriteAcceptanceEvidence("waiting-for-capacity.json", waiting);

        // The process stopped after the record was saved and before the card row was: the next pass adds the row.
        File.Delete(TaskPaths.TimelineLog(folder));
        await PassAsync(factory);
        Assert.Equal(row.Summary, Assert.Single(AcceptanceRows(factory, folder)).Summary);

        (model.First, model.Second) = ("accept", "reject");
        await PassAsync(factory);
        var split = Assert.Single(records.List("card", "ALP-456"));
        Assert.Equal(2, split.Deciders.Count());
        Assert.Contains("differ", Assert.Single(split.Timeline,
            step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome).Reasons);
        await PassAsync(factory);
        Assert.Equal(24, model.Prompts.Count);
    }

    [Fact]
    public async Task Only_the_missing_verdict_is_asked_again_and_agreement_then_applies()
    {
        var model = new ScriptedAnswers { First = "accept", Second = ScriptedAnswers.UsageLimit };
        using var factory = BuildAcceptanceFactory(model);
        using var owner = await OwnerClientAsync(factory);
        var (project, holder, _, _) = await HoldCardAsync(factory, owner, "act", legacyLaneEntry: true);
        var records = factory.Services.GetRequiredService<StudioDecisionStore>();

        await PassAsync(factory);
        var waiting = Assert.Single(records.List("card", "ALP-456"));
        Assert.Null(waiting.Choice);
        Assert.Contains("no verdict yet, the provider refused the call for quota or capacity", waiting.Reasons);
        Assert.Equal(2, model.Prompts.Count);

        model.Prompts.Clear();
        (model.First, model.Second) = ("reject", "accept");
        await PassAsync(factory);
        var prompt = Assert.Single(model.Prompts);
        Assert.False(ScriptedAnswers.IsFirst(prompt));
        Assert.DoesNotContain(ScriptedAnswers.Reason, prompt);
        Assert.Equal("accept", records.Read(waiting.Id)!.Choice);
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob("acceptance-card", project.StorageLocation)!;
        Assert.Equal((TaskStates.Completed, "team-member:" + holder.InstanceId), (card.State, card.CompletionClaim!.Actor));
    }

    [Theory]
    [InlineData("not json", "the answer had no valid verdict and reason")]
    [InlineData("maybe", "the answer had no valid verdict and reason")]
    [InlineData(ScriptedAnswers.Broken, "the model call failed: the connection was reset")]
    [InlineData(ScriptedAnswers.TimedOut, "the model call timed out")]
    public async Task Three_failed_attempts_of_one_member_leave_the_decision_with_the_owner(string answer, string reason)
    {
        var model = new ScriptedAnswers { First = answer, Second = "accept" };
        using var factory = BuildAcceptanceFactory(model);
        using var owner = await OwnerClientAsync(factory);
        var (_, holder, _, folder) = await HoldCardAsync(factory, owner, "act");
        var records = factory.Services.GetRequiredService<StudioDecisionStore>();

        for (var pass = 0; pass < 5; pass++) await PassAsync(factory);

        Assert.Equal((3, 1), (model.Prompts.Count(ScriptedAnswers.IsFirst), model.Prompts.Count(prompt => !ScriptedAnswers.IsFirst(prompt))));
        var record = Assert.Single(records.List("card", "ALP-456"));
        var final = Assert.Single(record.Timeline, step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome);
        Assert.Equal((StudioDecisionStatuses.Open, (string?)null), (record.Status, final.Choice));
        Assert.Equal($"No verdict from {holder.Name} after 3 failed attempts, last reason: {reason}. The decision goes to the owner.", final.Reasons);
        Assert.Equal([AcceptanceTeamDecisions.MissingVerdictAction, "team-verdicts"],
            AcceptanceRows(factory, folder).Select(row => row.Details!["action"]));
        Assert.Contains(final.Reasons!, AcceptanceRows(factory, folder).Last().Summary);
    }

    [Fact]
    public async Task A_revised_plan_in_the_same_lane_requires_two_fresh_verdicts()
    {
        var model = new ScriptedAnswers { First = "accept", Second = ScriptedAnswers.NoQuota };
        using var factory = BuildAcceptanceFactory(model);
        using var owner = await OwnerClientAsync(factory);
        var (project, _, _, folder) = await HoldCardAsync(factory, owner, "act");
        var records = factory.Services.GetRequiredService<StudioDecisionStore>();
        await PassAsync(factory);
        var first = Assert.Single(records.List("card", "ALP-456"));

        File.WriteAllText(Path.Combine(folder, "results", "status.md"), "A revised plan changes the release date.");
        model.First = "reject";
        model.Second = "accept";
        await PassAsync(factory);

        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        Assert.Equal(TaskStates.HumanReview, scanner.FindJob("acceptance-card", project.StorageLocation)!.State);
        Assert.Equal("acceptance-superseded", records.Read(first.Id)!.Timeline.Last().Kind);
        Assert.Equal(4, model.Prompts.Count);
        Assert.Equal(2, model.Prompts.Count(prompt => prompt.Contains("A revised plan changes the release date.")));
    }

    [Fact]
    public async Task A_new_delivery_closes_the_question_that_waits_for_a_verdict()
    {
        var model = new ScriptedAnswers { First = "accept", Second = ScriptedAnswers.NoQuota };
        using var factory = BuildAcceptanceFactory(model);
        using var owner = await OwnerClientAsync(factory);
        var (_, _, _, folder) = await HoldCardAsync(factory, owner, "act");
        var records = factory.Services.GetRequiredService<StudioDecisionStore>();
        await PassAsync(factory);
        var first = Assert.Single(records.List("card", "ALP-456"));

        var path = Path.Combine(folder, "task.json");
        var card = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        card["enteredLaneAt"] = DateTime.UnixEpoch.AddDays(1);
        File.WriteAllText(path, card.ToJsonString());
        factory.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        await PassAsync(factory);

        Assert.Equal("acceptance-superseded", records.Read(first.Id)!.Timeline.Last().Kind);
        var next = Assert.Single(records.List("card", "ALP-456"), record => record.Id != first.Id);
        Assert.Equal(StudioDecisionStatuses.Open, next.Status);
        Assert.Equal(4, model.Prompts.Count);
    }

    private WebApplicationFactory<Program> BuildAcceptanceFactory(ICliOneShot model) => BuildFactory(configureServices: services =>
    {
        TestHostFactory.RemoveBackgroundHostedServices(services);
        services.RemoveAll<CliOneShotRegistry>();
        services.AddSingleton(new CliOneShotRegistry([model]));
    });

    private static async Task PassAsync(WebApplicationFactory<Program> factory)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await factory.Services.GetRequiredService<AcceptanceRailHostedService>().RunOnceAsync(deadline.Token);
    }

    private static TimelineEvent[] AcceptanceRows(WebApplicationFactory<Program> factory, string folder) =>
        factory.Services.GetRequiredService<TimelineLog>().ReadAll(folder)
            .Where(row => row.Kind == TimelineEventKinds.AcceptanceRailActed && row.Details?.ContainsKey("decisionId") == true).ToArray();

    private async Task<(ProjectRecord Project, TeamMemberActivationV1 Holder, TeamMemberActivationV1 Giver, string Folder)> HoldCardAsync(
        WebApplicationFactory<Program> factory, HttpClient owner, string? mode, string[]? ownerKept = null,
        bool unintegrated = false, bool legacyLaneEntry = false, string giverRole = "quality-lead")
    {
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        var collection = $"/api/workspaces/{scope.WorkspaceId}/team-members/instances";
        var holder = await CreateNoteTeamMember(owner, collection, new("design-lead", new(TeamMemberPlaces.Project, project.Id)));
        var giver = await CreateNoteTeamMember(owner, collection, new(giverRole, new(TeamMemberPlaces.Project, project.Id)));
        // Ordinary team members become active after their probation.
        _clock.Advance(TimeSpan.FromDays(30));
        var team = new TeamDefinition(1, [holder.InstanceId!, giver.InstanceId!],
            [new(TeamRelation.SecondOpinionFor, giver.InstanceId!, holder.InstanceId!)],
            [new(OperatorOperationIds.CardAcceptance, TeamDecisionRight.WithSecondOpinion, holder.Handle!, scope, mode,
                ownerKept)]);
        services.GetRequiredService<StudioDataRepository>().Write(null,
            new Dictionary<string, string?> { [scope.Path] = JsonSerializer.Serialize(team, TeamDefinition.Json) },
            StudioDataAuthor.Studio, "Publish test acceptance rights");

        var folder = Path.Combine(project.StorageLocation, TaskStates.HumanReview, "acceptance-card");
        Directory.CreateDirectory(Path.Combine(folder, "results"));
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "acceptance-card", key = "ALP-456", title = "Held acceptance", state = TaskStates.HumanReview,
            order = 1, agent = "codex", mode = unintegrated ? "coding" : "planning", noBranchExpected = !unintegrated,
            enteredLaneAt = legacyLaneEntry ? (DateTime?)null : DateTime.UnixEpoch,
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Deliver a plan for the next release.");
        File.WriteAllText(Path.Combine(folder, "results", "status.md"), "The release plan was delivered.");
        services.GetRequiredService<TaskScannerService>().InvalidateCache();
        return (project, holder, giver, folder);
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected static void WriteAcceptanceEvidence(string name, StudioDecisionRecord record)
    {
        if (Environment.GetEnvironmentVariable("JOB_RESULTS_DIR") is { } results && Directory.Exists(results))
            File.WriteAllText(Path.Combine(results, name), JsonSerializer.Serialize(record,
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
    }

    private protected sealed class AcceptanceAnswers(string first, string second, Action? answering = null) : ICliOneShot
    {
        internal const string FirstReason = "The first reviewer evaluated the release plan.";
        internal const string SecondReason = "The second reviewer checked the acceptance gap.";
        public string CliType => "claude";
        public ConcurrentBag<string> Prompts { get; } = [];
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CliOneShotResult> RunAsync(CliOneShotRequest request, CancellationToken ct = default)
        {
            Prompts.Add(request.Prompt);
            if (Prompts.Count >= 2) _both.TrySetResult();
            await _both.Task.WaitAsync(ct);
            var isFirst = request.Prompt.StartsWith("You are deciding held-card acceptance as Design lead.", StringComparison.Ordinal);
            if (isFirst) answering?.Invoke();
            var answer = JsonSerializer.Serialize(new
            {
                outcome = isFirst ? first : second,
                reason = isFirst ? FirstReason : SecondReason,
                sensitivity = "not-sensitive",
            });
            return new(true, 0, answer, "", TimeSpan.Zero, answer, null, null, new(null, null), null);
        }
    }

    /// <summary>Answers the first and second reviewer by script: an outcome, a refusal, a failure or raw text.</summary>
    private protected sealed class ScriptedAnswers : ICliOneShot
    {
        internal const string NoQuota = "no-quota";
        internal const string UsageLimit = "usage-limit";
        internal const string Broken = "broken";
        internal const string TimedOut = "timed-out";
        internal const string Reason = "The scripted reviewer evaluated the release plan.";
        public string CliType => "claude";
        public ConcurrentBag<string> Prompts { get; } = [];
        internal string First { get; set; } = "";
        internal string Second { get; set; } = "";

        internal static bool IsFirst(string prompt) =>
            prompt.StartsWith("You are deciding held-card acceptance as Design lead.", StringComparison.Ordinal);

        public Task<CliOneShotResult> RunAsync(CliOneShotRequest request, CancellationToken ct = default)
        {
            Prompts.Add(request.Prompt);
            var script = IsFirst(request.Prompt) ? First : Second;
            return script switch
            {
                NoQuota => Task.FromResult(Failed("[quota-deferred] No priced model has quota.") with { QuotaDeferred = true }),
                UsageLimit => Task.FromResult(Failed("API Error: 429 rate limit exceeded")),
                Broken => Task.FromResult(Failed("the connection was reset")),
                TimedOut => Task.FromException<CliOneShotResult>(new TimeoutException()),
                "not json" => Task.FromResult(Answer(script)),
                _ => Task.FromResult(Answer(JsonSerializer.Serialize(new { outcome = script, reason = Reason, sensitivity = "sensitive" }))),
            };
        }

        private static CliOneShotResult Failed(string error) =>
            new(false, 1, "", "", TimeSpan.Zero, "", null, null, new(null, null), error);

        private static CliOneShotResult Answer(string text) =>
            new(true, 0, text, "", TimeSpan.Zero, text, null, null, new(null, null), null);
    }
}
