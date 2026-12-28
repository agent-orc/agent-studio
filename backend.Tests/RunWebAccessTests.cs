using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5655: the web access level of a run and the launch checks that stop a changed launcher.</summary>
public sealed class RunWebAccessTests
{
    private const string Results = "/work/tasks/AGT-1/results";

    [Theory]
    [InlineData("claude", "coding", false, "no web")]
    [InlineData("codex", "research", false, "no web")]
    [InlineData("claude", "research", true, "web, read only")]
    [InlineData("codex", " Research ", true, "web, read only")]
    [InlineData("codex", "coding", true, "web, may change files")]
    [InlineData("claude", "planning", true, "web, may change files")]
    [InlineData(null, null, false, "no web")]
    // Gemini has no switch for its web tools, so the record never promises one.
    [InlineData("gemini", "research", false, "web, may change files")]
    public void Level_follows_the_card(string? cli, string? mode, bool allowWebAccess, string expected)
        => Assert.Equal(expected, RunWebAccess.Decide(cli, mode, allowWebAccess));

    [Theory]
    [InlineData(RunWebAccess.NoWeb, "-p --dangerously-skip-permissions --tools default")]
    [InlineData(RunWebAccess.NoWeb, "-p --dangerously-skip-permissions --allowed-tools=WebFetch")]
    [InlineData(RunWebAccess.NoWeb, "-p --dangerously-skip-permissions --permission-mode plan")]
    [InlineData(RunWebAccess.NoWeb, "-p --dangerously-skip-permissions --chrome")]
    [InlineData(RunWebAccess.NoWeb, "--dangerously-skip-permissions")]
    [InlineData(RunWebAccess.ReadOnly, "-p --dangerously-skip-permissions")]
    [InlineData(RunWebAccess.ReadOnly, "-p --permission-mode acceptEdits")]
    [InlineData(RunWebAccess.ReadOnly, "-p --permission-mode plan --mcp-config servers.json")]
    [InlineData(RunWebAccess.ReadOnly, "-p --permission-mode plan --setting-sources user")]
    public void Claude_start_with_an_unexpected_set_of_flags_is_refused(string level, string launch)
        => Assert.Throws<InvalidOperationException>(() =>
            RunWebAccess.Narrow(level, "claude", launch.Split(' ').ToList(), Results, "/work/repo"));

    [Theory]
    [InlineData(RunWebAccess.NoWeb, "exec --search")]
    [InlineData(RunWebAccess.NoWeb, "-c web_search=\"live\" exec")]
    [InlineData(RunWebAccess.NoWeb, "review")]
    [InlineData(RunWebAccess.ReadOnly, "exec --sandbox danger-full-access")]
    [InlineData(RunWebAccess.ReadOnly, "exec --sandbox read-only --add-dir /work/repo")]
    [InlineData(RunWebAccess.ReadOnly, "exec --sandbox read-only --dangerously-bypass-approvals-and-sandbox")]
    public void Codex_start_with_an_unexpected_set_of_flags_is_refused(string level, string launch)
        => Assert.Throws<InvalidOperationException>(() =>
            RunWebAccess.Narrow(level, "codex", launch.Split(' ').ToList(), Results, Results));

    [Fact]
    public void Codex_research_run_cannot_start_in_the_checkout()
        => Assert.Throws<InvalidOperationException>(() => RunWebAccess.Narrow(RunWebAccess.ReadOnly, "codex",
            new List<string> { "exec", "--sandbox", "read-only" }, Results, "/work/repo"));

    [Fact]
    public void Claude_research_run_keeps_the_hook_settings_and_an_already_empty_settings_source()
    {
        List<string> launch = ["-p", "--settings", "{}", "--permission-mode", "plan", "--setting-sources", ""];

        RunWebAccess.Narrow(RunWebAccess.ReadOnly, "claude", launch, Results, "/work/repo", "/work/tasks/AGT-1");

        Assert.Single(launch, argument => argument == "--setting-sources");
        Assert.Equal(["--add-dir", Results, "/work/tasks/AGT-1", "--strict-mcp-config"],
            launch.Skip(launch.IndexOf("--add-dir")).Take(4));
        Assert.Contains("--settings", launch);
    }
}
