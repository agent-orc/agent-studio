using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class CommandCompilerServerTests
{
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_builds_own_distinct_compilers_and_reap_them(bool allowCgroup)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var workspace = new TestEnvelopeWorkspace();
        using var first = CreateEnvelope(allowCgroup);
        using var second = CreateEnvelope(allowCgroup);
        Skip.If(allowCgroup && (first.CgroupKind != "worker" || second.CgroupKind != "worker"),
            "This host has no delegated test cgroup.");
        var firstId = first.Environment[TestEnvelope.CompilationId]!;
        var secondId = second.Environment[TestEnvelope.CompilationId]!;
        Assert.NotEqual(firstId, secondId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var one = Build(first, workspace.Temp, "one", timeout.Token);
        var two = Build(second, workspace.Temp, "two", timeout.Token);
        var results = await Task.WhenAll(one, two);
        Assert.All(results, result => Assert.True(result.Success, result.StdOut + result.StdErr));
        Assert.True(ServerExists(firstId));
        Assert.True(ServerExists(secondId));
        first.Dispose();
        Assert.False(ServerExists(firstId));
        Assert.True(ServerExists(secondId));
        second.Dispose();
        Assert.False(ServerExists(secondId));
    }

    [Fact]
    public async Task Cancelled_build_reaps_its_compiler_without_a_cgroup()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var workspace = new TestEnvelopeWorkspace();
        using var envelope = CreateEnvelope(false);
        var id = envelope.Environment[TestEnvelope.CompilationId]!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var build = Build(envelope, workspace.Temp, "cancel", timeout.Token, pause: true);
        try
        {
            while (!ServerExists(id) && !build.IsCompleted)
                await Task.Delay(100, timeout.Token);
            Assert.True(ServerExists(id));
        }
        finally
        {
            await timeout.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => build);
        }
        envelope.Dispose();
        Assert.False(ServerExists(id));
    }

    [Fact]
    public async Task Failed_build_reaps_its_compiler_without_a_cgroup()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var workspace = new TestEnvelopeWorkspace();
        using var envelope = CreateEnvelope(false);
        var id = envelope.Environment[TestEnvelope.CompilationId]!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var result = await Build(envelope, workspace.Temp, "fail", timeout.Token, fail: true);
        Assert.False(result.Success);
        Assert.Contains("fixture failure after compile", result.StdOut + result.StdErr);
        Assert.True(ServerExists(id));
        envelope.Dispose();
        Assert.False(ServerExists(id));
    }

    private static TestCommandEnvelope CreateEnvelope(bool allowCgroup)
        => new(TestEnvelope.EmptyEnvironment,
            cgroupOwner: allowCgroup ? null : new TestCommandCgroupOwner(null));

    private static Task<ProcessResult> Build(TestCommandEnvelope envelope, string root, string name,
        CancellationToken ct, bool pause = false, bool fail = false)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "probe.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Target Name="HoldBuild" AfterTargets="CoreCompile" Condition="'$(HoldBuild)' == 'true'">
                <Exec Command="sleep 120" />
              </Target>
              <Target Name="FailBuild" AfterTargets="CoreCompile" Condition="'$(FailBuild)' == 'true'">
                <Error Text="fixture failure after compile" />
              </Target>
            </Project>
            """);
        File.WriteAllText(Path.Combine(path, "Probe.cs"), "public class Probe {}");
        var launch = envelope.Launch("dotnet", ["build", "probe.csproj", "-p:NuGetAudit=false",
            "-p:HoldBuild=" + (pause ? "true" : "false"), "-p:FailBuild=" + (fail ? "true" : "false")]);
        return ProcessRunner.RunAsync(launch.FileName, launch.Arguments, path,
            environment: envelope.Environment, clearEnvironment: true, ct: ct);
    }

    private static bool ServerExists(string id)
    {
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out _)) continue;
            try
            {
                var arguments = File.ReadAllText(Path.Combine(directory, "cmdline")).Split('\0');
                if (arguments.Contains("-pipename:" + id, StringComparer.Ordinal)
                    && arguments.Any(value => Path.GetFileName(value) is "VBCSCompiler.dll" or "VBCSCompiler"))
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }
}
