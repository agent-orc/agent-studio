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
}
