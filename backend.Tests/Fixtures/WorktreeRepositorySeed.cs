using System.Diagnostics;

using AgentStudio.TestSupport;

using Xunit;

namespace AgentStudio.Tests;

internal static class WorktreeRepositorySeed
{
    internal static string CopySeedTo(string destination)
    {
        GitRepositoryTemplate.CopyTo("worktree-tests:main-readme:v1", destination, BuildSeed);
        return destination;
    }

    private static void BuildSeed(string root)
    {
        SeedGit(root, "init -q -b main");
        SeedGit(root, "config user.email test@example.com");
        SeedGit(root, "config user.name test");
        File.WriteAllText(Path.Combine(root, "README.md"), "seed");
        SeedGit(root, "add -A");
        SeedGit(root, "commit -q -m seed");
    }

    private static void SeedGit(string root, string args)
    {
        var (_, error, code) = RunGit(root, args);
        Assert.True(code == 0, $"git {args}: {error}");
    }

    internal static (string Out, string Err, int Code) RunGit(string cwd, string args)
    {
        var start = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit(15_000);
        return (output.GetAwaiter().GetResult(), error, process.ExitCode);
    }
}
