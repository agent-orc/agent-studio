using AgentRunner;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>AGT-4745: every coding worker gets its own temp folder, so its Roslyn server is its own.</summary>
public sealed class WorkerAttemptTempTests : IDisposable
{
    private readonly string _base = Directory.CreateTempSubdirectory("cw-test-").FullName;

    public void Dispose() => Directory.Delete(_base, recursive: true);

    [Fact]
    public void Each_worker_directory_gets_its_own_short_root()
    {
        var first = WorkerAttemptTemp.Root("/work/worker-a", _base);
        var second = WorkerAttemptTemp.Root("/work/worker-b", _base);

        Assert.NotEqual(first, second);
        Assert.Equal(first, WorkerAttemptTemp.Root("/work/worker-a/", _base));
        Assert.StartsWith(Path.Combine(_base, "cw-"), first);
        Assert.True(first.Length - _base.Length <= 16);
    }

    [Fact]
    public void The_coding_worker_environment_points_TMPDIR_at_the_worker_temp()
    {
        var environment = new Dictionary<string, string?> { ["TMPDIR"] = "/tmp", ["PATH"] = "/bin" };
        var temp = WorkerAttemptTemp.Ensure("/work/worker-a", _base);

        DurableAgentProcess.ApplyWorkerEnvironment(environment, "claude", temp);

        Assert.Equal(temp, environment["TMPDIR"]);
        Assert.True(Directory.Exists(temp));
    }

    [Fact]
    public void Remove_deletes_the_root_with_a_leftover_socket_file_and_is_repeatable()
    {
        var temp = WorkerAttemptTemp.Ensure("/work/worker-a", _base);
        File.WriteAllText(Path.Combine(temp, "CoreFxPipe_x"), "");

        Assert.True(WorkerAttemptTemp.Remove("/work/worker-a", _base));
        Assert.False(Directory.Exists(temp));
        Assert.True(WorkerAttemptTemp.Remove("/work/worker-a", _base));
    }
}
