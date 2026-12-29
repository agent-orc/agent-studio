using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Clients;
using AgentStudio.Deploy;
using AgentStudio.Git;
using AgentStudio.Integration;
using AgentStudio.Projects;
using AgentStudio.Review;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5565: delivered quick changes in a real repository with a bare origin.
/// The live version comes from the stored deploy jobs and releases. Each test
/// starts Git processes, hence MachineBound.
/// </summary>
[Trait("Category", "MachineBound")]
public sealed partial class QuickChangeServiceTests : IDisposable
{
    private const string Project = "demo";
    private const string Page = "src/app/page.html";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "studio-quick-change-" + Guid.NewGuid().ToString("N"));
    private readonly string _repo;
    private readonly string _live;
    private readonly FakeTimeProvider _clock = new();
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;
    private readonly List<DeployJob> _jobs = [];
    private WebApplicationFactory<Program>? _factory;
    /// <summary>AGT-5570: the project the running Studio is built from, when a test configures one.</summary>
    private string? _sourceOfStudio;

    public QuickChangeServiceTests()
    {
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_repo);
        Git("init", "-q", "-b", "develop");
        Git("config", "user.email", "test@example.invalid");
        Git("config", "user.name", "Test");
        Git("config", "commit.gpgsign", "false");
        foreach (var (id, kind) in new[] { ("stage", "stage"), ("production", "production") })
            Write($"docs/deployments/environments/{id}.json", JsonSerializer.Serialize(new
            {
                id, name = id, kind, targetHostId = id + "-host", address = $"https://{id}.example",
                template = "container", destination = "8081", healthUrl = $"https://{id}.example/health",
                approval = "person", secretRefs = Array.Empty<string>(),
            }));
        Write(Page, "one\ntwo\nthree\nfour\nfive\nsix\nseven\n");
        Write("src/app/other.html", "other\n");
        _live = Commit("live version");
        Git("init", "-q", "--bare", "-b", "develop", Path.Combine(_root, "origin.git"));
        Git("remote", "add", "origin", Path.Combine(_root, "origin.git"));
        GoLive("stage", _live);
        GoLive("production", _live);
        // An unfinished card is on develop, but not live.
        Write("src/app/unfinished.ts", "export const unfinished = true;\n");
        Write("src/app/other.html", "other, unfinished\n");
        Commit("unfinished card");
        Git("push", "-q", "origin", "develop");
    }

    public void Dispose()
    {
        _factory?.Dispose();
        TestTempRoot.TryDelete(_root);
    }

    [Fact]
    public async Task The_quick_commit_holds_the_live_version_and_this_change_only()
    {
        var delivery = Deliver("QC-1", () =>
        {
            Write(Page, "one\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n");
            Commit("first part");
            Write("src/app/new.scss", "a { color: inherit; }\n");
        });

        var record = Prepare("QC-1");

        Assert.Equal(QuickChangeStates.Prepared, record.State);
        Assert.Null(record.Reason);
        Assert.Equal(delivery, record.DeliveryCommit);
        Assert.Equal(_live, record.BaseCommit);
        Assert.Equal(record.QuickCommit, Git("rev-parse", "refs/agent-studio/quick/QC-1").Trim());
        Assert.Equal(_live, Git("rev-parse", record.QuickCommit + "^").Trim());
        Assert.Equal(["src/app/new.scss", Page], Names(_live, record.QuickCommit!));
        Assert.Equal("other\n", Git("show", record.QuickCommit + ":src/app/other.html"));

        // The next round, as after a restart, keeps the record and the commit.
        Assert.Equal(record.QuickCommit, Prepare("QC-1").QuickCommit);

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var read = Assert.Single((await client.GetFromJsonAsync<JsonElement>(
            $"/api/projects/{Project}/deploy/quick-changes")).EnumerateArray());
        Assert.Equal("QC-1", read.GetProperty("cardKey").GetString());
        Assert.Equal(record.QuickCommit, read.GetProperty("quickCommit").GetString());
        Assert.Equal("prepared", Assert.Single(read.GetProperty("states").EnumerateArray()).GetProperty("state").GetString());
    }

    [Fact]
    public void A_second_quick_change_builds_on_the_live_quick_commit()
    {
        Deliver("QC-1", () => Write(Page, "ONE\ntwo\nthree\nfour\nfive\nsix\nseven\n"));
        var first = Prepare("QC-1").QuickCommit!;
        GoLive("stage", first);

        Deliver("QC-2", () => Write(Page, "one\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n"));
        var second = Prepare("QC-2");

        Assert.Equal(QuickChangeStates.Prepared, second.State);
        Assert.Equal(first, second.BaseCommit);
        Assert.Equal("ONE\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n", Git("show", second.QuickCommit + ":" + Page));
        Assert.Equal(["QC-2", "QC-1"], _factory!.Services.GetRequiredService<QuickChangeService>()
            .Records(Project)!.Select(record => record.CardKey));
    }

    [Fact]
    public void A_card_stacked_on_an_unfinished_card_leaves_that_card_out()
    {
        Git("checkout", "-q", "-b", "waiting", "develop");
        Write("src/app/waiting.ts", "export const waiting = true;\n");
        var stackedOn = Commit("waiting card");
        Deliver("QC-1", () => Write(Page, "ONE\ntwo\nthree\nfour\nfive\nsix\nseven\n"), start: stackedOn);

        var record = Prepare("QC-1");

        Assert.Equal(QuickChangeStates.Prepared, record.State);
        Assert.Equal([Page], Names(_live, record.QuickCommit!));
    }

    [Fact]
    public void A_conflict_is_refused_and_the_card_goes_on_to_its_review()
        => AssertRefusedAndUntouched("does not fit",
            () => Deliver("QC-1", () => Write("src/app/other.html", "other, unfinished and quick\n")));

    [Fact]
    public void A_live_version_that_changes_during_the_replay_is_refused_and_the_card_goes_on()
        => AssertRefusedAndUntouched("Another version went live on Beta",
            () => Deliver("QC-1", () => Write(Page, "ONE\ntwo\nthree\nfour\nfive\nsix\nseven\n")),
            changeLiveVersion: true);

    [Fact]
    public void A_server_file_is_refused_and_the_card_goes_on()
        => AssertRefusedAndUntouched("outside the interface folders",
            () => Deliver("QC-1", () => Write("backend/Board.cs", "class Board;\n")));

    [Fact]
    public void A_moved_file_is_refused_as_a_rename()
        => AssertRefusedAndUntouched("is renamed to",
            () => Deliver("QC-1", () => Git("mv", Page, "src/app/moved.html")));

    [Fact]
    public void A_stopped_environment_and_a_failed_deploy_are_not_the_live_version()
    {
        GoLive("stage", Git("rev-parse", "develop").Trim(), status: "failed");
        Start();
        var live = _factory!.Services.GetRequiredService<QuickChangeLiveVersion>();
        Assert.Equal(_live, live.Read(Project, QuickMarkTargets.Beta));
        Assert.Equal(_live, live.Read(Project, QuickMarkTargets.Master));

        GoLive("stage", _live, status: "stopped", stop: true);
        SaveJobs();
        Assert.Null(live.Read(Project, QuickMarkTargets.Beta));
    }

    private void AssertRefusedAndUntouched(string reason, Func<string> deliver, bool changeLiveVersion = false)
    {
        var delivery = deliver();
        var folder = Folder("QC-1");
        string[] Files() => [File.ReadAllText(Path.Combine(folder, "task.json")),
            File.ReadAllText(ReviewSubjectStore.PathFor(folder))];
        // The first scan of a card may complete its task.json; compare from there.
        Start(changeLiveVersion);
        var scanner = _factory!.Services.GetRequiredService<TaskScannerService>();
        scanner.InvalidateCache();
        Assert.Equal(TaskStates.AutoReview, scanner.FindJob("QC-1")?.State);
        var before = Files();

        var record = Prepare("QC-1", changeLiveVersion);

        Assert.Equal(QuickChangeStates.Refused, record.State);
        Assert.Contains(reason, record.Reason);
        Assert.Equal(delivery, record.DeliveryCommit);
        Assert.Null(record.QuickCommit);
        Assert.Empty(Git("for-each-ref", "refs/agent-studio/quick/"));
        // Review reads the lane and the recorded delivery; both are as the coding run left them.
        Assert.Equal(before, Files());
        var card = scanner.FindJob("QC-1");
        Assert.Equal(TaskStates.AutoReview, card?.State);
        Assert.Equal(delivery, ReviewSubjectStore.Read(folder)?.ResultSha);
    }

    private string Folder(string key) => Path.Combine(_root, "demo-tasks", TaskStates.AutoReview, key);

    /// <summary>A marked card whose coding run has delivered; origin has the delivery, as after a remote run.</summary>
    private string Deliver(string key, Action change, string start = "develop", string target = "beta")
    {
        Git("checkout", "-q", "-b", "runner/host/" + key, start);
        var from = Git("rev-parse", "HEAD").Trim();
        change();
        var delivery = Commit("quick change");
        Git("checkout", "-q", "develop");
        var folder = Folder(key);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title = "Card " + key, state = TaskStates.AutoReview, agent = "claude",
            mode = TaskModes.Coding, quick = new { target, by = "owner", at = Now },
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "fixture");
        ReviewSubjectStore.Write(folder, new ReviewSubjectRecord
        {
            TaskKey = key, RunAttemptId = "run-" + key, AttemptChainId = "chain-" + key, Project = Project,
            ResultSha = delivery, BaseSha = from, IntegrationBranch = "refs/heads/develop", CompletedAtUtc = Now,
        });
        return delivery;
    }

    private QuickChangeRecord Prepare(string key, bool changeLiveVersion = false)
    {
        Start(changeLiveVersion);
        _factory!.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        var quick = _factory.Services.GetRequiredService<QuickChangeService>();
        quick.PrepareDelivered();
        return Assert.Single(quick.Records(Project)!, record => record.CardKey == key);
    }

    /// <summary>A finished deploy job and its release, as the deploy service stores them.</summary>
    private void GoLive(string environment, string commit, string status = "healthy", bool stop = false)
    {
        var release = $"rel-{_jobs.Count}";
        new DeployStore(new Microsoft.Extensions.Configuration.ConfigurationManager
            { ["TaskRepository"] = Path.Combine(_root, "workspace") }).AppendRelease(Project,
            new(new(release, Project, "1.0." + _jobs.Count, commit, [], "p", "v", [], Now, "stable"), []));
        _jobs.Add(new DeployJob("job-" + _jobs.Count, Project, environment, environment + "-host",
            "app@sha256:" + new string('a', 64), "container", "8081", null, [], 8080, null, status,
            Now.AddMinutes(_jobs.Count), FinishedAt: Now.AddMinutes(_jobs.Count), ReleaseId: release, IsStop: stop));
        SaveJobs();
    }

    private void SaveJobs()
    {
        var directory = Path.Combine(_root, "workspace", "deployments");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, Project + ".json"),
            JsonSerializer.Serialize(new ProjectEnvironmentService.State { Jobs = _jobs }, JsonSerializerOptions.Web));
    }

    private void Start(bool changeLiveVersion = false)
    {
        if (_factory is not null) return;
        _factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", Path.Combine(_root, "workspace"));
            builder.UseSetting("WatchPaths:0:Name", Project);
            builder.UseSetting("WatchPaths:0:Path", Path.Combine(_root, "demo-tasks"));
            builder.UseSetting("WatchPaths:0:RootPath", _repo);
            builder.UseSetting("WatchPaths:0:RepositoryPath", _repo);
            builder.UseSetting("Logging:BackendFile:LogDirectory", Path.Combine(_root, "logs"));
            if (_sourceOfStudio is not null) builder.UseSetting("InstanceDeploy:SourceProject", _sourceOfStudio);
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                services.RemoveAll<PostMergeRunStore>();
                services.AddSingleton(new PostMergeRunStore(Path.Combine(_root, "post-merge")));
                if (!changeLiveVersion) return;
                services.RemoveAll<QuickChangeLiveVersion>();
                services.AddSingleton<QuickChangeLiveVersion>(provider => new DeployAfterFirstRead(provider, this));
            });
        });
        _factory.Services.GetRequiredService<DeployStore>().InitializeChoices(Project, new(QuickChangeModes.Beta, BetaReleaseModes.Owner));
    }

    /// <summary>Another deploy to Beta finishes right after Studio read which version is live.</summary>
    private sealed class DeployAfterFirstRead(IServiceProvider services, QuickChangeServiceTests test)
        : QuickChangeLiveVersion(services.GetRequiredService<ProjectEnvironmentService>(),
            services.GetRequiredService<DeployStore>(), services.GetRequiredService<InstanceDeployService>())
    {
        private bool _deployed;

        public override string? Read(string project, string target)
        {
            var commit = base.Read(project, target);
            if (_deployed) return commit;
            _deployed = true;
            test.GoLive("stage", test.Git("rev-parse", "develop").Trim());
            return commit;
        }
    }

    private string[] Names(string from, string to)
        => Git("diff", "--name-only", from, to).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private void Write(string path, string content)
    {
        var file = Path.Combine(_repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
    }

    private string Commit(string message)
    {
        Git("add", "-A");
        Git("commit", "-q", "-m", message);
        return Git("rev-parse", "HEAD").Trim();
    }

    private string Git(params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = _repo,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', arguments)}: {error.Result}");
        return output;
    }
}
