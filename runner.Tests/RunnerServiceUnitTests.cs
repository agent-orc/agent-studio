using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

public sealed class RunnerServiceUnitTests
{
    [Fact]
    [Trait("Category", "Guard")]
    public void RunTargetUnit_UsesIndependentIdentityAndPersistentRuntimeDirectory()
    {
        var root = RepoRoot();
        var unit = File.ReadAllLines(Path.Combine(root, "deploy/agent-host/systemd/agent-run-target.service"));
        var service = unit.SkipWhile(line => line != "[Service]").Skip(1)
            .TakeWhile(line => !line.StartsWith('[')).Where(line => line.Contains('='))
            .GroupBy(line => line.Split('=', 2)[0])
            .ToDictionary(group => group.Key, group => group.Select(line => line.Split('=', 2)[1]).ToArray());
        Assert.Equal(["agent-run"], service["User"]);
        Assert.Equal(["docker"], service["SupplementaryGroups"]);
        Assert.Contains("RUNNER_ROLE=run-target", service["Environment"]);
        Assert.Equal(["agent-host"], service["RuntimeDirectory"]);
        Assert.Equal(["yes"], service["RuntimeDirectoryPreserve"]);
        Assert.Equal(["strict"], service["ProtectSystem"]);
        Assert.Equal(["true"], service["ProtectHome"]);
        Assert.Contains("/etc/agent-run-target/enrollment/installation.env", service["EnvironmentFile"]);
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("deploy/systemd/agent-host.service")]
    [InlineData("scripts/remote-runner-onboard.sh")]
    public void Installed_units_preserve_workers_and_bound_restart_loops(string relativePath)
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot(), relativePath));

        Assert.Contains("KillSignal=SIGTERM", content);
        Assert.Contains("KillMode=process", content);
        Assert.Contains("StartLimitIntervalSec=300", content);
        Assert.Contains("StartLimitBurst=5", content);
        Assert.Contains("RestartSec=10s", content);
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("deploy/systemd/agent-host.service")]
    [InlineData("deploy/agent-host/systemd/agent-host.service")]
    [InlineData("scripts/remote-runner-onboard.sh")]
    [InlineData("setup/NativeInstaller.cs")]
    public void Installed_units_run_probe_cleanup_after_main_process_exit(string relativePath)
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot(), relativePath));

        Assert.Matches(@"(?m)^\s*ExecStopPost=\S+ model-probe-cleanup --help\s*$", content);
        Assert.Contains("KillMode=process", content);
    }

    /// <summary>
    /// PrivateTmp=true tears the unit's private /tmp mount away on every
    /// restart, including from underneath a detached worker that KillMode=process
    /// deliberately left running (MSB1025 / SocketException (99) / NuGet mkdtemp
    /// ENOENT). A worker surviving the restart is worthless if its next build or
    /// test step cannot use /tmp.
    /// </summary>
    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("deploy/systemd/agent-host.service")]
    [InlineData("scripts/remote-runner-onboard.sh")]
    [InlineData("deploy/agent-host/systemd/10-agent-runner-hardening.conf")]
    public void Installed_units_never_privatize_tmp_out_from_under_a_surviving_worker(
        string relativePath)
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot(), relativePath))
            .Select(line => line.Trim())
            .ToArray();

        Assert.Contains("PrivateTmp=false", lines);
        Assert.DoesNotContain("PrivateTmp=true", lines);
    }

    /// <summary>
    /// AGT-2866: the per-worker envelope is written into a cgroup v2 subtree the
    /// daemon owns, which only exists when the unit delegates the cpu and pids
    /// controllers. Without these two lines every worker silently runs uncapped,
    /// which is exactly the pre-AGT-2866 state the card exists to end.
    ///
    /// <para><c>DelegateSubgroup=daemon</c> is not optional decoration. A daemon
    /// that moved itself out of the unit cgroup instead would leave that cgroup
    /// distributing controllers, and <c>KillMode=process</c> keeps it alive
    /// across a restart; systemd then cannot place the replacement main process
    /// into it and the unit fails with <c>219/CGROUP</c>, "Failed to attach to
    /// cgroup: Device or resource busy", for as long as one worker survives.</para>
    /// </summary>
    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("deploy/systemd/agent-host.service")]
    [InlineData("scripts/remote-runner-onboard.sh")]
    [InlineData("deploy/agent-host/systemd/10-agent-runner-hardening.conf")]
    public void Installed_units_delegate_the_cpu_and_pids_controllers_to_a_daemon_subgroup(
        string relativePath)
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot(), relativePath))
            .Select(line => line.Trim())
            .ToArray();

        Assert.Contains("Delegate=cpu pids memory", lines);
        Assert.Contains("DelegateSubgroup=daemon", lines);
    }

    /// <summary>
    /// Both roles derive the envelope from the same two slot numbers. AGT-W63
    /// I03 writes both role files from one host envelope (a host record or the
    /// slot flags), so each file declares both counts and its own
    /// RUNNER_MAX_PARALLELISM from the same values; nothing is hard-coded.
    /// </summary>
    [Fact]
    [Trait("Category", "Guard")]
    public void Onboarding_declares_both_role_slot_counts_from_one_envelope()
    {
        var content = File.ReadAllText(
            Path.Combine(RepoRoot(), "scripts", "remote-runner-onboard.sh"));

        Assert.Contains("printf 'RUNNER_HOST_CODING_SLOTS=%s\\n' \"$coding_slots\"", content, StringComparison.Ordinal);
        Assert.Contains("printf 'RUNNER_HOST_REVIEW_SLOTS=%s\\n' \"$review_slots\"", content, StringComparison.Ordinal);
        Assert.Contains("--coding-slots \"$coding_slots\"", content, StringComparison.Ordinal);
        Assert.DoesNotContain("RUNNER_MAX_PARALLELISM=2", content, StringComparison.Ordinal);
        Assert.Contains("--host-record", content, StringComparison.Ordinal);
        Assert.Contains("printf 'RUNNER_HOSTNAME=%s\\n' \"$host_id\"", content, StringComparison.Ordinal);
    }

    /// <summary>
    /// AGT-2868: on 18.09.2026 four parallel <c>backend.Tests</c> suites
    /// exhausted the kernel default of 128 inotify instances and failed 18
    /// unrelated <c>TaskServer.Tests</c> in the concurrent promotion gate with
    /// "The configured user limit (128) on the number of inotify instances has
    /// been reached". An operator raised it by hand; a host limit a parallel
    /// agent host cannot run without belongs in onboarding, not in an incident
    /// note, and applying it without verifying it would hide a read-only
    /// <c>/proc/sys</c> until the next gate.
    /// </summary>
    [Fact]
    [Trait("Category", "Guard")]
    public void Onboarding_declares_and_verifies_the_kernel_limits_parallel_suites_need()
    {
        var content = File.ReadAllText(
            Path.Combine(RepoRoot(), "scripts", "remote-runner-onboard.sh"));

        Assert.Contains("/etc/sysctl.d/90-agent-runner.conf", content, StringComparison.Ordinal);
        Assert.Contains("fs.inotify.max_user_instances = 1024", content, StringComparison.Ordinal);
        Assert.Contains("fs.inotify.max_user_watches = 1048576", content, StringComparison.Ordinal);
        Assert.Contains("sudo sysctl --quiet --load \"$sysctl_file\"", content, StringComparison.Ordinal);
        Assert.Contains("((inotify_instances >= 1024))", content, StringComparison.Ordinal);
        Assert.Contains("((inotify_watches >= 1048576))", content, StringComparison.Ordinal);
        // The limits have to be in force before the daemon starts claiming.
        Assert.True(
            content.IndexOf("phase=kernel-limits", StringComparison.Ordinal)
            < content.IndexOf("phase=systemd", StringComparison.Ordinal));
    }

    /// <summary>
    /// The runbook's host checklist has to name both values, because an operator
    /// provisioning a host by hand never runs the onboarding controller.
    /// </summary>
    [Fact]
    [Trait("Category", "Guard")]
    public void Runbook_host_checklist_names_both_inotify_limits()
    {
        var content = File.ReadAllText(
            Path.Combine(RepoRoot(), "docs", "operations", "setup", "linux-runner-host.md"));

        Assert.Contains("fs.inotify.max_user_instances", content, StringComparison.Ordinal);
        Assert.Contains("1048576", content, StringComparison.Ordinal);
        Assert.Contains("/etc/sysctl.d/90-agent-runner.conf", content, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Review_unit_refuses_direct_manual_stop_through_a_review_only_drop_in()
    {
        var guardPath = Path.Combine(
            RepoRoot(),
            "deploy",
            "agent-host",
            "systemd",
            "20-agent-runner-review-restart-guard.conf");
        var guard = File.ReadAllLines(guardPath)
            .Select(line => line.Trim())
            .ToArray();
        var staticCodingUnit = File.ReadAllText(
            Path.Combine(RepoRoot(), "deploy", "systemd", "agent-host.service"));
        var migration = File.ReadAllText(
            Path.Combine(RepoRoot(), "scripts", "harden-agent-runner-host.sh"));
        var onboarding = File.ReadAllText(
            Path.Combine(RepoRoot(), "scripts", "remote-runner-onboard.sh"));

        Assert.Contains("[Unit]", guard);
        Assert.Contains("RefuseManualStop=true", guard);
        Assert.Contains("[Service]", guard);
        Assert.Contains("Restart=on-failure", guard);
        Assert.DoesNotContain("RefuseManualStop", staticCodingUnit, StringComparison.Ordinal);
        Assert.Contains("restart_guard_source", migration, StringComparison.Ordinal);
        Assert.Contains(
            "/etc/systemd/system/agent-runner-review.service.d/20-agent-runner-review-restart-guard.conf",
            migration,
            StringComparison.Ordinal);
        Assert.Contains("--property=RefuseManualStop --value", migration, StringComparison.Ordinal);
        Assert.Contains("--property=Restart --value", migration, StringComparison.Ordinal);
        Assert.Contains(
            "/etc/systemd/system/${service_name}.service.d/20-agent-runner-review-restart-guard.conf",
            onboarding,
            StringComparison.Ordinal);
        Assert.Contains(
            "Review service %s did not adopt RefuseManualStop=true",
            onboarding,
            StringComparison.Ordinal);
        Assert.Contains(
            "Review service %s did not adopt Restart=on-failure",
            onboarding,
            StringComparison.Ordinal);
        Assert.Contains(
            "--restart-guard --hold-admission --role review",
            onboarding,
            StringComparison.Ordinal);
        Assert.True(
            onboarding.IndexOf("--restart-guard --hold-admission", StringComparison.Ordinal)
            < onboarding.IndexOf(
                "systemctl kill --kill-whom=main --signal=SIGTERM",
                StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Agent_host_unit_uses_the_atomic_current_release_path()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot(), "deploy", "systemd", "agent-host.service"));

        Assert.Contains("ExecStart=/opt/agent-host/current/agent-host --poll", content);
        Assert.DoesNotContain("ExecStart=/opt/agent-host/agent-host --poll", content);
        Assert.Contains("Alias=agent-runner.service", content);
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("deploy/systemd/agent-host.service")]
    [InlineData("scripts/remote-runner-onboard.sh")]
    public void Agent_host_units_load_the_shared_provider_auth_file_after_the_role_environment(
        string relativePath)
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot(), relativePath));
        var roleEnvironment = content.IndexOf("EnvironmentFile=/etc/agent-runner/runner.env", StringComparison.Ordinal);
        if (relativePath.EndsWith("remote-runner-onboard.sh", StringComparison.Ordinal))
            roleEnvironment = content.IndexOf("EnvironmentFile=$env_file", StringComparison.Ordinal);
        var providerEnvironment = content.IndexOf(
            "EnvironmentFile=/etc/agent-runner/provider-auth.env",
            StringComparison.Ordinal);
        if (relativePath.EndsWith("remote-runner-onboard.sh", StringComparison.Ordinal))
            providerEnvironment = content.IndexOf("EnvironmentFile=$provider_auth_file", StringComparison.Ordinal);

        Assert.True(roleEnvironment >= 0);
        Assert.True(providerEnvironment > roleEnvironment);
        if (relativePath.EndsWith("remote-runner-onboard.sh", StringComparison.Ordinal))
            Assert.Contains("/proc/${main_pid}/environ", content);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Static_and_managed_units_load_the_shared_provider_auth_file_last()
    {
        var staticUnit = File.ReadAllText(
            Path.Combine(RepoRoot(), "deploy", "systemd", "agent-host.service"));
        var onboarding = File.ReadAllText(
            Path.Combine(RepoRoot(), "scripts", "remote-runner-onboard.sh"));

        Assert.Contains(
            "EnvironmentFile=/etc/agent-runner/runner.env\n" +
            "# Shared, root-owned provider credentials.",
            staticUnit.ReplaceLineEndings("\n"));
        Assert.Contains(
            "EnvironmentFile=/etc/agent-runner/provider-auth.env",
            staticUnit);
        Assert.True(
            staticUnit.IndexOf(
                "EnvironmentFile=/etc/agent-runner/provider-auth.env",
                StringComparison.Ordinal) >
            staticUnit.IndexOf(
                "EnvironmentFile=/etc/agent-runner/runner.env",
                StringComparison.Ordinal));
        Assert.Contains(
            "EnvironmentFile=$env_file\n" +
            "# One shared provider credential file",
            onboarding.ReplaceLineEndings("\n"));
        Assert.Contains(
            "provider_auth_metadata=\"$(sudo stat -c '%U:%G:%a' \"$provider_auth_file\")\"",
            onboarding);
        Assert.True(
            onboarding.IndexOf(
                "EnvironmentFile=$provider_auth_file",
                StringComparison.Ordinal) >
            onboarding.IndexOf("EnvironmentFile=$env_file", StringComparison.Ordinal));
        Assert.Contains("root:agent:640", onboarding);
        Assert.DoesNotContain("provider_auth_tmp", onboarding);
        Assert.DoesNotContain("claude auth login", onboarding);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Onboarding_installs_immutable_tool_releases_and_switches_current_atomically()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot(), "scripts", "remote-runner-onboard.sh"));

        Assert.Contains("releases_root=\"$tool_root/releases\"", content);
        Assert.Contains("dotnet tool install --tool-path \"$stage_root\"", content);
        Assert.Contains("ln -sfnT \"$release_root\" \"$tool_root/candidate\"", content);
        Assert.Contains("ln -sfnT \"$candidate_release\" \"$tool_root/current\"", content);
        Assert.Contains("ExecStart=$agent_host_root/current/$runner_command --poll", content);
        Assert.DoesNotContain("dotnet tool update --global", content);

        var stopped = content.IndexOf("((daemon_stopped == 1))", StringComparison.Ordinal);
        var reviewPromotion = content.IndexOf(
            "ln -sfnT \"$candidate_release\" \"$tool_root/current\"",
            stopped,
            StringComparison.Ordinal);
        var reviewStart = content.IndexOf(
            "sudo systemctl start \"$service_name\"",
            reviewPromotion,
            StringComparison.Ordinal);
        var codingPromotion = content.LastIndexOf(
            "ln -sfnT \"$candidate_release\" \"$tool_root/current\"",
            StringComparison.Ordinal);
        var codingRestart = content.IndexOf(
            "sudo systemctl restart \"$service_name\"",
            codingPromotion,
            StringComparison.Ordinal);

        Assert.True(stopped >= 0);
        Assert.True(reviewPromotion > stopped);
        Assert.True(reviewStart > reviewPromotion);
        Assert.True(codingPromotion > reviewStart);
        Assert.True(codingRestart > codingPromotion);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Onboarding_emits_each_provider_cli_setting_once()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot(), "scripts", "remote-runner-onboard.sh"));

        Assert.Equal(1, content.Split("printf 'RUNNER_CLAUDE_CLI_BIN=", StringSplitOptions.None).Length - 1);
        Assert.Equal(1, content.Split("printf 'RUNNER_CODEX_CLI_BIN=", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("printf 'RUNNER_CLI_BIN=", content, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Manual_runner_publish_uses_the_validated_root_promotion_boundary()
    {
        var content = File.ReadAllText(
            Path.Combine(RepoRoot(), "docs", "operations", "setup", "linux-runner-host.md"));

        Assert.Contains("dotnet publish runner/AgentRunner.csproj -c Release -o \"$staging_root\"", content);
        Assert.Contains("sudo /usr/local/sbin/agent-runner-deploy", content);
        Assert.DoesNotContain(
            "dotnet publish runner/AgentRunner.csproj -c Release -o /opt/agent-host",
            content);
        Assert.DoesNotContain(
            "sudo ln -sfnT \"$release_root\" /opt/agent-host/current",
            content);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Onboarding_creates_the_legacy_publish_path_symlink()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot(), "scripts", "remote-runner-onboard.sh"));

        Assert.Contains("agent_host_root=\"/opt/agent-host\"", content);
        Assert.Contains("legacy_root=\"/opt/agent-runner\"", content);
        Assert.Contains("ln -sfnT \"$agent_host_root\" \"$legacy_root\"", content);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Runner_project_publishes_the_agent_host_binary()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot(), "runner", "AgentRunner.csproj"));

        Assert.Contains("<AssemblyName>agent-host</AssemblyName>", content);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Onboarding_places_restart_state_on_persistent_runner_storage()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot(), "scripts", "remote-runner-onboard.sh"));

        Assert.Contains("service_root=\"/var/lib/agent-runner\"", content);
        Assert.Contains("RUNNER_STATE_DIR=%s/state", content);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Agent_runner_sudoers_enumerates_the_complete_bounded_config_allowlist()
    {
        var content = File.ReadAllText(
            Path.Combine(RepoRoot(), "deploy", "agent-host", "sudoers.d", "agent-runner"));

        Assert.DoesNotContain("NOPASSWD:ALL", content);
        Assert.DoesNotContain("NOPASSWD: ALL", content);
        Assert.DoesNotContain("*", content);
        Assert.Contains("/usr/local/sbin/agent-runner-deploy \"\"", content);
        Assert.Contains("/usr/local/sbin/agent-runner-deploy restart-review", content);
        Assert.Contains("/usr/bin/systemctl restart agent-runner.service", content);
        Assert.DoesNotContain("systemctl restart agent-runner-review.service", content);
        Assert.DoesNotContain("agent-runner-deploy --force", content);
        Assert.Equal(
            12,
            CountOccurrences(
                content,
                "/usr/local/sbin/agent-runner-deploy config "));
        Assert.DoesNotContain("RUNNER_MAX_PARALLELISM 0", content);
        Assert.DoesNotContain("RUNNER_MAX_PARALLELISM 7", content);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Agent_runner_sudoers_limits_the_release_gate_window_to_runtime_cpu_quota_on_the_runner_units()
    {
        var content = File.ReadAllText(
            Path.Combine(RepoRoot(), "deploy", "agent-host", "sudoers.d", "agent-runner"));

        // AGT-2982: the promotion gate window may only lower and restore the
        // runtime CPUQuota of the two runner units, never another property.
        Assert.Contains(
            "/usr/bin/systemctl ^set-property --runtime agent-runner[.]service CPUQuota\\=([1-9][0-9]{0\\,5}%)?$",
            content,
            StringComparison.Ordinal);
        Assert.Contains(
            "/usr/bin/systemctl ^set-property --runtime agent-runner-review[.]service CPUQuota\\=([1-9][0-9]{0\\,5}%)?$",
            content,
            StringComparison.Ordinal);
        Assert.Equal(2, CountOccurrences(content, "set-property"));
        Assert.Contains("AGENT_RUNNER_CONFIG, AGENT_RELEASE_GATE_WINDOW", content, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Agent_runner_config_helper_owns_atomic_update_restart_audit_and_process_proof()
    {
        var helper = File.ReadAllText(
            Path.Combine(RepoRoot(), "deploy", "agent-host", "agent-runner-deploy"));
        var migration = File.ReadAllText(
            Path.Combine(RepoRoot(), "scripts", "harden-agent-runner-host.sh"));

        Assert.Contains("source \"$config_policy\"", helper);
        Assert.Contains("mv -fT -- \"$candidate_file\" \"$config_env_file\"", helper);
        Assert.Contains("restart_unit_and_wait_for_new_main_pid", helper);
        Assert.Contains("wait_for_unit_inactive", helper);
        Assert.Contains("drained and stopped", helper);
        Assert.DoesNotContain("drained and replaced", helper);
        Assert.Contains(
            "systemctl kill --kill-whom=main --signal=SIGTERM \"$unit\"",
            helper);
        Assert.Contains("systemctl start \"$unit\"", helper);
        Assert.DoesNotContain("systemctl restart agent-runner-review.service", helper);
        Assert.Contains("readonly agent_host_binary=\"$current_link/agent-host\"", helper);
        Assert.Contains("1:restart-review)", helper);
        Assert.Contains("2:restart-review)", helper);
        Assert.Contains("$proc_root/$main_pid/environ", helper);
        Assert.Contains("result=$result", helper);
        Assert.Contains("rollback_config", helper);
        Assert.Contains("EnvironmentFiles", helper);
        Assert.Contains("previous_main_pid", helper);
        Assert.Contains("--property=ActiveState --property=MainPID", helper);
        Assert.Contains("new-main-pid-timeout", helper);
        Assert.DoesNotContain("pgrep", helper);
        Assert.Contains("installed_policy", migration);
        Assert.Contains("visudo -c", migration);
        Assert.Contains("for privileged_group in sudo docker", migration);
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public void Agent_runner_config_restart_uses_new_main_pid_and_role_environment_file_precedence()
    {
        PlatformGate.LinuxOnly("the config proof reads /proc/<pid>/environ");

        var result = RunShellScript(
            "runner.Tests/Fixtures/agent-runner-deploy-restart-race.sh",
            Path.Combine(RepoRoot(), "deploy", "agent-host", "agent-runner-deploy"));

        Assert.True(result.ExitCode == 0, result.StandardError);
        Assert.Contains("first-post-restart-state=active old-main-pid", result.StandardOutput);
        Assert.Contains("legacy-single-read-result=process-environment-mismatch", result.StandardOutput);
        Assert.Contains("detached-worker-alive-after-restart=true", result.StandardOutput);
        Assert.Contains("main-unit-default-RUNNER_MAX_PARALLELISM=2", result.StandardOutput);
        Assert.Contains("role-EnvironmentFile-RUNNER_MAX_PARALLELISM=6", result.StandardOutput);
        Assert.Contains("effective-RUNNER_MAX_PARALLELISM=6", result.StandardOutput);
        Assert.Contains("review-control=signal-main", result.StandardOutput);
        Assert.Contains("inactive-review-control=start", result.StandardOutput);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Agent_runner_release_helper_validates_and_boots_before_the_atomic_flip()
    {
        var helper = File.ReadAllText(
            Path.Combine(RepoRoot(), "deploy", "agent-host", "agent-runner-deploy"));
        var closureValidation = helper.IndexOf(
            "\"$deps_closure_validator\" \"$staging_root/agent-host.deps.json\"",
            StringComparison.Ordinal);
        var smokeCheck = helper.IndexOf("./agent-host --version", StringComparison.Ordinal);
        var reviewGuard = helper.LastIndexOf(
            "assert_review_restart_is_safe \"$(installed_agent_host_binary)\"",
            StringComparison.Ordinal);
        var currentFlip = helper.IndexOf(
            "ln -sfnT \"$release_root\" \"$current_link\"",
            StringComparison.Ordinal);

        Assert.True(closureValidation >= 0);
        Assert.True(smokeCheck > closureValidation);
        Assert.True(reviewGuard > smokeCheck);
        Assert.True(reviewGuard < currentFlip);
        Assert.True(currentFlip > smokeCheck);
        Assert.Contains("runuser -u \"$service_user\"", helper);
        Assert.Contains("timeout --signal=TERM", helper);
        Assert.Contains("DOTNET_ROOT=\"$dotnet_root\"", helper);
        Assert.Contains("systemctl show --property=NRestarts", helper);
        Assert.Contains("previous release:", helper);
        Assert.Contains("rollback command:", helper);
    }

    [SkippableFact]
    [Trait("Category", "Guard")]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public void Agent_runner_cli_update_uses_fixed_packages_staging_probes_and_rollback()
    {
        PlatformGate.LinuxOnly("the staging proof replaces a directory symlink with ln -sfn");
        var result = RunShellScript(
            "runner.Tests/Fixtures/agent-runner-deploy-cli-update.sh",
            Path.Combine(RepoRoot(), "deploy", "agent-host", "agent-runner-deploy"));

        Assert.True(result.ExitCode == 0, result.StandardError);
        Assert.Contains("packages=fixed-codex-and-claude", result.StandardOutput);
        Assert.Contains("staged-probes=version-login-models", result.StandardOutput);
        Assert.Contains("activation=atomic-symlink", result.StandardOutput);
        Assert.Contains("failed-probe=previous-release-retained", result.StandardOutput);
    }

    [SkippableFact]
    [Trait("Category", "Guard")]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public void Review_guard_uses_the_installed_binary_and_the_active_process_state_directory()
    {
        PlatformGate.LinuxOnly("the restart guard resolves /proc/<pid>/environ");

        var result = RunShellScript(
            "runner.Tests/Fixtures/agent-runner-deploy-review-guard.sh",
            Path.Combine(RepoRoot(), "deploy", "agent-host", "agent-runner-deploy"));

        Assert.True(result.ExitCode == 0, result.StandardError);
        Assert.Contains("candidate-used=false", result.StandardOutput);
        Assert.Contains("installed-guard-args=--restart-guard --hold-admission", result.StandardOutput);
        Assert.Contains("live-state-dir=", result.StandardOutput);
        Assert.Contains("inactive-loaded-state-dir=", result.StandardOutput);
    }

    [SkippableFact]
    [Trait("Category", "Guard")]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public void Review_state_directory_waits_for_the_active_daemon_to_exec()
    {
        PlatformGate.LinuxOnly("the active review state directory reads /proc/<pid>/environ");

        var result = RunShellScript(
            "runner.Tests/Fixtures/agent-runner-deploy-review-state-exec-race.sh",
            Path.Combine(RepoRoot(), "deploy", "agent-host", "agent-runner-deploy"));

        Assert.True(result.ExitCode == 0, result.StandardError);
        Assert.Contains("pre-exec-value-retried=true", result.StandardOutput);
        Assert.Contains("missing-value-bounded=true", result.StandardOutput);
    }

    /// <summary>
    /// AGT-2863: the promote step itself is unchanged; the new mode only puts a
    /// bounded review drain in front of it, so the replacement daemon starts
    /// without adopting a worker of the outgoing release.
    /// </summary>
    [SkippableFact]
    [Trait("Category", "Guard")]
    public void Restart_review_drain_finishes_running_reviews_before_it_promotes()
    {
        PlatformGate.RequiresPosixShell();

        var result = RunShellScript(
            "runner.Tests/Fixtures/agent-runner-deploy-review-release-drain.sh",
            Path.Combine(RepoRoot(), "deploy", "agent-host", "agent-runner-deploy"));

        Assert.True(result.ExitCode == 0, result.StandardError);
        Assert.Contains("busy-order=drain,promote", result.StandardOutput);
        // An already stopped Review role has nothing to drain and must not block
        // the promotion on a refusal.
        Assert.Contains("idle-order=promote", result.StandardOutput);

        var helper = File.ReadAllText(
            Path.Combine(RepoRoot(), "deploy", "agent-host", "agent-runner-deploy"));
        Assert.Contains("1:--restart-review-drain)", helper, StringComparison.Ordinal);
        Assert.Contains(
            "[--force|--restart-review-drain]",
            helper,
            StringComparison.Ordinal);
        // The service account may run the composed form only because it may
        // already run both halves; it must never gain --force.
        var sudoers = File.ReadAllText(
            Path.Combine(RepoRoot(), "deploy", "agent-host", "sudoers.d", "agent-runner"));
        Assert.Contains(
            "/usr/local/sbin/agent-runner-deploy --restart-review-drain,",
            sudoers,
            StringComparison.Ordinal);
        Assert.DoesNotContain("agent-runner-deploy --force", sudoers, StringComparison.Ordinal);
    }

    /// <summary>
    /// AGT-2985: Stable 0.9.3 restarted cleanly and then had every completion
    /// rejected. After a promotion the helper waits for one accepted completion
    /// and otherwise prints the rollback command to the previous release.
    /// </summary>
    [SkippableFact]
    [Trait("Category", "Guard")]
    public void Post_restart_completion_check_passes_on_an_acceptance_and_prints_the_rollback_otherwise()
    {
        PlatformGate.RequiresPosixShell();

        var result = RunShellScript(
            "runner.Tests/Fixtures/agent-runner-deploy-completion-check.sh",
            Path.Combine(RepoRoot(), "deploy", "agent-host", "agent-runner-deploy"));

        Assert.True(result.ExitCode == 0, result.StandardError);
        var output = result.StandardOutput;
        Assert.Contains("accepted-status=0", output);
        Assert.Contains("accepted-polls=1", output);
        Assert.Contains("early-new-invocation-status=0", output);
        Assert.Contains("expired-on-time-acceptance-status=0", output);
        Assert.Contains("expired-on-time-acceptance-polls=1", output);
        Assert.Contains("late-acceptance-status=0", output);
        Assert.Contains("late-acceptance-polls=3", output);
        const string rollback =
            "rollback command: sudo sh -c 'ln -sfnT /opt/agent-host/releases/rel-previous /opt/agent-host/current";
        foreach (var failed in new[] { "outgoing-acceptance", "rejected", "idle", "expired-late-acceptance" })
        {
            Assert.Contains($"{failed}-status=2", output);
            Assert.Contains($"{failed}-output: agent-runner-deploy: {rollback}", output);
        }
        Assert.Contains("2 completion(s) were rejected", output);
        Assert.Contains(
            "outgoing-acceptance-output: agent-runner-deploy: release rel-new is active, but " +
            "no completion was accepted within 600s of its activation; 1 completion(s) were rejected",
            output);
        Assert.DoesNotContain("outgoing-acceptance-output: agent-runner-deploy: completion accepted", output);
        Assert.Contains("expired-late-acceptance-polls=1", output);
        Assert.DoesNotContain("expired-late-acceptance-output: agent-runner-deploy: completion accepted", output);
        Assert.Contains("no completion was attempted within 600s", output);
        Assert.DoesNotContain("accepted-output: agent-runner-deploy: rollback", output);

        // AGT-3095: an accepted completion whose uploads were refused with 409 fails;
        // heartbeat "lease lost" lines, ArtifactTooLarge partials and another task's
        // refusals do not.
        foreach (var passed in new[]
                 {
                     "artifacts-complete", "heartbeat-lease-lost", "artifacts-too-large", "other-task-rejected",
                 })
        {
            Assert.Contains($"{passed}-status=0", output);
            Assert.Contains($"{passed}-polls=1", output);
            Assert.Contains($"{passed}-output: logger: action=verify-completions release=rel-new result=accepted", output);
            Assert.DoesNotContain($"{passed}-output: agent-runner-deploy: {rollback}", output);
        }
        Assert.Contains("artifacts-rejected-status=2", output);
        Assert.Contains("artifacts-rejected-polls=1", output);
        Assert.Contains(
            "artifacts-rejected-output: logger: action=verify-completions release=rel-new previous=rel-previous " +
            "result=failed reason=artifacts-rejected",
            output);
        Assert.Contains(
            "artifacts-rejected-output: agent-runner-deploy: release rel-new is active and a completion was accepted, " +
            "but 4 artifact upload(s) of that task were rejected with 409: ",
            output);
        Assert.Contains("artifacts-rejected-output: agent-runner-deploy: previous release: rel-previous", output);
        Assert.Contains($"artifacts-rejected-output: agent-runner-deploy: {rollback}", output);
        Assert.DoesNotContain("artifacts-rejected-output: agent-runner-deploy: completion accepted", output);
        Assert.Contains("accepted-output: logger: action=verify-completions release=rel-new result=accepted", output);

        var helper = File.ReadAllText(
            Path.Combine(RepoRoot(), "deploy", "agent-host", "agent-runner-deploy"));
        Assert.Contains("readonly completion_watch_seconds=600", helper, StringComparison.Ordinal);
        Assert.Contains("1:verify-completions)", helper, StringComparison.Ordinal);
        // Promotion runs the check itself, after it has recorded what to roll back to.
        var promotion = ShellFunction(helper, "promote_release");
        var restart = promotion.IndexOf("  restart_release_services ", StringComparison.Ordinal);
        var activation = promotion.IndexOf("  record_activation ", StringComparison.Ordinal);
        var verify = promotion.IndexOf("  verify_completions\n}", StringComparison.Ordinal);
        var recording = ShellFunction(helper, "record_activation");
        var invocation = recording.IndexOf("systemctl show --property=InvocationID", StringComparison.Ordinal);
        var record = recording.IndexOf("record_last_promotion \"$release_id\"", StringComparison.Ordinal);
        Assert.True(restart > 0 && activation > restart && verify > activation && invocation > 0 && record > invocation,
            "promotion must restart, capture the new Coding invocation, record it, then verify");
        var sudoers = File.ReadAllText(
            Path.Combine(RepoRoot(), "deploy", "agent-host", "sudoers.d", "agent-runner"));
        Assert.Contains("/usr/local/sbin/agent-runner-deploy verify-completions,", sudoers, StringComparison.Ordinal);
    }

    private static string ShellFunction(string script, string name)
    {
        var start = script.IndexOf($"\n{name}() {{\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"{name} is missing");
        return script[start..(script.IndexOf("\n}\n", start, StringComparison.Ordinal) + 3)];
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Host_hardening_installs_the_root_owned_dependency_validator_without_expanding_sudoers()
    {
        var migration = File.ReadAllText(
            Path.Combine(RepoRoot(), "scripts", "harden-agent-runner-host.sh"));
        var sudoers = File.ReadAllText(
            Path.Combine(RepoRoot(), "deploy", "agent-host", "sudoers.d", "agent-runner"));

        Assert.Contains("agent-runner-deps-closure.py", migration);
        Assert.Contains(
            "install -o root -g root -m 0755 \"$deps_validator_source\" \"$installed_deps_validator\"",
            migration);
        Assert.DoesNotContain("agent-runner-deps-closure", sudoers);
    }

    [SkippableTheory]
    [Trait("Category", "Guard")]
    [InlineData("coding", "1", "agent-runner.service", "/etc/agent-runner/runner-coding.env")]
    [InlineData("coding", "6", "agent-runner.service", "/etc/agent-runner/runner-coding.env")]
    [InlineData("review", "1", "agent-runner-review.service", "/etc/agent-runner/runner-review.env")]
    [InlineData("review", "6", "agent-runner-review.service", "/etc/agent-runner/runner-review.env")]
    public void Agent_runner_config_policy_accepts_only_each_role_boundary(
        string role,
        string value,
        string expectedUnit,
        string expectedPrimaryEnvironment)
    {
        PlatformGate.RequiresPosixShell();

        var result = RunConfigPolicy(role, "RUNNER_MAX_PARALLELISM", value);

        Assert.True(result.ExitCode == 0, result.StandardError);
        Assert.Contains($"unit={expectedUnit}", result.StandardOutput);
        Assert.Contains($"primary_env={expectedPrimaryEnvironment}", result.StandardOutput);
        Assert.Contains($"value={value}", result.StandardOutput);
    }

    [SkippableTheory]
    [Trait("Category", "Guard")]
    [InlineData("review", "RUNNER_MAX_PARALLELISM", "0", "must be an integer from 1 through 6")]
    [InlineData("review", "RUNNER_MAX_PARALLELISM", "7", "must be an integer from 1 through 6")]
    [InlineData("review", "RUNNER_MAX_PARALLELISM", "4x", "must be an integer from 1 through 6")]
    [InlineData("review", "RUNNER_POLL_SECONDS", "4", "variable is not allowlisted")]
    [InlineData("gate", "RUNNER_MAX_PARALLELISM", "4", "role must be")]
    public void Agent_runner_config_policy_rejects_outside_the_allowlist(
        string role,
        string variable,
        string value,
        string expectedError)
    {
        PlatformGate.RequiresPosixShell();

        var result = RunConfigPolicy(role, variable, value);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(expectedError, result.StandardError);
    }

    [SkippableTheory]
    [Trait("Category", "Guard")]
    [InlineData("coding", "12", "CPUQuota=1200%\nCPUWeight=100\nIOWeight=100\n")]
    [InlineData("review", "12", "CPUQuota=600%\nCPUWeight=30\nIOWeight=30\n")]
    [InlineData("review", "2", "CPUQuota=100%\nCPUWeight=30\nIOWeight=30\n")]
    public void Agent_host_generates_role_quotas_from_host_cpu_count(
        string role,
        string cpuCount,
        string expected)
    {
        PlatformGate.RequiresPosixShell();

        var profile = Path.Combine(Path.GetTempPath(), $"missing-agent-host-profile-{Guid.NewGuid():N}");
        var result = RunResourceGovernance(
            "--role", role,
            "--cpu-count", cpuCount,
            "--profile", profile);

        AssertScriptSucceeded(result);
        Assert.Equal(expected, result.StandardOutput.ReplaceLineEndings("\n"));
    }

    [SkippableFact]
    [Trait("Category", "Guard")]
    public void Review_quota_is_derived_from_host_cores_and_declared_role_slots()
    {
        PlatformGate.RequiresPosixShell();
        var profile = Path.Combine(Path.GetTempPath(), $"missing-agent-host-profile-{Guid.NewGuid():N}");

        var result = RunResourceGovernance(
            "--role", "review",
            "--cpu-count", "12",
            "--coding-slots", "2",
            "--review-slots", "3",
            "--profile", profile);

        AssertScriptSucceeded(result);
        Assert.Equal(
            "CPUQuota=720%\nCPUWeight=30\nIOWeight=30\n",
            result.StandardOutput.ReplaceLineEndings("\n"));
    }

    [SkippableFact]
    [Trait("Category", "Guard")]
    public void Agent_host_profile_is_the_only_explicit_resource_override()
    {
        PlatformGate.RequiresPosixShell();

        var root = CreateTemporaryDirectory();
        try
        {
            var profile = Path.Combine(root, "profile.conf");
            File.WriteAllText(
                profile,
                """
                CODING_CPU_QUOTA=600%
                CODING_CPU_WEIGHT=200
                CODING_IO_WEIGHT=150
                CODING_MEMORY_MAX=16G
                """);

            var result = RunResourceGovernance(
                "--role", "coding",
                "--cpu-count", "12",
                "--profile", profile);

            AssertScriptSucceeded(result);
            Assert.Equal(
                "CPUQuota=600%\nCPUWeight=200\nIOWeight=150\nMemoryMax=16G\n",
                result.StandardOutput.ReplaceLineEndings("\n"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableFact]
    [Trait("Category", "Guard")]
    public void Agent_host_adopts_and_replaces_legacy_resource_drop_in()
    {
        PlatformGate.RequiresPosixShell();

        var root = CreateTemporaryDirectory();
        try
        {
            var profile = Path.Combine(root, "agent-host", "profile.conf");
            var dropInDirectory = Path.Combine(root, "agent-runner-review.service.d");
            Directory.CreateDirectory(dropInDirectory);
            var limits = Path.Combine(dropInDirectory, "10-limits.conf");
            File.WriteAllText(
                limits,
                """
                [Service]
                CPUQuota=200%
                CPUWeight=20
                IOWeight=20
                MemoryMax=8G
                """);
            var overrideLimits = Path.Combine(dropInDirectory, "90-local.conf");
            File.WriteAllText(
                overrideLimits,
                """
                [Service]
                CPUQuota=400%
                CPUWeight=30
                IOWeight=30
                RestartSec=20s
                """);

            var result = RunResourceGovernance(
                "--role", "review",
                "--cpu-count", "24",
                "--profile", profile,
                "--drop-in-dir", dropInDirectory,
                "--migrate-drop-ins");

            AssertScriptSucceeded(result);
            Assert.Equal(
                "CPUQuota=400%\nCPUWeight=30\nIOWeight=30\nMemoryMax=8G\n",
                result.StandardOutput.ReplaceLineEndings("\n"));
            Assert.Contains("REVIEW_CPU_QUOTA=400%", File.ReadAllText(profile));
            Assert.Contains("REVIEW_MEMORY_MAX=8G", File.ReadAllText(profile));
            Assert.False(File.Exists(limits));
            Assert.DoesNotContain("CPUQuota", File.ReadAllText(overrideLimits));
            Assert.Contains("RestartSec=20s", File.ReadAllText(overrideLimits));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableFact]
    [Trait("Category", "Guard")]
    public void Record_owned_profile_replaces_legacy_drop_in_without_adopting_its_values()
    {
        PlatformGate.RequiresPosixShell();

        var root = CreateTemporaryDirectory();
        try
        {
            var profile = Path.Combine(root, "profile.conf");
            File.WriteAllText(profile, "REVIEW_MEMORY_MAX=6G\n");
            var dropInDirectory = Path.Combine(root, "agent-runner-review.service.d");
            Directory.CreateDirectory(dropInDirectory);
            var legacy = Path.Combine(dropInDirectory, "10-limits.conf");
            File.WriteAllText(legacy, "[Service]\nCPUQuota=999%\nMemoryMax=8G\nRestartSec=20s\n");

            var result = RunResourceGovernance(
                "--role", "review", "--cpu-count", "8", "--coding-slots", "2", "--review-slots", "1",
                "--profile", profile, "--drop-in-dir", dropInDirectory, "--replace-drop-in-resources");

            AssertScriptSucceeded(result);
            Assert.Contains("MemoryMax=6G", result.StandardOutput);
            Assert.DoesNotContain("CPUQuota=999%", result.StandardOutput);
            Assert.Equal("REVIEW_MEMORY_MAX=6G\n", File.ReadAllText(profile));
            Assert.DoesNotContain("CPUQuota", File.ReadAllText(legacy));
            Assert.DoesNotContain("MemoryMax", File.ReadAllText(legacy));
            Assert.Contains("RestartSec=20s", File.ReadAllText(legacy));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Onboarding_embeds_generated_policy_in_the_managed_main_unit()
    {
        var content = File.ReadAllText(Path.Combine(RepoRoot(), "scripts", "remote-runner-onboard.sh"));

        Assert.Contains("--migrate-drop-ins", content);
        Assert.Contains("resource_policy=", content);
        Assert.Contains("$resource_policy", content);
        Assert.Contains("/etc/systemd/system/${service_name}.service", content);
    }

    /// <summary>
    /// Runs the agent-host resource policy script through a real POSIX shell.
    ///
    /// Two Windows-specific details, both handled centrally in
    /// <see cref="PosixShell"/> rather than here: the interpreter must be a full
    /// path (Git's bash is usually not on the PATH of the test host process),
    /// and every path argument must be MSYS-style, because the script enforces
    /// <c>[[ "$profile" == /* ]]</c> and a literal <c>C:\...</c> fails that guard
    /// with exit 2. The Windows form stays in the caller so its own file
    /// assertions keep working - both spellings address the same file.
    /// </summary>
    private static (int ExitCode, string StandardOutput, string StandardError) RunResourceGovernance(
        params string[] arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = PosixShell.RequirePath(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(
            PosixShell.ToShellPath(Path.Combine(RepoRoot(), "scripts", "agent-host-resource-governance.sh")));
        foreach (var argument in arguments)
            start.ArgumentList.Add(Path.IsPathRooted(argument) ? PosixShell.ToShellPath(argument) : argument);

        using var process = Process.Start(start)!;
        var standardOutput = process.StandardOutput.ReadToEnd();
        var standardError = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, standardOutput, standardError);
    }

    private static (int ExitCode, string StandardOutput, string StandardError) RunConfigPolicy(
        params string[] arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = PosixShell.RequirePath(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(
            PosixShell.ToShellPath(
                Path.Combine(RepoRoot(), "deploy", "agent-host", "agent-runner-config-policy")));
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        var standardOutput = process.StandardOutput.ReadToEnd();
        var standardError = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, standardOutput, standardError);
    }

    private static (int ExitCode, string StandardOutput, string StandardError) RunShellScript(
        string relativePath,
        params string[] arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = PosixShell.RequirePath(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(PosixShell.ToShellPath(Path.Combine(RepoRoot(), relativePath)));
        foreach (var argument in arguments)
            start.ArgumentList.Add(Path.IsPathRooted(argument) ? PosixShell.ToShellPath(argument) : argument);

        using var process = Process.Start(start)!;
        var standardOutput = process.StandardOutput.ReadToEnd();
        var standardError = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, standardOutput, standardError);
    }

    /// <summary>
    /// A bare exit-code assertion hides the script's own diagnosis; the script
    /// reports every rejection on stderr, so surface it in the failure message.
    /// </summary>
    private static void AssertScriptSucceeded(
        (int ExitCode, string StandardOutput, string StandardError) result)
        => Assert.True(
            result.ExitCode == 0,
            $"agent-host-resource-governance.sh exited {result.ExitCode}: {result.StandardError.Trim()}");

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"agent-host-resource-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static int CountOccurrences(string content, string value)
    {
        var count = 0;
        var offset = 0;
        while ((offset = content.IndexOf(value, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += value.Length;
        }

        return count;
    }

    private static string RepoRoot([CallerFilePath] string sourceFile = "")
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(sourceFile)!);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AGENTS.md")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException($"Repository root was not found above {sourceFile}.");
    }
}
