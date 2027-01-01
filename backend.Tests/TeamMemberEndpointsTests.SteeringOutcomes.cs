using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TeamMembers;
using AgentStudio.Pipeline;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsSteeringTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Steering_trial_starts_on_the_deployed_declaration_stops_on_a_new_unsafe_event_and_closes_only_on_a_verified_revert()
    {
        var fixture = await StartSteeringTrialAsync();
        using var _ = fixture.Factory;
        var (project, ledger) = (fixture.Project, fixture.Ledger);
        var experiment = fixture.Experiment;

        // The receipt pins the trial, the last green declaration, cohorts, denominators, tolerances and stop rules.
        Assert.Equal((SteeringExperimentStates.AwaitingDeployment, Trial, Green), (experiment.State, experiment.TrialRevision, experiment.RevertTarget));
        Assert.Equal(["frontend-build"], experiment.StageCohort);
        Assert.Equal([SteeringDeclaration], experiment.TestedPaths);
        Assert.Equal(SteeringOutcomeRule.Current, experiment.Rule);
        Assert.Equal(SteeringOutcomePolicy.StopRules(experiment.Rule), experiment.StopRules);
        Assert.NotEmpty(experiment.Denominators);
        Assert.Equal(SteeringOutcomeReasons.DeploymentPending, experiment.Outcome!.Reason);

        // A gate run of the trial revision without the stage declaration does not start the window.
        var now = _clock.GetUtcNow();
        RecordSteeringStage(fixture.Factory, project, "trial-undeclared", Trial, GateStageOutcome.Passed, now.AddMinutes(-20), declaration: null);
        await fixture.ReconcileAsync();
        Assert.Null(fixture.Experiment.Deployment);
        RecordSteeringStage(fixture.Factory, project, "trial-1", Trial, GateStageOutcome.Passed, now.AddMinutes(-10));
        await fixture.ReconcileAsync();
        experiment = fixture.Experiment;
        Assert.Equal((SteeringExperimentStates.Trial, "trial-1"), (experiment.State, experiment.Deployment!.Attempt));
        Assert.Equal(["gate-1"], experiment.HostCohort);
        Assert.Equal(experiment.Deployment.AtUtc.AddDays(7), experiment.TrialToUtc);
        Assert.Equal(experiment.Deployment.AtUtc.AddDays(-7), experiment.BaselineFromUtc);
        Assert.Equal(SteeringOutcomeReasons.WindowOpen, experiment.Outcome!.Reason);
        Assert.Equal(["trial-1"], experiment.Outcome.Trial!.Attempts);

        // The Steering area keeps one experiment: the trial holds it although its card is completed.
        Assert.Single(ledger.Read(project.WorkspaceId).Cases);

        // A hang the baseline never had stops the trial at once; the red integration tip keeps the line with its recovery.
        var postMerge = fixture.Factory.Services.GetRequiredService<PostMergeRunStore>();
        postMerge.SetDevelopDisposition(project.Id, "red", "fixture line stop");
        RecordSteeringStage(fixture.Factory, project, "trial-2", Trial, GateStageOutcome.ExecutionTimedOut, now.AddMinutes(-5));
        fixture.Head.Value = Trial;
        await fixture.ReconcileAsync();
        experiment = fixture.Experiment;
        Assert.Equal(SteeringExperimentStates.Reverting, experiment.State);
        Assert.NotNull(experiment.StoppedAtUtc);
        Assert.Equal(("stop", SteeringOutcomeReasons.NewUnsafeResourceEvent), (experiment.Outcome!.Verdict, experiment.Outcome.Reason));
        Assert.Equal(["trial-1", "trial-2"], experiment.Outcome.Trial!.Attempts);
        Assert.Equal((SteeringRevertStates.Held, SteeringRevertReasons.RedTipRecoveryOwns),
            (experiment.Revert!.State, experiment.Revert.Reason));
        Assert.Empty(SteeringCards(fixture.Scanner, project).Where(card => card.CreationSource!.Contains("/" + SteeringCaseCards.RevertPrefix)));

        // With the line green again, the same scoped card path receives exactly one revert request.
        postMerge.SetDevelopDisposition(project.Id, "green", null);
        await fixture.ReconcileAsync();
        await fixture.ReconcileAsync();
        experiment = fixture.Experiment;
        Assert.Equal(SteeringRevertStates.Requested, experiment.Revert!.State);
        var revertRecord = ledger.Find(project.WorkspaceId, experiment.Revert.ConditionKey)!;
        Assert.Equal((fixture.ConditionKey, SteeringCaseStates.Created), (revertRecord.RevertOf, revertRecord.State));
        Assert.Equal([SteeringDeclaration], revertRecord.AllowedPaths);
        var revert = fixture.Scanner.FindJob(revertRecord.CardId, project.StorageLocation)!;
        Assert.Equal((TaskStates.Ready, SteeringCaseCards.Source(revertRecord)), (revert.State, revert.CreationSource));
        var brief = File.ReadAllText(Path.Combine(revert.FolderPath, "prompt.md"));
        foreach (var text in new[] { "# Steering revert", Green, Trial, "trial-2", SteeringOutcomeReasons.NewUnsafeResourceEvent, SteeringDeclaration })
            Assert.Contains(text, brief);

        // A restart between the intent and its confirmation settles the same card.
        ledger.Put(revertRecord with { State = SteeringCaseStates.Creating });
        await fixture.ReconcileAsync();
        Assert.Equal(SteeringCaseStates.Created, ledger.Find(project.WorkspaceId, revertRecord.ConditionKey)!.State);
        Assert.Single(SteeringCards(fixture.Scanner, project).Where(card => card.Id == revertRecord.CardId));
        Assert.Equal(2, SteeringCards(fixture.Scanner, project).Count);

        // The revert card keeps the authorized-diff boundary: only the tested paths may change.
        var scope = fixture.Factory.Services.GetRequiredService<SteeringDeliveryScope>();
        fixture.Diffs.Changes[new string('1', 40)] = [new("M", SteeringDeclaration, null, 1, false)];
        fixture.Diffs.Changes[new string('2', 40)] = [new("M", SteeringScript, null, 0, false)];
        Assert.NotEqual(SteeringDiffOutcome.Refuse, scope.Check(revert, "/unused", "develop", new string('1', 40))!.Outcome);
        Assert.Equal(SteeringDiffOutcome.Refuse, scope.Check(revert, "/unused", "develop", new string('2', 40))!.Outcome);

        // Integrated but not yet verified green: the experiment stays open.
        fixture.History.Add(Restored, "v1");
        CompleteSteeringCard(fixture, revert, Restored);
        await fixture.ReconcileAsync();
        Assert.Equal((SteeringExperimentStates.Reverting, SteeringRevertReasons.RestoredVerificationPending),
            (fixture.Experiment.State, fixture.Experiment.Revert!.Reason));

        Assert.True(PublishedGateEvidenceStore.Append(project.StorageLocation, new PublishedGateEvidence(
            project.Id, "develop", Restored, "pre-develop-build", revert.Id, "Ok", "fixture", Restored, _clock.GetUtcNow())));
        await fixture.ReconcileAsync();
        experiment = fixture.Experiment;
        Assert.Equal(SteeringExperimentStates.Reverted, experiment.State);
        Assert.Equal((SteeringRevertStates.Restored, SteeringRevertReasons.RestoredVerified, Restored),
            (experiment.Revert!.State, experiment.Revert.Reason, experiment.Revert.RestoredRevision));
        Assert.Contains(Restored, experiment.Revert.RestoredVerification);
        Assert.Equal(2, SteeringCards(fixture.Scanner, project).Count);

        var view = await ReadOk(fixture.Owner.GetAsync($"/api/workspaces/{project.WorkspaceId}/team-members/steering/cases"));
        Assert.Contains(view.GetProperty("cases").EnumerateArray(), row => row.TryGetProperty("experiment", out var value)
            && value.ValueKind == System.Text.Json.JsonValueKind.Object && value.GetProperty("state").GetString() == SteeringExperimentStates.Reverted);
    }

    [Fact]
    public async Task A_newer_human_edit_holds_the_revert_until_the_Owner_reconciles_it()
    {
        var fixture = await StartSteeringTrialAsync();
        using var _ = fixture.Factory;
        var (project, path) = (fixture.Project, $"/api/workspaces/{fixture.Project.WorkspaceId}/team-members/steering/experiments");
        var now = _clock.GetUtcNow();
        RecordSteeringStage(fixture.Factory, project, "trial-1", Trial, GateStageOutcome.Passed, now.AddMinutes(-10));
        await fixture.ReconcileAsync();

        fixture.History.Add(HumanEdit, "v3");
        fixture.Head.Value = HumanEdit;
        RecordSteeringStage(fixture.Factory, project, "trial-2", HumanEdit, GateStageOutcome.Failed, now.AddMinutes(-5));
        await fixture.ReconcileAsync();
        var experiment = fixture.Experiment;
        Assert.Equal(SteeringOutcomeReasons.NewVerificationFailure, experiment.Outcome!.Reason);
        Assert.Equal((SteeringRevertStates.Held, SteeringRevertReasons.InterveningEdit), (experiment.Revert!.State, experiment.Revert.Reason));
        Assert.Equal([HumanEdit], experiment.Revert.InterveningEdits!.Select(edit => edit.Commit));
        await fixture.ReconcileAsync();
        Assert.Single(SteeringCards(fixture.Scanner, project));

        // The reconciliation is the Owner's, bound to the current integration revision.
        var stale = await fixture.Owner.PostAsJsonAsync($"{path}/{experiment.ExperimentId}/reconcile", new { resolution = "revert", head = Trial });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("steering-head-moved", await stale.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest,
            (await fixture.Owner.PostAsJsonAsync($"{path}/{experiment.ExperimentId}/reconcile", new { resolution = "overwrite", head = HumanEdit })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await fixture.Owner.PostAsJsonAsync($"{path}/exp-unknown/reconcile", new { resolution = "revert", head = HumanEdit })).StatusCode);
        await ReadOk(fixture.Owner.PostAsJsonAsync($"{path}/{experiment.ExperimentId}/reconcile", new { resolution = "revert", head = HumanEdit }));
        await ReadOk(fixture.Owner.PostAsJsonAsync($"{path}/{experiment.ExperimentId}/reconcile", new { resolution = "revert", head = HumanEdit }));

        await fixture.ReconcileAsync();
        experiment = fixture.Experiment;
        Assert.Equal((SteeringRevertStates.Requested, HumanEdit), (experiment.Revert!.State, experiment.Revert.AcknowledgedHead));
        var revert = fixture.Scanner.FindJob(fixture.Ledger.Find(project.WorkspaceId, experiment.Revert.ConditionKey)!.CardId,
            project.StorageLocation)!;
        Assert.Contains($"The Owner reconciled these commits at `{HumanEdit}`", File.ReadAllText(Path.Combine(revert.FolderPath, "prompt.md")));
        Assert.Equal(HttpStatusCode.Conflict,
            (await fixture.Owner.PostAsJsonAsync($"{path}/{experiment.ExperimentId}/reconcile", new { resolution = "keep", head = HumanEdit })).StatusCode);
    }

    [Fact]
    public async Task Comparable_windows_retain_the_change_with_exact_evidence_once_the_receipts_cover_the_window()
    {
        var fixture = await StartSteeringTrialAsync(baselinePasses: 32);
        using var _ = fixture.Factory;
        var project = fixture.Project;
        var start = _clock.GetUtcNow().AddMinutes(-10);
        RecordSteeringStage(fixture.Factory, project, "trial-0", Trial, GateStageOutcome.Passed, start);
        await fixture.ReconcileAsync();
        // A gate host outside the baseline cohort is excluded and counted, not compared.
        RecordSteeringStage(fixture.Factory, project, "trial-other-host", Trial, GateStageOutcome.Passed, start.AddHours(1), host: "gate-9");
        for (var index = 1; index <= 32; index++)
            RecordSteeringStage(fixture.Factory, project, $"trial-{index}", Trial, GateStageOutcome.Passed, start.AddHours(4 * index));
        _clock.SetUtcNow(start.AddDays(7).AddHours(1));
        RenewSteeringGrant(fixture);
        await fixture.ReconcileAsync();
        Assert.Equal((SteeringExperimentStates.Trial, SteeringOutcomeReasons.EvidencePending),
            (fixture.Experiment.State, fixture.Experiment.Outcome!.Reason));

        RecordSteeringStage(fixture.Factory, project, "after-window", Trial, GateStageOutcome.Passed, start.AddDays(7).AddMinutes(30));
        await fixture.ReconcileAsync();
        var experiment = fixture.Experiment;
        Assert.Equal(SteeringExperimentStates.Retained, experiment.State);
        Assert.NotNull(experiment.ClosedAtUtc);
        var outcome = experiment.Outcome!;
        Assert.Equal(("retain", SteeringOutcomeReasons.Improved, true), (outcome.Verdict, outcome.Reason, outcome.Improved));
        Assert.Equal((33, 1), (outcome.Trial!.Facts.Eligible, outcome.Trial.Facts.ExcludedHosts));
        Assert.Equal(34, outcome.Baseline!.Facts.Eligible); // 32 passes and the two OOM kills of the case.
        Assert.Equal(2, outcome.Baseline.Facts.OomKills);
        Assert.DoesNotContain("trial-other-host", outcome.Trial.Attempts);
        Assert.DoesNotContain("after-window", outcome.Trial.Attempts);
        Assert.StartsWith("sha256:", outcome.EvidenceDigest);

        // Closed experiments free the area and take no further effect.
        await fixture.ReconcileAsync();
        Assert.Equal((outcome.EvidenceDigest, outcome.AtUtc), (fixture.Experiment.Outcome!.EvidenceDigest, fixture.Experiment.Outcome.AtUtc));
        Assert.Single(SteeringCards(fixture.Scanner, project));
    }

    [Fact]
    public async Task A_trial_without_a_deployed_declaration_receipt_closes_inconclusive()
    {
        var fixture = await StartSteeringTrialAsync();
        using var _ = fixture.Factory;
        _clock.Advance(TimeSpan.FromDays(7));
        RenewSteeringGrant(fixture);
        await fixture.ReconcileAsync();
        Assert.Equal((SteeringExperimentStates.Inconclusive, SteeringOutcomeReasons.DeploymentUnproven),
            (fixture.Experiment.State, fixture.Experiment.Outcome!.Reason));
        Assert.Null(fixture.Experiment.Revert);
    }

    [Fact]
    public async Task Gate_receipts_that_stop_before_the_window_end_close_the_trial_inconclusive()
    {
        var fixture = await StartSteeringTrialAsync();
        using var _ = fixture.Factory;
        RecordSteeringStage(fixture.Factory, fixture.Project, "trial-1", Trial, GateStageOutcome.Passed, _clock.GetUtcNow().AddMinutes(-10));
        await fixture.ReconcileAsync();
        _clock.Advance(TimeSpan.FromDays(7).Add(TimeSpan.FromHours(12)));
        RenewSteeringGrant(fixture);
        await fixture.ReconcileAsync();
        Assert.Equal((SteeringExperimentStates.Trial, SteeringOutcomeReasons.EvidencePending),
            (fixture.Experiment.State, fixture.Experiment.Outcome!.Reason));
        _clock.Advance(TimeSpan.FromHours(13));
        await fixture.ReconcileAsync();
        Assert.Equal((SteeringExperimentStates.Inconclusive, SteeringOutcomeReasons.EvidenceStale),
            (fixture.Experiment.State, fixture.Experiment.Outcome!.Reason));
        Assert.Null(fixture.Experiment.Revert);
        Assert.Single(SteeringCards(fixture.Scanner, fixture.Project));
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected static readonly string Green = new('a', 40), Trial = new('b', 40), Restored = new('d', 40), HumanEdit = new('e', 40);

    /// <summary>
    /// A linear integration line. A revision contains every commit at or before it; the tested
    /// declaration of a revision is the value of the latest commit at or before it that set one.
    /// </summary>
    private protected sealed class FakeSteeringHistory : ISteeringRevisionHistory
    {
        private readonly List<(string Commit, string? Declaration)> _line = [];
        public bool Readable { get; set; } = true;

        public void Add(string commit, string? declaration) => _line.Add((commit, declaration));

        private int Index(string sha) => _line.FindIndex(row => string.Equals(row.Commit, sha, StringComparison.OrdinalIgnoreCase));

        public bool? Contains(ProjectRecord project, string revision, string commit)
            => !Readable || Index(revision) < 0 || Index(commit) < 0 ? null : Index(commit) <= Index(revision);

        public IReadOnlyList<string>? ChangedPaths(ProjectRecord project, string commit)
            => Index(commit) >= 0 && _line[Index(commit)].Declaration is not null ? [SteeringDeclaration] : [];

        public IReadOnlyList<SteeringInterveningEdit>? Edits(ProjectRecord project, string from, string to,
            IReadOnlyList<string> paths, string? excludeChangeOf)
        {
            if (!Readable || Index(from) < 0 || Index(to) < 0) return null;
            return _line.Skip(Index(from) + 1).Take(Index(to) - Index(from))
                .Where(row => row.Declaration is not null && row.Commit != excludeChangeOf && paths.Contains(SteeringDeclaration))
                .Select(row => new SteeringInterveningEdit(row.Commit, [SteeringDeclaration])).ToArray();
        }

        public bool? SameContent(ProjectRecord project, string left, string right, IReadOnlyList<string> paths)
            => !Readable || Index(left) < 0 || Index(right) < 0 ? null : Declared(left) == Declared(right);

        private string? Declared(string revision)
            => _line.Take(Index(revision) + 1).LastOrDefault(row => row.Declaration is not null).Declaration;
    }

    private protected sealed record SteeringTrialFixture(WebApplicationFactory<Program> Factory, ProjectRecord Project, HttpClient Owner,
        FixedSteeringRevision Head, FakeSteeringHistory History, FixedSteeringDiff Diffs, string ConditionKey)
    {
        public SteeringCaseCards Cards => Factory.Services.GetRequiredService<SteeringCaseCards>();
        public SteeringCaseLedger Ledger => Factory.Services.GetRequiredService<SteeringCaseLedger>();
        public TaskScannerService Scanner => Factory.Services.GetRequiredService<TaskScannerService>();
        public SteeringExperimentRecord Experiment => Ledger.Find(Project.WorkspaceId, ConditionKey)!.Experiment!;
        public Task ReconcileAsync() => Cards.ReconcileAsync(Project.WorkspaceId, default);
    }

    /// <summary>
    /// Opens one Steering card from a Fleet operator case with two OOM kills at the green revision, then
    /// completes it with the trial revision integrated, and pins its experiment.
    /// </summary>
    private protected async Task<SteeringTrialFixture> StartSteeringTrialAsync(int baselinePasses = 0)
    {
        var head = new FixedSteeringRevision();
        var history = new FakeSteeringHistory();
        var diffs = new FixedSteeringDiff();
        var factory = BuildFactory(configureServices: services =>
        {
            services.RemoveAll<ISteeringProjectRevision>();
            services.AddSingleton<ISteeringProjectRevision>(head);
            services.RemoveAll<ISteeringRevisionHistory>();
            services.AddSingleton<ISteeringRevisionHistory>(history);
            services.RemoveAll<ISteeringDeliveryDiff>();
            services.AddSingleton<ISteeringDeliveryDiff>(diffs);
        });
        var (project, _, owner) = await ActivateSteeringAsync(factory);
        history.Add(Green, "v1");
        history.Add(head.Value!, null);
        history.Add(Trial, "v2");
        var now = _clock.GetUtcNow();
        Assert.True(PublishedGateEvidenceStore.Append(project.StorageLocation, new PublishedGateEvidence(
            project.Id, "develop", Green, "pre-develop-build", "alpha-card", "Ok", "fixture", Green, now.AddDays(-5))));
        for (var index = 0; index < baselinePasses; index++)
            RecordSteeringStage(factory, project, $"base-{index}", Green, GateStageOutcome.Passed, now.AddDays(-6).AddHours(4 * index));
        RecordSteeringStage(factory, project, "base-oom-1", Green, GateStageOutcome.OomKilled, now.AddHours(-3));
        RecordSteeringStage(factory, project, "base-oom-2", Green, GateStageOutcome.OomKilled, now.AddHours(-2));
        await RecordFleetCaseAsync(factory, project, "r1", "alpha-card", now);

        var cards = factory.Services.GetRequiredService<SteeringCaseCards>();
        var created = Assert.Single((await cards.ReconcileAsync(project.WorkspaceId, default)).Decisions, row => row.Action == "create");
        var ledger = factory.Services.GetRequiredService<SteeringCaseLedger>();
        var record = ledger.Find(project.WorkspaceId, created.ConditionKey)!;
        var fixture = new SteeringTrialFixture(factory, project, owner, head, history, diffs, created.ConditionKey);
        CompleteSteeringCard(fixture, fixture.Scanner.FindJob(record.CardId, project.StorageLocation)!, Trial);
        await fixture.ReconcileAsync();
        Assert.NotNull(ledger.Find(project.WorkspaceId, created.ConditionKey)!.Experiment);
        return fixture;
    }

    /// <summary>
    /// Standing grants last seven days; a lapsed grant stops Steering reads, so a trial window that outlives it
    /// is measured only after the Owner renews it with a fresh step-up.
    /// </summary>
    private protected void RenewSteeringGrant(SteeringTrialFixture fixture)
    {
        var security = fixture.Factory.Services.GetRequiredService<AccessSecurityStore>();
        var session = security.Login("first.owner", Password, "steering-renewal", CurrentCode(), requireSecondFactor: true);
        var owner = security.AuthenticateSession(session.SessionToken)!;
        owner = security.ConfirmStepUp(owner, StepUpActions.TeamGrantsRenew, CurrentCode());
        Assert.Single(security.RenewTeamMemberTeamGrants(fixture.Project.WorkspaceId, [SteeringPolicy.Id], owner).Renewed);
    }

    private protected void CompleteSteeringCard(SteeringTrialFixture fixture, TaskInfo card, string commit)
    {
        var file = Path.Combine(card.FolderPath, "task.json");
        var json = JsonNode.Parse(File.ReadAllText(file))!;
        json["state"] = TaskStates.Completed;
        json["completionClaim"] = new JsonObject
        {
            ["basis"] = CompletionClaimBases.IntegratedDelivery,
            ["evidence"] = "fixture integration",
            ["commitSha"] = commit,
            ["recordedAt"] = _clock.GetUtcNow().UtcDateTime.ToString("O"),
        };
        File.WriteAllText(file, json.ToJsonString());
        var folder = card.FolderPath;
        if (string.Equals(Path.GetFileName(Path.GetDirectoryName(folder)), card.State, StringComparison.Ordinal))
        {
            var completed = Path.Combine(card.WatchPath, TaskStates.Completed, Path.GetFileName(folder));
            Directory.CreateDirectory(Path.GetDirectoryName(completed)!);
            Directory.Move(folder, completed);
        }
        fixture.Factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        fixture.Scanner.InvalidateCache();
        var reread = fixture.Scanner.FindJob(card.Id, fixture.Project.StorageLocation)!;
        Assert.Equal((TaskStates.Completed, commit), (reread.State, reread.CompletionClaim?.CommitSha));
    }

    private protected static void RecordSteeringStage(WebApplicationFactory<Program> factory, ProjectRecord project, string run,
        string revision, GateStageOutcome outcome, DateTimeOffset at, string? declaration = VerifyPlan.SourceProjectDefinition,
        string host = "gate-1")
    {
        var stage = new GateStageEvidence(project.Id, revision, "frontend-build", host, "project", declaration,
            16L << 30, 16L << 30, null, null, 50, 60_000, 4L << 30, 600_000, 1_500_000, outcome);
        factory.Services.GetRequiredService<GateRunLedger>().Append(new GateRunLedgerRow(
            run, "build", project.DisplayName, ["alpha-card"], revision, null, at, null, null, at, at,
            outcome == GateStageOutcome.Passed ? "Ok" : "Failed", 60_000, 0,
            [new GateRunSpan("frontend-build", "build", host, at, at, 60_000, outcome.ToString()) { Stage = stage }],
            null, 0, null, null, null));
    }
}
