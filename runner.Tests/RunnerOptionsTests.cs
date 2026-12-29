using AgentRunner;
using Xunit;

namespace AgentRunner.Tests;

public class RunnerOptionsTests
{
    private readonly Dictionary<string, string?> _environment = new(StringComparer.Ordinal);

    private (RunnerOptions Options, string? TaskKey, bool Once, bool Help) Parse(string[] args)
        => RunnerTestOptions.Parse(args, name => _environment.GetValueOrDefault(name));

    [Theory]
    [InlineData("0")]
    [InlineData("7")]
    [InlineData("three")]
    public void Invalid_Codex_limit_stops_startup(string value)
    {
        _environment["RUNNER_CODEX_RUNS_PER_SIGN_IN"] = value;
        var error = Assert.Throws<ArgumentException>(() => Parse(["--poll"]));
        Assert.Contains("RUNNER_CODEX_RUNS_PER_SIGN_IN", error.Message);
        Assert.Contains("1 to 6", error.Message);
    }

    [Fact]
    public void Certificate_mode_starts_with_no_bearer_file()
    {
        using var certificate = new TemporaryTokenFile();
        _environment["RUNNER_HOST_CERTIFICATE_FILE"] = certificate.Path;

        var (options, _, _, _) = Parse(["--server", "https://studio.example", "--poll"]);

        Assert.Null(options.AuthToken);
    }

    [Fact]
    public void Positional_argument_is_the_task_key()
    {
        var (_, taskKey, once, help) = Parse(["AGT-1939"]);
        Assert.Equal("AGT-1939", taskKey);
        Assert.True(once);
        Assert.False(help);
    }

    [Fact]
    public void Flags_override_task_and_server()
    {
        using var token = new TemporaryTokenFile();
        var (options, taskKey, _, _) = Parse(
            ["--task", "AGT-1", "--server", "https://central/", "--runner-name", "agent-runner-01", "--auth-token-file", token.Path]);
        Assert.Equal("AGT-1", taskKey);
        Assert.Equal("https://central", options.ServerUrl); // trailing slash trimmed
        Assert.Equal("agent-runner-01", options.RunnerName);
    }

    [Theory]
    [InlineData(null, null, 0.5)]
    [InlineData("1.5", null, 1.5)]
    [InlineData("1.5", "2", 2.0)]
    [InlineData("0.1", null, 0.1)]
    [InlineData("4.0", null, 4.0)]
    public void Post_merge_load_limit_reads_the_variable_and_the_option(string? variable, string? option, double expected)
    {
        _environment["RUNNER_POST_MERGE_MAX_LOAD_PER_CORE"] = variable;
        var (options, _, _, _) = Parse(option is null ? ["--poll"] : ["--poll", "--post-merge-max-load-per-core", option]);
        Assert.Equal(expected, options.PostMergeMaxLoadPerCore);
    }

    [Theory]
    [InlineData("0.09")]
    [InlineData("4.01")]
    [InlineData("NaN")]
    [InlineData("high")]
    public void Post_merge_load_limit_outside_its_range_is_refused(string value)
    {
        _environment["RUNNER_POST_MERGE_MAX_LOAD_PER_CORE"] = value;
        Assert.Contains("RUNNER_POST_MERGE_MAX_LOAD_PER_CORE must be a number from 0.1 to 4.0",
            Assert.Throws<ArgumentException>(() => Parse(["--poll"])).Message);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("false", false)]
    public void Post_merge_dedicated_reads_the_variable(string? variable, bool expected)
    {
        _environment["RUNNER_POST_MERGE_DEDICATED"] = variable;
        Assert.Equal(expected, Parse(["--poll"]).Options.PostMergeDedicated);
    }

    [Fact]
    public void Post_merge_dedicated_works_as_a_flag_and_with_a_value()
    {
        var (options, _, once, _) = Parse(["--post-merge-dedicated", "--poll"]);
        Assert.True(options.PostMergeDedicated);
        Assert.False(once);
        Assert.True(Parse(["--poll", "--post-merge-dedicated"]).Options.PostMergeDedicated);
        _environment["RUNNER_POST_MERGE_DEDICATED"] = "true";
        Assert.False(Parse(["--post-merge-dedicated", "false", "--poll"]).Options.PostMergeDedicated);
    }

    [Fact]
    public void Help_flag_is_detected_without_a_task()
    {
        var (_, taskKey, _, help) = Parse(["--help"]);
        Assert.True(help);
        Assert.Null(taskKey);
    }

