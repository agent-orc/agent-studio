using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Gates;
using AgentStudio.Integration;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5567: a checked quick change goes live in Beta and back. The test is the
/// gate host and the deploy host; Beta serves static files.
/// </summary>
public sealed partial class QuickChangeServiceTests
{
    private ProjectEnvironmentService Environments => _factory!.Services.GetRequiredService<ProjectEnvironmentService>();
    private DeployService Deploy => _factory!.Services.GetRequiredService<DeployService>();
    private DeployStore Store => _factory!.Services.GetRequiredService<DeployStore>();
    private QuickChangeLiveService Live => _factory!.Services.GetRequiredService<QuickChangeLiveService>();
    private PostMergeRunStore Tests => _factory!.Services.GetRequiredService<PostMergeRunStore>();
    private string ProjectId => _factory!.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName(Project)!.Id;
    private IReadOnlyList<DeployJob> QuickJobs => Environments.Read(Project)!.Jobs.Where(job => job.RequestedBy == DeployService.QuickActor).ToArray();
    private Release InBeta => Deploy.Status(Project)!.Single(item => item.Environment.Kind == EnvironmentKinds.Staging).CurrentRelease!;

    [Fact]
    public async Task A_green_quick_change_goes_live_with_the_same_files_and_keeps_the_release_before()
    {
        var before = StaticBeta();
        var checkedChange = await GreenAsync("QC-1");
        Assert.Equal(before.CommitSha, checkedChange.BaseCommit);

        Live.Advance();
        // A second round, as after a restart before the host answered, queues nothing twice.
        _factory!.Dispose();
        _factory = null;
        Start();
        Live.Advance();

        var release = Assert.Single(Store.ReadReleases(Project), item => item.Kind == "quick");
        var job = Assert.Single(QuickJobs);
        var digest = checkedChange.Check!.SiteSha256!;
        Assert.Equal(["release-package@sha256:" + digest], release.ArtifactDigests);
        Assert.Equal(release.ArtifactDigests[0], job.Artifact);
        Assert.Equal(checkedChange.QuickCommit, release.CommitSha);
        Assert.Equal((before.CommitSha, "QC-1"), (release.Quick!.BaseCommit, release.Quick.CardKey));
        var artifact = _factory!.Services.GetRequiredService<ReleaseArtifactRegistry>()
            .VerifiedForArtifact(Project, release.CommitSha, release.ArtifactDigests[0])!;
        Assert.Equal((ProjectEnvironmentService.QuickReleaseBuilder, checkedChange.Check.RunId), (artifact.BuilderIdentity, artifact.GateRunId));
        Assert.Equal(QuickChangeStates.CheckGreen, Quick("QC-1").State);

        OnHost();
        var finished = Assert.Single(Store.ReadDeployments(Project), run => run.ReleaseId == release.Id).FinishedAtUtc;
        Live.Advance();

        var live = Quick("QC-1");
        Assert.Equal((QuickChangeStates.Live, null), (live.State, live.Reason));
        Assert.Equal(new QuickChangeLive(release.Id, finished!.Value, before.Id, "https://stage.example"), live.Live);
        Assert.Equal(release.Id, InBeta.Id);
        Assert.Empty(Environments.Read(Project)!.Promotions.Where(item => item.ReleaseId == release.Id));
        // Records from before this change load, and the next round changes nothing.
        Live.Advance();
        Assert.Equal(JsonSerializer.Serialize(live), JsonSerializer.Serialize(Quick("QC-1")));
    }

