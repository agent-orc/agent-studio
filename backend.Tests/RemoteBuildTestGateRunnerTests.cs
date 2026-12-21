using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class RemoteBuildTestGateRunnerTests
{
    private const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public async Task RelocationHookDispatchesOnlyTheHeldCardAndRetainsExactEvidence()
    {
        var primary = new RecordingTransport();
        var healthy = new RecordingTransport();
        var sections = new List<string>();
        var runner = new RemoteBuildTestGateRunner(primary, NullLogger<RemoteBuildTestGateRunner>.Instance)
        {
            RelocationTransportFactory = section => { sections.Add(section); return healthy; },
        };
        var request = Request() with { Project = "Fixture", JobId = "held" };
        using (new GateEnvironmentRelocationScope("RemoteGate:ShardHosts:0", "shard-0", "Fixture", "held"))
        {
            var result = await runner.RunAsync(request, [], null, PostStepMode.Fail,
                TimeSpan.FromMinutes(1), CancellationToken.None);
            Assert.Equal(BuildTestGateVerdict.Ok, result.Verdict);
            Assert.Equal(Sha, healthy.Request!.ExpectedSha);
            Assert.True(healthy.Request.DisableVerdictCache);
            await runner.RunAsync(request with { JobId = "other" }, [], null, PostStepMode.Fail,
                TimeSpan.FromMinutes(1), CancellationToken.None);
        }
        await runner.RunAsync(request, [], null, PostStepMode.Fail, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(["RemoteGate:ShardHosts:0"], sections);
        Assert.Equal(1, healthy.Calls);
        Assert.Equal(2, primary.Calls);
        Assert.False(primary.Request!.DisableVerdictCache);
    }

    [Fact]
    public async Task RelocationHookRetainsTheExactSubjectEvidenceFence()
    {
        var primary = new RecordingTransport();
        var healthy = new RecordingTransport { Result = Passed() with { TestedSha = new string('b', 40) } };
        var runner = new RemoteBuildTestGateRunner(primary, NullLogger<RemoteBuildTestGateRunner>.Instance)
        {
            RelocationTransportFactory = _ => healthy,
        };
        using var placement = new GateEnvironmentRelocationScope("RemoteGate:ShardHosts:0", "shard-0", "Fixture", "held");
        var result = await runner.RunAsync(Request() with { Project = "Fixture", JobId = "held" },
            [], null, PostStepMode.Fail, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(BuildTestGateFailureKind.MissingSource, result.FailureKind);
        Assert.Equal(0, primary.Calls);
    }

    [Fact]
    public async Task RelocationRefusesASectionWhoseHostNoLongerMatchesTheReservation()
    {
        var healthy = new RecordingTransport();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RemoteGate:ShardHosts:0:SshHost"] = "replaced-gate",
        }).Build();
        var runner = new RemoteBuildTestGateRunner(new RecordingTransport(), NullLogger<RemoteBuildTestGateRunner>.Instance,
            configuration: configuration)
        {
            RelocationTransportFactory = _ => healthy,
        };
        using var placement = new GateEnvironmentRelocationScope("RemoteGate:ShardHosts:0", "shard-0", "Fixture", "held");
        var result = await runner.RunAsync(Request() with { Project = "Fixture", JobId = "held" },
            [], null, PostStepMode.Fail, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(BuildTestGateFailureKind.Environment, result.FailureKind);
        Assert.Equal(0, healthy.Calls);
    }

    [Fact]
    public void Pinned_relocation_options_refuse_a_replaced_section_host()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RemoteGate:WorkerPath"] = "/opt/agentstudio/worker",
            ["RemoteGate:ShardHosts:0:SshHost"] = "replaced-gate",
        }).Build();
        Assert.Equal("replaced-gate", RemoteGateOptions.Read(configuration, "RemoteGate:ShardHosts:0").Host);
        Assert.Throws<InvalidOperationException>(() =>
            RemoteGateOptions.Read(configuration, "RemoteGate:ShardHosts:0", pinnedHost: "shard-0"));
    }

    [Fact]
    public void Gate_slot_report_uses_the_configured_budget_and_observed_SSH_reachability()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 16, 8, 0, 0, TimeSpan.Zero));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RemoteGate:GateSlots"] = "3",
        }).Build();
        var tracker = new GateSlotUsageTracker(configuration, clock);
        Assert.Equal(new GateSlotUsage(0, 3), tracker.Snapshot());
        Assert.Equal("unverified", tracker.Reachability);
        tracker.Reached();
        Assert.Equal("reachable", tracker.Reachability);
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal("unverified", tracker.Reachability);
        tracker.Failed();
        Assert.Equal("unreachable", tracker.Reachability);
        tracker.Reached();
        Assert.Equal("reachable", tracker.Reachability);
    }

    [Theory]
    [InlineData(120, 198L * 1024 * 1024, 198)]
    [InlineData(600, 198L * 1024 * 1024, 600)]
    [InlineData(120, 2L * 1024 * 1024 * 1024, 2048)]
    [InlineData(120, 8L * 1024 * 1024 * 1024, 3600)]
    [InlineData(7200, 198L * 1024 * 1024, 7200)]
    [InlineData(7200, 8L * 1024 * 1024 * 1024, 7200)]
    public void Bundle_transfer_budget_scales_with_bytes_and_has_a_ceiling(
        int configuredSeconds, long bytes, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds),
            RemoteGateTransport.TransferBudget(TimeSpan.FromSeconds(configuredSeconds), bytes));
    }

    [Fact]
    public void Transfer_failure_evidence_names_step_size_and_elapsed_time()
    {
        var evidence = RemoteGateTransport.TransferFailure(198_000_000,
            TimeSpan.FromSeconds(201.5), TimeSpan.FromSeconds(240), "deadline");
        Assert.Contains("source.bundle transfer", evidence);
        Assert.Contains("198000000 bytes", evidence);
        Assert.Contains("201.5s", evidence);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("HEAD")]
    [InlineData("not-a-commit")]
    public async Task Missing_exact_subject_fails_without_dispatch(string? sha)
    {
        var transport = new RecordingTransport();
        var result = await Runner(transport).RunAsync(Request() with { ExpectedSha = sha },
            [], null, PostStepMode.Fail, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(BuildTestGateFailureKind.MissingSource, result.FailureKind);
        Assert.Equal(0, transport.Calls);
    }

    [Fact]
    public async Task Nonexact_gate_cannot_enable_local_execution()
    {
        var transport = new RecordingTransport();
        var result = await Runner(transport).RunAsync(Request() with { RequireExactSubject = false },
            [], null, PostStepMode.Fail, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
        Assert.Equal(0, transport.Calls);
    }

    [Fact]
    public async Task Remote_result_preserves_full_gate_evidence_and_scope()
    {
        var profile = new BuildProfile { BuildCmds = ["dotnet build"], TestCmds = ["dotnet test"] };
        var transport = new RecordingTransport
        {
            Result = Passed() with { Output = "full-suite evidence", ToolchainIdentity = "remote-dotnet" },
        };
        var request = Request() with { RequiredTestLevel = "full", GateId = PipelineCatalogue.BuildTestGateStepId };
        var result = await Runner(transport).RunAsync(request, ["backend/example.cs"], profile,
            PostStepMode.Fail, TimeSpan.FromMinutes(90), CancellationToken.None);
        Assert.Same(profile, transport.Profile);
        Assert.Same(request, transport.Request);
        Assert.Equal(["backend/example.cs"], transport.ChangedFiles);
        Assert.Equal(TimeSpan.FromMinutes(90), transport.Timeout);
        Assert.Equal("full-suite evidence", result.Output);
        Assert.Equal("remote-dotnet", result.ToolchainIdentity);
        Assert.Equal(BuildTestGateVerdict.Ok, result.Verdict);
    }

    [Theory]
    [InlineData("tested")]
    [InlineData("expected")]
    [InlineData("gate")]
    public async Task Unbound_remote_evidence_fails_closed(string mismatch)
    {
        var result = Passed();
        result = mismatch switch
        {
            "tested" => result with { TestedSha = new string('b', 40) },
            "expected" => result with { ExpectedSha = new string('b', 40) },
            _ => result with { GateId = "another-gate" },
        };
        var actual = await Runner(new RecordingTransport { Result = result }).RunAsync(Request(),
            [], null, PostStepMode.Fail, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(BuildTestGateVerdict.Fail, actual.Verdict);
        Assert.Equal(BuildTestGateFailureKind.MissingSource, actual.FailureKind);
    }

    [Fact]
    public async Task Remote_definition_refusal_does_not_count_as_a_gate_host_failure()
    {
        var transport = new RecordingTransport
        {
            Result = Passed() with
            {
                Verdict = BuildTestGateVerdict.Fail,
                FailureKind = BuildTestGateFailureKind.Environment,
                Reason = "The gate response included a connection refused diagnostic.",
                ProjectDefinitionIssues = [new("futureStageResources", "unknown-field", "Unsupported field.", 5)],
            },
        };
        var health = new GateHostOutageMonitor(new FakeTimeProvider(), unreachableAfter: 1);
        var runner = new RemoteBuildTestGateRunner(transport, NullLogger<RemoteBuildTestGateRunner>.Instance,
            hostHealth: health);

        var result = await runner.RunAsync(Request(), [], null, PostStepMode.Fail,
            TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(1, transport.Calls);
        Assert.Equal(BuildTestGateFailureKind.Code, result.FailureKind);
        Assert.False(result.IsInfrastructureFailure);
        Assert.Contains("futureStageResources (line 5) [unknown-field]", result.Reason);
        Assert.Null(health.Current);
        Assert.NotNull(health.LastReachableUtc);
    }

    [Fact]
    public async Task Missing_remote_configuration_is_infrastructure_failure_without_fallback()
    {
        var configuration = new ConfigurationBuilder().Build();
        var transport = new RemoteGateTransport(configuration, NullLogger<RemoteGateTransport>.Instance);
        var result = await Runner(transport).RunAsync(Request(), [], null, PostStepMode.Fail,
            TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
        Assert.Equal(BuildTestGateFailureKind.Environment, result.FailureKind);
        Assert.Contains("local execution is disabled", result.Reason);
    }

    [Theory]
    [InlineData("network", BuildTestGateFailureKind.Environment)]
    [InlineData("timeout", BuildTestGateFailureKind.Environment)]
    [InlineData("cancel", BuildTestGateFailureKind.Cancellation)]
    public async Task Transport_failure_is_typed_and_never_replaced_by_a_local_verdict(
        string failure, BuildTestGateFailureKind expected)
    {
        Exception exception = failure switch
        {
            "timeout" => new TimeoutException("remote deadline"),
            "cancel" => new OperationCanceledException(),
            _ => new IOException("SSH unavailable"),
        };
        var transport = new RecordingTransport { Exception = exception };
        var result = await Runner(transport).RunAsync(Request(), [], null, PostStepMode.Fail,
            TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(failure == "cancel" ? 1 : RemoteBuildTestGateRunner.MaxTransportAttempts, transport.Calls);
        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
        Assert.Equal(expected, result.FailureKind);
    }

    [Theory]
    [InlineData(false, GateCancellationReasons.Operator)]
    [InlineData(true, GateCancellationReasons.Shutdown)]
    public async Task Thrown_transport_cancellation_uses_caller_token_state(
        bool cancelHostToken, string expectedReason)
    {
        using var host = new CancellationTokenSource();
        var transport = new RecordingTransport
        {
            Exception = new OperationCanceledException(),
            OnRun = _ => { if (cancelHostToken) host.Cancel(); },
        };

        var result = await Runner(transport).RunAsync(Request(), [], null,
            PostStepMode.Fail, TimeSpan.FromMinutes(1), host.Token);

        Assert.Equal(1, transport.Calls);
        Assert.Equal(BuildTestGateFailureKind.Cancellation, result.FailureKind);
        Assert.Equal(expectedReason, result.CancellationReason);
    }

    [Fact]
    public async Task Registry_cancellation_is_reported_as_superseded_not_shutdown()
    {
        var registry = new TaskGateCancellationRegistry();
        var request = Request() with { Project = "Fixture", JobId = "integrated" };
        var transport = new RecordingTransport
        {
            Exception = new OperationCanceledException(),
            OnRun = _ => registry.Cancel("Fixture", "integrated"),
        };

        var result = await new RemoteBuildTestGateRunner(transport,
                NullLogger<RemoteBuildTestGateRunner>.Instance, registry)
            .RunAsync(request, [], null, PostStepMode.Fail, TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(BuildTestGateFailureKind.Cancellation, result.FailureKind);
        Assert.Equal(GateCancellationReasons.Superseded, result.CancellationReason);
        Assert.Equal(GateCancellationReasons.Superseded, GateCancellationPolicy.Decide(Sha, Sha,
            TaskStates.AutoReview, TaskStates.AutoReview, false, false, result.CancellationReason));
    }

    [Theory]
    [InlineData(true, GateCancellationReasons.Shutdown)]
    [InlineData(false, GateCancellationReasons.Operator)]
    public async Task Returned_worker_cancellation_preserves_its_actual_source(
        bool shutdownRequested, string expectedReason)
    {
        var returned = RemoteGateWorker.AttachCancellationSource(
            RemoteBuildTestGateRunner.Failure(Request(), BuildTestGateFailureKind.Cancellation,
                "Remote gate worker stopped."), shutdownRequested);
        var transport = new RecordingTransport { Result = returned };

        var result = await Runner(transport).RunAsync(Request(), [], null,
            PostStepMode.Fail, TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(1, transport.Calls);
        Assert.Equal(BuildTestGateFailureKind.Cancellation, result.FailureKind);
        Assert.Equal(shutdownRequested ? GateCancellationReasons.Shutdown : null, result.CancellationReason);
        Assert.Equal(expectedReason, GateCancellationPolicy.Decide(Sha, Sha,
            TaskStates.AutoReview, TaskStates.AutoReview, false, false, result.CancellationReason));
    }

    [Fact]
    public void Worker_shutdown_does_not_replace_an_explicit_operator_stop()
    {
        var stopped = RemoteBuildTestGateRunner.Failure(Request(),
            BuildTestGateFailureKind.Cancellation, "Operator stopped verification.")
            with { CancellationReason = GateCancellationReasons.Operator };

        Assert.Equal(GateCancellationReasons.Operator,
            RemoteGateWorker.AttachCancellationSource(stopped, shutdownRequested: true).CancellationReason);
    }

    [Theory]
    [InlineData("ECONNRESET")]
    [InlineData("ETIMEDOUT")]
    [InlineData("unable to access")]
    public async Task Transport_marker_retries_same_gate_subject_until_success(string marker)
    {
        var request = Request();
        var transport = new RecordingTransport
        {
            Result = Passed(),
            TransientResult = RemoteBuildTestGateRunner.Failure(request,
                BuildTestGateFailureKind.Environment, marker),
        };

        var result = await Runner(transport).RunAsync(request, [], null, PostStepMode.Fail,
            TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(2, transport.Calls);
        Assert.Equal(2, result.GateAttempts);
        Assert.Single(result.GateRetryReasons);
        Assert.True(result.StageTimingsIncomplete);
        Assert.All(transport.Requests, actual => Assert.Same(request, actual));
        Assert.Equal(BuildTestGateVerdict.Ok, result.Verdict);
        Assert.Equal(Sha, result.TestedSha);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Oom_kill_replays_the_exact_subject_once(bool recovers)
    {
        var request = Request();
        var oom = RemoteBuildTestGateRunner.Failure(request, BuildTestGateFailureKind.Environment,
            "oom-killed: the cgroup recorded an out of memory kill during verification stage `npm run build`")
            with { TerminationSignal = GateEnvironmentKinds.OomKilled };
        var transport = new RecordingTransport { TransientResult = oom, Result = recovers ? Passed() : oom };

        var result = await Runner(transport).RunAsync(request, [], null, PostStepMode.Fail,
            TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(2, transport.Calls);
        Assert.Equal(2, result.GateAttempts);
        Assert.False(transport.Requests[0].ReplayAfterOomKill);
        Assert.True(transport.Requests[1].ReplayAfterOomKill);
        Assert.True(transport.Requests[1].DisableVerdictCache);
        Assert.All(transport.Requests, actual => Assert.Equal(request.ExpectedSha, actual.ExpectedSha));
        Assert.Equal(oom.Reason, Assert.Single(result.GateRetryReasons));
        Assert.Equal(recovers ? BuildTestGateFailureKind.None : BuildTestGateFailureKind.Environment, result.FailureKind);
    }

    [Fact]
    public async Task Transport_retry_sums_measured_stages_and_records_the_second_attempt_reason()
    {
        var request = Request();
        var transport = new RecordingTransport
        {
            Result = Passed() with { StageDurationsMs = new Dictionary<string, long> { ["build"] = 5 }, StageTimingsVersion = 1 },
            TransientResult = RemoteBuildTestGateRunner.Failure(request,
                BuildTestGateFailureKind.Environment, "ECONNRESET") with
                { StageDurationsMs = new Dictionary<string, long> { ["build"] = 12 }, StageTimingsVersion = 1 },
        };
        var result = await Runner(transport).RunAsync(request, [], null, PostStepMode.Fail,
            TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(2, result.GateAttempts);
        Assert.Single(result.GateRetryReasons);
        Assert.Equal(17, result.StageDurationsMs["build"]);
        Assert.False(result.StageTimingsIncomplete);
    }

    [Fact]
    public async Task Retry_with_legacy_bundle_only_evidence_does_not_invent_complete_build_totals()
    {
        var request = Request();
        var transport = new RecordingTransport
        {
            Result = Passed() with { StageTimingsVersion = 1,
                StageDurationsMs = new Dictionary<string, long> { ["build"] = 5 } },
            TransientResult = RemoteBuildTestGateRunner.Failure(request,
                BuildTestGateFailureKind.Environment, "ECONNRESET") with
                { StageDurationsMs = new Dictionary<string, long> { ["bundleTransfer"] = 12 } },
        };
        var result = await Runner(transport).RunAsync(request, [], null, PostStepMode.Fail,
            TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(2, result.GateAttempts);
        Assert.True(result.StageTimingsIncomplete);
    }

    [Fact]
    public async Task Persistent_transport_marker_stops_at_budget_without_accepting_delivery()
    {
        var transport = new RecordingTransport
        {
            Result = RemoteBuildTestGateRunner.Failure(Request(),
                BuildTestGateFailureKind.Environment, "ECONNRESET"),
        };
        var result = await Runner(transport).RunAsync(Request(), [], null, PostStepMode.Fail,
            TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(RemoteBuildTestGateRunner.MaxTransportAttempts, transport.Calls);
        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
    }

    [Fact]
    public async Task Persistent_transport_answer_is_typed_as_a_gate_environment_failure()
    {
        // AGT-3792: the worker's own answer names the refused transport but no
        // failure kind. Every gate path reads the kind, so the runner types it.
        var transport = new RecordingTransport
        {
            Result = RemoteBuildTestGateRunner.Failure(Request(), BuildTestGateFailureKind.None,
                "ECONNRESET while streaming the gate result from the gate host"),
        };
        var result = await Runner(transport).RunAsync(Request(), [], null, PostStepMode.Fail,
            TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(RemoteBuildTestGateRunner.MaxTransportAttempts, transport.Calls);
        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
        Assert.Equal(BuildTestGateFailureKind.Environment, result.FailureKind);
    }

    [Fact]
    public async Task Product_failure_with_transport_text_does_not_retry()
    {
        var transport = new RecordingTransport
        {
            Result = RemoteBuildTestGateRunner.Failure(Request(),
                BuildTestGateFailureKind.Code, "ECONNRESET") with
            { Output = "Failed Product.Tests.TransportRule [1 ms]" },
        };
        var result = await Runner(transport).RunAsync(Request(), [], null, PostStepMode.Fail,
            TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(1, transport.Calls);
        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
    }

    [Fact]
    public async Task Off_gate_does_not_dispatch()
    {
        var transport = new RecordingTransport();
        var result = await Runner(transport).RunAsync(Request(), [], null, PostStepMode.Off,
            TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(BuildTestGateVerdict.Skipped, result.Verdict);
        Assert.Equal(0, transport.Calls);
    }

    [Theory]
    [InlineData("localhost", "/srv/worker.dll")]
    [InlineData("-oProxyCommand=anything", "/srv/worker.dll")]
    [InlineData("agent-runner", "/srv/../worker.dll")]
    [InlineData("agent-runner", "relative/worker.dll")]
    public void Unsafe_transport_configuration_is_rejected(string host, string worker)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RemoteGate:SshHost"] = host,
            ["RemoteGate:WorkerPath"] = worker,
        }).Build();
        Assert.Throws<InvalidOperationException>(() => RemoteGateOptions.Read(configuration));
    }

    [Fact]
    public void Remote_gate_capacity_reads_slot_count_and_rejects_invalid_values()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RemoteGate:SshHost"] = "kori-gate",
            ["RemoteGate:WorkerPath"] = "/srv/gate/OrchestratorApi.dll",
            ["RemoteGate:ProcessorCount"] = "6",
            ["RemoteGate:GateSlots"] = "3",
        }).Build();
        var options = RemoteGateOptions.Read(configuration);
        Assert.Equal(3, options.GateSlots);
        Assert.Equal(6, options.ProcessorCount);
        configuration["RemoteGate:GateSlots"] = "0";
        Assert.Throws<InvalidOperationException>(() => RemoteGateOptions.Read(configuration));
    }

    [Fact]
    public void Remote_slot_wait_and_acquisition_report_both_machine_gate_callbacks()
    {
        var transport = new RemoteGateTransport(new ConfigurationBuilder().Build(),
            NullLogger<RemoteGateTransport>.Instance);
        var events = new List<string>();
        var request = Request() with
        {
            OnMachineGateWaiting = () => events.Add("waiting"),
            OnMachineGateSlotWaiting = (busy, total) => events.Add($"slot-waiting:{busy}/{total}"),
            OnMachineGateAcquired = () => events.Add("acquired"),
            OnMachineGateSlotAcquired = (slot, total) => events.Add($"slot-acquired:{slot}/{total}"),
        };
        const string runId = "run-1";

        transport.ReportWorkerLine("REMOTE_GATE_WAITING other-run 2/3", runId, "gate-host", request);
        transport.ReportWorkerLine("REMOTE_GATE_WAITING run-1 4/3", runId, "gate-host", request);
        transport.ReportWorkerLine("REMOTE_GATE_WAITING run-1 2/3", runId, "gate-host", request);
        transport.ReportWorkerLine("REMOTE_GATE_ACQUIRED run-1", runId, "gate-host", request);
        transport.ReportWorkerLine("REMOTE_GATE_SLOT run-1 2/3", runId, "gate-host", request);

        Assert.Equal(["waiting", "slot-waiting:2/3", "acquired", "slot-acquired:2/3"], events);
    }

    [Theory]
    [InlineData(3, 6, 24, false)]
    [InlineData(4, 6, 24, false)]
    [InlineData(5, 6, 24, true)]
    public void Capacity_warning_uses_slots_times_processors(int slots, int processors,
        int cores, bool warning)
        => Assert.Equal(warning, RemoteGateWorker.IsOversubscribed(slots, processors, cores));

    [Fact]
    public void Invocation_roundtrip_preserves_verification_inputs_without_serializing_callbacks()
    {
        var request = Request() with
        {
            OnMachineGateAcquired = () => { }, OnMachineGateWaiting = () => { },
            OnMachineGateSlotAcquired = (_, _) => { },
            OnMachineGateSlotWaiting = (_, _) => { },
        };
        var invocation = Invocation(request) with { GateSlots = 3, ProcessorCount = 6 };
        var json = JsonSerializer.Serialize(invocation, RemoteBuildTestGateRunner.Json);
        var roundtrip = JsonSerializer.Deserialize<RemoteGateInvocation>(json, RemoteBuildTestGateRunner.Json)!;
        RemoteGateWorker.Validate(roundtrip, invocation.RunId);
        Assert.Null(roundtrip.Request.OnMachineGateAcquired);
        Assert.Null(roundtrip.Request.OnMachineGateWaiting);
        Assert.Null(roundtrip.Request.OnMachineGateSlotAcquired);
        Assert.Null(roundtrip.Request.OnMachineGateSlotWaiting);
        Assert.Equal(Sha, roundtrip.Request.ExpectedSha);
        Assert.Equal(invocation.TimeoutSeconds, roundtrip.TimeoutSeconds);
        Assert.Equal(3, roundtrip.GateSlots);
        Assert.Equal(6, roundtrip.ProcessorCount);
    }

    [Fact]
    public void Worker_rejects_mismatched_directory_identity_and_unbounded_budget()
    {
        var invocation = Invocation(Request());
        Assert.Throws<InvalidDataException>(() => RemoteGateWorker.Validate(invocation, new string('b', 32)));
        Assert.Throws<InvalidDataException>(() => RemoteGateWorker.Validate(
            invocation with { OverallTimeoutSeconds = 86401 }, invocation.RunId));
    }

    private static BuildTestGateRequest Request() => new("/operator/repository", Sha, "integration-gate");
    private static RemoteGateInvocation Invocation(BuildTestGateRequest request) => new(
        1, new string('a', 32), new string('b', 64), request, [], null, PostStepMode.Fail, 60, 180)
        { InstallationId = new string('c', 32) };
    private static BuildTestGateResult Passed() => new(BuildTestGateVerdict.Ok, 0, 1, "", "passed", true, false)
    {
        ExpectedSha = Sha, TestedSha = Sha, GateId = PipelineCatalogue.BuildTestGateStepId,
    };
    private static RemoteBuildTestGateRunner Runner(IRemoteGateTransport transport)
        => new(transport, NullLogger<RemoteBuildTestGateRunner>.Instance);

    private sealed class RecordingTransport : IRemoteGateTransport
    {
        public int Calls { get; private set; }
        public List<BuildTestGateRequest> Requests { get; } = [];
        public BuildTestGateResult? TransientResult { get; init; }
        public BuildTestGateRequest? Request { get; private set; }
        public IReadOnlyList<string>? ChangedFiles { get; private set; }
        public BuildProfile? Profile { get; private set; }
        public TimeSpan Timeout { get; private set; }
        public BuildTestGateResult Result { get; init; } = Passed();
        public Exception? Exception { get; init; }
        public Action<CancellationToken>? OnRun { get; init; }
        public Task<BuildTestGateResult> RunAsync(BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles, BuildProfile? profile, PostStepMode mode,
            TimeSpan timeout, CancellationToken ct)
        {
            Calls++;
            OnRun?.Invoke(ct);
            Requests.Add(request);
            if (Calls == 1 && TransientResult is not null) return Task.FromResult(TransientResult);
            Request = request;
            ChangedFiles = changedFiles;
            Profile = profile;
            Timeout = timeout;
            return Exception is null ? Task.FromResult(Result) : Task.FromException<BuildTestGateResult>(Exception);
        }
    }
}

public sealed class RemoteGateBundleTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public void Incremental_bundle_requires_cache_tip_and_restores_exact_subject()
    {
        var root = Path.Combine(Path.GetTempPath(), "remote-gate-bundle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source");
            var cache = Path.Combine(root, "cache.git");
            var restored = Path.Combine(root, "restored.git");
            var empty = Path.Combine(root, "empty.git");
            var initial = Path.Combine(root, "initial.bundle");
            var incremental = Path.Combine(root, "incremental.bundle");
            Git(root, "init", source);
            Git(source, "config", "user.email", "gate@example.invalid");
            Git(source, "config", "user.name", "Gate Test");
            File.WriteAllText(Path.Combine(source, "base.txt"), new string('a', 8192));
            Git(source, "add", ".");
            Git(source, "commit", "-qm", "base");
            var baseSha = Git(source, "rev-parse", "HEAD").Trim();
            Git(source, "branch", "gate-subject");
            Git(source, "bundle", "create", initial, "refs/heads/gate-subject");
            Git(root, "clone", "--bare", initial, cache);

            File.WriteAllText(Path.Combine(source, "change.txt"), "gated merge candidate");
            Git(source, "add", ".");
            Git(source, "commit", "-qm", "candidate");
            var expectedSha = Git(source, "rev-parse", "HEAD").Trim();
            Git(source, "branch", "-f", "gate-subject", expectedSha);
            var args = RemoteGateTransport.BundleArguments(source, incremental, [baseSha]);
            Git(root, args.ToArray());
            Git(root, "init", "--bare", empty);
            Assert.Throws<InvalidOperationException>(() => Git(empty, "bundle", "verify", incremental));
            Git(cache, "bundle", "verify", incremental);
            Git(root, "clone", "--bare", cache, restored);
            Git(restored, "fetch", incremental, "refs/heads/gate-subject:refs/heads/gate-subject");
            Assert.Equal(expectedSha, Git(restored, "rev-parse", "refs/heads/gate-subject").Trim());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string Git(string cwd, params string[] args)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException(error);
        return output;
    }
}

public sealed class RemoteGateBareSourceTests
{
    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("declared")]
    [InlineData("absent")]
    [InlineData("malformed")]
    [InlineData("impossible")]
    [InlineData("measured-clamped")]
    public async Task Pinned_dry_run_and_gate_agree_even_when_the_source_checkout_has_moved(string kind)
    {
        if (!OperatingSystem.IsLinux()) return;
        var source = Directory.CreateTempSubdirectory("pinned-stage-").FullName;
        try
        {
            Git(source, "init", "-q");
            Git(source, "config", "user.email", "gate@example.invalid");
            Git(source, "config", "user.name", "Gate Test");
            const string project = "shell-project";
            const string build = """test "$(cat subject.txt)" = pinned && test "$BUILD_MODE" = production""";
            var studio = Directory.CreateDirectory(Path.Combine(source, ".agent-studio")).FullName;
            File.WriteAllText(Path.Combine(studio, "prepare"), "#!/bin/sh\ntrue\n");
            var spec = Path.Combine(studio, "project.yml");
            const string definition = """
                schemaVersion: 1
                stack: [shell]
                commands:
                  prepare: .agent-studio/prepare
                  build:
                """;
            var stage = kind switch
            {
                "absent" => "",
                "malformed" => "1024 MB",
                "impossible" => "1024 GiB",
                _ => "16 MiB",
            };
            File.WriteAllText(spec, definition + $"\n    - {build}\nenvironment:\n  BUILD_MODE: production\n"
                + (stage.Length == 0 ? "" : $"stages:\n  - id: compile\n    kind: build\n    command: {build}\n    memory: {stage}\n")
                + (kind == "measured-clamped" ? "    measuredFloor: 4 MiB\n    peakMarginPercent: 25\n" : ""));
            File.WriteAllText(Path.Combine(source, "subject.txt"), "pinned");
            Git(source, "add", ".");
            Git(source, "commit", "-qm", "pinned candidate");
            var revision = Git(source, "rev-parse", "HEAD").Trim();
            File.WriteAllText(spec, definition + "\n    - exit 93\n");
            File.WriteAllText(Path.Combine(source, "subject.txt"), "new head");
            Git(source, "add", ".");
            Git(source, "commit", "-qm", "new head");

            var config = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["TaskRepository"] = source }).Build();
            var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
            var git = new GitService(NullLogger<GitService>.Instance, null!, config);
            var memory = new GateHostMemory(Path.Combine(source, "memory"), 10 * GateHostMemory.GiB, [], _ => []);
            if (kind == "measured-clamped")
            {
                var plan = VerifyCommandPlanner.PlanAtRevision(source, null, revision);
                var declared = Assert.Single(plan.Commands).Stage!;
                using var cold = await memory.AcquireAsync(project, declared.Id, plan.MeasurementRevision(declared),
                    declared.Resources, CancellationToken.None);
                await cold.RecordPeakAsync(9 * GateHostMemory.GiB, CancellationToken.None);
            }
            var validator = new BuildProfileValidationService(settings, new ProcessBuildCommandRunner(),
                NullLogger<BuildProfileValidationService>.Instance);
            var dryRun = await validator.ValidateAsync(project, source, revision, git, CancellationToken.None, memory);
            var runner = new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
                BuildTestMachineGateMode.BypassForHermeticTest, Path.Combine(source, "cache"))
            {
                HostMemory = memory,
            };
            var result = await runner.RunAsync(new BuildTestGateRequest(source, revision, "pinned")
            {
                Project = project,
                RequiredTestLevel = TestExecutionLevels.BuildOnly,
                DisableVerdictCache = true,
            }, null, null, PostStepMode.Fail, TimeSpan.FromSeconds(30), CancellationToken.None);

            Assert.Equal(revision, dryRun.Verification?.Revision);
            Assert.Equal(revision, result.TestedSha);
            Assert.Single(Git(source, "worktree", "list", "--porcelain").Split('\n')
                .Where(line => line.StartsWith("worktree ", StringComparison.Ordinal)));
            Assert.Equal("new head", File.ReadAllText(Path.Combine(source, "subject.txt")));
            if (kind == "malformed")
            {
                Assert.Equal("stage-invalid", dryRun.FailureCode);
                Assert.Equal(BuildTestGateFailureKind.InvalidStageDeclaration, result.FailureKind);
                Assert.Equal(dryRun.Verification!.StageIssues, result.ProjectDefinitionIssues);
                Assert.Empty(result.Processes);
            }
            else
            {
                var stagePlan = Assert.Single(dryRun.Verification!.Commands);
                var receipt = Assert.Single(result.Processes).Stage!;
                Assert.Equal(build, stagePlan.Command);
                Assert.Equal(revision, receipt.Revision);
                if (kind == "impossible")
                {
                    Assert.Equal("stage-capacity", dryRun.FailureCode);
                    Assert.Equal(BuildTestGateFailureKind.StageCapacity, result.FailureKind);
                    Assert.Equal(GateStageOutcome.CapacityRefused, receipt.Outcome);
                    var issue = Assert.Single(dryRun.CapacityIssues);
                    Assert.Equal(issue.StageId, receipt.StageId);
                    Assert.Equal(issue.RequestedBytes, receipt.RequestedBytes);
                    Assert.Equal(issue.CapacityBytes, receipt.CapacityBytes);
                }
                else
                {
                    Assert.True(dryRun.Green, dryRun.Summary);
                    Assert.Equal(BuildTestGateVerdict.Ok, result.Verdict);
                    if (kind == "measured-clamped")
                    {
                        Assert.Equal("measured-clamped", receipt.Source);
                        Assert.Equal(memory.CapacityBytes, receipt.RequestedBytes);
                        Assert.Equal(memory.CapacityBytes, receipt.ReservedBytes);
                    }
                    else
                    {
                        Assert.Equal(kind == "declared" ? "declared" : "central-fallback", receipt.Source);
                        Assert.Equal(stagePlan.Stage?.Resources?.MemoryBytes ?? GateHostMemory.GiB, receipt.RequestedBytes);
                    }
                }
            }
        }
        finally { Directory.Delete(source, recursive: true); }
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    public async Task Local_and_remote_worker_execute_the_same_pinned_non_angular_stage(bool useCache, bool replay, bool pull)
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "remote-gate-worker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source");
            var runId = Guid.NewGuid().ToString("N");
            var run = Path.Combine(root, runId);
            Directory.CreateDirectory(run);
            Git(root, "init", "-q", source);
            Git(source, "config", "user.email", "gate@example.invalid");
            Git(source, "config", "user.name", "Gate Test");
            File.WriteAllText(Path.Combine(source, "subject.txt"), "exact subject");
            var studio = Directory.CreateDirectory(Path.Combine(source, ".agent-studio")).FullName;
            File.WriteAllText(Path.Combine(studio, "prepare"), "#!/bin/sh\ntrue\n");
            var definition = """
                schemaVersion: 1
                stack: [shell]
                commands:
                  prepare: .agent-studio/prepare
                  build:
                    - test "$COMPILER_MODE" = production && test "$(cat subject.txt)" = "exact subject"
                environment:
                  COMPILER_MODE: default
                stages:
                  - id: compile
                    kind: build
                    command: test "$COMPILER_MODE" = production && test "$(cat subject.txt)" = "exact subject"
                    environment:
                      COMPILER_MODE: production
                    memory: 16 MiB
                    maxPerHost: 2
                    timeoutSeconds: 30
                """;
            File.WriteAllText(Path.Combine(studio, "project.yml"), definition);
            Git(source, "add", ".");
            Git(source, "commit", "-qm", "subject");
            var sha = Git(source, "rev-parse", "HEAD").Trim();
            Git(source, "branch", "gate-subject");
            var bundle = Path.Combine(run, "source.bundle");
            Git(source, "bundle", "create", bundle, "refs/heads/gate-subject");

            string? cache = null;
            if (useCache)
            {
                cache = Path.Combine(root, "cache", new string('a', 64));
                Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
                Git(root, "clone", "--bare", "--quiet", source, cache);
            }
            File.WriteAllText(Path.Combine(studio, "project.yml"), definition.Replace("16 MiB", "1024 GiB"));
            Git(source, "add", ".");
            Git(source, "commit", "-qm", "change resource declaration");
            var fallback = new BuildProfile { BuildCmds = ["exit 93"] };
            var dryRun = BuildProfileDryRunPlanner.Resolve(source, fallback, sha);
            Assert.True(dryRun.Verification.StageIssues.Count == 0,
                string.Join(" | ", dryRun.Verification.StageIssues.Select(issue => issue.Message)));
            Assert.Equal(sha, dryRun.Verification.Revision);
            Assert.Equal(16 * 1024L * 1024, dryRun.Steps.Last().Stage?.Resources?.MemoryBytes);

            var localRequest = new BuildTestGateRequest(source, sha, "local")
            {
                Project = "shell-project",
                RequiredTestLevel = TestExecutionLevels.BuildOnly,
                DisableVerdictCache = true,
            };
            GateHostMemory Memory(bool exclusive) => new(Path.Combine(root, "memory"), 10 * GateHostMemory.GiB,
                [], _ => []) { IsReplay = exclusive };
            var local = new BuildTestGateRunner(Microsoft.Extensions.Logging.Abstractions.NullLogger<BuildTestGateRunner>.Instance,
                BuildTestMachineGateMode.BypassForHermeticTest, Path.Combine(root, "local-cache"))
            {
                HostMemory = Memory(false),
            };
            var localResult = await local.RunAsync(localRequest, null, fallback, PostStepMode.Fail,
                TimeSpan.FromSeconds(60), CancellationToken.None);
            Assert.True(localResult.Verdict == BuildTestGateVerdict.Ok, localResult.Reason + "\n" + localResult.Output);
            var expected = Assert.Single(localResult.Processes).Stage!;
            Assert.Equal(sha, expected.Revision);
            Assert.Equal("compile", expected.StageId);
            Assert.Equal(16L * 1024 * 1024, expected.RequestedBytes);
            Assert.Equal(30_000, expected.ExecutionBudgetMs);

            var digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(bundle)));
            var request = new BuildTestGateRequest("source.git", sha, "remote-worker")
            {
                SubjectRef = "refs/heads/gate-subject",
                ResourceProject = GateStageContext.ProjectKey(localRequest),
                ReplayAfterOomKill = replay,
                DisableVerdictCache = true,
                InfrastructureTimeout = TimeSpan.FromSeconds(30),
                RequiredTestLevel = TestExecutionLevels.BuildOnly,
            };
            var invocation = new RemoteGateInvocation(1, runId, digest, request, null,
                fallback,
                PostStepMode.Fail, 60, 120) { CachePath = cache };
            var requestPath = Path.Combine(run, "request.json");
            await File.WriteAllTextAsync(requestPath,
                JsonSerializer.Serialize(invocation, RemoteBuildTestGateRunner.Json));

            BuildTestGateRunner WorkerRunner(ILogger<BuildTestGateRunner> logger) => new(
                logger, BuildTestMachineGateMode.BypassForHermeticTest, Path.Combine(root, "preparation-cache"))
            {
                HostMemory = Memory(replay),
            };

            async Task<RemoteGateResponse> RunWorker(string workerRequest)
            {
                Assert.Equal(0, await RemoteGateWorker.RunAsync(workerRequest, runnerFactory: WorkerRunner));
                return JsonSerializer.Deserialize<RemoteGateResponse>(
                    await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(workerRequest)!, "response.json")),
                    RemoteBuildTestGateRunner.Json)!;
            }

            var result = pull ? await RunPullWorker(root, localRequest with { Project = null,
                    ResourceProject = GateStageContext.ProjectKey(localRequest) }, fallback, RunWorker)
                : (await RunWorker(requestPath)).Result;
            Assert.True(result.Verdict == BuildTestGateVerdict.Ok, result.Reason + "\n" + result.Output);
            Assert.Equal(sha, result.TestedSha);
            Assert.Equal(sha, result.ExpectedSha);
            var actual = Assert.Single(result.Processes).Stage!;
            Assert.Equal(expected.Revision, actual.Revision);
            Assert.Equal(expected.StageId, actual.StageId);
            Assert.Equal(expected.RequestedBytes, actual.RequestedBytes);
            Assert.Equal(expected.Project, actual.Project);
            Assert.Equal(expected.ExecutionBudgetMs, actual.ExecutionBudgetMs);
            Assert.Equal(replay ? Memory(true).CapacityBytes : expected.ReservedBytes, actual.ReservedBytes);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<BuildTestGateResult> RunPullWorker(string root, BuildTestGateRequest request,
        BuildProfile fallback, Func<string, Task<RemoteGateResponse>> runWorker)
    {
        const string host = "pull-test";
        var config = new ConfigurationBuilder().Build();
        var clock = new FakeTimeProvider();
        var store = new PullGateStore(Path.Combine(root, "queue"), clock, config);
        store.Register(host, host);
        var transport = new PullGateTransport(store, clock, NullLogger<PullGateTransport>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pending = transport.RunAsync(request, null, fallback, PostStepMode.Fail, TimeSpan.FromSeconds(60), deadline.Token);
        try
        {
            PullGateClaim? claim;
            while ((claim = store.Claim(host)) is null)
            {
                if (pending.IsCompleted) return await pending;
                await Task.Delay(TimeSpan.FromMilliseconds(50), deadline.Token);
            }
            var directory = Directory.CreateDirectory(Path.Combine(root, claim.RunId)).FullName;
            foreach (var name in new[] { "request.json", "source.bundle" })
                File.Copy(store.FileForLease(host, claim.RunId, claim.Lease, name), Path.Combine(directory, name));
            var response = await runWorker(Path.Combine(directory, "request.json"));
            store.Complete(host, claim.RunId, claim.Lease, response);
            while (!pending.IsCompleted)
            {
                deadline.Token.ThrowIfCancellationRequested();
                clock.Advance(TimeSpan.FromSeconds(1));
                await Task.WhenAny(pending, Task.Delay(20, deadline.Token));
            }
            return await pending;
        }
        finally
        {
            await deadline.CancelAsync();
            if (!pending.IsCompleted)
                try { await pending; }
                catch (OperationCanceledException exception) when (deadline.IsCancellationRequested)
                {
                    SilentCatch.Note(exception, "Pull gate test cancelled its pending transport.");
                }
        }
    }

    [Fact]
    public async Task Hardened_git_reads_the_bare_gate_source_repository()
    {
        // Deploy 24 regression: host Git hardening sets safe.bareRepository=explicit,
        // and every remote gate failed with "cannot use bare repository source.git".
        var root = Path.Combine(Path.GetTempPath(), "remote-gate-bare-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source");
            var bare = Path.Combine(root, "source.git");
            Git(root, "init", "-q", source);
            Git(source, "config", "user.email", "gate@example.invalid");
            Git(source, "config", "user.name", "Gate Test");
            File.WriteAllText(Path.Combine(source, "base.txt"), "gate subject");
            Git(source, "add", ".");
            Git(source, "commit", "-qm", "subject");
            var sha = Git(source, "rev-parse", "HEAD").Trim();
            Git(root, "clone", "--bare", "--quiet", source, bare);

            Assert.True(BuildTestGateRunner.IsBareRepository(bare));
            Assert.False(BuildTestGateRunner.IsBareRepository(source));
            var probe = await BuildTestGateRunner.RunGitAsync(
                bare, ["cat-file", "-e", sha + "^{commit}"], TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.True(probe.ExitCode == 0, probe.StandardError);
            var worktree = await BuildTestGateRunner.RunGitAsync(
                source, ["rev-parse", "HEAD"], TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.Equal(sha, worktree.StandardOutput.Trim());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string Git(string cwd, params string[] args)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException(error);
        return output;
    }
}
