using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

public sealed class LinuxStructureCollectorTests : IDisposable
{
    private readonly TempWorkspace _root = new("structure-collector");
    private readonly DateTime _at = new(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
    private LinuxStructureCollector Collector() => new(Path.Join(_root.Path, "proc"), Path.Join(_root.Path, "sys"),
        Path.Join(_root.Path, "metadata"), 100);
    private void Write(string path, string value)
    {
        path = Path.Join(_root.Path, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
    }

    [Fact]
    public void Machine_counters_use_proc_and_a_missing_mount_does_not_hide_other_readings()
    {
        if (!OperatingSystem.IsLinux()) return;
        Write("proc/stat", "cpu 1 0 2 3 0 0 0 0\ncpu0 1\ncpu1 1\n");
        Write("proc/loadavg", "2.5 2 1 1/1 10");
        Write("proc/meminfo", "MemTotal: 1024 kB\nMemAvailable: 256 kB\n");
        var sampler = new HostTelemetrySampler(probe: FixedHostFilesystemProbe.Healthy, proc: Path.Join(_root.Path, "proc"));
        var machine = sampler.SampleNow(1);
        Assert.Equal((2, 2.5, 768L * 1024), (machine.CpuCores, machine.Load1, machine.MemoryUsedBytes));
        File.Delete(Path.Join(_root.Path, "proc/meminfo"));
        var partial = sampler.SampleNow(1);
        Assert.Null(partial.MemoryTotalBytes);
        Assert.Equal(2.5, partial.Load1);
    }

    [Theory]
    [InlineData("/runner work")]
    [InlineData("/runner work/jobs")]
    public void Kata_reports_only_the_shared_work_filesystem(string path)
    {
        for (var i = 0; i < 8; i++) Write($"sys/block/loop{i}/size", "8192");
        for (var i = 0; i < 16; i++) Write($"sys/block/ram{i}/size", "8192");
        Write("sys/block/zram0/size", "8192");
        Write("sys/block/vda/size", "198656");
        Write("sys/block/vda/dev", "252:0");
        Write("proc/self/mountinfo", @"34 1 0:44 / /runner\040work rw shared:1 - virtiofs kataShared rw");
        var work = new HostFilesystemUsageDto("runner work", path, 701L << 30, 933L << 30);
        var report = Collector().Read(_at, "host", "Coding", "coding", [work], new Dictionary<string, string>());
        var storage = Assert.Single(report.Devices);
        Assert.Equal(("Runner work", work.TotalBytes), (storage.Device, storage.SizeBytes));
        Assert.Equal(work, Assert.Single(storage.Filesystems));
    }

    [Theory]
    [InlineData("/data/jobs", "sda")]
    [InlineData("/database/jobs", "vdb")]
    [InlineData("/data/shared/jobs", "Runner work")]
    public void Work_usage_belongs_only_to_the_closest_mount(string path, string expected)
    {
        Write("sys/block/vdb/size", "4194304");
        Write("sys/block/vdb/dev", "252:16");
        Write("sys/block/sda/size", "4194304");
        Write("sys/block/sda/sda1/dev", "8:1");
        Write("proc/self/mountinfo", """
            34 1 252:16 / / rw - ext4 /dev/vdb rw
            35 34 8:1 / /data rw - ext4 /dev/sda1 rw
            36 35 0:44 / /data/shared rw - virtiofs kataShared rw
            """);
        var work = new HostFilesystemUsageDto("runner work", path, 50, 100);
        var devices = Collector().Read(_at, "host", "Coding", "coding", [work], new Dictionary<string, string>()).Devices;
        var owner = Assert.Single(devices, disk => disk.Filesystems.Count > 0);
        Assert.Equal(expected, owner.Device);
        Assert.Equal(work, Assert.Single(owner.Filesystems));
        Assert.Equal(expected == "Runner work" ? 3 : 2, devices.Count);
    }

    [Theory]
    [InlineData("/dev/sda1", "sda", "sda1")]
    [InlineData("/dev/vda", "vda", null)]
    [InlineData("/dev/mapper/jobs", "dm-0", null)]
    public void Btrfs_work_mount_with_anonymous_number_belongs_to_its_source_disk(string source, string disk, string? partition)
    {
        Write($"sys/block/{disk}/size", "4194304");
        Write($"sys/block/{disk}/dev", "8:0");
        if (partition != null) Write($"sys/block/{disk}/{partition}/dev", "8:1");
        if (disk == "dm-0") Write("sys/block/dm-0/dm/name", "jobs\n");
        Write("proc/self/mountinfo", $"35 1 0:44 /jobs /data rw shared:1 - btrfs {source} rw,subvol=/jobs");
        var work = new HostFilesystemUsageDto("runner work", "/data/jobs", 50, 100);
        var devices = Collector().Read(_at, "host", "Coding", "coding", [work], new Dictionary<string, string>()).Devices;
        var owner = Assert.Single(devices);
        Assert.Equal(disk, owner.Device);
        Assert.True(owner.Mounted);
        Assert.Equal(work, Assert.Single(owner.Filesystems));
    }

    [Fact]
    public void Keeps_data_devices_and_a_small_virtio_disk_mounted_by_partition()
    {
        foreach (var device in new[] { "nvme0n1", "sda", "md0", "vda", "vdb" })
            Write($"sys/block/{device}/size", device == "vda" ? "198656" : "4194304");
        Write("sys/block/vda/vda1/dev", "252:1");
        Write("proc/self/mountinfo", "34 1 252:1 / /boot rw - ext4 /dev/vda1 rw");
        var devices = Collector().Read(_at, "host", "Coding", "coding", [], new Dictionary<string, string>()).Devices;
        Assert.Equal(["md0", "nvme0n1", "sda", "vda", "vdb"], devices.Select(d => d.Device));
    }

    [Fact]
    public void Device_usage_joins_on_kernel_device_number_and_mount()
    {
        Write("sys/class/dmi/id/product_name", "Virtual Machine\n");
        Write("sys/block/md0/size", "1000");
        Write("sys/block/md0/dev", "9:0");
        Write("sys/block/md0/md/level", "raid1");
        Write("sys/block/md0/slaves/disk-a/dev", "8:1");
        Write("sys/block/md0/slaves/disk-b/dev", "8:2");
        Write("proc/self/mountinfo", "34 1 9:0 / /data rw - ext4 /dev/md0 rw\n");
        var mount = new HostFilesystemUsageDto("runner work", "/data", 50, 100);
        var report = Collector().Read(_at, "host", "Coding runner", "coding", [mount], new Dictionary<string, string>());
        var disk = Assert.Single(report.Devices);
        Assert.Equal(("md0", "raid1", 512000L), (disk.Device, disk.RaidLevel, disk.SizeBytes));
        Assert.Equal(["disk-a", "disk-b"], disk.Members);
        Assert.Equal(mount, Assert.Single(disk.Filesystems));
        Assert.Equal(("Virtual Machine", _at, "host", _at.AddSeconds(90)),
            (report.DmiProduct, report.ObservedAt, report.ObservedBy, report.FreshUntil));
        Assert.Null(report.StudioContainers);
    }

    [Fact]
    public void Service_workers_and_post_merge_use_their_own_counters()
    {
        Write("proc/self/cgroup", "0::/unit/daemon\n");
        Write("sys/fs/cgroup/unit/cpu.stat", "usage_usec 3000000\n");
        Write("sys/fs/cgroup/unit/memory.current", "300");
        Write("sys/fs/cgroup/unit/worker-one/memory.current", "120");
        Write(@"sys/fs/cgroup/system.slice/system-agent\x2dpost\x2dmerge\x2dwindow.slice/agent-post-merge-window@test.service/memory.current", "50");
        var cards = new Dictionary<string, string> { ["worker-one"] = "CARD-1" };
        var reader = Collector();
        var report = reader.Read(_at, "host", "Coding runner", "coding", [], cards);
        Assert.Equal(300, report.Service!.MemoryBytes);
        Assert.Equal(3000000, report.Service.CpuUsageMicroseconds);
        Assert.Null(report.Service.CpuCoresUsed);
        Assert.Equal(new("CARD-1", new(null, 120)), Assert.Single(report.Workers));
        Assert.Equal(50, Assert.Single(report.PostMergeUnits).Resources.MemoryBytes);
        Write("sys/fs/cgroup/unit/cpu.stat", "usage_usec 5000000\n");
        Assert.Equal(0.4, reader.Read(_at.AddSeconds(5), "host", "Coding", "coding", [], cards).Service!.CpuCoresUsed);
    }

    [Theory]
    [InlineData("OrchestratorApi.dll", "", "api")]
    [InlineData("orchestrator-engine.dll", "", "engine")]
    [InlineData("caddy", "Caddyfile.frontend", "web")]
    [InlineData("caddy", "Caddyfile.cloudflare", "edge")]
    public void Studio_slice_uses_container_init_and_keeps_partial_readings(string command, string mount, string role)
    {
        Write("sys/fs/cgroup/studio.slice/docker-demo.scope/cgroup.procs", "7\n");
        Write("sys/fs/cgroup/studio.slice/docker-demo.scope/memory.current", "111");
        Write("sys/fs/cgroup/system.slice/docker-other.scope/memory.current", "222");
        Write("proc/7/status", "NSpid:\t7\t1\n");
        Write("proc/7/stat", "7 (name with spaces) S " + string.Join(" ", Enumerable.Repeat("0", 18)) + " 200");
        Write("proc/7/cmdline", "entry\0" + command + "\0");
        Write("proc/7/mountinfo", $"20 1 8:0 /config/{mount} /etc/caddy/Caddyfile rw - ext4 /dev/sda rw");
        Write("proc/uptime", "20 0");
        var reader = Collector();
        StudioContainerReading Read() => Assert.Single(reader.Read(_at, "host", "Coding", "coding", [],
            new Dictionary<string, string>()).StudioContainers!);
        var container = Read();
        Assert.Equal((role, 111L, 18d), (container.Role, container.Resources.MemoryBytes, container.UptimeSeconds));
        Assert.Null(container.Restarts);
        Assert.Null(container.ImageTag);
        Write("metadata/containers/demo/config.v2.json", """{"Config":{"Image":"local/api:1"},"RestartCount":3}""");
        Assert.Equal(("local/api:1", 3), (Read().ImageTag, Read().Restarts));
        Write("metadata/containers/demo/config.v2.json", "{");
        Assert.Equal(111, Read().Resources.MemoryBytes);
    }

    [Fact]
    public void Task_server_in_Dockers_default_slice_uses_the_container_cpu_rate()
    {
        Write("sys/fs/cgroup/system.slice/docker-server.scope/cgroup.procs", "7\n");
        Write("sys/fs/cgroup/system.slice/docker-server.scope/cpu.stat", "usage_usec 3000000\n");
        Write("proc/7/status", "NSpid:\t7\t1\n");
        Write("proc/7/cmdline", "dotnet\0task-server.dll\0");
        var collector = Collector();
        var first = Assert.Single(collector.Read(_at, "runner", "Runner", "coding", [], new Dictionary<string, string>())
            .StudioContainers!);
        Assert.Equal(("server", "task-server"), (first.Id, first.Role));
        Assert.Null(first.Resources.CpuCoresUsed);

        Write("sys/fs/cgroup/system.slice/docker-server.scope/cpu.stat", "usage_usec 15500000\n");
        var second = Assert.Single(collector.Read(_at.AddSeconds(5), "runner", "Runner", "coding", [],
            new Dictionary<string, string>()).StudioContainers!);
        Assert.Equal(2.5, second.Resources.CpuCoresUsed);
    }

    public void Dispose() => _root.Dispose();
}
