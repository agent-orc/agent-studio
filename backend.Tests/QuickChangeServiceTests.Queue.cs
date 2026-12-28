using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Clients;
using AgentStudio.Deploy;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5568: at most five open quick changes, and which live ones a commit lacks.</summary>
public sealed partial class QuickChangeServiceTests
{
    private const string Seven = "one\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n";

    [Fact]
    public void The_sixth_change_waits_and_other_targets_and_projects_are_not_affected()
    {
        Start();
        Deploy.SaveDeploySettings(Project, new("K2", null, QuickChangeModes.BetaAndMaster), new DeployActor("owner", true, "Owner"));
        for (var i = 1; i <= QuickChangePolicy.MaxOpen; i++)
            Store.SaveQuickChange(Open("OTHER-" + i) with { Project = "other" });
        FillBeta();

        Deliver("QC-6", () => Write(Page, Seven));
        var sixth = Prepare("QC-6");
        Assert.Equal((QuickChangeStates.Waiting, "Five quick changes are still being tested."), (sixth.State, sixth.Reason));
        Assert.Null(sixth.QuickCommit);
        Assert.Null(sixth.BaseCommit);
        Assert.Empty(Git("for-each-ref", "refs/agent-studio/quick/QC-6"));

        Deliver("QC-7", () => Write(Page, Seven));
        var card = Path.Combine(Folder("QC-7"), "task.json");
        File.WriteAllText(card, File.ReadAllText(card).Replace("\"beta\"", "\"master\"", StringComparison.Ordinal));
        Assert.Equal(QuickChangeStates.Prepared, Prepare("QC-7").State);

        // A change that does not qualify takes no place, so it does not wait either.
        Deliver("QC-8", () => Write("backend/Board.cs", "class Board;\n"));
        Assert.Equal(QuickChangeStates.Refused, Prepare("QC-8").State);
        Assert.Equal(QuickChangeStates.Waiting, Prepare("QC-6").State);
    }

    [Theory]
    [InlineData(QuickChangeStates.Tested)]
    [InlineData(QuickChangeStates.Refused)]
    [InlineData(QuickChangeStates.CheckRed)]
    [InlineData(QuickChangeStates.TakenBack)]
    public void The_oldest_waiting_change_starts_on_the_version_that_is_live_then(string finished)
    {
        FillBeta();
        Deliver("QC-6", () => Write(Page, Seven));
        Prepare("QC-6");
        _clock.Advance(TimeSpan.FromHours(2));
        Deliver("QC-7", () => Write("src/app/new.scss", "a { color: inherit; }\n"));
        Assert.Equal(QuickChangeStates.Waiting, Prepare("QC-7").State);
        Git("checkout", "-q", "--detach", _live);
        Write("src/app/later.html", "later\n");
        var later = Commit("a later version");
        Git("checkout", "-q", "develop");
        GoLive("stage", later);

        Store.SaveQuickChange(Quick("QC-1") with { State = finished });

        var started = Prepare("QC-6");
        Assert.Equal((QuickChangeStates.Prepared, null), (started.State, started.Reason));
        Assert.Equal(later, started.BaseCommit);
        Assert.Equal(later, Git("rev-parse", started.QuickCommit + "^").Trim());
        Assert.Equal([QuickChangeStates.Waiting, QuickChangeStates.Prepared], started.States.Select(entry => entry.State));
        Assert.Equal(QuickChangeStates.Waiting, Quick("QC-7").State);
    }

    [Fact]
    public async Task A_waiting_change_whose_mark_is_removed_never_starts()
    {
        FillBeta();
        Deliver("QC-6", () => Write(Page, Seven));
        Deliver("QC-7", () => Write("src/app/new.scss", "a { color: inherit; }\n"));
        Prepare("QC-6");
        using var client = Client();
        async Task<HttpStatusCode> Unmark(string key)
        {
            using var answer = await client.PutAsJsonAsync($"/api/tasks/{key}/quick?project={Project}", new { target = (string?)null });
            return answer.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await Unmark("QC-6"));
        Assert.Equal(HttpStatusCode.OK, await Unmark("QC-6"));
        Assert.DoesNotContain("\"quick\"", File.ReadAllText(Path.Combine(Folder("QC-6"), "task.json")));
        // An open change keeps its mark.
        Assert.Equal(QuickChangeStates.Prepared, Quick("QC-1").State);
        Assert.Equal(HttpStatusCode.Conflict, await Unmark("QC-1"));

        Store.SaveQuickChange(Quick("QC-1") with { State = QuickChangeStates.Tested });
        Store.SaveQuickChange(Quick("QC-2") with { State = QuickChangeStates.Tested });
        Prepare("QC-7");

        Assert.Equal((QuickChangeStates.Refused, QuickChangeService.Cancelled), (Quick("QC-6").State, Quick("QC-6").Reason));
        Assert.Null(Quick("QC-6").QuickCommit);
        Assert.Equal(QuickChangeStates.Prepared, Quick("QC-7").State);
    }