    [Fact]
    public void Poll_flag_disables_once()
    {
        var (_, _, once, _) = Parse(["AGT-1", "--poll"]);
        Assert.False(once);
    }

    [Fact]
    public void Daemon_slot_flags_are_parsed()
    {
        var (options, _, _, _) = Parse(
            [
                "--poll",
                "--max-parallelism", "4",
                "--poll-seconds", "9",
                "--server-request-timeout-seconds", "17",
                "--idle-watchdog-minutes", "3",
            ]);
        Assert.Equal(4, options.HostMaxParallelism);
        Assert.Equal(9, options.PollSeconds);
        Assert.Equal(17, options.ServerRequestTimeoutSeconds);
        Assert.Equal(3, options.IdleWatchdogMinutes);
    }

    [Theory]
    [InlineData(null, 120)]
    [InlineData("0", 120)]
    [InlineData("90", 90)]
    [InlineData("900", 600)]
    public void Model_acceptance_probe_deadline_is_configurable_and_bounded(string? setting, int expected)
    {
        _environment["RUNNER_MODEL_ACCEPTANCE_PROBE_TIMEOUT_SECONDS"] = setting;

        var (options, _, _, _) = Parse(["--poll"]);

        Assert.Equal(expected, options.ModelAcceptanceProbeTimeoutSeconds);
    }

    /// <summary>
    /// AGT-2866: both roles must derive the same cores-per-slot budget, so both
    /// slot counts are host configuration, not per-role configuration. The
    /// default is this service's own ceiling on both sides, which matches the
    /// symmetric two-coding-plus-two-review install.
    /// </summary>
    [Fact]
    public void Host_slot_split_defaults_to_this_service_ceiling_on_both_sides()
    {
        using var environment = new EnvironmentScope(_environment,
            ("RUNNER_HOST_CODING_SLOTS", null),
            ("RUNNER_HOST_REVIEW_SLOTS", null),
            ("RUNNER_WORKER_CPU_BURST", null),
            ("RUNNER_WORKER_ENVELOPE", null));

        var (options, _, _, _) = Parse(["--poll", "--max-parallelism", "2"]);

        Assert.Equal(2, options.HostCodingSlots);
        Assert.Equal(2, options.HostReviewSlots);
        Assert.Equal(WorkerResourceEnvelope.DefaultCpuBurst, options.WorkerCpuBurst);
        Assert.True(options.WorkerEnvelopeEnabled);
    }

    [Fact]
    public void Host_slot_split_burst_and_envelope_switch_are_configurable()
    {
        using var environment = new EnvironmentScope(_environment,
            ("RUNNER_HOST_CODING_SLOTS", "3"),
            // A coding-only host declares zero review slots so its workers get
            // the whole machine's budget instead of reserving half of it.
            ("RUNNER_HOST_REVIEW_SLOTS", "0"),
            ("RUNNER_WORKER_CPU_BURST", "1.5"),
            ("RUNNER_WORKER_ENVELOPE", "0"));

        var (options, _, _, _) = Parse(["--poll"]);

        Assert.Equal(3, options.HostCodingSlots);
        Assert.Equal(0, options.HostReviewSlots);
        Assert.Equal(1.5, options.WorkerCpuBurst);
        Assert.False(options.WorkerEnvelopeEnabled);
    }

    [Fact]
    public void Agent_host_environment_aliases_are_accepted()
    {
        using var environment = new EnvironmentScope(_environment,
            ("RUNNER_SERVER_URL", null),
            ("RUNNER_ID", null),
            ("RUNNER_MAX_PARALLELISM", null),
            ("AGENT_HOST_SERVER_URL", "http://127.0.0.1:5031"),
            ("AGENT_HOST_ID", "agent-runner-01"),
            ("AGENT_HOST_MAX_PARALLELISM", "3"));

        var (options, _, _, _) = Parse(["--poll"]);

        Assert.Equal("http://127.0.0.1:5031", options.ServerUrl);
        Assert.Equal("agent-runner-01", options.RunnerId);
        Assert.Equal(3, options.HostMaxParallelism);
    }

    [Fact]
    public void Bootstrap_runner_environment_takes_precedence_over_agent_host_alias()
    {
        using var environment = new EnvironmentScope(_environment,
            ("RUNNER_NAME", "agent-runner-01"),
            ("AGENT_HOST_NAME", "new-host-name"));

        var (options, _, _, _) = Parse(["--poll"]);

        Assert.Equal("agent-runner-01", options.RunnerName);
    }

