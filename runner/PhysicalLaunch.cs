using System.Diagnostics;
using System.Globalization;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal sealed class PhysicalLaunchException(PhysicalHostGrant grant, string message) : IOException(message)
{
    internal PhysicalHostGrant Grant { get; } = grant;
}

public sealed record PhysicalCgroupObservation(
    string? CpuMax, long MemoryMaxBytes, long TasksMax, long ThrottledPeriods, long ThrottledMicroseconds);

internal static class PhysicalLaunch
{
    internal static void Verify(RunnerOptions options, RuntimeCapacitySettingsDto capacity, Action<string> log)
    {
        var profile = capacity.PhysicalReservation!;
        var halfCores = options.Role switch
        {
            "review" => profile.ReviewHalfCores,
            "gate" => profile.GateHalfCores,
            "post" => profile.PostHalfCores,
            _ => profile.CodingHalfCores,
        };
        var resources = profile.Resources;
        var grant = new PhysicalHostGrant(capacity.PhysicalHostId ?? capacity.HostId, capacity.AllocationVersion,
            halfCores, resources is null ? null
                : new(resources.MemoryBytesPerHalfCore * halfCores, resources.TasksPerHalfCore * halfCores));
        if (options.Role == "post")
        {
            VerifyPostContainer(grant,
                PostWorkHostOptions.From(Environment.GetEnvironmentVariable, OperatingSystem.IsWindows()));
            return;
        }

        var path = Path.Combine(options.StateDir, "launch-probes", Guid.NewGuid().ToString("N"));
        var group = WorkerCgroup.PreparePhysical(options, path, grant, log);
        try
        {
            var launch = WorkerCgroup.Launch("/bin/true", [], group);
            if (RunProbe(launch.FileName, launch.Arguments) != "")
                throw new PhysicalLaunchException(grant, "The role could not attach to its delegated cgroup.");
            WorkerCgroup.LogPhysical(path, grant, log);
        }
        finally
        {
            WorkerCgroup.ReleasePhysical(path, grant, log);
            Directory.Delete(path, recursive: true);
        }
    }

    internal static void VerifyPostContainer(PhysicalHostGrant grant, PostWorkHostOptions settings,
        Func<string, IReadOnlyList<string>, string?>? runProbe = null)
    {
        if (!OperatingSystem.IsLinux() || settings.Executor != PostWorkExecutorKinds.Container)
            throw new PhysicalLaunchException(grant, "The post role requires a Linux container executor.");
        runProbe ??= RunProbe;
        var podman = Path.GetFileName(settings.ContainerRuntime) == "podman";
        var format = podman ? "{{.Host.CgroupsVersion}}" : "{{.CgroupVersion}}";
        if (runProbe(settings.ContainerRuntime, ["info", "--format", format]) is not ("2" or "v2"))
            throw new PhysicalLaunchException(grant, "The post container runtime did not verify cgroup v2.");

        var work = Directory.CreateTempSubdirectory("agent-post-launch-probe-");
        var now = DateTime.UtcNow;
        var lease = new PostWorkLease("launch-probe-" + Guid.NewGuid().ToString("N"), "", "",
            settings.Executor, "", "", grant.HostId, 0, 0, now, now, grant.AllocationVersion, grant.HalfCores, grant);
        var step = new PostWorkStep("limits", "/bin/sh", ["-ec", """
            IFS=: read -r hierarchy controllers group < /proc/self/cgroup
            test "$hierarchy" = 0
            test -z "$controllers"
            for knob in cpu.max memory.max pids.max; do
                IFS= read -r value < "/sys/fs/cgroup${group%/}/$knob"
                printf '%s\n' "$value"
            done
            """], 5);
        try
        {
            // The container runs as uid 65532 and needs to enter the empty bind mount.
            File.SetUnixFileMode(work.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            var command = PostWorkContainerCommand.Run(lease, step, settings.Image!, settings.Network,
                work.FullName, localImageOnly: true);
            var output = runProbe(settings.ContainerRuntime, command);
            if (!MatchesPostCeilings(output, grant))
            {
                runProbe(settings.ContainerRuntime, ["rm", "-f", PostWorkContainerCommand.Name(lease, step)]);
                throw new PhysicalLaunchException(grant,
                    "The post container runtime did not apply the pinned launch limits.");
            }
        }
        finally { work.Delete(recursive: true); }
    }

    private static bool MatchesPostCeilings(string? output, PhysicalHostGrant grant)
    {
        var fields = output?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return fields is { Length: 4 }
            && long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var quota)
            && long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var period)
            && period > 0 && quota * 2m == period * (decimal)grant.HalfCores
            && fields[2] == (grant.Limits is { } limits
                ? WorkerCgroup.PageAlignedMemory(limits.MemoryBytes).ToString(CultureInfo.InvariantCulture)
                : (grant.HalfCores * (1L << 30)).ToString(CultureInfo.InvariantCulture))
            && fields[3] == (grant.Limits?.TasksMax ?? 256).ToString(CultureInfo.InvariantCulture);
    }

    private static string? RunProbe(string executable, IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Cannot start the launch probe.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(5000))
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            return null;
        }
        return process.ExitCode == 0 && Task.WaitAll([output, errors], 1000)
            ? output.Result.Trim() : null;
    }
}
