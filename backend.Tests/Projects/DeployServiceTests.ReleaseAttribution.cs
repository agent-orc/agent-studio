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
}
