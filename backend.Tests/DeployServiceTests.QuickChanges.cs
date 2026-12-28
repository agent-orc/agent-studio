using System.Net;
using System.Net.Http.Json;
using AgentStudio.Deploy;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5568: a Production release never removes a quick change that is live there.</summary>
public sealed partial class DeployServiceTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_missing_quick_change_refuses_the_Production_release_with_409_and_the_card_keys()
    {
        var (deploy, environments, store) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);
        LiveInProduction(store, "DEMO-7");
        LiveInProduction(store, "DEMO-8");
        LiveInProduction(store, "DEMO-9", QuickMarkTargets.Beta);

        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", Path.Combine(_root, "workspace"));
            builder.UseSetting("WatchPaths:0:Name", "demo");
            builder.UseSetting("WatchPaths:0:Path", _watch);
            builder.UseSetting("WatchPaths:0:RootPath", _repo);
            builder.UseSetting("WatchPaths:0:RepositoryPath", _repo);
            builder.UseSetting("Logging:BackendFile:LogDirectory", Path.Combine(_root, "logs"));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
            });
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        using var answer = await client.PostAsJsonAsync($"/api/projects/demo/deploy/releases/{release.Id}/deployments",
            new DeploymentRequest("production", Approve: false));
        var body = await answer.Content.ReadAsStringAsync();
        Assert.True(answer.StatusCode == HttpStatusCode.Conflict, $"{answer.StatusCode}: {body}");
        Assert.Contains("DEMO-7, DEMO-8.", body, StringComparison.Ordinal);
        Assert.DoesNotContain("DEMO-9", body, StringComparison.Ordinal);

        // An approval that was requested before the quick change went live is refused too.
        var refused = deploy.Approve("demo", waiting.Id, Owner);
        Assert.Equal((DeployOutcomeKind.Conflict, DeployRefusalReasons.QuickChangeMissing), (refused.Kind, refused.Reason));
        Assert.Null(environments.Claim("prod-host"));
        var action = Assert.Single(deploy.Actions("demo", release.Id, Owner)!, item => item.EnvironmentId == "production");
        Assert.False(action.Allowed);
        Assert.Contains("DEMO-7", action.Reason, StringComparison.Ordinal);

        foreach (var change in store.ReadQuickChanges("demo"))
            store.SaveQuickChange(change with { State = QuickChangeStates.TakenBack });
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, Owner).Kind);
    }

    [Fact]
    public void A_rollback_of_Production_is_accepted_although_a_quick_change_is_missing()
    {
        var (deploy, environments, store) = Build();
        var first = CreateRelease(deploy, Artifact('a'), Head());
        DeployThroughProduction(deploy, environments, first, Owner);
        var second = CreateRelease(deploy, Artifact('b'), Commit("second"));
        DeployThroughProduction(deploy, environments, second, Owner);
        LiveInProduction(store, "DEMO-7");

        Assert.Equal(DeployRefusalReasons.QuickChangeMissing, deploy.Redeploy("demo", "production", true, Owner).Reason);
        var rollback = deploy.Rollback("demo", "production", true, Owner);

        Assert.True(rollback.Kind == DeployOutcomeKind.Ok, rollback.Error);
        Assert.Equal((first.Id, DeploymentTriggers.Rollback), (rollback.Value!.ReleaseId, rollback.Value.Trigger));
    }

    /// <summary>A live quick change whose commit no release contains.</summary>
    private void LiveInProduction(DeployStore store, string key, string target = QuickMarkTargets.Master)
    {
        var start = Head();
        Git("checkout", "-q", "--detach");
        var commit = Commit("quick-" + key.ToLowerInvariant());
        Git("checkout", "-q", "-");
        store.SaveQuickChange(new("demo", key, target, commit, commit, start, QuickChangeStates.Live, null,
            [new(QuickChangeStates.Live, _clock.GetUtcNow().UtcDateTime)]));
    }
}
