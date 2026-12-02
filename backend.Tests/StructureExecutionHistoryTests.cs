using AgentStudio.Management;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

public sealed class StructureExecutionHistoryTests
{
    private static readonly DateTime At = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Two_daemons_share_host_cpu_but_keep_independent_slots_and_attempts()
    {
        var history = new StructureExecutionHistory();
        var a = Report("review-a", "a1", At, At, 2, 1, 2.5);
        var b = Report("review-b", "b1", At, At.AddSeconds(-1), 8, 3, 2.2);
        var visible = Lease(a, "visible", "a");
        var foreign = Lease(b, "foreign", "b");
        history.Sample(At, [a, a, b], new(At, [visible, visible, foreign], false), "studio", null);
        var frame = Assert.Single(history.Read(At, null, _ => true).Frames);

        var cpu = Assert.Single(frame.HostCpu);
        Assert.Equal((80d, 12, "vm", "boot", At), (cpu.WholeHostPercent, cpu.LogicalCores,
            cpu.Location.MachineId, cpu.Location.KernelId, cpu.Sample.ObservedAt));
        Assert.Equal("machine", cpu.Location.Ancestors[0].Id);
        var taskServer = Assert.Single(frame.ContainerCpu);
        Assert.Equal(("server-container", "task-server", 2.5, At.AddSeconds(-2)),
            (taskServer.ContainerId, taskServer.Role, taskServer.CpuCoresUsed, taskServer.Sample.ObservedAt));
        Assert.Collection(frame.RoleSlots,
            role => Assert.Equal(("review-a", 2, 1), (role.ExecutorId, role.Advertised.Slots, role.Occupied?.Slots)),
            role => Assert.Equal(("review-b", 8, 3), (role.ExecutorId, role.Advertised.Slots, role.Occupied?.Slots)));
        Assert.Equal(2, frame.Workloads.Bindings!.Count);

        history.Sample(At.AddSeconds(15), [a, b], new(At.AddSeconds(15), [visible, foreign], false), "studio", null);
        var filtered = history.Read(At.AddSeconds(15), null, id => id == "visible");
        var duplicate = filtered.Frames[^1];
        Assert.Empty(duplicate.HostCpu);
        Assert.Empty(duplicate.ContainerCpu);
        Assert.Empty(duplicate.RoleSlots);
        Assert.All(filtered.Frames, sample =>
            Assert.Equal("a", Assert.Single(sample.Workloads.Bindings!).Lease.AttemptId));
        Assert.Equal("review-a", Assert.Single(filtered.CurrentWorkloads!.Bindings!).Lease.ExecutorId);
    }

    [Fact]
    public void Restart_and_late_samples_do_not_restore_old_bindings_or_cpu()
    {
        var history = new StructureExecutionHistory();
        var a = Report("review", "old", At, At, 4, 1, 3.0);
        var old = Lease(a, "project", "old-attempt");
        history.Sample(At, [a], new(At, [old], false), "studio", null);

        var restartAt = At.AddSeconds(15);
        var restart = Report("review", "new", restartAt, restartAt, 4, 0, null, "new-boot");
        history.Sample(restartAt, [restart], new(restartAt, [old], false), "studio", null);
        var replaced = history.Read(restartAt, null, _ => true).Frames[^1];
        Assert.Equal("new", Assert.Single(replaced.RoleSlots).InstanceId);
        Assert.Equal("new-boot", Assert.Single(replaced.HostCpu).Location.KernelId);
        Assert.Null(Assert.Single(replaced.ContainerCpu).CpuCoresUsed);
        Assert.Empty(replaced.Workloads.Bindings!);

        var next = restartAt.AddSeconds(15);
        var late = restart with { LastSeenAt = next, Telemetry = a.Telemetry };
        history.Sample(next, [a, late], new(next, [old], false), "studio", null);
        var afterLate = history.Read(next, null, _ => true).Frames[^1];
        Assert.Empty(afterLate.HostCpu);
        Assert.Empty(afterLate.ContainerCpu);
        Assert.Empty(afterLate.RoleSlots);
        Assert.Empty(afterLate.Workloads.Bindings!);

        var delayed = next.AddSeconds(15);
        history.Sample(delayed, [a], new(delayed, [old], false), "studio", null);
        Assert.Empty(history.Read(delayed, null, _ => true).CurrentWorkloads!.Bindings!);
    }