    [Fact]
    public void Provider_specific_card_binaries_are_configurable_in_both_directions()
    {
        var (options, _, _, _) = Parse([
            "--cli-type", "codex",
            "--claude-cli", "/opt/bin/claude",
            "--codex-cli", "/opt/bin/codex-card",
        ]);

        Assert.Equal("codex", options.CliType);
        Assert.Equal("/opt/bin/claude", options.ClaudeCliBin);
        Assert.Equal("/opt/bin/codex-card", options.CodexCliBin);
    }

    [Fact]
    public void Production_state_defaults_to_the_work_directory_without_a_service_environment()
    {
        var work = Path.Combine(Path.GetTempPath(), "runner-production-work");
        var (options, _, _, _) = RunnerOptions.Parse(["--poll", "--workdir", work], _ => null);
        Assert.Equal(Path.Combine(work, ".runner-state"), options.StateDir);
    }

    [Fact]
    public void Health_check_uses_work_directory_fallback_with_only_workdir_in_environment()
    {
        var work = Path.Combine(Path.GetTempPath(), "runner-health-work");
        var (options, _, _, _) = RunnerOptions.Parse(
            ["--health-check", "--server", "http://127.0.0.1:5030"],
            name => name == "RUNNER_WORKDIR" ? work : null);
        Assert.True(options.HealthCheckOnly);
        Assert.Equal(Path.Combine(work, ".runner-state"), options.StateDir);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Test_process_state_root_is_under_its_temporary_home()
    {
        var (options, _, _, _) = Parse(["--poll", "--server", "http://127.0.0.1:5030"]);
        var (second, _, _, _) = Parse(["--poll", "--server", "http://127.0.0.1:5030"]);
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(options.StateDir));
        Assert.NotEqual(options.StateDir, second.StateDir);
        Assert.Throws<InvalidOperationException>(() => RunnerOptions.Parse(
            ["--poll", "--server", "http://127.0.0.1:5030"]));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Test_process_rejects_a_state_root_outside_its_temporary_home()
    {
        var outside = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "runner-live-state");
        Assert.Throws<InvalidOperationException>(() => RunnerOptions.Parse(
            ["--poll", "--state-dir", outside]));
        Assert.Throws<InvalidOperationException>(() => new RuntimeCapacityCache(outside));
    }

    [Fact]
    public void Durable_state_directory_can_be_configured_separately()
    {
        var state = Path.Combine(Path.GetTempPath(), "persistent-state");

        var (options, _, _, _) = Parse(["--poll", "--state-dir", state]);

        Assert.Equal(state, options.StateDir);
    }

    [Fact]
    public void Existing_client_identity_can_be_pinned_from_the_cli()
    {
        var (options, _, _, _) = Parse(["--client-id", "  agent-runner-01  "]);

        Assert.Equal("agent-runner-01", options.ClientId);
    }

    [Fact]
    public void Fetch_and_push_remotes_can_be_configured_separately()
    {
        var (options, _, _, _) = Parse([
            "--git-remote", "https://github.com/acme/repo.git",
            "--git-push-remote", "git@github.com:acme/repo.git"]);

        Assert.Equal("https://github.com/acme/repo.git", options.GitRemote);
        Assert.Equal("git@github.com:acme/repo.git", options.GitPushRemote);
    }

    [Fact]
    public void Private_workspace_origin_and_required_write_are_separate_from_product_remote()
    {
        var (options, _, _, _) = Parse([
            "--git-remote", "https://github.com/acme/product.git",
            "--workspace-git-remote", "https://github.com/acme/private-workspace.git",
            "--workspace-git-requires-push", "true"]);

        Assert.Equal("https://github.com/acme/product.git", options.GitRemote);
        Assert.Equal("https://github.com/acme/private-workspace.git", options.WorkspaceGitRemote);
        Assert.True(options.WorkspaceGitRequiresPush);
    }

    [Theory]
    [InlineData("AGT-20", "AGT-20")]
    [InlineData("project/task 20", "project-task-20")]
    public void Worktree_segment_is_filesystem_safe(string input, string expected)
        => Assert.Equal(expected, GitWorkspace.SafeSegment(input));

