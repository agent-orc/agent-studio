using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentRunner;
using AgentStudio.Integration;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>AGT-5652: an interrupted run ends on a host that receives placement-only grants.</summary>
public sealed partial class PostMergeInterruptedRunDeliveryTests : IDisposable
{
    private const string ProjectId = "PROJ-002";
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "post-merge-interrupted-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _logs = new();
    private readonly ConcurrentQueue<string> _commands = new();
    private readonly RetryClock _clock = new(Now);
    private int _occupied = 4;
    private string? _memory;
    private string? _reservation;

    private string Checkout => Path.Combine(_root, "state", "post-merge", ProjectId);
    private string JournalPath => Path.Combine(Checkout, ".post-merge-journal.json");

    [Theory]
    [InlineData("window")]
    [InlineData("nightly")]
    public async Task BusyHostDeliversTheStoredResultAndArchivesTheJournal(string kind)
    {
        using var studio = await StudioAsync();
        var journal = Interrupted(studio, kind, terminal: true);

        await Scheduler(studio).TickAsync(default);

        Assert.True(Assert.Single(studio.Claims).PlacementOnly);
        var state = studio.Store.Read(ProjectId);
        Assert.Null(state.ActiveRun);
        Assert.Equal("inconclusive", Assert.Single(state.Runs).Status);
        Assert.False(File.Exists(JournalPath));
        Assert.True(File.Exists(Path.Combine(Checkout, ".post-merge-evidence", journal.Owner + ".json")));
        Assert.Empty(_commands);
        Assert.Null(_reservation);
    }

