using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

internal static class TaskServerCgroupCpu
{
    internal static (string Scope, CgroupReading Reading)? Read()
        => OperatingSystem.IsLinux() ? Read(ReadFile) : null;

    internal static (string Scope, CgroupReading Reading)? Read(Func<string, string?> readFile)
    {
        var membership = readFile("/proc/self/cgroup")?.Split('\n')
            .FirstOrDefault(line => line.StartsWith("0::/", StringComparison.Ordinal))?[3..];
        if (membership is null || membership.Split('/').Any(segment => segment is "." or "..")) return null;

        var directory = "/sys/fs/cgroup" + membership.TrimEnd('/');
        // A private cgroup namespace can expose the service as /. The real
        // hierarchy root has no cgroup.type and represents the entire host.
        if (membership == "/" && readFile(directory + "/cgroup.type") is null) return null;

        var usage = CgroupCpuCounter.ParseMicroseconds(readFile(directory + "/cpu.stat"));
        return usage is null ? null : (membership, new CgroupReading(usage, null));
    }

    private static string? ReadFile(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