    [Fact]
    public void A_mark_removed_while_Studio_works_on_the_commit_ends_the_change()
    {
        _onLiveRead = () =>
        {
            if (_factory!.Services.GetRequiredService<QuickChangeService>().Record(Project, "QC-6") is { State: QuickChangeStates.Waiting })
                Assert.True(_factory.Services.GetRequiredService<QuickChangeService>()
                    .CancelWaiting(_factory.Services.GetRequiredService<TaskScannerService>().FindJob("QC-6")!));
        };
        FillBeta();
        Deliver("QC-6", () => Write(Page, Seven));
        Assert.Equal(QuickChangeStates.Waiting, Prepare("QC-6").State);
        Store.SaveQuickChange(Quick("QC-1") with { State = QuickChangeStates.Tested });

        Assert.Equal((QuickChangeStates.Refused, QuickChangeService.Cancelled), (Prepare("QC-6").State, Quick("QC-6").Reason));
        Assert.Equal(QuickChangeStates.Refused, Prepare("QC-6").State);
    }

    [Fact]
    public void A_change_that_got_its_place_late_is_retried_and_keeps_the_place()
    {
        FillBeta();
        Deliver("QC-6", () => Write(Page, Seven));
        Prepare("QC-6");
        Deliver("QC-7", () => Write("src/app/new.scss", "a { color: inherit; }\n"));
        Prepare("QC-7");
        _clock.Advance(QuickChangeService.RetryFor * 4);
        Store.SaveQuickChange(Quick("QC-1") with { State = QuickChangeStates.Tested });
        var origin = Path.Combine(_root, "origin.git");
        Directory.Move(origin, origin + ".away");

        // Git gives no answer now: the oldest one still waits, and no later one overtakes it.
        Assert.Equal(QuickChangeStates.Waiting, Prepare("QC-6").State);
        Directory.Move(origin + ".away", origin);

        Assert.Equal(QuickChangeStates.Prepared, Prepare("QC-6").State);
        Assert.Equal(QuickChangeStates.Waiting, Quick("QC-7").State);
    }

    [Fact]
    public void A_change_is_contained_by_its_own_commit_or_as_a_new_commit_and_otherwise_missing()
    {
        // Another commit names the card before it is delivered. That is not its change.
        Write("src/app/before.ts", "export const before = 1;\n");
        Commit("Prepare the page for QC-1");
        Git("push", "-q", "origin", "develop");
        Deliver("QC-1", () => Write(Page, Seven));
        Store.SaveQuickChange(Prepare("QC-1") with { State = QuickChangeStates.Live });
        var before = Git("rev-parse", "develop").Trim();
        Assert.Equal(["QC-1"], Missing(before));
        Assert.Empty(Missing(before, QuickMarkTargets.Master));

        // By its own commit.
        Git("checkout", "-q", "-b", "merged", before);
        Git("merge", "-q", "--no-ff", "-m", "merge", Quick("QC-1").DeliveryCommit!);
        Assert.Empty(Missing(Git("rev-parse", "HEAD").Trim()));
        Assert.Empty(Missing(Quick("QC-1").QuickCommit!));

        // As a new commit that names the card.
        Git("checkout", "-q", "-b", "squashed", before);
        Git("merge", "-q", "--squash", Quick("QC-1").DeliveryCommit!);
        Assert.Empty(Missing(Commit("QC-1: the page")));

        // As a new commit that only the integration record names.
        Git("checkout", "-q", "-b", "recorded", before);
        Git("merge", "-q", "--squash", Quick("QC-1").DeliveryCommit!);
        var landed = Commit("Integrate net change");
        Assert.Equal(["QC-1"], Missing(landed));
        IntegrationVerificationStore.Write(Folder("QC-1"), new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified, Sha = landed, IntegrationBranch = "develop",
            RecordedAtUtc = _clock.GetUtcNow(),
        });
        _clock.Advance(QuickChangeContainment.ReadAgainAfter);
        Assert.Empty(Missing(landed));

