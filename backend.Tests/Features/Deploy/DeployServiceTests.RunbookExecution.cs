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

public sealed partial class DeployServiceTests
{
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
}
