using System.Diagnostics;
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
            VerifyPostContainer(grant);
            return;
        }

        var path = Path.Combine(options.StateDir, "launch-probes", Guid.NewGuid().ToString("N"));
        var group = WorkerCgroup.PreparePhysical(options, path, grant, log);
        try
        {
            var launch = WorkerCgroup.Launch("/bin/true", [], group);
            if (RunProbe(launch.FileName, launch.Arguments) != "")
                throw new PhysicalLaunchException(grant, "The role could not attach to its delegated cgroup.");
            var actual = WorkerCgroup.ObservePhysical(group.CgroupDirectory);
            if (actual is null || !WorkerCgroup.MatchesPhysicalCeilings(actual, grant, group.Envelope))
                throw new PhysicalLaunchException(grant, "A parent cgroup clamps the role below its launch grant.");
            WorkerCgroup.LogPhysical(path, grant, log);
        }
        finally
        {
            WorkerCgroup.ReleasePhysical(path, grant, log);
            Directory.Delete(path, recursive: true);
        }
    }

    private static void VerifyPostContainer(PhysicalHostGrant grant)
    {
        var settings = PostWorkHostOptions.From(Environment.GetEnvironmentVariable, OperatingSystem.IsWindows());
        if (!OperatingSystem.IsLinux() || settings.Executor != PostWorkExecutorKinds.Container)
            throw new PhysicalLaunchException(grant, "The post role requires a Linux container executor.");
        var podman = Path.GetFileName(settings.ContainerRuntime) == "podman";
        var format = podman ? "{{.Host.CgroupsVersion}}" : "{{.CgroupVersion}}";
        if (RunProbe(settings.ContainerRuntime, ["info", "--format", format]) is not ("2" or "v2"))
            throw new PhysicalLaunchException(grant, "The post container runtime did not verify cgroup v2.");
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