        Assert.Equal(["QC-1"], Missing(before));
        Store.SaveQuickChange(Quick("QC-1") with { State = QuickChangeStates.Tested });
        Assert.Equal(["QC-1"], Missing(before));
        Store.SaveQuickChange(Quick("QC-1") with { State = QuickChangeStates.TakenBack });
        Assert.Empty(Missing(before));
        Git("checkout", "-q", "develop");
    }

    [Fact]
    public async Task The_route_names_the_missing_cards_and_refuses_what_it_cannot_answer()
    {
        Deliver("QC-1", () => Write(Page, Seven));
        Store.SaveQuickChange(Prepare("QC-1") with { State = QuickChangeStates.Live });
        var tip = Git("rev-parse", "develop").Trim();
        using var client = Client();
        Task<HttpResponseMessage> Ask(string query, string project = Project)
            => client.GetAsync($"/api/projects/{project}/deploy/quick-changes/missing?{query}");

        using var beta = await Ask($"target=beta&commit={tip}");
        var answer = await beta.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["QC-1"], answer.GetProperty("missing").EnumerateArray().Select(item => item.GetString()));
        using var master = await Ask($"target=master&commit={tip}");
        Assert.Empty((await master.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("missing").EnumerateArray());
        foreach (var (query, status) in new[]
                 {
                     ($"target=production&commit={tip}", HttpStatusCode.BadRequest),
                     ("target=beta&commit=" + tip[..8], HttpStatusCode.BadRequest),
                     ("target=beta", HttpStatusCode.BadRequest),
                     ("target=beta&commit=" + new string('c', 40), HttpStatusCode.ServiceUnavailable),
                 })
        {
            using var refused = await Ask(query);
            Assert.Equal(status, refused.StatusCode);
        }
        using var unknown = await Ask($"target=beta&commit={tip}", "unknown");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Contains("Unknown project", await unknown.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_change_whose_switch_is_queued_counts_for_a_release_under_the_deploy_lock()
    {
        StaticBeta();
        await GreenAsync("QC-1");
        var tip = Git("rev-parse", "develop").Trim();
        Assert.Empty(Missing(tip));
        Live.Advance();
        Assert.Equal(QuickChangeStates.CheckGreen, Quick("QC-1").State);

        Assert.Equal(["QC-1"], Missing(tip));

        Write("src/app/release.ts", "// next\n");
        var next = Commit("next");
        Git("push", "-q", "origin", "develop");
        var package = Path.Combine(_root, "next.tar.gz");
        File.WriteAllText(package, "next");
        var artifact = Environments.RegisterIntegrationArtifact(Project, next, package, "gate")!;
        var refused = Deploy.CreateRelease(Project, artifact, next, "studio-integration", keepQuickChanges: true);
        Assert.Equal((DeployOutcomeKind.Conflict, DeployRefusalReasons.QuickChangeMissing), (refused.Kind, refused.Reason));
        Assert.DoesNotContain(Store.ReadReleases(Project), release => release.CommitSha == next);
    }

    private IReadOnlyList<string> Missing(string commit, string target = QuickMarkTargets.Beta)
    {
        _factory!.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        var read = Deploy.MissingQuickChanges(Project, target, commit)!;
        Assert.Null(read.Error);
        return read.CardKeys;
    }

    private QuickChangeRecord Open(string key)
        => new(Project, key, QuickMarkTargets.Beta, _live, _live, _live, QuickChangeStates.CheckGreen, null,
            [new(QuickChangeStates.Prepared, Now)]);

    /// <summary>One prepared change and one in every other open state.</summary>
    private void FillBeta()
    {
        Deliver("QC-1", () => Write(Page, "ONE\ntwo\nthree\nfour\nfive\nsix\nseven\n"));
        Assert.Equal(QuickChangeStates.Prepared, Prepare("QC-1").State);
        string[] states = [QuickChangeStates.Checking, QuickChangeStates.CheckGreen, QuickChangeStates.Live, QuickChangeStates.Live];
        for (var i = 0; i < states.Length; i++) Store.SaveQuickChange(Open("QC-" + (i + 2)) with { State = states[i] });
    }

    private HttpClient Client()
    {
        var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return client;
    }

    private Action? _onLiveRead;

    /// <summary>Runs the action of a test when Studio reads which version is live.</summary>
    private sealed class ObservedLive(IServiceProvider services, Action read) : QuickChangeLiveVersion(
        services.GetRequiredService<ProjectEnvironmentService>(), services.GetRequiredService<DeployStore>(),
        services.GetRequiredService<InstanceDeployService>())
    {
        public override string? Read(string project, string target)
        {
            read();
            return base.Read(project, target);
        }
    }
}
