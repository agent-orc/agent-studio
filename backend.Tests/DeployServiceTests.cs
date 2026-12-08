using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Deploy;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Secrets;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using CreateTaskRequest = AgentStudio.Shared.CreateTaskRequest;
using AgentStudio.TestSupport;
using AgentStudio.Tasks;
using AgentStudio.Registry;
using AgentStudio.Runner;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class DeployServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "deploy-bd1-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
    private static readonly DeployActor Owner = new("owner", true);
    private static readonly DeployActor Operator = new("operator", false);
    private string _repo = "";
    private string _watch = "";
    private ProjectEnvironmentService? _environments;
    private IConfiguration? _configuration;
    private TaskScannerService? _scanner;
    private GitService? _git;
    private ProjectSettingsService? _settings;

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Warm_release_page_uses_cached_quality_without_git_or_archive_scan()
    {
        var (deploy, environments, store) = Build();
        _settings!.SetQualityStudioRepositoryId("demo", "repo");
        var first = CreateRelease(deploy, Artifact('a'), Head());
        var secondSha = Commit("second release");
        Card("DEMO-10", secondSha);
        var second = CreateRelease(deploy, Artifact('b'), secondSha);
        Assert.Contains("DEMO-10", second.CardKeys);
        var indexedCard = _scanner!.ScanAllJobsWithArchive().Single(task => task.Key == "DEMO-10");
        Assert.Equal("demo", indexedCard.ProjectName);
        var scans = 0;
        var qualityDeploy = new DeployService(environments, store, _git!, _scanner!, _clock,
            NullLogger<DeployService>.Instance, null, projectSettings: _settings,
            qualityTaskScan: () => { scans++; return _scanner!.ScanAllJobsWithArchive(); });
        var cold = qualityDeploy.ReleasePage("demo", 0, 25)!;
        Assert.Equal(1, scans);
        Assert.Equal(second.Id, cold.Items[0].Id);
        Assert.Equal(first.Id, cold.Items[1].Id);
        Assert.NotNull(cold.Items[0].Quality!.Range);

        using (var scope = GitReadRequestGuard.BeginRead("GET", "/api/projects/{projectName}/deploy/releases/page"))
        {
            var warm = qualityDeploy.ReleasePage("demo", 0, 25)!;
            Assert.Equal(0, scope.Spawns);
            Assert.Equal(cold.Items[0].Quality, warm.Items[0].Quality);
        }
        Assert.Equal(1, scans);

        var qualityFolder = Path.Combine(indexedCard.FolderPath, "results", "quality-studio");
        Directory.CreateDirectory(qualityFolder);
        File.WriteAllText(Path.Combine(qualityFolder, "latest-review-index.json"), "{}");
        qualityDeploy.ReleasePage("demo", 0, 25);
        Assert.Equal(2, scans);

        var thirdSha = Commit("third release");
        CreateRelease(deploy, Artifact('c'), thirdSha);
        qualityDeploy.ReleasePage("demo", 0, 25);
        Assert.Equal(3, scans);
    }

    [Fact]
    public void Delivery_columns_read_does_not_write_environment_state()
    {
        var (deploy, _, _) = Build();
        var path = Path.Combine(_root, "workspace", "deployments", "demo.json");
        Assert.False(File.Exists(path));
        Assert.NotNull(deploy.DeliveryColumns("demo"));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Delivery_columns_reuse_verification_map_and_reconcile_external_changes()
    {
        var (_, environments, store) = Build();
        var sha = Head();
        Card("DEMO-1", sha);
        Card("DEMO-2", sha);
        var reads = 0;
        var deploy = new DeployService(environments, store, _git!, _scanner!, _clock,
            NullLogger<DeployService>.Instance, null,
            deliveryVerificationRead: folder =>
            {
                reads++;
                return IntegrationVerificationStore.Read(folder);
            });
        Assert.Equal(2, deploy.DeliveryColumns("demo")!.Columns[0].Landed.Count);
        reads = 0;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(deploy);
        await using var app = builder.Build();
        app.MapDeployEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        for (var index = 0; index < 120; index++)
        {
            using var response = await client.GetAsync("/api/projects/demo/deploy/lanes");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        Assert.Equal(0, reads);

        var folder = Path.Combine(_watch, "6-completed", "demo-1");
        var verified = IntegrationVerificationStore.Read(folder)!;
        IntegrationVerificationStore.Write(folder, verified with { State = IntegrationVerificationStates.Unverified });
        Assert.Equal(["DEMO-2"], deploy.DeliveryColumns("demo")!.Columns[0].Landed.Select(card => card.Key));
        IntegrationVerificationStore.Write(folder, verified);
        Assert.Equal(2, deploy.DeliveryColumns("demo")!.Columns[0].Landed.Count);
        IntegrationVerificationStore.Delete(folder);
        Assert.Equal(["DEMO-2"], deploy.DeliveryColumns("demo")!.Columns[0].Landed.Select(card => card.Key));

        File.WriteAllText(IntegrationVerificationStore.PathFor(folder), JsonSerializer.Serialize(verified));
        Assert.Single(deploy.DeliveryColumns("demo")!.Columns[0].Landed);
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(2, deploy.DeliveryColumns("demo")!.Columns[0].Landed.Count);
        File.Delete(IntegrationVerificationStore.PathFor(folder));
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(["DEMO-2"], deploy.DeliveryColumns("demo")!.Columns[0].Landed.Select(card => card.Key));
    }

    [Fact]
    public void Verification_publications_remain_bounded_and_a_lagging_project_reconciles()
    {
        var (_, environments, store) = Build();
        Card("DEMO-1", Head());
        var deploy = new DeployService(environments, store, _git!, _scanner!, _clock,
            NullLogger<DeployService>.Instance, null);
        Assert.Single(deploy.DeliveryColumns("demo")!.Columns[0].Landed);

        var cardFolder = Path.Combine(_watch, "6-completed", "demo-1");
        File.Delete(IntegrationVerificationStore.PathFor(cardFolder));
        var record = new IntegrationVerificationRecord { State = IntegrationVerificationStates.Unverified };
        for (var index = 0; index < 5000; index++)
            IntegrationVerificationStore.Write(Path.Combine(_root, "unrelated-verifications", $"card-{index:0000}"), record);

        Assert.Equal(4096, IntegrationVerificationStore.PublicationCount);
        Assert.Empty(deploy.DeliveryColumns("demo")!.Columns[0].Landed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Older_verification_snapshot_cannot_replace_newer_delivery_response(bool columns)
    {
        var (_, environments, store) = Build();
        Card("DEMO-1", Head());
        using var captured = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var pauseNext = 0;
        var deploy = new DeployService(environments, store, _git!, _scanner!, _clock,
            NullLogger<DeployService>.Instance, null,
            deliveryVerificationCaptured: () =>
            {
                if (Interlocked.Exchange(ref pauseNext, 0) != 1) return;
                captured.Set();
                Assert.True(resume.Wait(TimeSpan.FromSeconds(10)));
            });

        string[] Keys() => columns
            ? deploy.DeliveryColumns("demo")!.Columns[0].Landed.Select(card => card.Key).ToArray()
            : deploy.DeliveryLanes("demo")!.Lanes.Single(lane => lane.EnvironmentId is null)
                .Cards.Select(card => card.Key).ToArray();

        Assert.Equal(["DEMO-1"], Keys());
        Interlocked.Exchange(ref pauseNext, 1);
        var older = Task.Run(Keys);
        try
        {
            Assert.True(captured.Wait(TimeSpan.FromSeconds(10)));
            var folder = Path.Combine(_watch, "6-completed", "demo-1");
            IntegrationVerificationStore.Delete(folder);
            Assert.Empty(Keys());
        }
        finally
        {
            resume.Set();
        }
        Assert.Empty(await older);
        Assert.Empty(Keys());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Delivery_columns_three_thousand_card_fixture_measurement()
    {
        var (_, environments, store) = Build();
        var sha = Head();
        for (var index = 0; index < 3000; index++) Card($"DEMO-{index:0000}", sha);
        var lockHolds = new List<double>();
        var deploy = new DeployService(environments, store, _git!, _scanner!, _clock,
            NullLogger<DeployService>.Instance, null,
            deliveryLockHoldObserved: elapsed => lockHolds.Add(elapsed.TotalMilliseconds));
        Assert.NotNull(deploy.DeliveryColumns("demo"));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(deploy);
        await using var app = builder.Build();
        app.MapDeployEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        lockHolds.Clear();

        var newRequests = new List<double>();
        var newLockHolds = new List<double>();
        for (var iteration = 0; iteration < 20; iteration++)
        {
            var watch = Stopwatch.StartNew();
            using var response = await client.GetAsync("/api/projects/demo/deploy/lanes");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            watch.Stop();
            newRequests.Add(watch.Elapsed.TotalMilliseconds);
            newLockHolds.Add(lockHolds[^1]);
        }

        static double Median(IEnumerable<double> values)
        {
            var ordered = values.Order().ToArray();
            return (ordered[ordered.Length / 2 - 1] + ordered[ordered.Length / 2]) / 2;
        }
        var newRequest = Median(newRequests);
        var newHold = Median(newLockHolds);
        var report = $"""
            # Delivery columns, 3,000-card generated fixture

            20 warm reads in one test process. Milliseconds, median.

            | Path | Request | Deploy lock hold |
            | --- | ---: | ---: |
            | After, measured | {newRequest:F2} | {newHold:F2} |

            The row measures the current service. The repository documentation records
            a separate measured baseline on the same generated fixture and host.
            """;
        var results = Environment.GetEnvironmentVariable("JOB_RESULTS_DIR");
        if (!string.IsNullOrWhiteSpace(results))
        {
            Directory.CreateDirectory(results);
            File.WriteAllText(Path.Combine(results, "delivery-columns-benchmark.md"), report);
        }
    }

    [Fact]
    public void QueuedJobAfterRestart_BindsItsRunAndRefusesAnUnlinkedDigest()
    {
        var (deploy, environments, store) = Build();
        var commit = Head();
        var release = CreateRelease(deploy, Artifact('a'), commit);
        StripPersistedReleaseIds();
        var restarted = RestartEnvironments();

        var claimed = restarted.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.Equal(release.Id, claimed.ReleaseId);
        Assert.Equal(release.Id, restarted.FindClaimedJob("demo", claimed.Id, claimed.LeaseToken!)!.ReleaseId);
        Assert.Equal(release.Id, restarted.Read("demo")!.Jobs.Single().ReleaseId);

        Assert.True(restarted.Report("demo", claimed.Id, new(claimed.LeaseToken!, false, "deploy-step-failed"),
            requireVerifiedRelease: true));
        deploy.SyncAfterHostCall("demo");
        var retry = CreateRelease(deploy, Artifact('a'), commit);
        Assert.Equal(release.Id, retry.Id);
        StripPersistedReleaseIds();
        var queued = environments.Read("demo")!.Jobs.Last(item => item.Status == "queued");
        store.SaveDeployments("demo", store.ReadDeployments("demo").Where(item => item.JobId != queued.Id).ToArray());

        restarted = RestartEnvironments();
        Assert.Null(restarted.Claim("stage-host", requireVerifiedRelease: true));
        var refused = restarted.Read("demo")!.Jobs.Single(item => item.Id == queued.Id);
        Assert.Equal(("failed", "artifact-unverified"), (refused.Status, refused.Evidence));
        Assert.Null(refused.LeaseToken);
    }

    [Fact]
    public void RunHostClaim_SkipsJobsOfProjectsTheHostIsNotBoundTo()
    {
        var (deploy, environments, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());

        Assert.Null(environments.Claim("stage-host", requireVerifiedRelease: true, project => project == "other"));
        Assert.Equal("queued", environments.Read("demo")!.Jobs.Single().Status);
        var claimed = environments.Claim("stage-host", requireVerifiedRelease: true, project => project == "demo");
        Assert.Equal("demo", claimed!.Project);
    }

    [Fact]
    public void AutomaticRollbackAfterRestart_BindsTheHealthySourceReleaseAndChecksProvenance()
    {
        var (deploy, environments, _) = Build();
        var first = CreateRelease(deploy, Artifact('a'), Head());
        var healthy = environments.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.True(environments.Report("demo", healthy.Id, new(healthy.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
        deploy.SyncAfterHostCall("demo");

        var secondCommit = Commit("second");
        CreateRelease(deploy, Artifact('b'), secondCommit);
        var failed = environments.Claim("stage-host", requireVerifiedRelease: true)!;
        var advancing = new ProjectEnvironmentService(_configuration!, _scanner!, _git!, _settings!,
            new AdvancingTimeProvider(_clock, TimeSpan.FromSeconds(1)),
            new ReleaseArtifactRegistry(_configuration!), new DeployStore(_configuration!));
        Assert.True(advancing.Report("demo", failed.Id, new(failed.LeaseToken!, false, "deploy-step-failed"),
            requireVerifiedRelease: true));
        var queuedRollback = environments.Read("demo")!.Jobs.Last();
        Assert.Equal(failed.Id, queuedRollback.RollbackOfJobId);
        Assert.True(queuedRollback.CreatedAt > environments.Read("demo")!.Jobs.Single(item => item.Id == failed.Id).FinishedAt);
        // The queue has durably written the automatic rollback, but the run
        // reconciler has not yet adopted it when the process restarts.
        StripPersistedReleaseIds();
        var restarted = RestartEnvironments();
        var rollback = restarted.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.True(rollback.IsRollback);
        Assert.Equal(first.Id, rollback.ReleaseId);
        Assert.Equal(first.Id, restarted.FindClaimedJob("demo", rollback.Id, rollback.LeaseToken!)!.ReleaseId);

        var provenanceFile = Directory.GetFiles(Path.Combine(_root, "workspace", "release-registry", "records"),
            "*.json", SearchOption.AllDirectories).Single(file => file.Contains(first.CommitSha, StringComparison.Ordinal));
        File.Delete(provenanceFile);
        Assert.Null(restarted.FindClaimedJob("demo", rollback.Id, rollback.LeaseToken!));
        Assert.False(restarted.Report("demo", rollback.Id, new(rollback.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
        Assert.Equal("artifact-unverified", restarted.Read("demo")!.Jobs.Single(item => item.Id == rollback.Id).Evidence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Claim_VerifiesOnlyTheSelectedHostsJob(bool otherHostClaimed)
    {
        var (deploy, environments, _) = Build();
        var first = CreateRelease(deploy, Artifact('a'), Head());
        var stage = environments.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.True(environments.Report("demo", stage.Id, new(stage.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
        deploy.SyncAfterHostCall("demo");
        var waiting = deploy.Deployments("demo", "production")!.Single(item => item.ReleaseId == first.Id);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, Owner).Kind);
        var second = CreateRelease(deploy, Artifact('b'), Commit("second"));
        var registry = new FaultingRegistry(_configuration!);
        var claimant = EnvironmentsWithRegistry(registry);
        var other = claimant.Read("demo")!.Jobs.Single(item => item.ReleaseId == second.Id);
        if (otherHostClaimed)
        {
            var claim = claimant.Claim("stage-host", requireVerifiedRelease: true)!;
            Assert.Equal(other.Id, claim.Id);
        }
        registry.UnavailableArtifact = Artifact('b');
        registry.Calls.Clear();

        var production = claimant.Claim("prod-host", requireVerifiedRelease: true)!;

        Assert.Equal((first.Id, Artifact('a')), (production.ReleaseId, production.Artifact));
        Assert.DoesNotContain(Artifact('b'), registry.Calls);
        var untouched = claimant.Read("demo")!.Jobs.Single(item => item.Id == other.Id);
        Assert.Equal(otherHostClaimed ? "claimed" : "queued", untouched.Status);
        Assert.Null(untouched.Evidence);
    }

    [Fact]
    public void TransientRegistryRead_KeepsClaimAndReportRetryable()
    {
        var (deploy, _, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());
        var registry = new FaultingRegistry(_configuration!) { UnavailableArtifact = Artifact('a') };
        var claimant = EnvironmentsWithRegistry(registry);

        Assert.Null(claimant.Claim("stage-host", requireVerifiedRelease: true));
        Assert.Equal("queued", claimant.Read("demo")!.Jobs.Single().Status);
        registry.UnavailableArtifact = null;
        var job = claimant.Claim("stage-host", requireVerifiedRelease: true)!;
        registry.UnavailableArtifact = Artifact('a');
        Assert.Null(claimant.FindClaimedJob("demo", job.Id, job.LeaseToken!, requireVerifiedRelease: true));
        Assert.False(claimant.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
        Assert.Equal("claimed", claimant.Read("demo")!.Jobs.Single().Status);
        registry.UnavailableArtifact = null;
        Assert.NotNull(claimant.FindClaimedJob("demo", job.Id, job.LeaseToken!, requireVerifiedRelease: true));
        Assert.True(claimant.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
    }

    [Fact]
    public void RegistryRecordReadError_IsRetryableButMissingRecordIsUnverified()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        var record = Directory.GetFiles(Path.Combine(_root, "workspace", "release-registry", "records"),
            "*.json", SearchOption.AllDirectories).Single();
        var backup = record + ".backup";
        File.Move(record, backup);
        Directory.CreateDirectory(record);
        try
        {
            Assert.Null(environments.Claim("stage-host", requireVerifiedRelease: true));
            Assert.Equal("queued", environments.Read("demo")!.Jobs.Single().Status);
            Assert.Throws<UnauthorizedAccessException>(() => new ReleaseArtifactRegistry(_configuration!)
                .VerifiedForDeployment("demo", release.CommitSha, Artifact('a'), "container"));
        }
        finally
        {
            Directory.Delete(record);
            File.Move(backup, record);
        }
        var claimed = environments.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.Equal(release.Id, claimed.ReleaseId);
        Assert.True(environments.Report("demo", claimed.Id, new(claimed.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
    }

    [Fact]
    public void RetryableFirstRelease_PreservesEnvironmentOrderAndAllowsOtherEnvironment()
    {
        var (deploy, environments, _) = Build();
        WriteProduction(host: "stage-host", destination: "8082");
        var first = CreateRelease(deploy, Artifact('a'), Commit("shared-host"));
        var stage = environments.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.True(environments.Report("demo", stage.Id, new(stage.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
        deploy.SyncAfterHostCall("demo");
        var second = CreateRelease(deploy, Artifact('b'), Commit("second"));
        var third = CreateRelease(deploy, Artifact('c'), Commit("third"));
        var production = deploy.Deployments("demo", "production")!.Single(item => item.ReleaseId == first.Id);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", production.Id, Owner).Kind);
        var registry = new FaultingRegistry(_configuration!) { UnavailableArtifact = Artifact('b') };
        var claimant = EnvironmentsWithRegistry(registry);

        var unrelated = claimant.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.Equal("production", unrelated.EnvironmentId);
        Assert.Equal(first.Id, unrelated.ReleaseId);
        Assert.DoesNotContain(Artifact('c'), registry.Calls);
        Assert.Equal([second.Id, third.Id], claimant.Read("demo")!.Jobs
            .Where(item => item.EnvironmentId == "stage" && item.Status == "queued")
            .Select(item => item.ReleaseId));
        Assert.True(claimant.Report("demo", unrelated.Id, new(unrelated.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
        Assert.Null(claimant.Claim("stage-host", requireVerifiedRelease: true));
        registry.UnavailableArtifact = null;
        Assert.Equal(second.Id, claimant.Claim("stage-host", requireVerifiedRelease: true)!.ReleaseId);
    }

    private sealed class AdvancingTimeProvider(FakeTimeProvider clock, TimeSpan step) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            var now = clock.GetUtcNow();
            clock.Advance(step);
            return now;
        }
    }

    private ProjectEnvironmentService EnvironmentsWithRegistry(ReleaseArtifactRegistry registry)
        => new(_configuration!, _scanner!, _git!, _settings!, _clock, registry, new DeployStore(_configuration!));

    private sealed class FaultingRegistry(IConfiguration configuration) : ReleaseArtifactRegistry(configuration)
    {
        public string? UnavailableArtifact { get; set; }
        public List<string> Calls { get; } = [];

        public override RegisteredArtifact? VerifiedForDeployment(string project, string commit, string artifact,
            string template)
        {
            Calls.Add(artifact);
            if (artifact == UnavailableArtifact) throw new IOException("Transient registry read failure.");
            return base.VerifiedForDeployment(project, commit, artifact, template);
        }
    }

    [Fact]
    public void Runbook_executes_on_environment_without_creating_or_changing_a_release()
    {
        var (deploy, environments, store) = Build();
        WriteProjectYml("runbooks:\n  - name: restart\n    steps: [restart-container, health]\n");
        var definitionPath = Path.Combine(_repo, ".agent-studio", "project.yml");
        File.WriteAllText(definitionPath, File.ReadAllText(definitionPath).Replace(
            "variables:\n  - name: DATABASE_URL",
            "variables:\n  - name: LOG_LEVEL\n    value: info\n  - name: DATABASE_URL",
            StringComparison.Ordinal));
        Commit("runbook-definition");
        var (actions, card, timeline) = OpenIncident("stage");
        var runbooks = Runbooks(environments, store, actions);

        var requested = runbooks.Request("demo", "stage", "restart", Operator);
        Assert.Equal("incident-stage", Assert.Single(store.ReadRunbookRuns("demo")).IncidentId);
        Assert.Equal(DeployOutcomeKind.Ok, requested.Kind);
        Assert.Equal(DeploymentStates.Queued, requested.Value!.State);
        var job = ClaimRunbook(environments, "stage-host", requireVerifiedRelease: true)!;
        Assert.Equal("restart", job.RunbookName);
        Assert.NotNull(environments.FindClaimedJob("demo", job.Id, job.LeaseToken!, requireVerifiedRelease: true));
        Assert.Equal(["restart-container", "health"], job.RunbookStepNames);
        Assert.Equal("8081", job.Destination);
        Assert.Equal("info", job.RunbookVariables["LOG_LEVEL"]);
        runbooks.SyncAfterHostCall("demo");
        Assert.Equal(DeploymentStates.Running, runbooks.Run("demo", requested.Value.Id)!.State);
        _clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Null(ClaimRunbook(environments, "stage-host"));
        Assert.True(environments.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok",
            RunbookResults: [new(0, true, ScriptSha256: RunbookDigest), new(1, true, ScriptSha256: RunbookDigest)]), requireVerifiedRelease: true));
        runbooks.SyncAfterHostCall("demo");

        var result = runbooks.Run("demo", requested.Value.Id)!;
        Assert.Equal(DeploymentStates.Succeeded, result.State);
        Assert.Equal("incident-stage", store.ReadRunbookRuns("demo").Single(item => item.Id == result.Id).IncidentId);
        Assert.Contains(timeline.ReadAll(card.FolderPath), entry => entry.Summary.Contains("Runbook restart")
            && entry.Summary.Contains("succeeded") && entry.Actor == Operator.Id);
        Assert.All(result.Steps, step => Assert.Equal(DeploymentStates.Succeeded, step.State));
        Assert.Contains(runbooks.Log("demo", result.Id, "health")!.Lines,
            line => line.Message == "Operation succeeded.");
        Assert.Contains(deploy.Audit("demo")!, entry => entry.Action == "runbook-succeeded"
            && entry.DeploymentId == result.Id && entry.EnvironmentId == "stage");
        Assert.Empty(deploy.Releases("demo")!);
        Assert.Empty(deploy.Deployments("demo", null)!);
        Assert.Null(deploy.Status("demo")!.Single(item => item.Environment.Id == "stage").CurrentRelease);
        Assert.Empty(environments.Read("demo")!.Environments.Single(item => item.Declaration.Id == "stage").History);
    }

    [Fact]
    public void Runbook_log_keeps_the_masked_bounded_output_of_each_step_and_names_people()
    {
        // M4: the log said only "Operation succeeded." and showed requester and approver as user ids.
        var (_, environments, store) = Build();
        WriteProjectYml("runbooks:\n  - name: free-disk\n    steps: [docker-prune, journal-vacuum]\n    environments: [production]\n");
        Commit("runbook-definition");
        var runbooks = Runbooks(environments, store, names: new Directory_(new Dictionary<string, string>
        {
            [Operator.Id] = "Olivia Operator", [Owner.Id] = "Oscar Owner",
        }));
        var requested = runbooks.Request("demo", "production", "free-disk", Operator).Value!;
        Assert.Equal("Olivia Operator", requested.RequestedByName);
        var approved = runbooks.Approve("demo", requested.Id, Owner).Value!;
        Assert.Equal(Owner.Id, approved.ApprovedBy);
        Assert.Equal("Oscar Owner", approved.ApprovedByName);
        var job = ClaimRunbook(environments, "prod-host")!;
        var token = "ghp_" + new string('a', 36);
        var prune = string.Join('\n', Enumerable.Range(0, 250).Select(index => $"deleted layer {index}")
            .Append("Total reclaimed space: 1.2GB"));
        Assert.True(environments.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok",
            RunbookResults: [new(0, true, prune, RunbookDigest), new(1, true, $"Vacuuming done with {token}\n" + new string('x', 900), RunbookDigest)])));
        runbooks.SyncAfterHostCall("demo");

        var run = runbooks.Run("demo", requested.Id)!;
        Assert.Equal(DeploymentStates.Succeeded, run.State);
        Assert.Equal("Olivia Operator", run.RequestedByName);
        Assert.Equal("Oscar Owner", run.ApprovedByName);
        var log = runbooks.Log("demo", requested.Id, null)!.Lines;
        Assert.Contains(log, line => line.Step == "approval" && line.Message == "Approved by Oscar Owner.");
        Assert.Contains(log, line => line.Message.StartsWith("Requested by Olivia Operator.", StringComparison.Ordinal));
        var pruneLines = log.Where(line => line.Step == "docker-prune").Select(line => line.Message).ToArray();
        Assert.Equal(RunbookStepOutput.MaxLines + 1, pruneLines.Length);
        Assert.Equal("Total reclaimed space: 1.2GB", pruneLines[^2]);
        Assert.Equal("Operation succeeded.", pruneLines[^1]);
        var vacuum = log.Where(line => line.Step == "journal-vacuum").Select(line => line.Message).ToArray();
        Assert.Contains(vacuum, line => line.StartsWith("Vacuuming done with [REDACTED", StringComparison.Ordinal));
        Assert.DoesNotContain(log, line => line.Message.Contains(token, StringComparison.Ordinal));
        Assert.All(log, line => Assert.True(line.Message.Length <= RunbookStepOutput.MaxLineLength + 1));
    }

    [Fact]
    public async Task Runbook_with_verify_fails_when_the_named_health_check_does_not_pass_after_the_scripts()
    {
        // M4: the restart runbook reported succeeded while the application still answered 504.
        var (deploy, environments, store) = Build();
        WriteProjectYml("runbooks:\n  - name: restart\n    steps: [restart-container]\n    verify: health:http\n");
        Commit("runbook-definition");
        var probe = new ScriptedProbe(new HealthSample(_clock.GetUtcNow(), false, 4012, 504, "status"));
        var runbooks = Runbooks(environments, store, verifier: Verifier(environments, probe));

        var requested = runbooks.Request("demo", "stage", "restart", Operator).Value!;
        Assert.Equal("health check http", requested.Verifies);
        Assert.Equal(["restart-container", "verification"], requested.Steps.Select(step => step.Name));
        var job = ClaimRunbook(environments, "stage-host")!;
        Assert.Equal(["restart-container"], job.RunbookStepNames);
        Assert.True(environments.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok",
            RunbookResults: [new(0, true, "Container demo restarted.", RunbookDigest)])));
        runbooks.SyncAfterHostCall("demo");
        await runbooks.WaitForVerificationsAsync();

        var run = runbooks.Run("demo", requested.Id)!;
        Assert.Equal(DeploymentStates.Failed, run.State);
        Assert.Equal([DeploymentStates.Succeeded, DeploymentStates.Failed], run.Steps.Select(step => step.State));
        Assert.Equal(2, probe.Probed.Count);
        Assert.Equal("https://stage.example/health", probe.Probed[0].Url);
        Assert.False(run.Verification!.Passed);
        Assert.Equal("health check http", run.Verification.Target);
        Assert.Equal("Health check http (https://stage.example/health) did not pass in 2 attempts over 0 s: answered 504 after 4012 ms.",
            run.Verification.Detail);
        Assert.Contains(runbooks.Log("demo", requested.Id, "verification")!.Lines,
            line => line.Message == run.Verification.Detail);
        Assert.Contains(runbooks.Log("demo", requested.Id, "restart-container")!.Lines,
            line => line.Message == "Container demo restarted.");
        Assert.Contains(deploy.Audit("demo")!, entry => entry.Action == "runbook-failed" && entry.DeploymentId == run.Id);
        Assert.DoesNotContain(deploy.Audit("demo")!, entry => entry.Action == "runbook-succeeded");
    }

    [Fact]
    public async Task Runbook_with_verify_succeeds_and_says_what_was_verified()
    {
        var (deploy, environments, store) = Build();
        WriteProjectYml("runbooks:\n  - name: restart\n    steps: [restart-container]\n    verify: health:http\n");
        Commit("runbook-definition");
        var probe = new ScriptedProbe(new HealthSample(_clock.GetUtcNow(), false, null, null, "timeout"),
            new HealthSample(_clock.GetUtcNow(), true, 41, 200, null));
        var runbooks = Runbooks(environments, store, verifier: Verifier(environments, probe));
        var requested = runbooks.Request("demo", "stage", "restart", Operator).Value!;
        var job = ClaimRunbook(environments, "stage-host")!;
        Assert.True(environments.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok",
            RunbookResults: [new(0, true, ScriptSha256: RunbookDigest)])));

        runbooks.SyncAfterHostCall("demo");
        await runbooks.WaitForVerificationsAsync();

        var run = runbooks.Run("demo", requested.Id)!;
        Assert.Equal(DeploymentStates.Succeeded, run.State);
        Assert.NotNull(run.FinishedAtUtc);
        Assert.True(run.Verification!.Passed);
        Assert.Equal("Health check http (https://stage.example/health) passed: answered 200 after 41 ms.", run.Verification.Detail);
        Assert.Equal(DeploymentStates.Succeeded, run.Steps[^1].State);
        Assert.Single(deploy.Audit("demo")!, entry => entry.Action == "runbook-succeeded" && entry.DeploymentId == run.Id);
    }

    [Fact]
    public void Runbook_that_verifies_an_undeclared_check_is_refused_before_it_queues()
    {
        var (_, environments, store) = Build();
        WriteProjectYml("runbooks:\n  - name: restart\n    steps: [restart-container]\n    verify: health:deep\n");
        Commit("runbook-definition");
        var runbooks = Runbooks(environments, store,
            verifier: Verifier(environments, new ScriptedProbe(new HealthSample(_clock.GetUtcNow(), true, 1, 200, null))));

        var refused = runbooks.Request("demo", "stage", "restart", Operator);

        Assert.Equal(DeployOutcomeKind.Conflict, refused.Kind);
        Assert.Contains("declares no health check deep", refused.Error);
        Assert.Null(ClaimRunbook(environments, "stage-host"));
    }

    [Fact]
    public void Production_runbook_waits_for_owner_or_maintainer_and_records_rejection()
    {
        var (_, environments, store) = Build();
        WriteProjectYml("runbooks:\n  - name: rotate\n    steps: [rotate-secrets]\n    environments: [production]\n");
        Commit("runbook-definition");
        var runbooks = Runbooks(environments, store);

        Assert.Equal(DeployOutcomeKind.NotFound, runbooks.Request("demo", "stage", "rotate", Owner).Kind);
        var waiting = runbooks.Request("demo", "production", "rotate", Operator).Value!;
        Assert.Equal(DeploymentStates.AwaitingApproval, waiting.State);
        Assert.Null(ClaimRunbook(environments, "prod-host"));
        Assert.Equal(DeployOutcomeKind.Forbidden, runbooks.Approve("demo", waiting.Id, Operator).Kind);
        Assert.Equal(DeployOutcomeKind.Forbidden, runbooks.Reject("demo", waiting.Id, Operator).Kind);
        Assert.Equal(DeploymentStates.Queued, runbooks.Approve("demo", waiting.Id, Owner).Value!.State);
        var job = ClaimRunbook(environments, "prod-host")!;
        Assert.Equal("prod-host", job.HostId);
        Assert.Contains("DATABASE_URL", job.SecretRefs);
        Assert.True(environments.Report("demo", job.Id, new(job.LeaseToken!, false, "deploy-step-failed",
            RunbookResults: [new(0, false, ScriptSha256: RunbookDigest)])));
        runbooks.SyncAfterHostCall("demo");
        Assert.Equal(DeploymentStates.Failed, runbooks.Run("demo", waiting.Id)!.State);
        Assert.Contains(store.ReadAudit("demo", 20), entry => entry.Action == "runbook-approved"
            && entry.Actor == Owner.Id);
        Assert.Contains(store.ReadAudit("demo", 20), entry => entry.Action == "runbook-failed");

        var second = runbooks.Request("demo", "production", "rotate", Operator).Value!;
        Assert.Equal(DeploymentStates.Cancelled, runbooks.Reject("demo", second.Id, Owner).Value!.State);
        Assert.Contains(store.ReadAudit("demo", 20), entry => entry.Action == "runbook-rejected");
        Assert.Null(ClaimRunbook(environments, "prod-host"));
    }

    [Fact]
    public async Task Concurrent_runbook_and_deployment_audit_appends_preserve_every_event()
    {
        var (_, _, store) = Build();
        const int Rounds = 200;
        using var start = new Barrier(2);
        var now = _clock.GetUtcNow().UtcDateTime;
        // The runbook and deployment services hold separate gates and share this store.
        Task Writer(string actor, string action) => Task.Run(() =>
        {
            start.SignalAndWait();
            for (var i = 0; i < Rounds; i++)
                store.AppendAudit("demo", [new(now, actor, action, null, $"{action}-{i}", "stage", $"{action} {i}")]);
        });

        await Task.WhenAll(Writer("deploy-host", "runbook-succeeded"), Writer("operator", "deployment-queued"));

        var audit = store.ReadAudit("demo", Rounds * 4);
        Assert.Equal(Rounds * 2, audit.Count);
        Assert.Equal(Rounds, audit.Select(entry => entry.DeploymentId).Distinct()
            .Count(id => id!.StartsWith("runbook-succeeded-", StringComparison.Ordinal)));
        Assert.Equal(Rounds, audit.Select(entry => entry.DeploymentId).Distinct()
            .Count(id => id!.StartsWith("deployment-queued-", StringComparison.Ordinal)));
    }

    [Fact]
    public void Runbook_recovers_a_queued_host_job_when_the_run_record_write_is_lost()
    {
        var (_, environments, store) = Build();
        WriteProjectYml("runbooks:\n  - name: backup\n    steps: [backup]\n");
        Commit("runbook-definition");
        var runbooks = Runbooks(environments, store);
        var requested = runbooks.Request("demo", "stage", "backup", Operator).Value!;
        store.SaveRunbookRuns("demo", []);

        var recovered = runbooks.Run("demo", requested.Id)!;
        Assert.Equal(DeploymentStates.Queued, recovered.State);
        Assert.Equal(requested.DefinitionCommit, recovered.DefinitionCommit);
        Assert.Contains(store.ReadAudit("demo", 20), entry => entry.Action == "runbook-recovered"
            && entry.DeploymentId == requested.Id);
        Assert.NotNull(ClaimRunbook(environments, "stage-host"));
    }

    [Fact]
    public async Task Corrupt_runbook_store_does_not_fail_host_claim_or_report_and_later_reconciles()
    {
        var (_, environments, store) = Build();
        WriteProjectYml("runbooks:\n  - name: backup\n    steps: [backup]\n");
        Commit("runbook-definition");
        var runbooks = Runbooks(environments, store);
        var requested = runbooks.Request("demo", "stage", "backup", Operator).Value!;
        await using var factory = LocalFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var password = $"test-{Guid.NewGuid():N}!";
        using var bootstrap = await client.PostAsJsonAsync("/api/auth/bootstrap", new
        {
            username = "local.owner", password, displayName = "Local Owner",
        });
        bootstrap.EnsureSuccessStatusCode();
        var auth = await bootstrap.Content.ReadFromJsonAsync<AuthStatusResponse>();
        client.DefaultRequestHeaders.Add("X-CSRF-Token", auth!.CsrfToken);
        var file = Path.Combine(_root, "workspace", "deployments", "projects", "demo", "runbooks.json");
        File.WriteAllText(file, "{invalid-json");

        using var claim = await client.PostAsJsonAsync("/api/deploy/jobs/claim", new DeployClaimRequest("stage-host", RunbookCapability: PortableScriptCapabilities.BoundRunbook, HostBinary: RunbookBinary));
        Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
        var claimed = (await claim.Content.ReadFromJsonAsync<DeployJob>())!;
        Assert.Equal(requested.Id, claimed.RunbookRunId);
        using var report = await client.PostAsJsonAsync($"/api/deploy/jobs/demo/{claimed.Id}/report",
            new DeployReportRequest(claimed.LeaseToken!, true, "health-ok", RunbookResults: [new(0, true, ScriptSha256: RunbookDigest)]));
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        Assert.Equal("healthy", environments.Read("demo")!.Jobs.Single().Status);

        File.Delete(file);
        Assert.Equal(DeploymentStates.Succeeded, runbooks.Run("demo", requested.Id)!.State);
        Assert.Contains(store.ReadAudit("demo", 20), entry => entry.Action == "runbook-succeeded"
            && entry.DeploymentId == requested.Id);
    }

    [Fact]
    public async Task Local_claim_is_refused_naming_both_hosts_when_the_credential_belongs_to_another_host()
    {
        // F6: on the local profile a foreign credential used to claim, and was refused only at secret resolution.
        var (_, environments, store) = Build();
        WriteProjectYml("runbooks:\n  - name: backup\n    steps: [backup]\n");
        Commit("runbook-definition");
        var requested = Runbooks(environments, store).Request("demo", "stage", "backup", Operator).Value!;
        await using var factory = LocalFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var foreign = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("other-host", [RunnerScopes.Deploy], null, null)).Code);

        using (var refused = await Claim(client, "stage-host", foreign.Secret))
        {
            Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, await refused.Content.ReadAsStringAsync());
            var error = (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
            Assert.Contains("'stage-host'", error);
            Assert.Contains($"'{foreign.Runner.Id}'", error);
        }
        Assert.Equal("queued", environments.Read("demo")!.Jobs.Single().Status);

        // The owner-chosen enrollment name maps the project.yml target to the generated runner id.
        var host = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("stage-host", [RunnerScopes.Deploy], null, null)).Code);
        using (var claimed = await Claim(client, "stage-host", host.Secret))
        {
            Assert.Equal(HttpStatusCode.OK, claimed.StatusCode);
            Assert.Equal(requested.Id, (await claimed.Content.ReadFromJsonAsync<DeployJob>())!.RunbookRunId);
        }

        Assert.Equal(host.Runner.Id, security.DeployHostRunnerId("stage-host"));
        Assert.Equal(foreign.Runner.Id, security.DeployHostRunnerId(foreign.Runner.Id));
        security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("stage-host", [RunnerScopes.Deploy], null, null)).Code);
        Assert.Null(security.DeployHostRunnerId("stage-host"));
    }

    [Fact]
    public async Task Targeted_host_claim_leases_only_the_requested_job_and_preserves_host_exclusivity()
    {
        var (_, environments, _) = Build();
        WriteProduction("stage-host", "8082");
        var declarations = environments.Declarations("demo")!;
        var variables = new Dictionary<string, string>();
        var older = environments.QueueRunbook("demo", declarations.Single(item => item.Id == "stage"),
            "older-run", Head(), "backup", new(PortableScriptCapabilities.BoundRunbook, [new("backup", RunbookDigest)]), variables, variables, Owner.Id)!;
        var requested = environments.QueueRunbook("demo", declarations.Single(item => item.Id == "production"),
            "requested-run", Head(), "backup", new(PortableScriptCapabilities.BoundRunbook, [new("backup", RunbookDigest)]), variables, variables, Owner.Id)!;
        await using var factory = LocalFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var host = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("stage-host", [RunnerScopes.Deploy], null, null)).Code);

        using (var missing = await Claim(client, "stage-host", host.Secret, Guid.NewGuid().ToString("N")))
        {
            missing.EnsureSuccessStatusCode();
            Assert.Contains(await missing.Content.ReadAsStringAsync(), new[] { "", "null" });
        }
        Assert.All(environments.Read("demo")!.Jobs, job => Assert.Equal("queued", job.Status));

        using var claim = await Claim(client, "stage-host", host.Secret, requested.Id);
        claim.EnsureSuccessStatusCode();
        var leased = (await claim.Content.ReadFromJsonAsync<DeployJob>())!;
        Assert.Equal(requested.Id, leased.Id);
        using (var busy = await Claim(client, "stage-host", host.Secret, older.Id))
        {
            busy.EnsureSuccessStatusCode();
            Assert.Contains(await busy.Content.ReadAsStringAsync(), new[] { "", "null" });
        }
        _clock.Advance(ProjectEnvironmentService.RunbookLeaseDuration);
        Assert.Equal("claimed", environments.Read("demo")!.Jobs.Single(job => job.Id == requested.Id).Status);
        using var reclaim = await Claim(client, "stage-host", host.Secret, requested.Id);
        reclaim.EnsureSuccessStatusCode();
        var reclaimed = (await reclaim.Content.ReadFromJsonAsync<DeployJob>())!;
        Assert.Equal((requested.Id, 2), (reclaimed.Id, reclaimed.Claims));
        Assert.NotEqual(leased.LeaseToken, reclaimed.LeaseToken);
        Assert.Equal("queued", environments.Read("demo")!.Jobs.Single(job => job.Id == older.Id).Status);
        Assert.False(environments.Report("demo", leased.Id, new(leased.LeaseToken!, true, "health-ok",
            RunbookResults: [new(0, true, ScriptSha256: RunbookDigest)])));
        Assert.True(environments.Report("demo", reclaimed.Id, new(reclaimed.LeaseToken!, true, "health-ok",
            RunbookResults: [new(0, true, ScriptSha256: RunbookDigest)])));
        using var legacy = await Claim(client, "stage-host", host.Secret);
        legacy.EnsureSuccessStatusCode();
        Assert.Equal(older.Id, (await legacy.Content.ReadFromJsonAsync<DeployJob>())!.Id);
    }

    private const string RunbookFixture = "#!/bin/sh\nexit 0\n";
    private static readonly string RunbookDigest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(RunbookFixture)));
    private static readonly HostBinaryIdentity RunbookBinary = new("fixture-release", Guid.NewGuid());

    private static DeployJob? ClaimRunbook(ProjectEnvironmentService environments, string host, bool requireVerifiedRelease = false)
        => environments.Claim(host, requireVerifiedRelease,
            runbookCapability: PortableScriptCapabilities.BoundRunbook, hostBinary: RunbookBinary);

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Runbook_approval_keeps_original_script_digest_and_requires_a_capable_host()
    {
        var (_, environments, store) = Build();
        WriteProjectYml("runbooks:\n  - name: backup\n    steps: [backup]\n");
        Commit("initial runbook");
        var runbooks = Runbooks(environments, store);
        var request = runbooks.Request("demo", "production", "backup", Operator).Value!;
        var script = Path.Combine(_repo, "deploy", "runbooks", "backup.sh");
        File.WriteAllText(script, "#!/bin/sh\nexit 1\n");
        Commit("changed helper");

        Assert.Equal(DeploymentStates.Queued, runbooks.Approve("demo", request.Id, Owner).Value!.State);
        Assert.Null(environments.Claim("prod-host"));
        var job = Assert.IsType<DeployJob>(ClaimRunbook(environments, "prod-host"));
        Assert.Empty(job.RunbookSteps);
        Assert.Equal(RunbookDigest, Assert.Single(job.RunbookScriptPlan!.Scripts).Sha256);
        Assert.Equal(RunbookBinary, Assert.Single(job.RunbookHostAttempts).Binary);

        var changed = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(script)));
        Assert.False(environments.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok",
            RunbookResults: [new(0, true, ScriptSha256: changed)])));
        Assert.True(environments.Report("demo", job.Id, new(job.LeaseToken!, false, "deploy-step-failed",
            RunbookResults: [new(0, false, ScriptSha256: changed, ScriptError: "runbook-script-mismatch")])));
        Assert.Equal(DeploymentStates.Failed, runbooks.Run("demo", request.Id)!.State);
        Assert.Equal(changed, Assert.Single(environments.Read("demo")!.Jobs.Single().RunbookResults).ScriptSha256);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Runbook_request_fails_when_the_commit_has_no_helper()
    {
        var (_, environments, store) = Build();
        WriteProjectYml("runbooks:\n  - name: backup\n    steps: [backup]\n");
        File.Delete(Path.Combine(_repo, "deploy", "runbooks", "backup.sh"));
        Commit("runbook without helper");
        var outcome = Runbooks(environments, store).Request("demo", "stage", "backup", Operator);
        Assert.Equal(DeployOutcomeKind.Conflict, outcome.Kind);
        Assert.Contains("deploy/runbooks/backup.sh", outcome.Error);
        Assert.Empty(environments.Read("demo")!.Jobs);
    }

    private static async Task<HttpResponseMessage> Claim(HttpClient client, string hostId, string bearer,
        string? jobId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/deploy/jobs/claim")
        {
            Content = JsonContent.Create(new DeployClaimRequest(hostId, jobId, PortableScriptCapabilities.BoundRunbook, RunbookBinary)),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        return await client.SendAsync(request);
    }

    private WebApplicationFactory<Program> LocalFactory() => new TestHostFactory().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Test");
        builder.UseSetting("TaskRepository", Path.Combine(_root, "workspace"));
        builder.UseSetting("WatchPaths:0:Name", "demo");
        builder.UseSetting("WatchPaths:0:Path", _watch);
        builder.UseSetting("WatchPaths:0:RootPath", _repo);
        builder.UseSetting("WatchPaths:0:RepositoryPath", _repo);
        builder.UseSetting("ReviewDecisionOrchestrator:Enabled", "false");
        builder.UseSetting("Logging:BackendFile:LogDirectory", Path.Combine(_root, "logs"));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(_clock);
        });
    });

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void GuidedFailure_Pauses_AndRetrySucceedsWithOneRunAndAuditTrail()
    {
        var (deploy, environments, _) = Build(guidedStage: true);
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: false);
        var waiting = Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.Equal(DeploymentStates.WaitingForIntervention, waiting.State);
        Assert.Equal(DeployStepNames.StartContainer, waiting.FailedStep);
        Assert.NotNull(waiting.InterventionExpiresAtUtc);
        Assert.Null(environments.Claim("stage-host"));
        Assert.Equal(DeploymentStates.WaitingForIntervention,
            deploy.Status("demo")![0].CurrentDeployment?.State);
        Assert.Contains(deploy.Log("demo", waiting.Id, null)!.Lines,
            line => line.Message.Contains("Waiting for intervention", StringComparison.Ordinal));
        Assert.Contains(deploy.Audit("demo")!, entry => entry.Action == "intervention-requested");

        var retried = deploy.DecideIntervention("demo", waiting.Id, new("retry"), Owner);
        Assert.Equal(DeployOutcomeKind.Ok, retried.Kind);
        Assert.Equal(DeploymentStates.Queued, retried.Value?.State);
        Report(deploy, environments, "stage-host", healthy: true);
        Assert.Equal(DeploymentStates.Succeeded, Assert.Single(deploy.Deployments("demo", "stage")!).State);
        Assert.Contains(deploy.Log("demo", waiting.Id, null)!.Lines,
            line => line.Message.Contains("Retry of", StringComparison.Ordinal));
        Assert.Contains(deploy.Audit("demo")!, entry => entry.Action == "intervention-retry" && entry.Actor == Owner.Id);
        Assert.Equal("pending", Assert.Single(environments.Read("demo")!.Promotions).Status);
    }

    [Fact]
    public void GuidedFailure_SkipRequiresReasonAndApprover_AndDoesNotPromoteSkippedRelease()
    {
        var (deploy, environments, _) = Build(guidedStage: true);
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: false);
        var waiting = Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.Equal(DeployOutcomeKind.Forbidden,
            deploy.DecideIntervention("demo", waiting.Id, new("retry"), Operator).Kind);
        Assert.Equal(DeployOutcomeKind.Forbidden,
            deploy.DecideIntervention("demo", waiting.Id, new("abort"), Operator).Kind);
        Assert.Equal(DeployOutcomeKind.Invalid,
            deploy.DecideIntervention("demo", waiting.Id, new("skip", " "), Owner).Kind);
        Assert.Equal(DeployOutcomeKind.Forbidden,
            deploy.DecideIntervention("demo", waiting.Id, new("skip", "test"), Operator).Kind);

        var skipped = deploy.DecideIntervention("demo", waiting.Id, new("skip", "Known optional step"), Owner);
        Assert.Equal(DeployOutcomeKind.Ok, skipped.Kind);
        Assert.Equal(DeploymentStepStates.Skipped, skipped.Value?.Steps[0].State);
        Assert.Null(deploy.Status("demo")![0].CurrentRelease);
        Assert.Contains(deploy.Log("demo", waiting.Id, null)!.Lines,
            line => line.Message.Contains("Known optional step", StringComparison.Ordinal));
        Assert.Contains(deploy.Audit("demo")!, entry => entry.Action == "intervention-skip"
            && entry.Detail.Contains("Known optional step", StringComparison.Ordinal));
    }

    [Fact]
    public void GuidedFailure_HealthSkipKeepsReleaseCurrentAndPreviousReleaseAsRollbackTarget()
    {
        var (deploy, environments, _) = Build(guidedStage: true);
        var first = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var second = CreateRelease(deploy, Artifact('b'), Commit("second"));
        Report(deploy, environments, "stage-host", healthy: false, evidence: DeployEvidence.HealthFailed);
        var waiting = deploy.Deployments("demo", "stage")!.First(item => item.ReleaseId == second.Id);
        Assert.Equal((DeploymentStates.WaitingForIntervention, DeployStepNames.Health),
            (waiting.State, waiting.FailedStep));

        Assert.Equal(DeployOutcomeKind.Ok,
            deploy.DecideIntervention("demo", waiting.Id, new("skip", "Health endpoint is optional"), Owner).Kind);
        Assert.Null(environments.Claim("stage-host"));
        var stage = deploy.Status("demo")!.Single(item => item.Environment.Id == "stage");
        Assert.Equal(second.Id, stage.CurrentRelease?.Id);
        Assert.Equal(EnvironmentHealth.Unhealthy, stage.Health);
        Assert.Equal((waiting.Id, "skip", Owner.Id), (stage.Intervention?.DeploymentId,
            stage.Intervention?.Decision, stage.Intervention?.DecidedBy));

        var rollback = deploy.Rollback("demo", "stage", approve: true, Owner);
        Assert.Equal(DeployOutcomeKind.Ok, rollback.Kind);
        Assert.Equal(first.Id, rollback.Value?.ReleaseId);
        Assert.Equal(Artifact('a'), environments.Claim("stage-host")?.Artifact);
    }

    [Fact]
    public void GuidedFailure_AbortResumesTheExistingRollbackRule()
    {
        var (deploy, environments, _) = Build(guidedStage: true);
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        CreateRelease(deploy, Artifact('b'), Commit("second"));
        Report(deploy, environments, "stage-host", healthy: false);
        var waiting = deploy.Deployments("demo", "stage")!.First();
        Assert.Equal(DeploymentStates.WaitingForIntervention, waiting.State);
        Assert.Equal(DeployOutcomeKind.Forbidden, deploy.Cancel("demo", waiting.Id, Operator).Kind);
        Assert.Equal(DeployOutcomeKind.Ok,
            deploy.Cancel("demo", waiting.Id, Owner).Kind);
        Assert.Equal(DeploymentStates.Cancelled, deploy.DeploymentById("demo", waiting.Id)?.State);
        Assert.Equal(Artifact('a'), environments.Claim("stage-host")?.Artifact);
        Assert.Contains(deploy.Audit("demo")!, entry => entry.Action == "intervention-abort");
        Assert.Equal(("abort", Owner.Id),
            (deploy.Status("demo")![0].Intervention?.Decision, deploy.Status("demo")![0].Intervention?.DecidedBy));

    }

    [Fact]
    public void GuidedFailure_TimeoutFailsAndQueuesRollback()
    {
        var (deploy, environments, _) = Build(guidedStage: true);
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        CreateRelease(deploy, Artifact('b'), Commit("second"));
        Report(deploy, environments, "stage-host", healthy: false);
        var timed = deploy.Deployments("demo", "stage")!.First();
        _clock.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(DeploymentStates.Failed, deploy.DeploymentById("demo", timed.Id)?.State);
        Assert.Contains(deploy.Audit("demo")!, entry => entry.Action == "intervention-expired");
        Assert.Contains(deploy.Log("demo", timed.Id, null)!.Lines,
            line => line.Message.Contains("timed out", StringComparison.Ordinal));
        Assert.Equal(Artifact('a'), environments.Claim("stage-host")?.Artifact);
    }

    [Fact]
    public void GuidedFailure_PerRunOverrideEnablesInterventionInProduction()
    {
        var (deploy, environments, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);
        var started = deploy.Approve("demo", waiting.Id, Owner, guidedFailure: true);
        Assert.Equal(DeployOutcomeKind.Ok, started.Kind);
        Report(deploy, environments, "prod-host", healthy: false, evidence: DeployEvidence.HealthFailed);
        Assert.Equal(DeploymentStates.WaitingForIntervention,
            deploy.DeploymentById("demo", started.Value!.Id)?.State);
        Assert.Null(environments.Claim("prod-host"));
        Assert.Equal(DeployOutcomeKind.Ok,
            deploy.DecideIntervention("demo", started.Value.Id, new("retry"), Owner).Kind);
        var queued = deploy.DeploymentById("demo", started.Value.Id)!;
        Assert.Equal((DeploymentStates.Succeeded, DeploymentStepStates.Pending),
            (queued.Steps[1].State, queued.Steps[2].State));
        var retry = environments.Claim("prod-host")!;
        Assert.Equal(DeployStepNames.Health, retry.RetryStep);
        deploy.SyncAfterHostCall("demo");
        var running = deploy.DeploymentById("demo", started.Value.Id)!;
        Assert.Equal(DeploymentStates.Succeeded, running.Steps[1].State);
        Assert.True(environments.Report("demo", retry.Id, new(retry.LeaseToken!, true, DeployEvidence.HealthOk)));
        deploy.SyncAfterHostCall("demo");
        var complete = deploy.DeploymentById("demo", started.Value.Id)!;
        Assert.Equal((DeploymentStates.Succeeded, DeploymentStates.Succeeded, DeploymentStates.Succeeded),
            (complete.State, complete.Steps[1].State, complete.Steps[2].State));
        Assert.Contains(deploy.Log("demo", started.Value.Id, null)!.Lines,
            line => line.Message.Contains("Health check passed on retry", StringComparison.Ordinal));
    }

    [Fact]
    public void GuidedFailure_AutomaticProductionApprovalUsesTheReleaseSnapshot()
    {
        var (deploy, environments, store) = Build(guidedProduction: true);
        var release = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);
        Assert.Equal(DeploymentStates.AwaitingApproval, waiting.State);
        Assert.True(Assert.Single(store.ReadDeployments("demo"), item => item.Id == waiting.Id).GuidedFailure);
        Assert.Equal(23, store.ReadDeployments("demo").Single(item => item.Id == waiting.Id).InterventionTimeoutMinutes);

        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, Owner).Kind);
        Report(deploy, environments, "prod-host", healthy: false);
        var paused = deploy.DeploymentById("demo", waiting.Id)!;
        Assert.Equal(DeploymentStates.WaitingForIntervention, paused.State);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime.AddMinutes(22), paused.InterventionExpiresAtUtc);
    }

    /// <summary>
    /// AGT-3987 (IN-15 of AGT-3886): the deploy fact of the decision stream is
    /// titled by project, environment and release, as the Deploy area names a
    /// run, never by the deploy job id.
    /// </summary>
    [Fact]
    public async Task Deploy_fact_is_titled_by_project_environment_and_release_not_job_id()
    {
        var (deploy, environments, store) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        var jobId = Assert.Single(environments.Read("demo")!.Jobs).Id;
        var stageName = deploy.Status("demo")!.Single(item => item.Environment.Id == "stage").Environment.Name;
        Assert.Equal(new DeployJobLabel(stageName, release.Version), store.JobLabels("demo")[jobId]);

        await using var factory = LocalFactory();
        var services = factory.Services;
        var workspace = services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock);
        services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(_watch, "demo", workspace.Id, _clock);
        var quota = services.GetRequiredService<AgentStudio.Quota.WorkspaceQuotaService>();
        quota.RecordDeployStart("demo", jobId, "stage");
        quota.RecordDeployEnd("demo", jobId);
        var source = services.GetServices<AgentStudio.Operator.IOperatorDecisionFactSource>()
            .OfType<AgentStudio.Operator.OperatorDeployFactSource>().Single();

        var fact = Assert.Single(source.Collect(_clock.GetUtcNow().UtcDateTime));
        Assert.Equal($"demo · {stageName} · {release.Version}", fact.Title);
        Assert.Null(fact.CardKey);
        Assert.DoesNotContain(jobId, fact.Title);
        Assert.Equal("demo · stage", AgentStudio.Operator.OperatorDeployFactSource.Title("demo", null, "stage"));
    }

    [Fact]
    public void GuidedFailure_RetryJobSavedBeforeRun_RestartAttachesTheOriginalRun()
    {
        var (deploy, environments, store) = Build(guidedStage: true);
        var release = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: false);
        var waiting = Assert.Single(deploy.Deployments("demo", "stage")!);
        var failedJobId = Assert.Single(environments.Read("demo")!.Jobs).Id;
        var target = store.ReadReleaseRecords("demo").Single(item => item.Release.Id == release.Id)
            .Environments.Single(item => item.Id == "stage");
        var retry = environments.QueueRetry("demo", target, Artifact('a'), Owner.Id, failedJobId, null)!;
        Assert.Equal(failedJobId, retry.RetryOfJobId);
        Assert.Single(store.ReadDeployments("demo"));
        Assert.Equal(DeploymentStates.WaitingForIntervention, store.ReadDeployments("demo")[0].State);

        var restarted = Reopen();
        var attached = Assert.Single(restarted.Deployments("demo", "stage")!);
        Assert.Equal((waiting.Id, retry.Id, DeploymentStates.Queued), (attached.Id,
            store.ReadDeployments("demo")[0].JobId, attached.State));
        Assert.Contains(restarted.Audit("demo")!, entry => entry.Action == "intervention-retry" && entry.Actor == Owner.Id);
        Assert.Contains(restarted.Log("demo", waiting.Id, null)!.Lines,
            line => line.Message.Contains("Retry of", StringComparison.Ordinal));
        Report(restarted, environments, "stage-host", healthy: true);
        Assert.Equal(DeploymentStates.Succeeded, Assert.Single(restarted.Deployments("demo", "stage")!).State);
        Assert.Equal("pending", Assert.Single(environments.Read("demo")!.Promotions).Status);
        Assert.Single(restarted.Deployments("demo", "stage")!);
    }

    [Fact]
    public void GuidedFailure_ManualRollbackCanPauseAndRetryAsRollback()
    {
        var (deploy, environments, _) = Build(guidedProduction: true);
        var first = CreateRelease(deploy, Artifact('a'), Head());
        DeployThroughProduction(deploy, environments, first, Owner);
        var second = CreateRelease(deploy, Artifact('b'), Commit("second"));
        DeployThroughProduction(deploy, environments, second, Owner);

        var rollback = deploy.Rollback("demo", "production", approve: true, Owner);
        Assert.Equal(DeployOutcomeKind.Ok, rollback.Kind);
        var originalJob = environments.Read("demo")!.Jobs.Last(item => item.EnvironmentId == "production");
        Assert.True(originalJob.IsRollback);
        Report(deploy, environments, "prod-host", healthy: false);
        Assert.Equal(DeploymentStates.WaitingForIntervention,
            deploy.DeploymentById("demo", rollback.Value!.Id)?.State);
        Assert.Equal(DeployOutcomeKind.Ok,
            deploy.DecideIntervention("demo", rollback.Value.Id, new("retry"), Owner).Kind);
        var retried = environments.Read("demo")!.Jobs.Last(item => item.EnvironmentId == "production");
        Assert.True(retried.IsRollback);
        Assert.Equal(originalJob.Id, retried.RetryOfJobId);
        Report(deploy, environments, "prod-host", healthy: true);
        var run = deploy.DeploymentById("demo", rollback.Value.Id)!;
        Assert.Equal((DeploymentTriggers.Rollback, DeploymentStates.Succeeded), (run.Trigger, run.State));
        Assert.Equal(first.Id, deploy.Status("demo")![1].CurrentRelease?.Id);
    }

    [Fact]
    public void GuidedFailure_OlderRunCannotRetryOrRollBackOverANewerJob()
    {
        var (deploy, environments, _) = Build(guidedStage: true);
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: false);
        var older = Assert.Single(deploy.Deployments("demo", "stage")!);
        CreateRelease(deploy, Artifact('b'), Commit("second"));
        Report(deploy, environments, "stage-host", healthy: true);

        Assert.Equal(DeployOutcomeKind.Conflict,
            deploy.DecideIntervention("demo", older.Id, new("retry"), Owner).Kind);
        Assert.Equal(DeployOutcomeKind.Ok,
            deploy.DecideIntervention("demo", older.Id, new("abort"), Owner).Kind);
        Assert.Null(environments.Claim("stage-host"));
    }

    [Fact]
    public void TaskServerAttribution_NamesTheCardsOfItsIntegrationRecords_WithoutReadingTaskFolders()
    {
        var (_, environments, store) = Build();
        var commit = Head();
        var requests = new List<string>();
        // No task folder holds a record: only the Task Server knows DEMO-9 (AGT-3320).
        var deploy = WithTaskServerAttribution(environments, store, request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return JsonContent.Create(new AgentStudio.TaskServer.Contracts.IntegratedCardsResponse("prj-demo",
                [new("DEMO-9", "Server card", "6-completed", [commit], "develop")]));
        });

        var release = CreateRelease(deploy, Artifact('a'), commit);

        Assert.Equal(["DEMO-9"], release.CardKeys);
        Assert.Equal(["/api/v1/projects/demo/integrated-cards"], requests);
    }

    [Fact]
    public void TaskServerAttribution_RefusesTheReleaseWhenTheTaskServerCannotAnswer()
    {
        var (_, environments, store) = Build();
        var commit = Head();
        // The folder record exists, but it is no fallback once the Task Server attributes.
        Card("DEMO-1", commit);
        var deploy = WithTaskServerAttribution(environments, store,
            _ => throw new HttpRequestException("connection refused"));
        WriteReleaseEvidence(Artifact('a'), commit);
        Assert.True(_environments!.RegisterGateArtifact("demo", Artifact('a'), commit));

        var outcome = deploy.CreateRelease("demo", Artifact('a'), commit, "release-gate");

        Assert.Equal((DeployOutcomeKind.Conflict, DeployRefusalReasons.AttributionUnavailable), (outcome.Kind, outcome.Reason));
        Assert.Contains("connection refused", outcome.Error);
        Assert.Empty(store.ReadReleaseRecords("demo"));
    }

    [Fact]
    public void GreenIntegrationBuild_CreatesImmutableRelease_AndQueuesStagingAutomatically()
    {
        var (deploy, environments, store) = Build();
        var commit = Head();
        Card("DEMO-1", commit);
        var createdAt = _clock.GetUtcNow().UtcDateTime;
        var release = CreateRelease(deploy, Artifact('a'), commit);

        Assert.Equal("2026.10.16.1", release.Version);
        Assert.Equal(commit, release.CommitSha);
        Assert.Equal([Artifact('a')], release.ArtifactDigests);
        Assert.Equal(["DEMO-1"], release.CardKeys);
        Assert.Equal(ReleaseSnapshot.DefaultChannel, release.Channel);
        Assert.Matches("^[0-9a-f]{12}$", release.ProcessVersion);
        Assert.Matches("^[0-9a-f]{12}$", release.VariablesVersion);
        Assert.Equal(createdAt, release.CreatedAtUtc);

        var staging = Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.Equal((DeploymentStates.Queued, release.Id, "release-gate"), (staging.State, staging.ReleaseId, staging.RequestedBy));
        Assert.Null(staging.ApprovedBy);
        Assert.Equal(Artifact('a'), environments.Read("demo")!.Environments[0].PendingArtifact);

        // The stored release never changes, neither by a second write with
        // other content nor by the deploys that follow.
        var file = Directory.GetFiles(Path.Combine(_root, "workspace", "deployments", "projects", "demo", "releases")).Single();
        var bytes = File.ReadAllBytes(file);
        var (stored, created) = store.AppendRelease("demo",
            new ReleaseRecord(release with { Version = "tampered", CardKeys = ["X-1"] }, []));
        Assert.False(created);
        Assert.Equal(release.Version, stored.Release.Version);
        Assert.Equal(release.CardKeys, stored.Release.CardKeys);
        Assert.Equal(["stage", "production"], stored.Environments.Select(item => item.Id));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp"));
        DeployThroughProduction(deploy, environments, release, Owner);
        Assert.Equal(bytes, File.ReadAllBytes(file));
        var reread = Assert.Single(deploy.Releases("demo")!);
        Assert.Equal((release.Id, release.Version, release.CommitSha), (reread.Id, reread.Version, reread.CommitSha));
        Assert.Equal(release.CardKeys, reread.CardKeys);
    }

    [Fact]
    public void DeclaredDevEnvironment_LeadsTheLifecycle_AndDeliveryColumnsFollowTheRuns()
    {
        var (deploy, environments, _) = Build();
        File.WriteAllText(Path.Combine(_repo, "docs", "deployments", "environments", "dev.json"), JsonSerializer.Serialize(new
        {
            id = "dev", name = "Dev", kind = "other", order = 0, targetHostId = "dev-host",
            address = "https://dev.example", template = "container", destination = "8083",
            secretRefs = Array.Empty<string>(),
        }));
        var commit = Commit("dev");
        Card("DEMO-1", commit, lane: "7-archive");
        Card("DEMO-2", new string('1', 40));
        var lanes0 = LaneStates();
        Assert.Equal(["6-completed", "7-archive"], lanes0.Values.Order(StringComparer.Ordinal));

        var declared = deploy.Environments("demo")!;
        Assert.Equal(["dev", "stage", "production"], declared.Select(item => item.Id));
        Assert.Equal([0, 1, 2], declared.Select(item => item.Order));
        Assert.Equal(EnvironmentKinds.Other, declared[0].Kind);

        var release = CreateRelease(deploy, Artifact('a'), commit);
        Assert.Equal(["DEMO-1"], release.CardKeys);
        // The declared Dev phase has no approval, so it starts on its own next to Staging.
        Assert.Equal(DeploymentStates.Queued, Assert.Single(deploy.Deployments("demo", "dev")!).State);
        Assert.Equal(DeploymentStates.Queued, Assert.Single(deploy.Deployments("demo", "stage")!).State);
        var lanes = deploy.DeliveryColumns("demo")!;
        Assert.Equal(lanes0, LaneStates());
        Assert.Equal(["integrated", "dev", "stage", "production"], lanes.Columns.Select(item => item.Id));
        Assert.Equal(["DEMO-2"], lanes.Columns[0].Landed.Select(item => item.Key));
        Assert.Equal(["DEMO-1"], lanes.Columns[1].Waiting.Select(item => item.Key));
        Assert.All(lanes.Columns.Skip(1), column => Assert.Empty(column.Landed));

        Report(deploy, environments, "dev-host", healthy: true);
        lanes = deploy.DeliveryColumns("demo")!;
        Assert.Equal(["DEMO-1"], lanes.Columns[1].Landed.Select(item => item.Key));
        Assert.Equal((release.Version, DeploymentStates.Succeeded),
            (lanes.Columns[1].CurrentRelease!.Version, lanes.Columns[1].LastRun!.State));
        Assert.Equal(["DEMO-1"], lanes.Columns[2].Waiting.Select(item => item.Key));

        Report(deploy, environments, "stage-host", healthy: true);
        lanes = deploy.DeliveryColumns("demo")!;
        Assert.Equal(["DEMO-1"], lanes.Columns[2].Landed.Select(item => item.Key));
        Assert.Equal(["DEMO-1"], lanes.Columns[3].Waiting.Select(item => item.Key));
        var waiting = lanes.Columns[3].PendingApproval!;
        Assert.Equal(release.Id, waiting.ReleaseId);

        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.DeploymentId, Owner).Kind);
        Report(deploy, environments, "prod-host", healthy: true);
        lanes = deploy.DeliveryColumns("demo")!;
        Assert.All(lanes.Columns.Skip(1), column => Assert.Equal(["DEMO-1"], column.Landed.Select(item => item.Key)));
        Assert.Null(lanes.Columns[3].PendingApproval);
        Assert.Equal(lanes0, LaneStates());
    }

    /// <summary>Folder lane and stored state of every card in the demo project.</summary>
    private Dictionary<string, string> LaneStates()
        => Directory.GetFiles(_watch, "task.json", SearchOption.AllDirectories).ToDictionary(
            path => Path.GetRelativePath(_watch, path),
            path => JsonNode.Parse(File.ReadAllText(path))!["state"]!.GetValue<string>());

    [Fact]
    public void SameCommitAndArtifact_AfterFailedStaging_ReusesTheRelease()
    {
        var (deploy, environments, _) = Build();
        var commit = Head();
        var first = CreateRelease(deploy, Artifact('a'), commit);
        Report(deploy, environments, "stage-host", healthy: false);
        Assert.Equal(DeploymentStates.Failed, Assert.Single(deploy.Deployments("demo", "stage")!).State);

        var again = CreateRelease(deploy, Artifact('a'), commit);
        Assert.Equal((first.Id, first.Version), (again.Id, again.Version));
        Assert.Single(deploy.Releases("demo")!);
        Assert.Equal([DeploymentStates.Queued, DeploymentStates.Failed],
            deploy.Deployments("demo", "stage")!.Select(item => item.State));
    }

    [Fact]
    public void PagedReads_ClampTheSliceAndFilterBeforeCounting()
    {
        var (deploy, environments, _) = Build();
        var commit = Head();
        var release = CreateRelease(deploy, Artifact('a'), commit);
        Report(deploy, environments, "stage-host", healthy: false);
        CreateRelease(deploy, Artifact('a'), commit);

        var releases = deploy.ReleasePage("demo", 0, 100)!;
        Assert.Equal((0, 50, 1), (releases.Offset, releases.Limit, releases.Total));
        Assert.Equal(release.Id, Assert.Single(releases.Items).Id);
        Assert.Empty(deploy.ReleasePage("demo", 1, 25)!.Items);

        var failed = deploy.DeploymentPage("demo", "stage", DeploymentStates.Failed, null, 0, 1)!;
        Assert.Equal(1, failed.Total);
        Assert.Equal(DeploymentStates.Failed, Assert.Single(failed.Items).State);
        Assert.Equal(2, deploy.DeploymentPage("demo", "stage", null, null, 0, 1)!.Total);
        Assert.Single(deploy.DeploymentPage("demo", "stage", null, null, 1, 1)!.Items);
        Assert.Empty(deploy.DeploymentPage("demo", "stage", null, _clock.GetUtcNow().UtcDateTime.AddMinutes(1), 0, 25)!.Items);
    }

    [Fact]
    public void Release_navigation_returns_only_the_page_containing_the_selected_release()
    {
        var (deploy, _, _) = Build();
        var firstCommit = Head();
        var first = CreateRelease(deploy, Artifact('a'), firstCommit);
        var second = CreateRelease(deploy, Artifact('b'), Commit("second"));

        var page = deploy.ReleasePageContaining("demo", first.Id, 1)!;
        Assert.Equal((1, 1, 2), (page.Offset, page.Limit, page.Total));
        Assert.Equal(first.Id, Assert.Single(page.Items).Id);
        Assert.Equal(second.Id, Assert.Single(deploy.ReleasePageContaining("demo", second.Id, 1)!.Items).Id);
        Assert.Null(deploy.ReleasePageContaining("demo", "missing", 1));
    }

    [Fact]
    public void ReleasePage_FindsTheReleaseOfAnArtifactByDigestAndDeployTime()
    {
        var (deploy, _, _) = Build();
        var first = CreateRelease(deploy, Artifact('a'), Head());
        var firstCreated = _clock.GetUtcNow().UtcDateTime;
        _clock.Advance(TimeSpan.FromMinutes(5));
        var second = CreateRelease(deploy, Artifact('b'), Commit("second"));

        var byDigest = deploy.ReleasePage("demo", 0, 1, "other.registry/app@sha256:" + new string('a', 64))!;
        Assert.Equal((1, first.Id), (byDigest.Total, Assert.Single(byDigest.Items).Id));
        Assert.Equal(second.Id, Assert.Single(deploy.ReleasePage("demo", 0, 1, Artifact('b'))!.Items).Id);
        Assert.Empty(deploy.ReleasePage("demo", 0, 1, Artifact('b'), firstCreated)!.Items);
        Assert.Empty(deploy.ReleasePage("demo", 0, 1, Artifact('c'))!.Items);
        Assert.Equal(2, deploy.ReleasePage("demo", 0, 25)!.Total);
    }

    [Fact]
    public void Release_IncludesOnlyCardsIntegratedSincePreviousRelease()
    {
        var (deploy, _, _) = Build();
        var first = Head();
        Card("DEMO-1", first);
        CreateRelease(deploy, Artifact('a'), first);
        var second = Commit("second");
        Card("DEMO-2", second);
        Card("DEMO-3", "0000000000000000000000000000000000000000", deliveryShas: [second]);
        var release = CreateRelease(deploy, Artifact('b'), second);
        Assert.Equal("2026.10.16.2", release.Version);
        Assert.Equal(["DEMO-2", "DEMO-3"], release.CardKeys);
    }

    [Fact]
    public void SquashedCommitMessage_KeepsIntegratedCardMapping()
    {
        var (deploy, _, _) = Build();
        var commit = Commit("feat(DEMO-4) improve the product");
        Card("DEMO-4", new string('0', 40));

        var release = CreateRelease(deploy, Artifact('d'), commit);

        Assert.Equal(["DEMO-4"], release.CardKeys);
        Assert.Equal(release.CardKeys, Assert.Single(deploy.Releases("demo")!).CardKeys);
    }

    [Fact]
    public void RewrittenCommitWithoutCardKey_UsesDurableIntegrationVerification()
    {
        var (deploy, _, _) = Build();
        var first = Head();
        CreateRelease(deploy, Artifact('a'), first);
        var integrated = Commit("integrated");
        Card("DEMO-5", integrated);
        // A squash from develop onto the release branch keeps the integrated tree but neither the SHA nor the key.
        var rewritten = Git("commit-tree", integrated + "^{tree}", "-p", first,
            "-m", "Improve the product after integration").Trim();
        Git("checkout", "-b", "main", rewritten);

        var release = CreateRelease(deploy, Artifact('b'), rewritten);

        Assert.Equal(["DEMO-5"], release.CardKeys);
        Assert.Equal(release.CardKeys, deploy.ReleaseDetail("demo", release.Id)!.Release.CardKeys);
    }

    [Fact]
    public void ReleaseWithoutTheIntegratedTree_DoesNotClaimEarlierVerifiedCard()
    {
        var (deploy, _, _) = Build();
        var first = Head();
        CreateRelease(deploy, Artifact('a'), first);
        Card("DEMO-7", Commit("integrated"));
        _clock.Advance(TimeSpan.FromHours(1));
        Git("checkout", "-b", "hotfix", first);
        var hotfix = Commit("hotfix");

        var release = CreateRelease(deploy, Artifact('b'), hotfix);

        Assert.Empty(release.CardKeys);
    }

    [Fact]
    public void SquashMessageNamingAReleasedCard_AddsOnlyTheNewCard()
    {
        var (deploy, _, _) = Build();
        var first = Head();
        Card("DEMO-1", first);
        CreateRelease(deploy, Artifact('a'), first);
        var squashed = Commit("Squash DEMO-1 and DEMO-2");
        Card("DEMO-2", new string('0', 40));

        var release = CreateRelease(deploy, Artifact('b'), squashed);

        Assert.Equal(["DEMO-2"], release.CardKeys);
    }

    [Fact]
    public void DelayedGateForOlderCommit_DoesNotClaimLaterVerifiedCard()
    {
        var (deploy, _, _) = Build();
        var olderCommit = Head();
        _clock.Advance(TimeSpan.FromHours(1));
        Card("DEMO-6", new string('0', 40));

        var release = CreateRelease(deploy, Artifact('a'), olderCommit);

        Assert.Empty(release.CardKeys);
    }

    [Fact]
    public void Production_WaitsForApproval_ByOwnerOrMaintainerOnly()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());

        // Production before staging succeeded breaks the lifecycle.
        var early = deploy.RequestDeployment("demo", release.Id, new("production", Approve: true), Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, early.Kind);

        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);
        Assert.Equal(DeploymentStates.AwaitingApproval, waiting.State);
        Assert.Equal(DeployStepNames.Approval, waiting.Steps[0].Name);
        Assert.Null(environments.Claim("prod-host"));

        var refused = deploy.Approve("demo", waiting.Id, Operator);
        Assert.Equal(DeployOutcomeKind.Forbidden, refused.Kind);
        Assert.Contains("Owner or Maintainer", refused.Error);
        Assert.Null(environments.Claim("prod-host"));

        var approved = deploy.Approve("demo", waiting.Id, Owner);
        Assert.Equal(DeployOutcomeKind.Ok, approved.Kind);
        Assert.Equal((DeploymentStates.Queued, "owner"), (approved.Value!.State, approved.Value.ApprovedBy));
        Assert.Equal("production-queued", environments.Read("demo")!.Promotions.Single().Status);
        Report(deploy, environments, "prod-host", healthy: true);

        var production = deploy.Status("demo")!.Single(item => item.Environment.Kind == EnvironmentKinds.Production);
        Assert.Equal(release.Id, production.CurrentRelease?.Id);
        Assert.Equal(EnvironmentHealth.Healthy, production.Health);
        Assert.Null(production.NewerRelease);
        var run = production.CurrentDeployment!;
        Assert.Equal(DeploymentStates.Succeeded, run.State);
        Assert.Equal([DeployStepNames.Approval, DeployStepNames.StartContainer, DeployStepNames.Health],
            run.Steps.Select(step => step.Name));
        Assert.All(run.Steps, step => Assert.Equal(DeploymentStates.Succeeded, step.State));
        Assert.Equal($"/api/projects/demo/deploy/deployments/{run.Id}/log?step=health", run.Steps[2].LogRef);
        var log = deploy.Log("demo", run.Id, null)!.Lines;
        Assert.Contains(log, line => line.Step == DeployStepNames.Approval && line.Message == "Approved by owner.");
        Assert.Contains(log, line => line.Step == DeployStepNames.Health && line.Message.Contains("health-ok"));
    }

    [Fact]
    public void Reject_ClosesTheWaitingRunAndThePromotion()
    {
        var (deploy, environments, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);

        Assert.Equal(DeployOutcomeKind.Forbidden, deploy.Reject("demo", waiting.Id, Operator).Kind);
        var rejected = deploy.Reject("demo", waiting.Id, Owner);
        Assert.Equal(DeploymentStates.Cancelled, rejected.Value!.State);
        Assert.Equal("rejected", environments.Read("demo")!.Promotions.Single().Status);
        Assert.Null(environments.Claim("prod-host"));
        // Read again: the closed promotion does not ask for approval twice.
        Assert.Single(deploy.Deployments("demo", "production")!);
    }

    [Fact]
    public void StagingDeployByAPerson_AfterTheAutomaticRunFailed_AsksForTheSameProductionApproval()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: false);
        Assert.Equal("failed", environments.Read("demo")!.Promotions.Single().Status);

        // The retry after the secret fix (F7): a person deploys the release to Staging again.
        var retry = deploy.RequestDeployment("demo", release.Id, new("stage"), Operator);
        Assert.Equal(DeploymentStates.Queued, retry.Value!.State);
        Report(deploy, environments, "stage-host", healthy: true);

        var promotion = environments.Read("demo")!.Promotions.Last();
        Assert.Equal(("pending", release.Id), (promotion.Status, promotion.ReleaseId));
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);
        Assert.Equal((DeploymentStates.AwaitingApproval, release.Id, DeploymentReconciler.LifecycleActor),
            (waiting.State, waiting.ReleaseId, waiting.RequestedBy));
        Assert.Contains(deploy.Audit("demo")!, entry => entry.Action == "approval-requested" && entry.DeploymentId == waiting.Id);

        Assert.Equal(DeploymentStates.Queued, deploy.Approve("demo", waiting.Id, Owner).Value!.State);
        Assert.Equal("production-queued", environments.Read("demo")!.Promotions.Last().Status);
        Report(deploy, environments, "prod-host", healthy: true);
        Assert.Equal(release.Id, deploy.Status("demo")!.Single(item => item.Environment.Id == "production").CurrentRelease?.Id);
    }

    [Fact]
    public void StagingRedeployByAPerson_ReopensAnExpiredApproval_ButNotForTheReleaseProductionRuns()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        _clock.Advance(TimeSpan.FromHours(25));
        var expired = Assert.Single(deploy.Deployments("demo", "production")!);
        Assert.Equal(DeploymentStates.Cancelled, expired.State);

        Assert.Equal(DeployOutcomeKind.Ok, deploy.Redeploy("demo", "stage", approve: false, Operator).Kind);
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = deploy.Deployments("demo", "production")!.Single(item => item.State == DeploymentStates.AwaitingApproval);
        Assert.Equal(release.Id, waiting.ReleaseId);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, Owner).Kind);
        Report(deploy, environments, "prod-host", healthy: true);

        // Production runs the release now: a Staging redeploy asks for nothing.
        var promotions = environments.Read("demo")!.Promotions.Count;
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Redeploy("demo", "stage", approve: false, Operator).Kind);
        Report(deploy, environments, "stage-host", healthy: true);
        Assert.Equal(promotions, environments.Read("demo")!.Promotions.Count);
        Assert.DoesNotContain(deploy.Deployments("demo", "production")!, item => item.State == DeploymentStates.AwaitingApproval);
    }

    [Fact]
    public void Actions_FollowTheLifecycle_AndNameEachRefusal()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        Assert.Null(deploy.Actions("demo", "unknown-release", Owner));

        // Staging runs the automatic job; Production waits for Staging.
        var queued = deploy.Actions("demo", release.Id, Operator)!;
        var stage = queued.Single(item => item.EnvironmentId == "stage");
        Assert.Equal((DeployActionKinds.Deploy, false), (stage.Action, stage.Allowed));
        Assert.Contains("already queued", stage.Reason);
        var production = queued.Single(item => item.EnvironmentId == "production");
        Assert.False(production.Allowed);
        Assert.Contains("requires a successful deployment", production.Reason);

        Report(deploy, environments, "stage-host", healthy: false);
        var cards = deploy.Actions("demo", null, Operator)!;
        Assert.Equal((true, false, release.Id), cards.Where(item => item.EnvironmentId == "stage")
            .Select(item => (item.Allowed, item.NeedsApproval, item.ReleaseId)).Single());
        Assert.Contains("requires a successful deployment", cards.Single(item => item.EnvironmentId == "production").Reason);

        Assert.Equal(DeployOutcomeKind.Ok, deploy.RequestDeployment("demo", release.Id, new("stage"), Operator).Kind);
        DeployThroughProduction(deploy, environments, release, Owner);

        // Production runs the release: a redeploy, direct for the approver, a request for everybody else.
        var forOwner = deploy.Actions("demo", null, Owner)!.Single(item => item.EnvironmentId == "production");
        Assert.Equal((DeployActionKinds.Redeploy, true, false), (forOwner.Action, forOwner.Allowed, forOwner.NeedsApproval));
        var forOperator = deploy.Actions("demo", release.Id, Operator)!.Single(item => item.EnvironmentId == "production");
        Assert.Equal((DeployActionKinds.Redeploy, true, true), (forOperator.Action, forOperator.Allowed, forOperator.NeedsApproval));
        Assert.Equal(DeploymentStates.AwaitingApproval,
            deploy.Redeploy("demo", "production", approve: false, Operator).Value!.State);
        var pending = deploy.Actions("demo", null, Owner)!.Single(item => item.EnvironmentId == "production");
        Assert.False(pending.Allowed);
        Assert.Contains("awaiting approval", pending.Reason);
    }

    [Fact]
    public void Rollback_SkipsAReleaseThatHadAProductionIncidentWhileRunning()
    {
        var (_, environments, store) = Build();
        var healthStore = new HealthCheckStore(_configuration!);
        var deploy = new DeployService(environments, store, _git!, _scanner!, _clock,
            NullLogger<DeployService>.Instance, null, health: healthStore);
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        DeployThroughProduction(deploy, environments, r1, Owner);
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("second"));
        DeployThroughProduction(deploy, environments, r2, Owner);
        // r2 passed the deploy-time health step, then failed its health check while it ran.
        _clock.Advance(TimeSpan.FromMinutes(10));
        healthStore.Save("demo", Incident("production", _clock.GetUtcNow(), "HTTP 502"));
        Assert.Equal(r1.Id, deploy.Status("demo")!.Single(item => item.Environment.Id == "production").RollbackTarget?.Release.Id);
        _clock.Advance(TimeSpan.FromMinutes(10));
        healthStore.Save("demo", new ProjectHealthState());
        var r3 = CreateRelease(deploy, Artifact('c'), Commit("third"));
        DeployThroughProduction(deploy, environments, r3, Owner);

        var target = deploy.Status("demo")!.Single(item => item.Environment.Id == "production").RollbackTarget!;
        Assert.Equal(r1.Id, target.Release.Id);
        Assert.Equal([r2.Version], target.SkippedVersions);
        Assert.Equal(ReleaseRuntimeHealthPolicy.Unknown, target.RuntimeHealth);
        // The F14 secret preflight checks the release the rollback runs, not the skipped one.
        Assert.Equal(r1.Id, deploy.SecretDemandForEnvironment("demo", "production", rollback: true)?.ReleaseId);
        var rollback = deploy.Rollback("demo", "production", approve: true, Owner);
        Assert.Equal((DeploymentStates.Queued, r1.Id), (rollback.Value!.State, rollback.Value.ReleaseId));
        Assert.Equal(Artifact('a'), environments.Claim("prod-host")!.Artifact);
    }

    [Fact]
    public void Rollback_ToTheOnlyOlderRelease_WithAnIncident_NeedsExplicitAcceptance()
    {
        var (_, environments, store) = Build();
        var healthStore = new HealthCheckStore(_configuration!);
        var deploy = new DeployService(environments, store, _git!, _scanner!, _clock,
            NullLogger<DeployService>.Instance, null, health: healthStore);
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        DeployThroughProduction(deploy, environments, r1, Owner);
        _clock.Advance(TimeSpan.FromMinutes(10));
        healthStore.Save("demo", Incident("production", _clock.GetUtcNow(), "connection refused"));
        Assert.NotNull(deploy.Status("demo"));
        healthStore.Save("demo", new ProjectHealthState());
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("second"));
        DeployThroughProduction(deploy, environments, r2, Owner);

        var target = deploy.Status("demo")!.Single(item => item.Environment.Id == "production").RollbackTarget!;
        Assert.Equal((r1.Id, ReleaseRuntimeHealthPolicy.Incident), (target.Release.Id, target.RuntimeHealth));
        Assert.Contains("connection refused", target.Incident?.Detail);
        var refused = deploy.Rollback("demo", "production", approve: true, Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, refused.Kind);
        Assert.Contains(r1.Version, refused.Error);
        // The older route no longer rolls back to it silently either.
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.RollbackEnvironment("demo", "production", Owner).Kind);
        Assert.Null(environments.Claim("prod-host"));

        var accepted = deploy.Rollback("demo", "production", approve: true, Owner, acceptIncidentTarget: true);
        Assert.Equal((DeploymentStates.Queued, r1.Id), (accepted.Value!.State, accepted.Value.ReleaseId));
    }

    private static ProjectHealthState Incident(string environmentId, DateTimeOffset startedAt, string error)
    {
        var state = new ProjectHealthState();
        state.Checks[HealthCheckStore.Key(environmentId, "http")] = new HealthCheckState
        {
            OpenIncident = new HealthIncident("incident-1", environmentId, "http", startedAt, error, 3),
        };
        return state;
    }

    [Fact]
    public void Redeploy_AndRollbackToThePreviousRelease()
    {
        var (deploy, environments, _) = Build();
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        DeployThroughProduction(deploy, environments, r1, Owner);
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("second"));
        DeployThroughProduction(deploy, environments, r2, Owner);

        // A production rollback by a non-approver waits for approval.
        var requested = deploy.Rollback("demo", "production", approve: false, Operator);
        Assert.Equal(DeploymentStates.AwaitingApproval, requested.Value!.State);
        Assert.Equal((r1.Id, DeploymentTriggers.Rollback), (requested.Value.ReleaseId, requested.Value.Trigger));
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.Rollback("demo", "production", approve: true, Owner).Kind);
        var approved = deploy.Approve("demo", requested.Value.Id, Owner);
        Assert.Equal(DeploymentStates.Queued, approved.Value!.State);
        var job = environments.Claim("prod-host")!;
        Assert.True(job.IsRollback);
        Assert.Equal(Artifact('a'), job.Artifact);
        Assert.True(environments.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok")));
        deploy.SyncAfterHostCall("demo");

        var production = deploy.Status("demo")!.Single(item => item.Environment.Id == "production");
        Assert.Equal(r1.Id, production.CurrentRelease?.Id);
        Assert.Equal(r2.Id, production.NewerRelease?.Id);
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.Rollback("demo", "production", approve: true, Owner).Kind);

        // Staging redeploys its current release without approval.
        var redeploy = deploy.Redeploy("demo", "stage", approve: false, Operator);
        Assert.Equal((DeploymentStates.Queued, r2.Id, DeploymentTriggers.Redeploy),
            (redeploy.Value!.State, redeploy.Value.ReleaseId, redeploy.Value.Trigger));
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.Redeploy("demo", "stage", approve: false, Operator).Kind);
        Assert.Equal(Artifact('b'), environments.Claim("stage-host")!.Artifact);
    }

    [Fact]
    public void Rollback_started_during_an_incident_links_its_result_to_the_card()
    {
        var (deploy, environments, store) = Build();
        var first = CreateRelease(deploy, Artifact('a'), Head());
        DeployThroughProduction(deploy, environments, first, Owner);
        var second = CreateRelease(deploy, Artifact('b'), Commit("second"));
        DeployThroughProduction(deploy, environments, second, Owner);
        var (actions, card, timeline) = OpenIncident("production");
        var linked = new DeployService(environments, store, _git!, _scanner!, _clock,
            NullLogger<DeployService>.Instance, null, incidentActions: actions);

        var rollback = linked.Rollback("demo", "production", approve: true, Owner).Value!;
        var record = store.ReadDeployments("demo").Single(item => item.Id == rollback.Id);
        Assert.Equal(("incident-production", card.Id), (record.IncidentId, record.IncidentCardId));
        var job = environments.Claim("prod-host")!;
        Assert.True(environments.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok")));
        linked.SyncAfterHostCall("demo");
        Assert.Equal("incident-production", store.ReadDeployments("demo")
            .Single(item => item.Id == rollback.Id).IncidentId);
        Assert.Contains(timeline.ReadAll(card.FolderPath), entry => entry.Summary.Contains("rollback")
            && entry.Summary.Contains("succeeded") && entry.Summary.Contains(first.Version)
            && entry.Actor == Owner.Id);
    }

    [Fact]
    public void ProductionFailureCards_ListCardsSinceTheLastHealthyRelease_AndTitleFailedRollbacks()
    {
        // F15: release 2 never reached Production, release 3 failed its health
        // check there and the automatic rollback to release 1 failed as well.
        var (_, environments, store) = Build();
        var deploy = WithFailureCards(environments, store);
        var first = Head();
        Card("DEMO-1", first);
        var r1 = CreateRelease(deploy, Artifact('a'), first);
        DeployThroughProduction(deploy, environments, r1, Owner);
        var second = Commit("second");
        Card("DEMO-2", second);
        CreateRelease(deploy, Artifact('b'), second);
        Report(deploy, environments, "stage-host", healthy: true);
        var third = Commit("third");
        Card("DEMO-3", third);
        var r3 = CreateRelease(deploy, Artifact('c'), third);
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = deploy.Deployments("demo", "production")!.First(item =>
            item.ReleaseId == r3.Id && item.State == DeploymentStates.AwaitingApproval);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, Owner).Kind);
        Report(deploy, environments, "prod-host", healthy: false, evidence: DeployEvidence.HealthFailed);
        var rollback = environments.Claim("prod-host")!;
        Assert.True(rollback.IsRollback);
        Assert.True(environments.Report("demo", rollback.Id, ReportJob(rollback, healthy: false)));
        deploy.SyncAfterHostCall("demo");

        var failures = _scanner!.ScanWatchPathRaw(_watch)
            .Where(item => item.Id.StartsWith("production-deploy-failed-", StringComparison.Ordinal))
            .ToDictionary(item => item.Id, StringComparer.Ordinal);
        Assert.Equal(2, failures.Count);
        var deployCard = failures["production-deploy-failed-" + waiting.Id];
        Assert.Equal($"Investigate Production deployment of release {r3.Version}", deployCard.Title);
        var deployPrompt = File.ReadAllText(Path.Combine(deployCard.FolderPath, "prompt.md"));
        Assert.Contains($"Last healthy release in Production: {r1.Version}", deployPrompt);
        Assert.Contains($"Cards added since {r1.Version}: DEMO-2, DEMO-3", deployPrompt);
        var rollbackCard = failures["production-deploy-failed-" + rollback.Id];
        Assert.Equal($"Rollback to release {r1.Version} failed in Production", rollbackCard.Title);
        Assert.Contains($"Failure card: `production-deploy-failed-{waiting.Id}`",
            File.ReadAllText(Path.Combine(rollbackCard.FolderPath, "prompt.md")));
    }

    [Fact]
    public void Cancel_StopsQueuedWork_AndAbortsWorkTheHostRuns()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        var staging = Assert.Single(deploy.Deployments("demo", "stage")!);
        var cancelled = deploy.Cancel("demo", staging.Id, Operator);
        Assert.Equal(DeployOutcomeKind.Ok, cancelled.Kind);
        Assert.Equal(DeploymentStates.Cancelled, cancelled.Value!.State);
        Assert.All(cancelled.Value.Steps, step => Assert.Equal(DeploymentStates.Cancelled, step.State));
        Assert.Null(environments.Claim("stage-host"));
        Assert.Equal("cancelled", environments.Read("demo")!.Promotions.Single().Status);
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.Cancel("demo", staging.Id, Operator).Kind);

        // The cancelled release can start again. Once a host claims it, a
        // cancel aborts the run and revokes the host's lease.
        Assert.Equal(release.Id, CreateRelease(deploy, Artifact('a'), release.CommitSha).Id);
        var job = environments.Claim("stage-host")!;
        Assert.Equal("stage", job.EnvironmentId);
        var running = deploy.Deployments("demo", "stage")!.First();
        Assert.Equal(DeploymentStates.Running, running.State);
        var aborted = deploy.Cancel("demo", running.Id, Operator);
        Assert.Equal(DeployOutcomeKind.Ok, aborted.Kind);
        Assert.Equal(DeploymentStates.Cancelled, aborted.Value!.State);
        Assert.False(environments.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok")));
        Assert.Contains(deploy.Log("demo", running.Id, null)!.Lines,
            line => line.Message == "Aborted by operator while deploy host stage-host was running it.");
        Assert.Equal("deployment-aborted", deploy.Audit("demo")![0].Action);
        Assert.Equal(EnvironmentHealth.Unhealthy, deploy.Status("demo")![0].Health);
    }

    [Fact]
    public void EveryChange_LeavesAnAuditEntry()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        DeployThroughProduction(deploy, environments, release, Owner);
        var waiting = deploy.Redeploy("demo", "production", approve: false, Operator).Value!;
        deploy.Cancel("demo", waiting.Id, Operator);

        var actions = deploy.Audit("demo")!.Reverse().Select(item => (item.Action, item.Actor)).ToArray();
        Assert.Equal(
            [
                ("release-created", "release-gate"),
                ("deployment-queued", "release-gate"),
                ("deployment-started", "stage-host"),
                ("deployment-succeeded", "stage-host"),
                ("approval-requested", DeploymentReconciler.LifecycleActor),
                ("deployment-approved", "owner"),
                ("deployment-started", "prod-host"),
                ("deployment-succeeded", "prod-host"),
                ("approval-requested", "operator"),
                ("deployment-cancelled", "operator"),
            ],
            actions);
    }

    [Fact]
    public void TwoReleasesWaitingForProduction_ApprovingTheNewer_SupersedesTheOlder()
    {
        var (deploy, environments, _) = Build();
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("second"));
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = deploy.Deployments("demo", "production")!;
        Assert.Equal([r2.Id, r1.Id], waiting.Select(item => item.ReleaseId));
        Assert.All(waiting, item => Assert.Equal(DeploymentStates.AwaitingApproval, item.State));

        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting[0].Id, Owner).Kind);
        var older = deploy.DeploymentById("demo", waiting[1].Id)!;
        Assert.Equal(DeploymentStates.Cancelled, older.State);
        Assert.Contains(deploy.Log("demo", older.Id, null)!.Lines,
            line => line.Message == $"Superseded by release {r2.Version} (deploy) queued by owner.");
        Assert.Contains(environments.Read("demo")!.Promotions, item => item.Artifact == Artifact('a') && item.Status == "rejected");

        // Neither the deploy route nor the AGT-3176 promotion route brings the older release back.
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.Approve("demo", older.Id, Owner).Kind);
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.DecidePromotion("demo", Artifact('a'), true, Owner).Kind);
        var queued = environments.Claim("prod-host")!;
        Assert.Equal(Artifact('b'), queued.Artifact);
        Assert.True(environments.Report("demo", queued.Id, new(queued.LeaseToken!, true, "health-ok")));
        var backwards = deploy.RequestDeployment("demo", r1.Id, new("production", Approve: true), Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, backwards.Kind);
        Assert.Contains("Use rollback", backwards.Error);
        Assert.Equal(r2.Id, deploy.Status("demo")!.Single(item => item.Environment.Id == "production").CurrentRelease?.Id);
        Assert.Null(environments.Claim("prod-host"));
    }

    [Fact]
    public void TwoReleasesWaitingForProduction_ApprovingTheOlder_HoldsTheNewerUntilItFinished()
    {
        var (deploy, environments, _) = Build();
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("second"));
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = deploy.Deployments("demo", "production")!.ToDictionary(item => item.ReleaseId, item => item.Id);

        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting[r1.Id], Owner).Kind);
        Assert.Equal(DeploymentStates.AwaitingApproval, deploy.DeploymentById("demo", waiting[r2.Id])!.State);
        var refused = deploy.Approve("demo", waiting[r2.Id], Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, refused.Kind);
        Assert.Contains("Wait until", refused.Error);
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.DecidePromotion("demo", Artifact('b'), true, Owner).Kind);

        Report(deploy, environments, "prod-host", healthy: true);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.DecidePromotion("demo", Artifact('b'), true, Owner).Kind);
        Report(deploy, environments, "prod-host", healthy: true);
        var production = deploy.Status("demo")!.Single(item => item.Environment.Id == "production");
        Assert.Equal(r2.Id, production.CurrentRelease?.Id);
        Assert.Equal([DeploymentStates.Succeeded, DeploymentStates.Succeeded],
            deploy.Deployments("demo", "production")!.Select(item => item.State));
    }

    [Fact]
    public void LostHost_FailsTheRunAfterItsClaimExpires_AndLogsEachReclaim()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        var first = environments.Claim("stage-host")!;
        deploy.SyncAfterHostCall("demo");
        var run = Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.Equal(DeploymentStates.Running, run.State);

        // Within the lease the host gets no second job; after it, the
        // restarted host claims its own job again with a new lease.
        _clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Null(environments.Claim("stage-host"));
        _clock.Advance(TimeSpan.FromMinutes(2));
        var second = environments.Claim("stage-host")!;
        deploy.SyncAfterHostCall("demo");
        Assert.Equal((first.Id, 2), (second.Id, second.Claims));
        Assert.False(environments.Report("demo", first.Id, new(first.LeaseToken!, true, "health-ok")));
        Assert.Contains(deploy.Log("demo", run.Id, null)!.Lines,
            line => line.Message == "Deploy host stage-host claimed the job again after its lease expired (claim 2).");
        Assert.Contains(deploy.Audit("demo")!, item => item.Action == "deployment-reclaimed");

        _clock.Advance(ProjectEnvironmentService.HostLostAfter);
        run = Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.Equal(DeploymentStates.Failed, run.State);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, run.FinishedAtUtc);
        Assert.Contains(deploy.Log("demo", run.Id, null)!.Lines, line => line.Message.Contains("host-lost"));
        Assert.Equal(EnvironmentHealth.Unhealthy, deploy.Status("demo")![0].Health);
        Assert.False(environments.Report("demo", second.Id, new(second.LeaseToken!, true, "health-ok")));
        Assert.Null(environments.Claim("stage-host"));
        Assert.Equal("failed", environments.Read("demo")!.Promotions.Single().Status);

        // The environment is free again: the release can start over.
        Assert.Equal(release.Id, CreateRelease(deploy, Artifact('a'), release.CommitSha).Id);
        Assert.NotEqual(first.Id, environments.Claim("stage-host")!.Id);
    }

    [Fact]
    public void FailedDeploy_WithANewerJobQueued_GetsNoAutomaticRollbackBehindIt()
    {
        var (deploy, environments, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        CreateRelease(deploy, Artifact('b'), Commit("second"));
        var r3 = CreateRelease(deploy, Artifact('c'), Commit("third"));

        Report(deploy, environments, "stage-host", healthy: false);
        var next = environments.Claim("stage-host")!;
        Assert.Equal((Artifact('c'), false), (next.Artifact, next.IsRollback));
        Assert.True(environments.Report("demo", next.Id, new(next.LeaseToken!, true, "health-ok")));
        Assert.Null(environments.Claim("stage-host"));
        Assert.Equal(r3.Id, deploy.Status("demo")![0].CurrentRelease?.Id);
    }

    [Fact]
    public void ReportAfterTheLease_RequiresAReclaimedToken()
    {
        var (deploy, environments, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());
        var job = environments.Claim("stage-host")!;
        _clock.Advance(TimeSpan.FromMinutes(8));
        var reclaimed = environments.Claim("stage-host")!;
        Assert.Equal(job.Id, reclaimed.Id);
        Assert.NotEqual(job.LeaseToken, reclaimed.LeaseToken);
        Assert.False(environments.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok")));
        Assert.True(environments.Report("demo", reclaimed.Id, new(reclaimed.LeaseToken!, true, "health-ok")));
        deploy.SyncAfterHostCall("demo");
        Assert.Equal(DeploymentStates.Succeeded, deploy.Deployments("demo", "stage")!.Single().State);
    }

    [Fact]
    public void RunningProductionDeployment_IsAbortedOnlyByAnApprover()
    {
        var (deploy, environments, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);

        // Closing the pending promotion is an approval decision.
        Assert.Equal(DeployOutcomeKind.Forbidden, deploy.Cancel("demo", waiting.Id, Operator).Kind);
        Assert.Equal("pending", environments.Read("demo")!.Promotions.Single().Status);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, Owner).Kind);
        var job = environments.Claim("prod-host")!;
        deploy.SyncAfterHostCall("demo");

        var refused = deploy.Cancel("demo", waiting.Id, Operator);
        Assert.Equal(DeployOutcomeKind.Forbidden, refused.Kind);
        Assert.Contains("Aborting a running Production deployment", refused.Error);
        var aborted = deploy.Cancel("demo", waiting.Id, Owner);
        Assert.Equal(DeploymentStates.Cancelled, aborted.Value!.State);
        Assert.False(environments.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok")));
        Assert.Equal("cancelled", environments.Read("demo")!.Promotions.Single().Status);
        Assert.Null(environments.Claim("prod-host"));
    }

    [Fact]
    public void ChangedDeclarationAfterReleaseCreation_DoesNotChangeWhatTheReleaseDeploys()
    {
        var (deploy, environments, _) = Build();
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        // The working tree changes production after the release: a new host
        // and port, first uncommitted, then committed.
        WriteProduction(host: "new-host", destination: "9090");
        Report(deploy, environments, "stage-host", healthy: true);
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("moved-production"));
        Assert.NotEqual(r1.ProcessVersion, r2.ProcessVersion);

        // r1 deploys its own declaration (port 8082) on the host production
        // declares now; the retired host never gets the job.
        var approval = deploy.Approve("demo",
            deploy.Deployments("demo", "production")!.Single(item => item.ReleaseId == r1.Id).Id, Owner);
        Assert.Equal(DeployOutcomeKind.Ok, approval.Kind);
        Assert.Null(environments.Claim("prod-host"));
        var old = environments.Claim("new-host")!;
        Assert.Equal((Artifact('a'), "8082"), (old.Artifact, old.Destination));
        Assert.Contains(deploy.Log("demo", approval.Value!.Id, null)!.Lines, line => line.Message
            == $"Release {r1.Version} declared deploy host prod-host; the environment now declares deploy host new-host, "
            + "so the run goes there with the release's declaration.");
        Assert.True(environments.Report("demo", old.Id, new(old.LeaseToken!, true, "health-ok")));
        deploy.SyncAfterHostCall("demo");

        // The newer release deploys its own snapshot.
        Report(deploy, environments, "stage-host", healthy: true);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", deploy.Deployments("demo", "production")!
            .Single(item => item.ReleaseId == r2.Id && item.State == DeploymentStates.AwaitingApproval).Id, Owner).Kind);
        var moved = environments.Claim("new-host")!;
        Assert.Equal((Artifact('b'), "9090"), (moved.Artifact, moved.Destination));
        Assert.True(environments.Report("demo", moved.Id, new(moved.LeaseToken!, true, "health-ok")));
        deploy.SyncAfterHostCall("demo");

        // A rollback repeats r1's snapshot, not the current declaration, on
        // the current host.
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Rollback("demo", "production", approve: true, Owner).Kind);
        Assert.Null(environments.Claim("prod-host"));
        var rollback = environments.Claim("new-host")!;
        Assert.Equal((Artifact('a'), "8082", true), (rollback.Artifact, rollback.Destination, rollback.IsRollback));
    }

    [Fact]
    public void ReleasesInReverseCommitOrder_NeverMoveStagingOrProductionBack()
    {
        var (deploy, environments, store) = Build();
        var a = Head();
        var middle = Commit("middle");
        var b = Commit("second");
        var rA = CreateRelease(deploy, Artifact('a'), a);
        Report(deploy, environments, "stage-host", healthy: true);
        var rB = CreateRelease(deploy, Artifact('b'), b);
        Report(deploy, environments, "stage-host", healthy: true);

        // The gate run of an ancestor commit finishes after the run of b.
        WriteReleaseEvidence(Artifact('d'), middle);
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('d'), middle));
        var late = deploy.CreateRelease("demo", Artifact('d'), middle, "release-gate");
        Assert.Equal(DeployOutcomeKind.Conflict, late.Kind);
        Assert.Contains("ancestor", late.Error);
        Assert.Equal(DeployRefusalReasons.Superseded, late.Reason);
        Assert.Equal([rA.Id, rB.Id], store.ReadReleases("demo").Select(item => item.Id));

        // Production takes the newest release, which closes the older
        // release's promotion.
        var waiting = deploy.Deployments("demo", "production")!.ToDictionary(item => item.ReleaseId, item => item.Id);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting[rB.Id], Owner).Kind);
        Report(deploy, environments, "prod-host", healthy: true);
        Assert.Contains(environments.Read("demo")!.Promotions, item => item.Artifact == Artifact('a') && item.Status == "rejected");

        // Re-posting the older release after that does not queue Staging backwards.
        var repost = deploy.CreateRelease("demo", Artifact('a'), a, "release-gate");
        Assert.Equal(DeployOutcomeKind.Conflict, repost.Kind);
        Assert.Contains("Staging runs only the newest release", repost.Error);
        Assert.Equal(DeployRefusalReasons.Superseded, repost.Reason);
        Assert.Null(environments.Claim("stage-host"));
        Assert.Equal(2, deploy.Deployments("demo", "stage")!.Count);

        // Neither does anything else move production back to the older release.
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.Approve("demo", waiting[rA.Id], Owner).Kind);
        Assert.Equal(DeployOutcomeKind.Conflict,
            deploy.RequestDeployment("demo", rA.Id, new("production", Approve: true), Owner).Kind);
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.CreateRelease("demo", Artifact('d'), middle, "release-gate").Kind);
        Assert.Null(environments.Claim("stage-host"));
        Assert.Null(environments.Claim("prod-host"));
        Assert.All(deploy.Status("demo")!, status => Assert.Equal(rB.Id, status.CurrentRelease?.Id));

        // A rebuild of the newest commit is still a release.
        Assert.Equal(b, CreateRelease(deploy, Artifact('c'), b).CommitSha);
    }

    [Fact]
    public void RollbackRoute_OnTheFirstRelease_RefusesUnverifiedArtifactFromBeforeReleases()
    {
        var (deploy, environments, _) = Build();
        var a = Head();
        // Production runs an artifact from before releases existed (AGT-3176 only).
        WriteReleaseEvidence(Artifact('a'), a);
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('a'), a));
        Assert.True(environments.QueueRelease("demo", Artifact('a'), a));
        Report(deploy, environments, "stage-host", healthy: true);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.DecidePromotion("demo", Artifact('a'), true, Owner).Kind);
        Report(deploy, environments, "prod-host", healthy: true);
        var r1 = CreateRelease(deploy, Artifact('b'), Commit("second"));
        DeployThroughProduction(deploy, environments, r1, Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.Rollback("demo", "production", approve: true, Owner).Kind);

        // Production moved hosts meanwhile; the history rollback goes to the new one.
        WriteProduction(host: "new-host", destination: "8082");
        Assert.Equal(DeployOutcomeKind.Ok, deploy.RollbackEnvironment("demo", "production", Owner).Kind);
        var busy = deploy.RollbackEnvironment("demo", "production", Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, busy.Kind);
        Assert.Contains("Wait until", busy.Error);
        Assert.Null(environments.Claim("prod-host"));
        Assert.Null(environments.Claim("new-host", requireVerifiedRelease: true));
        var refused = environments.Read("demo")!.Jobs.Last(item => item.IsRollback);
        Assert.Equal((Artifact('a'), "failed", "artifact-unverified"),
            (refused.Artifact, refused.Status, refused.Evidence));
        Assert.Null(refused.LeaseToken);
    }

    [Fact]
    public void RollbackRoute_AfterALifecycleRollbackToTheOldestRelease_IsAConflict_AndQueuesNothing()
    {
        var (deploy, environments, _) = Build();
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        DeployThroughProduction(deploy, environments, r1, Owner);
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("second"));
        DeployThroughProduction(deploy, environments, r2, Owner);
        var rollback = deploy.Rollback("demo", "production", approve: true, Owner);
        Assert.Equal((r1.Id, DeploymentStates.Queued), (rollback.Value!.ReleaseId, rollback.Value.State));
        Report(deploy, environments, "prod-host", healthy: true);
        var runs = deploy.Deployments("demo", "production")!.Count;

        // The artifact history would pick r2's artifact, the release just left.
        var refused = deploy.RollbackEnvironment("demo", "production", Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, refused.Kind);
        Assert.Contains("no previous release to roll back to", refused.Error);
        Assert.Null(environments.Claim("prod-host"));
        Assert.Equal(runs, deploy.Deployments("demo", "production")!.Count);
        var production = deploy.Status("demo")!.Single(item => item.Environment.Id == "production");
        Assert.Equal((r1.Id, r2.Id), (production.CurrentRelease?.Id, production.NewerRelease?.Id));
    }

    [Fact]
    public void Release_WhenGitCannotCompareItWithTheNewestRelease_IsRefused()
    {
        var (deploy, environments, store) = Build();
        var b = Commit("second");
        var r1 = CreateRelease(deploy, Artifact('a'), b);
        Report(deploy, environments, "stage-host", healthy: true);
        // An unrelated commit becomes the integration tip; the newest release's
        // commit object is then lost, so merge-base fails instead of answering.
        Git("checkout", "--orphan", "rewritten");
        var c = Commit("unrelated");
        Git("branch", "-f", "develop", c);
        DeleteLooseObject(b);

        WriteReleaseEvidence(Artifact('c'), c);
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('c'), c));
        var refused = deploy.CreateRelease("demo", Artifact('c'), c, "release-gate");
        Assert.Equal(DeployOutcomeKind.Conflict, refused.Kind);
        Assert.Contains("Git could not compare", refused.Error);
        // Not superseded: the release driver must stop on this refusal.
        Assert.Null(refused.Reason);
        Assert.Equal([r1.Id], store.ReadReleases("demo").Select(item => item.Id));
        Assert.Null(environments.Claim("stage-host"));
    }

    [Theory]
    [InlineData("""{"name":"Production","kind":"production"}""")]
    [InlineData("""{"id":"production","name":"Production","kind":"production","targetHostId":"prod-host","template":"container","destination":"8082","healthUrl":"https://example/health","secretRefs":"DATABASE_URL"}""")]
    [InlineData("""{"id":"production","name":"Production","kind":"production","targetHostId":"prod-host","template":"container","destination":"8082","healthUrl":"https://example/health","approval":7}""")]
    public void Release_WithAMalformedCommittedDeclaration_IsInvalid(string production)
    {
        var (deploy, environments, store) = Build();
        File.WriteAllText(Path.Combine(_repo, "docs", "deployments", "environments", "production.json"), production);
        var malformed = Commit("malformed");
        // The working tree has moved on; only the committed snapshot is malformed.
        WriteProduction(host: "prod-host", destination: "8082");

        WriteReleaseEvidence(Artifact('a'), malformed);
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('a'), malformed));
        var refused = deploy.CreateRelease("demo", Artifact('a'), malformed, "release-gate");
        Assert.Equal(DeployOutcomeKind.Invalid, refused.Kind);
        Assert.Contains("are invalid", refused.Error);
        Assert.Empty(store.ReadReleases("demo"));
    }

    [Fact]
    public void Release_WithAnUnreadableDeclaration_IsRefused_AndNoPartialSnapshotIsStored()
    {
        var (deploy, environments, store) = Build();
        // A file name git would quote without -z still reads.
        Git("mv", "docs/deployments/environments/production.json", "docs/deployments/environments/produktion-ä.json");
        var renamed = Commit("renamed");
        var r1 = CreateRelease(deploy, Artifact('a'), renamed);
        Assert.Equal(["stage", "production"], store.ReadReleaseRecords("demo").Single().Environments.Select(item => item.Id));
        Report(deploy, environments, "stage-host", healthy: true);

        File.WriteAllText(Path.Combine(_repo, "docs", "deployments", "environments", "other.json"), JsonSerializer.Serialize(new
        {
            id = "preview", name = "Preview", kind = "other", targetHostId = "preview-host", address = "https://preview",
            template = "container", destination = "8083", approval = "person",
        }));
        var broken = Commit("other-environment");
        DeleteLooseObject(Git("rev-parse", $"{broken}:docs/deployments/environments/other.json").Trim());

        WriteReleaseEvidence(Artifact('b'), broken);
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('b'), broken));
        var refused = deploy.CreateRelease("demo", Artifact('b'), broken, "release-gate");
        Assert.Equal(DeployOutcomeKind.Conflict, refused.Kind);
        Assert.Contains("could not be read completely", refused.Error);
        Assert.Equal([r1.Id], store.ReadReleases("demo").Select(item => item.Id));
        Assert.Null(environments.Claim("stage-host"));
    }

    [Fact]
    public void Approve_AfterTheDeclarationWasRemoved_IsAConflict()
    {
        var (deploy, environments, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);
        File.Delete(Path.Combine(_repo, "docs", "deployments", "environments", "production.json"));

        var refused = deploy.Approve("demo", waiting.Id, Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, refused.Kind);
        Assert.Contains("no longer declared", refused.Error);
        Assert.Null(environments.Claim("prod-host"));
    }

    [Fact]
    public void Matrix_ListsProjectsWithTheirEnvironments()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);

        var matrix = deploy.Matrix();
        Assert.Equal([EnvironmentKinds.Staging, EnvironmentKinds.Production], matrix.EnvironmentKinds);
        var row = Assert.Single(matrix.Projects);
        Assert.Equal("demo", row.ProjectId);
        Assert.Equal([release.Id, null], row.Statuses.Select(item => item.CurrentRelease?.Id));
        Assert.Equal(DeploymentStates.AwaitingApproval, row.Statuses[1].CurrentDeployment?.State);
        Assert.Equal(release.Id, row.Statuses[1].NewerRelease?.Id);
    }

    [Theory]
    [InlineData("""{"id":"production","name":"Production","kind":"production","targetHostId":"prod-host","address":"https://example","template":"container","destination":"8082","healthUrl":"https://example/health","secretRefs":"DATABASE_URL"}""")]
    [InlineData("""{"id":"production","name":"Production","kind":"production","targetHostId":"prod-host","address":"https://example","template":"container","destination":"8082","healthUrl":"https://example/health","containerPort":"8080"}""")]
    [InlineData("""{"id":"production","name":"Production","kind":"production","targetHostId":"prod-host","address":"https://example","template":"container","destination":"8082","healthUrl":"https://example/health","healthChecks":[{"id":7}]}""")]
    [InlineData("""["production"]""")]
    public void Matrix_WithAMalformedDeclaration_ReportsTheProjectInsteadOfFailing(string production)
    {
        var (deploy, _, _) = Build();
        File.WriteAllText(Path.Combine(_repo, "docs", "deployments", "environments", "production.json"), production);

        var row = Assert.Single(deploy.Matrix().Projects);
        Assert.Equal("demo", row.ProjectId);
        Assert.Empty(row.Statuses);
        Assert.Contains("production.json", row.Error);
    }

    [Fact]
    public void VariablesVersion_FollowsTheProjectYmlVariablesAtTheReleaseCommit()
    {
        var (deploy, environments, _) = Build();
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        WriteProjectYml("  - name: LOG_LEVEL\n    value: info\n");
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("variables"));
        Report(deploy, environments, "stage-host", healthy: true);
        var r3 = CreateRelease(deploy, Artifact('c'), Commit("unrelated"));
        Report(deploy, environments, "stage-host", healthy: true);
        WriteProjectYml("  - name: LOG_LEVEL\n    value: debug\n");
        var r4 = CreateRelease(deploy, Artifact('d'), Commit("debug"));

        Assert.NotEqual(r1.VariablesVersion, r2.VariablesVersion);
        Assert.Equal(r2.VariablesVersion, r3.VariablesVersion);
        Assert.NotEqual(r2.VariablesVersion, r4.VariablesVersion);
    }

    [Fact]
    public void Hosted_data_binding_survives_release_job_reload()
    {
        var (deploy, environments, _) = Build();
        WriteTenantTargets();
        var path = Path.Combine(_repo, "docs", "deployments", "environments", "stage.json");
        var declaration = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        declaration["data"] = JsonSerializer.SerializeToNode(new
        {
            database = new { secretRef = "secret://demo/stage/DATABASE_URL", environmentVariable = "DATABASE_URL" },
            volumes = new[] { new { name = "uploads", mountPath = "/app/uploads" } },
        });
        File.WriteAllText(path, declaration.ToJsonString());
        var release = CreateRelease(deploy, Artifact('a'), Commit("hosted-data-tenant"));
        var stage = environments.Claim("stage-host", requireVerifiedRelease: true);
        Assert.NotNull(stage);
        Assert.Equal(release.Id, stage.ReleaseId);
        Assert.Contains("DATABASE_URL", stage.SecretRefs);
        Assert.Equal("uploads", Assert.Single(stage.Data.Volumes).Name);
    }

    [Fact]
    public void Automatic_stage_and_approved_production_jobs_bind_release_variables()
    {
        var (deploy, environments, _) = Build();
        WriteEnvironmentSecretRefs("stage", ["provider-entry"]);
        WriteEnvironmentSecretRefs("production", ["DATABASE_URL", "provider-entry"]);
        WriteProjectYml("variables:\n  - name: DATABASE_URL\n    secret: DATABASE_URL\n    environments: [production]\n  - name: MODE\n    value: standard\n  - name: API_TOKEN\n    secret: provider-entry\n");
        var release = CreateRelease(deploy, Artifact('a'), Commit("release-variables"));
        var stage = environments.Claim("stage-host")!;
        Assert.Equal("standard", stage.ResolvedVariables["MODE"]);
        Assert.Equal("provider-entry", stage.SecretVariableRefs["API_TOKEN"]);
        Assert.Contains("provider-entry", stage.SecretRefs);
        Assert.True(environments.Report("demo", stage.Id, ReportJob(stage, healthy: true)));
        deploy.SyncAfterHostCall("demo");

        var waiting = deploy.Deployments("demo", "production")!.Single(item =>
            item.ReleaseId == release.Id && item.State == DeploymentStates.AwaitingApproval);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, Owner).Kind);
        var production = environments.Claim("prod-host")!;
        Assert.Equal("standard", production.ResolvedVariables["MODE"]);
        Assert.Equal("provider-entry", production.SecretVariableRefs["API_TOKEN"]);
        Assert.Contains("provider-entry", production.SecretRefs);
    }

    [Fact]
    public void Tenant_deployments_keep_independent_lifecycle_approval_variables_and_matrix_cells()
    {
        var (deploy, environments, _) = Build();
        WriteTenantTargets();
        WriteProjectYml("""
            tenants:
              - name: acme
                tags: [premium]
                environments: [staging, production]
              - name: beta
                tags: [standard]
                environments: [staging, production]
            variables:
              - name: DATABASE_URL
                secret: DATABASE_URL
                environments: [production]
              - name: MODE
                value: base
              - name: MODE
                value: premium
                tenantTags: [premium]
              - name: MODE
                value: acme-prod
                environments: [production]
                tenants: [acme]
              - name: API_TOKEN
                secret: ACME_TOKEN
                tenants: [acme]
            """);
        var release = CreateRelease(deploy, Artifact('a'), Commit("tenants"));
        Assert.Equal(["acme", "beta"], deploy.Tenants("demo")!.Select(item => item.Name));
        Assert.Equal(DeployOutcomeKind.Invalid, deploy.RequestDeployment("demo", release.Id,
            new DeploymentRequest("production") { Tenant = "missing" }, Owner).Kind);
        Report(deploy, environments, "stage-host", healthy: true);

        var acmeStage = deploy.RequestDeployment("demo", release.Id,
            new DeploymentRequest("stage") { Tenant = "acme" }, Operator);
        Assert.Equal(DeploymentStates.Queued, acmeStage.Value?.State);
        var acmeJob = environments.Claim("stage-host")!;
        Assert.Equal("acme", acmeJob.Tenant);
        Assert.Equal("8181", acmeJob.Destination);
        Assert.Equal("https://acme-stage.example/health", acmeJob.HealthUrl);
        Assert.Equal("/srv/apps/demo/stage/tenants/acme/compose.yml", Assert.Single(acmeJob.SshSteps).ComposeFile);
        Assert.Equal(acmeJob.HealthUrl, acmeJob.SshSteps[0].HealthUrl);
        Assert.Equal("premium", acmeJob.ResolvedVariables["MODE"]);
        Assert.Equal("ACME_TOKEN", acmeJob.SecretVariableRefs["API_TOKEN"]);
        Assert.Contains("ACME_TOKEN", acmeJob.SecretRefs);
        Assert.True(environments.Report("demo", acmeJob.Id, ReportJob(acmeJob, healthy: true)));
        deploy.SyncAfterHostCall("demo");
        var acmeProd = deploy.RequestDeployment("demo", release.Id,
            new DeploymentRequest("production") { Tenant = "acme" }, Operator);
        Assert.Equal(DeploymentStates.AwaitingApproval, acmeProd.Value?.State);
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.RequestDeployment("demo", release.Id,
            new DeploymentRequest("production") { Tenant = "beta" }, Owner).Kind);

        var betaStage = deploy.RequestDeployment("demo", release.Id,
            new DeploymentRequest("stage") { Tenant = "beta" }, Operator);
        Assert.Equal(DeploymentStates.Queued, betaStage.Value?.State);
        var betaJob = environments.Claim("stage-host")!;
        Assert.Equal("8182", betaJob.Destination);
        Assert.Equal("https://beta-stage.example/health", betaJob.HealthUrl);
        Assert.Equal("/srv/apps/demo/stage/tenants/beta/compose.yml", Assert.Single(betaJob.SshSteps).ComposeFile);
        Assert.Equal(betaJob.HealthUrl, betaJob.SshSteps[0].HealthUrl);
        Assert.Equal("base", betaJob.ResolvedVariables["MODE"]);
        Assert.DoesNotContain("API_TOKEN", betaJob.SecretVariableRefs.Keys);
        Assert.True(environments.Report("demo", betaJob.Id, ReportJob(betaJob, healthy: true)));
        deploy.SyncAfterHostCall("demo");
        var betaProd = deploy.RequestDeployment("demo", release.Id,
            new DeploymentRequest("production") { Tenant = "beta" }, Operator);
        Assert.Equal(DeploymentStates.AwaitingApproval, betaProd.Value?.State);
        Assert.Equal(DeployOutcomeKind.Forbidden, deploy.Approve("demo", acmeProd.Value!.Id, Operator).Kind);
        Assert.Equal(DeploymentStates.Queued, deploy.Approve("demo", acmeProd.Value.Id, Owner).Value?.State);
        Assert.Equal(DeploymentStates.AwaitingApproval, deploy.DeploymentById("demo", betaProd.Value!.Id)?.State);
        Assert.Equal("pending", Assert.Single(environments.Read("demo")!.Promotions).Status);
        var prodJob = environments.Claim("prod-host")!;
        Assert.Equal("8281", prodJob.Destination);
        Assert.Equal("/srv/apps/demo/production/tenants/acme/compose.yml", Assert.Single(prodJob.SshSteps).ComposeFile);
        Assert.Equal(("acme", "acme-prod"), (prodJob.Tenant, prodJob.ResolvedVariables["MODE"]));
        Assert.Null(prodJob.PreviousArtifact);
        Assert.True(environments.Report("demo", prodJob.Id, ReportJob(prodJob, healthy: true)));
        deploy.SyncAfterHostCall("demo");
        Assert.Equal(DeploymentStates.Queued, deploy.Approve("demo", betaProd.Value.Id, Owner).Value?.State);
        var betaProdJob = Assert.IsType<DeployJob>(environments.Claim("prod-host"));
        Assert.Equal("beta", betaProdJob.Tenant);
        Assert.Equal("8282", betaProdJob.Destination);
        Assert.Equal("/srv/apps/demo/production/tenants/beta/compose.yml", Assert.Single(betaProdJob.SshSteps).ComposeFile);
        Assert.Null(betaProdJob.PreviousArtifact);
        Assert.True(environments.Report("demo", betaProdJob.Id,
            ReportJob(betaProdJob, healthy: false, "health-http-failed")));
        deploy.SyncAfterHostCall("demo");
        Assert.Equal(release.Id, deploy.Status("demo", "acme")!.Single(item => item.Environment.Id == "production").CurrentRelease?.Id);
        Assert.Null(deploy.Status("demo", "beta")!.Single(item => item.Environment.Id == "production").CurrentRelease);
        Assert.Equal(EnvironmentHealth.Healthy, deploy.Status("demo", "acme")!.Single(item => item.Environment.Id == "production").Health);
        Assert.Equal(EnvironmentHealth.Unhealthy, deploy.Status("demo", "beta")!.Single(item => item.Environment.Id == "production").Health);
        Assert.Equal(4, Assert.Single(deploy.Matrix().Projects).TenantStatuses.Count);
        Assert.Equal("acme", deploy.Log("demo", acmeProd.Value.Id, null)?.Tenant);
    }

    [Fact]
    public void Tenant_deploy_without_a_committed_target_is_refused_before_queuing()
    {
        var (deploy, environments, _) = Build();
        WriteProjectYml("tenants:\n  - name: acme\n    tags: []\n    environments: [staging, production]\n");
        var release = CreateRelease(deploy, Artifact('a'), Commit("tenant-without-target"));
        Report(deploy, environments, "stage-host", healthy: true);

        var refused = deploy.RequestDeployment("demo", release.Id,
            new DeploymentRequest("stage") { Tenant = "acme" }, Operator);
        Assert.Equal(DeployOutcomeKind.Invalid, refused.Kind);
        Assert.Contains("no target", refused.Error);
        Assert.Null(environments.Claim("stage-host"));
    }

    [Fact]
    public void Release_rejects_colliding_committed_tenant_targets()
    {
        var (deploy, environments, store) = Build();
        WriteTenantTargets();
        var path = Path.Combine(_repo, "docs", "deployments", "environments", "stage.json");
        var declaration = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        declaration["tenantTargets"]!["beta"]!["destination"] = "8181";
        File.WriteAllText(path, declaration.ToJsonString());
        var invalidCommit = Commit("colliding-tenant-targets");
        WriteTenantTargets();
        WriteReleaseEvidence(Artifact('a'), invalidCommit);
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('a'), invalidCommit));

        var refused = deploy.CreateRelease("demo", Artifact('a'), invalidCommit, "release-gate");
        Assert.Equal(DeployOutcomeKind.Invalid, refused.Kind);
        Assert.Contains("Tenant destinations must be isolated", refused.Error);
        Assert.Empty(store.ReadReleases("demo"));
        Assert.Null(environments.Claim("stage-host"));
    }

    [Fact]
    public void Release_rejects_an_invalid_committed_tenant_definition_before_staging()
    {
        var (deploy, environments, store) = Build();
        WriteProjectYml("tenants:\n  - name: acme\n    tags: []\n    environments: [unknown]\n");
        var invalidCommit = Commit("invalid-tenant");
        WriteProjectYml("tenants:\n  - name: acme\n    tags: []\n    environments: [staging]\n");
        WriteReleaseEvidence(Artifact('a'), invalidCommit);
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('a'), invalidCommit));

        var refused = deploy.CreateRelease("demo", Artifact('a'), invalidCommit, "release-gate");
        Assert.Equal(DeployOutcomeKind.Invalid, refused.Kind);
        Assert.Contains("tenants[0].environments", refused.Error);
        Assert.Empty(store.ReadReleases("demo"));
        Assert.Null(environments.Claim("stage-host"));
    }

    [Fact]
    public void Release_creation_uses_committed_channel_rules_and_preserves_the_snapshot()
    {
        var (deploy, environments, store) = Build();
        WriteProjectYml("""
            lifecycles:
              standard:
                - phase: staging
                  automatic: true
                - phase: production
                  approval: [Owner]
                  requires: staging
              hotfix:
                - phase: staging
                  automatic: true
                - phase: production
                  automatic: true
                  requires: staging
            channels:
              - name: default
                lifecycle: standard
                default: true
              - name: hotfix
                lifecycle: hotfix
                branchPattern: refs/heads/hotfix/*
            variables:
              - name: DATABASE_URL
                secret: DATABASE_URL
                environments: [production]
              - name: LOG_LEVEL
                value: debug
                channels: [hotfix]
            """);
        var commit = Commit("channel-definition");
        var artifact = Artifact('a');
        WriteReleaseEvidence(artifact, commit);
        Assert.True(environments.RegisterGateArtifact("demo", artifact, commit));
        var refused = deploy.CreateRelease("demo", artifact, commit, "release-gate", branch: "refs/heads/main",
            requestedChannel: "hotfix");
        Assert.Equal(DeployOutcomeKind.Invalid, refused.Kind);
        Assert.Contains("branchPattern=refs/heads/hotfix/*", refused.Error);
        var created = deploy.CreateRelease("demo", artifact, commit, "release-gate",
            branch: "refs/heads/hotfix/urgent");
        Assert.Equal(DeployOutcomeKind.Ok, created.Kind);
        Assert.Equal("hotfix", created.Value!.Channel);
        Assert.Equal("staging", Assert.Single(store.ReadReleaseRecords("demo")).Lifecycle[1].Requires);
        Report(deploy, environments, "stage-host", healthy: true);
        Assert.Contains(deploy.Deployments("demo", "production")!, item => item.State == DeploymentStates.Queued);
    }

    [Fact]
    public void Schema_two_jobs_keep_snapshot_steps_and_automatic_rollback_uses_previous_artifact()
    {
        var (deploy, environments, _) = Build();
        WriteSshProjectYml();
        var first = CreateRelease(deploy, Artifact('a'), Commit("ssh-definition"));
        var firstJob = environments.Claim("stage-host")!;
        Assert.Equal("container", Assert.Single(firstJob.SshSteps).Step);
        Assert.True(environments.Report("demo", firstJob.Id, new(firstJob.LeaseToken!, true, "health-ok", Steps:
            [new("deploy[0]:container", true)])));
        deploy.SyncAfterHostCall("demo");

        var second = CreateRelease(deploy, Artifact('b'), Commit("new-release"));
        var secondJob = environments.Claim("stage-host")!;
        Assert.Equal(second.ArtifactDigests[0], secondJob.Artifact);
        Assert.True(environments.Report("demo", secondJob.Id, new(secondJob.LeaseToken!, false, "deploy-step-failed", Steps:
            [new("deploy[0]:container", false)])));
        deploy.SyncAfterHostCall("demo");

        var rollback = environments.Claim("stage-host")!;
        Assert.True(rollback.IsRollback);
        Assert.Equal(first.ArtifactDigests[0], rollback.Artifact);
        Assert.Equal(firstJob.SshSteps.Select(step => (step.Step, step.Target, step.ComposeFile, step.Service)),
            rollback.SshSteps.Select(step => (step.Step, step.Target, step.ComposeFile, step.Service)));
        var failed = deploy.Deployments("demo", "stage")!.First(item => item.ReleaseId == second.Id);
        Assert.Equal(DeploymentStates.Failed, failed.State);
        Assert.Equal(DeploymentStates.Failed, failed.Steps[0].State);
    }

    [Fact]
    public void Schema_two_rollback_after_a_host_move_runs_the_older_release_on_the_current_host()
    {
        // F8: the SSH target moved to the enrolled host ids after releases 1 and 2.
        var (deploy, environments, _) = Build();
        WriteSshProjectYml();
        Directory.Delete(Path.Combine(_repo, "docs", "deployments", "environments"), true);
        var r1 = CreateRelease(deploy, Artifact('a'), Commit("ssh-definition"));
        DeployThroughProduction(deploy, environments, r1, Owner);
        var yaml = Path.Combine(_repo, ".agent-studio", "project.yml");
        File.WriteAllText(yaml, File.ReadAllText(yaml)
            .Replace("target: stage-host", "target: stage-enrolled", StringComparison.Ordinal)
            .Replace("target: prod-host", "target: prod-enrolled", StringComparison.Ordinal));

        // Staging: the new release fails its health check, the automatic
        // rollback repeats release 1 on the new host.
        CreateRelease(deploy, Artifact('b'), Commit("enrolled-hosts"));
        Report(deploy, environments, "stage-enrolled", healthy: false, evidence: DeployEvidence.HealthFailed);
        Assert.Null(environments.Claim("stage-host"));
        AssertRunsOnCurrentHost(environments.Claim("stage-enrolled", requireVerifiedRelease: true),
            "stage-enrolled", Artifact('a'), "/srv/apps/demo/stage/compose.yml");
        deploy.SyncAfterHostCall("demo");
        var stageRollback = Assert.Single(deploy.Deployments("demo", "stage")!,
            item => item.Trigger == DeploymentTriggers.AutomaticRollback);
        Assert.Equal((r1.Id, DeploymentStates.Succeeded), (stageRollback.ReleaseId, stageRollback.State));
        Assert.Contains(deploy.Log("demo", stageRollback.Id, null)!.Lines, line => line.Message
            == $"Release {r1.Version} declared deploy host stage-host; the environment now declares deploy host "
            + "stage-enrolled, so the run goes there with the release's declaration.");

        // Production: release 3 passes Staging, fails health in Production and
        // rolls back to release 1, which Production last ran healthy.
        var r3 = CreateRelease(deploy, Artifact('c'), Commit("fix"));
        Report(deploy, environments, "stage-enrolled", healthy: true);
        var waiting = deploy.Deployments("demo", "production")!.Single(item =>
            item.ReleaseId == r3.Id && item.State == DeploymentStates.AwaitingApproval);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, Owner).Kind);
        Report(deploy, environments, "prod-enrolled", healthy: false, evidence: DeployEvidence.HealthFailed);
        Assert.Null(environments.Claim("prod-host"));
        AssertRunsOnCurrentHost(environments.Claim("prod-enrolled", requireVerifiedRelease: true),
            "prod-enrolled", Artifact('a'), "/srv/apps/demo/production/compose.yml");
        deploy.SyncAfterHostCall("demo");
        var productionRollback = Assert.Single(deploy.Deployments("demo", "production")!,
            item => item.Trigger == DeploymentTriggers.AutomaticRollback);
        Assert.Equal((r1.Id, DeploymentStates.Succeeded), (productionRollback.ReleaseId, productionRollback.State));
        Assert.Equal(r1.Id, deploy.Status("demo")!.Single(item => item.Environment.Id == "production").CurrentRelease?.Id);

        void AssertRunsOnCurrentHost(DeployJob? job, string host, string artifact, string composeFile)
        {
            Assert.NotNull(job);
            Assert.Equal((host, artifact, true), (job.HostId, job.Artifact, job.IsRollback));
            var step = Assert.Single(job.SshSteps);
            Assert.Equal((host, composeFile, "demo"), (step.Target, step.ComposeFile, step.Service));
            Assert.True(environments.Report("demo", job.Id, ReportJob(job, healthy: true)));
        }
    }

    [Fact]
    public void Mixed_stage_json_and_generated_production_keep_lifecycle_order()
    {
        var (_, environments, _) = Build();
        WriteSshProjectYml();
        File.Delete(Path.Combine(_repo, "docs", "deployments", "environments", "production.json"));

        var declarations = environments.Declarations("demo")!;
        Assert.Equal(["stage", "production"], declarations.Select(item => item.Id));
        Assert.All(declarations, item => Assert.Equal("ssh-v2", item.Template));
        Assert.Equal(["stage", "production"], environments.Read("demo")!.Environments
            .Select(item => item.Declaration.Id));
    }

    [Fact]
    public void Host_step_log_validates_claim_step_content_and_rate()
    {
        var (deploy, environments, store) = Build();
        WriteSshProjectYml();
        CreateRelease(deploy, Artifact('a'), Commit("ssh-definition"));
        var job = environments.Claim("stage-host")!;
        const string step = "deploy[0]:container";

        Assert.False(deploy.AppendHostStepLog("demo", job.Id, new("wrong", step, "message")));
        Assert.False(deploy.AppendHostStepLog("demo", job.Id, new(job.LeaseToken!, "health", "message")));
        Assert.False(deploy.AppendHostStepLog("demo", job.Id, new(job.LeaseToken!, step, "bad\nline")));
        Assert.False(deploy.AppendHostStepLog("demo", job.Id, new(job.LeaseToken!, step, new string('x', 513))));
        for (var i = 0; i < 30; i++)
            Assert.True(deploy.AppendHostStepLog("demo", job.Id, new(job.LeaseToken!, step, "line " + i)));
        Assert.False(deploy.AppendHostStepLog("demo", job.Id, new(job.LeaseToken!, step, "overflow")));
        Assert.Equal(30, store.ReadLog("demo", job.Id).Count(item => item.Step == step));
    }

    [Fact]
    public void Schema_two_guided_health_retry_reexecutes_the_snapshot_steps()
    {
        var (deploy, environments, _) = Build(guidedStage: true);
        WriteSshProjectYml();
        var release = CreateRelease(deploy, Artifact('a'), Commit("guided-ssh"));
        Report(deploy, environments, "stage-host", healthy: false, evidence: DeployEvidence.HealthFailed);
        var waiting = Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.Equal(DeploymentStates.WaitingForIntervention, waiting.State);

        Assert.Equal(DeployOutcomeKind.Ok,
            deploy.DecideIntervention("demo", waiting.Id, new("retry"), Owner).Kind);
        var retry = environments.Claim("stage-host")!;
        Assert.Null(retry.RetryStep);
        Assert.Equal("container", Assert.Single(retry.SshSteps).Step);
        Assert.True(environments.Report("demo", retry.Id,
            new(retry.LeaseToken!, true, DeployEvidence.HealthOk, [new("deploy[0]:container", true)])));
        deploy.SyncAfterHostCall("demo");

        var complete = Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.Equal(release.Id, complete.ReleaseId);
        Assert.Equal(DeploymentStates.Succeeded, complete.State);
        Assert.Equal(DeploymentStates.Succeeded, complete.Steps[0].State);
    }

    [Fact]
    public void Schema_two_release_refuses_current_declaration_divergence()
    {
        var (deploy, _, _) = Build();
        WriteSshProjectYml();
        var commit = Commit("ssh-definition");
        WriteProduction(host: "different-host", destination: "8082");

        var result = deploy.CreateRelease("demo", Artifact('a'), commit, "release-gate");

        Assert.Equal(DeployOutcomeKind.Invalid, result.Kind);
        Assert.Contains("diverges", result.Error);
    }

    [Fact]
    public void Schema_two_release_runs_without_legacy_json_declarations()
    {
        var (deploy, environments, _) = Build();
        WriteSshProjectYml();
        Directory.Delete(Path.Combine(_repo, "docs", "deployments", "environments"), true);
        var commit = Commit("schema-two-only");

        var release = CreateRelease(deploy, Artifact('a'), commit);
        var job = environments.Claim("stage-host");

        Assert.NotNull(release);
        Assert.Equal("stage", job?.EnvironmentId);
        Assert.Equal("container", Assert.Single(job!.SshSteps).Step);
        Assert.Equal(["stage", "production"], environments.Declarations("demo")!.Select(item => item.Id));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Routes_ServeTheSharedContract()
    {
        Build();
        WriteTenantTargets();
        WriteProjectYml("tenants:\n  - name: acme\n    tags: [premium]\n    environments: [staging, production]\n");
        Commit("tenant-definition");
        var older = Head();
        var commit = Commit("second");
        Card("DEMO-1", commit, title: "Faster page loading");
        WriteReleaseEvidence(Artifact('a'), commit);
        WriteReleaseEvidence(Artifact('b'), older);
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", Path.Combine(_root, "workspace"));
            builder.UseSetting("Deploy:ReleaseEvidenceRoot", Path.Combine(_root, "release-evidence"));
            builder.UseSetting("WatchPaths:0:Name", "demo");
            builder.UseSetting("WatchPaths:0:Path", _watch);
            builder.UseSetting("WatchPaths:0:RootPath", _repo);
            builder.UseSetting("WatchPaths:0:RepositoryPath", _repo);
            builder.UseSetting("ReviewDecisionOrchestrator:Enabled", "false");
            builder.UseSetting("Logging:BackendFile:LogDirectory", Path.Combine(_root, "logs"));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<AgentStudio.Pipeline.PostMergeRunStore>();
                services.AddSingleton(new AgentStudio.Pipeline.PostMergeRunStore(Path.Combine(_root, "post-merge")));
                services.RemoveAll<AgentStudio.Pipeline.TestQuarantineStore>();
                services.AddSingleton(new AgentStudio.Pipeline.TestQuarantineStore(Path.Combine(_root, "test-quarantines")));
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var password = $"test-{Guid.NewGuid():N}!";
        using var bootstrap = await client.PostAsJsonAsync("/api/auth/bootstrap", new
        {
            username = "local.owner", password, displayName = "Local Owner",
        });
        bootstrap.EnsureSuccessStatusCode();
        var auth = await bootstrap.Content.ReadFromJsonAsync<AuthStatusResponse>();
        client.DefaultRequestHeaders.Add("X-CSRF-Token", auth!.CsrfToken);
        Assert.True(factory.Services.GetRequiredService<ProjectEnvironmentService>()
            .RegisterGateArtifact("demo", Artifact('a'), commit));

        using var unknownChannel = await client.PostAsJsonAsync("/api/projects/demo/environments/releases",
            new ReleaseArtifactRequest(Artifact('a'), commit, Channel: "hotfix"));
        Assert.Equal(HttpStatusCode.BadRequest, unknownChannel.StatusCode);
        Assert.Contains("Channel 'hotfix' is not declared", await unknownChannel.Content.ReadAsStringAsync());

        using var created = await client.PostAsJsonAsync("/api/projects/demo/environments/releases",
            new ReleaseArtifactRequest(Artifact('a'), commit));
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        var releaseId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString();
        // An ancestor commit after a newer release is a conflict with the stored releases.
        Assert.True(factory.Services.GetRequiredService<ProjectEnvironmentService>()
            .RegisterGateArtifact("demo", Artifact('b'), older));
        using var backwards = await client.PostAsJsonAsync("/api/projects/demo/environments/releases",
            new ReleaseArtifactRequest(Artifact('b'), older));
        Assert.Equal(HttpStatusCode.Conflict, backwards.StatusCode);
        using (var refusal = JsonDocument.Parse(await backwards.Content.ReadAsStringAsync()))
        {
            Assert.Contains("ancestor", refusal.RootElement.GetProperty("error").GetString());
            Assert.Equal("superseded", refusal.RootElement.GetProperty("reason").GetString());
        }

        using var status = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/status"));
        using var tenants = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/tenants"));
        Assert.Equal("acme", tenants.RootElement[0].GetProperty("name").GetString());
        using var tenantStatus = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/status?tenant=acme"));
        Assert.Equal("acme", tenantStatus.RootElement[0].GetProperty("tenant").GetString());
        var staging = status.RootElement[0];
        Assert.Equal("staging", staging.GetProperty("environment").GetProperty("kind").GetString());
        Assert.Equal(0, staging.GetProperty("environment").GetProperty("order").GetInt32());
        Assert.Equal(JsonValueKind.Null, staging.GetProperty("currentRelease").ValueKind);
        using var releasePage = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/releases/page?offset=0&limit=1"));
        Assert.Equal(1, releasePage.RootElement.GetProperty("total").GetInt32());
        Assert.Single(releasePage.RootElement.GetProperty("items").EnumerateArray());
        using var selectedPage = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/demo/deploy/releases/{releaseId}/page?limit=1"));
        Assert.Equal(0, selectedPage.RootElement.GetProperty("offset").GetInt32());
        Assert.Equal(releaseId, selectedPage.RootElement.GetProperty("items")[0].GetProperty("id").GetString());
        Assert.Equal("default", releasePage.RootElement.GetProperty("items")[0].GetProperty("channel").GetString());
        using var runPage = JsonDocument.Parse(await client.GetStringAsync(
            "/api/projects/demo/deploy/deployments/page?environmentId=stage&state=queued&offset=0&limit=1"));
        Assert.Equal(1, runPage.RootElement.GetProperty("total").GetInt32());
        Assert.Equal("queued", runPage.RootElement.GetProperty("items")[0].GetProperty("state").GetString());
        Assert.Equal(releaseId, staging.GetProperty("newerRelease").GetProperty("id").GetString());
        Assert.Equal("unknown", staging.GetProperty("health").GetString());
        var run = staging.GetProperty("currentDeployment");
        Assert.Equal(JsonValueKind.Null, run.GetProperty("tenant").ValueKind);
        Assert.Equal("queued", run.GetProperty("state").GetString());
        foreach (var name in new[] { "id", "releaseId", "environmentId", "startedAtUtc", "finishedAtUtc", "approvedBy", "steps" })
            Assert.True(run.TryGetProperty(name, out _), name);
        Assert.True(staging.TryGetProperty("cardsSinceLastDeploy", out _));

        using var release = JsonDocument.Parse(await client.GetStringAsync($"/api/projects/demo/deploy/releases/{releaseId}"));
        foreach (var name in new[] { "id", "projectId", "version", "commitSha", "artifactDigests", "processVersion",
                     "variablesVersion", "cardKeys", "createdAtUtc", "channel" })
            Assert.True(release.RootElement.GetProperty("release").TryGetProperty(name, out _), name);

        using var notes = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/demo/deploy/releases/{releaseId}/notes"));
        Assert.Equal("Faster page loading", notes.RootElement.GetProperty("notes")[0].GetProperty("text").GetString());
        using var cards = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/cards"));
        Assert.Equal("DEMO-1", cards.RootElement[0].GetProperty("cardKey").GetString());
        Assert.Equal("not-deployed", cards.RootElement[0].GetProperty("environments")[1]
            .GetProperty("state").GetString());

        var deploymentId = run.GetProperty("id").GetString();
        using var approve = await client.PostAsync($"/api/projects/demo/deploy/deployments/{deploymentId}/approve", null);
        Assert.Equal(HttpStatusCode.Conflict, approve.StatusCode);
        using var unknown = await client.PostAsJsonAsync("/api/projects/demo/deploy/releases/missing/deployments",
            new DeploymentRequest("stage"));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var wrongTenant = await client.PostAsJsonAsync($"/api/projects/demo/deploy/releases/{releaseId}/deployments",
            new DeploymentRequest("stage") { Tenant = "missing" });
        Assert.Equal(HttpStatusCode.BadRequest, wrongTenant.StatusCode);
        using var matrix = JsonDocument.Parse(await client.GetStringAsync("/api/deploy/matrix"));
        Assert.Equal("demo", matrix.RootElement.GetProperty("projects")[0].GetProperty("projectId").GetString());
        Assert.Equal(2, matrix.RootElement.GetProperty("projects")[0].GetProperty("tenantStatuses").GetArrayLength());
        using var filteredRuns = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/deployments?tenant=acme"));
        Assert.Empty(filteredRuns.RootElement.EnumerateArray());
        using var log = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/demo/deploy/deployments/{run.GetProperty("id").GetString()}/log"));
        Assert.Contains(log.RootElement.GetProperty("lines").EnumerateArray(), line =>
            line.GetProperty("message").GetString()!.Contains("queued for Stage", StringComparison.Ordinal));

        // Production approval needs a signed-in Owner or Maintainer, also on
        // the local profile: a caller without a session, such as a coding
        // agent, is refused on the deploy and the AGT-3176 routes.
        var hosts = factory.Services.GetRequiredService<ProjectEnvironmentService>();
        var service = factory.Services.GetRequiredService<DeployService>();
        var stage = hosts.Claim("stage-host")!;
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        // F6: the artifact route checks host identity on every profile; the enrollment name maps the job's host.
        var enrollment = security.CreateEnrollment(new RunnerEnrollmentRequest("stage-host",
            [RunnerScopes.Deploy], null, null));
        var credential = security.EnrollRunner(enrollment.Code);
        using var host = factory.CreateClient();
        var artifactUrl = $"/api/deploy/jobs/demo/{stage.Id}/artifact";
        using var unauthenticatedRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl);
        unauthenticatedRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
        using var unauthenticated = await host.SendAsync(unauthenticatedRequest);
        Assert.Equal(HttpStatusCode.Forbidden, unauthenticated.StatusCode);
        using var unauthenticatedContentRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl + "?content=1");
        unauthenticatedContentRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
        using var unauthenticatedContent = await host.SendAsync(unauthenticatedContentRequest);
        Assert.Equal(HttpStatusCode.Forbidden, unauthenticatedContent.StatusCode);
        var releaseCredential = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "builder-only", [RunnerScopes.Release], null, null)).Code);
        host.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", releaseCredential.Secret);
        using var wrongScopeRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl);
        wrongScopeRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
        using var wrongScope = await host.SendAsync(wrongScopeRequest);
        Assert.Equal(HttpStatusCode.Forbidden, wrongScope.StatusCode);
        using var wrongScopeContentRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl + "?content=1");
        wrongScopeContentRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
        using var wrongScopeContent = await host.SendAsync(wrongScopeContentRequest);
        Assert.Equal(HttpStatusCode.Forbidden, wrongScopeContent.StatusCode);
        host.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", credential.Secret);
        using var withoutLease = await host.GetAsync(artifactUrl);
        Assert.Equal(HttpStatusCode.Forbidden, withoutLease.StatusCode);
        using var artifactRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl);
        artifactRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
        using var verified = await host.SendAsync(artifactRequest);
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        using (var provenance = JsonDocument.Parse(await verified.Content.ReadAsStringAsync()))
        {
            Assert.Equal("demo", provenance.RootElement.GetProperty("project").GetString());
            Assert.Equal(commit, provenance.RootElement.GetProperty("commit").GetString());
            Assert.Equal("release/test-gate", provenance.RootElement.GetProperty("gateRunId").GetString());
            Assert.Equal("container", provenance.RootElement.GetProperty("template").GetString());
            Assert.Equal(new string('a', 64), provenance.RootElement.GetProperty("digest").GetString());
        }
        Assert.Equal(releaseId, stage.ReleaseId);
        var otherCommit = Commit("reuse-digest");
        WriteReleaseEvidence(Artifact('a'), otherCommit);
        Assert.True(hosts.RegisterGateArtifact("demo", Artifact('a'), otherCommit));
        var store = factory.Services.GetRequiredService<DeployStore>();
        var original = Assert.Single(store.ReadReleaseRecords("demo"));
        Assert.True(store.AppendRelease("demo", new ReleaseRecord(
            original.Release with { Id = "ffffffffffff", CommitSha = otherCommit }, original.Environments)).Created);
        using var reusedDigestRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl);
        reusedDigestRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
        using var reusedDigest = await host.SendAsync(reusedDigestRequest);
        Assert.Equal(HttpStatusCode.OK, reusedDigest.StatusCode);
        using (var provenance = JsonDocument.Parse(await reusedDigest.Content.ReadAsStringAsync()))
            Assert.Equal(commit, provenance.RootElement.GetProperty("commit").GetString());
        File.Delete(Path.Combine(_root, "workspace", "deployments", "projects", "demo", "releases",
            "ffffffffffff.json"));
        var provenanceFile = Directory.GetFiles(Path.Combine(_root, "workspace", "release-registry", "records"),
            "*.json", SearchOption.AllDirectories).Single(file => file.Contains(commit, StringComparison.Ordinal));
        var provenanceBytes = File.ReadAllBytes(provenanceFile);
        File.Delete(provenanceFile);
        using var unverifiedRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl);
        unverifiedRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
        using var unverified = await host.SendAsync(unverifiedRequest);
        Assert.Equal(HttpStatusCode.Forbidden, unverified.StatusCode);
        File.WriteAllBytes(provenanceFile, provenanceBytes);
        File.Move(provenanceFile, provenanceFile + ".backup");
        Directory.CreateDirectory(provenanceFile);
        try
        {
            using var retryRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl);
            retryRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
            using var retry = await host.SendAsync(retryRequest);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, retry.StatusCode);
            Assert.Equal("claimed", hosts.Read("demo")!.Jobs.Single(item => item.Id == stage.Id).Status);
        }
        finally
        {
            Directory.Delete(provenanceFile);
            File.Move(provenanceFile + ".backup", provenanceFile);
        }
        Assert.True(hosts.Report("demo", stage.Id, ReportJob(stage, healthy: true)));
        service.SyncAfterHostCall("demo");
        var production = Assert.Single(service.Deployments("demo", "production")!);
        using var agent = factory.CreateClient();
        agent.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        using var refused = await agent.PostAsync($"/api/projects/demo/deploy/deployments/{production.Id}/approve", null);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Contains("Sign in again to approve", await refused.Content.ReadAsStringAsync());
        var sessionCookie = Assert.Single(bootstrap.Headers.GetValues("Set-Cookie"), cookie =>
            cookie.StartsWith(AccessSecurityStore.InsecureSessionCookieName + "=", StringComparison.Ordinal)).Split(';')[0];
        using var missingProof = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var missingProofRequest = new HttpRequestMessage(HttpMethod.Post,
            $"/api/projects/demo/deploy/deployments/{production.Id}/approve");
        missingProofRequest.Headers.Add("X-Client-Id", "local-default");
        missingProofRequest.Headers.Add("Cookie", sessionCookie);
        using var proofRefusal = await missingProof.SendAsync(missingProofRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, proofRefusal.StatusCode);
        Assert.Contains("Sign in again to approve", await proofRefusal.Content.ReadAsStringAsync());
        using var refusedPromotion = await agent.PostAsJsonAsync("/api/projects/demo/environments/promotions/approve",
            new PromotionDecisionRequest(Artifact('a')));
        Assert.Equal(HttpStatusCode.Forbidden, refusedPromotion.StatusCode);
        // F14: the approval names the unbound DATABASE_URL and is refused until the approver confirms it.
        using var unbound = await client.PostAsJsonAsync($"/api/projects/demo/deploy/deployments/{production.Id}/approve",
            new DeploymentApprovalRequest(GuidedFailure: true));
        Assert.Equal(HttpStatusCode.Conflict, unbound.StatusCode);
        using (var gap = JsonDocument.Parse(await unbound.Content.ReadAsStringAsync()))
        {
            Assert.Equal(DeploySecretReadiness.MissingReason, gap.RootElement.GetProperty("reason").GetString());
            Assert.Equal("DATABASE_URL", gap.RootElement.GetProperty("missing")[0].GetProperty("name").GetString());
        }
        Assert.Equal(DeploymentStates.AwaitingApproval, service.DeploymentById("demo", production.Id)!.State);
        using (var readiness = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/secret-readiness")))
            Assert.Contains(readiness.RootElement.GetProperty("environments").EnumerateArray(), item =>
                item.GetProperty("environmentId").GetString() == "production" && !item.GetProperty("ready").GetBoolean());
        using var approved = await client.PostAsJsonAsync($"/api/projects/demo/deploy/deployments/{production.Id}/approve",
            new DeploymentApprovalRequest(GuidedFailure: true, ConfirmMissingSecrets: true));
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.Equal(auth.User!.Id, service.DeploymentById("demo", production.Id)!.ApprovedBy);
        var productionJob = hosts.Claim("prod-host")!;
        Assert.True(hosts.Report("demo", productionJob.Id,
            new(productionJob.LeaseToken!, false, DeployEvidence.HealthFailed)));
        service.SyncAfterHostCall("demo");
        Assert.Equal(DeploymentStates.WaitingForIntervention, service.DeploymentById("demo", production.Id)!.State);
        using var unauthorizedIntervention = await agent.PostAsJsonAsync(
            $"/api/projects/demo/deploy/deployments/{production.Id}/intervention",
            new InterventionDecisionRequest("skip", "Optional health check"));
        Assert.Equal(HttpStatusCode.Forbidden, unauthorizedIntervention.StatusCode);
        using var aborted = await client.PostAsJsonAsync(
            $"/api/projects/demo/deploy/deployments/{production.Id}/intervention",
            new InterventionDecisionRequest("abort", "Health check failed"));
        Assert.Equal(HttpStatusCode.OK, aborted.StatusCode);
        Assert.Contains(service.Audit("demo")!, entry => entry.Action == "intervention-abort"
            && entry.Actor == auth.User.Id);
        service.SyncAfterHostCall("demo");
        var failures = factory.Services.GetRequiredService<TaskScannerService>().ScanAllJobsRaw()
            .Where(item => item.Id == "production-deploy-failed-" + production.Id).ToArray();
        var failure = Assert.Single(failures);
        Assert.Equal("bug", failure.TaskType);
        Assert.Contains(releaseId!, File.ReadAllText(Path.Combine(failure.FolderPath, "prompt.md")));
    }

    [Theory]
    [InlineData("networked")]
    [InlineData("local")]
    [Trait("Category", "MachineBound")]
    public async Task ArtifactRoute_RequiresDeployCredentialAndReturnsDigest(string profile)
    {
        Build();
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", Path.Combine(_root, "workspace"));
            builder.UseSetting("Deploy:ReleaseEvidenceRoot", Path.Combine(_root, "release-evidence"));
            builder.UseSetting("WatchPaths:0:Name", "demo");
            builder.UseSetting("WatchPaths:0:Path", _watch);
            builder.UseSetting("WatchPaths:0:RootPath", _repo);
            builder.UseSetting("WatchPaths:0:RepositoryPath", _repo);
            builder.UseSetting("Security:Profile", profile);
            builder.UseSetting("AllowedHosts", "studio.test");
            builder.UseSetting("Logging:BackendFile:LogDirectory", Path.Combine(_root, "logs"));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<AgentStudio.Pipeline.PostMergeRunStore>();
                services.AddSingleton(new AgentStudio.Pipeline.PostMergeRunStore(Path.Combine(_root, "post-merge")));
                services.RemoveAll<AgentStudio.Pipeline.TestQuarantineStore>();
                services.AddSingleton(new AgentStudio.Pipeline.TestQuarantineStore(Path.Combine(_root, "test-quarantines")));
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test") });
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var deployCredential = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "stage-deploy", [RunnerScopes.Deploy], null, null)).Code);
        var releaseCredential = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "builder-only", [RunnerScopes.Release], null, null)).Code);
        var stagePath = Path.Combine(_repo, "docs", "deployments", "environments", "stage.json");
        var declaration = JsonNode.Parse(File.ReadAllText(stagePath))!;
        declaration["targetHostId"] = deployCredential.Runner.Id;
        File.WriteAllText(stagePath, declaration.ToJsonString());
        var commit = Commit("networked-deploy-host");
        WriteReleaseEvidence(Artifact('a'), commit);
        var environments = factory.Services.GetRequiredService<ProjectEnvironmentService>();
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('a'), commit));
        var created = factory.Services.GetRequiredService<DeployService>()
            .CreateRelease("demo", Artifact('a'), commit, "release-gate");
        Assert.Equal(DeployOutcomeKind.Ok, created.Kind);
        var job = environments.Claim(deployCredential.Runner.Id, requireVerifiedRelease: true)!;
        var url = $"/api/deploy/jobs/demo/{job.Id}/artifact";

        using var missingRequest = new HttpRequestMessage(HttpMethod.Get, url);
        missingRequest.Headers.Add("X-Deploy-Lease", job.LeaseToken);
        using var missing = await client.SendAsync(missingRequest);
        Assert.Equal(profile == "networked" ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden,
            missing.StatusCode);

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", releaseCredential.Secret);
        using var wrongScopeRequest = new HttpRequestMessage(HttpMethod.Get, url);
        wrongScopeRequest.Headers.Add("X-Deploy-Lease", job.LeaseToken);
        using var wrongScope = await client.SendAsync(wrongScopeRequest);
        Assert.Equal(HttpStatusCode.Forbidden, wrongScope.StatusCode);

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", deployCredential.Secret);
        using var validRequest = new HttpRequestMessage(HttpMethod.Get, url);
        validRequest.Headers.Add("X-Deploy-Lease", job.LeaseToken);
        using var valid = await client.SendAsync(validRequest);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        using var provenance = JsonDocument.Parse(await valid.Content.ReadAsStringAsync());
        Assert.Equal(new string('a', 64), provenance.RootElement.GetProperty("digest").GetString());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task NetworkedArtifactRoute_RequiresDeployCredentialAndReturnsDigest()
    {
        Build();
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", Path.Combine(_root, "workspace"));
            builder.UseSetting("Deploy:ReleaseEvidenceRoot", Path.Combine(_root, "release-evidence"));
            builder.UseSetting("WatchPaths:0:Name", "demo");
            builder.UseSetting("WatchPaths:0:Path", _watch);
            builder.UseSetting("WatchPaths:0:RootPath", _repo);
            builder.UseSetting("WatchPaths:0:RepositoryPath", _repo);
            builder.UseSetting("Security:Profile", "networked");
            builder.UseSetting("AllowedHosts", "studio.test");
            builder.UseSetting("Logging:BackendFile:LogDirectory", Path.Combine(_root, "logs"));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<AgentStudio.Pipeline.PostMergeRunStore>();
                services.AddSingleton(new AgentStudio.Pipeline.PostMergeRunStore(Path.Combine(_root, "post-merge")));
                services.RemoveAll<AgentStudio.Pipeline.TestQuarantineStore>();
                services.AddSingleton(new AgentStudio.Pipeline.TestQuarantineStore(Path.Combine(_root, "test-quarantines")));
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test") });
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var deployCredential = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "stage-deploy", [RunnerScopes.Deploy], null, null)).Code);
        var releaseCredential = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "builder-only", [RunnerScopes.Release], null, null)).Code);
        var stagePath = Path.Combine(_repo, "docs", "deployments", "environments", "stage.json");
        var declaration = JsonNode.Parse(File.ReadAllText(stagePath))!;
        declaration["targetHostId"] = deployCredential.Runner.Id;
        File.WriteAllText(stagePath, declaration.ToJsonString());
        var commit = Commit("networked-deploy-host");
        WriteReleaseEvidence(Artifact('a'), commit);
        var environments = factory.Services.GetRequiredService<ProjectEnvironmentService>();
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('a'), commit));
        var created = factory.Services.GetRequiredService<DeployService>()
            .CreateRelease("demo", Artifact('a'), commit, "release-gate");
        Assert.True(created.Kind == DeployOutcomeKind.Ok, created.Error);
        var job = environments.Claim(deployCredential.Runner.Id, requireVerifiedRelease: true)!;
        var url = $"/api/deploy/jobs/demo/{job.Id}/artifact";

        using var missingRequest = new HttpRequestMessage(HttpMethod.Get, url);
        missingRequest.Headers.Add("X-Deploy-Lease", job.LeaseToken);
        using var missing = await client.SendAsync(missingRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", releaseCredential.Secret);
        using var wrongScopeRequest = new HttpRequestMessage(HttpMethod.Get, url);
        wrongScopeRequest.Headers.Add("X-Deploy-Lease", job.LeaseToken);
        using var wrongScope = await client.SendAsync(wrongScopeRequest);
        Assert.Equal(HttpStatusCode.Forbidden, wrongScope.StatusCode);

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", deployCredential.Secret);
        using var validRequest = new HttpRequestMessage(HttpMethod.Get, url);
        validRequest.Headers.Add("X-Deploy-Lease", job.LeaseToken);
        using var valid = await client.SendAsync(validRequest);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        using var provenance = JsonDocument.Parse(await valid.Content.ReadAsStringAsync());
        Assert.Equal(new string('a', 64), provenance.RootElement.GetProperty("digest").GetString());
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    [Trait("Category", "MachineBound")]
    public async Task PromotionRoute_DecidesOnlyThePendingRegistryDigest(string action)
    {
        Build();
        var artifact = Artifact('a');
        var commit = Head();
        WriteReleaseEvidence(artifact, commit);
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", Path.Combine(_root, "workspace"));
            builder.UseSetting("Deploy:ReleaseEvidenceRoot", Path.Combine(_root, "release-evidence"));
            builder.UseSetting("WatchPaths:0:Name", "demo");
            builder.UseSetting("WatchPaths:0:Path", _watch);
            builder.UseSetting("WatchPaths:0:RootPath", _repo);
            builder.UseSetting("WatchPaths:0:RepositoryPath", _repo);
            builder.UseSetting("ReviewDecisionOrchestrator:Enabled", "false");
            builder.UseSetting("Logging:BackendFile:LogDirectory", Path.Combine(_root, "logs"));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<AgentStudio.Pipeline.PostMergeRunStore>();
                services.AddSingleton(new AgentStudio.Pipeline.PostMergeRunStore(Path.Combine(_root, "post-merge")));
                services.RemoveAll<AgentStudio.Pipeline.TestQuarantineStore>();
                services.AddSingleton(new AgentStudio.Pipeline.TestQuarantineStore(Path.Combine(_root, "test-quarantines")));
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        using var bootstrap = await client.PostAsJsonAsync("/api/auth/bootstrap", new
        {
            username = "local.owner", password = $"test-{Guid.NewGuid():N}!", displayName = "Local Owner",
        });
        bootstrap.EnsureSuccessStatusCode();
        var auth = await bootstrap.Content.ReadFromJsonAsync<AuthStatusResponse>();
        client.DefaultRequestHeaders.Add("X-CSRF-Token", auth!.CsrfToken);

        var hosts = factory.Services.GetRequiredService<ProjectEnvironmentService>();
        var deploy = factory.Services.GetRequiredService<DeployService>();
        Assert.True(hosts.RegisterGateArtifact("demo", artifact, commit));
        using var release = await client.PostAsJsonAsync("/api/projects/demo/environments/releases",
            new ReleaseArtifactRequest(artifact, commit));
        Assert.Equal(HttpStatusCode.Accepted, release.StatusCode);
        var stage = hosts.Claim("stage-host")!;
        Assert.True(hosts.Report("demo", stage.Id, new(stage.LeaseToken!, true, "health-ok")));
        deploy.SyncAfterHostCall("demo");
        Assert.Equal("pending", Assert.Single(hosts.Read("demo")!.Promotions).Status);

        var route = $"/api/projects/demo/environments/promotions/{action}";
        using var wrong = await client.PostAsJsonAsync(route, new PromotionDecisionRequest(Artifact('b')));
        Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        Assert.Equal("pending", Assert.Single(hosts.Read("demo")!.Promotions).Status);

        if (action == "approve")
        {
            // F14: Production declares DATABASE_URL and nothing binds it.
            using var unbound = await client.PostAsJsonAsync(route, new PromotionDecisionRequest(artifact));
            Assert.Equal(HttpStatusCode.Conflict, unbound.StatusCode);
            Assert.Contains("DATABASE_URL", await unbound.Content.ReadAsStringAsync());
            Assert.Equal("pending", Assert.Single(hosts.Read("demo")!.Promotions).Status);
        }
        using var decision = await client.PostAsJsonAsync(route,
            new PromotionDecisionRequest(artifact, ConfirmMissingSecrets: true));
        Assert.Equal(HttpStatusCode.OK, decision.StatusCode);
        Assert.Equal(action == "approve" ? "production-queued" : "rejected",
            Assert.Single(hosts.Read("demo")!.Promotions).Status);
        var production = hosts.Claim("prod-host");
        if (action == "approve") Assert.Equal(artifact, production!.Artifact);
        else Assert.Null(production);
    }

    [Fact]
    public async Task Secret_readiness_lists_unbound_secrets_per_environment_before_a_run_is_queued()
    {
        // F14: the gap was only found when a host claimed the job.
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        var (bindings, provider) = SecretBindings(environments);
        var readiness = new DeploySecretReadiness(deploy, bindings);

        var before = (await readiness.ReadAsync("demo", release.Id))!;
        Assert.True(before.Environments.Single(item => item.EnvironmentId == "stage").Ready);
        var production = before.Environments.Single(item => item.EnvironmentId == "production");
        Assert.False(production.Ready);
        Assert.True(production.RequiresApproval);
        Assert.Equal(release.Id, production.ReleaseId);
        var missing = Assert.Single(production.Missing);
        Assert.Equal(("DATABASE_URL", "not-bound", true), (missing.Name, missing.Reason, missing.Bindable));
        Assert.Equal("secret://demo/production/DATABASE_URL", missing.Reference);
        // Without a release id the newest release answers, as on the environment cards.
        Assert.Equal(production.Missing, (await readiness.ReadAsync("demo", null))!.Environments
            .Single(item => item.EnvironmentId == "production").Missing);
        Assert.Null(await readiness.ReadAsync("demo", "missing"));

        bindings.Bind("demo", "production", "DATABASE_URL", missing.Reference, "human:owner", "owner");
        var stored = Assert.Single((await readiness.ReadAsync("demo", release.Id))!.Environments
            .Single(item => item.EnvironmentId == "production").Missing);
        Assert.Equal(("not-found", false), (stored.Reason, stored.Bindable));
        await provider.PutAsync(SecretScope.ForEnvironment("demo", "production"), "DATABASE_URL",
            "runtime-" + Guid.NewGuid().ToString("N"), SecretActor.Human("owner"));
        Assert.All((await readiness.ReadAsync("demo", release.Id))!.Environments, item => Assert.True(item.Ready));
    }

    [Fact]
    public async Task Production_approval_with_missing_secret_bindings_is_refused_with_names_unless_confirmed()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        var (bindings, _) = SecretBindings(environments);
        var readiness = new DeploySecretReadiness(deploy, bindings);
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = deploy.Deployments("demo", "production")!.Single(item =>
            item.ReleaseId == release.Id && item.State == DeploymentStates.AwaitingApproval);
        var demand = deploy.SecretDemandForRun("demo", waiting.Id);
        Assert.Equal(["DATABASE_URL"], demand!.Names);

        var calls = 0;
        IResult Approve(IReadOnlyList<string> missing)
        {
            calls++;
            var outcome = deploy.Approve("demo", waiting.Id, Owner, confirmedMissingSecrets: missing);
            Assert.Equal(DeployOutcomeKind.Ok, outcome.Kind);
            return Results.Ok();
        }

        var refused = await DeployEndpoints.WithSecretPreflight(readiness, "demo", demand, confirmed: false, Approve,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsAssignableFrom<IStatusCodeHttpResult>(refused).StatusCode);
        var body = JsonSerializer.Serialize(Assert.IsAssignableFrom<IValueHttpResult>(refused).Value);
        Assert.Contains(DeploySecretReadiness.MissingReason, body);
        Assert.Contains("DATABASE_URL", body);
        Assert.Equal(0, calls);
        Assert.Equal(DeploymentStates.AwaitingApproval, deploy.DeploymentById("demo", waiting.Id)!.State);

        var confirmed = await DeployEndpoints.WithSecretPreflight(readiness, "demo", demand, confirmed: true, Approve,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(confirmed).StatusCode);
        Assert.Equal(1, calls);
        Assert.Contains(deploy.Audit("demo")!, entry => entry.Action == "deployment-approved"
            && entry.Detail.Contains("missing secret binding(s): DATABASE_URL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Secret_preflight_lets_a_bound_production_approval_and_a_stage_run_through()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        var (bindings, provider) = SecretBindings(environments);
        var readiness = new DeploySecretReadiness(deploy, bindings);
        Assert.Empty(await readiness.ApprovalGapAsync("demo", deploy.SecretDemandFor("demo", release.Id, "stage")));
        bindings.Bind("demo", "production", "DATABASE_URL", "secret://demo/DATABASE_URL", "human:owner", "owner");
        await provider.PutAsync(SecretScope.ForProject("demo"), "DATABASE_URL", "runtime-" + Guid.NewGuid().ToString("N"),
            SecretActor.Human("owner"));
        Assert.Empty(await readiness.ApprovalGapAsync("demo", deploy.SecretDemandFor("demo", release.Id, "production")));
    }

    private (ProjectSecretBindings Bindings, SecretProvider Provider) SecretBindings(ProjectEnvironmentService environments)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
            ["Secrets:KeyFile"] = Path.Combine(_root, "keys", "secrets.kek"),
        }).Build();
        var provider = new SecretProvider(
            new BuiltInSecretStore(config, new ConfiguredKeyEncryptionKeySource(config, _ => null, _ => { })),
            new SecretAuditLog(config), new SecretValueScrubber(_clock), _clock, NullLogger<SecretProvider>.Instance);
        return (new ProjectSecretBindings(config, provider, environments, _clock), provider);
    }

    private void DeployThroughProduction(DeployService deploy, ProjectEnvironmentService environments,
        Release release, DeployActor approver)
    {
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = deploy.Deployments("demo", "production")!.First(item =>
            item.ReleaseId == release.Id && item.State == DeploymentStates.AwaitingApproval);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, approver).Kind);
        Report(deploy, environments, "prod-host", healthy: true);
    }

    private void Report(DeployService deploy, ProjectEnvironmentService environments, string host, bool healthy,
        string? evidence = null)
    {
        var job = environments.Claim(host)!;
        deploy.SyncAfterHostCall("demo");
        _clock.Advance(TimeSpan.FromMinutes(1));
        var steps = job.SshSteps.Select((step, index) =>
            new DeployStepResult($"deploy[{index}]:{step.Step}", healthy))
            .Take(healthy ? job.SshSteps.Count : 1).ToArray();
        Assert.True(environments.Report("demo", job.Id,
            new(job.LeaseToken!, healthy, evidence ?? (healthy ? "health-ok" : "deploy-step-failed"), Steps: steps)));
        deploy.SyncAfterHostCall("demo");
        _clock.Advance(TimeSpan.FromMinutes(1));
    }

    private static DeployReportRequest ReportJob(DeployJob job, bool healthy, string? evidence = null)
    {
        var steps = job.SshSteps.Select((step, index) =>
            new DeployStepResult($"deploy[{index}]:{step.Step}", healthy))
            .Take(healthy ? job.SshSteps.Count : 1).ToArray();
        return new(job.LeaseToken!, healthy, evidence ?? (healthy ? "health-ok" : "deploy-step-failed"), steps);
    }

    private DeployService WithTaskServerAttribution(ProjectEnvironmentService environments, DeployStore store,
        Func<HttpRequestMessage, HttpContent> answer)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Board:TaskServer:BaseUrl"] = "http://task-server.test/",
            [AgentStudio.Tasks.TaskArtifactsSourceSetting.SectionKey] = AgentStudio.Tasks.TaskArtifactsSourceSetting.TaskServer,
        }).Build();
        var client = new AgentStudio.Tasks.TaskServerBoardClient(new StubTaskServerClientFactory(answer), config);
        var attribution = new ReleaseCardAttributionSource(_scanner!, new AgentStudio.Tasks.TaskArtifactsSourceSettings(config), client);
        return new DeployService(environments, store, _git!, _scanner!, _clock, NullLogger<DeployService>.Instance, null, attribution);
    }

    private DeployService WithFailureCards(ProjectEnvironmentService environments, DeployStore store)
    {
        var mutations = new AgentStudio.Tasks.TaskMutationService(_scanner!,
            new AgentStudio.Clients.ClientIdentityStore(_configuration!, NullLogger<AgentStudio.Clients.ClientIdentityStore>.Instance),
            new AgentStudio.Registry.ProjectRegistry(_configuration!, NullLogger<AgentStudio.Registry.ProjectRegistry>.Instance),
            new AgentStudio.Tasks.TaskChangeNotifier(NullLogger<AgentStudio.Tasks.TaskChangeNotifier>.Instance),
            NullLogger<AgentStudio.Tasks.TaskMutationService>.Instance);
        return new DeployService(environments, store, _git!, _scanner!, _clock, NullLogger<DeployService>.Instance,
            mutations);
    }

    private sealed class StubTaskServerClientFactory(Func<HttpRequestMessage, HttpContent> answer) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
            => new(new Handler(answer)) { BaseAddress = new Uri("http://task-server.test/") };

        private sealed class Handler(Func<HttpRequestMessage, HttpContent> answer) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = answer(request) });
        }
    }

    private Release CreateRelease(DeployService deploy, string artifact, string commit)
    {
        WriteReleaseEvidence(artifact, commit);
        Assert.True(_environments!.RegisterGateArtifact("demo", artifact, commit));
        var outcome = deploy.CreateRelease("demo", artifact, commit, "release-gate");
        Assert.True(outcome.Kind == DeployOutcomeKind.Ok, outcome.Error);
        _clock.Advance(TimeSpan.FromMinutes(1));
        return outcome.Value!;
    }

    private static string Artifact(char fill) => "registry.example/app@sha256:" + new string(fill, 64);

    private void StripPersistedReleaseIds()
    {
        var path = Path.Combine(_root, "workspace", "deployments", "demo.json");
        var state = JsonNode.Parse(File.ReadAllText(path))!;
        foreach (var job in state["jobs"]!.AsArray()) job!.AsObject().Remove("releaseId");
        File.WriteAllText(path, state.ToJsonString());
    }

    private ProjectEnvironmentService RestartEnvironments()
        => new(_configuration!, _scanner!, _git!, _settings!, _clock,
            new ReleaseArtifactRegistry(_configuration!), new DeployStore(_configuration!));

    private void Card(string key, string sha, IReadOnlyList<string>? deliveryShas = null, string? title = null,
        string lane = "6-completed")
    {
        var folder = Path.Combine(_watch, lane, key.ToLowerInvariant());
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key.ToLowerInvariant(), key, title = title ?? "Card " + key, state = lane, agent = "claude",
            createdAt = _clock.GetUtcNow(),
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "fixture");
        IntegrationVerificationStore.Write(folder, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified, Sha = sha, IntegrationBranch = "develop",
            DeliveryShas = [.. deliveryShas ?? []], RecordedAtUtc = _clock.GetUtcNow(),
        });
    }

    private void WriteReleaseEvidence(string artifact, string commit)
    {
        var directory = Path.Combine(_root, "release-evidence", commit);
        Directory.CreateDirectory(directory);
        var archive = Encoding.UTF8.GetBytes("gate-built-release-for-" + commit);
        File.WriteAllBytes(Path.Combine(directory, "release.tar.gz"), archive);
        var digest = Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant();
        File.WriteAllText(Path.Combine(directory, "release.sha256"), digest + "\n");
        File.WriteAllText(Path.Combine(directory, "full-gate.log"), "PROMOTION_FULL_GATE=passed\n");
        File.WriteAllText(Path.Combine(directory, "promotion-record.json"), JsonSerializer.Serialize(new
        {
            status = "promoted", gate = "passed", gateRunId = "release/test-gate", candidateSha = commit, atomicPush = true,
            releasePackage = new { status = "written", sha256 = digest },
        }));
        File.WriteAllText(Path.Combine(directory, "deploy-artifact.json"), JsonSerializer.Serialize(new
        {
            project = "demo", commit, artifact, sourceSha256 = digest,
        }));
    }

    private (DeployService Deploy, ProjectEnvironmentService Environments, DeployStore Store) Build(
        bool guidedStage = false, bool guidedProduction = false)
    {
        _repo = Path.Combine(_root, "repo");
        _watch = Path.Combine(_root, "workspace", "projects", "demo");
        Directory.CreateDirectory(_watch);
        // Built once per test process and clock reading; each test starts from
        // a copy (AGT-3419).
        var now = _clock.GetUtcNow();
        GitRepositoryTemplate.CopyTo($"deploy-service:{guidedStage}:{guidedProduction}:{now:O}", _repo,
            repo => SeedRepository(repo, now, guidedStage, guidedProduction));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
            ["Deploy:ReleaseEvidenceRoot"] = Path.Combine(_root, "release-evidence"),
            ["WatchPaths:0:Name"] = "demo", ["WatchPaths:0:Path"] = _watch,
            ["WatchPaths:0:RootPath"] = _repo, ["WatchPaths:0:RepositoryPath"] = _repo,
        }).Build();
        _configuration = config;
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        (_configuration, _scanner, _git, _settings) = (config, scanner, git, settings);
        var environments = new ProjectEnvironmentService(config, scanner, git, settings, _clock);
        var store = new DeployStore(config);
        _environments = environments;
        return (new DeployService(environments, store, git, scanner, _clock, NullLogger<DeployService>.Instance, null),
            environments, store);
    }

    private RunbookService Runbooks(ProjectEnvironmentService environments, DeployStore store,
        IncidentActions? actions = null, RunbookVerifier? verifier = null, IUserDisplayNames? names = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
            ["WatchPaths:0:Name"] = "demo", ["WatchPaths:0:Path"] = _watch,
            ["WatchPaths:0:RootPath"] = _repo, ["WatchPaths:0:RepositoryPath"] = _repo,
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        return new RunbookService(environments, store, git, settings, _clock,
            NullLogger<RunbookService>.Instance, actions, verifier, names);
    }

    private RunbookVerifier Verifier(ProjectEnvironmentService environments, IHealthCheckProbe probe)
        => new(environments, probe, _clock, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Runbooks:VerifyAttempts"] = "2", ["Runbooks:VerifyIntervalSeconds"] = "0" })
            .Build());

    private sealed class ScriptedProbe(params HealthSample[] samples) : IHealthCheckProbe
    {
        private readonly Queue<HealthSample> _samples = new(samples);
        public List<HealthCheckDefinition> Probed { get; } = [];

        public Task<HealthSample> ProbeAsync(HealthCheckDefinition check, CancellationToken cancellationToken)
        {
            lock (_samples)
            {
                Probed.Add(check);
                return Task.FromResult(_samples.Count > 1 ? _samples.Dequeue() : _samples.Peek());
            }
        }
    }

    private sealed class Directory_(IReadOnlyDictionary<string, string> names) : IUserDisplayNames
    {
        public string? DisplayNameOf(string userId) => names.GetValueOrDefault(userId);
    }

    private (IncidentActions Actions, TaskInfo Card, TimelineLog Timeline) OpenIncident(string environmentId)
    {
        var config = _configuration!;
        var scanner = _scanner!;
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var mutations = new TaskMutationService(scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance, timeline: timeline);
        var cardId = mutations.CreateJob(new CreateTaskRequest { Id = "health-" + environmentId,
            Title = "Health incident", PromptMarkdown = "Environment is failing.", WatchPath = _watch,
            TargetState = TaskStates.Backlog, TaskType = TaskTypes.Bug, RequiresIntegration = false });
        var card = scanner.FindJob(cardId!, _watch)!;
        var health = new HealthCheckStore(config);
        var state = health.Load("demo");
        state.Environments[environmentId] = new EnvironmentHealthState
        {
            OpenIncident = new EnvironmentIncident("incident-" + environmentId, environmentId,
                environmentId, _clock.GetUtcNow(), CardId: cardId),
        };
        health.Save("demo", state);
        return (new IncidentActions(health, scanner, timeline, _clock), card, timeline);
    }

    private DeployService Reopen()
    {
        var config = _configuration!;
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        (_configuration, _scanner, _git, _settings) = (config, scanner, git, settings);
        var environments = new ProjectEnvironmentService(config, scanner, git, settings, _clock);
        return new DeployService(environments, new DeployStore(config), git, scanner, _clock,
            NullLogger<DeployService>.Instance, null);
    }

    private static void SeedRepository(string repo, DateTimeOffset now, bool guidedStage, bool guidedProduction)
    {
        Git(repo, now, "init", "-b", "develop");
        Git(repo, now, "config", "user.email", "test@example.com");
        Git(repo, now, "config", "user.name", "Test User");
        var declarations = Path.Combine(repo, "docs", "deployments", "environments");
        Directory.CreateDirectory(declarations);
        File.WriteAllText(Path.Combine(declarations, "stage.json"), JsonSerializer.Serialize(new
        {
            id = "stage", name = "Stage", kind = "stage", targetHostId = "stage-host",
            address = "https://stage.example", template = "container", destination = "8081",
            healthUrl = "https://stage.example/health", approval = "person", secretRefs = Array.Empty<string>(),
            guidedFailure = guidedStage,
        }));
        WriteProduction(repo, host: "prod-host", destination: "8082", guidedFailure: guidedProduction);
        Commit(repo, now, "initial");
    }

    private void WriteProduction(string host, string destination, bool guidedFailure = false)
        => WriteProduction(_repo, host, destination, guidedFailure);

    private static void WriteProduction(string repo, string host, string destination, bool guidedFailure)
        => File.WriteAllText(Path.Combine(repo, "docs", "deployments", "environments", "production.json"),
            JsonSerializer.Serialize(new
            {
                id = "production", name = "Production", kind = "production", targetHostId = host,
                address = "https://example", template = "container", destination,
                healthUrl = "https://example/health", approval = "person", secretRefs = new[] { "DATABASE_URL" },
                guidedFailure, interventionTimeoutMinutes = 23,
            }));

    private void WriteTenantTargets()
    {
        foreach (var (environment, acmePort, betaPort) in new[]
                 { ("stage", "8181", "8182"), ("production", "8281", "8282") })
        {
            var path = Path.Combine(_repo, "docs", "deployments", "environments", environment + ".json");
            var declaration = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            declaration["tenantTargets"] = JsonSerializer.SerializeToNode(new
            {
                acme = new { destination = acmePort, healthUrl = $"https://acme-{environment}.example/health" },
                beta = new { destination = betaPort, healthUrl = $"https://beta-{environment}.example/health" },
            });
            File.WriteAllText(path, declaration.ToJsonString());
        }
    }

    private const string TelemetryEnvironments =
        "environments:\n  - name: staging\n    telemetry: true\n  - name: production\n    protected: true\n    telemetry: true\n";

    [Fact]
    public async Task Telemetry_environment_claim_mints_a_scoped_ingest_token_the_deploy_host_may_resolve()
    {
        var (deploy, environments, _) = Build();
        WriteProjectYml(TelemetryEnvironments);
        var release = CreateRelease(deploy, Artifact('a'), Commit("telemetry"));
        var stage = environments.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.Equal(new DeployJobTelemetry(DeployTelemetryVocabulary.SecretName, "http/protobuf"), stage.Telemetry);
        Assert.DoesNotContain(DeployTelemetryVocabulary.SecretName, stage.SecretRefs);
        // The persisted telemetry matches the release snapshot, so the claimed job stays verifiable.
        Assert.NotNull(environments.FindClaimedJobVerification("demo", stage.Id, stage.LeaseToken!, requireVerifiedRelease: true).Job);

        var config = new ConfigurationBuilder().AddConfiguration(_configuration!)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Secrets:KeyFile"] = Path.Combine(_root, "keys", "secrets.kek") })
            .Build();
        var provider = new AgentStudio.Secrets.SecretProvider(new AgentStudio.Secrets.BuiltInSecretStore(config,
                new AgentStudio.Secrets.ConfiguredKeyEncryptionKeySource(config, _ => null, _ => { })),
            new AgentStudio.Secrets.SecretAuditLog(config), new AgentStudio.Secrets.SecretValueScrubber(_clock), _clock,
            NullLogger<AgentStudio.Secrets.SecretProvider>.Instance);
        var bindings = new AgentStudio.Secrets.ProjectSecretBindings(config, provider, environments, _clock);
        var tokens = new FakeIngestTokens(_clock);
        var telemetry = new AgentStudio.Telemetry.DeployTelemetryCredentials(tokens, bindings, provider,
            new AgentStudio.Telemetry.TelemetryOptions(), _clock, NullLogger<AgentStudio.Telemetry.DeployTelemetryCredentials>.Instance);

        var result = await ProjectOperatorDashboardEndpoints.CompleteClaimAsync(stage, _ => { }, bindings, CancellationToken.None,
            (job, ct) => telemetry.PrepareClaimAsync(job, "https://studio.test/api/telemetry/otlp", ct));
        var returned = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.Ok<DeployJob>>(result).Value!;

        Assert.Empty(returned.MissingSecretRefs!);
        Assert.Equal("secret://demo/stage/" + DeployTelemetryVocabulary.SecretName,
            returned.SecretBindings![DeployTelemetryVocabulary.SecretName]);
        Assert.Equal("https://studio.test/api/telemetry/otlp", returned.Telemetry!.Endpoint);
        Assert.Equal($"deployment.environment.name=stage,agent_studio.release.id={Uri.EscapeDataString(release.Id)}",
            returned.Telemetry.ResourceAttributes);
        var minted = Assert.Single(tokens.Tokens);
        Assert.Equal(("demo", "stage", AgentStudio.Telemetry.DeployTelemetryCredentials.CreatedBy), (minted.Project, minted.Environment, minted.CreatedBy));
        Assert.Equal(AgentStudio.Security.TelemetrySignals.All, minted.Signals);

        // The deploy host resolves the token under its lease, and only for this job's environment.
        var leases = new AgentStudio.Secrets.SecretWorkloadLeases(environments, null!, _scanner!, bindings,
            new AccessSecurityStore(config, NullLogger<AccessSecurityStore>.Instance));
        var lease = leases.FindClaimedDeployJob("demo", stage.Id, stage.LeaseToken!)!;
        Assert.Contains(DeployTelemetryVocabulary.SecretName, lease.SecretRefs);
        Assert.Equal("secret://demo/stage/" + DeployTelemetryVocabulary.SecretName, lease.SecretBindings![DeployTelemetryVocabulary.SecretName]);
        var issued = await provider.GetForWorkloadAsync(
            AgentStudio.Secrets.SecretReference.Parse(lease.SecretBindings[DeployTelemetryVocabulary.SecretName]),
            new AgentStudio.Secrets.SecretWorkload(AgentStudio.Secrets.SecretWorkload.DeployJob, "stage-host", "demo", "stage",
                lease.SecretRefs, lease.SecretBindings), "deploy:stage");
        Assert.Equal(tokens.Secrets[minted.Id], issued.Value);

        // A second claim keeps the token; revoking it mints a new one and keeps only that one live.
        await telemetry.EnsureAsync("demo", "stage", CancellationToken.None);
        Assert.Single(tokens.Tokens);
        tokens.Revoke("demo", "stage", minted.Id);
        await telemetry.EnsureAsync("demo", "stage", CancellationToken.None);
        Assert.Equal(2, tokens.Tokens.Count);
        Assert.Single(tokens.Tokens, item => item.RevokedAt is null);
    }

    [Fact]
    public void Automatic_rollback_returns_to_the_telemetry_of_the_release_it_restores()
    {
        var (deploy, environments, _) = Build();
        WriteProjectYml(TelemetryEnvironments);
        CreateRelease(deploy, Artifact('a'), Commit("with-telemetry"));
        var healthy = environments.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.True(environments.Report("demo", healthy.Id, ReportJob(healthy, healthy: true), requireVerifiedRelease: true));
        deploy.SyncAfterHostCall("demo");

        WriteSshProjectYml();
        CreateRelease(deploy, Artifact('b'), Commit("without-telemetry"));
        var failed = environments.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.Null(failed.Telemetry);
        var advancing = new ProjectEnvironmentService(_configuration!, _scanner!, _git!, _settings!,
            new AdvancingTimeProvider(_clock, TimeSpan.FromSeconds(1)),
            new ReleaseArtifactRegistry(_configuration!), new DeployStore(_configuration!));
        Assert.True(advancing.Report("demo", failed.Id, ReportJob(failed, healthy: false), requireVerifiedRelease: true));

        var rollback = environments.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.True(rollback.IsRollback);
        Assert.Equal(healthy.Telemetry, rollback.Telemetry);
    }

    [Fact]
    public void Telemetry_environment_refuses_a_declared_otlp_variable()
    {
        var (_, environments, _) = Build();
        WriteProjectYml(TelemetryEnvironments + "variables:\n  - name: OTEL_EXPORTER_OTLP_ENDPOINT\n    value: https://elsewhere.example\n");
        var files = environments.DeclarationFiles("demo")!;
        Assert.All(files, file => Assert.Contains("OTEL_EXPORTER_OTLP_ENDPOINT", file.Error));
    }

    [Fact]
    public void Environment_without_telemetry_queues_jobs_without_it()
    {
        var (deploy, environments, _) = Build();
        WriteSshProjectYml();
        CreateRelease(deploy, Artifact('a'), Commit("no-telemetry"));
        Assert.Null(environments.Claim("stage-host")!.Telemetry);
    }

    private sealed class FakeIngestTokens(TimeProvider clock) : AgentStudio.Telemetry.ITelemetryIngestCredentials
    {
        public List<TelemetryIngestToken> Tokens { get; } = [];
        public Dictionary<string, string> Secrets { get; } = [];

        public TelemetryIngestPrincipal? Authenticate(string? bearer) => null;

        public (TelemetryIngestToken Token, string Secret) Create(string project, string environment, string? name,
            IReadOnlyList<string>? signals, DateTime? expiresAt, string? createdBy)
        {
            var token = new TelemetryIngestToken
            {
                Id = Guid.NewGuid().ToString("N"), Name = name ?? "otlp", Project = project, Environment = environment,
                Signals = [.. signals ?? []], SecretHash = "hash", CreatedAt = clock.GetUtcNow().UtcDateTime, CreatedBy = createdBy,
            };
            Tokens.Add(token);
            // Built at runtime: no credential-shaped literal in source.
            Secrets[token.Id] = string.Join(".", "otl", token.Id, Guid.NewGuid().ToString("N"));
            return (token, Secrets[token.Id]);
        }

        public IReadOnlyList<TelemetryIngestToken> List(string project, string environment)
            => Tokens.Where(item => item.Project == project && item.Environment == environment).ToArray();

        public bool Revoke(string project, string environment, string tokenId)
        {
            var index = Tokens.FindIndex(item => item.Id == tokenId);
            if (index < 0) return false;
            Tokens[index] = Tokens[index] with { RevokedAt = clock.GetUtcNow().UtcDateTime };
            return true;
        }
    }

    private void WriteEnvironmentSecretRefs(string environment, IReadOnlyList<string> secretRefs)
    {
        var path = Path.Combine(_repo, "docs", "deployments", "environments", environment + ".json");
        var declaration = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        declaration["secretRefs"] = JsonSerializer.SerializeToNode(secretRefs);
        File.WriteAllText(path, declaration.ToJsonString());
    }

    private string Head() => Git("rev-parse", "HEAD").Trim();

    private void WriteProjectYml(string sections)
    {
        Directory.CreateDirectory(Path.Combine(_repo, ".agent-studio"));
        var yaml = """
            schemaVersion: 2
            stack: [node]
            toolVersions:
            commands:
              prepare: .agent-studio/prepare
              build: [npm run build]
              test: [npm test]
              lint: []
            testSuites:
            cachePaths: []
            capabilities: [git]
            environment:
            project:
              id: demo
            artifacts:
              - name: app
                type: container
                dockerfile: Dockerfile
            deploy:
              - step: container
                artifact: app
                target: stage-host
                composeFile: /srv/apps/demo/stage/compose.yml
                service: demo
                healthUrl: https://stage.example/health
                healthTimeoutSeconds: 60
                environments: [staging]
              - step: container
                artifact: app
                target: prod-host
                composeFile: /srv/apps/demo/production/compose.yml
                service: demo
                healthUrl: https://example/health
                healthTimeoutSeconds: 60
                environments: [production]
            variables:
              - name: DATABASE_URL
                secret: DATABASE_URL
                environments: [production]
            """;
        if (sections.Split('\n').Any(line => line == "variables:"))
            yaml = yaml[..yaml.LastIndexOf("\nvariables:", StringComparison.Ordinal)];
        File.WriteAllText(Path.Combine(_repo, ".agent-studio", "project.yml"), yaml + "\n" + sections);
        if (sections.StartsWith("runbooks:", StringComparison.Ordinal))
        {
            var scriptRoot = Directory.CreateDirectory(Path.Combine(_repo, "deploy", "runbooks")).FullName;
            foreach (var line in sections.Split('\n').Where(line => line.StartsWith("    steps: [", StringComparison.Ordinal)))
            {
                foreach (var step in line["    steps: [".Length..^1].Split(',', StringSplitOptions.TrimEntries))
                    File.WriteAllText(Path.Combine(scriptRoot, step + ".sh"), RunbookFixture);
            }
        }
    }

    private void WriteSshProjectYml() => WriteProjectYml(string.Empty);

    // Git for Windows writes loose objects read-only, so File.Delete alone throws there.
    private void DeleteLooseObject(string sha)
    {
        var path = Path.Combine(_repo, ".git", "objects", sha[..2], sha[2..]);
        File.SetAttributes(path, FileAttributes.Normal);
        File.Delete(path);
    }

    private string Commit(string name)
    {
        Commit(_repo, _clock.GetUtcNow(), name);
        return Head();
    }

    private static void Commit(string repo, DateTimeOffset now, string name)
    {
        File.WriteAllText(Path.Combine(repo, name), name);
        Git(repo, now, "add", ".");
        Git(repo, now, "commit", "-m", name);
    }

    private string Git(params string[] arguments) => Git(_repo, _clock.GetUtcNow(), arguments);

    private static string Git(string repo, DateTimeOffset now, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = repo,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        if (arguments.Length > 0 && arguments[0] == "commit")
        {
            var when = now.ToString("yyyy-MM-ddTHH:mm:sszzz",
                System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["GIT_AUTHOR_DATE"] = when;
            start.Environment["GIT_COMMITTER_DATE"] = when;
        }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output;
    }
}