    [Fact]
    public async Task Only_the_checked_commit_with_its_files_becomes_a_quick_release_and_never_for_Production()
    {
        StaticBeta();
        var green = await GreenAsync("QC-1");
        var site = _factory!.Services.GetRequiredService<QuickCheckOutputStore>().Open(green.Check!.RunId!, QuickCheckRuns.SiteFile)!;
        var other = Path.Combine(_root, "other.tar.gz");
        File.WriteAllText(other, "other files");
        DeployOutcome<Release> Create(string commit, string files) => Deploy.CreateQuickRelease(Project, "QC-1", commit, files, () => green.BaseCommit);

        Assert.Equal(QuickReleasePolicy.NotChecked, Create(green.QuickCommit!, other).Error);
        Assert.Equal(QuickReleasePolicy.NotChecked, Create(green.DeliveryCommit!, site).Error);
        foreach (var state in new[] { QuickChangeStates.Prepared, QuickChangeStates.Checking, QuickChangeStates.CheckRed, QuickChangeStates.Refused })
        {
            Store.SaveQuickChange(green with { State = state });
            Assert.Equal(QuickReleasePolicy.NotChecked, Create(green.QuickCommit!, site).Error);
        }
        Store.SaveQuickChange(green with { Target = QuickMarkTargets.Master });
        Assert.Equal(QuickReleasePolicy.NotChecked, Create(green.QuickCommit!, site).Error);
        Store.SaveQuickChange(green);
        // The normal way does not know the commit, also not with the built files.
        Assert.Null(Environments.RegisterIntegrationArtifact(Project, green.QuickCommit!, site, "gate"));
        Assert.Empty(QuickJobs);

        Live.Advance();
        OnHost();
        Live.Advance();
        var release = InBeta;
        Assert.Equal("quick", release.Kind);
        var owner = new DeployActor("owner", true, "Owner");
        Assert.NotEqual(DeployOutcomeKind.Ok, Deploy.CreateRelease(Project, release.ArtifactDigests[0], release.CommitSha, "owner").Kind);
        var production = Deploy.RequestDeployment(Project, release.Id, new("production", true), owner);
        Assert.Equal((DeployOutcomeKind.Conflict, QuickReleasePolicy.OnlyBeta), (production.Kind, production.Error));
        Assert.Equal(QuickReleasePolicy.OnlyThroughCard, Deploy.RequestDeployment(Project, release.Id, new("stage", true), owner).Error);
        Assert.All(Deploy.Actions(Project, release.Id, owner)!.Where(action => action.EnvironmentId == "production"),
            action => Assert.Equal((false, QuickReleasePolicy.OnlyBeta), (action.Allowed, action.Reason)));
        // The class that sends every new release straight to Production skips it as well.
        Assert.Equal(DeployOutcomeKind.Ok, Deploy.SaveDeploySettings(Project, new("K1", false), owner).Kind);
        Deploy.SyncAfterHostCall(Project);
        Assert.DoesNotContain(Store.ReadDeployments(Project), run => run.ReleaseId == release.Id && run.EnvironmentId == "production");
        Assert.DoesNotContain(Environments.Read(Project)!.Jobs, job => job.ReleaseId == release.Id && job.EnvironmentId == "production");
    }

    [Fact]
    public async Task A_Beta_that_changed_during_the_check_ends_the_quick_change()
    {
        StaticBeta();
        await GreenAsync("QC-1");
        Normal("another version");

        Live.Advance();

        AssertNotSwitched("The Beta changed during the check. Start the quick change again.");
    }

    [Theory]
    [InlineData("hold", "The Owner placed automatic deployment on hold.")]
    [InlineData("off", "Quick changes are off for this application.")]
    [InlineData("none", "This application has no Beta. Declare one in the deploy settings.")]
    [InlineData("container", "Quick changes work only for applications with static files.")]
    public async Task A_project_that_takes_no_quick_change_is_not_switched_and_says_why(string obstacle, string reason)
    {
        StaticBeta();
        await GreenAsync("QC-1");
        var owner = new DeployActor("owner", true, "Owner");
        switch (obstacle)
        {
            case "hold": Deploy.SaveDeploySettings(Project, new("K2", true), owner); break;
            case "off": Deploy.SaveDeploySettings(Project, new("K2", null, "off"), owner); break;
            case "none": File.Delete(Path.Combine(_repo, "docs/deployments/environments/stage.json")); break;
            case "container": Declare("stage", "stage", "container", "8081"); break;
        }

        Live.Advance();

        AssertNotSwitched(reason);
    }

    [Fact]
    public async Task The_next_normal_release_follows_a_quick_release()
    {
        var before = StaticBeta();
        await LiveAsync("QC-1");
        Integrate("QC-1");

        var next = Normal("the next version");

        Assert.Equal(next.Id, InBeta.Id);
        Assert.True(EnvironmentStatusProjection.IsNewer(next, Store.ReadReleases(Project).Single(item => item.Kind == "quick")));
        // An older commit stays refused, as without the quick release.
        var package = Path.Combine(_root, "old.tar.gz");
        File.WriteAllText(package, "rebuilt");
        var parent = Git("rev-parse", before.CommitSha + "^").Trim();
        var artifact = Environments.RegisterIntegrationArtifact(Project, parent, package, "gate")!;
        Assert.NotEqual(DeployOutcomeKind.Ok, Deploy.CreateRelease(Project, artifact, parent, "owner").Kind);
    }

