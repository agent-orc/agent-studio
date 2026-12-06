using AgentStudio.CliHosting;
using System.Text.Json;
using AgentRunner;
using Xunit;

namespace AgentRunner.Tests;

public sealed class HostAgentSupervisorTests : IDisposable
{
    private static readonly DateTime SampleTimeUtc = new(2026, 10, 28, 0, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "host-agent-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("request", "request", 0, 17, false, 0, true)]
    [InlineData("request", "other", 0, 17, false, 0, false)]
    [InlineData("request", "request", 1, 17, false, 0, false)]
    [InlineData("request", "request", 0, 17, true, 0, false)]
    [InlineData("request", "request", 0, 17, false, 1, false)]
    [InlineData("request", "request", 0, null, false, 0, false)]
    public void Migration_requires_matching_barrier_dead_process_and_zero_attempts(
        string request, string ack, int active, int? pid, bool alive, int persisted, bool expected)
        => Assert.Equal(expected, HostAgentMigrationPolicy.CanEnable(
            request, ack, active, pid, alive, persisted));

    [Fact]
    public async Task Coding_and_review_can_migrate_only_after_each_old_daemon_drains()
    {
        var config = CreateConfiguration();
        var codingState = Path.Combine(_root, "coding-state");
        var reviewState = Path.Combine(_root, "review-state");
        var codingRequest = CodingDrainGuard.RequestDrain(codingState);
        var reviewRequest = ReviewDrainGuard.RequestDrain(reviewState, "test migration");
        // The old process has exited. These are its last acknowledged control
        // records; no Task Server lease is manufactured by the host agent.
        File.WriteAllText(Path.Combine(codingState, CodingDrainGuard.AcknowledgementFileName),
            JsonSerializer.Serialize(new CodingDrainGuard.Acknowledgement(codingRequest.Id, int.MaxValue, 0, SampleTimeUtc)));
        File.WriteAllText(ReviewDrainGuard.AcknowledgementPath(reviewState),
            JsonSerializer.Serialize(new ReviewDrainGuard.DrainAcknowledgement(reviewRequest.RequestId, int.MaxValue, 0, SampleTimeUtc)));

        Assert.Equal(0, await HostAgentSupervisor.ExecuteAsync(
            ["migrate-role", config, "coding"], _ => { }, CancellationToken.None));
        Assert.Equal(0, await HostAgentSupervisor.ExecuteAsync(
            ["migrate-role", config, "review"], _ => { }, CancellationToken.None));
        var state = JsonSerializer.Deserialize<HostAgentState>(
            File.ReadAllText(Path.Combine(_root, "host-state", "roles.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True(state.Roles["coding"].Enabled);
        Assert.True(state.Roles["review"].Enabled);
        Assert.Equal("coding-id", state.Roles["coding"].RunnerId);
        Assert.Equal("review-id", state.Roles["review"].RunnerId);
        Assert.Equal(codingRequest.Id, state.Roles["coding"].LegacyDrainId);
        Assert.Equal(reviewRequest.RequestId, state.Roles["review"].LegacyDrainId);
    }

    [Fact]
    public async Task A_new_rollout_role_can_start_only_behind_a_standby_barrier()
    {
        var config = CreateConfiguration();
        var stateDir = Path.Combine(_root, "coding-state");
        await Assert.ThrowsAsync<InvalidOperationException>(() => HostAgentSupervisor.ExecuteAsync(
            ["prepare-role", config, "coding"], _ => { }, CancellationToken.None));
        Directory.CreateDirectory(stateDir);
        var path = HostRoleDrainControl.RequestPath(stateDir, "coding");
        File.WriteAllText(path, JsonSerializer.Serialize(
            new HostRoleDrainControl.Request("candidate", SampleTimeUtc, Standby: true),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        for (var attempt = 0; attempt < 2; attempt++)
            Assert.Equal(0, await HostAgentSupervisor.ExecuteAsync(
                ["prepare-role", config, "coding"], _ => { }, CancellationToken.None));

        var standby = HostRoleDrainControl.ReadRequest(stateDir, "coding");
        Assert.Equal("candidate", standby?.Id);
        Assert.True(standby?.Standby);
        var state = JsonSerializer.Deserialize<HostAgentState>(
            File.ReadAllText(Path.Combine(_root, "host-state", "roles.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True(state.Roles["coding"].Enabled);
        Assert.False(state.Roles.ContainsKey("review"));
    }

    [Fact]
    public async Task Unacknowledged_drain_never_enables_an_adapter()
    {
        var config = CreateConfiguration();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            HostAgentSupervisor.ExecuteAsync(["migrate-role", config, "coding"], _ => { }, deadline.Token));
        Assert.False(File.Exists(Path.Combine(_root, "host-state", "roles.json")));
        Assert.NotNull(CodingDrainGuard.ReadRequest(Path.Combine(_root, "coding-state")));
    }

    [Fact]
    public async Task Post_adapter_enables_without_a_legacy_daemon_but_never_over_a_persisted_claim()
    {
        var config = CreateConfiguration(withPost: true);
        var postState = Path.Combine(_root, "post-state");
        Directory.CreateDirectory(postState);
        File.WriteAllText(PostWorkDaemon.ClaimPath(postState), JsonSerializer.Serialize(
            new AgentStudio.TaskServer.Contracts.PostWorkLease("pwa_1", "pws_1", "pwl_1", "host", "post-id",
                "instance", "one-host", 3, 1, SampleTimeUtc, SampleTimeUtc.AddMinutes(2), 1, 2),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => HostAgentSupervisor.ExecuteAsync(
            ["migrate-role", config, "post"], _ => { }, CancellationToken.None));
        var lines = new List<string>();
        Assert.Equal(0, await HostAgentSupervisor.ExecuteAsync(["inventory", config], lines.Add, CancellationToken.None));
        Assert.Contains("pwa_1", string.Join("\n", lines));

        File.Delete(PostWorkDaemon.ClaimPath(postState));
        Assert.Equal(0, await HostAgentSupervisor.ExecuteAsync(
            ["migrate-role", config, "post"], _ => { }, CancellationToken.None));
        var state = JsonSerializer.Deserialize<HostAgentState>(
            File.ReadAllText(Path.Combine(_root, "host-state", "roles.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True(state.Roles["post"].Enabled);
        Assert.Equal("post-id", state.Roles["post"].RunnerId);
        Assert.False(state.Roles.ContainsKey("coding"));
    }

    [Theory]
    [InlineData("RUNNER_ID=coding-id")]
    [InlineData("RUNNER_STATE_DIR=coding-state")]
    [InlineData("RUNNER_HOSTNAME=another-host")]
    [InlineData("RUNNER_SERVER_URL=http://127.0.0.1:5031")]
    public async Task Gate_requires_a_distinct_identity_and_state_on_the_same_host_and_server(string overrideSetting)
    {
        var config = CreateConfiguration(withGate: true);
        if (overrideSetting.StartsWith("RUNNER_STATE_DIR=", StringComparison.Ordinal))
            overrideSetting = $"RUNNER_STATE_DIR={Path.Combine(_root, "coding-state")}";
        await File.AppendAllLinesAsync(Path.Combine(_root, "gate.env"), [overrideSetting]);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => HostAgentSupervisor.ExecuteAsync(
            ["enable-role", config, "gate"], _ => { }, CancellationToken.None));
        Assert.Contains("gate adapter needs its own runner identity and state directory", error.Message);
        Assert.False(File.Exists(Path.Combine(_root, "host-state", "roles.json")));
    }

    [Theory]
    [InlineData("coding-state")]
    [InlineData("review-state")]
    [InlineData("post-state")]
    [InlineData("host-state")]
    public async Task Gate_rejects_shared_state_with_a_trailing_directory_separator(string sharedDirectory)
    {
        var config = CreateConfiguration(withPost: true, withGate: true);
        var alias = Path.Combine(_root, sharedDirectory) + Path.DirectorySeparatorChar;

        await AssertGateStateAliasRejectedAsync(config, alias);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gate_rejects_state_shared_through_a_symbolic_link(bool linkIsParent)
    {
        if (!OperatingSystem.IsLinux()) return;
        var config = CreateConfiguration(withGate: true);
        var codingState = Path.Combine(_root, "coding-state");
        var link = Path.Combine(_root, "alias");
        // The coding state may not have been created yet, even when its parent is linked.
        Directory.CreateSymbolicLink(link, linkIsParent ? _root : "coding-state");

        await AssertGateStateAliasRejectedAsync(config, linkIsParent ? Path.Combine(link, "coding-state") : link);
        Assert.False(Directory.Exists(codingState));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Gate_rejects_state_shared_through_parent_traversal_in_a_symlink_target(
        bool stateExists, bool absoluteTarget)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var config = CreateConfiguration(withGate: true);
        var codingState = Path.Combine(_root, "coding-state");
        if (stateExists) Directory.CreateDirectory(codingState);
        var links = Directory.CreateDirectory(Path.Combine(_root, "links")).FullName;
        Directory.CreateDirectory(Path.Combine(_root, "nested"));
        Directory.CreateSymbolicLink(Path.Combine(links, "jump"), "../nested");
        var alias = Path.Combine(_root, "alias");
        const string target = "links/jump/../coding-state";
        Directory.CreateSymbolicLink(alias, absoluteTarget ? Path.Combine(_root, target) : target);

        await AssertGateStateAliasRejectedAsync(config, alias);
        Assert.Equal(stateExists, Directory.Exists(codingState));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gate_compares_future_state_paths_using_the_ancestors_case_sensitivity(bool throughLink)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var config = CreateConfiguration(withGate: true);
        var links = Directory.CreateDirectory(Path.Combine(_root, "links")).FullName;
        var caseInsensitive = Directory.Exists(Path.Combine(_root, "LINKS"));
        if (OperatingSystem.IsLinux() && caseInsensitive) return;

        var codingState = Path.Combine(_root, "future", "coding-state");
        await File.AppendAllLinesAsync(Path.Combine(_root, "coding.env"), [$"RUNNER_STATE_DIR={codingState}"]);
        var gateAncestor = _root;
        if (throughLink)
        {
            Directory.CreateDirectory(Path.Combine(_root, "nested"));
            Directory.CreateSymbolicLink(Path.Combine(links, "jump"), "../nested");
            gateAncestor = Path.Combine(_root, "alias");
            Directory.CreateSymbolicLink(gateAncestor, "links/jump/..");
        }
        var gateState = Path.Combine(gateAncestor, "FUTURE", "CODING-STATE");

        if (caseInsensitive)
        {
            await AssertGateStateAliasRejectedAsync(config, gateState);
            Assert.False(Directory.Exists(gateState));
        }
        else
        {
            await File.AppendAllLinesAsync(Path.Combine(_root, "gate.env"), [$"RUNNER_STATE_DIR={gateState}"]);
            Assert.Equal(0, await HostAgentSupervisor.ExecuteAsync(
                ["enable-role", config, "gate"], _ => { }, CancellationToken.None));
            Assert.True(Directory.Exists(gateState));
        }
        Assert.False(Directory.Exists(codingState));
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    public async Task Gate_rejects_state_shared_through_a_linux_bind_mount()
    {
        const string source = "/run/systemd/inaccessible/dir";
        const string alias = "/run/credentials";
        Skip.IfNot(OperatingSystem.IsLinux()
            && Directory.Exists(source)
            && File.ReadLines("/proc/self/mountinfo").Any(line =>
                line.Contains(" /systemd/inaccessible/dir /run/credentials ", StringComparison.Ordinal)),
            "Requires the systemd credentials bind mount.");

        var config = CreateConfiguration(withGate: true);
        await File.AppendAllLinesAsync(Path.Combine(_root, "coding.env"), [$"RUNNER_STATE_DIR={source}"]);
        await File.AppendAllLinesAsync(Path.Combine(_root, "gate.env"), [$"RUNNER_STATE_DIR={alias}"]);

        // Inventory exercises the same validation as enable without writing to either mount path.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => HostAgentSupervisor.ExecuteAsync(
            ["inventory", config], _ => { }, CancellationToken.None));
        Assert.Contains("gate adapter needs its own runner identity and state directory", error.Message);
    }

    private async Task AssertGateStateAliasRejectedAsync(string config, string alias)
    {
        await File.AppendAllLinesAsync(Path.Combine(_root, "gate.env"), [$"RUNNER_STATE_DIR={alias}"]);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => HostAgentSupervisor.ExecuteAsync(
            ["enable-role", config, "gate"], _ => { }, CancellationToken.None));
        Assert.Contains("gate adapter needs its own runner identity and state directory", error.Message);
        Assert.False(File.Exists(Path.Combine(_root, "host-state", "roles.json")));
    }

    private string CreateConfiguration(bool withPost = false, bool withGate = false)
    {
        Directory.CreateDirectory(_root);
        var codingFile = Path.Combine(_root, "coding.env");
        var reviewFile = Path.Combine(_root, "review.env");
        File.WriteAllLines(codingFile,
        [
            "RUNNER_SERVER_URL=http://127.0.0.1:5030",
            "RUNNER_ID=coding-id",
            "RUNNER_HOSTNAME=one-host",
            $"RUNNER_WORKDIR={Path.Combine(_root, "coding-work")}",
            $"RUNNER_REVIEW_WORKDIR={Path.Combine(_root, "review-work")}",
            $"RUNNER_STATE_DIR={Path.Combine(_root, "coding-state")}",
        ]);
        File.WriteAllLines(reviewFile,
        [
            "RUNNER_SERVER_URL=http://127.0.0.1:5030",
            "RUNNER_ID=review-id",
            "RUNNER_HOSTNAME=one-host",
            $"RUNNER_WORKDIR={Path.Combine(_root, "coding-work")}",
            $"RUNNER_REVIEW_WORKDIR={Path.Combine(_root, "review-work")}",
            $"RUNNER_STATE_DIR={Path.Combine(_root, "review-state")}",
        ]);
        var postFile = Path.Combine(_root, "post.env");
        File.WriteAllLines(postFile,
        [
            "RUNNER_SERVER_URL=http://127.0.0.1:5030",
            "RUNNER_ID=post-id",
            "RUNNER_HOSTNAME=one-host",
            $"RUNNER_WORKDIR={Path.Combine(_root, "post-work")}",
            $"RUNNER_REVIEW_WORKDIR={Path.Combine(_root, "post-review-work")}",
            $"RUNNER_STATE_DIR={Path.Combine(_root, "post-state")}",
        ]);
        var config = Path.Combine(_root, "host-agent.json");
        var gateFile = Path.Combine(_root, "gate.env");
        if (withGate)
            File.WriteAllLines(gateFile,
            [
                "RUNNER_SERVER_URL=http://127.0.0.1:5030",
                "RUNNER_ID=gate-id",
                "RUNNER_HOSTNAME=one-host",
                $"RUNNER_WORKDIR={Path.Combine(_root, "gate-work")}",
                $"RUNNER_REVIEW_WORKDIR={Path.Combine(_root, "gate-review-work")}",
                $"RUNNER_STATE_DIR={Path.Combine(_root, "gate-state")}",
            ]);
        File.WriteAllText(config, JsonSerializer.Serialize(new HostAgentConfiguration(
            Path.Combine(_root, "host-state"),
            new HostAgentRoleConfiguration(codingFile, Path.Combine(_root, "coding-home")),
            new HostAgentRoleConfiguration(reviewFile, Path.Combine(_root, "review-home")),
            withPost ? new HostAgentRoleConfiguration(postFile, Path.Combine(_root, "post-home")) : null,
            withGate ? new HostAgentRoleConfiguration(gateFile, Path.Combine(_root, "gate-home")) : null)));
        return config;
    }
}
