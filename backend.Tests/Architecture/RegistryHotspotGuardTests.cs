using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests.Architecture;

[Trait("Category", "Guard")]
public sealed class RegistryHotspotGuardTests(ITestOutputHelper log)
{
    [Fact]
    public Task Registry_hotspot_guard_measures_the_checked_revision_without_script_errors() =>
        RunPython("scripts/registry-hotspots.py", "--guard");

    [Fact]
    public Task Measurement_fixtures_cover_missing_source_objects_and_card_attribution() =>
        RunPython("scripts/test_registry_hotspots.py");

    private async Task RunPython(params string[] arguments)
    {
        var root = CSharpSourceScanner.RepoRoot();
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        log.WriteLine(await stdout);
        Assert.True(process.ExitCode == 0, await stdout + "\n" + await stderr);
    }
}
