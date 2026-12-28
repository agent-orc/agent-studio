using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Clients;
using AgentStudio.Deploy;
using AgentStudio.Integration;
using AgentStudio.Projects;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5568: at most five quick changes are open per project and target, and a
/// large deploy contains every quick change that is live.
/// </summary>
public sealed partial class QuickChangeServiceTests
{
    private const string OtherContent = "one\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n";
    private QuickChangeService Changes => _factory!.Services.GetRequiredService<QuickChangeService>();
    private IntegrationReleaseService IntegrationReleases => _factory!.Services.GetRequiredService<IntegrationReleaseService>();

    [Fact]
    public void The_sixth_open_change_waits_and_other_targets_and_projects_are_not_affected()
    {
        Start();
        Store.InitializeChoices(Project, new(QuickChangeModes.BetaAndMaster, BetaReleaseModes.Owner));
        // Five open changes of another project take no place here.
        for (var i = 1; i <= QuickChangePlaces.MaxOpen; i++)
            Store.SaveQuickChange(new("other", "OT-" + i, QuickMarkTargets.Beta, null, null, null, QuickChangeStates.Prepared, null,
                [new(QuickChangeStates.Prepared, Now)]));
        for (var i = 1; i <= 5; i++) Assert.Equal(QuickChangeStates.Prepared, Next("QC-" + i).State);

        var sixth = Next("QC-6");

        Assert.Equal((QuickChangeStates.Waiting, "Five quick changes are still being tested."), (sixth.State, sixth.Reason));
        Assert.Null(sixth.QuickCommit);
        Assert.Empty(Git("for-each-ref", "refs/agent-studio/quick/QC-6"));
        Assert.Equal(QuickChangeStates.Prepared, Next("QC-7", QuickMarkTargets.Master).State);
        // A change that does not qualify does not wait for a place.
        Deliver("QC-8", () => Write("backend/Board.cs", "class Board;\n"));
        Assert.Equal(QuickChangeStates.Refused, Prepare("QC-8").State);
    }

    [Fact]
    public async Task A_free_place_starts_the_oldest_waiting_change_on_the_version_that_is_live_then()
    {
        var before = StaticBeta();
        await GreenAsync("QC-1");
        foreach (var i in new[] { 2, 3, 4, 5 }) Assert.Equal(QuickChangeStates.Prepared, Next("QC-" + i).State);
        foreach (var i in new[] { 6, 7, 8 }) Assert.Equal(QuickChangeStates.Waiting, Next("QC-" + i).State);
        Assert.Equal(before.CommitSha, _factory!.Services.GetRequiredService<QuickChangeLiveVersion>().Read(Project, QuickMarkTargets.Beta));

        // The oldest waiting change is cancelled by removing its mark; the mark of a started one is fixed.
        Assert.Equal(HttpStatusCode.OK, (await RemoveMark("QC-6")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await RemoveMark("QC-6")).StatusCode);
        Assert.Equal((QuickChangeStates.Refused, QuickChangePlaces.Cancelled), (Quick("QC-6").State, Quick("QC-6").Reason));
        Assert.DoesNotContain("\"quick\"", File.ReadAllText(Path.Combine(Folder("QC-6"), "task.json")));
        Assert.Equal(HttpStatusCode.Conflict, (await RemoveMark("QC-5")).StatusCode);

        Live.Advance();
        OnHost();
        Live.Advance();
        Assert.Equal(QuickChangeStates.Live, Quick("QC-1").State);
        // Longer than a delivery is retried: the time in the queue does not count.
        _clock.Advance(QuickChangeService.RetryFor + QuickChangeService.RetryFor);
        Round();
        Assert.Equal(QuickChangeStates.Waiting, Quick("QC-7").State);
        TestRun("after", Integrate("QC-1"), "green");
        Live.Advance();
        Assert.Equal(QuickChangeStates.Tested, Quick("QC-1").State);

        // While Git cannot be read, the oldest keeps the place.
        var origin = Path.Combine(_root, "origin.git");
        Directory.Move(origin, origin + ".away");
        Round();
        Assert.Equal([QuickChangeStates.Waiting, QuickChangeStates.Waiting], [Quick("QC-7").State, Quick("QC-8").State]);
        Directory.Move(origin + ".away", origin);
        Round();

        var started = Quick("QC-7");
        Assert.Equal((QuickChangeStates.Prepared, null), (started.State, started.Reason));
        Assert.Equal(Quick("QC-1").QuickCommit, started.BaseCommit);
        Assert.Equal([QuickChangeStates.Waiting, QuickChangeStates.Prepared], started.States.Select(entry => entry.State));
        Assert.Equal(QuickChangeStates.Waiting, Quick("QC-8").State);

        // A waiting card that is coded again gives the place to the next one.
        Store.SaveQuickChange(Quick("QC-2") with { State = QuickChangeStates.CheckRed });
        Move("QC-7", "QC-8");
        Round();
        Assert.Equal(QuickChangeStates.Refused, Quick("QC-8").State);
        Assert.Equal((QuickChangeStates.Refused, null), (Quick("QC-6").State, Quick("QC-6").QuickCommit));
    }

