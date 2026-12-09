using AgentStudio.Pipeline;
using AgentStudio.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed class BatchGatePilotIsolationRetryTests : BatchGatePilotServiceTests
{
    public BatchGatePilotIsolationRetryTests()
    {
        // Transition failures reopen real files; none simulates kernel or power loss.
        AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();
    }

    [Fact]
    public async Task Cancelled_solo_flight_requeues_without_a_proven_red_finding()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-CANCELLED-SOLO", "docs/cancelled-solo.md");
        SeedMember(factory, "DOC-CANCELLED-PARTNER", "docs/cancelled-partner.md");
        _gate.Batch = request => TreeHas(request.ExpectedSha!, "docs/cancelled-partner.md")
            && TreeHas(request.ExpectedSha!, "docs/cancelled-solo.md")
                ? Red(request.ExpectedSha) : Cancelled();
        _gate.Base = request => Green(request.ExpectedSha);
        _gate.Fallback = _ => throw new InvalidOperationException("Cancellation ran a fallback.");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.DoesNotContain(store.ListIsolationFindings(ProjectName), finding =>
            finding.TaskKey == member.Key && finding.Status == "proven-red");
        Assert.Contains(store.ListPending(), item => item.Subject.TaskKey == member.Key);
        AssertLane(member.Key, TaskStates.AutoReview);
        Assert.Equal("isolation flight cancelled (InfrastructureRed); member re-queued",
            store.LatestState(store.ListManifests()
                .Single(manifest => manifest.ParentBatchId is null).BatchId).Reason);
    }

    [Fact]
    public async Task Repeated_cancelled_solo_flight_parks_with_infrastructure_cause()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-CANCEL-LIMIT", "docs/cancel-limit.md");
        SeedMember(factory, "DOC-CANCEL-OTHER", "docs/cancel-other.md");
        _gate.Batch = request => TreeHas(request.ExpectedSha!, "docs/cancel-other.md")
            && TreeHas(request.ExpectedSha!, "docs/cancel-limit.md")
                ? Red(request.ExpectedSha) : Cancelled();
        _gate.Base = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        for (var attempt = 0; attempt <= BatchGatePilotService.IsolationFlightRetryLimit; attempt++)
            await pilot.TickAsync(CancellationToken.None);

        AssertLane(member.Key, TaskStates.Escalated);
        Assert.DoesNotContain(store.ListIsolationFindings(ProjectName), finding =>
            finding.TaskKey == member.Key && finding.Status == "proven-red");
    }

    [Fact]
    public async Task Isolation_flight_that_cannot_reach_the_gate_host_never_parks_the_member()
    {
        // AGT-3792: the host went down between a red batch and its isolation.
        // A solo flight that never reached the host judged nothing; it spends no
        // isolation retry and parks nobody as gate-infrastructure.
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-HOST-DOWN", "docs/host-down.md");
        SeedMember(factory, "DOC-HOST-DOWN-OTHER", "docs/host-down-other.md");
        _gate.Batch = request => TreeHas(request.ExpectedSha!, "docs/host-down-other.md")
            && TreeHas(request.ExpectedSha!, "docs/host-down.md")
                ? Red(request.ExpectedSha) : Refused();
        _gate.Base = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        for (var attempt = 0; attempt <= BatchGatePilotService.IsolationFlightRetryLimit; attempt++)
            await pilot.TickAsync(CancellationToken.None);

        AssertLane(member.Key, TaskStates.AutoReview);
        Assert.Null(factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(member.Key, _watchPath)!.ParkedBlocker);
        Assert.Contains(store.ListPending(), item => item.Subject.TaskKey == member.Key);
        Assert.Contains(store.ListManifests(), manifest => manifest.ParentBatchId is null
            && store.LatestState(manifest.BatchId).Reason?.Contains(
                "isolation flight could not reach the gate host", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(store.ListIsolationFindings(ProjectName), finding =>
            finding.TaskKey == member.Key && finding.Status == "proven-red");
    }

    [Fact]
    public async Task Cancelled_solo_retries_after_a_green_sibling_was_published()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 3);
        var green = SeedMember(factory, "DOC-EARLY-GREEN", "docs/early-green.md");
        var cancelled = SeedMember(factory, "DOC-LATE-CANCEL", "docs/late-cancel.md");
        SeedMember(factory, "DOC-LATE-PARTNER", "docs/late-partner.md");
        var soloAttempts = 0;
        _gate.Batch = request =>
        {
            var hasA = TreeHas(request.ExpectedSha!, "docs/early-green.md");
            var hasB = TreeHas(request.ExpectedSha!, "docs/late-cancel.md");
            var hasC = TreeHas(request.ExpectedSha!, "docs/late-partner.md");
            // AGT-3752: after the green sibling publishes, the solo starts on its tip.
            var ownA = hasA && TreeHas(RemoteTip(), "docs/early-green.md");
            return hasB && (!hasA || ownA) && !hasC && ++soloAttempts == 1 ? Cancelled()
                : hasB ? Red(request.ExpectedSha) : Green(request.ExpectedSha);
        };
        _gate.Base = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);
        AssertLane(green.Key, TaskStates.HumanReview);
        AssertLane(cancelled.Key, TaskStates.AutoReview);

        await pilot.TickAsync(CancellationToken.None);
        Assert.Equal(2, soloAttempts);
        AssertLane(cancelled.Key, TaskStates.Escalated);
        Assert.Contains(store.ListIsolationFindings(ProjectName), finding =>
            finding.TaskKey == cancelled.Key && finding.Status == "proven-red");
    }

    [Fact]
    public async Task Deterministic_solo_flight_still_proves_the_member_red()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-RED-SOLO", "docs/red-solo.md");
        SeedMember(factory, "DOC-GREEN-PARTNER", "docs/green-partner.md");
        _gate.Batch = request => TreeHas(request.ExpectedSha!, "docs/red-solo.md")
            ? Red(request.ExpectedSha) : Green(request.ExpectedSha);
        _gate.Base = request => Green(request.ExpectedSha);
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await factory.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        Assert.Contains(store.ListIsolationFindings(ProjectName), finding =>
            finding.TaskKey == member.Key && finding.Status == "proven-red");
        AssertLane(member.Key, TaskStates.Escalated);
    }

    [Fact]
    public async Task Abandoned_per_task_flight_is_replanned_on_next_tick()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2, scope: "code");
        var member = SeedMember(factory, "CODE-ABANDONED-FALLBACK", "src/abandoned.cs");
        var calls = 0;
        _gate.Fallback = request => ++calls == 1 ? Cancelled() : Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.RequestCloseNow(ProjectName);

        await pilot.TickAsync(CancellationToken.None);
        AssertLane(member.Key, TaskStates.AutoReview);
        Assert.True(Ownership(member.Key)?.FallbackGateActive);
        Assert.Equal(1, calls);

        await pilot.TickAsync(CancellationToken.None);

        Assert.Equal(2, calls);
        AssertLane(member.Key, TaskStates.HumanReview);
    }

    [Fact]
    public async Task Per_task_report_red_returns_failing_test_to_the_card()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2, scope: "code");
        var member = SeedMember(factory, "CODE-REPORT-FALLBACK", "src/report-fallback.cs");
        _gate.Fallback = request => ReportRed(request.ExpectedSha, exitCode: 1);
        _gate.Base = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.RequestCloseNow(ProjectName);

        await pilot.TickAsync(CancellationToken.None);

        AssertLane(member.Key, TaskStates.Escalated);
        var parked = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(member.Key, _watchPath)!.ParkedBlocker;
        Assert.NotEqual(HumanReviewEscalationCategories.GateInfrastructure, parked?.BlockerType);
        Assert.Contains("OperatorPolicyStepTests.Refuses_outside_the_catalogue", parked?.Reason);
        Assert.DoesNotContain("gate-infrastructure", parked?.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Per_task_report_red_on_a_red_tip_retests_the_card_on_its_own_base()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2, scope: "code");
        var member = SeedMember(factory, "CODE-RED-TIP-FALLBACK", "src/red-tip-fallback.cs");
        PushToOriginDevelop("docs/red-tip-drift.md", "integration moved after review\n");
        _gate.Fallback = request => request.ExpectedSha == member.ResultSha
            ? Green(request.ExpectedSha) : ReportRed(request.ExpectedSha, exitCode: 1);
        _gate.Base = request => Red(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.RequestCloseNow(ProjectName);

        await pilot.TickAsync(CancellationToken.None);

        Assert.Contains(_gate.Requests, request => request.Executor == "batch-fallback"
            && request.ExpectedSha == member.ResultSha);
        AssertLane(member.Key, TaskStates.AutoReview);
        Assert.Null(factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(member.Key, _watchPath)!.ParkedBlocker);
    }

    [Fact]
    public async Task Per_task_failure_without_a_parsed_report_stays_infrastructure()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2, scope: "code");
        var member = SeedMember(factory, "CODE-NO-REPORT-FALLBACK", "src/no-report-fallback.cs");
        _gate.Fallback = request => Infrastructure() with { TestedSha = request.ExpectedSha };
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.RequestCloseNow(ProjectName);

        await pilot.TickAsync(CancellationToken.None);

        AssertLane(member.Key, TaskStates.Escalated);
        var parked = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(member.Key, _watchPath)!.ParkedBlocker;
        Assert.Equal(HumanReviewEscalationCategories.GateInfrastructure, parked?.BlockerType);
    }

    [Fact]
    public async Task Solo_flight_with_a_parsed_failed_test_report_is_a_code_red_not_gate_infra()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-REPORT-RED", "docs/report-red.md");
        SeedMember(factory, "DOC-REPORT-PARTNER", "docs/report-partner.md");
        // AGT-3759: a completed run whose exit code a later step nulled still
        // carries the parsed report that names its failed tests.
        _gate.Batch = request => TreeHas(request.ExpectedSha!, "docs/report-red.md")
            ? ReportRed(request.ExpectedSha, exitCode: null) : Green(request.ExpectedSha);
        _gate.Base = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.Contains(store.ListIsolationFindings(ProjectName), finding =>
            finding.TaskKey == member.Key && finding.Status == "proven-red");
        AssertLane(member.Key, TaskStates.Escalated);
        var parked = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(member.Key, _watchPath)!.ParkedBlocker;
        Assert.NotEqual(HumanReviewEscalationCategories.GateInfrastructure, parked?.BlockerType);
        Assert.Contains("OperatorPolicyStepTests.Refuses_outside_the_catalogue", parked?.Reason);
        Assert.DoesNotContain("GateInfra", parked?.Reason);
        Assert.DoesNotContain(store.ListManifests(), manifest =>
            store.LatestState(manifest.BatchId).Reason?.Contains("member re-queued", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Solo_flight_without_a_parsed_report_stays_infrastructure_red()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-NO-REPORT", "docs/no-report.md");
        SeedMember(factory, "DOC-NO-REPORT-PARTNER", "docs/no-report-partner.md");
        _gate.Batch = request => TreeHas(request.ExpectedSha!, "docs/no-report-partner.md")
            && TreeHas(request.ExpectedSha!, "docs/no-report.md")
                ? Red(request.ExpectedSha)
                : Red(request.ExpectedSha) with { ExitCode = null };
        _gate.Base = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.DoesNotContain(store.ListIsolationFindings(ProjectName), finding =>
            finding.TaskKey == member.Key && finding.Status == "proven-red");
        AssertLane(member.Key, TaskStates.AutoReview);
        Assert.EndsWith("(InfrastructureRed); member re-queued",
            store.LatestState(store.ListManifests()
                .Single(manifest => manifest.ParentBatchId is null).BatchId).Reason);
    }

    private static BuildTestGateResult ReportRed(string? sha, int? exitCode)
        => new(BuildTestGateVerdict.Fail, exitCode, 1, "Failed: 1",
            "dotnet test backend.Tests exit 1; output: Total tests: 2 Passed: 1 Failed: 1", false, false)
        {
            TestedSha = sha,
            FailureKind = BuildTestGateFailureKind.Code,
            Processes =
            [
                new BuildTestGateProcessEvidence
                {
                    Command = "dotnet test backend.Tests",
                    ExitCode = 1,
                    TestReport = new GateTestReport(GateTestCounts.None,
                        ["OperatorPolicyStepTests.Refuses_outside_the_catalogue"]),
                },
            ],
        };

    private static BuildTestGateResult Refused()
    {
        const string refused = "Remote gate transport failure after bounded retries: ssh exited 255: "
            + "ssh: connect to host 172.30.83.1 port 12222: Connection refused";
        return new(BuildTestGateVerdict.Fail, null, 1, refused, refused, false, false)
        {
            FailureKind = BuildTestGateFailureKind.Environment,
        };
    }

    private static BuildTestGateResult Cancelled()
        => new(BuildTestGateVerdict.Fail, null, 1, "", "Remote verification was cancelled.", false, false)
        {
            FailureKind = BuildTestGateFailureKind.Cancellation,
        };
}
