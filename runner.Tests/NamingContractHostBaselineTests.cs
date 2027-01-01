using AgentRunner;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// Naming baseline (AGT-5002): the Agent Host keeps its host supervision state
/// in <c>&lt;state dir&gt;/host-orchestrator.json</c> and binds its identity from
/// the <c>RUNNER_*</c> environment. A sanitized journal is read with the current
/// reader. Inventory: docs/naming-glossary/contract-baseline.md.
/// </summary>
public sealed class NamingContractHostBaselineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "naming-host-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Host_supervision_state_is_read_from_the_state_directory()
    {
        var (options, _, _, _) = RunnerOptions.Parse(["--poll"], Environment(
            ("RUNNER_STATE_DIR", Path.Combine(_root, "state")),
            ("RUNNER_ID", "runner-fixture"),
            ("RUNNER_SERVER_URL", "http://127.0.0.1:5071/")));
        Assert.Equal(("runner-fixture", "http://127.0.0.1:5071"), (options.RunnerId, options.ServerUrl));

        var path = Path.Combine(options.StateDir, "host-orchestrator.json");
        Directory.CreateDirectory(options.StateDir);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "naming-baseline", "host-orchestrator.json"), path);

        var journal = new HostOrchestratorJournal(path);

        var work = Assert.Single(journal.Snapshot());
        Assert.Equal(("running", 1, 0), (work.Phase, journal.ActiveCount, journal.QueuedCount));
        var acceptance = Assert.Single(journal.RecoverAcceptedWork());
        Assert.Equal(("permit-fixture-1", "AGT-5002", "lease-fixture-1", 3L),
            (acceptance.PermitId, acceptance.Task.TaskKey, acceptance.Lease.LeaseId, acceptance.Lease.Fence));
        Assert.Equal("post-worktree-containment", Assert.Single(acceptance.PostProcessingPlan).StepId);
    }

    private Func<string, string?> Environment(params (string Name, string Value)[] values)
    {
        var map = values.ToDictionary(pair => pair.Name, pair => (string?)pair.Value, StringComparer.Ordinal);
        map["RUNNER_TEST_STATE_ROOT"] = _root;
        return name => map.GetValueOrDefault(name);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
