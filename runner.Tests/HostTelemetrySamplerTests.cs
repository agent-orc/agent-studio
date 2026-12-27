using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>AGT-5436: counting the owned folders never delays a host sample.</summary>
public sealed class HostTelemetrySamplerTests
{
    private static readonly DateTime Start = new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Sample_does_not_wait_for_the_folder_measurement_and_repeats_it_after_30_minutes()
    {
        using var probe = new BlockingFolderProbe();
        var sampler = new HostTelemetrySampler(probe: probe);

        // The sample runs beside the test, so a blocking sampler fails instead of hanging it.
        var first = await Task.Run(() => sampler.SampleNow(1, null, Start)).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.All(first.Filesystems!, disk => Assert.Null(disk.OwnedBytes));
        Assert.True(probe.Started.Wait(Deadline));
        // A running measurement is never joined by a second one, even when it is overdue.
        sampler.SampleNow(1, null, Start.AddMinutes(31));
        Assert.Equal(1, probe.FolderMeasurements);

        probe.Release.Set();
        await sampler.OwnedFolderMeasurement.WaitAsync(Deadline);

        var next = sampler.SampleNow(1, null, Start.AddMinutes(29));
        Assert.Equal(BlockingFolderProbe.Folders, next.Filesystems![0].OwnedBytes);
        await sampler.OwnedFolderMeasurement.WaitAsync(Deadline);
        Assert.Equal(1, probe.FolderMeasurements);

        sampler.SampleNow(1, null, Start.AddMinutes(31));
        await sampler.OwnedFolderMeasurement.WaitAsync(Deadline);
        Assert.Equal(2, probe.FolderMeasurements);
    }

    [Fact]
    public async Task Failed_folder_measurement_is_logged_once_and_repeated_after_30_minutes()
    {
        using var probe = new BlockingFolderProbe { Failure = new IOException("fixture") };
        probe.Release.Set();
        var log = new List<string>();
        var sampler = new HostTelemetrySampler(probe: probe, log: log.Add);

        foreach (var minutes in new[] { 0, 1, 29 })
        {
            var sample = sampler.SampleNow(1, null, Start.AddMinutes(minutes));
            await sampler.OwnedFolderMeasurement.WaitAsync(Deadline);
            Assert.All(sample.Filesystems!, disk => Assert.Null(disk.OwnedBytes));
        }
        Assert.Contains("fixture", Assert.Single(log));

        probe.Failure = null;
        sampler.SampleNow(1, null, Start.AddMinutes(31));
        await sampler.OwnedFolderMeasurement.WaitAsync(Deadline);
        Assert.Equal(2, probe.FolderMeasurements);
        Assert.Equal(BlockingFolderProbe.Folders,
            sampler.SampleNow(1, null, Start.AddMinutes(32)).Filesystems![0].OwnedBytes);
    }

    [Fact]
    public void Healthy_disk_starts_no_folder_measurement()
    {
        using var probe = new BlockingFolderProbe { Disk = FixedHostFilesystemProbe.Healthy };
        var sampler = new HostTelemetrySampler(probe: probe);

        sampler.SampleNow(1, null, Start);

        Assert.True(sampler.OwnedFolderMeasurement.IsCompleted);
        Assert.Equal(0, probe.FolderMeasurements);
    }

    private sealed class BlockingFolderProbe : IHostFilesystemProbe, IDisposable
    {
        internal static readonly Dictionary<string, long> Folders = new()
        {
            ["runner worktrees"] = 10, ["logs"] = 20, ["result archives"] = 30,
        };

        private int _folderMeasurements;

        internal FixedHostFilesystemProbe Disk { get; init; } = new(10L << 30, 100L << 30);
        internal Exception? Failure { get; set; }
        internal ManualResetEventSlim Started { get; } = new();
        internal ManualResetEventSlim Release { get; } = new();
        internal int FolderMeasurements => Volatile.Read(ref _folderMeasurements);

        public IReadOnlyList<HostFilesystemUsageDto> Measure(
            IEnumerable<(string Purpose, string Path)> paths,
            IEnumerable<(string Name, string Path)>? ownedDirectories = null)
        {
            var disks = Disk.Measure(paths);
            if (ownedDirectories is null) return disks;
            Interlocked.Increment(ref _folderMeasurements);
            Started.Set();
            Release.Wait(Deadline);
            if (Failure is { } failure) throw failure;
            Assert.Equal(Folders.Keys, ownedDirectories.Select(folder => folder.Name));
            return disks.Select(disk => disk with { OwnedBytes = Folders }).ToArray();
        }

        public void Dispose()
        {
            Release.Set();
            Started.Dispose();
        }
    }
}