    [Theory]
    [InlineData("window")]
    [InlineData("nightly")]
    public async Task JournalWithoutAResultReservesACodingSlotAndLogsEachReasonOnce(string kind)
    {
        using var studio = await StudioAsync();
        Interrupted(studio, kind, terminal: false);
        var scheduler = Scheduler(studio);

        await scheduler.TickAsync(default);
        Assert.Equal("coding slots 4/4 in use, above the post-merge share of 50%", _reservation);
        _occupied = 3;
        await scheduler.TickAsync(default);
        Assert.Equal("coding slots 3/4 in use, above the post-merge share of 50%", _reservation);
        Assert.Equal($"post-merge project={ProjectId}: recovery of run interrupted waits for a coding slot: "
            + "coding slots 4/4 in use, above the post-merge share of 50%", Assert.Single(Waits()));

        _memory = "memory available 10%";
        await scheduler.TickAsync(default);
        await scheduler.TickAsync(default);
        Assert.Equal(2, Waits().Length);
        Assert.EndsWith("memory available 10%", Waits()[1]);
        Assert.NotNull(studio.Store.Read(ProjectId).ActiveRun);
        Assert.True(File.Exists(JournalPath));

        // The freed slot goes to the recovery.
        (_occupied, _memory) = (0, null);
        await scheduler.TickAsync(default);
        Assert.Contains(studio.Store.Read(ProjectId).Runs, run => run.Id == "interrupted" && run.Status == "inconclusive");
        Assert.Null(_reservation);

        string[] Waits() => _logs.Where(line => line.Contains("waits for a coding slot", StringComparison.Ordinal)).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedDeliveryKeepsTheJournalAndSucceedsAtTheNextPoll(bool acknowledgementLost)
    {
        using var studio = await StudioAsync();
        Interrupted(studio, "nightly", terminal: true);
        var scheduler = Scheduler(studio);
        studio.BadGateway = true;
        studio.RecordBeforeBadGateway = acknowledgementLost;

        await scheduler.TickAsync(default);
        Assert.True(File.Exists(JournalPath));
        Assert.Equal(acknowledgementLost, studio.Store.Read(ProjectId).ActiveRun is null);

        studio.BadGateway = false;
        await scheduler.TickAsync(default);
        Assert.False(File.Exists(JournalPath));
        var state = studio.Store.Read(ProjectId);
        Assert.Null(state.ActiveRun);
        Assert.Single(state.Runs);
        Assert.Empty(_commands);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LeftoverProcessesStopBeforeTheResultIsDelivered(bool container, bool snapshot)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var studio = await StudioAsync();
        Guid? commandId = container ? Guid.NewGuid() : null;
        var journal = Interrupted(studio, "window", terminal: true, inFlight: true, containerCommandId: commandId);
        var start = new ProcessStartInfo("sleep", "300") { WorkingDirectory = Checkout };
        RunnerOptions? options = null;
        if (commandId is { } id)
        {
            options = new RunnerOptions
            {
                ServerUrl = "http://studio/", RunnerId = "runner", RunnerName = "fixture",
                Hostname = Studio.HostId, BackendName = "fixture", WorkDir = _root, BaseBranch = "main",
                PostMergeDedicated = true, CheckContainer = new PostMergeContainer(_root),
            };
            // A detached child can leave both the checkout and the command temp root.
            start.WorkingDirectory = _root;
            if (snapshot)
            {
                var processes = Path.Combine(_root, "cgroup.procs");
                File.WriteAllText(processes, Environment.ProcessId.ToString());
                journal.ContainerProcesses = options.CheckContainer.Snapshot();
                File.WriteAllText(JournalPath, JsonSerializer.Serialize(journal, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                File.Delete(processes);
                start.Environment.Clear();
            }
            else start.Environment[TestEnvelope.CompilationId] = id.ToString("N");
        }
        using var leftover = Process.Start(start)!;
        try
        {
            if (container)
            {
                var list = Path.Combine(_root, "cgroup.procs");
                if (snapshot)
                {
                    // A placement-only grant cannot sweep the live coding workload.
                    File.WriteAllText(list, leftover.Id.ToString());
                    await Scheduler(studio, realCommands: true, options: options).TickAsync(default);
                    Assert.False(leftover.HasExited);
                    Assert.True(File.Exists(JournalPath));
                    Assert.NotNull(studio.Store.Read(ProjectId).ActiveRun);
                    File.Delete(list);
                    _occupied = 0;
                }
                // A failed enumeration must leave the evidence available for another recovery pass.
                await Scheduler(studio, realCommands: true, options: options).TickAsync(default);
                Assert.NotNull(studio.Store.Read(ProjectId).ActiveRun);
                Assert.True(File.Exists(JournalPath));
                Assert.False(leftover.HasExited);
                File.WriteAllText(list, leftover.Id.ToString());
            }
            var stoppedAtDelivery = false;
            studio.OnReceipt = () => stoppedAtDelivery = leftover.WaitForExit(TimeSpan.FromSeconds(5));
            await Scheduler(studio, realCommands: true, options: options).TickAsync(default);
            Assert.True(stoppedAtDelivery);
            Assert.Null(studio.Store.Read(ProjectId).ActiveRun);
        }
        finally
        {
            if (!leftover.HasExited) leftover.Kill();
            await leftover.WaitForExitAsync();
        }
    }

    private PostMergeHostScheduler Scheduler(Studio studio, bool realCommands = false, RunnerOptions? options = null)
        => new(() => new HttpClient(studio, disposeHandler: false) { BaseAddress = new Uri("http://studio/") },
            Path.Combine(_root, "state"), () => 4, [], _clock, () => new(0.1, _occupied), _logs.Enqueue, options)
        {
            CodingCapacityReserved = value => _reservation = value,
            MemoryRefusal = () => _memory,
            CommandExecutor = realCommands ? null : (command, ct) =>
            {
                _commands.Enqueue(command);
                return _execute?.Invoke(command, ct) ?? Task.FromResult((0, false, ""));
            },
        };

    private PostMergeHostJournal Interrupted(Studio studio, string kind, bool terminal, bool inFlight = false,
        Guid? containerCommandId = null)
    {
        var started = new PostMergeRunRecord("interrupted", "demo", kind, new string('a', 40), null, null, Now.AddHours(-1),
            1, ["suite"], [], "running", Now.AddHours(-1), null)
            { ExecutionHost = Studio.HostId, SuiteSelection = new(["routine"], [], []) };
        var owner = Guid.NewGuid().ToString("N");
        Assert.NotNull(studio.Store.Record(ProjectId, started, owner, 0, started.StartedAtUtc));
        var definition = new ProjectExecutionDefinition(1, [], new Dictionary<string, string>(),
            new("", [], ["suite"], []), [new("routine", "routine", 1, "suite")], [], [],
            new Dictionary<string, string>(), null, null, null, null, null);
        var journal = new PostMergeHostJournal(started, PostMergeProjectState.Empty("demo"), definition, 1, owner)
        {
            Fence = 1, InFlight = inFlight, ContainerCommandId = containerCommandId,
            Terminal = terminal ? started with { Status = "inconclusive", FinishedAtUtc = Now.AddMinutes(-30),
                Reason = "grant renewal failed: 502 (Bad Gateway)" } : null,
        };
        Directory.CreateDirectory(Checkout);
        File.WriteAllText(JournalPath, JsonSerializer.Serialize(journal, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return journal;
    }

    private async Task<Studio> StudioAsync(string? definition = null, bool runsWindow = false)
    {
        var repository = Directory.CreateDirectory(Path.Combine(_root, "repository")).FullName;
        await Git("init", "--quiet", "-b", "develop");
        if (definition is not null)
        {
            Directory.CreateDirectory(Path.Combine(repository, ".agent-studio"));
            File.WriteAllText(Path.Combine(repository, ".agent-studio", "project.yml"), definition);
            ExecutableScript.Write(Path.Combine(repository, ".agent-studio", "prepare"), "#!/bin/sh\nexit 0\n");
            await Git("add", ".");
        }
        await Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
            "commit", "--quiet", "--allow-empty", "-m", "initial");
        return new Studio(new(ProjectId, "demo", repository, "develop"), new(Path.Combine(_root, "store")), _clock) { RunsWindow = runsWindow };

        async Task Git(params string[] args)
        {
            var result = await ProcessRunner.RunAsync("git", args, repository, ct: CancellationToken.None);
            Assert.True(result.Success, result.StdErr);
        }
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }

    /// <summary>The Studio routes over the real run store and the real grant and custody rules.</summary>
    private sealed class Studio(PostMergeProjectTarget target, PostMergeRunStore store, TimeProvider clock) : HttpMessageHandler
    {
        public const string HostId = "runner-01";
        private PostMergeGrant? _grant;
        public PostMergeRunStore Store => store;
        public ConcurrentQueue<PostMergeClaimRequest> Claims { get; } = new();
        public bool BadGateway { get; set; }
        public bool RecordBeforeBadGateway { get; set; }
        public Action? OnReceipt { get; set; }
        /// <summary>Places the due window on this host, which then runs it.</summary>
        public bool RunsWindow { get; init; }
        /// <summary>Answers a renewal before the real rules do; null lets them answer.</summary>
        public Func<CancellationToken, Task<HttpResponseMessage?>>? GrantRenewal { get; set; }
        public Func<CancellationToken, Task<HttpResponseMessage?>>? CustodyRenewal { get; set; }
        public TimeSpan GrantDuration { get; set; } = PostMergeClaimProtocol.GrantDuration;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/runner/post-merge/projects") return Ok(new[] { target });
            if (path.EndsWith("/claim", StringComparison.Ordinal))
            {
                var claim = (await request.Content!.ReadFromJsonAsync<PostMergeClaimRequest>(ct))!;
                Claims.Enqueue(claim);
                var active = store.Read(target.ProjectId).ActiveRun;
                var custody = store.ReadCustody(target.ProjectId);
                if (!PostMergeSchedulingPolicy.MayClaimWindow(false, false,
                        active is not null && custody?.Owner == claim.RecoveryOwner,
                        active is null || PostMergeCustodyPolicy.MayReplace(active.StartedAtUtc, active.Kind, custody?.ExpiresAtUtc, clock.GetUtcNow()),
                        !claim.PlacementOnly, claim.PlacementOnly))
                    return new(HttpStatusCode.NoContent);
                return Ok(_grant = new(Guid.NewGuid().ToString("N"), clock.GetUtcNow() + GrantDuration) { PlacementOnly = claim.PlacementOnly });
            }
            if (path.EndsWith("/grant", StringComparison.Ordinal))
            {
                if (request.RequestUri.Query.Length > 0) return new(HttpStatusCode.NoContent);
                if (GrantRenewal is not null && await GrantRenewal(ct) is { } answer)
                {
                    if (answer.StatusCode == HttpStatusCode.Conflict) _grant = null;
                    return answer;
                }
                return Ok(_grant = _grant! with { ExpiresAtUtc = clock.GetUtcNow() + GrantDuration });
            }
            if (request.Method == HttpMethod.Get)
                return Ok(store.Read(target.ProjectId) with { WindowMinutes = 60, WindowMaxMerges = RunsWindow ? 1 : 9 });
            if (path.EndsWith("/placement", StringComparison.Ordinal)) return Ok(new PostMergePlacement(RunsWindow ? "run" : "closed"));
            if (!path.EndsWith("/runs", StringComparison.Ordinal)) return new(HttpStatusCode.NoContent);

            var run = (await request.Content!.ReadFromJsonAsync<PostMergeRunRecord>(ct))!;
            var owner = request.Headers.GetValues("X-Post-Merge-Owner").Single();
            var fence = long.Parse(request.Headers.GetValues("X-Post-Merge-Fence").Single());
            var current = store.ReadCustody(target.ProjectId);
            if (_grant is null) return new(HttpStatusCode.Conflict);
            if (_grant.PlacementOnly && !PostMergeCustodyPolicy.MaySettleWithoutExecution(run,
                    store.Read(target.ProjectId).ActiveRun, HostId, owner, fence, current?.RunId, current?.Owner, current?.Fence ?? 0))
                return new(HttpStatusCode.Conflict);
            if (request.Headers.TryGetValues("X-Post-Merge-Operation", out var operation))
            {
                if (CustodyRenewal is not null && await CustodyRenewal(ct) is { } answer) return answer;
                return store.RenewCustody(target.ProjectId, run.Id, owner, fence, clock.GetUtcNow(), operation.Single() == "recover",
                    request.Headers.TryGetValues("X-Post-Merge-Recovery-Id", out var ids) ? ids.Single() : null) is { } renewed
                    ? Ok(renewed) : new(HttpStatusCode.Conflict);
            }
            OnReceipt?.Invoke();
            if (BadGateway && !RecordBeforeBadGateway) return new(HttpStatusCode.BadGateway);
            var state = store.Record(target.ProjectId, run, owner, fence, clock.GetUtcNow());
            if (BadGateway) return new(HttpStatusCode.BadGateway);
            if (state is null) return new(HttpStatusCode.Conflict);
            var recorded = Ok(state);
            recorded.Headers.Add("X-Post-Merge-Fence", store.ReadCustody(target.ProjectId)!.Fence.ToString());
            return recorded;
        }

        private static HttpResponseMessage Ok(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
