using AgentStudio.CliHosting;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Threading.Channels;
using AgentRunner;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

public sealed class PostMergeHostSchedulerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "post-merge-host-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 3, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SchedulerReusesTheRunnerCredentialAndRegisteredClientIdentity()
    {
        var token = Guid.NewGuid().ToString("N");
        var options = new RunnerOptions
        {
            ServerUrl = "https://task-server.invalid/", PostMergeStateUrl = "https://studio.invalid/",
            RunnerId = "runner-id", RunnerName = "fixture", Hostname = "host", BackendName = "fixture",
            WorkDir = _root, BaseBranch = "main", AuthToken = token, ClientId = "configured-id",
        };
        using var http = PostMergeHostScheduler.CreateClient(options, "registered-client");
        Assert.Equal("https://studio.invalid/", http.BaseAddress!.ToString());
        Assert.Equal(token, http.DefaultRequestHeaders.Authorization!.Parameter);
        Assert.Equal("Bearer", http.DefaultRequestHeaders.Authorization.Scheme);
        Assert.Equal("registered-client", Assert.Single(http.DefaultRequestHeaders.GetValues("X-Client-Id")));
        Assert.Equal("runner-id", Assert.Single(http.DefaultRequestHeaders.GetValues("X-Principal-Consumer-Id")));
    }

    [Fact]
    public void MigratedHostUsesItsOwnDrainAndIgnoresTheRetiredLegacyDrain()
    {
        RunnerOptions Options(bool adapter) => new()
        {
            ServerUrl = "https://studio.invalid/", RunnerId = "runner-id", RunnerName = "fixture",
            Hostname = "host", BackendName = "fixture", WorkDir = _root, BaseBranch = "main",
            StateDir = Path.Combine(_root, "state"), HostAdapter = adapter,
        };
        var host = Options(true);
        var legacy = Options(false);
        CodingDrainGuard.RequestDrain(host.StateDir);
        Assert.True(PostMergeHostScheduler.IsDrained(legacy));
        Assert.False(PostMergeHostScheduler.IsDrained(host));
        HostRoleDrainControl.RequestDrain(host.StateDir, "coding");
        Assert.True(PostMergeHostScheduler.IsDrained(host));
        CodingDrainGuard.Clear(host.StateDir);
        Assert.False(PostMergeHostScheduler.IsDrained(legacy));
    }

    [Fact]
    public async Task ExcludedHostDoesNotPollAndAnUnreadableRepositoryLogsOnce()
    {
        var project = new PostMergeProjectTarget("PROJ-001", "one", Path.Combine(_root, "unavailable"), "develop");
        using var host = new FakeHost([project]);
        var logs = new List<string>();
        var clock = new Clock();
        var state = Path.Combine(_root, "state");
        PostMergeHostScheduler Scheduler(bool enabled) => new(() => Client(host), state, () => 1, [], clock, () => new(0.1, 0),
            logs.Add, new RunnerOptions
            {
                ServerUrl = "http://fake/", RunnerId = "runner-id", RunnerName = "fixture",
                Hostname = "host", BackendName = "fixture", WorkDir = _root, BaseBranch = "main",
                StateDir = state, PostMergeEnabled = enabled,
            });
        await Scheduler(false).TickAsync(default);
        Assert.Equal(0, host.Requests);
        Assert.Empty(logs);

        var enabled = Scheduler(true);
        for (var poll = 0; poll < 7; poll++)
        {
            await enabled.TickAsync(default);
            clock.UtcNow += TimeSpan.FromMinutes(1);
        }
        Assert.Equal(7, host.Requests); // Discovery only. Neither a Git checkout nor a server claim was attempted.
        Assert.Contains("repository access unavailable", Assert.Single(logs), StringComparison.Ordinal);
        Assert.False(Directory.Exists(state));
    }

    [Fact]
    public async Task ClaimConflictReportsTheOperationAndReasonToHostLogAndCapacityAdvertisement()
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]) { ClaimConflict = true };
        var logs = new List<string>();
        string? refusal = null;
        var scheduler = new PostMergeHostScheduler(() => Client(host), _root, () => 1, [], new Clock(),
            () => new(0.1, 0), logs.Add) { AdmissionChanged = reason => refusal = reason };
        await scheduler.TickAsync(default);
        await scheduler.TickAsync(default);

        const string message = "claim (409): Window grant belongs to another runner instance.";
        Assert.Equal($"post-merge project={target.ProjectId}: {message}", Assert.Single(logs));
        var options = new RunnerOptions
        {
            ServerUrl = "http://fake/", RunnerId = "runner", RunnerName = "fixture",
            Hostname = "host", BackendName = "fixture", WorkDir = _root, BaseBranch = "main",
        };
        var advertisement = RunnerCapabilityProbe.Advertise(options, gitPushReady: false,
            postMergeEnvelope: () => "worker", postMergeAdmissionRefusal: refusal);
        var capability = Assert.Single(advertisement, item => item.Key == CapabilityProtocol.CodingPostMerge);
        Assert.Equal("ready", capability.Status);
        Assert.Equal($"test-envelope=worker; {target.ProjectId} {message}", capability.Detail);
    }

    [Theory]
    [InlineData(false, 0, 0.1, false, false)]
    [InlineData(true, 1, 0.1, false, false)]
    [InlineData(true, 0, 2.0, false, false)]
    [InlineData(true, 1, 0.1, true, true)]
    [InlineData(true, 0, 2.0, true, true)]
    [InlineData(true, 1, 0.1, true, false)]
    [InlineData(false, 0, 0.1, true, true)]
    public async Task SchedulerUsesOnlyGrantedProjectsWithCapacity(bool busy, int occupiedSlots, double load,
        bool gateAvailableAtClaim, bool gateAvailableAtPlacement)
    {
        var targets = await CreateProjectsAsync();
        using var host = new FakeHost(targets)
        {
            GateConnected = gateAvailableAtPlacement,
            DenyPrimaryClaim = busy && !gateAvailableAtClaim,
            PrimaryPlacementOnly = busy && gateAvailableAtClaim,
            HoldFirstRun = !busy && !gateAvailableAtPlacement,
        };
        var peerRoot = Path.Combine(_root, "peer-state");
        var peerLogs = new List<string>();
        var peer = new PostMergeHostScheduler(() => Client(host, "peer"), peerRoot, () => 1, [], new Clock(),
            () => new(0.1, 0), peerLogs.Add);
        using var http = Client(host);
        var stateRoot = Path.Combine(_root, "state");
        var logs = new ConcurrentQueue<string>();
        var options = new RunnerOptions
        {
            ServerUrl = "http://fake/", RunnerId = "first", RunnerName = "fixture",
            Hostname = "first-host", BackendName = "fixture", WorkDir = _root, BaseBranch = "main",
            StateDir = stateRoot, HostAdapter = true,
        };
        var clock = new FakeTimeProvider(Now);
        var scheduler = new PostMergeHostScheduler(() => Client(host), stateRoot, () => 1, [], clock,
            () => new(load, occupiedSlots), logs.Enqueue, options);
        if (!host.DenyPrimaryClaim)
        {
            var tick = scheduler.TickAsync(default);
            try
            {
                if (host.HoldFirstRun)
                {
                    Assert.Same(host.FirstRunStarted.Task, await Task.WhenAny(tick, host.FirstRunStarted.Task));
                    await peer.TickAsync(default);
                    Assert.False(Directory.Exists(peerRoot));
                    Assert.Single(host.Runs);
                    Assert.False(host.Observations.ContainsKey(targets[1].ProjectId));

                    clock.Advance(TimeSpan.FromMinutes(1));
                    Assert.Equal(targets[1].ProjectId, await host.PlacementReleases.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)));
                    Assert.True(host.Observations[targets[1].ProjectId].Starved);
                    Assert.Single(host.Runs);
                    Assert.False(File.Exists(Path.Combine(stateRoot, "post-merge", targets[1].ProjectId, "tested.sha")));
                    Assert.False(tick.IsCompleted);
                }
            }
            finally
            {
                host.ReleaseFirstRun.TrySetResult();
                await tick;
            }
        }
        else
        {
            await scheduler.TickAsync(CancellationToken.None);
            Assert.Empty(host.Runs);
            Assert.Empty(host.Observations);
            Assert.False(Directory.Exists(stateRoot));
            return;
        }
        Assert.DoesNotContain(logs, line => line.Contains("IOException", StringComparison.Ordinal)
            || line.Contains("JsonException", StringComparison.Ordinal));
        Assert.Equal(2, host.Observations.Count);
        Assert.All(targets, target => Assert.True(Directory.Exists(Path.Combine(stateRoot, "post-merge", target.ProjectId, ".git"))));
        var placements = host.Placements.ToArray();
        var firstNightly = Array.FindIndex(placements, placement => placement.Kind == "nightly");
        if (busy && !gateAvailableAtPlacement)
        {
            Assert.Equal(-1, firstNightly);
            Assert.All(targets, target => Assert.Contains((target.ProjectId, "window"), placements));
            Assert.Empty(host.Runs);
            return;
        }
        Assert.True(firstNightly >= 0);
        Assert.All(targets, target => Assert.Contains((target.ProjectId, "window"), placements.Take(firstNightly)));
        if (gateAvailableAtClaim)
        {
            Assert.Empty(host.Runs);
            Assert.Equal(4, placements.Length); // A due window and nightly for each project.
            Assert.All(targets, target =>
                Assert.False(File.Exists(Path.Combine(stateRoot, "post-merge", target.ProjectId, "tested.sha"))));
            Assert.All(host.Observations.Values, observation => Assert.Equal(!gateAvailableAtPlacement, observation.Starved));
            return;
        }
        var beforeFirstNightly = host.Runs.TakeWhile(run => run.Kind != "nightly").ToArray();
        Assert.All(targets, target =>
        {
            Assert.Contains(beforeFirstNightly, run => run.Project == target.Project && run.Kind == "window" && run.Status == "green");
            Assert.Contains(host.Runs, run => run.Project == target.Project && run.Kind == "nightly" && run.Status == "green");
        });
        var before = host.Runs.Count;
        await scheduler.TickAsync(CancellationToken.None);
        Assert.Equal(before, host.Runs.Count);
        var restarted = new PostMergeHostScheduler(() => Client(host), stateRoot, () => 1, [], new Clock(),
            () => new(0.1, 0), logs.Enqueue);
        await restarted.TickAsync(CancellationToken.None);
        Assert.Equal(before, host.Runs.Count);
        var target = targets[0];
        var manual = new PostMergeRunOptions(target.Project, Path.Combine(stateRoot, "post-merge", target.ProjectId),
            "http://fake/", target.Branch, "origin", "unused", "nightly", 6, TimeSpan.Zero, 1, [], false);
        host.AllowManual = true;
        await new PostMergeRunCommand(manual, TextWriter.Null, new Clock(), http, () => new(0.1, 0))
            .ExecuteAsync(CancellationToken.None);
        host.AllowManual = false;
        Assert.Equal("skipped", host.Runs.Last().Status);
        Assert.Equal("nightly", host.Runs.Last().Kind);
        var checkout = manual.Checkout;
        var previouslyTested = File.ReadAllText(Path.Combine(checkout, "tested.sha"));
        await Git(target.RepositoryUrl, "checkout", "--quiet", "-b", "registered-branch");
        File.WriteAllText(Path.Combine(target.RepositoryUrl, "new-merge.txt"), "next merge");
        await Git(target.RepositoryUrl, "add", ".");
        await Git(target.RepositoryUrl, "commit", "--quiet", "-m", "next integration");
        var relocated = Path.Combine(_root, "relocated-origin");
        await Git(_root, "clone", "--quiet", "--branch", "registered-branch", target.RepositoryUrl, relocated);
        targets[0] = target with { RepositoryUrl = relocated, Branch = "registered-branch" };
        File.WriteAllText(Path.Combine(checkout, "merged.txt"), "tracked output left by the previous suite");
        await scheduler.TickAsync(CancellationToken.None);
        Assert.NotEqual(previouslyTested, File.ReadAllText(Path.Combine(checkout, "tested.sha")));
        Assert.Equal(relocated, (await Git(checkout, "remote", "get-url", "origin")).Trim());
        Assert.Equal("merged", File.ReadAllText(Path.Combine(checkout, "merged.txt")));
        Assert.Equal("green", host.Runs.Last().Status);
        Assert.Equal("window", host.Runs.Last().Kind);
        await Git(relocated, "config", "user.name", "Fixture");
        await Git(relocated, "config", "user.email", "fixture@example.invalid");
        File.WriteAllText(Path.Combine(relocated, "takeover.txt"), "another integration");
        await Git(relocated, "add", ".");
        await Git(relocated, "commit", "--quiet", "-m", "takeover");
        HostRoleDrainControl.RequestDrain(stateRoot, "coding");
        var requests = host.Requests;
        await scheduler.TickAsync(default);
        Assert.Equal(requests, host.Requests);
        await peer.TickAsync(default);
        Assert.True(File.Exists(Path.Combine(peerRoot, "post-merge", target.ProjectId, "tested.sha")));
        Assert.DoesNotContain(logs.Concat(peerLogs), message => message.Contains("receipt retry", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(30, 3, "nightly")]
    [InlineData(20, 3, "window")]
    [InlineData(30, 8, "nightly")]
    [InlineData(20, 8, "window")]
    [InlineData(30, 2, "window")]
    [InlineData(20, 2, "window")]
    [InlineData(24, 3, "window")]
    public async Task OnlyAnOverdueNightlyTakesTheNextTurnBeforeADueWindow(int age, int hour, string first)
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]);
        var clock = new FakeTimeProvider(Now.AddHours(hour - 3));
        host.NightlyReceipt(target, clock.GetUtcNow().AddHours(-age), "red");
        var scheduler = new PostMergeHostScheduler(() => Client(host), _root, () => 1, [], clock,
            () => new(0.1, 0), _ => { });

        await scheduler.TickAsync(default);

        Assert.Equal(first, host.Placements.First().Kind);
        Assert.Equal(hour == 3 || first == "nightly", host.Runs.Any(run => run.Status == "green" && run.Kind == "nightly"));
    }

    [Fact]
    public async Task OverdueNightlyReservesCapacityWithoutBypassingTheLoadLimit()
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]);
        host.NightlyReceipt(target, Now.AddHours(-30), "green");
        var wait = new ReservationWait(host, _root, target) { Load = 0.51 };
        await wait.TickAsync();
        Assert.DoesNotContain(host.Runs, run => run.Status == "running");
        Assert.Contains("load/core", wait.Reservation);
        Assert.Contains((target.ProjectId, "nightly"), host.Placements);
        wait.Load = 0.5;
        await wait.TickAsync();
        Assert.Equal("nightly", host.Runs.First(run => run.Status == "running").Kind);
        Assert.Null(wait.Reservation);
    }

    [Fact]
    public async Task OverdueAttemptsSurviveRestartAndOnlyTwoCanStartPerUtcDay()
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]) { NightlyInconclusive = true };
        var clock = new FakeTimeProvider(Now.AddHours(5));
        host.NightlyReceipt(target, clock.GetUtcNow().AddHours(-30), "green");
        for (var poll = 1; poll <= 3; poll++)
        {
            var restarted = new PostMergeHostScheduler(() => Client(host), _root, () => 1, [], clock,
                () => new(0.1, 0), _ => { });
            await restarted.TickAsync(default);
            Assert.Equal(Math.Min(poll, 2), host.Runs.Count(run => run.Kind == "nightly" && run.Status == "inconclusive"));
            clock.Advance(TimeSpan.FromMinutes(10));
        }
        clock.Advance(TimeSpan.FromDays(1));
        await new PostMergeHostScheduler(() => Client(host), _root, () => 1, [], clock,
            () => new(0.1, 0), _ => { }).TickAsync(default);
        Assert.Equal(3, host.Runs.Count(run => run.Kind == "nightly" && run.Status == "inconclusive"));
    }

    [Fact]
    public async Task OverdueNightlyFinishesWhileWindowsKeepArriving()
    {
        var targets = await CreateProjectsAsync();
        var window = targets[0];
        var nightly = targets[1];
        using var host = new FakeHost(targets);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new FakeTimeProvider(Now.AddHours(-1));
        host.NightlyReceipt(nightly, Now.AddHours(-30), "red");
        var scheduler = new PostMergeHostScheduler(() => Client(host), _root, () => 1, [], clock,
            () => new(0.1, 0), _ => { })
        {
            CommandExecutor = async (_, token) =>
            {
                if (host.Runs.Last().Kind == "nightly" && started.TrySetResult())
                    await release.Task.WaitAsync(token);
                return (0, false, "");
            },
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await scheduler.TickAsync(stop.Token);
        Assert.All(host.Placements, item => Assert.Equal("window", item.Kind));
        host.Placements.Clear();
        targets[1] = nightly with { NightlyPriority = true };
        await MergeAsync();
        clock.Advance(TimeSpan.FromHours(1));
        var tick = scheduler.TickAsync(stop.Token);
        try
        {
            Assert.Same(started.Task, await Task.WhenAny(started.Task, tick));
            Assert.Equal((nightly.ProjectId, "nightly"), host.Placements.First());
            for (var minute = 10; minute <= 30; minute += 10)
            {
                await MergeAsync();
                clock.Advance(TimeSpan.FromMinutes(10));
                Assert.Equal(window.ProjectId, await host.PlacementReleases.Reader.ReadAsync(stop.Token));
                Assert.Contains("nightly", host.Observations[window.ProjectId].AdmissionReason);
                Assert.False(tick.IsCompleted);
            }
        }
        finally
        {
            release.TrySetResult();
            await tick;
        }
        Assert.Contains(host.Runs, run => run.Project == nightly.Project && run.Kind == "nightly" && run.Status == "green"
            && run.StartedAtUtc == Now);
        await scheduler.TickAsync(stop.Token);
        Assert.Contains(host.Runs, run => run.Project == window.Project && run.Kind == "window" && run.Status == "green"
            && run.StartedAtUtc >= Now);

        async Task MergeAsync()
        {
            File.WriteAllText(Path.Combine(window.RepositoryUrl, "merge.txt"), Guid.NewGuid().ToString());
            await Git(window.RepositoryUrl, "add", ".");
            await Git(window.RepositoryUrl, "commit", "--quiet", "-m", "next integration");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DueWindowUsesGateOrTakesPriorityOverLocalNightly(bool gateConnected)
    {
        var targets = await CreateProjectsAsync();
        var nightlyProject = targets[0];
        var windowProject = targets[1];
        using var host = new FakeHost(targets)
        {
            HoldNightlyFor = nightlyProject.ProjectId,
            WindowGateProject = gateConnected ? windowProject.ProjectId : null,
        };
        host.NightlyReceipt(nightlyProject, Now.AddHours(-20), "red");
        var clock = new FakeTimeProvider(Now.AddHours(-1));
        var stateRoot = Path.Combine(_root, "state");
        var logs = new ConcurrentQueue<string>();
        var scheduler = new PostMergeHostScheduler(() => Client(host), stateRoot, () => 1, [], clock,
            () => new(0.1, 0), logs.Enqueue);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await scheduler.TickAsync(cancellation.Token);
        Assert.Equal(2, host.Runs.Count(run => run.Status == "green" && run.Kind == "window"));
        host.Placements.Clear();

        clock.Advance(TimeSpan.FromHours(1));
        var tick = scheduler.TickAsync(cancellation.Token);
        try
        {
            await host.FirstRunStarted.Task.WaitAsync(cancellation.Token);
            var heldNightly = Assert.Single(host.Runs, run => run.Status == "running" && run.Kind == "nightly");
            File.WriteAllText(Path.Combine(windowProject.RepositoryUrl, "new-merge.txt"), "new merge");
            await Git(windowProject.RepositoryUrl, "add", ".");
            await Git(windowProject.RepositoryUrl, "commit", "--quiet", "-m", "next integration");

            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(windowProject.ProjectId, await host.PlacementReleases.Reader.ReadAsync(cancellation.Token));
            Assert.Contains((windowProject.ProjectId, "window"), host.Placements);
            if (gateConnected)
            {
                Assert.False(tick.IsCompleted);
                Assert.DoesNotContain(host.Runs, run => run.Project == windowProject.Project && run.Status == "running"
                    && run.StartedAtUtc >= Now);
                return;
            }

            await tick.WaitAsync(TimeSpan.FromSeconds(10), cancellation.Token);
            Assert.DoesNotContain(host.Runs, run => run.Id == heldNightly.Id && run.Status != "running");
            Assert.True(File.Exists(Path.Combine(stateRoot, "post-merge", nightlyProject.ProjectId, ".post-merge-journal.json")));

            host.ReleaseFirstRun.TrySetResult();
            var restarted = new PostMergeHostScheduler(() => Client(host), stateRoot, () => 1, [], clock,
                () => new(0.1, 0), logs.Enqueue);
            await restarted.TickAsync(cancellation.Token);
            var receipts = host.Runs.ToArray();
            var recoveredNightly = Array.FindIndex(receipts, run => run.Id == heldNightly.Id && run.Status == "green");
            Assert.True(recoveredNightly >= 0);
            Assert.Contains(receipts.Take(recoveredNightly), run => run.Project == windowProject.Project
                && run.Kind == "window" && run.Status == "green" && run.StartedAtUtc >= Now);
            Assert.DoesNotContain(logs, line => line.Contains("Exception", StringComparison.Ordinal));
        }
        finally
        {
            host.ReleaseFirstRun.TrySetResult();
            await tick;
        }
    }

    [Fact]
    public async Task DueWindowReservesNextCodingSlotAndReportsSixHourWait()
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]);
        var clock = new FakeTimeProvider(Now.AddHours(7));
        var occupied = 1;
        var reserved = false;
        string? condition = null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = new PostMergeHostScheduler(() => Client(host), _root, () => 1, [], clock,
            () => new(0.1, occupied), _ => { })
        {
            CodingCapacityReserved = value => (reserved, condition) = (value is not null, value ?? condition),
            CommandExecutor = async (_, ct) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return (0, false, "");
            },
        };
        await scheduler.TickAsync(default);
        Assert.True(reserved);
        Assert.Equal("coding slots 1/1 in use, above the post-merge share of 50%", condition);
        Assert.Empty(host.Runs);
        Assert.Contains("Waiting 00.07:01:00", host.Observations[target.ProjectId].AdmissionReason);
        Assert.Contains("coding slots 1/1", host.Observations[target.ProjectId].AdmissionReason);
        occupied = 0;
        var tick = scheduler.TickAsync(default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Contains(host.Runs, receipt => receipt.Status == "running");
            Assert.False(tick.IsCompleted);
            Assert.False(reserved);
        }
        finally
        {
            release.TrySetResult();
            await tick;
        }
        Assert.Contains(host.Runs, receipt => receipt.Status == "green");
        Assert.False(reserved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DueWindowReservesOnlyAfterOtherProjectsRunEnds(bool reserveBeforeRun)
    {
        var targets = await CreateProjectsAsync();
        var active = targets[0];
        var waiting = targets[1];
        if (reserveBeforeRun) targets.Reverse();
        using var host = new FakeHost(targets) { HoldFirstRun = true };
        var clock = new Clock { UtcNow = Now.AddHours(7), PollDelay = TimeSpan.FromMilliseconds(100) };
        var occupied = reserveBeforeRun ? 1 : 0;
        var reservations = new ConcurrentQueue<bool>();
        var logs = new ConcurrentQueue<string>();
        string? refusal = null;
        var scheduler = new PostMergeHostScheduler(() => Client(host), _root, () => 1, [], clock,
            () => new(0.1, Volatile.Read(ref occupied)), logs.Enqueue)
        {
            AdmissionChanged = reason => refusal = reason,
            CodingCapacityReserved = value =>
            {
                reservations.Enqueue(value is not null);
                // In the first pass, draining coding lets the other project start.
                if (value is not null && reserveBeforeRun) Volatile.Write(ref occupied, 0);
            },
            CommandExecutor = (_, _) => Task.FromResult((0, false, "")),
        };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var tick = scheduler.TickAsync(cancellation.Token);
        try
        {
            await host.FirstRunStarted.Task.WaitAsync(cancellation.Token);
            Assert.Equal(active.ProjectId, Assert.Single(host.Runs).Project);
            if (reserveBeforeRun)
                Assert.Equal(waiting.ProjectId, await host.PlacementReleases.Reader.ReadAsync(cancellation.Token));

            // Observe the due window twice while the local suite owns the lane.
            for (var poll = 0; poll < 2; poll++)
                Assert.Equal(waiting.ProjectId, await host.PlacementReleases.Reader.ReadAsync(cancellation.Token));
            Assert.False(tick.IsCompleted);
            Assert.Single(host.Runs);
            Assert.Equal(reserveBeforeRun ? 1 : 0, reservations.Count(value => value));
            Assert.False(reservations.LastOrDefault());
            var reason = $"run of {active.ProjectId} active";
            Assert.Contains(reason, host.Observations[waiting.ProjectId].AdmissionReason);
            Assert.Equal($"{waiting.ProjectId} post-merge waiting: {reason}", refusal);
            Assert.Single(logs, line => line == $"post-merge project={waiting.ProjectId}: post-merge waiting: {reason}");
        }
        finally
        {
            Volatile.Write(ref occupied, 1);
            host.ReleaseFirstRun.TrySetResult();
            await tick;
        }

        if (reserveBeforeRun) await scheduler.TickAsync(cancellation.Token);
        Assert.Contains(host.Runs, run => run.Project == active.ProjectId && run.Status == "green");
        Assert.DoesNotContain(host.Runs, run => run.Project == waiting.ProjectId);
        Assert.True(reservations.Last());
        Assert.Null(refusal);
        Assert.Contains("coding slots 1/1", host.Observations[waiting.ProjectId].AdmissionReason);
    }

    [Fact]
    public async Task NonCooperativePlacementRecordsPendingReasonAndAllowsNextClaim()
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]) { HoldPlacementOnce = true };
        var clock = new FakeTimeProvider(Now.AddHours(5));
        var scheduler = new PostMergeHostScheduler(() => Client(host), _root, () => 1, [], clock,
            () => new(0.1, 0), _ => { });
        var tick = scheduler.TickAsync(default);
        await host.PlacementEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        clock.Advance(PostMergeDeadline.RequestLimit);
        await tick.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Empty(host.Runs);
        Assert.Contains("gate placement", host.Observations[target.ProjectId].AdmissionReason);
        Assert.Contains("exceeded its time limit", host.Observations[target.ProjectId].AdmissionReason);
        await scheduler.TickAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains(host.Runs, receipt => receipt.Status == "green");
    }

    [Fact]
    public async Task NonCooperativeCommandTimesOutAndReleasesCheckoutAndGrant()
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]);
        var clock = new FakeTimeProvider(Now.AddHours(5));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<(int, bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var logs = new ConcurrentQueue<string>();
        var calls = 0;
        var scheduler = new PostMergeHostScheduler(() => Client(host), _root, () => 1, [], clock,
            () => new(0.1, 0), logs.Enqueue)
        {
            CommandExecutor = (_, _) => Interlocked.Increment(ref calls) == 1
                ? Hold() : Task.FromResult((0, false, "")),
        };
        Task<(int, bool, string)> Hold() { entered.TrySetResult(); return never.Task; }
        var tick = scheduler.TickAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var running = Assert.Single(host.Runs, receipt => receipt.Status == "running");
        clock.Advance(TimeSpan.FromMinutes(1));
        await host.ActiveObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var observation = host.Observations[target.ProjectId];
        Assert.Equal(running.Id, observation.OwnerRunId);
        Assert.Contains(running.Id, observation.AdmissionReason);
        Assert.Contains("test command 1", observation.AdmissionReason);
        Assert.Contains("age 00.00:01:00", observation.AdmissionReason);
        clock.Advance(TimeSpan.FromHours(2));
        await tick.WaitAsync(TimeSpan.FromSeconds(30));
        var terminal = Assert.Single(host.Runs, receipt => receipt.Id == running.Id && receipt.Status == "inconclusive");
        Assert.Contains("exceeded its time limit", terminal.Reason);
        var path = Path.Combine(_root, "post-merge", target.ProjectId, ".post-merge-claim");
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        await scheduler.TickAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains(host.Runs, receipt => receipt.Id != running.Id && receipt.Status == "green");
        Assert.False(never.Task.IsCompleted);
    }

    [Fact]
    public async Task RunWhoseStepIgnoresCancellationEndsAtItsRunLimitAndReleasesTheCodingReservation()
    {
        // AGT-5237: a hung step kept a due window's reservation, and with it every coding claim, for twelve hours.
        var target = (await CreateProjectsAsync())[0];
        var armRunHang = 0;
        var hangNextProbe = 0;
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock = new ManualResetEventSlim();
        using var host = new FakeHost([target])
        {
            OnEscalationCheck = () => { if (Interlocked.Exchange(ref armRunHang, 0) == 1) Volatile.Write(ref hangNextProbe, 1); },
        };
        var clock = new FakeTimeProvider(Now.AddHours(5));
        var occupied = 1;
        var reserved = false;
        var logs = new ConcurrentQueue<string>();
        var scheduler = new PostMergeHostScheduler(() => Client(host), _root, () => 1, [], clock, () =>
        {
            if (Interlocked.Exchange(ref hangNextProbe, 0) == 1)
            {
                blocked.TrySetResult();
                unblock.Wait(); // A step that ignores cancellation.
            }
            return new(0.1, occupied);
        }, logs.Enqueue)
        {
            CodingCapacityReserved = value => reserved = value is not null,
            CommandExecutor = (_, _) => Task.FromResult((0, false, "")),
        };
        await scheduler.TickAsync(default);
        Assert.True(reserved);

        occupied = 0;
        Volatile.Write(ref armRunHang, 1);
        var tick = scheduler.TickAsync(default);
        var claim = Path.Combine(_root, "post-merge", target.ProjectId, ".post-merge-claim");
        try
        {
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(reserved);
            clock.Advance(PostMergeDeadline.WindowRunLimit + PostMergeDeadline.RunStopGrace);
            await tick.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.False(reserved);
            Assert.Contains(logs, line => line.Contains("exceeded its time limit of 3 hours: a step did not stop after cancellation",
                StringComparison.Ordinal));
            Assert.Contains(logs, line => line.Contains("checkout stays claimed until the step that ignored cancellation returns",
                StringComparison.Ordinal));
            Assert.Throws<IOException>(() => File.Open(claim, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
        }
        finally
        {
            unblock.Set();
            await tick.WaitAsync(TimeSpan.FromSeconds(30));
        }
        Assert.True(SpinWait.SpinUntil(() =>
        {
            try { File.Open(claim, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose(); return true; }
            catch (IOException) { return false; }
        }, TimeSpan.FromSeconds(30)), "The checkout claim was not released after the abandoned step returned.");
    }

    /// <summary>
    /// AGT-5344: two coding runners on one machine share the limit of five coding
    /// slots. The other runner always holds three slots because it keeps claiming
    /// Ready cards. The due window counts the slots its reservation holds, so it
    /// starts within the bound once this runner's own coding runs have ended.
    /// </summary>
    [Fact]
    public async Task DueWindowStartsWithinTheBoundWhileTheOtherHostKeepsClaiming()
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]);
        var clock = new FakeTimeProvider(Now.AddHours(7));
        var local = Directory.CreateDirectory(Path.Combine(_root, "runners", "coding-a")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_root, "runners", "coding-b")).FullName;
        void Occupy(string directory, int slots)
        {
            foreach (var file in Directory.GetFiles(directory, "*.slot.json")) File.Delete(file);
            for (var slot = 0; slot < slots; slot++) File.WriteAllText(Path.Combine(directory, $"CAR-{slot}.slot.json"), "{}");
        }
        var occupied = 3;
        Occupy(local, occupied);
        Occupy(other, 3);
        string? reservation = null;
        var conditions = new List<string>();
        var probe = PostMergeHostScheduler.HostProbe(() => occupied, () => [local, other]);
        var scheduler = new PostMergeHostScheduler(() => Client(host), _root, () => 5, [local, other], clock,
            () => probe() with { LoadPerCore = 0.1 }, _ => { })
        {
            CodingCapacityReserved = value =>
            {
                reservation = value;
                if (value is not null) conditions.Add(value);
            },
            CommandExecutor = (_, _) => Task.FromResult((0, false, "")),
        };
        var open = new HostResourceAdmissionDecision(5, "load/core 0.10 is below 0.85", 0.1);

        var started = TimeSpan.MinValue;
        for (var elapsed = TimeSpan.Zero; elapsed <= AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.CodingReservationBound; elapsed += TimeSpan.FromMinutes(1))
        {
            await scheduler.TickAsync(default);
            if (host.Runs.Any(run => run.Project == target.ProjectId)) { started = elapsed; break; }
            // One local coding run ends every ten minutes. This runner claims the next
            // Ready card only while its coding admission is open.
            if (elapsed.Minutes % 10 == 9) occupied--;
            if (occupied < 5 && HostAdmissionPolicy.ReservePostMergeCapacity(open, reservation).Admitted) occupied++;
            Occupy(local, occupied);
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.InRange(started, TimeSpan.Zero, AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.CodingReservationBound);
        Assert.Contains(host.Runs, run => run.Project == target.ProjectId && run.Status == "green");
        Assert.Equal("coding slots 3/5 in use, above the post-merge share of 50%", conditions[0]);
        Assert.Null(reservation);
    }

    /// <summary>
    /// AGT-5344: a reservation that keeps coding slots closed for the bound without
    /// its window starting yields; the host takes coding work again, and the window
    /// keeps its place and reserves again after the same time.
    /// </summary>
    [Fact]
    public async Task ReservationWithoutStartWithinTheBoundYieldsToCodingWorkAndKeepsTheWindow()
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]);
        var clock = new FakeTimeProvider(Now.AddHours(5));
        var occupied = 1;
        string? reservation = null;
        var logs = new ConcurrentQueue<string>();
        var scheduler = new PostMergeHostScheduler(() => Client(host), _root, () => 1, [], clock,
            () => new(0.1, occupied), logs.Enqueue)
        {
            CodingCapacityReserved = value => reservation = value,
            CommandExecutor = (_, _) => Task.FromResult((0, false, "")),
        };
        var open = new HostResourceAdmissionDecision(1, "load/core 0.10 is below 0.85", 0.1);
        await scheduler.TickAsync(default);
        Assert.Equal("coding slots 1/1 in use, above the post-merge share of 50%", reservation);
        Assert.False(HostAdmissionPolicy.ReservePostMergeCapacity(open, reservation).Admitted);

        clock.Advance(AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.CodingReservationBound - TimeSpan.FromMinutes(1));
        await scheduler.TickAsync(default);
        Assert.False(scheduler.YieldOverdueReservation());
        Assert.NotNull(reservation);

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(scheduler.YieldOverdueReservation());
        Assert.Null(reservation);
        Assert.Contains(logs, line => line.StartsWith($"post-merge project={target.ProjectId}: coding reservation yielded "
            + "after 50 minutes without a start (bound 50 minutes), waiting for: coding slots 1/1 in use, "
            + "above the post-merge share of 50%; coding work resumes until ", StringComparison.Ordinal));

        // During the yield the host takes coding work while the window stays pending.
        clock.Advance(TimeSpan.FromMinutes(1));
        await scheduler.TickAsync(default);
        Assert.Null(reservation);
        Assert.True(HostAdmissionPolicy.ReservePostMergeCapacity(open, reservation).Admitted);
        Assert.Empty(host.Runs);
        Assert.Contains("coding slots 1/1", host.Observations[target.ProjectId].AdmissionReason);

        // After the yield the window reserves again and starts once the slot is free.
        clock.Advance(AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.CodingReservationBound);
        await scheduler.TickAsync(default);
        Assert.NotNull(reservation);
        occupied = 0;
        await scheduler.TickAsync(default);
        Assert.Contains(host.Runs, run => run.Project == target.ProjectId && run.Status == "green");
        Assert.Null(reservation);
    }

    /// <summary>
    /// AGT-5532: with the coding slots within the share only the machine load is missing,
    /// which the reservation cannot lower. It ends after ten minutes, the host takes coding
    /// work for the usual yield, and the window starts in it once the load falls.
    /// </summary>
    [Fact]
    public async Task ReservationWaitingForTheLoadAloneYieldsAfterTenMinutesAndTheWindowStartsDuringTheYield()
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]);
        var wait = new ReservationWait(host, _root, target) { Occupied = 2, Load = 1.21 };
        await wait.TickAsync();
        Assert.Equal("load/core 1.21, above the limit of 0.50", wait.Reservation);
        Assert.False(wait.HostAdmitsCoding);

        await wait.AdvanceAsync(9);
        Assert.False(wait.HostAdmitsCoding);
        await wait.AdvanceAsync(1);
        Assert.True(wait.HostAdmitsCoding);
        Assert.StartsWith($"post-merge project={target.ProjectId}: coding reservation yielded after 10 minutes without a start "
            + "(bound 10 minutes), waiting for: load/core 1.21, above the limit of 0.50; coding work resumes until 2026-11-22T09:00:00Z",
            Assert.Single(wait.Yields), StringComparison.Ordinal);

        // The yield lasts as long as after a wait for slots, and the window keeps its place in it.
        await wait.AdvanceAsync(49);
        Assert.True(wait.HostAdmitsCoding);
        Assert.Empty(host.Runs);
        wait.Load = 0.4;
        await wait.TickAsync();
        Assert.Contains(host.Runs, run => run.Project == target.ProjectId && run.Status == "green");
        Assert.True(wait.HostAdmitsCoding);
        Assert.Single(wait.Yields);
    }

    [Fact]
    public async Task ReservationWaitingForTheLoadAloneReservesAgainAfterTheFullYield()
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]);
        var wait = new ReservationWait(host, _root, target) { Occupied = 0, Load = 1.21 };
        await wait.TickAsync();
        await wait.AdvanceAsync(10 + 49);
        Assert.True(wait.HostAdmitsCoding);
        await wait.AdvanceAsync(1);
        Assert.False(wait.HostAdmitsCoding);
        // The new reservation measures its own load wait.
        await wait.AdvanceAsync(9);
        Assert.False(wait.HostAdmitsCoding);
        await wait.AdvanceAsync(1);
        Assert.True(wait.HostAdmitsCoding);
    }

    [Theory]
    [InlineData(0.1)]
    [InlineData(1.21)]
    public async Task ReservationWaitingForSlotsYieldsAfterFiftyMinutesAtAnyLoad(double load)
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]);
        var wait = new ReservationWait(host, _root, target) { Occupied = 3, Load = load };
        await wait.TickAsync();
        await wait.AdvanceAsync(49);
        Assert.False(wait.HostAdmitsCoding);
        await wait.AdvanceAsync(1);
        Assert.True(wait.HostAdmitsCoding);
        Assert.Contains("yielded after 50 minutes without a start (bound 50 minutes), waiting for: coding slots 3/5 in use",
            Assert.Single(wait.Yields));
    }

    [Fact]
    public async Task LoadWaitStartsWhenTheWaitChangesFromSlotsToLoad()
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]);
        var wait = new ReservationWait(host, _root, target) { Occupied = 3, Load = 1.21 };
        await wait.TickAsync();
        await wait.AdvanceAsync(19);
        wait.Occupied = 2;
        await wait.AdvanceAsync(1);
        await wait.AdvanceAsync(9);
        Assert.False(wait.HostAdmitsCoding);
        await wait.AdvanceAsync(1);
        Assert.True(wait.HostAdmitsCoding);
        Assert.Contains("yielded after 30 minutes without a start (bound 10 minutes)", Assert.Single(wait.Yields));
    }

    /// <summary>The refusal arrives in the very poll in which the load wait would reach its bound.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadWaitStartsFromZeroWhenAnotherConditionRefusesAgain(bool memory)
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]);
        var wait = new ReservationWait(host, _root, target) { Occupied = 2, Load = 1.21 };
        await wait.TickAsync();
        await wait.AdvanceAsync(9);
        if (memory) wait.Memory = "memory available 10%";
        else wait.Occupied = 3;
        await wait.AdvanceAsync(1);
        Assert.False(wait.HostAdmitsCoding);

        (wait.Occupied, wait.Memory) = (2, null);
        await wait.AdvanceAsync(1);
        await wait.AdvanceAsync(9);
        Assert.False(wait.HostAdmitsCoding);
        await wait.AdvanceAsync(1);
        Assert.True(wait.HostAdmitsCoding);
        Assert.Contains("yielded after 21 minutes without a start (bound 10 minutes)", Assert.Single(wait.Yields));
    }

    [Theory]
    [InlineData(1.5, true)]
    [InlineData(0.5, false)]
    public async Task WindowStartsUpToTheLoadLimitOfItsHost(double limit, bool starts)
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]);
        var wait = new ReservationWait(host, _root, target, Options(limit)) { Load = 1.2 };
        await wait.TickAsync();

        Assert.Equal(limit, Assert.Single(host.Claims).MaxLoadPerCore);
        Assert.Equal(starts, host.Runs.Any(run => run.Status == "green"));
        if (starts) return;
        Assert.Equal("load/core 1.20, above the limit of 0.50", host.Observations[target.ProjectId].AdmissionReason);
        Assert.Equal("load/core 1.20, above the limit of 0.50", wait.Reservation);
    }

    [Theory]
    [InlineData(2.0, 0, null, "load/core 2.00, above the limit of 1.50")]
    [InlineData(2.0, 2, null, "load/core 2.00, above the limit of 1.50")]
    [InlineData(0.1, 0, "memory available 10%", "memory available 10%")]
    [InlineData(0.1, 5, null, "coding slots 5/5 in use, above the post-merge share of 50%")]
    public async Task DedicatedHostReservesNoCodingSlotWhileItWaitsAndNamesTheCondition(
        double load, int occupied, string? memory, string reason)
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]);
        var wait = new ReservationWait(host, _root, target, Options(1.5, dedicated: true))
            { Load = load, Occupied = occupied, Memory = memory };
        await wait.TickAsync();
        for (var minute = 0; minute < 60; minute++)
        {
            Assert.True(wait.HostAdmitsCoding);
            await wait.AdvanceAsync(1);
        }

        Assert.False(wait.EverReserved);
        Assert.Empty(wait.Yields);
        Assert.All(host.Claims, claim => Assert.True(claim.Dedicated));
        // The runner puts the age in front of a reason after six hours.
        Assert.EndsWith(": " + reason, host.Observations[target.ProjectId].AdmissionReason);
        Assert.Empty(host.Runs);

        (wait.Load, wait.Occupied, wait.Memory) = (1.2, 0, null);
        await wait.TickAsync();
        Assert.Contains(host.Runs, run => run.Status == "green");
    }

    [Fact]
    public async Task DedicatedHostThatRunsAnotherProjectIsNamedAsTheWaitingReason()
    {
        var targets = await CreateProjectsAsync();
        using var host = new FakeHost(targets) { HoldFirstRun = true };
        var clock = new Clock { UtcNow = Now.AddHours(7), PollDelay = TimeSpan.FromMilliseconds(100) };
        var scheduler = new PostMergeHostScheduler(() => Client(host), _root, () => 1, [], clock,
            () => new(0.1, 0), _ => { }, Options(1.5, dedicated: true))
            { CommandExecutor = (_, _) => Task.FromResult((0, false, "")) };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var tick = scheduler.TickAsync(cancellation.Token);
        try
        {
            Assert.Equal(targets[1].ProjectId, await host.PlacementReleases.Reader.ReadAsync(cancellation.Token));
            Assert.EndsWith($": window waits for dedicated host heavy-host: run of {targets[0].ProjectId} active",
                host.Observations[targets[1].ProjectId].AdmissionReason);
        }
        finally
        {
            host.ReleaseFirstRun.TrySetResult();
            await tick;
        }
    }

    [Fact]
    public async Task DedicatedContainerDrainsBothCardsBeforeStartingTheWindow()
    {
        if (!OperatingSystem.IsLinux()) return;
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]);
        var wait = new ReservationWait(host, _root, target, ContainerOptions()) { Occupied = 2, Load = 0.1 };

        await wait.TickAsync();
        const string reason = "container is busy: 2 coding cards running, the check needs an empty container";
        Assert.False(wait.HostAdmitsCoding);
        Assert.Equal(reason, wait.Reservation);
        Assert.Equal(reason, host.Observations[target.ProjectId].AdmissionReason);
        Assert.Contains($"post-merge project={target.ProjectId}: post-merge waiting: {reason}", wait.Logs);
        Assert.True(Assert.Single(host.Claims).PlacementOnly);

        wait.Occupied = 1;
        await wait.AdvanceAsync(1);
        Assert.False(wait.HostAdmitsCoding);
        Assert.Contains("1 coding card running", wait.Reservation);
        Assert.Empty(host.Runs);

        wait.Occupied = 0;
        await wait.AdvanceAsync(1);
        Assert.Contains(host.Runs, run => run.Status == "green");
        Assert.True(wait.HostAdmitsCoding);
    }

    [Fact]
    public async Task DedicatedContainerYieldsItsNextClaimForTheFullYieldWhileACardStillRuns()
    {
        var target = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([target]);
        var wait = new ReservationWait(host, _root, target, ContainerOptions()) { Occupied = 1, Load = 1.6 };
        await wait.TickAsync();
        var bound = PostMergeSchedulingPolicy.CodingReservationBound;
        var minute = TimeSpan.FromMinutes(1);
        await wait.PollAfterAsync(bound - minute);
        Assert.False(wait.HostAdmitsCoding);
        Assert.All(host.Claims, claim => Assert.True(claim.Dedicated));

        await wait.PollAfterAsync(minute);
        Assert.True(wait.HostAdmitsCoding);
        Assert.False(host.Claims.Last().Dedicated);
        Assert.True(host.Claims.Last().PlacementOnly);
        Assert.Single(wait.Yields);
        await wait.PollAfterAsync(bound - minute);
        Assert.False(host.Claims.Last().Dedicated);
        Assert.True(wait.HostAdmitsCoding);
        Assert.Empty(host.Runs);

        await wait.PollAfterAsync(minute);
        Assert.True(host.Claims.Last().Dedicated);
        Assert.False(wait.HostAdmitsCoding);
    }

    private RunnerOptions ContainerOptions()
    {
        var options = Options(1.5, dedicated: true);
        options.CheckContainer = new PostMergeContainer(_root);
        File.WriteAllText(Path.Combine(_root, "memory.max"), WorkerResourceEnvelope.FullSuiteFallbackBytes.ToString());
        File.WriteAllText(Path.Combine(_root, "cgroup.procs"), "");
        return options;
    }

    [Fact]
    public async Task Container_scheduler_checks_limits_and_closes_claims_for_the_entire_suite()
    {
        if (!OperatingSystem.IsLinux()) return;
        var project = (await CreateProjectsAsync())[0];
        using var host = new FakeHost([project]);
        var options = ContainerOptions();
        var role = Assert.IsType<PostMergeContainer>(options.CheckContainer);
        string? Detail() => Assert.Single(RunnerCapabilityProbe.Advertise(options, false),
            item => item.Key == CapabilityProtocol.CodingPostMerge).Detail;
        var limit = Path.Combine(_root, "memory.max");
        File.WriteAllText(limit, "8192");
        var occupied = 1;
        var executions = 0;
        var scheduler = new PostMergeHostScheduler(() => Client(host), _root, () => 5, [], new FakeTimeProvider(Now.AddHours(5)),
            () => new(0.1, occupied), _ => { }, options)
        {
            CommandExecutor = (_, _) =>
            {
                Assert.Null(role.TryClaimCoding());
                executions++;
                return Task.FromResult((0, false, ""));
            },
        };
        Assert.Equal("test-envelope=container", Detail());
        await scheduler.TickAsync(default);
        Assert.True(Assert.Single(host.Claims).PlacementOnly);
        Assert.Empty(host.Runs);
        occupied = 0;
        await scheduler.TickAsync(default);
        Assert.StartsWith("test-envelope=unavailable; ", Detail());
        Assert.Contains("8192", Detail());
        Assert.Contains(WorkerResourceEnvelope.FullSuiteFallbackBytes.ToString(), Detail());
        Assert.Empty(host.Runs);
        File.WriteAllText(limit, WorkerResourceEnvelope.FullSuiteFallbackBytes.ToString());
        await scheduler.TickAsync(default);
        Assert.False(host.Claims.Last().Dedicated);
        Assert.Equal("test-envelope=container", Detail());
        await scheduler.TickAsync(default);
        Assert.True(executions > 0);
        Assert.Contains(host.Runs, receipt => receipt is { Status: "green", Envelope.CgroupKind: "container" });
        using var next = role.TryClaimCoding();
        Assert.NotNull(next);
    }

    private RunnerOptions Options(double limit, bool dedicated = false) => new()
    {
        ServerUrl = "http://fake/", RunnerId = "runner-id", RunnerName = "fixture", Hostname = "heavy-host",
        BackendName = "fixture", WorkDir = _root, BaseBranch = "main", StateDir = _root,
        PostMergeMaxLoadPerCore = limit, PostMergeDedicated = dedicated,
    };

    /// <summary>One due window on a host with five coding slots, polled once a minute.</summary>
    private sealed class ReservationWait
    {
        private readonly FakeTimeProvider _clock = new(Now.AddHours(5));
        private readonly ConcurrentQueue<string> _logs = new();
        private readonly PostMergeHostScheduler _scheduler;

        public ReservationWait(FakeHost host, string root, PostMergeProjectTarget target, RunnerOptions? options = null)
        {
            _scheduler = new(() => Client(host), root, () => 5, [], _clock, () => new(Load, Occupied), _logs.Enqueue, options)
            {
                CodingCapacityReserved = value => { Reservation = value; EverReserved |= value is not null; },
                MemoryRefusal = () => Memory,
                CommandExecutor = (_, _) => Task.FromResult((0, false, "")),
            };
            Yields = _logs.Where(line => line.StartsWith($"post-merge project={target.ProjectId}: coding reservation yielded",
                StringComparison.Ordinal));
        }

        public int Occupied { get; set; }
        public double Load { get; set; }
        public string? Memory { get; set; }
        public string? Reservation { get; private set; }
        public bool EverReserved { get; private set; }
        public IEnumerable<string> Logs => _logs;
        public IEnumerable<string> Yields { get; }

        public bool HostAdmitsCoding => HostAdmissionPolicy.ReservePostMergeCapacity(
            new HostResourceAdmissionDecision(1, "load/core is below 0.85", Load), Reservation).Admitted;

        public Task TickAsync() => _scheduler.TickAsync(default);

        public Task PollAfterAsync(TimeSpan elapsed)
        {
            _clock.Advance(elapsed);
            return TickAsync();
        }

        public async Task AdvanceAsync(int minutes)
        {
            for (var minute = 0; minute < minutes; minute++)
                await PollAfterAsync(TimeSpan.FromMinutes(1));
        }
    }

    private async Task<List<PostMergeProjectTarget>> CreateProjectsAsync()
    {
        Directory.CreateDirectory(_root);
        var targets = new List<PostMergeProjectTarget>();
        foreach (var (id, branch) in new[] { ("PROJ-001", "develop"), ("PROJ-002", "integration") })
        {
            var repository = Path.Combine(_root, id);
            await Git(_root, "init", "--quiet", "-b", branch, repository);
            await Git(repository, "config", "user.name", "Fixture");
            await Git(repository, "config", "user.email", "fixture@example.invalid");
            Directory.CreateDirectory(Path.Combine(repository, ".agent-studio"));
            File.WriteAllText(Path.Combine(repository, ".agent-studio", "project.yml"), """
                schemaVersion: 1
                stack: [custom]
                toolVersions:
                commands:
                  prepare: .agent-studio/prepare
                  build:
                    - "git rev-parse HEAD > tested.sha"
                  test:
                    - "git status --porcelain --untracked-files=no"
                  lint:
                testSuites:
                  - id: routine
                    category: routine
                    expectedDurationSeconds: 5
                    command: "git status --porcelain --untracked-files=no"
                cachePaths:
                capabilities: [git]
                """);
            var prepare = Path.Combine(repository, ".agent-studio", "prepare");
            ExecutableScript.Write(prepare, "#!/bin/sh\nexit 0\n");
            await Git(repository, "add", ".");
            await Git(repository, "commit", "--quiet", "-m", "initial");
            // A later first-parent integration commit is the untested merge window.
            File.WriteAllText(Path.Combine(repository, "merged.txt"), "merged");
            await Git(repository, "add", ".");
            await Git(repository, "commit", "--quiet", "-m", "integrated");
            targets.Add(new(id, id, repository, branch));
        }
        return targets;
    }

    private static HttpClient Client(HttpMessageHandler handler, string? clientId = null)
    {
        var http = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("http://fake/") };
        if (clientId is not null) http.DefaultRequestHeaders.Add("X-Client-Id", clientId);
        return http;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = Now;
        public TimeSpan? PollDelay { get; init; }
        public override DateTimeOffset GetUtcNow() => UtcNow;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => base.CreateTimer(callback, state, dueTime == TimeSpan.FromMinutes(1) ? PollDelay ?? dueTime : dueTime, period);
    }

    private sealed class FakeHost(IReadOnlyList<PostMergeProjectTarget> targets) : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, PostMergeGrant> _grants = new();
        private int _requests;
        public int Requests => _requests;
        public bool HoldFirstRun { get; init; }
        public bool HoldPlacementOnce { get; init; }
        public TaskCompletionSource PlacementEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<HttpResponseMessage> _neverPlacement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool NightlyInconclusive { get; init; }
        public void NightlyReceipt(PostMergeProjectTarget project, DateTimeOffset at, string status)
            => Runs.Enqueue(new(Guid.NewGuid().ToString("N"), project.Project, "nightly", new string('a', 40),
                null, null, null, 0, [], [], status, at, at.AddMinutes(30)));

        public string? HoldNightlyFor { get; init; }
        public string? WindowGateProject { get; init; }
        public TaskCompletionSource FirstRunStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstRun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ActiveObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<string> PlacementReleases { get; } = Channel.CreateUnbounded<string>();
        public bool GateConnected { get; init; }
        public bool DenyPrimaryClaim { get; init; }
        public bool ClaimConflict { get; init; }
        public bool PrimaryPlacementOnly { get; init; }
        public ConcurrentQueue<(string ProjectId, string Kind)> Placements { get; } = new();
        public ConcurrentQueue<PostMergeClaimRequest> Claims { get; } = new();
        public bool AllowManual { get; set; }
        public Action? OnEscalationCheck { get; init; }
        public ConcurrentQueue<PostMergeRunRecord> Runs { get; } = new();
        public ConcurrentDictionary<string, PostMergeWindowObservation> Observations { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/runner/post-merge/projects")
                return Json(request.Headers.Contains("X-Client-Id") ? targets.Take(1).ToArray() : targets);
            var project = path.Split('/')[5];
            if (path.EndsWith("/claim", StringComparison.Ordinal))
            {
                if (ClaimConflict)
                {
                    var denied = new HttpResponseMessage(HttpStatusCode.Conflict);
                    denied.Headers.Add(PostMergeClaimProtocol.RefusalHeader, "Window grant belongs to another runner instance.");
                    return denied;
                }
                var primary = !request.Headers.Contains("X-Client-Id");
                var claim = (await request.Content!.ReadFromJsonAsync<PostMergeClaimRequest>(ct))!;
                Claims.Enqueue(claim);
                var lease = new PostMergeGrant(Guid.NewGuid().ToString("N"), Now.AddMinutes(3))
                {
                    PlacementOnly = claim.PlacementOnly || primary && PrimaryPlacementOnly,
                };
                if (primary && DenyPrimaryClaim || !_grants.TryAdd(project, lease)) return new(HttpStatusCode.NoContent);
                return Json(lease);
            }
            var grant = _grants.GetValueOrDefault(project);
            var ownsGrant = request.Headers.TryGetValues(PostMergeClaimProtocol.GrantHeader, out var headers)
                && grant?.Id == headers.Single();
            if (!ownsGrant && !AllowManual) return new(HttpStatusCode.Conflict);
            if (path.EndsWith("/grant", StringComparison.Ordinal))
            {
                if (request.RequestUri.Query != "?release=true") return Json(grant!);
                _grants.TryRemove(project, out _);
                if (grant!.PlacementOnly) PlacementReleases.Writer.TryWrite(project);
                return new(HttpStatusCode.NoContent);
            }
            if (path.EndsWith("/placement", StringComparison.Ordinal))
            {
                var kind = request.RequestUri.Query["?kind=".Length..];
                Placements.Enqueue((project, kind));
                if (HoldPlacementOnce && PlacementEntered.TrySetResult()) return await _neverPlacement.Task;
                var useGate = GateConnected || grant?.PlacementOnly == true && kind == "window" && project == WindowGateProject;
                return Json(new PostMergePlacement(useGate ? "gate" : "run"));
            }
            if (path.EndsWith("/escalation-check", StringComparison.Ordinal))
            {
                OnEscalationCheck?.Invoke();
                return new(HttpStatusCode.NoContent);
            }
            if (path.EndsWith("/window", StringComparison.Ordinal))
            {
                Observations[project] = (await request.Content!.ReadFromJsonAsync<PostMergeWindowObservation>(ct))!;
                if (Observations[project].OwnerRunId is not null) ActiveObserved.TrySetResult();
                return new(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Get)
            {
                var green = Runs.LastOrDefault(run => run.Project == project && run.Status == "green");
                var last = Runs.LastOrDefault(run => run.Project == project);
                return Json(PostMergeProjectState.Empty(project) with { LastGreenSha = green?.TipSha,
                    ActiveRun = last?.Status == "running" ? last : null,
                    LastWindowTipSha = green?.TipSha, Runs = Runs.Where(run => run.Project == project).ToArray(),
                    WindowMinutes = GateConnected ? 60 : 0, WindowMaxMerges = 1 });
            }
            if (grant?.PlacementOnly == true) return new(HttpStatusCode.Conflict);
            if (request.Headers.Contains("X-Post-Merge-Operation"))
                return Json(new { Fence = 1, ExpiresAtUtc = Now.AddHours(1) });
            var run = (await request.Content!.ReadFromJsonAsync<PostMergeRunRecord>(ct))!;
            if (NightlyInconclusive && run.Kind == "nightly" && run.Status == "green")
                run = run with { Status = "inconclusive" };
            Runs.Enqueue(run);
            if (HoldFirstRun && Runs.Count == 1 || run.Kind == "nightly" && run.Status == "running" && project == HoldNightlyFor)
            {
                FirstRunStarted.TrySetResult();
                await ReleaseFirstRun.Task.WaitAsync(ct);
            }
            var recorded = Json(PostMergeProjectState.Empty(project));
            if (run.Status == "running") recorded.Headers.Add("X-Post-Merge-Fence", "1");
            return recorded;
        }
        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }

    private static async Task<string> Git(string directory, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, directory,
            environment: new Dictionary<string, string?> { ["GIT_AUTHOR_DATE"] = "2026-11-22T02:59:00Z",
                ["GIT_COMMITTER_DATE"] = "2026-11-22T02:59:00Z" }, ct: CancellationToken.None);
        Assert.True(result.Success, result.StdErr);
        return result.StdOut;
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
