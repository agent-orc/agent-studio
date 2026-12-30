using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// A server start with an unknown security profile fails and leaves no faulted
/// task behind. The other public-demo tests are in backend.Tests
/// (<c>PublicDemoExecutionProfileTests</c>); this one forces collections.
/// </summary>
[Trait("Category", "Guard")]
public sealed class PublicDemoStartupRefusalTests : IDisposable
{
    private readonly TempWorkspace _workspace = new("studio-public-demo");

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void Unknown_security_profile_refuses_server_startup()
    {
        using var probe = new UnobservedTaskExceptionProbe();
        // The executable entry point observes Main's task directly. A failed
        // WebApplicationFactory boot also faults its private host-start tasks.
        var start = typeof(Program).Assembly.EntryPoint!.CreateDelegate<Action<string[]>>();
        var error = Assert.Throws<InvalidOperationException>(() => start([
            "--environment=Test", $"--TaskRepository={_workspace.Path}", "--Security:Profile=public-demo-typo",
            // If validation ever accepts the typo, prevent the test from serving requests.
            "--urls=invalid",
        ]));

        Assert.Contains("Unsupported Security:Profile", error.Message, StringComparison.Ordinal);
        probe.AssertNoLeak("public-demo-typo");
    }
}
