using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Runtime;
using AgentStudio.Registry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class StudioReleasesServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "studio-release-service-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));
    private string Repo => Path.Combine(_root, "repo");
    private string Watch => Path.Combine(_root, "cards");

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remembers_deployment_occurrences_with_or_without_reports_and_enriches_waiting_cards(bool reports)
    {
        Directory.CreateDirectory(Repo);
        Directory.CreateDirectory(Watch);
        Git("init", "-qb", "develop");
        Git("config", "user.name", "Fixture");
        Git("config", "user.email", "fixture@example.invalid");
        Git("config", "commit.gpgsign", "false");
        var baseline = Commit("baseline");
        Directory.CreateDirectory(Path.Combine(Repo, "frontend"));
        File.WriteAllText(Path.Combine(Repo, "frontend", "view.html"), "<main></main>");
        Git("add", "frontend");
        var delivery = Commit("fix");
        var folder = Path.Combine(Watch, "6-completed", "fix");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new {
            id = "fix", key = "DEMO-1", title = "Original card title", taskType = "bug", state = "6-completed",
            createdAt = _clock.GetUtcNow(), agent = "codex",
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "fixture");
        IntegrationVerificationStore.Write(folder, new IntegrationVerificationRecord {
            State = IntegrationVerificationStates.Verified, Sha = delivery, IntegrationBranch = "develop",
            DeliveryShas = [delivery],
            RecordedAtUtc = _clock.GetUtcNow().AddHours(-9),
        });
        var legacy = Path.Combine(Watch, "6-completed", "legacy");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "task.json"), JsonSerializer.Serialize(new {
            id = "legacy", key = "DEMO-2", title = "Older delivery with a later verification",
            state = "6-completed", createdAt = _clock.GetUtcNow(), agent = "codex",
        }));
        File.WriteAllText(Path.Combine(legacy, "prompt.md"), "fixture");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["TaskRepository"] = Path.Combine(_root, "state"), ["InstanceDeploy:SourceProject"] = "demo",
            ["WatchPaths:0:Name"] = "demo", ["WatchPaths:0:Path"] = Watch,
            ["WatchPaths:0:RootPath"] = Repo, ["WatchPaths:0:RepositoryPath"] = Repo,
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        settings.SetIntegrationBranch("demo", "develop");
        var projects = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var registered = projects.EnsureProjectForStorage(Watch, "demo", "WS-001");
        var attribution = new ReleaseCardAttributionSource(scanner);
        var store = new InstanceDeployStore(config);
        var instance = new InstanceDeployService(store, git, scanner, attribution, config, _clock,
            NullLogger<InstanceDeployService>.Instance, settings);
        StudioReleasesService Service(string running) => new(instance, store, attribution, scanner, git, settings,
            Identity(running), config, _clock, projects);
        var first = Service(baseline);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(first);
        builder.Services.AddSingleton(projects);
        await using var app = builder.Build();
        app.MapStudioReleasesEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();

        config["InstanceDeploy:SourceProject"] = null;
        var discovering = await ReleaseSnapshot(client, "warming");
        Assert.Contains("discovery", discovering.GetProperty("detail").GetString());
        config["InstanceDeploy:SourceProject"] = "demo";
        var warming = await ReleaseSnapshot(client, "warming");
        Assert.Empty(warming.GetProperty("pending").EnumerateArray());
        Assert.Empty(warming.GetProperty("releases").EnumerateArray());

        first.Refresh();
        var complete = await ReleaseSnapshot(client, "complete");
        Assert.Single(complete.GetProperty("pending").EnumerateArray());
        Assert.Single(complete.GetProperty("releases").EnumerateArray());

        first.Unavailable("fixture unavailable");
        var unavailable = await ReleaseSnapshot(client, "unavailable");
        Assert.Equal("fixture unavailable", unavailable.GetProperty("detail").GetString());
        Assert.Empty(unavailable.GetProperty("pending").EnumerateArray());
        Assert.Empty(unavailable.GetProperty("releases").EnumerateArray());
        Assert.Empty(first.View!.CardStates);

        first.Refresh();
        var recovered = await ReleaseSnapshot(client, "complete");
        Assert.Single(recovered.GetProperty("pending").EnumerateArray());
        Assert.Single(recovered.GetProperty("releases").EnumerateArray());

        IntegrationVerificationStore.Write(legacy, new IntegrationVerificationRecord {
            State = IntegrationVerificationStates.Verified, Sha = delivery, IntegrationBranch = "develop",
            RecordedAtUtc = _clock.GetUtcNow().AddHours(-1),
        });
        first.Refresh();
        var partial = await ReleaseSnapshot(client, "partial");
        Assert.Single(partial.GetProperty("pending").EnumerateArray());
        Assert.Single(partial.GetProperty("releases").EnumerateArray());
        var waiting = Assert.Single(first.View!.Pending);
        Assert.Equal(delivery, first.View.Tip);
        var dashboardCard = Assert.Single(first.View.Waiting);
        Assert.Equal(["Interface only"], dashboardCard.Flags);
        Assert.Equal("Original card title", waiting.Title);
        Assert.Equal("bug", waiting.Type);
        Assert.Equal(_clock.GetUtcNow().AddHours(-9).UtcDateTime, waiting.IntegratedAtUtc);
        Assert.Equal("unknown", first.View.CardStates["DEMO-2"].State);
        Assert.True(Assert.Single(first.View.Releases).Observed);
        Assert.Empty(store.Read().Releases);
        // The older bootstrap used build time. A real observation is stronger time evidence.
        store.Save(new InstanceDeployState { Releases = [new InstanceRelease {
            Id = "baseline", Version = "1.0.0", CommitSha = baseline,
            CreatedAtUtc = _clock.GetUtcNow().AddHours(-3).UtcDateTime,
            LiveSinceUtc = _clock.GetUtcNow().AddHours(-3).UtcDateTime, FromVersionRoute = true,
        }] });
        first.Refresh();
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, Assert.Single(first.View!.Releases).AtUtc);

        _clock.Advance(TimeSpan.FromHours(1));
        var nextProcess = Service(delivery);
        nextProcess.Refresh();
        Assert.Equal(2, nextProcess.View!.Releases.Count);
        Assert.Empty(nextProcess.View.Pending);
        Assert.Equal("DEMO-1", Assert.Single(nextProcess.View.Releases[1].Cards).Key);
        Assert.Equal("live", nextProcess.View.CardStates["DEMO-1"].State);
        Assert.Equal("live", nextProcess.View.CardStates["DEMO-2"].State);
        Assert.Equal("live", nextProcess.Card("demo", "DEMO-1")!.State);
        Assert.Equal("live", nextProcess.Card(registered.Id, "DEMO-1")?.State);
        Assert.Null(nextProcess.Card("another-project", "DEMO-1"));
        nextProcess.Refresh();
        Assert.Equal(2, nextProcess.View.Releases.Count);
        if (reports)
        {
            store.Save(new InstanceDeployState { Releases = [
                Report("a-first", baseline, -1), Report("b-first", delivery, 0),
            ] });
            nextProcess.Refresh();
            Assert.Equal(2, nextProcess.View.Releases.Count);
        }
        _clock.Advance(TimeSpan.FromHours(1));
        var restarted = Service(delivery);
        restarted.Refresh();
        Assert.Equal(2, restarted.View!.Releases.Count);
        _clock.Advance(TimeSpan.FromHours(1));
        if (reports)
        {
            var state = store.Read();
            store.Save(state with { Releases = [.. state.Releases, Report("a-rollback", baseline, 0)] });
        }
        var rollback = Service(baseline);
        rollback.Refresh();
        Assert.Equal(3, rollback.View!.Releases.Count);
        Assert.Same(rollback.View.Releases[2], Assert.Single(rollback.View.Releases, row => row.Running));
        Assert.Equal("integrated-not-live", rollback.Card("demo", "DEMO-1")!.State);
        Assert.Equal("DEMO-1", Assert.Single(rollback.View.Pending).Key);
        var rollbackTime = rollback.View.Releases[2].AtUtc;
        _clock.Advance(TimeSpan.FromHours(1));
        var rollbackRestart = Service(baseline);
        rollbackRestart.Refresh();
        Assert.Equal(3, rollbackRestart.View!.Releases.Count);
        Assert.Equal(rollbackTime, rollbackRestart.View.Releases[2].AtUtc);
        _clock.Advance(TimeSpan.FromHours(1));
        if (reports)
        {
            var state = store.Read();
            store.Save(state with { Releases = [.. state.Releases, Report("b-return", delivery, 0)] });
        }
        var returned = Service(delivery);
        returned.Refresh();
        Assert.Equal(4, returned.View!.Releases.Count);
        Assert.Same(returned.View.Releases[3], Assert.Single(returned.View.Releases, row => row.Running));
        Assert.Equal(new StudioCardLiveState("live", delivery, _clock.GetUtcNow().UtcDateTime),
            returned.Card("demo", "DEMO-1"));
        Assert.Equal("DEMO-1", Assert.Single(returned.View.Releases[3].Cards).Key);
        Assert.Equal(new[] { baseline, delivery, baseline, delivery }, returned.View.Releases.Select(row => row.Revision));
        Assert.Equal(new[] { first.View!.Releases[0].AtUtc, nextProcess.View!.Releases[1].AtUtc,
            rollbackTime, _clock.GetUtcNow().UtcDateTime }, returned.View.Releases.Select(row => row.AtUtc));
        var occurrenceIds = returned.View.Releases.Select(row => row.OccurrenceId).ToArray();
        Assert.Equal(4, occurrenceIds.Distinct().Count());
        returned.Refresh();
        Assert.Equal(4, returned.View.Releases.Count);
        Assert.Equal(occurrenceIds, returned.View.Releases.Select(row => row.OccurrenceId));
        if (!reports)
        {
            // A delayed report improves the timestamp without adding another interval.
            var state = store.Read();
            store.Save(state with { Releases = [.. state.Releases, Report("b-delayed", delivery, 0)] });
            returned.Refresh();
            Assert.Equal(4, returned.View.Releases.Count);
            Assert.Equal("deploy:b-delayed", returned.View.Releases[3].OccurrenceId);
        }
        _clock.Advance(TimeSpan.FromHours(1));
        var beforeRedeploy = returned.Card("demo", "DEMO-1");
        var redeployState = store.Read();
        store.Save(redeployState with { Releases = [.. redeployState.Releases, Report("b-redeploy", delivery, 0)] });
        var redeployed = Service(delivery);
        redeployed.Refresh();
        Assert.Equal(5, redeployed.View!.Releases.Count);
        Assert.Equal("deploy:b-redeploy", Assert.Single(redeployed.View.Releases, row => row.Running).OccurrenceId);
        Assert.Equal(beforeRedeploy, redeployed.Card("demo", "DEMO-1"));
    }

    private static async Task<JsonElement> ReleaseSnapshot(HttpClient client, string availability)
    {
        using var response = await client.GetAsync("/api/projects/demo/studio-releases");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var view = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(availability, view.GetProperty("availability").GetString());
        return view;
    }

    private InstanceRelease Report(string id, string sha, int hours) => new() {
        Id = id, Version = "1.0.0", CommitSha = sha,
        CreatedAtUtc = _clock.GetUtcNow().AddHours(hours).UtcDateTime,
        LiveSinceUtc = _clock.GetUtcNow().AddHours(hours).UtcDateTime,
    };

    private BuildIdentity Identity(string commit)
    {
        var artifact = new ReleaseArtifactIdentity("fixture", "1.0.0", "v1.0.0", commit, "fixture");
        return new(1, "Agent Studio", "v1.0.0", "1.0.0", commit, false, _clock.GetUtcNow(), "fixture", artifact, artifact);
    }
    private string Commit(string message) { Git("commit", "--allow-empty", "-qm", message); return Git("rev-parse", "HEAD"); }
    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = Repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output.Trim();
    }
    public void Dispose() => Directory.Delete(_root, true);
}
