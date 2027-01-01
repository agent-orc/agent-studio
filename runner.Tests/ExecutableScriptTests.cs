using System.Diagnostics;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

public sealed class ExecutableScriptTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public void Missing_parent_directory_fails_script_setup()
    {
        using var workspace = new TempWorkspace("executable-script");
        var path = workspace.Combine("missing", "script");

        Assert.ThrowsAny<IOException>(() => ExecutableScript.Write(path, "#!/bin/sh\nexit 0\n"));
        Assert.False(File.Exists(path));
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Scripts_start_while_another_task_continuously_launches_processes()
    {
        Skip.If(OperatingSystem.IsWindows(), "Requires a POSIX shell and /bin/true.");
        using var workspace = new TempWorkspace("executable-script");
        var root = workspace.Directory("scripts with spaces");
        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var churn = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var child = Process.Start("/bin/true")!;
                started.TrySetResult();
                child.WaitForExit();
                Assert.Equal(0, child.ExitCode);
            }
        });
        try
        {
            await Task.WhenAny(started.Task, churn);
            if (churn.IsCompleted)
                await churn;

            for (var i = 0; i < 200; i++)
            {
                var path = Path.Combine(root, $"script-{i}");
                ExecutableScript.Write(path, $"#!/bin/sh\necho script-{i}\n");
                using var script = Process.Start(new ProcessStartInfo(path)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                })!;
                var output = await script.StandardOutput.ReadToEndAsync();
                await script.WaitForExitAsync();
                Assert.Equal(0, script.ExitCode);
                Assert.Equal($"script-{i}\n", output);
            }
        }
        finally
        {
            stop.Cancel();
            await churn;
        }
    }
}