    [Fact]
    public void Project_id_maps_to_an_isolated_shared_clone_cache()
    {
        var root = Path.Combine("runner", "work");

        Assert.Equal(
            Path.Combine(root, "PROJ-042"),
            GitWorkspace.CachePathForProject(root, "PROJ-042"));
        Assert.NotEqual(
            GitWorkspace.CachePathForProject(root, "PROJ-042"),
            GitWorkspace.CachePathForProject(root, "PROJ-043"));
    }

    [Fact]
    public void Missing_project_id_keeps_the_legacy_single_repo_cache_path()
        => Assert.Equal("runner-work", GitWorkspace.CachePathForProject("runner-work", null));

    [Fact]
    public void Health_check_flag_sets_health_check_only_and_needs_no_task_key()
    {
        var (options, taskKey, _, help) = Parse(["--health-check"]);
        Assert.True(options.HealthCheckOnly);
        Assert.Null(taskKey);
        Assert.False(help);
    }

    [Fact]
    public void Health_check_only_defaults_false_for_a_normal_run()
    {
        var (options, _, _, _) = Parse(["AGT-1"]);
        Assert.False(options.HealthCheckOnly);
    }

    [Fact]
    public void Non_loopback_server_requires_https_and_service_credential()
    {
        Assert.Throws<ArgumentException>(() => Parse(["--server", "http://tasks.example.com"]));
        Assert.Throws<ArgumentException>(() => Parse(["--server", "https://tasks.example.com"]));
        using var token = new TemporaryTokenFile();
        var (options, _, _, _) = Parse([
            "--server", "https://tasks.example.com", "--auth-token-file", token.Path]);
        Assert.Equal("https://tasks.example.com", options.ServerUrl);
    }

    [Fact]
    public void Insecure_http_needs_an_explicit_opt_in_outside_loopback()
    {
        using var token = new TemporaryTokenFile();
        // A container-network Task Server is addressed by service name over plain
        // HTTP and never published outside that network. Without the opt-in this
        // stays refused; the error names the way out.
        var refused = Assert.Throws<ArgumentException>(() => Parse([
            "--server", "http://orchestrator-api:5031", "--auth-token-file", token.Path]));
        Assert.Contains("RUNNER_ALLOW_INSECURE_HTTP", refused.Message, StringComparison.Ordinal);

        using var environment = new EnvironmentScope(_environment, ("RUNNER_ALLOW_INSECURE_HTTP", "1"));
        var (options, _, _, _) = Parse([
            "--server", "http://orchestrator-api:5031", "--auth-token-file", token.Path]);

        Assert.True(options.AllowInsecureHttp);
        Assert.Equal("http://orchestrator-api:5031", options.ServerUrl);
    }

    [Fact]
    public void Insecure_http_opt_in_stays_off_by_default_and_never_admits_another_scheme()
    {
        using var token = new TemporaryTokenFile();
        var (secure, _, _, _) = Parse([
            "--server", "https://tasks.example.com", "--auth-token-file", token.Path]);
        Assert.False(secure.AllowInsecureHttp);

        using var environment = new EnvironmentScope(_environment, ("RUNNER_ALLOW_INSECURE_HTTP", "true"));
        Assert.Throws<ArgumentException>(() => Parse([
            "--server", "ftp://tasks.example.com", "--auth-token-file", token.Path]));
    }

    [Fact]
    public void Command_line_secret_is_rejected_to_keep_it_out_of_process_diagnostics()
        => Assert.Throws<ArgumentException>(() => Parse([
            "--server", "https://tasks.example.com", "--auth-token", "rnr." + Guid.NewGuid().ToString("N")]));

    [Fact]
    public void Private_ca_certificate_pin_is_not_treated_as_a_secret()
    {
        using var token = new TemporaryTokenFile();
        var fingerprint = new string('A', 64);
        var (options, _, _, _) = Parse([
            "--server", "https://tasks.example.com",
            "--auth-token-file", token.Path,
            "--tls-certificate-sha256", fingerprint]);

        Assert.Equal(fingerprint, options.TlsServerCertificateSha256);
    }

    [Fact]
    public void Structure_placement_settings_come_from_the_environment_or_the_command_line()
    {
        using (new EnvironmentScope(_environment, ("RUNNER_PARENT_MACHINE", null), ("RUNNER_CONTAINER_NAME", null)))
        {
            var (flat, _, _, _) = Parse(["--poll"]);
            Assert.Equal((string.Empty, string.Empty), (flat.ParentMachine, flat.ContainerName));
            var (flagged, _, _, _) = Parse(
                ["--poll", "--parent-machine", "rack/guest", "--container-name", "review-host-2"]);
            Assert.Equal(("rack/guest", "review-host-2"), (flagged.ParentMachine, flagged.ContainerName));
        }
        using (new EnvironmentScope(_environment,
            ("RUNNER_PARENT_MACHINE", " home-lab/linux-vm "), ("RUNNER_CONTAINER_NAME", "review-host-1")))
        {
            var (options, _, _, _) = Parse(["--poll"]);
            Assert.Equal(("home-lab/linux-vm", "review-host-1"), (options.ParentMachine, options.ContainerName));
        }
    }

