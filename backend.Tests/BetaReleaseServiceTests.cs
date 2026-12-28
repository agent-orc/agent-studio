using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.Deploy;
using AgentStudio.Integration;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5572: the version that is live in the Beta goes to Master after the
/// answer of the release manager or the button of the Owner. The test is the
/// deploy host; the repository, the decision record and the deploy records are
/// real, only the model is a fake. Each test starts Git processes, hence MachineBound.
/// </summary>
[Trait("Category", "MachineBound")]
public sealed class BetaReleaseServiceTests : TeamMemberEndpointsTests
{
    private const string Project = "alpha";
    private static readonly DeployActor ClassOwner = new("owner", true, "Owner");
    private readonly ReleaseAnswer _model = new();
    private WebApplicationFactory<Program> _factory = null!;
    private ProjectRecord _project = null!;
    private TeamMemberActivationV1 _manager = null!;

    private string Repo => Path.Combine(_workspace, "projects", "alpha");
    private T Get<T>() where T : notnull => _factory.Services.GetRequiredService<T>();
    private DeployService Deploy => Get<DeployService>();
    private ProjectEnvironmentService Environments => Get<ProjectEnvironmentService>();
    private Task AdvanceAsync() => Get<BetaReleaseService>().AdvanceAsync(CancellationToken.None);
    private BetaReleaseView View => Get<BetaReleaseService>().View(_project, ClassOwner)!;
    private DeployJob[] MasterJobs => Environments.Read(Project)!.Jobs.Where(job => job.EnvironmentId == "production").ToArray();
    private DeployAuditEntry[] Decisions => Get<DeployStore>().ReadAudit(Project, 100)
        .Where(entry => entry.Action == BetaReleasePolicy.AuditAction).ToArray();

    [Fact]
    public async Task One_question_per_version_and_release_deploys_the_same_artifact_with_the_five_audit_values()
    {
        await StartAsync();
        var release = await LiveInBetaAsync("one");

        await AdvanceAsync();

        var job = Assert.Single(MasterJobs);
        var beta = Environments.Read(Project)!.Jobs.Last(item => item.EnvironmentId == "stage");
        Assert.Equal(beta.Artifact, job.Artifact);
        Assert.Equal(release.ArtifactDigests[0], job.Artifact);
        Assert.Equal(1, _model.Calls);
        Assert.StartsWith("You are the Release manager.", _model.Prompt);
        Assert.Contains(release.CommitSha, _model.Prompt);
        var entry = Assert.Single(Decisions);
        Assert.Equal(release.Id, entry.ReleaseId);
        Assert.Contains($"Version: {release.Version}.", entry.Detail);
        Assert.Contains("Decision: release.", entry.Detail);
        Assert.Contains("Reason: All checks are green.", entry.Detail);
        Assert.Contains($"Evidence: commit {release.CommitSha[..7]} on the integration branch, post-merge run green.", entry.Detail);
        Assert.Contains($"Decided by: Release manager {_manager.DisplayName}.", entry.Detail);
        Assert.Equal("releasing", View.State);

        // A restart between the answer and the host changes nothing.
        Restart();
        await AdvanceAsync();
        OnHost("production-host");
        await AdvanceAsync();
        Assert.Equal((1, "in-master"), (_model.Calls, View.State));
        Assert.Single(MasterJobs);
        Assert.Single(Decisions);

        // The next version is a new question.
        await LiveInBetaAsync("two");
        await AdvanceAsync();
        Assert.Equal((2, 2, 2), (_model.Calls, MasterJobs.Length, Decisions.Length));
    }

