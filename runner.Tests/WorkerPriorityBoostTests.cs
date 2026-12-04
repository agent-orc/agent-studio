using AgentRunner;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-4302: priority boost for one leased worker, against a fake cgroup tree
/// in a temporary directory (plain files stand in for the kernel knobs).
/// </summary>
public sealed class WorkerPriorityBoostTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 27, 23, 8, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "agt4302-" + Guid.NewGuid().ToString("N"));
    private readonly string _delegated;
    private readonly string _worker;
    private readonly FakeLeases _leases = new();
    private readonly WorkerResourceEnvelope _envelope = WorkerResourceEnvelope.Compute(12, 2, 2, cpuBurst: 1.0);
    private DateTimeOffset _now = Start;

    public WorkerPriorityBoostTests()
    {
        _delegated = Path.Combine(_root, "agent-host.service");
        _worker = Path.Combine(_delegated, "worker-agt-4248");
        WriteKnobs(_delegated, 100, "1200000 100000");
        WriteKnobs(_worker, 100, _envelope.CpuMax);
        File.WriteAllText(Path.Combine(_worker, "cpu.stat"), "usage_usec 1000000\n");
        Directory.CreateDirectory(Path.Combine(_delegated, "worker-agt-4198"));
        _leases.Target = new("AGT-4248", "lease-1", 7, "gen-1", _worker);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private WorkerPriorityBoostService Service(bool platform = true)
        => new(Path.Combine(_root, "state"), _envelope, _leases, () => _now, platform);

    private static WorkerBoostHostAuthority Authority(bool granted = true, bool admission = true)
        => new("host-a", granted, 1000, 600, 40.0, admission, "runner-restore-authority");

    private static WorkerPriorityBoostRequest Request(int weight = 1000, int cpu = 600, string lease = "lease-1")
        => new("AGT-4248", lease, 7, "host-a", "pace change before 06:13",
            Start.AddHours(7), weight, cpu, TimeSpan.FromHours(1));

    private static void WriteKnobs(string directory, int weight, string cpuMax)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "cpu.weight"), weight + "\n");
        File.WriteAllText(Path.Combine(directory, "cpu.max"), cpuMax + "\n");
    }

    private string Knob(string name) => File.ReadAllText(Path.Combine(_worker, name)).Trim();

    private WorkerBoostReceipt PreviewAndApply(WorkerPriorityBoostService service)
    {
        var preview = service.Preview(Request(), Authority());
        Assert.Equal(WorkerBoostOutcome.Previewed, preview.Outcome);
        return service.Apply(preview.Preview!, Authority());
    }

    [Fact]
    public void Apply_WritesAndRecordsEffectiveLimits()
    {
        var preview = Service().Preview(Request(), Authority());
        Assert.Equal(WorkerBoostOutcome.Previewed, preview.Outcome);
        Assert.Equal(100, preview.Preview!.BaselineWeight);
        Assert.Equal(_envelope.CpuQuotaPercent, preview.Preview.BaselineCpuPercent);
        Assert.Equal(900, preview.Preview.RemainingAggregateCpuPercent); // 1200% minus one sibling floor of 300%

        var receipt = Service().Apply(preview.Preview, Authority());

        Assert.Equal(WorkerBoostOutcome.Applied, receipt.Outcome);
        Assert.Equal((100, 1000), (receipt.OldWeight, receipt.NewWeight));
        Assert.Equal(600, receipt.NewCpuPercent);
        Assert.Equal("1000", Knob("cpu.weight"));
        Assert.Equal("600000 100000", Knob("cpu.max"));
    }

    [Theory]
    [InlineData(20_000, 600, "1..10000")]
    [InlineData(2000, 600, "host maximum 1000")]
    [InlineData(1000, 800, "host maximum 600")]
    [InlineData(50, 600, "never lower")]
    public void Preview_RefusesExcessiveSettings(int weight, int cpu, string reason)
    {
        var receipt = Service().Preview(Request(weight, cpu), Authority());
        Assert.Equal(WorkerBoostOutcome.Refused, receipt.Outcome);
        Assert.Contains(reason, receipt.Detail);
        Assert.Equal("100", Knob("cpu.weight"));
    }

    [Fact]
    public void Preview_RefusesCeilingAboveSiblingFloors()
    {
        Directory.CreateDirectory(Path.Combine(_delegated, "worker-three"));
        Directory.CreateDirectory(Path.Combine(_delegated, "worker-four"));
        var receipt = Service().Preview(Request(), Authority()); // 1200 - 3*300 = 300 < 600
        Assert.Equal(WorkerBoostOutcome.Refused, receipt.Outcome);
        Assert.Contains("sibling floors", receipt.Detail);
    }

    [Fact]
    public void Preview_RefusesUnderPressureOrClosedAdmission()
    {
        File.WriteAllText(Path.Combine(_delegated, "cpu.pressure"), "some avg10=75.00 avg60=50.00 avg300=10.00 total=1\n");
        Assert.Contains("pressure", Service().Preview(Request(), Authority()).Detail);
        File.Delete(Path.Combine(_delegated, "cpu.pressure"));
        Assert.Contains("admission", Service().Preview(Request(), Authority(admission: false)).Detail);
    }

    [Fact]
    public void UnsupportedSystems_ReturnExplicitRefusal()
    {
        Assert.Contains("unsupported system", Service(platform: false).Preview(Request(), Authority()).Detail);
        File.Delete(Path.Combine(_worker, "cpu.weight"));
        var receipt = Service().Preview(Request(), Authority());
        Assert.Equal(WorkerBoostOutcome.Refused, receipt.Outcome);
        Assert.Contains("unsupported system", receipt.Detail);
    }

    [Fact]
    public void Apply_WithoutScopedCapability_StaysProposalOnly()
    {
        var preview = Service().Preview(Request(), Authority(granted: false));
        Assert.Equal(WorkerBoostOutcome.Previewed, preview.Outcome);
        Assert.Contains("proposal-only", preview.Detail);
        var receipt = Service().Apply(preview.Preview!, Authority(granted: false));
        Assert.Equal(WorkerBoostOutcome.Refused, receipt.Outcome);
        Assert.Equal("100", Knob("cpu.weight"));
    }

    [Fact]
    public void ReadyOnlyCard_IsHandedToDispatcher()
    {
        _leases.Target = null;
        Assert.Equal(WorkerBoostOutcome.HandedOffToDispatcher, Service().Preview(Request(), Authority()).Outcome);
    }

    [Fact]
    public void Apply_RefusesAfterWorkerExitOrLeaseReuse()
    {
        var service = Service();
        var preview = service.Preview(Request(), Authority()).Preview!;

        _leases.Target = _leases.Target! with { Generation = "gen-2" }; // successor reuses lease slot
        Assert.Contains("changed since the preview", service.Apply(preview, Authority()).Detail);

        _leases.Target = null; // worker exited
        Assert.Equal(WorkerBoostOutcome.HandedOffToDispatcher, service.Apply(preview, Authority()).Outcome);
        Assert.Equal("100", Knob("cpu.weight"));
    }

    [Fact]
    public void Apply_RefusesExpiredPreview()
    {
        var service = Service();
        var preview = service.Preview(Request(), Authority()).Preview!;
        _now += TimeSpan.FromMinutes(3);
        Assert.Contains("expired", service.Apply(preview, Authority()).Detail);
    }

    [Fact]
    public void SecondBoostOnHost_IsSerialized()
    {
        var service = Service();
        Assert.Equal(WorkerBoostOutcome.Applied, PreviewAndApply(service).Outcome);
        var other = Path.Combine(_delegated, "worker-agt-4198");
        WriteKnobs(other, 100, _envelope.CpuMax);
        _leases.Target = new("AGT-4198", "lease-2", 3, "gen-9", other);
        var request = new WorkerPriorityBoostRequest("AGT-4198", "lease-2", 3, "host-a", "deadline",
            Start.AddHours(7), 400, 300, TimeSpan.FromHours(1));
        var preview = service.Preview(request, Authority()).Preview!;
        Assert.Contains("another priority boost", service.Apply(preview, Authority()).Detail);
    }

    [Fact]
    public void Expiry_RestoresPriorValues_WithReceipt()
    {
        var service = Service();
        PreviewAndApply(service);
        Assert.Null(service.RestoreIfExpired("host-a"));
        File.WriteAllText(Path.Combine(_worker, "cpu.stat"), "usage_usec 31000000\n");
        _now += TimeSpan.FromHours(1);

        var receipt = service.RestoreIfExpired("host-a")!;

        Assert.Equal(WorkerBoostOutcome.Restored, receipt.Outcome);
        Assert.Equal(WorkerBoostRestoreTrigger.Expiry, receipt.RestoreTrigger);
        Assert.Equal(TimeSpan.FromHours(1), receipt.Duration);
        Assert.Equal(30.0, receipt.ProgressCpuSeconds);
        Assert.Equal("runner-restore-authority", receipt.RestoreAuthority);
        Assert.Equal("100", Knob("cpu.weight"));
        Assert.Equal(_envelope.CpuMax, Knob("cpu.max"));
        Assert.Null(service.RecoverAfterRestart("host-a"));
    }

    [Fact]
    public void RestartRecovery_RestoresFromJournal()
    {
        PreviewAndApply(Service());
        var receipt = Service().RecoverAfterRestart("host-a")!; // a new process instance
        Assert.Equal(WorkerBoostOutcome.Restored, receipt.Outcome);
        Assert.Equal(WorkerBoostRestoreTrigger.Restart, receipt.RestoreTrigger);
        Assert.Equal("100", Knob("cpu.weight"));
    }

    [Fact]
    public void Restore_NeverWritesIntoSuccessorGeneration()
    {
        var service = Service();
        PreviewAndApply(service);
        _leases.Target = _leases.Target! with { LeaseId = "lease-9", Generation = "gen-2" };
        File.WriteAllText(Path.Combine(_worker, "cpu.weight"), "250\n"); // successor's own value

        var receipt = service.Restore("host-a", "AGT-4248", WorkerBoostRestoreTrigger.TerminalAttempt)!;

        Assert.Equal(WorkerBoostOutcome.RestoreSkipped, receipt.Outcome);
        Assert.Null(receipt.ProgressCpuSeconds);
        Assert.Equal("250", Knob("cpu.weight"));
        Assert.Null(service.RecoverAfterRestart("host-a"));
    }

    [Fact]
    public void Cancel_LeavesForeignValuesUntouched()
    {
        var service = Service();
        PreviewAndApply(service);
        File.WriteAllText(Path.Combine(_worker, "cpu.weight"), "777\n");

        var receipt = service.Restore("host-a", "AGT-4248", WorkerBoostRestoreTrigger.Cancel)!;

        Assert.Equal(WorkerBoostOutcome.RestoreSkipped, receipt.Outcome);
        Assert.Equal(777, receipt.ObservedWeight);
        Assert.Equal("777", Knob("cpu.weight"));
    }

    private sealed class FakeLeases : IWorkerBoostLeaseView
    {
        public WorkerBoostTarget? Target { get; set; }

        public WorkerBoostTarget? Find(string cardId, string host)
            => Target is { } t && t.CardId == cardId && host == "host-a" ? t : null;
    }
}