    [Fact]
    public async Task Missing_changes_are_read_from_the_history_of_the_commit()
    {
        Deliver("QC-1", () => Write(Page, OtherContent));
        var change = Prepare("QC-1") with { State = QuickChangeStates.Live };
        Store.SaveQuickChange(change);
        GoLive("stage", change.QuickCommit!);
        var develop = Git("rev-parse", "develop").Trim();

        using (var client = Client())
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(
                $"/api/projects/{Project}/deploy/quick-changes/missing?target=beta&commit={develop}")).StatusCode);
        Assert.Equal(["QC-1"], await Missing(develop));
        Assert.Empty(await Missing(develop, QuickMarkTargets.Master));
        // Another card that only mentions this one does not bring it.
        Git("commit", "-q", "--allow-empty", "-m", "QC-9: another card", "-m", "Follow-up of QC-1.");
        Assert.Equal(["QC-1"], await Missing(Git("rev-parse", "HEAD").Trim()));

        // Its own commit, without its key in a message.
        Git("checkout", "-q", "-b", "own", develop);
        Git("merge", "-q", "--no-ff", "-m", "merge", change.DeliveryCommit!);
        Assert.Empty(await Missing(Git("rev-parse", "HEAD").Trim()));
        // A new commit that names the card.
        Git("checkout", "-q", "-b", "named", develop);
        Write(Page, OtherContent);
        Assert.Empty(await Missing(Commit("QC-1: rebased")));
        // A new commit that only the integration record connects with the card.
        Git("checkout", "-q", "-b", "recorded", develop);
        Write(Page, OtherContent);
        var recorded = Commit("Integrate net change");
        Assert.Equal(["QC-1"], await Missing(recorded));
        Verified(Folder("QC-1"), recorded);
        Assert.Empty(await Missing(recorded));
        Assert.Equal(["QC-1"], await Missing(develop));

        Store.SaveQuickChange(change with { State = QuickChangeStates.Tested });
        Assert.Equal(["QC-1"], await Missing(develop));
        foreach (var gone in new[] { change with { State = QuickChangeStates.TakenBack },
                     change with { Reason = QuickChangeWatchPolicy.GateRed }, change with { State = QuickChangeStates.Prepared } })
        {
            Store.SaveQuickChange(gone);
            Assert.Empty(await Missing(develop));
        }
        Store.SaveQuickChange(change);
        // A person rolled Beta back below the change.
        GoLive("stage", _live);
        Assert.Empty(await Missing(develop));
    }

    [Fact]
    public async Task The_route_refuses_what_it_cannot_answer()
    {
        Deliver("QC-1", () => Write(Page, OtherContent));
        Prepare("QC-1");
        var unknown = new string('c', 40);
        Assert.Empty(await Missing(unknown));
        Store.SaveQuickChange(Quick("QC-1") with { State = QuickChangeStates.Live });
        Assert.Equal(HttpStatusCode.Conflict, (await AskMissing($"target=beta&commit={unknown}")).StatusCode);
        foreach (var query in new[] { "", $"target=stage&commit={_live}", "target=beta&commit=abc", $"commit={_live}" })
            Assert.Equal(HttpStatusCode.BadRequest, (await AskMissing(query)).StatusCode);
        var other = await AskMissing($"target=beta&commit={_live}", "nobody");
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.Contains("Unknown project", await other.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_Staging_release_waits_for_a_live_change_and_follows_its_integration_by_itself()
    {
        StaticBeta();
        await GreenAsync("QC-1");
        Write("src/app/release.ts", "// another card\n");
        var tip = Commit("another card");
        Git("push", "-q", "origin", "develop");
        Gated("DONE-1", tip);
        var releases = Store.ReadReleases(Project).Count;

        // The switch is queued, and the record does not say "live" yet.
        Live.Advance();
        Assert.Equal(QuickChangeStates.CheckGreen, Quick("QC-1").State);
        await AssertWaits();
        OnHost();
        Live.Advance();
        Assert.Equal(QuickChangeStates.Live, Quick("QC-1").State);
        await AssertWaits();
        // The other way to a Staging release is refused under the lock.
        var package = Path.Combine(_root, "direct.tar.gz");
        File.WriteAllText(package, "direct");
        var direct = Deploy.CreateRelease(Project, Environments.RegisterIntegrationArtifact(Project, tip, package, "gate")!, tip, "owner");
        Assert.Equal((DeployOutcomeKind.Conflict, DeployRefusalReasons.QuickChangesMissing), (direct.Kind, direct.Reason));
        Assert.Contains("QC-1", direct.Error);

        var integrated = Integrate("QC-1");
        Gated("DONE-2", integrated);
        await IntegrationReleases.ReconcileAllAsync(default);

        Assert.Equal(integrated, Store.ReadReleases(Project)[^1].CommitSha);
        Assert.Contains(Environments.Read(Project)!.Jobs, job => job is { EnvironmentId: "stage", Status: "queued", ReleaseId: not null });

        async Task AssertWaits()
        {
            await IntegrationReleases.ReconcileAllAsync(default);
            var status = (await IntegrationReleases.StatusAsync(Project, default))!;
            Assert.Equal((IntegrationReleaseStates.WaitingForQuickChanges, tip, false), (status.State, status.Commit, status.CanCreate));
            Assert.Contains("QC-1", status.Message);
            Assert.Equal(releases + 1, Store.ReadReleases(Project).Count);
        }
    }

    [Fact]
    public async Task Production_refuses_a_release_without_a_live_change_and_accepts_a_rollback()
    {
        StaticBeta();
        Assert.Equal(DeployOutcomeKind.Ok, Deploy.SaveDeploySettings(Project, new("K1", false), new("owner", true, "Owner")).Kind);
        ToProduction("first");
        ToProduction("second");
        // Quick changes go live only in the Production of Studio itself, so the record stands for one.
        Deliver("QC-1", () => Write(Page, OtherContent), target: QuickMarkTargets.Master);
        Store.SaveQuickChange(new(Project, "QC-1", QuickMarkTargets.Master, Git("rev-parse", "runner/host/QC-1").Trim(), null, _live,
            QuickChangeStates.Live, null, [new(QuickChangeStates.Live, Now)]));
        var third = Release("third");
        Deploy.SyncAfterHostCall(Project);
        Assert.DoesNotContain(Store.ReadDeployments(Project), run => run.ReleaseId == third.Id);
        using var client = Client();

        var refused = await client.PostAsJsonAsync($"/api/projects/{Project}/deploy/releases/{third.Id}/deployments",
            new { environmentId = "production", approve = true });

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("live in Master are missing in commit " + third.CommitSha[..8] + ": QC-1.", await refused.Content.ReadAsStringAsync());
        // The Releases tab reads the same answer once the comparison is there.
        var reason = "";
        for (var attempt = 0; attempt < 600 && !reason.Contains("QC-1", StringComparison.Ordinal); attempt++)
        {
            await Task.Delay(50);
            var actions = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{Project}/deploy/releases/{third.Id}/actions");
            var action = Assert.Single(actions.EnumerateArray(), item => item.GetProperty("environmentId").GetString() == "production");
            reason = action.GetProperty("allowed").GetBoolean() ? "" : action.GetProperty("reason").GetString()!;
        }
        Assert.Contains("QC-1", reason);

        var rollback = await client.PostAsJsonAsync($"/api/projects/{Project}/deploy/environments/production/rollback", new { approve = true });

        Assert.True(rollback.StatusCode == HttpStatusCode.Accepted, await rollback.Content.ReadAsStringAsync());
        Assert.Equal(DeploymentTriggers.Rollback, Store.ReadDeployments(Project)[^1].Trigger);
    }

    private QuickChangeRecord Next(string key, string target = QuickMarkTargets.Beta)
    {
        Deliver(key, () => Write($"src/app/{key.ToLowerInvariant()}.html", key), target: target);
        var record = Prepare(key);
        _clock.Advance(TimeSpan.FromSeconds(1));
        return record;
    }

    private void Round()
    {
        _factory!.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        Changes.PrepareDelivered();
    }

    /// <summary>A new coding round moves the recorded delivery aside and the card back to its queue.</summary>
    private void Move(params string[] keys)
    {
        foreach (var key in keys)
        {
            var subject = AgentStudio.Review.ReviewSubjectStore.PathFor(Folder(key));
            File.Move(subject, subject + ".invalidated");
            var card = Path.Combine(Folder(key), "task.json");
            File.WriteAllText(card, File.ReadAllText(card).Replace(TaskStates.AutoReview, TaskStates.Ready, StringComparison.Ordinal));
            var target = Path.Combine(_root, "demo-tasks", TaskStates.Ready, key);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Directory.Move(Folder(key), target);
        }
    }

    private HttpClient Client()
    {
        Start();
        var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return client;
    }

    private async Task<HttpResponseMessage> RemoveMark(string key)
    {
        using var client = Client();
        return await client.PutAsJsonAsync($"/api/tasks/{key}/quick?project={Project}", new { target = (string?)null });
    }

    private async Task<HttpResponseMessage> AskMissing(string query, string project = Project)
    {
        using var client = Client();
        // The first read of a commit starts the comparison; a client asks again until it is there.
        for (var attempt = 0; ; attempt++)
        {
            var answer = await client.GetAsync($"/api/projects/{project}/deploy/quick-changes/missing?{query}");
            if (answer.StatusCode != HttpStatusCode.ServiceUnavailable || attempt == 600) return answer;
            await Task.Delay(50);
        }
    }

    private async Task<string[]> Missing(string commit, string target = QuickMarkTargets.Beta)
    {
        _factory?.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        _clock.Advance(TimeSpan.FromMinutes(2));
        var answer = await AskMissing($"target={target}&commit={commit}");
        Assert.True(answer.StatusCode == HttpStatusCode.OK, await answer.Content.ReadAsStringAsync());
        return [.. (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("missing").EnumerateArray()
            .Select(item => item.GetString()!)];
    }

    /// <summary>A completed card whose integration gate is green on the commit.</summary>
    private void Gated(string key, string commit)
    {
        var folder = Path.Combine(_root, "demo-tasks", TaskStates.Completed, key);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title = "Card " + key, state = TaskStates.Completed, agent = "claude", mode = TaskModes.Coding,
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "fixture");
        Verified(folder, commit);
        _factory!.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
    }

    private void Verified(string folder, string commit)
        => IntegrationVerificationStore.Write(folder, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified, Sha = commit, IntegrationBranch = "develop", RecordedAtUtc = _clock.GetUtcNow(),
        });

    private Release Release(string content)
    {
        Write("src/app/release.ts", $"// {content}\n");
        var commit = Commit(content);
        Git("push", "-q", "origin", "develop");
        var package = Path.Combine(_root, "package.tar.gz");
        File.WriteAllText(package, content);
        var release = Deploy.CreateRelease(Project, Environments.RegisterIntegrationArtifact(Project, commit, package, "gate")!, commit, "owner");
        Assert.True(release.Kind == DeployOutcomeKind.Ok, release.Error);
        return release.Value!;
    }

    private void ToProduction(string content)
    {
        var release = Release(content);
        Deploy.SyncAfterHostCall(Project);
        OnHost(host: "production-host");
        Assert.Contains(Store.ReadDeployments(Project), run => run.ReleaseId == release.Id
            && run is { EnvironmentId: "production", State: DeploymentStates.Succeeded });
    }
}
