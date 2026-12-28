using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Gates;
using AgentStudio.Integration;
using AgentStudio.Operator;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Projects;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5469 on the real host: a deploy record of the installation, its recorded check, the
/// card's review subject and git ancestry decide whether the finished card is released.
/// </summary>
public sealed class GreenDeployReleaseTests : IDisposable
{
    private const string Password = "correct horse battery staple!";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "green-deploy-" + Guid.NewGuid().ToString("N"));
    private readonly TimerClock _clock = new(new DateTimeOffset(2026, 12, 27, 8, 0, 0, TimeSpan.Zero));
    private readonly string _delivery;
    private readonly string _live;
    private readonly string _baseline;
    private readonly string _unmerged;

    public GreenDeployReleaseTests()
    {
        _baseline = Commit("Baseline");
        _delivery = Commit("Integrate ALPHA-1: first delivery", _baseline);
        _live = Commit("Integrate ALPHA-9: another card", _delivery);
        _unmerged = Commit("Second delivery of ALPHA-1", _live);
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(Board, state));
        WriteCard("ALPHA-1", TaskStates.Archive);
        WriteCard("ALPHA-2", TaskStates.Ready, waitsForReleaseOf: "ALPHA-1");
    }

    [Fact]
    public async Task A_green_deploy_releases_the_card_and_the_waiting_card_becomes_eligible()
    {
        await using var host = Factory();
        Enable(host);
        Deliver(_delivery);
        Deploy(host, _live, Green);

        await Sweep(host);

        Assert.True(Card(host, "ALPHA-1").Released);
        Assert.False(References(host).EvaluateWaitsOn(Card(host, "ALPHA-2")).Blocked);
        Assert.Null(await Pending(host));
        var entry = Assert.Single(Releases(host));
        Assert.Equal("policy:green-deploy-release", entry.Actor);
        Assert.Contains("green deploy policy", entry.Summary);
        Assert.Contains(_live[..10], entry.Summary);
        Assert.Equal(("true", "ALPHA-2", _delivery, _live, "deploy verification", "green-deploy-release"),
            (entry.Details!["released"], entry.Details["dependents"], entry.Details["delivery"], entry.Details["commit"],
                entry.Details["check"], entry.Details["policy"]));

        await Sweep(host);
        Assert.Single(Releases(host));
    }

    [Theory]
    [InlineData("setting-off", null)]
    [InlineData("red-check", "The deploy verification of production commit {0} is red.")]
    [InlineData("accepted-red-check", "The deploy verification of production commit {0} is red.")]
    [InlineData("missing-check", "No full check is recorded for production commit {0}.")]
    [InlineData("short-check", "No full check is recorded for production commit {0}.")]
    [InlineData("unreadable-check", "The batch gate of production commit {0} cannot be read.")]
    [InlineData("failed-deploy", "The deploy of production commit {0} did not finish successfully.")]
    [InlineData("rolled-back-deploy", "The deploy of production commit {0} did not finish successfully.")]
    [InlineData("running-deploy", "The deploy of production commit {0} has not finished.")]
    [InlineData("not-contained", "Delivery {1} is not in production commit {0}.")]
    [InlineData("old-delivery-live", "Delivery {1} is not in production commit {0}.")]
    [InlineData("no-delivery", "No delivery commit can be read for the card.")]
    [InlineData("unreadable-delivery", "No delivery commit can be read for the card.")]
    [InlineData("unreadable-records", "The production deploy records cannot be read.")]
    [InlineData("no-deploy", "No production deploy is recorded for this project.")]
    public async Task Anything_but_a_green_check_of_the_live_delivery_holds_the_release_and_names_the_reason(
        string scenario, string? reason)
    {
        await using var host = Factory();
        if (scenario != "setting-off") Enable(host);
        var delivery = scenario is "not-contained" or "old-delivery-live" ? _unmerged : _delivery;
        if (scenario is "old-delivery-live" or "unreadable-delivery")
        {
            // The first delivery of this card is live, and its verified commit still stands in the folder.
            IntegrationVerificationStore.Write(Folder, new IntegrationVerificationRecord
            {
                State = IntegrationVerificationStates.Verified, Sha = _delivery, DeliveryShas = [_delivery],
            });
        }
        if (scenario != "no-delivery") Deliver(delivery);
        if (scenario == "unreadable-delivery") await File.WriteAllTextAsync(ReviewSubjectStore.PathFor(Folder), "{");
        if (scenario == "unreadable-check")
        {
            host.Services.GetRequiredService<BatchGateStore>().RecordBaseVerdict(new("alpha", _live, "digest", "fail", "Broken.Test",
                "full suite", "evidence", _clock.GetUtcNow(), BatchGateBaseCheckSources.FullSuite));
            var verdict = Assert.Single(Directory.GetFiles(Path.Combine(_root, "batch-gates", "base-verdicts"), "*.json", SearchOption.AllDirectories));
            await File.WriteAllTextAsync(verdict, "{");
        }
        if (scenario == "unreadable-records")
        {
            Directory.CreateDirectory(Path.Combine(_root, "deployments"));
            await File.WriteAllTextAsync(Path.Combine(_root, "deployments", "deploy-records.json"), "{");
        }
        else if (scenario != "no-deploy")
        {
            Deploy(host, _live, scenario switch
            {
                "red-check" => new("Full verification", Outcome: "failed"),
                "accepted-red-check" => new("Full verification", Outcome: "succeeded", Note: "Accepted red verification: known flake"),
                "short-check" => new("Full verification", Outcome: "succeeded", Note: "Only a short check was used, no full check: /tmp/result.json"),
                "missing-check" => new("Server switch", Outcome: "succeeded"),
                _ => Green,
            }, scenario switch
            {
                "failed-deploy" => "failed", "rolled-back-deploy" => "rolled-back", "running-deploy" => null, _ => "succeeded",
            });
        }

        await Sweep(host);

        Assert.False(Card(host, "ALPHA-1").Released);
        Assert.Empty(Releases(host));
        var item = await Pending(host);
        Assert.NotNull(item);
        Assert.Equal(reason is null ? null : string.Format(reason, _live[..10], delivery[..10]), item.PendingRelease!.PolicyHold);
        Assert.True(References(host).EvaluateWaitsOn(Card(host, "ALPHA-2")).Blocked);
    }

    [Fact]
    public async Task A_release_the_timeline_cannot_name_is_undone_and_set_by_the_next_pass()
    {
        await using var host = Factory();
        Enable(host);
        Deliver(_delivery);
        Deploy(host, _live, Green);
        var timeline = TaskPaths.TimelineLog(Folder);
        Directory.CreateDirectory(TaskPaths.LogsDir(Folder));
        await File.WriteAllTextAsync(timeline, "");
        File.SetAttributes(timeline, FileAttributes.ReadOnly);

        await Sweep(host);

        Assert.False(Card(host, "ALPHA-1").Released);
        Assert.Empty(Releases(host));
        Assert.Equal("Every condition is met, but the release was not written; the next pass tries again.",
            (await Pending(host))!.PendingRelease!.PolicyHold);

        File.SetAttributes(timeline, FileAttributes.Normal);
        await Sweep(host);
        Assert.True(Card(host, "ALPHA-1").Released);
        Assert.Equal(_live, Assert.Single(Releases(host)).Details!["commit"]);
    }

    [Fact]
    public async Task A_release_a_person_takes_back_stays_back_until_a_new_delivery_is_live()
    {
        await using var host = Factory();
        Enable(host);
        Deliver(_delivery);
        Deploy(host, _live, Green);
        await Sweep(host);
        var mutations = host.Services.GetRequiredService<TaskMutationService>();
        Assert.True(mutations.SetJobReleased("ALPHA-1", false, Board, TimelineActors.Human("owner")));

        await Sweep(host);
        Deploy(host, _live, Green, id: "again");
        await Sweep(host);

        Assert.False(Card(host, "ALPHA-1").Released);
        Assert.Equal("A person took back the release of this delivery.", (await Pending(host))!.PendingRelease!.PolicyHold);
        Assert.Equal(["true", "false"], Releases(host).Select(row => row.Details!["released"]));

        Deliver(_unmerged);
        await Sweep(host);
        Assert.False(Card(host, "ALPHA-1").Released);
        Deploy(host, Commit("Integrate ALPHA-1: second delivery", _live, _unmerged), Green, id: "next");
        await Sweep(host);

        Assert.True(Card(host, "ALPHA-1").Released);
        Assert.Equal(_unmerged, Releases(host)[^1].Details!["delivery"]);
    }

    [Fact]
    public async Task A_written_deploy_record_starts_the_evaluation_without_waiting_for_the_interval()
    {
        await using var host = Factory();
        Enable(host);
        Deliver(_delivery);
        await Sweep(host);
        var publisher = host.Services.GetRequiredService<OperatorDecisionPublisher>();
        // The fake clock never reaches the sweep interval, so only the wake can start the second sweep.
        var waits = _clock.NextTimer(host.Services.GetRequiredService<OperatorDecisionOptions>().SweepInterval);
        await publisher.StartAsync(CancellationToken.None);
        await waits.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(Card(host, "ALPHA-1").Released);

        Deploy(host, _live, Green);

        for (var attempt = 0; attempt < 200 && !Card(host, "ALPHA-1").Released; attempt++) await Task.Delay(50);
        Assert.True(Card(host, "ALPHA-1").Released);
        await publisher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Every_declared_production_environment_must_run_the_delivery_with_a_green_check()
    {
        var folder = Path.Combine(Repository, "docs", "deployments", "environments");
        Directory.CreateDirectory(folder);
        foreach (var (id, kind) in new[] { ("eu", "production"), ("us", "production"), ("stage", "stage") })
            await File.WriteAllTextAsync(Path.Combine(folder, id + ".json"), JsonSerializer.Serialize(new
            {
                id, name = id.ToUpperInvariant(), kind, targetHostId = "host", address = $"https://{id}.example.com", template = "container",
                destination = "8080", healthUrl = $"https://{id}.example.com/healthz",
            }));
        await using var host = Factory(source: "someone-else");
        Enable(host);
        Deliver(_delivery);
        host.Services.GetRequiredService<BatchGateStore>().RecordBaseVerdict(new("alpha", _live, "digest", "pass", null,
            "full suite", "evidence", _clock.GetUtcNow(), BatchGateBaseCheckSources.FullSuite));
        Deploy(host, _live, null, id: "eu-1", environment: "eu");
        Deploy(host, _baseline, null, id: "us-1", environment: "us");
        Deploy(host, _baseline, null, id: "stage-1", environment: "stage");

        await Sweep(host);
        Assert.Equal($"Delivery {_delivery[..10]} is not in production commit {_baseline[..10]} in US.",
            (await Pending(host))!.PendingRelease!.PolicyHold);

        Deploy(host, _live, null, id: "us-2", environment: "us");
        await Sweep(host);
        Assert.True(Card(host, "ALPHA-1").Released);
        Assert.Equal("batch gate", Assert.Single(Releases(host)).Details!["check"]);
    }

    [Fact]
    public async Task Only_the_owner_with_a_fresh_second_factor_changes_the_setting()
    {
        const string route = "/api/projects/alpha/green-deploy-release";
        await using var host = Factory(networked: true);
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var bootstrap = security.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        var invite = security.InviteUser(new InviteUserRequest("maintainer", "maintainer", "", null,
            [new IamGrantRequest(IamRoles.Developer, IamScope.ForProject("alpha"))]), bootstrap.User.Id);
        var accepted = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, Password));
        var adminInvite = security.InviteUser(new InviteUserRequest("admin", "admin", "", null,
            [new IamGrantRequest(IamRoles.Admin, IamScope.Workspace)]), bootstrap.User.Id);
        var acceptedAdmin = security.AcceptInvitation(new AcceptInvitationRequest(adminInvite.Token, Password));
        var token = security.CreateApiToken(new("operator", StudioRoles.Operator, ["*"], null), bootstrap.User.Id).Secret;
        using var maintainer = Client(host, accepted.SessionToken, accepted.CsrfToken);
        using var admin = Client(host, acceptedAdmin.SessionToken, acceptedAdmin.CsrfToken);
        using var bearer = Client(host);
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var owner = Client(host, bootstrap.SessionToken, bootstrap.CsrfToken);
        async Task<JsonElement> Read(HttpClient client) => await client.GetFromJsonAsync<JsonElement>(route);
        static async Task<string?> Error(HttpResponseMessage response)
            => (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();
        Assert.Equal((false, true), Setting(await Read(owner)));
        Assert.Equal((false, false), Setting(await Read(maintainer)));

        foreach (var refused in new[] { maintainer, admin, bearer })
            Assert.Equal(HttpStatusCode.Forbidden, (await refused.PutAsJsonAsync(route, new { enabled = true })).StatusCode);
        Assert.Equal((false, false), Setting(await Read(admin)));
        using var withoutFactor = await owner.PutAsJsonAsync(route, new { enabled = true });
        Assert.Equal(HttpStatusCode.Forbidden, withoutFactor.StatusCode);
        Assert.Equal("step-up-required", await Error(withoutFactor));
        Assert.Equal((false, true), Setting(await Read(owner)));

        var human = security.AuthenticateSession(bootstrap.SessionToken)!;
        var secret = security.BeginTotpEnrollment(human);
        security.ConfirmTotpEnrollment(human, SecondFactorCodes.CurrentTotp(secret, _clock.GetUtcNow().UtcDateTime));
        _clock.Advance(TimeSpan.FromSeconds(30));
        // The call as docs/system/domains/tasks.md states it. An unknown action does not spend the code.
        var code = SecondFactorCodes.CurrentTotp(secret, _clock.GetUtcNow().UtcDateTime);
        Task<HttpResponseMessage> Confirm(string action) => owner.PostAsJsonAsync("/api/auth/step-up",
            new { code, purpose = new { action, method = "PUT", path = route, query = "", body = "{\"enabled\":true}" } });
        using var unknown = await Confirm("green-deploy-release.set");
        Assert.Equal((HttpStatusCode.BadRequest, "step-up-action-unknown"), (unknown.StatusCode, await Error(unknown)));
        using var confirmed = await Confirm("project.green-deploy-release.set");
        Assert.True(confirmed.StatusCode == HttpStatusCode.NoContent, await confirmed.Content.ReadAsStringAsync());
        // Another value is another request; it leaves the confirmation in place.
        using var otherValue = await owner.PutAsJsonAsync(route, new { enabled = false });
        Assert.Equal((HttpStatusCode.Forbidden, "step-up-other-action"), (otherValue.StatusCode, await Error(otherValue)));
        // A refused request leaves the verification for the valid one.
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync(route, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await owner.PutAsJsonAsync("/api/projects/unknown/green-deploy-release", new { enabled = true })).StatusCode);
        using var saved = await owner.PutAsJsonAsync(route, new { enabled = true });
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        Assert.Equal((true, true), Setting(await saved.Content.ReadFromJsonAsync<JsonElement>()));
        Assert.True(new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance,
            host.Services.GetRequiredService<IConfiguration>()).Get("alpha").ReleaseAfterGreenDeploy);
        // One verification admits one change.
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PutAsJsonAsync(route, new { enabled = false })).StatusCode);
        Assert.Equal(["requested", "applied"], host.Services.GetRequiredService<ControlPlaneAuditLog>()
            .ReadNewest(entry => entry.Operation == "project.green-deploy-release.set", 5)
            .OrderBy(entry => entry.Sequence).Select(entry => entry.Outcome));
    }

    [Fact]
    public async Task An_engine_receipt_releases_only_while_its_facts_still_hold()
    {
        await using var host = Factory();
        Enable(host);
        Deliver(_delivery);
        Deploy(host, _live, Green);
        var releases = host.Services.GetRequiredService<GreenDeployReleases>();
        var effect = Assert.Single(host.Services.GetServices<IAiOperatorEffect>().OfType<GreenDeployReleaseEffect>());
        var facts = new GreenDeployReleaseFacts(true, _delivery, EarlierRelease.None,
            [new("Production", _live, ProductionDeployOutcome.Succeeded, DeliveryContainment.Contained,
                [new("deploy verification", FullCheckStatus.Green)])]);
        AiOperatorApplication Receipt(GreenDeployReleaseFacts submitted)
        {
            var payload = new AiOperatorDecisionPayload(AiOperatorDeciders.GreenDeployRelease,
                AiOperatorDecisionGateway.FactsSubjectKey("green-deploy-release", "ALPHA-1", submitted), GreenDeployRelease: submitted);
            return new("run", "alpha", "ALPHA-1", TaskStates.Archive, "write", payload, AiOperatorDecisionPolicy.Decide(payload), "ALPHA-1", 0, 0);
        }

        await effect.ApplyAsync(Receipt(facts with { Delivery = _live }), CancellationToken.None);
        Assert.False(Card(host, "ALPHA-1").Released);
        await effect.ApplyAsync(Receipt(facts), CancellationToken.None);
        Assert.True(Card(host, "ALPHA-1").Released);
        await effect.ApplyAsync(Receipt(facts), CancellationToken.None);
        Assert.Single(Releases(host));
        Assert.Null(releases.HoldReason(Card(host, "ALPHA-1")));
    }

    private static readonly DeployRecordStep Green = new("Full verification", Outcome: "succeeded");

    private string Board => Path.Combine(_root, "projects", "alpha");
    private string Repository => Path.Combine(_root, "repository");
    private string Folder => Path.Combine(Board, TaskStates.Archive, "ALPHA-1");

    private static (bool Enabled, bool CanEdit) Setting(JsonElement body)
        => (body.GetProperty("enabled").GetBoolean(), body.GetProperty("canEdit").GetBoolean());

    private static void Enable(WebApplicationFactory<Program> host)
        => host.Services.GetRequiredService<ProjectSettingsService>().SetReleaseAfterGreenDeploy("alpha", true);

    private static async Task Sweep(WebApplicationFactory<Program> host)
    {
        host.Services.GetRequiredService<TaskScannerService>().ScanAllJobs();
        await host.Services.GetRequiredService<OperatorDecisionPublisher>().SweepOnceAsync();
    }

    private static TaskInfo Card(WebApplicationFactory<Program> host, string key)
        => host.Services.GetRequiredService<TaskScannerService>().FindJob(key)!;

    private static TaskReferenceIndex References(WebApplicationFactory<Program> host)
    {
        var scanner = host.Services.GetRequiredService<TaskScannerService>();
        return TaskReferenceIndex.Build(scanner.ScanAllJobsWithArchive());
    }

    private static async Task<OperatorAttentionItem?> Pending(WebApplicationFactory<Program> host)
        => OperatorAttention.Project(await host.Services.GetRequiredService<OperatorDecisionPublisher>().CurrentFactsAsync(),
            OperatorDecisionReader.Everything).Items.SingleOrDefault(item => item.Type == OperatorDecisionTypes.ReleasePending);

    private IReadOnlyList<TimelineEvent> Releases(WebApplicationFactory<Program> host)
        => host.Services.GetRequiredService<TimelineLog>().ReadAll(Folder)
            .Where(row => row.Kind == TimelineEventKinds.TaskReleased).ToArray();

    private void Deliver(string sha) => ReviewSubjectStore.Write(Folder, new ReviewSubjectRecord
        { TaskKey = "ALPHA-1", RunAttemptId = "run-" + sha[..8], AttemptChainId = "chain", ResultSha = sha });

    private void Deploy(WebApplicationFactory<Program> host, string commit, DeployRecordStep? step, string? outcome = "succeeded",
        string id = "deploy", string? environment = null)
    {
        _clock.Advance(TimeSpan.FromMinutes(2));
        var started = _clock.GetUtcNow();
        var result = host.Services.GetRequiredService<DeployRecordStore>().Upsert(new DeployRecordReport
        {
            Id = id, StartedAtUtc = started, EndedAtUtc = outcome is null ? null : started.AddMinutes(1), ToCommit = commit,
            Outcome = outcome, Steps = step is null ? [] : [step], EnvironmentId = environment, Project = environment is null ? null : "alpha",
        }, "test");
        Assert.True(result.Kind == DeployOutcomeKind.Ok, result.Error);
    }

    /// <summary>Writes one commit object and moves main to it, so the fixture needs no git process.</summary>
    private string Commit(string subject, params string[] parents)
    {
        var git = Path.Combine(Repository, ".git");
        if (!Directory.Exists(git))
        {
            Directory.CreateDirectory(Path.Combine(git, "refs", "heads"));
            File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
            File.WriteAllText(Path.Combine(git, "config"), "[core]\n\trepositoryformatversion = 0\n\tbare = false\n");
        }
        // 4b825d... is git's built-in empty tree.
        var body = Encoding.UTF8.GetBytes("tree 4b825dc642cb6eb9a060e54bf8d69288fbee4904\n"
            + string.Concat(parents.Select(parent => $"parent {parent}\n"))
            + $"author test <test@example.com> 1798358400 +0000\ncommitter test <test@example.com> 1798358400 +0000\n\n{subject}\n");
        byte[] stored = [.. Encoding.ASCII.GetBytes($"commit {body.Length}\0"), .. body];
        var sha = Convert.ToHexStringLower(SHA1.HashData(stored));
        var path = Path.Combine(git, "objects", sha[..2], sha[2..]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var file = File.Create(path))
        using (var zlib = new ZLibStream(file, CompressionLevel.Fastest))
            zlib.Write(stored);
        File.WriteAllText(Path.Combine(git, "refs", "heads", "main"), sha + "\n");
        return sha;
    }

    private void WriteCard(string id, string state, string? waitsForReleaseOf = null)
    {
        var folder = Path.Combine(Board, state, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id, key = id, title = id, state, order = 1, agent = "codex", kind = "task",
            references = new
            {
                dependsOn = waitsForReleaseOf is null ? Array.Empty<object>() : [new { key = waitsForReleaseOf, releaseGate = true }],
            },
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Fixture card.");
    }

    private static HttpClient Client(WebApplicationFactory<Program> host, string? session = null, string? csrf = null)
    {
        var client = host.CreateClient(new() { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        if (session is null) return client;
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
        client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        return client;
    }

    private WebApplicationFactory<Program> Factory(bool networked = false, string source = "alpha")
        => new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root, ["Security:Profile"] = networked ? "networked" : "local", ["AllowedHosts"] = "*",
                ["Secrets:KeyFile"] = Path.Combine(_root + "-keys", "secrets.kek"),
                ["WatchPaths:0:Name"] = "alpha", ["WatchPaths:0:Path"] = Board,
                ["WatchPaths:0:RootPath"] = Repository, ["WatchPaths:0:RepositoryPath"] = Repository,
                ["InstanceDeploy:SourceProject"] = source,
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                services.RemoveAll<AccessSecurityStore>();
                services.AddSingleton(provider => LowCostPasswordHashes.Store(provider));
                services.RemoveAll<BatchGateStore>();
                services.AddSingleton(new BatchGateStore(Path.Combine(_root, "batch-gates")));
                services.RemoveAll<PostMergeRunStore>();
                services.AddSingleton(new PostMergeRunStore(Path.Combine(_root, "post-merge")));
            });
        });

    private sealed class TimerClock(DateTimeOffset now) : FakeTimeProvider(now)
    {
        private volatile Tuple<TimeSpan, TaskCompletionSource>? _awaited;

        /// <summary>Completes once a timer of this length is set; for the publisher that is the end of its sweep.</summary>
        public Task NextTimer(TimeSpan dueTime)
        {
            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _awaited = Tuple.Create(dueTime, source);
            return source.Task;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (_awaited is { } awaited && awaited.Item1 == dueTime) awaited.Item2.TrySetResult();
            return timer;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        if (Directory.Exists(_root + "-keys")) Directory.Delete(_root + "-keys", recursive: true);
    }
}