    [Fact]
    public void Future_heartbeat_and_cgroup_do_not_hide_the_next_on_time_measurements()
    {
        var history = new StructureExecutionHistory();
        var initial = Report("review", "a", At, At, 4, 1, 1);
        history.Sample(At, [initial], null, "studio", null);

        var skewedAt = At.AddSeconds(15);
        var skewed = Report("review", "a", At, skewedAt.AddMinutes(1), 99, 99, 99)
            with { LastSeenAt = skewedAt };
        history.Sample(skewedAt, [skewed], null, "studio", null);
        var afterSkew = history.Read(skewedAt, null, _ => true).Frames[^1];
        Assert.Empty(afterSkew.HostCpu);
        Assert.Empty(afterSkew.ContainerCpu);
        Assert.Empty(afterSkew.RoleSlots);

        var nextAt = skewedAt.AddSeconds(15);
        var next = Report("review", "a", At, nextAt, 6, 2, 2);
        history.Sample(nextAt, [next], null, "studio", null);
        var recovered = history.Read(nextAt, null, _ => true).Frames[^1];
        Assert.Equal(nextAt, Assert.Single(recovered.HostCpu).Sample.ObservedAt);
        Assert.Equal(2, Assert.Single(recovered.ContainerCpu).CpuCoresUsed);
        var slots = Assert.Single(recovered.RoleSlots);
        Assert.Equal((6, 2), (slots.Advertised.Slots, slots.Occupied?.Slots));
    }

    [Fact]
    public void Rejected_future_heartbeat_does_not_place_current_observations()
    {
        var history = new StructureExecutionHistory();
        var skewed = Report("review", "a", At, At.AddMinutes(1), 4, 1, 1, boot: "future-boot") with { LastSeenAt = At };
        history.Sample(At, [skewed], new(At, [Lease(skewed, "project", "a")], false), "studio", null);
        var binding = Assert.Single(history.Read(At, null, _ => true).CurrentWorkloads!.Bindings!);
        Assert.Null(binding.Location.KernelId);
        Assert.Equal("vm", binding.Location.MachineId);
    }

    [Fact]
    public void Missing_cgroup_keeps_the_timestamp_used_to_reject_old_advertisements()
    {
        var history = new StructureExecutionHistory();
        var initial = Report("review", "a", At, At, 4, 1, 1) with { RoleMaxParallelism = 3 };
        history.Sample(At, [initial], null, "studio", null);

        var missingAt = At.AddSeconds(15);
        var missing = initial with { LastSeenAt = missingAt,
            Telemetry = initial.Telemetry! with { ObservedAt = missingAt, Structure = null } };
        history.Sample(missingAt, [missing], null, "studio", null);
        var afterMissing = history.Read(missingAt, null, _ => true).Frames[^1];
        Assert.Empty(afterMissing.ContainerCpu);
        var fallback = Assert.Single(afterMissing.RoleSlots);
        Assert.Equal(3, fallback.Advertised.Slots);

        var lateAt = missingAt.AddSeconds(15);
        var obsolete = Report("review", "a", At, At.AddSeconds(-5), 99, 0, 99);
        var late = missing with { LastSeenAt = lateAt,
            Telemetry = missing.Telemetry! with { ObservedAt = lateAt, Structure = obsolete.Telemetry!.Structure } };
        history.Sample(lateAt, [late], null, "studio", null);
        var afterLate = history.Read(lateAt, null, _ => true).Frames[^1];
        Assert.Empty(afterLate.ContainerCpu);
        var delayed = Assert.Single(afterLate.RoleSlots);
        Assert.Equal((fallback.Role, 3), (delayed.Role, delayed.Advertised.Slots));

        var nextAt = lateAt.AddSeconds(15);
        var next = Report("review", "a", At, nextAt, 6, 2, 2);
        history.Sample(nextAt, [next], null, "studio", null);
        var recovered = history.Read(nextAt, null, _ => true).Frames[^1];
        Assert.Equal(2, Assert.Single(recovered.ContainerCpu).CpuCoresUsed);
        Assert.Equal(6, Assert.Single(recovered.RoleSlots).Advertised.Slots);
    }

