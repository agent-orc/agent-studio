using System.Diagnostics;
using AgentStudio.Orchestrator;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5099 (TM-5): the demo seed's team member loads through the real activation store
/// and answers the Demo App chat, so the side sheet's recipient chip has a member to show.
/// </summary>
public sealed class DemoSeedTeamMemberTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "demo-team-seed-" + Guid.NewGuid().ToString("N"));

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Seeded_member_is_active_covers_demo_app_and_carries_the_digest_of_its_descriptor()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "scripts", "seed-demo-workspace.mjs")))
            repo = repo.Parent;
        Assert.NotNull(repo);
        using var process = Process.Start(new ProcessStartInfo("node")
        {
            WorkingDirectory = repo.FullName,
            ArgumentList = { "scripts/seed-demo-workspace.mjs", "--root", _root },
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        });
        Assert.NotNull(process);
        Assert.True(process.WaitForExit(120_000), "Demo seed timed out.");
        Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());

        var store = new TeamMemberActivationStore(Path.Combine(_root, ".metadata", "team-members"), new(), null!,
            _ => "ws-default", new FakeTimeProvider(new DateTimeOffset(2027, 1, 4, 9, 0, 0, TimeSpan.Zero)));
        var member = Assert.Single(store.List("ws-default").Instances);
        Assert.Equal(TeamMemberStates.Active, member.State);
        Assert.Equal("@quinn-demo", member.Handle);
        var digest = TeamMemberDescriptorDigest.Compute(member.Descriptor);
        Assert.True(digest == member.DescriptorDigest, $"Set DEMO_TEAM_MEMBER_DIGEST to {digest}.");

        var demoApp = new ProjectRecord { Id = "PROJ-001", DisplayName = "Demo App", WorkspaceId = "ws-default" };
        var context = new ChatRecipientContext(demoApp, OrchestratorContextKey.ProjectKind, [], []);
        var coverage = ChatRecipientResolver.Resolve("", context, [member], null);
        Assert.Equal(member, coverage.Member);
        Assert.Equal("coverage", coverage.Response.Reason);
        Assert.Equal(new ChatRecipient("quality-lead-demo-app", "@quinn-demo", "Quinn", "Quality lead"), coverage.Response.Recipient);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
