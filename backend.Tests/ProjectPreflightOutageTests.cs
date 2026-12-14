using AgentStudio.Operator;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.Watcher;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ProjectPreflightOutageTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 12, 9, 22, 45, 0, DateTimeKind.Utc);
    private static readonly RemoteProjectRepository Repository = new("PROJ-002", "repo", "https://github.com/o/r.git", "develop", "registry");
    private static readonly string Fingerprint = ProjectDeliveryPreflightFingerprint.Create(Repository);
    private const string Detail = "write probe failed (1): ! [remote rejected] runner/x -> runner/x "
        + "(Unable to determine if workflow can be created or updated due to timeout; `workflows` scope may be required) "
        + "error: failed to push some refs to 'https://github.com/o/r.git'";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "project-preflight-outage-" + Guid.NewGuid().ToString("N"));
    private readonly WatcherCaseStore _cases = new(NullLogger<WatcherCaseStore>.Instance);
    private ProjectPreflightOutageTracker _tracker = new();
    private int _sweep;

    [Fact]
    public void All_eligible_hosts_failing_for_15_minutes_create_one_attention_item_until_recovery()
    {
        Assert.Empty(Observe(0, 0, Failed(), Failed()));
        Assert.Empty(Observe(14, 0, Failed(), Failed()));
        var item = Assert.Single(Observe(15, 0, Failed(), Failed()));
        Assert.Equal("Agent Studio", item.Project);
        Assert.Contains("runner-01", item.Reason);
        Assert.Contains("kori-coding", item.Reason);
        Assert.Contains(Start.ToString("u"), item.Reason);
        Assert.Contains("Unable to determine if workflow", item.Reason);

        _tracker = new ProjectPreflightOutageTracker();
        Assert.Equal(item.Id, Assert.Single(Observe(16, 0, Failed(), Failed())).Id);
        Assert.Single(_cases.All(_root));

        Assert.Empty(Observe(17, 0, Failed(), Failed() with { Status = "ready", CheckedAt = Start.AddMinutes(17) }));
        Assert.Equal(WatcherCaseStates.Resolved, Assert.Single(_cases.All(_root)).State);
        Assert.Empty(Observe(32, 0, Failed(), Failed(18)));
        Assert.NotEqual(item.Id, Assert.Single(Observe(33, 0, Failed(), Failed(18))).Id);
    }

    [Fact]
    public void A_project_with_only_one_failed_host_or_without_a_ready_card_has_no_attention()
    {
        Assert.Empty(Observe(15, 0, Failed(), null));
        Assert.Empty(Observe(16, null, Failed(), Failed()));
    }

    [Fact]
    public void The_window_starts_when_a_card_enters_ready_and_restarts_after_a_gap()
    {
        Assert.Empty(Observe(0, null, Failed(), Failed()));
        Assert.Empty(Observe(15, 10, Failed(), Failed()));
        Assert.Single(Observe(25, 10, Failed(), Failed()));
        Assert.Empty(Observe(26, null, Failed(), Failed()));
        Assert.Empty(Observe(41, 27, Failed(), Failed()));
        Assert.Single(Observe(42, 27, Failed(), Failed()));
    }

    [Fact]
    public void The_window_starts_with_the_last_host_failure_and_ignores_an_unassigned_host()
    {
        Assert.Empty(Observe(15, 0, Failed(), Failed(5)));
        Assert.Single(Observe(20, 0, Failed(), Failed(5)));
    }

    private IReadOnlyList<OperatorAttentionItem> Observe(int minute, int? readySince,
        RunnerProjectPreflight? first, RunnerProjectPreflight? second)
    {
        var now = Start.AddMinutes(minute);
        var hosts = CodingCapacityService.Hosts(now,
            [Host("runner-01", now, first), Host("kori-coding", now, second),
                Host("retired", now, null) with { Kind = ClientIdentityKind.Retired }], [],
            requireFallbackWriteAccess: false);
        var settings = new ProjectSettings { PickupMode = PickupModes.Auto, ExecutionLocation = "class:linux" };
        // Legacy identities do not advertise class capabilities. Supply the class
        // capability to the two eligible host snapshots and keep another class out.
        var candidates = hosts.Select(host => host with { Capabilities = new HashSet<string> { "platform:linux" } })
            .Append(new CapacityHost("mac", "mac", "mac", 1, 0, new HashSet<string> { "platform:mac" })).ToArray();
        TaskInfo[] ready = readySince is { } entered
            ? [new() { Id = "AGT-1", State = TaskStates.Ready, EnteredLaneAt = Start.AddMinutes(entered) }]
            : [];
        var project = ProjectPreflightObservation.ForProject("Agent Studio", Repository.ProjectId,
            Fingerprint, settings, ready, candidates);
        var outages = _tracker.Observe([project], now, () => _cases.All(_root));
        var observations = OperationalStallDetector.Detect(
            new OperationalStallSnapshot([], [], [], [], [], [], [], ProjectPreflightOutages: outages), new(), now);
        var engine = new WatcherCaseEngine(_cases, new WatcherSuppressionStore(NullLogger<WatcherSuppressionStore>.Instance));
        engine.Ingest(_root, observations, (++_sweep).ToString(), new WatcherOptions(), now);
        engine.ResolveClearedOperationalCases(_root, observations, now);
        return OperatorAttention.Project(new OperatorWatcherCaseFactSource(_cases, _root).Collect(now)!,
            OperatorDecisionReader.Everything).Items;
    }

    private static RunnerProjectPreflight Failed(int minute = 0)
        => new()
        {
            ProjectId = Repository.ProjectId, RegistrationFingerprint = Fingerprint,
            Status = "failed", Detail = Detail, CheckedAt = Start.AddMinutes(minute),
            FirstFailedAt = Start.AddMinutes(minute),
        };

    private static ClientIdentity Host(string name, DateTime now, RunnerProjectPreflight? proof)
        => new()
        {
            Id = name, DisplayName = name, Kind = ClientIdentityKind.Service,
            RunnerDaemonState = "running", LastSeenAt = now, RunnerEffectiveMaxParallelism = 1,
            RunnerGitStatus = "read-only", RunnerProjectPreflights = proof is null ? [] : [proof],
        };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
