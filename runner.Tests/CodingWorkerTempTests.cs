using AgentRunner;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-4745: every coding worker gets its own TMPDIR so Roslyn starts its own
/// compiler server inside the worker's own cgroup.
/// </summary>
public sealed class CodingWorkerTempTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "cwt-" + Guid.NewGuid().ToString("N")[..8]);

    public CodingWorkerTempTests() => Directory.CreateDirectory(_base);

    public void Dispose()
    {
        try { Directory.Delete(_base, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Each_worker_gets_its_own_short_temp_and_the_same_worker_the_same_one()
    {
        if (OperatingSystem.IsWindows()) return;
        var first = new Dictionary<string, string?>();
        var second = new Dictionary<string, string?>();
        var again = new Dictionary<string, string?>();

        var a = CodingWorkerTemp.Apply(first, "/work/slot-a/worker", _base);
        var b = CodingWorkerTemp.Apply(second, "/work/slot-b/worker", _base);
        CodingWorkerTemp.Apply(again, "/work/slot-a/worker", _base);

        Assert.NotEqual(a, b);
        Assert.Equal(first["TMPDIR"], again["TMPDIR"]);
        Assert.Equal(a, first["TMPDIR"]);
        Assert.Equal(a, first["TMP"]);
        Assert.Equal(a, first["TEMP"]);
        Assert.True(Directory.Exists(a));
        Assert.StartsWith(Path.Combine(_base, CodingWorkerTemp.Prefix), a);
    }

    [Fact]
    public void The_worker_temp_replaces_an_inherited_tmpdir()
    {
        if (OperatingSystem.IsWindows()) return;
        var environment = new Dictionary<string, string?> { ["TMPDIR"] = "/tmp" };

        var root = CodingWorkerTemp.Apply(environment, "/work/slot-c/worker", _base);

        Assert.Equal(root, environment["TMPDIR"]);
    }

    [Fact]
    public void Remove_deletes_only_the_temp_of_that_worker()
    {
        if (OperatingSystem.IsWindows()) return;
        var env = new Dictionary<string, string?>();
        var keep = CodingWorkerTemp.Apply(env, "/work/keep", _base)!;
        var drop = CodingWorkerTemp.Apply(env, "/work/drop", _base)!;
        File.WriteAllText(Path.Combine(drop, "CoreFxPipe_x"), "");

        Assert.True(CodingWorkerTemp.Remove("/work/drop", _base));

        Assert.False(Directory.Exists(drop));
        Assert.True(Directory.Exists(keep));
        Assert.True(CodingWorkerTemp.Remove("/work/drop", _base));
    }

    [Fact]
    public void A_foreign_directory_with_the_same_name_is_not_removed()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = CodingWorkerTemp.Root("/work/foreign", _base);
        Directory.CreateDirectory(root);

        Assert.False(CodingWorkerTemp.Remove("/work/foreign", _base));
        Assert.True(Directory.Exists(root));
    }
}
