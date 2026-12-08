extern alias Runner;

using System.Text.Json;
using System.Text.Json.Serialization;

using AgentStudio.Shared;
using Xunit;

using RunnerWire = Runner::AgentRunner;

namespace AgentStudio.Tests;

public sealed class RunnerLeaseRequestContractTests
{
    private static readonly DateTime ObservedAt = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions StrictWireJson = new(WireJson)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Monolith_reads_runner_claim_fields(bool includeTelemetry)
    {
        var request = new RunnerWire.RunnerClaimRequest(
            "runner-1", "Runner 1", "runner-host", 42, "remote-runner",
            RequestedTtlSeconds: 120,
            Telemetry: includeTelemetry ? Telemetry() : null,
            AvailableSlots: 2,
            ActiveSlots: 1,
            IdempotencyKey: "claim-1",
            ActiveTaskKeys: ["AGT-1"],
            Inventory: Inventory(),
            ProjectPreflight: new("PROJ-1", "fingerprint", true, "checked", ObservedAt,
                "https://example.test/fetch", "https://example.test/push"),
            EffectiveMaxParallelism: 4,
            EffectiveMaxParallelismAppliedAt: ObservedAt,
            BootstrapMaxParallelism: 3,
            CapabilityInstanceId: "instance-1",
            RequiredCapabilities: ["coding-executor"],
            RepositoryCredentialGeneration: "generation-1");

        AssertReadsAllFields<RunnerClaimRequest>(JsonSerializer.SerializeToElement(request, WireJson));
    }

    [Fact]
    public void Monolith_reads_runner_heartbeat_fields()
    {
        var request = new RunnerWire.RunLeaseHeartbeatRequest(
            "AGT-1", "lease-1", 2, "runner-1",
            RequestedTtlSeconds: 120,
            AttemptId: "run-1",
            AuthorityEpoch: 3,
            IdempotencyKey: "renew-1",
            Inventory: Inventory(),
            StartedPromptSha256: new string('a', 64),
            Finalizing: true);

        AssertReadsAllFields<RunLeaseHeartbeatRequest>(JsonSerializer.SerializeToElement(request, WireJson));
    }

    private static void AssertReadsAllFields<TRequest>(JsonElement sent)
    {
        var received = sent.Deserialize<TRequest>(StrictWireJson);
        Assert.NotNull(received);
        Assert.True(JsonElement.DeepEquals(sent, JsonSerializer.SerializeToElement(received, WireJson)),
            $"The monolith did not preserve the runner's {typeof(TRequest).Name} payload.");
    }

    private static RunnerWire.RunnerProcessInventory Inventory() => new(
        ObservedAt,
        [new("run-1", "AGT-1", 42, "/worktrees/AGT-1", ObservedAt.AddMinutes(-2))],
        [new("report-1", "worktree-hygiene", ObservedAt, "reported", "sample report", "run-1", "AGT-1", 42)],
        ["action-1"]);

    private static RunnerWire.HostTelemetrySample Telemetry() => new(
        ObservedAt, 25, 1, 2, 3, 4096, 8192, 10, 20, 1, 2, 8, 1,
        TaskServerConnectionStatus: "connected",
        TaskServerConnectionObservedAt: ObservedAt,
        TaskServerConnectionFailureStartedAt: ObservedAt.AddMinutes(-2),
        TaskServerConnectionConsecutiveFailures: 1,
        TaskServerConnectionEscalatedAt: ObservedAt.AddMinutes(-1),
        TaskServerConnectionLastError: "sample error",
        TaskServerConnectionLastRecoveredAt: ObservedAt,
        Filesystems: [new("worktree", "/worktrees", 100, 200, new Dictionary<string, long> { ["worktrees"] = 25 })],
        Placement: new("container", "runner-container", "machine-1", [new("machine-1", "vm")],
            "kvm", "kernel-1", "runner-host", "kvm", "kvm", "docker"),
        NetworkReceiveBytesPerSecond: 50,
        NetworkTransmitBytesPerSecond: 60,
        SwapUsedBytes: 100,
        SwapTotalBytes: 200,
        MemoryAvailableBytes: 2048,
        CpuPressureAvg10: 1,
        MemoryPressureAvg10: 2,
        IoPressureAvg10: 3);
}
