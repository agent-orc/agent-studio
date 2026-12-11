using System.Diagnostics;
using System.Text.RegularExpressions;
using AgentStudio.Gates;
using AgentStudio.Git;
using Xunit;

namespace AgentStudio.Tests.Architecture;

[Trait("Category", "Guard")]
public sealed class HostGitInvocationGuardTests
{
    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("maintenance.auto", "false")]
    [InlineData("gc.auto", "0")]
    public async Task Async_and_streaming_starts_both_disable_automatic_maintenance(string key, string expected)
    {
        string[] args = ["config", "--get", key];
        var start = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var timeout = TimeSpan.FromSeconds(10);
        var result = await GitProcessBoundary.RunAsync(start, null, timeout, CancellationToken.None);
        Assert.True(result.Success, result.StandardError);
        Assert.Equal(expected, result.StandardOutput.Trim());

        var lines = new List<string>();
        await RemoteGateProcess.RunAsync("git", args, Environment.CurrentDirectory, timeout, CancellationToken.None, lines.Add);
        Assert.Equal(expected, Assert.Single(lines));
    }

    [Fact]
    public void EveryBackendGitLaunchUsesTheSharedRunnerOrDirectHardening()
    {
        var backend = Path.Combine(CSharpSourceScanner.RepoRoot(), "backend");
        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(backend, "*.cs", SearchOption.AllDirectories)
                     .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                         && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
        {
            var source = File.ReadAllText(file);
            var launches = Regex.Matches(source,
                "FileName\\s*=\\s*\"git\"|new\\s+ProcessStartInfo\\(\"git\"\\)").Count;
            // GitProcessBoundary hardens every start it runs or spans (AGT-3321).
            if (launches == 0 || source.Contains("GitProcessBoundary.", StringComparison.Ordinal)
                || source.Contains("GitNetworkProcessRunner.Run(", StringComparison.Ordinal)
                || source.Contains("GitNetworkProcessRunner.RunAsync(", StringComparison.Ordinal))
                continue;
            var hardened = Regex.Matches(source, "HostGitProcessHardening\\.Apply\\(").Count;
            if (hardened < launches)
                violations.Add($"{Path.GetRelativePath(backend, file)}: {launches} Git launches, {hardened} hardening calls");
        }
        Assert.Empty(violations);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("core.hooksPath", "hostile-hooks")]
    [InlineData("core.fsmonitor", "true")]
    [InlineData("core.symlinks", "true")]
    [InlineData("safe.bareRepository", "all")]
    [InlineData("maintenance.auto", "true")]
    [InlineData("gc.auto", "1")]
    public void HostGitInvocationOverridesInheritedUnsafeConfiguration(string key, string unsafeValue)
    {
        var start = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("config");
        start.ArgumentList.Add("--get");
        start.ArgumentList.Add(key);
        start.Environment["GIT_CONFIG_COUNT"] = "1";
        start.Environment["GIT_CONFIG_KEY_0"] = key;
        start.Environment["GIT_CONFIG_VALUE_0"] = unsafeValue;

        var result = GitNetworkProcessRunner.Run(start);

        Assert.True(result.Success, result.StandardError);
        Assert.Equal(key switch
        {
            "core.hooksPath" => OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
            "core.fsmonitor" or "core.symlinks" or "maintenance.auto" => "false",
            "gc.auto" => "0",
            _ => "explicit",
        }, result.StandardOutput.Trim());
        Assert.Equal("7", start.Environment["GIT_CONFIG_COUNT"]);
        HostGitProcessHardening.Apply(start);
        Assert.Equal("7", start.Environment["GIT_CONFIG_COUNT"]);
    }
}