    [Fact]
    public async Task Wait_deploys_nothing_is_not_asked_again_and_the_Owner_can_still_release()
    {
        await StartAsync();
        var release = await LiveInBetaAsync("one");
        _model.Outcome = "wait";

        await AdvanceAsync();
        Restart();
        await AdvanceAsync();

        Assert.Equal(1, _model.Calls);
        Assert.Empty(MasterJobs);
        Assert.Contains("Decision: wait.", Assert.Single(Decisions).Detail);
        var decision = View.Decision!;
        Assert.Equal(("wait", "All checks are green."), (decision.Status, decision.Reason));

        using var owner = await OwnerClientAsync(_factory);
        var record = Get<StudioDecisionStore>().Read(decision.Id)!;
        using var answer = await owner.PostAsJsonAsync($"/api/decision-records/{record.Id}/override",
            new DecisionOverrideRequest(record.Timeline.Count, "release", "I checked the open point."));
        Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync());
        await AdvanceAsync();
        Assert.Equal(release.ArtifactDigests[0], Assert.Single(MasterJobs).Artifact);
        Assert.Contains(Decisions, entry => entry.Detail.Contains("Decision: release. Reason: I checked the open point.")
            && entry.Detail.Contains("Decided by: Owner "));
        Assert.Equal(1, _model.Calls);
    }

    [Fact]
    public async Task Without_an_answer_the_question_goes_to_the_Owner_who_decides_it_in_the_record()
    {
        await StartAsync();
        var release = await LiveInBetaAsync("one");
        _model.WhileAnswering = () => throw new InvalidOperationException("The model is away.");
        await AdvanceAsync();
        await AdvanceAsync();
        Assert.Equal((1, "owner"), (_model.Calls, View.Decision!.Status));
        Assert.Empty(MasterJobs);
        Assert.Empty(Decisions);

        using var owner = await OwnerClientAsync(_factory);
        var record = Get<StudioDecisionStore>().Read(View.Decision!.Id)!;
        using var answer = await owner.PostAsJsonAsync($"/api/decision-records/{record.Id}/override",
            new DecisionOverrideRequest(record.Timeline.Count, "release", "I checked the version."));
        Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync());
        await AdvanceAsync();
        Assert.Equal(release.ArtifactDigests[0], Assert.Single(MasterJobs).Artifact);
        Assert.Contains("Decided by: Owner ", Assert.Single(Decisions).Detail);
    }

    [Fact]
    public async Task Evidence_that_turns_red_between_the_answer_and_the_deploy_stops_the_release()
    {
        await StartAsync();
        var release = await LiveInBetaAsync("one");
        _model.WhileAnswering = () => TestRun(release.CommitSha, "red");

        await AdvanceAsync();
        await AdvanceAsync();

        Assert.Equal("release", View.Decision!.Status);
        Assert.Empty(MasterJobs);
        Assert.Contains(View.Missing, item => item.Code == "red-check");
        Assert.Equal(1, _model.Calls);
        // The button reads the same conditions.
        var refused = await Get<BetaReleaseService>().ReleaseAsync(_project, release.Id, ClassOwner, CancellationToken.None);
        Assert.Equal(DeployOutcomeKind.Conflict, refused.Kind);
        Assert.Contains("red", refused.Error);
        Assert.Empty(MasterJobs);
    }

    [Fact]
    public async Task A_hold_stops_the_question_and_an_answered_release_until_the_Owner_removes_it()
    {
        await StartAsync();
        await LiveInBetaAsync("one");
        Hold(true);
        await AdvanceAsync();
        Assert.Equal(0, _model.Calls);
        Assert.True(View.Held);
        Assert.False(View.CanRelease);

        // The hold comes while the release manager answers.
        Hold(false);
        _model.WhileAnswering = () => Hold(true);
        await AdvanceAsync();
        await AdvanceAsync();
        Assert.Equal((1, "release"), (_model.Calls, View.Decision!.Status));
        Assert.Empty(MasterJobs);

        // Without the hold the same answer starts the deploy; a hold takes it back before a host claims it.
        Hold(false);
        await AdvanceAsync();
        Assert.Equal("queued", Assert.Single(MasterJobs).Status);
        Hold(true);
        Assert.Null(Environments.Claim("production-host", requireVerifiedRelease: true));
        await AdvanceAsync();
        Assert.Null(Environments.Claim("production-host", requireVerifiedRelease: true));

        Hold(false);
        await AdvanceAsync();
        OnHost("production-host");
        Assert.Equal((1, "in-master"), (_model.Calls, View.State));
    }

    [Fact]
    public async Task Class_K3_the_Owner_setting_and_a_missing_grant_leave_the_release_with_the_Owner()
    {
        await StartAsync(grant: false);
        var release = await LiveInBetaAsync("one");
        await AdvanceAsync();
        Assert.Contains("no grant", View.Note);

        Publish(grant: true);
        Assert.Equal(DeployOutcomeKind.Ok, Deploy.SaveDeploySettings(Project, new(null, null, null, "owner"), ClassOwner).Kind);
        await AdvanceAsync();

        Assert.Equal(DeployOutcomeKind.Ok, Deploy.SaveDeploySettings(Project, new("K3", null), ClassOwner).Kind);
        Assert.Equal(DeployOutcomeKind.Invalid,
            Deploy.SaveDeploySettings(Project, new(null, null, null, "release-manager"), ClassOwner).Kind);
        await AdvanceAsync();
        Assert.Equal((0, "owner"), (_model.Calls, View.ReleaseBy));
        Assert.Empty(MasterJobs);
        var waiting = Get<DeployStore>().ReadDeployments(Project).Last(run => run.EnvironmentId == "production");
        Assert.Equal(DeployOutcomeKind.Forbidden, Deploy.Approve(Project, waiting.Id,
            new(BetaReleasePolicy.Actor, true, BetaReleasePolicy.ApprovalRole)).Kind);

        var released = await Get<BetaReleaseService>().ReleaseAsync(_project, release.Id, ClassOwner, CancellationToken.None);
        Assert.True(released.Kind == DeployOutcomeKind.Ok, released.Error);
        Assert.Equal(ClassOwner.Id, released.Value!.ApprovedBy);
        Assert.Equal(release.ArtifactDigests[0], Assert.Single(MasterJobs).Artifact);
    }

    [Fact]
    public async Task The_release_route_works_for_the_Owner_once_and_refuses_others_and_another_version()
    {
        await StartAsync(grant: false);
        var release = await LiveInBetaAsync("one");
        await AdvanceAsync();
        const string route = "/api/projects/alpha/deploy/beta-release";
        using var owner = await OwnerClientAsync(_factory);
        var view = await owner.GetFromJsonAsync<JsonElement>(route);
        Assert.Equal(("ready", true, true), (view.GetProperty("state").GetString(),
            view.GetProperty("canRelease").GetBoolean(), view.GetProperty("canHold").GetBoolean()));

        var maintainer = Get<BetaReleaseService>();
        DeployActor other = new("maintainer", true, "Maintainer");
        Assert.False(maintainer.View(_project, other)!.CanRelease);
        Assert.False(maintainer.View(_project, other)!.CanHold);
        Assert.Equal(DeployOutcomeKind.Forbidden, (await maintainer.ReleaseAsync(_project, release.Id, other, CancellationToken.None)).Kind);
        using var stale = await owner.PostAsJsonAsync(route, new { releaseId = "rel-other" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Empty(MasterJobs);

        using var released = await owner.PostAsJsonAsync(route, new { releaseId = release.Id });
        Assert.True(released.IsSuccessStatusCode, await released.Content.ReadAsStringAsync());
        using var repeated = await owner.PostAsJsonAsync(route, new { releaseId = release.Id });
        Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
        Assert.Equal(release.ArtifactDigests[0], Assert.Single(MasterJobs).Artifact);
        var entry = Assert.Single(Decisions);
        Assert.Contains($"Version: {release.Version}. Decision: release. Reason: Released in the deploy area. Evidence: commit "
            + $"{release.CommitSha[..7]} on the integration branch, post-merge run green. Decided by: Owner ", entry.Detail);
    }

    private async Task StartAsync(bool grant = true)
    {
        _factory = Factory(bootstrapOwner: true);
        foreach (var (id, kind) in new[] { ("stage", "stage"), ("production", "production") })
            Write($"docs/deployments/environments/{id}.json", JsonSerializer.Serialize(new
            {
                id, name = id, kind, targetHostId = id + "-host", address = $"https://{id}.example", template = "container",
                destination = kind == "stage" ? "8081" : "8082", healthUrl = $"https://{id}.example/health", approval = "person",
                secretRefs = Array.Empty<string>(),
                data = kind == "production" ? new { volumes = new[] { new { name = "uploads", mountPath = "/app/uploads" } } } : null,
            }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        Git("init", "-q", "-b", "develop");
        Git("config", "user.email", "test@example.invalid");
        Git("config", "user.name", "Test");
        Git("config", "commit.gpgsign", "false");
        Git("add", "docs");
        Git("commit", "-q", "-m", "environments");
        _project = RegisterAlpha(_factory);
        using (var setup = await OwnerClientAsync(_factory))
            _manager = await CreateNoteTeamMember(setup, $"/api/workspaces/{_project.WorkspaceId}/team-members/instances",
                new(ReleaseManagerRole.Id, new(TeamMemberPlaces.Project, _project.Id)));
        _clock.Advance(TimeSpan.FromDays(30));
        Publish(grant);
        Assert.Equal(DeployOutcomeKind.Ok, Deploy.SaveDeploySettings(Project, new("K2", null, null, "release-manager"), ClassOwner).Kind);
    }

    private void Publish(bool grant)
    {
        var scope = new TeamScope(_project.WorkspaceId, _project.Id);
        var team = new TeamDefinition(1, [_manager.InstanceId!], [],
            grant ? [new(BetaReleasePolicy.Kind, TeamDecisionRight.Alone, _manager.Handle!, scope)] : []);
        var data = Get<StudioDataRepository>();
        data.Write(data.Read(scope.Path).CommitSha,
            new Dictionary<string, string?> { [scope.Path] = JsonSerializer.Serialize(team, TeamDefinition.Json) },
            StudioDataAuthor.Studio, "Publish test release right");
    }

    private void Restart()
    {
        _factory.Dispose();
        _factory = Factory(bootstrapOwner: false);
    }

    private WebApplicationFactory<Program> Factory(bool bootstrapOwner) => BuildFactory(bootstrapOwner: bootstrapOwner,
        configureServices: services =>
        {
            TestHostFactory.RemoveBackgroundHostedServices(services);
            services.RemoveAll<CliOneShotRegistry>();
            services.AddSingleton(new CliOneShotRegistry([_model]));
            services.RemoveAll<IHostedVolumeBackupEngine>();
            services.AddSingleton<IHostedVolumeBackupEngine>(new LocalHostedVolumeBackupEngine(
                Path.Combine(_workspace + "-state", "volumes"), Path.Combine(_workspace + "-state", "backups")));
        });

    /// <summary>A normal version: integrated, all tests green, healthy in the Beta, and Master has its backup.</summary>
    private async Task<Release> LiveInBetaAsync(string content)
    {
        Write("src/release.ts", $"// {content}\n");
        Git("add", "src");
        Git("commit", "-q", "-m", content);
        var commit = Git("rev-parse", "HEAD").Trim();
        TestRun(commit, "green");
        var artifact = GateArtifact(commit);
        var release = Deploy.CreateRelease(Project, artifact, commit, "owner");
        Assert.True(release.Kind == DeployOutcomeKind.Ok, release.Error);
        OnHost("stage-host");
        var engine = (LocalHostedVolumeBackupEngine)Get<IHostedVolumeBackupEngine>();
        var volume = engine.VolumePath(new(Project, "production", "uploads"));
        Directory.CreateDirectory(volume);
        File.WriteAllText(Path.Combine(volume, "data.txt"), content);
        await Get<HostedVolumeBackupService>().BackupAsync(Project, "production", "uploads", ClassOwner.Id, CancellationToken.None);
        _clock.Advance(TimeSpan.FromSeconds(30));
        return release.Value!;
    }

    /// <summary>The container image with the evidence its full gate leaves for the release.</summary>
    private string GateArtifact(string commit)
    {
        var artifact = "registry.example/app@sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(commit)));
        var root = Path.Combine(_workspace + "-state", "release-evidence");
        Get<IConfiguration>()["Deploy:ReleaseEvidenceRoot"] = root;
        var directory = Directory.CreateDirectory(Path.Combine(root, commit)).FullName;
        var archive = Encoding.UTF8.GetBytes("release of " + commit);
        var digest = Convert.ToHexStringLower(SHA256.HashData(archive));
        File.WriteAllBytes(Path.Combine(directory, "release.tar.gz"), archive);
        File.WriteAllText(Path.Combine(directory, "release.sha256"), digest + "\n");
        File.WriteAllText(Path.Combine(directory, "full-gate.log"), "PROMOTION_FULL_GATE=passed\n");
        File.WriteAllText(Path.Combine(directory, "promotion-record.json"), JsonSerializer.Serialize(new
        {
            status = "promoted", gate = "passed", gateRunId = "release/test-gate", candidateSha = commit, atomicPush = true,
            releasePackage = new { status = "written", sha256 = digest },
        }));
        File.WriteAllText(Path.Combine(directory, "deploy-artifact.json"),
            JsonSerializer.Serialize(new { project = Project, commit, artifact, sourceSha256 = digest }));
        Assert.True(Environments.RegisterGateArtifact(Project, artifact, commit));
        return artifact;
    }

    private void OnHost(string host)
    {
        var job = Environments.Claim(host, requireVerifiedRelease: true)!;
        Deploy.SyncAfterHostCall(Project);
        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(Environments.Report(Project, job.Id, new(job.LeaseToken!, true, "health-ok"), requireVerifiedRelease: true));
        Deploy.SyncAfterHostCall(Project);
        _clock.Advance(TimeSpan.FromSeconds(30));
    }

    private void TestRun(string tip, string status)
    {
        var started = _clock.GetUtcNow();
        PostMergeRunRecord Run(string state) => new($"{status}-{tip[..7]}", Project, "window", tip, null, null, null, 1, ["true"],
            state == "running" ? [] : [new PostMergeCommandVerdict("true", 0, false)], state, started,
            state == "running" ? null : started.AddMinutes(1)) { SuiteSelection = new(["unit"], [], []) };
        Assert.NotNull(Get<PostMergeRunStore>().Record(_project.Id, Run("running")));
        Assert.NotNull(Get<PostMergeRunStore>().Record(_project.Id, Run(status)));
        _clock.Advance(TimeSpan.FromMinutes(2));
    }

    private void Hold(bool held)
        => Assert.Equal(DeployOutcomeKind.Ok, Deploy.SaveDeploySettings(Project, new(null, held), ClassOwner).Kind);

    private void Write(string path, string content)
    {
        var file = Path.Combine(Repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
    }

    private string Git(params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = Repo,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output
            : throw new InvalidOperationException($"git {string.Join(' ', arguments)}: {error.Result}");
    }

    private sealed class ReleaseAnswer : ICliOneShot
    {
        public string CliType => "claude";
        public string Outcome { get; set; } = "release";
        public Action? WhileAnswering { get; set; }
        public int Calls { get; private set; }
        public string Prompt { get; private set; } = "";

        public Task<CliOneShotResult> RunAsync(CliOneShotRequest request, CancellationToken ct = default)
        {
            Calls++;
            Prompt = request.Prompt;
            var during = WhileAnswering;
            WhileAnswering = null;
            during?.Invoke();
            var answer = JsonSerializer.Serialize(new { outcome = Outcome, reason = "All checks are green.", sensitivity = "not-sensitive" });
            return Task.FromResult(new CliOneShotResult(true, 0, answer, "", TimeSpan.Zero, answer, null, null, new(null, null), null));
        }
    }
}
