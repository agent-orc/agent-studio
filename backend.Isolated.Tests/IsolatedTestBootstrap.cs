using System.Runtime.CompilerServices;
using AgentStudio.Diagnostics;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;

// The tests set process environment variables, watch process-wide unobserved
// exceptions and stop every thread with forced collections: one at a time.
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace AgentStudio.Isolated.Tests;

/// <summary>
/// The same process setup backend.Tests runs in its module initializers
/// (TempRootBootstrap, DiskProbeBootstrap): a per-process temp root, the pinned
/// disk probe, and no inherited listener configuration for the hosts under test.
/// </summary>
internal static class IsolatedTestBootstrap
{
    [ModuleInitializer]
    internal static void Prepare()
    {
        TestTempRoot.Redirect();
        ProcessGlobalTaskSafety.EnsureUnobservedTaskExceptionsAreObserved();
        HostFilesystemProbes.Default = FixedHostFilesystemProbe.Healthy;
        // AGT-4727: as in backend.Tests, hosts under test run without the brief check.
        AgentStudio.Tasks.BriefCheckEntry.EnabledByDefault = false;
        foreach (var name in Environment.GetEnvironmentVariables().Keys.OfType<string>()
                     .Where(HostListenerEnvironment.Carries).ToArray())
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }
}
