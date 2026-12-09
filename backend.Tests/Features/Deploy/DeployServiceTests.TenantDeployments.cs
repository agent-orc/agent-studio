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
}