    [Fact]
    public void Expired_cgroup_role_falls_back_to_registration_capabilities()
    {
        var history = new StructureExecutionHistory();
        var expiresAt = At.AddSeconds(15);
        var report = Report("review", "a", At, At, 4, 1, 1) with { RoleMaxParallelism = 3 };
        var telemetry = report.Telemetry!;
        report = report with { Telemetry = telemetry with { Structure = telemetry.Structure! with { FreshUntil = expiresAt } } };

        history.Sample(At, [report], null, "studio", null);
        var fresh = Assert.Single(history.Read(At, null, _ => true).Frames[^1].RoleSlots);
        Assert.Equal(("review", 4), (fresh.Role, fresh.Advertised.Slots));

        history.Sample(expiresAt, [report], null, "studio", null);
        var expired = Assert.Single(history.Read(expiresAt, null, _ => true).Frames[^1].RoleSlots);
        Assert.Equal(("coding", 3, 1), (expired.Role, expired.Advertised.Slots, expired.Occupied?.Slots));
    }

    [Fact]
    public void Expiration_and_retention_preserve_history_and_distinguish_missing_from_idle()
    {
        var history = new StructureExecutionHistory();
        var report = Report("review", "a", At, At, 4, 0, null);
        var lease = Lease(report, "project", "attempt") with { ExpiresAt = At.AddSeconds(4) };
        history.Sample(At, [report], new(At, [lease], false), "studio", null);
        Assert.False(history.IsDue(At.AddSeconds(14)));
        Assert.True(history.IsDue(At.AddSeconds(15)));

        var expired = history.Read(At.AddSeconds(4), null, _ => true);
        Assert.Empty(expired.CurrentWorkloads!.Bindings!);
        Assert.Equal(At.AddSeconds(4), Assert.Single(Assert.Single(expired.Frames).Workloads.Bindings!).Sample.FreshUntil);
        Assert.Null(history.Read(At.AddSeconds(30), null, _ => true).CurrentWorkloads!.Bindings);

        for (var n = 1; n <= 70; n++)
            history.Sample(At.AddSeconds(n * 15), null, null, "studio", null);
        var retained = history.Read(At.AddSeconds(70 * 15), null, _ => true);
        Assert.Equal(60, retained.Frames.Count);
        Assert.All(retained.Frames, frame => Assert.False(frame.CapacityAvailable));
        Assert.Null(retained.CurrentWorkloads!.Bindings);
    }

    internal static RunnerCapabilitySnapshotDto Report(string runner, string instance, DateTime registered, DateTime at,
        int slots, int busy, double? containerCores, string boot = "boot") =>
        new(runner, runner, "vm", instance, "test", TaskServerProtocol.Current, "active", registered, at,
            new("vm", "open", null, null, null, null), [],
            new(at, 80, null, null, null, null, null, null, null, null, null, 12, busy,
                Placement: new("vm", Ancestors: [new("machine", "physical")], KernelId: boot),
                Structure: new(at.AddSeconds(-2), runner, at.AddSeconds(88), runner, "review", null, [], null, [],
                    [new("server-container", "task-server", new(null, null, containerCores), null, null, null)], [],
                    SlotLimit: slots)));

    internal static ExecutionAttemptLease Lease(RunnerCapabilitySnapshotDto report, string project, string attempt) =>
        new("review", attempt, project, "card-id-" + attempt, "CARD-" + attempt, report.RunnerId, report.InstanceId,
            report.HostId, report.RegisteredAt.AddSeconds(-5), At.AddSeconds(80));
}
