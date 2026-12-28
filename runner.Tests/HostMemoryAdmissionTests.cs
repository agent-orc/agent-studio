using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-4234: claim admission reads memory next to load. The low-memory case is
/// the host of 27.11.2026 at 10:50: 8 of 62 GB available, swap full, every
/// process stalled on memory, while load alone had already closed claims.
/// </summary>
public sealed class HostMemoryAdmissionTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly DateTime Now = new(2026, 11, 27, 10, 50, 0, DateTimeKind.Utc);

    [Fact]
    public void Enough_memory_keeps_claims_open_and_states_the_facts()
    {
        var decision = HostMemoryAdmission.Decide(Sample(available: 40 * GiB, pressure: 0.5));

        Assert.False(decision.Closed);
        Assert.Empty(decision.MissingFacts);
        Assert.Equal("memory 40.0GiB available, pressure 0.5%", decision.Detail);
    }

    [Fact]
    public void Low_available_memory_closes_claims_with_a_typed_reason()
    {
        var decision = HostMemoryAdmission.Decide(Sample(available: 8_000_000_000, pressure: 0.0));

        Assert.True(decision.Closed);
        Assert.Equal(ClaimGateReasons.MemoryAvailable, decision.Reason);
        Assert.Equal((long)(62 * GiB * HostMemoryAdmission.MinimumAvailableFraction), decision.MinimumAvailableBytes);
        Assert.StartsWith("memory-available: 7.5GiB available is below 9.3GiB", decision.Detail);
    }

    [Fact]
    public void High_memory_pressure_closes_claims_with_a_typed_reason()
    {
        var decision = HostMemoryAdmission.Decide(Sample(available: 30 * GiB, pressure: 42.0));

        Assert.True(decision.Closed);
        Assert.Equal(ClaimGateReasons.MemoryPressure, decision.Reason);
        Assert.Equal("memory-pressure: memory pressure 42.0% (some avg10) is at or above 10%", decision.Detail);
    }

    [Fact]
    public void Missing_memory_facts_do_not_close_claims_but_are_reported()
    {
        var none = HostMemoryAdmission.Decide(Sample(available: null, pressure: null, total: null));
        var noPressure = HostMemoryAdmission.Decide(Sample(available: 30 * GiB, pressure: null));

        Assert.False(none.Closed);
        Assert.Equal([HostMemoryAdmission.AvailableFact, HostMemoryAdmission.PressureFact], none.MissingFacts);
        Assert.Equal("memory facts missing (available, pressure), not closing claims on memory", none.Detail);
        Assert.False(noPressure.Closed);
        Assert.Equal([HostMemoryAdmission.PressureFact], noPressure.MissingFacts);
        Assert.False(HostMemoryAdmission.Decide(null).Closed);
    }

    [Fact]
    public void Used_and_total_stand_in_for_available_from_older_samples()
    {
        var sample = Sample(available: null, pressure: 0) with { MemoryUsedBytes = 56 * GiB };

        Assert.Equal(ClaimGateReasons.MemoryAvailable, HostMemoryAdmission.Decide(sample).Reason);
    }

    [Fact]
    public void Coding_and_review_admission_close_on_memory_before_load()
    {
        var low = Sample(available: 8_000_000_000, pressure: 0.0);
        var missing = Sample(available: null, pressure: null, total: null);

        var coding = Decide(low);
        var review = ReviewSlotAdmissionPolicy.Decide(low, 0, 4, 1.5, now: Now);
        var open = Decide(missing);

        Assert.False(coding.Admitted);
        Assert.StartsWith("memory-available: ", coding.Reason);
        Assert.Equal(ClaimGateReasons.MemoryAvailable, coding.Memory!.Reason);
        Assert.False(review.Admitted);
        Assert.Equal(ClaimGateReasons.MemoryAvailable, review.Memory!.Reason);
        Assert.True(open.Admitted);
        Assert.Contains("memory facts missing (available, pressure)", open.Reason);
    }

    [Fact]
    public void Review_gate_snapshot_names_memory_as_its_reason()
    {
        var gate = new ReviewLoadGateObservation();
        gate.Observe(ReviewSlotAdmissionPolicy.Decide(Sample(available: 30 * GiB, pressure: 42.0), 0, 4, 1.5, now: Now),
            1, Now);

        var snapshot = gate.Snapshot(1.5, ClaimLoadThresholds.Central, Now.AddMinutes(1))!;

        Assert.Equal("closed", snapshot.State);
        Assert.Equal(ClaimGateReasons.MemoryPressure, snapshot.Reason);
        Assert.Equal(42.0, snapshot.MemoryPressureAvg10);
        Assert.Equal(HostMemoryAdmission.MaximumPressureSomeAvg10, snapshot.MaximumMemoryPressureAvg10);
        Assert.Equal(60, snapshot.SustainedSeconds);
    }

    [Fact]
    public void Claim_gate_snapshot_reports_missing_facts_and_names_load_otherwise()
    {
        var open = new ClaimLoadGateDto("open", 0.4, 1.5, 0, null, 1);
        var loadClosed = open with { State = "closed" };
        var missing = HostMemoryAdmission.Decide(Sample(available: null, pressure: null, total: null));

        Assert.Null(ClaimGateSnapshot.WithMemory(open, missing).Reason);
        Assert.Equal([HostMemoryAdmission.AvailableFact, HostMemoryAdmission.PressureFact],
            ClaimGateSnapshot.WithMemory(open, missing).MemoryFactsMissing);
        Assert.Equal(ClaimGateReasons.Load, ClaimGateSnapshot.WithMemory(loadClosed, missing).Reason);
    }

    // --------------------------------- pressure explained by a worker (AGT-5623)

    private const string Heavy = "agent-runner.service/worker-heavy";

    [Fact]
    public void Pressure_of_one_throttled_worker_leaves_the_gate_open_and_names_the_worker()
    {
        var sample = Sample(available: 36 * GiB, pressure: 66.0);
        WorkerMemoryPressure[] workers = [new(Heavy, 65.5, true), new("agent-runner.service/worker-calm", 0.4, false)];

        var decision = HostMemoryAdmission.Decide(sample, workers);
        var coding = Decide(sample, workers);
        var review = ReviewSlotAdmissionPolicy.Decide(sample, 0, 4, 1.5, now: Now, workers: workers);
        var gate = ClaimGateSnapshot.WithMemory(new ClaimLoadGateDto("open", 0.4, 1.5, 0, null, 1), decision);

        Assert.False(decision.Closed);
        Assert.Equal("worker-throttled: memory pressure 66.0% (some avg10) comes from "
            + $"{Heavy} (65.5%) at its own memory limit, 36.0GiB available", decision.Detail);
        Assert.True(coding.Admitted);
        Assert.Contains(decision.Detail, coding.Reason);
        Assert.True(review.Admitted);
        Assert.Equal((ClaimGateReasons.WorkerThrottled, Heavy, 66.0), (gate.Reason, gate.ThrottledWorker, gate.MemoryPressureAvg10));
    }

    public static TheoryData<string, double, WorkerMemoryPressure[]> UnexplainedPressure => new()
    {
        { "no worker known", 36, [] },
        { "worker under pressure but not throttled", 36, [new(Heavy, 65.5, false)] },
        { "two throttled workers", 36, [new(Heavy, 65.5, true), new("agent-runner.service/worker-b", 5, true)] },
        { "another worker stalls too", 36, [new(Heavy, 65.5, true), new("agent-runner.service/worker-b", 10, false)] },
        { "ten percent left unexplained", 36, [new(Heavy, 56, true)] },
        { "at the memory minimum", 62 * HostMemoryAdmission.MinimumAvailableFraction, [new(Heavy, 65.5, true)] },
    };

    [Theory]
    [MemberData(nameof(UnexplainedPressure))]
    public void Pressure_one_throttled_worker_does_not_explain_closes_the_gate(
        string situation, double availableGiB, WorkerMemoryPressure[] workers)
    {
        var decision = HostMemoryAdmission.Decide(Sample(available: (long)(availableGiB * GiB), pressure: 66.0), workers);

        Assert.True(decision.Reason == ClaimGateReasons.MemoryPressure, situation);
        Assert.Null(decision.ThrottledWorker);
    }

    [Fact]
    public void Too_little_available_memory_closes_the_gate_whatever_explains_the_pressure()
        => Assert.Equal(ClaimGateReasons.MemoryAvailable, HostMemoryAdmission.Decide(
            Sample(available: 9 * GiB, pressure: 66.0), [new(Heavy, 65.5, true)]).Reason);

    [Fact]
    public void Telemetry_carries_available_memory_swap_and_the_three_pressure_values()
    {
        if (!OperatingSystem.IsLinux()) return;
        var proc = Path.Combine(Path.GetTempPath(), "host-memory-proc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(proc, "pressure"));
        try
        {
            File.WriteAllText(Path.Combine(proc, "meminfo"),
                "MemTotal:       65011712 kB\nMemAvailable:    7812500 kB\nSwapTotal:       7340032 kB\nSwapFree:              0 kB\n");
            File.WriteAllText(Path.Combine(proc, "loadavg"), "311.00 250.00 120.00 3/2000 1\n");
            File.WriteAllText(Path.Combine(proc, "pressure", "cpu"), "some avg10=61.50 avg60=50.00 avg300=30.00 total=1\n");
            File.WriteAllText(Path.Combine(proc, "pressure", "memory"),
                "some avg10=88.20 avg60=70.00 avg300=40.00 total=1\nfull avg10=60.00 avg60=50.00 avg300=30.00 total=1\n");
            File.WriteAllText(Path.Combine(proc, "pressure", "io"), "some avg10=99.00 avg60=98.00 avg300=90.00 total=1\n");

            var sample = new HostTelemetrySampler(proc: proc).SampleNow(10);
            var wire = RunnerCapabilityProbe.Telemetry(sample)!;

            Assert.Equal(7812500L * 1024, sample.MemoryAvailableBytes);
            Assert.Equal(7340032L * 1024, sample.SwapUsedBytes);
            Assert.Equal(61.5, sample.CpuPressureAvg10);
            Assert.Equal(88.2, sample.MemoryPressureAvg10);
            Assert.Equal(99.0, sample.IoPressureAvg10);
            Assert.Equal(sample.MemoryAvailableBytes, wire.MemoryAvailableBytes);
            Assert.Equal(88.2, wire.MemoryPressureAvg10);
            Assert.Equal(99.0, wire.IoPressureAvg10);
            Assert.Equal(61.5, wire.CpuPressureAvg10);
        }
        finally { Directory.Delete(proc, recursive: true); }
    }

    [Fact]
    public void Kernel_without_pressure_information_reports_none()
        => Assert.Null(HostTelemetrySampler.ParsePressureSomeAvg10([]));

    [Theory]
    [InlineData(6, 10, true)]
    [InlineData(5, 10, false)]
    [InlineData(1, 1, true)]
    [InlineData(0, 4, false)]
    public void Post_merge_waits_while_coding_slots_are_busy_beyond_its_share(int active, int max, bool waits)
    {
        var reason = PostMergeCodingShare.Refusal(active, max);

        Assert.Equal(waits, reason is not null);
        if (waits) Assert.Equal($"coding slots {active}/{max} in use, above the post-merge share of 50%", reason);
    }

    private static HostResourceAdmissionDecision Decide(
        HostTelemetrySample sample, IReadOnlyList<WorkerMemoryPressure>? workers = null)
        => HostAdmissionPolicy.DecideResources(sample, 0, 4, 1.5, envelope: null, roleQuotaCores: null,
            diskPressure: null, isReview: false, Now, workers: workers);

    private static HostTelemetrySample Sample(long? available, double? pressure, long? total = 62 * GiB)
        => new(Now, 20, 2.0, 2.0, 2.0, available is { } free && total is { } all ? all - free : null, total,
            0, 0, 0, 0, 12, 1, MemoryAvailableBytes: available, MemoryPressureAvg10: pressure);
}