    [Fact]
    public void Salvage_retention_defaults_to_apply_on_the_home_salvage_store()
    {
        using var environment = new EnvironmentScope(_environment,
            ("RUNNER_SALVAGE_DIR", null),
            ("RUNNER_SALVAGE_RETENTION", null),
            ("RUNNER_SALVAGE_RETENTION_DAYS", null),
            ("RUNNER_SALVAGE_MAX_PER_CARD", null),
            ("RUNNER_SALVAGE_SWEEP_HOURS", null));

        var (options, _, _, _) = Parse(["--poll"]);

        Assert.Equal(RunnerOptions.DefaultSalvageDir, options.SalvageDir);
        Assert.Equal("apply", options.SalvageRetentionMode);
        Assert.Equal(14, options.SalvageRetentionDays);
        Assert.Equal(3, options.SalvageMaxPerCard);
        Assert.Equal(6, options.SalvageSweepHours);
        Assert.Equal(string.Empty, new RunnerOptions
        {
            ServerUrl = "http://localhost",
            RunnerId = "r",
            RunnerName = "r",
            Hostname = "h",
            BackendName = "b",
            WorkDir = "w",
            BaseBranch = "main",
        }.SalvageDir);
    }

    [Fact]
    public void Salvage_retention_settings_come_from_the_environment_and_reject_unknown_modes()
    {
        using var environment = new EnvironmentScope(_environment,
            ("RUNNER_SALVAGE_DIR", "/srv/salvage"),
            ("RUNNER_SALVAGE_RETENTION", "Report"),
            ("RUNNER_SALVAGE_RETENTION_DAYS", "30"),
            ("RUNNER_SALVAGE_MAX_PER_CARD", "5"),
            ("RUNNER_SALVAGE_SWEEP_HOURS", "12"));

        var (options, _, _, _) = Parse(["--poll"]);

        Assert.Equal("/srv/salvage", options.SalvageDir);
        Assert.Equal("report", options.SalvageRetentionMode);
        Assert.Equal(30, options.SalvageRetentionDays);
        Assert.Equal(5, options.SalvageMaxPerCard);
        Assert.Equal(12, options.SalvageSweepHours);
        Assert.Throws<ArgumentException>(() => Parse(["--poll", "--salvage-retention", "purge"]));
    }

    [Theory]
    [InlineData("RUNNER_EXEC_ENGINE")]
    [InlineData("RUNNER_CLI_BIN")]
    [InlineData("RUNNER_CLI_ARGS")]
    [InlineData("RUNNER_CLI_RESUME_ARGS")]
    public void Removed_invocation_settings_fail_with_a_migration_error(string name)
    {
        using var environment = new EnvironmentScope(_environment, (name, "legacy-value"));

        var error = Assert.Throws<ArgumentException>(() => Parse(["AGT-1"]));

        Assert.Contains(name, error.Message, StringComparison.Ordinal);
        Assert.Contains("RUNNER_CLI_TYPE", error.Message, StringComparison.Ordinal);
    }

    private sealed class TemporaryTokenFile : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "runner-token-" + Guid.NewGuid().ToString("N"));

        public TemporaryTokenFile()
        {
            File.WriteAllText(Path, "rnr." + Guid.NewGuid().ToString("N"));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        public void Dispose() => File.Delete(Path);
    }

    private sealed class EnvironmentScope : IDisposable
    {
        private readonly Dictionary<string, string?> _values;
        private readonly (string Name, string? Value)[] _original;

        public EnvironmentScope(Dictionary<string, string?> environment, params (string Name, string? Value)[] values)
        {
            _values = environment;
            _original = values
                .Select(value => (value.Name, environment.GetValueOrDefault(value.Name)))
                .ToArray();
            foreach (var (name, value) in values)
                _values[name] = value;
        }

        public void Dispose()
        {
            foreach (var (name, value) in _original)
                _values[name] = value;
        }
    }
}
