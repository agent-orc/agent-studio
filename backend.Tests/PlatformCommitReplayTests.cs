using System.Diagnostics;
using AgentStudio.Infrastructure.State;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4759: platform-owned commits land on the published tip of a bare
/// remote. Card integrations publish from another clone, so the project
/// checkout's local branch is N commits behind before each scenario. Each
/// test drives real Git processes against a bare remote, hence MachineBound.
/// </summary>
public sealed class PlatformCommitReplayTests : IDisposable
{
    private const string Descriptor = "docs/tracked/workbench.json";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "platform-commit-replay-" + Guid.NewGuid().ToString("N"));
    private readonly string _checkout;
    private readonly string _remote;
    private readonly string _integration;

    public PlatformCommitReplayTests()
    {
        _checkout = Path.Combine(_root, "checkout");
        _remote = Path.Combine(_root, "origin.git");
        _integration = Path.Combine(_root, "integration");
        Directory.CreateDirectory(Path.Combine(_checkout, "docs", "tracked"));
        RunGit(_root, "init", "--bare", "-q", "-b", "develop", _remote);
        RunGit(_checkout, "init", "-q", "-b", "develop");
        Configure(_checkout);
        File.WriteAllText(Path.Combine(_checkout, Descriptor), "{\n  \"id\": \"tracked\",\n  \"tags\": []\n}\n");
        RunGit(_checkout, "add", ".");
        RunGit(_checkout, "commit", "-q", "-m", "seed");
        RunGit(_checkout, "remote", "add", "origin", _remote);
        RunGit(_checkout, "push", "-q", "origin", "develop");
        RunGit(_checkout, "fetch", "-q", "origin");
        RunGit(_root, "clone", "-q", "-b", "develop", _remote, _integration);
        Configure(_integration);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Test repository cleanup deferred: {0}", ex.Message);
        }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Execute_BehindCheckout_LandsThePlatformCommitOnTheRemoteTip()
    {
        var published = PublishIntegrations(3);
        var queue = Queue();

        var result = Mutations(queue).Execute(
            "Project", _checkout, "fixture-managed-write", "chore: update tracked metadata",
            [Descriptor], () => WriteDescriptor("tagged"));

        Assert.True(result.Success, result.Error);
        Assert.Equal(published, RunGit(_checkout, "rev-parse", $"{result.CommitSha}^").Trim());
        Assert.Equal(result.CommitSha, LocalTip());
        using var worker = Worker(queue);
        await worker.SweepPendingAsync(default);

        Assert.Equal(result.CommitSha, RemoteTip());
        Assert.Empty(queue.PendingRequests());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Execute_FastForwardThatChangedTheTargetPath_RefusesTheStaleWrite()
    {
        File.WriteAllText(Path.Combine(_integration, Descriptor), "{\n  \"id\": \"tracked\",\n  \"title\": \"newer\"\n}\n");
        RunGit(_integration, "commit", "-q", "-am", "integrate: descriptor title");
        RunGit(_integration, "push", "-q", "origin", "develop");
        var queue = Queue();

        var result = Mutations(queue).Execute(
            "Project", _checkout, "fixture-managed-write", "chore: update tracked metadata",
            [Descriptor], () => WriteDescriptor("stale snapshot"));

        Assert.False(result.Success);
        Assert.True(result.PreconditionFailed);
        Assert.False(result.DidCommit);
        Assert.Equal(RemoteTip(), LocalTip());
        Assert.Contains("\"newer\"", File.ReadAllText(Path.Combine(_checkout, Descriptor)));
        Assert.Empty(queue.PendingRequests());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Sweep_ExistingStaleObligation_IsReplayedOntoTheRemoteTipAndRetired()
    {
        // The 06.12.2026 state: a platform commit on a local branch that is behind origin.
        WriteDescriptor("tagged");
        RunGit(_checkout, "commit", "-q", "-am", "chore(workbench): set tags for tracked");
        var stale = LocalTip();
        var published = PublishIntegrations(2);
        File.WriteAllText(Path.Combine(_checkout, "operator-notes.txt"), "untracked work stays\n");
        var queue = Queue();
        Assert.True(queue.Enqueue(Obligation(stale)));
        var advisories = new SupervisorAdvisoryStore();

        using var worker = Worker(queue, advisories);
        await worker.SweepPendingAsync(default);

        var replayed = RemoteTip();
        Assert.NotEqual(stale, replayed);
        Assert.Equal(published, RunGit(_checkout, "rev-parse", $"{replayed}^").Trim());
        Assert.Contains("\"tagged\"", RunGit(_checkout, "show", $"{replayed}:{Descriptor}"));
        Assert.Equal("chore(workbench): set tags for tracked", RunGit(_checkout, "log", "-1", "--format=%s", replayed).Trim());
        Assert.Equal(replayed, LocalTip());
        Assert.True(File.Exists(Path.Combine(_checkout, "operator-notes.txt")));
        Assert.Empty(queue.PendingRequests());
        Assert.Empty(advisories.Snapshot(_checkout, "Project"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Sweep_ConflictingReplay_RaisesOneAdvisoryAndStopsRetrying()
    {
        WriteDescriptor("local");
        RunGit(_checkout, "commit", "-q", "-am", "chore(workbench): set tags for tracked");
        var stale = LocalTip();
        File.WriteAllText(Path.Combine(_integration, Descriptor), "{\n  \"id\": \"tracked\",\n  \"tags\": [\"remote\"]\n}\n");
        RunGit(_integration, "commit", "-q", "-am", "integrate: conflicting tags");
        RunGit(_integration, "push", "-q", "origin", "develop");
        var published = RemoteTip();
        var queue = Queue();
        Assert.True(queue.Enqueue(Obligation(stale)));
        var advisories = new SupervisorAdvisoryStore();

        using var worker = Worker(queue, advisories);
        await worker.SweepPendingAsync(default);
        await worker.SweepPendingAsync(default);
        Assert.True(queue.Enqueue(Obligation(stale)));
        await worker.SweepPendingAsync(default);

        var advisory = Assert.Single(advisories.Snapshot(_checkout, "Project"));
        Assert.Equal("platform-commit-replay-conflict", advisory.Topic);
        Assert.Contains(stale, advisory.Message);
        Assert.Contains(Descriptor, advisory.Message);
        Assert.Empty(queue.PendingRequests());
        Assert.Equal(published, RemoteTip());
        Assert.Equal(stale, LocalTip());
    }

    /// <summary>
    /// AGT-5338: a Dossier publication whose lane merge conflicts used to take
    /// the lane every sweep, forever, with the same stale pin. It now waits
    /// for a new published tip, also across a restart, then tries once on it
    /// and parks with one advisory.
    /// </summary>
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Sweep_ConflictingDossier_TriesOnceOnTheNextTipThenParksWithOneAdvisory()
    {
        WriteDescriptor("dossier");
        RunGit(_checkout, "commit", "-q", "-am", "chore(workbench): record decision for tracked");
        var dossier = LocalTip();
        File.WriteAllText(Path.Combine(_integration, Descriptor), "{\n  \"id\": \"tracked\",\n  \"tags\": [\"remote\"]\n}\n");
        RunGit(_integration, "commit", "-q", "-am", "integrate: conflicting tags");
        RunGit(_integration, "push", "-q", "origin", "develop");
        var failedTip = RemoteTip();
        var queue = Queue();
        var obligation = new WorkspaceArtifactPushRequest(_checkout, "dossier-tracked", "develop", dossier, "Project");
        Assert.True(queue.Enqueue(obligation));
        var folder = queue.IntegrationFolder(obligation);
        var advisories = new SupervisorAdvisoryStore();

        using (var worker = DossierWorker(queue, advisories))
        {
            await worker.SweepPendingAsync(default);
            await worker.SweepPendingAsync(default);
        }

        var first = DossierPublicationAttemptStore.Read(folder);
        Assert.Equal(1, first?.Failures);
        Assert.Equal(failedTip, first?.PublishedTip);
        Assert.Single(queue.PendingRequests());
        Assert.Empty(advisories.Snapshot(_checkout, "Project"));

        // A restarted host reads the same attempt and does not try the same tip again.
        var restartedQueue = Queue();
        using (var restarted = DossierWorker(restartedQueue, advisories))
            await restarted.SweepPendingAsync(default);
        Assert.Equal(first, DossierPublicationAttemptStore.Read(folder));
        Assert.Single(restartedQueue.PendingRequests());

        var nextTip = PublishIntegrations(1);
        using (var worker = DossierWorker(restartedQueue, advisories))
        {
            await worker.SweepPendingAsync(default);
            await worker.SweepPendingAsync(default);
        }

        var second = DossierPublicationAttemptStore.Read(folder);
        Assert.Equal(2, second?.Failures);
        Assert.Equal(nextTip, second?.PublishedTip);
        Assert.Empty(restartedQueue.PendingRequests());
        var advisory = Assert.Single(advisories.Snapshot(_checkout, "Project"));
        Assert.Equal("dossier-publication-parked", advisory.Topic);
        Assert.Contains(dossier, advisory.Message);
        Assert.Equal(nextTip, RemoteTip());
    }

    private string PublishIntegrations(int count)
    {
        for (var i = 0; i < count; i++)
        {
            File.WriteAllText(Path.Combine(_integration, $"card-{i}.txt"), $"integration {i}\n");
            RunGit(_integration, "add", ".");
            RunGit(_integration, "commit", "-q", "-m", $"Integrate AGT-{i}");
        }
        RunGit(_integration, "push", "-q", "origin", "develop");
        return RemoteTip();
    }

    private void WriteDescriptor(string tag) =>
        File.WriteAllText(Path.Combine(_checkout, Descriptor), $"{{\n  \"id\": \"tracked\",\n  \"tags\": [\"{tag}\"]\n}}\n");

    private WorkspaceArtifactPushRequest Obligation(string sha) =>
        new(_checkout, "fixture-managed-write", "develop", sha, "Project");

    private string LocalTip() => RunGit(_checkout, "rev-parse", "refs/heads/develop").Trim();

    private string RemoteTip() => RunGit(_root, $"--git-dir={_remote}", "rev-parse", "refs/heads/develop").Trim();

    private IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["WatchPaths:0:Name"] = "Project",
        ["WatchPaths:0:RootPath"] = _checkout,
        ["WatchPaths:0:Path"] = Path.Combine(_checkout, ".orchestrator", "jobs"),
        ["WorkspaceArtifacts:PushOutboxPath"] = Path.Combine(_root, "push-outbox"),
        ["WorkspaceArtifacts:PushRetrySeconds"] = "0",
    }).Build();

    private WorkspaceArtifactPushQueue Queue() => new(Config());

    private RefMutationLeaseService Leases() => new(Path.Combine(_root, "ref-leases"));

    private ManagedRepositoryMutationService Mutations(WorkspaceArtifactPushQueue queue) =>
        new(Git(), pushQueue: queue, logger: NullLogger<ManagedRepositoryMutationService>.Instance, refLeases: Leases());

    private WorkspaceArtifactPushWorker Worker(WorkspaceArtifactPushQueue queue, SupervisorAdvisoryStore? advisories = null) =>
        new(queue, NullLogger<WorkspaceArtifactPushWorker>.Instance, Config(), null, advisories,
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), null, Git(), Leases());

    private WorkspaceArtifactPushWorker DossierWorker(WorkspaceArtifactPushQueue queue, SupervisorAdvisoryStore advisories)
    {
        var git = Git();
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, Config());
        settings.SetIntegrationBranch("Project", "develop");
        var lane = new MergeIntoDevelopRunner(
            git,
            new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance),
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings);
        return new(queue, NullLogger<WorkspaceArtifactPushWorker>.Instance, Config(), null, advisories,
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), null, git, Leases(), lane, settings);
    }

    private GitService Git()
    {
        var config = Config();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        return new GitService(NullLogger<GitService>.Instance, scanner, config);
    }

    private static void Configure(string repository)
    {
        RunGit(repository, "config", "user.name", "test");
        RunGit(repository, "config", "user.email", "test@example.com");
        RunGit(repository, "config", "core.autocrlf", "false");
    }

    private static string RunGit(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {error}");
        return output;
    }
}