    [Fact]
    public void A_quick_release_stands_between_its_base_and_every_later_normal_release()
    {
        Release At(string id, int minute, QuickReleaseDetails? quick = null)
            => new(id, Project, id, id, [], "p", "v", [], Now.AddMinutes(minute), "stable") { Quick = quick };
        var normal = At("a", 0);
        var failedLater = At("b", 1);
        var quick = At("c", 2, new("QC-1", "a", "a", Now));
        var stacked = At("d", 3, new("QC-2", "c", "c", Now));

        Assert.True(EnvironmentStatusProjection.IsNewer(quick, normal));
        Assert.True(EnvironmentStatusProjection.IsNewer(stacked, quick));
        Assert.True(EnvironmentStatusProjection.IsNewer(failedLater, quick));
        Assert.False(EnvironmentStatusProjection.IsNewer(quick, failedLater));
        Assert.False(EnvironmentStatusProjection.IsNewer(normal, stacked));
    }

    [Fact]
    public async Task A_failed_health_check_brings_the_release_before_back()
    {
        var before = StaticBeta();
        await GreenAsync("QC-1");
        Live.Advance();

        OnHost(healthy: false);
        OnHost();
        Live.Advance();

        Assert.Equal(before.Id, InBeta.Id);
        Assert.Equal((QuickChangeStates.Refused, QuickChangeLiveService.DidNotStart), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Null(Quick("QC-1").Live);
    }

    [Theory]
    [InlineData("local gate", QuickChangeWatchPolicy.GateRed)]
    [InlineData("remote gate", QuickChangeWatchPolicy.GateRed)]
    [InlineData("refused", "The integration was refused: Build gate failed.")]
    [InlineData("cause", QuickChangeWatchPolicy.NamedAsCause)]
    public async Task Each_red_result_of_the_normal_way_takes_the_change_back(string cause, string reason)
    {
        var before = StaticBeta();
        await LiveAsync("QC-1");
        Live.Advance();
        Assert.Equal((QuickChangeStates.Live, null), (Quick("QC-1").State, Quick("QC-1").Reason));

        switch (cause)
        {
            case "local gate": Gate("QC-1", BuildTestGateFailureKind.Code); break;
            case "remote gate": Review("QC-1", "block", "ProductFailure"); break;
            case "refused": Refuse("QC-1", "gate-failed", TaskStates.HumanReview); break;
            case "cause": Blame("QC-1"); break;
        }
        Live.Advance();

        var rollback = Assert.Single(QuickJobs, job => job.IsRollback);
        Assert.Equal((before.Id, before.ArtifactDigests[0]), (rollback.ReleaseId, rollback.Artifact));
        // The Beta still runs the change, so the record does not say otherwise yet.
        Assert.Equal((QuickChangeStates.Live, reason), (Quick("QC-1").State, Quick("QC-1").Reason));
        OnHost();
        Live.Advance();

        Assert.Equal((QuickChangeStates.TakenBack, reason), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Equal(before.Id, InBeta.Id);
        Live.Advance();
        Assert.Single(QuickJobs, job => job.IsRollback);
    }

    [Fact]
    public async Task A_result_that_says_nothing_about_the_change_leaves_it_live()
    {
        StaticBeta();
        await LiveAsync("QC-1");

        Gate("QC-1", BuildTestGateFailureKind.Environment);
        Review("QC-1", "concerns", "ReviewInfra");
        Refuse("QC-1", "conflict", TaskStates.HumanReview);
        Blame("QC-9");
        Live.Advance();

        Assert.Equal((QuickChangeStates.Live, null), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.DoesNotContain(QuickJobs, job => job.IsRollback);
    }

    [Fact]
    public async Task Changes_built_on_each_other_are_taken_back_to_the_release_before_the_first()
    {
        var before = StaticBeta();
        await LiveAsync("QC-1");
        await LiveAsync("QC-2", "one\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n");
        Assert.Equal(Quick("QC-1").QuickCommit, Quick("QC-2").BaseCommit);

        Gate("QC-1", BuildTestGateFailureKind.Code);
        Live.Advance();
        // The host fails once. Nothing is reported as taken back, and Studio tries again later.
        OnHost(healthy: false);
        Live.Advance();
        Assert.Equal([QuickChangeStates.Live, QuickChangeStates.Live], [Quick("QC-1").State, Quick("QC-2").State]);
        Assert.Single(QuickJobs, job => job.IsRollback);
        _clock.Advance(DeployService.RetryTakeBackAfter);
        Live.Advance();
        OnHost();
        Live.Advance();

        Assert.Equal(before.Id, InBeta.Id);
        Assert.Equal((QuickChangeStates.TakenBack, QuickChangeWatchPolicy.GateRed), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Equal((QuickChangeStates.TakenBack, "It was built on QC-1, which was taken back."), (Quick("QC-2").State, Quick("QC-2").Reason));
    }

    [Fact]
    public async Task Tested_needs_a_green_run_of_all_tests_that_contains_the_integrated_change()
    {
        StaticBeta();
        await LiveAsync("QC-1");
        var unrelated = Git("rev-parse", "develop").Trim();

        TestRun("before", unrelated, "green");
        Live.Advance();
        Assert.Equal(QuickChangeStates.Live, Quick("QC-1").State);

        var integrated = Integrate("QC-1");
        Live.Advance();
        Assert.Equal(QuickChangeStates.Live, Quick("QC-1").State);

        TestRun("selected", integrated, "green", omitted: "e2e");
        Live.Advance();
        Assert.Equal(QuickChangeStates.Live, Quick("QC-1").State);

        TestRun("after", integrated, "green");
        Live.Advance();
        Assert.Equal((QuickChangeStates.Tested, null), (Quick("QC-1").State, Quick("QC-1").Reason));
    }

    [Theory]
    [InlineData("merge-conflict", TaskStates.HumanReview, 1, null)]
    [InlineData("merge-conflict", TaskStates.HumanReview, 2, "Failed")]
    [InlineData("build-gate-failed", TaskStates.AutoReview, 0, null)]
    [InlineData("build-gate-failed", TaskStates.Escalated, 0, "Failed")]
    [InlineData("branch-sync-failed", TaskStates.Escalated, 0, null)]
    public void An_integration_is_refused_finally_only_when_nothing_tries_again(string code, string lane, int rounds, string? refusal)
        => Assert.Equal(refusal, QuickChangeWatchPolicy.FinalRefusal(new()
        {
            Status = IntegrationStatuses.ConflictSkipped,
            Failure = new() { Code = code, Label = "Failed", RebaseRecoveryAvailable = code == "merge-conflict" },
        }, lane, rounds, 2));

    /// <summary>Declares static environments, adds the short check and puts the first normal release live.</summary>
    private Release StaticBeta()
    {
        Declare("stage", "stage", "static", "/srv/www/stage");
        Declare("production", "production", "static", "/srv/www/production");
        Write(QuickCheckRuns.Script, "exit 0\n");
        Commit("static environments");
        Start();
        return Normal("the version before");
    }

    private void Declare(string id, string kind, string template, string destination)
        => Write($"docs/deployments/environments/{id}.json", JsonSerializer.Serialize(new
        {
            id, name = id, kind, targetHostId = id + "-host", address = $"https://{id}.example", template, destination,
            healthUrl = $"https://{id}.example/health", approval = "person", secretRefs = Array.Empty<string>(),
        }));

    /// <summary>The normal way to Beta: a release of the integration branch that the host deploys.</summary>
    private Release Normal(string content)
    {
        Write("src/app/release.ts", $"// {content}\n");
        var commit = Commit(content);
        Git("push", "-q", "origin", "develop");
        var package = Path.Combine(_root, "package.tar.gz");
        File.WriteAllText(package, content);
        var artifact = Environments.RegisterIntegrationArtifact(Project, commit, package, "gate")!;
        var release = Deploy.CreateRelease(Project, artifact, commit, "owner");
        Assert.True(release.Kind == DeployOutcomeKind.Ok, release.Error);
        OnHost();
        return release.Value!;
    }

    private void OnHost(bool healthy = true)
    {
        var job = Environments.Claim("stage-host", requireVerifiedRelease: true)!;
        Deploy.SyncAfterHostCall(Project);
        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(Environments.Report(Project, job.Id, new(job.LeaseToken!, healthy, healthy ? "health-ok" : "health-http-failed"),
            requireVerifiedRelease: true));
        Deploy.SyncAfterHostCall(Project);
        _clock.Advance(TimeSpan.FromSeconds(30));
    }

    private async Task<QuickChangeRecord> GreenAsync(string key, string page = "ONE\ntwo\nthree\nfour\nfive\nsix\nseven\n")
    {
        Deliver(key, () => Write(Page, page));
        Assert.Equal((QuickChangeStates.Prepared, null), (Prepare(key).State, Quick(key).Reason));
        Gates.Register(Host, Host, runKinds: Kinds);
        Checks.StartOpen();
        await UntilAsync(() => Quick(key).Check?.RunId is { } offered && Gates.RunState(offered) == PullGateRunState.Queued);
        Answer(Gates.Claim(Host, runKinds: Kinds)!, new() { ExitCode = 0 }, Encoding.UTF8.GetBytes("site of " + key),
            PassedReport, picture: true, key: key);
        await SettleAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(QuickChangeStates.CheckGreen, Quick(key).State);
        return Quick(key);
    }

    private async Task LiveAsync(string key, string page = "ONE\ntwo\nthree\nfour\nfive\nsix\nseven\n")
    {
        await GreenAsync(key, page);
        Live.Advance();
        OnHost();
        Live.Advance();
        Assert.Equal((QuickChangeStates.Live, null), (Quick(key).State, Quick(key).Reason));
    }

    private QuickChangeRecord Quick(string key) => _factory!.Services.GetRequiredService<QuickChangeService>().Record(Project, key)!;

    private void AssertNotSwitched(string reason)
    {
        Assert.Equal((QuickChangeStates.Refused, reason), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Empty(QuickJobs);
        Assert.DoesNotContain(Store.ReadReleases(Project), item => item.Kind == "quick");
        Live.Advance();
        Assert.Empty(QuickJobs);
    }

    /// <summary>The normal way merges the delivery of the card into the integration branch.</summary>
    private string Integrate(string key)
    {
        Git("merge", "-q", "--no-ff", "-m", "Integrate " + key, Quick(key).DeliveryCommit!);
        Git("push", "-q", "origin", "develop");
        return Git("rev-parse", "HEAD").Trim();
    }

    private void Gate(string key, BuildTestGateFailureKind kind)
    {
        var commit = Quick(key).DeliveryCommit!;
        IntegrationGateReceipts.Record(Folder(key), "build-test-gate", new BuildTestGateResult(BuildTestGateVerdict.Fail, 1, 1, "",
            "tests failed", false, false) { ExpectedSha = commit, TestedSha = commit, FailureKind = kind });
    }

    private void Review(string key, string status, string outcome)
    {
        var commit = Quick(key).DeliveryCommit!;
        File.WriteAllText(Path.Combine(Folder(key), $"remote-review-grade-{outcome}.md"), $"""
            ---
            type: remote-review-grade
            attemptId: "{outcome}"
            receivedAt: {Now:yyyy-MM-ddTHH:mm:ssZ}
            outcome: "{outcome}"
            expectedResultSha: "{commit}"
            actualHead: "{commit}"
            ---

            ## Aspect verdicts

            | Aspect | Status | Classification | Summary |
            | --- | --- | --- | --- |
            | build-tests | {status} | CommandFailed | Review command 'verify-1' failed. |
            """);
    }

    private void Refuse(string key, string verdict, string lane)
    {
        var log = _factory!.Services.GetRequiredService<PipelineExecutionLog>();
        log.EnsureRun(Folder(key), PipelineCatalogue.Standard, Project, key);
        log.RecordStep(Folder(key), new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId, Kind = StepKind.Tool, Status = PipelineStepStatus.Failed,
            Verdict = verdict, Reason = "The merged result was rejected.",
        });
        var target = Path.Combine(_root, "demo-tasks", lane, key);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(Folder(key), target);
        var card = Path.Combine(target, "task.json");
        File.WriteAllText(card, File.ReadAllText(card).Replace(TaskStates.AutoReview, lane, StringComparison.Ordinal));
        _factory.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
    }

    private void Blame(string key)
        => Tests.UpdateIncidents(ProjectId, incidents => [.. incidents, new PostMergeIncident("red-" + key, "repair", "FixForward",
            _clock.GetUtcNow(), null, new string('b', 40), ["a test"], [], OriginalTaskId: key)]);

    private void TestRun(string id, string tip, string status, string? omitted = null)
    {
        var started = _clock.GetUtcNow();
        PostMergeRunRecord Run(string state) => new(id, Project, "window", tip, null, null, null, 1, ["true"],
            state == "running" ? [] : [new PostMergeCommandVerdict("true", 0, false)], state, started,
            state == "running" ? null : started.AddMinutes(1))
        {
            SuiteSelection = omitted is null ? null : new(["unit"], [omitted], []),
        };
        Assert.NotNull(Tests.Record(ProjectId, Run("running")));
        Assert.NotNull(Tests.Record(ProjectId, Run(status)));
        _clock.Advance(TimeSpan.FromMinutes(2));
    }
}
