using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>Reaps a command's Roslyn server, including on hosts without delegated cgroups.</summary>
public static class CommandCompilerServer
{
    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint GetUid();

    public static void Stop(string id, Action<string>? log)
    {
        if (!OperatingSystem.IsLinux() || !Guid.TryParseExact(id, "N", out _)) return;
        var uid = GetUid().ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var pid)) continue;
            try
            {
                var arguments = File.ReadAllText(Path.Combine(directory, "cmdline"))
                    .Split('\0', StringSplitOptions.RemoveEmptyEntries);
                if (!arguments.Contains("-pipename:" + id, StringComparer.Ordinal)) continue;
                var entry = arguments.Length > 1 && arguments[1] == "exec" ? 2 : 1;
                var executable = Path.GetFileName(arguments[0]);
                if (executable != "VBCSCompiler"
                    && (executable != "dotnet" || arguments.Length <= entry
                        || Path.GetFileName(arguments[entry]) != "VBCSCompiler.dll")) continue;
                var owner = File.ReadLines(Path.Combine(directory, "status"))
                    .FirstOrDefault(line => line.StartsWith("Uid:", StringComparison.Ordinal));
                if (owner?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) != uid)
                    continue;
                using var process = Process.GetProcessById(pid);
                process.Kill();
                if (!process.WaitForExit(2000))
                    log?.Invoke($"Test envelope compiler cleanup timed out for PID {pid}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Processes can exit between enumeration and inspection.
                if (Directory.Exists(directory) && ex is System.ComponentModel.Win32Exception)
                    log?.Invoke("Test envelope compiler cleanup: " + ex.Message);
            }
        }
    }
}
