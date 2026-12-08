using System.Runtime.CompilerServices;

namespace AgentStudio.Tests;

/// <summary>
/// The process setup every backend test assembly needs before its first test:
/// the redirected temp root, the healthy disk probe and the strict Git read
/// guard. A module initializer runs once per assembly, so once backend.Tests is
/// split into area projects (AGT-4750) every project compiles this file through
/// backend.Tests/Directory.Build.props. Each call is idempotent, so a test
/// process that loads several backend test assemblies sets up once.
/// </summary>
internal static class BackendTestModule
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        TempRootBootstrap.RedirectTempRoot();
        DiskProbeBootstrap.PinDiskProbe();
        GitReadGuardBootstrap.StrictReadGuard();
        // AGT-4727: test hosts run without the brief check, so a card moved to
        // Ready stays claimable and no test starts a model call. Brief check
        // tests enable it on the services they build.
        AgentStudio.Tasks.BriefCheckEntry.EnabledByDefault = false;
    }
}
