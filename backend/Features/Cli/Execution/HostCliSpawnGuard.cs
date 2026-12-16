using System.Diagnostics;
using System.Text;

namespace AgentStudio.Cli;

/// <summary>Last boundary before a provider CLI starts in the Studio API process.</summary>
public static class HostCliSpawnGuard
{
    public static Process? Start(ProcessStartInfo startInfo, bool networked, string? provider = null)
    {
        Validate(startInfo, networked, provider);
        return Process.Start(startInfo);
    }

    internal static Process StartCodexAppServer(IConfiguration config, string workingDirectory, string codexHome)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = GenericCliExecutionService.ResolveExecutable(config["CodexCli:Path"] ?? "codex"),
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("app-server");
        startInfo.Environment["CODEX_HOME"] = codexHome;
        startInfo.Environment.Remove("OPENAI_API_KEY");
        startInfo.Environment.Remove("CODEX_API_KEY");
        startInfo.Environment.Remove("CODEX_ACCESS_TOKEN");
        return HostCliSpawnGuard.Start(startInfo, !SecurityProfiles.IsLocal(config), CliTypes.Codex)
            ?? throw new IOException("Codex app-server could not start.");
    }

    public static void ValidateInteractive(bool networked)
    {
        if (networked)
            throw new InvalidOperationException("Host interactive CLI execution is disabled in the networked profile.");
    }

    public static void Validate(ProcessStartInfo startInfo, bool networked, string? provider = null)
    {
        if (!networked) return;
        var executable = (provider ?? Path.GetFileNameWithoutExtension(
            startInfo.FileName.Replace('\\', '/'))).ToLowerInvariant();
        if (executable is not ("claude" or "codex" or "gemini" or "agy")) return;
        throw new InvalidOperationException(
            $"Host {executable} execution is disabled in the networked profile; use a runner job.");
    }
}
