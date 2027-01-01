using Microsoft.Extensions.Time.Testing;
using AgentRunner;
using AgentStudio.ModelRouting;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class RunnerCapabilityProbeTests
{
    [Theory]
    [InlineData(true, 0, 8_000)]
    [InlineData(true, 50, 7_950)]
    [InlineData(true, 250, 7_750)]
    [InlineData(true, 7_999, 1)]
    [InlineData(true, 8_000, 0)]
    [InlineData(true, 8_001, 0)]
    [InlineData(true, 8_010, 0)]
    [InlineData(false, 50, 1_000)]
    [InlineData(false, 250, 1_000)]
    [InlineData(false, 8_001, 1_000)]
    public void Version_output_wait_uses_the_remaining_probe_time_only_for_the_first_line(
        bool firstLineOnly, long elapsedMilliseconds, int expectedMilliseconds)
    {
        Assert.Equal(expectedMilliseconds,
            RunnerCapabilityProbe.VersionOutputWaitMilliseconds(firstLineOnly, 8_000, elapsedMilliseconds));
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public void Version_probe_reports_process_timeout_even_when_the_first_line_arrives()
    {
        PlatformGate.LinuxOnly("the version command is a shell stub");
        using var directory = new TempWorkspace("version-timeout");
        var executable = Path.Combine(directory.Path, "version-probe");
        ExecutableScript.Write(executable, "#!/bin/sh\necho 'codex-cli 0.154.0'\nexec /bin/sleep 30\n");
        var diagnostics = new List<string>();

        var result = RunnerCapabilityProbe.ReadCliVersionOutput(executable, 250,
            firstStdoutLineOnly: true, log: diagnostics.Add);

        Assert.Null(result);
        Assert.Equal("CLI version probe did not exit within 250 ms.", Assert.Single(diagnostics));
    }

    [Theory]
    [InlineData(false, "read")]
    [InlineData(true, "read")]
    [InlineData(false, "namespace-denied")]
    [InlineData(false, "wrong-output")]
    public async Task Codex_read_only_sandbox_proof_is_advertised_with_the_command_result(bool legacy, string outcome)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        using var temp = new TempDirectory();
        var codex = Path.Combine(temp.Path, "codex");
        var platform = OperatingSystem.IsMacOS() ? "macos" : "linux";
        const string failure = "bwrap: loopback: Failed RTM_NEWADDR: Operation not permitted";
        ExecutableScript.Write(codex, $$"""
            #!/bin/sh
            [ "$1" = -c ] && [ "$2" = 'sandbox_mode="read-only"' ] && [ "$3" = sandbox ] || exit 64
            shift 3
            if [ "$1" = --help ]; then
                [ "$#" -eq 1 ] && [ ! -e help-read ] || exit 64
                touch help-read
                printf '%s\n' 'Commands:' '{{(legacy ? $"  {platform}    Run commands under the sandbox" : "  uninstall  Remove legacy Windows sandbox accounts")}}' '  help       Print help'
                exit 0
            fi
            {{(legacy ? $"[ \"$1\" = {platform} ] || exit 64; shift" : "")}}
            [ -e help-read ] && [ "$#" -eq 3 ] && [ "$1" = -- ] && [ "$2" = /bin/cat ] && [ "$3" = probe.txt ] || { echo 'Unexpected probe arguments' >&2; exit 64; }
            case '{{outcome}}' in
                namespace-denied)
                    printf '%s%450s%s\n%s\n' 'sandbox' '' 'startup diagnostic' '{{failure}}' >&2
                    exit 1 ;;
                wrong-output) echo 'unexpected file content' ;;
                read) exec "$2" "$3" ;;
            esac
            """);
        var options = new RunnerOptions
        {
            Role = "review", CodexCliBin = codex, ServerUrl = "http://127.0.0.1:5031",
            RunnerId = "review-a", RunnerName = "review-a", Hostname = "host-a", BackendName = "test",
            WorkDir = temp.Path, BaseBranch = "main",
        };
        var proof = await CodexReviewSandboxProbe.RunAsync(options, default);

        var capability = Assert.Single(RunnerCapabilityProbe.Advertise(options, gitPushReady: false,
            codexReviewSandbox: proof), item => item.Key == ReviewCapabilities.CodexCheckoutRead);
        var ready = outcome == "read";
        Assert.Equal(ready, proof.Ready);
        Assert.Equal(ready ? "ready" : "unavailable", capability.Status);
        Assert.Equal(outcome == "namespace-denied" ? failure : null, proof.NamespaceFailure);
        if (outcome == "namespace-denied") Assert.Contains(failure, capability.Detail);
        if (outcome == "wrong-output") Assert.Contains("unexpected file content", capability.Detail);
    }

    private static RunnerOptions CodingOptions(string root, string codex) => new()
    {
        Role = "coding", CodexCliBin = codex, ServerUrl = "http://localhost:5041",
        RunnerId = "coding-a", RunnerName = "coding-a", Hostname = "host-a", BackendName = "test",
        WorkDir = root, BaseBranch = "main",
    };

    [Theory]
    [InlineData("denied", false)]
    [InlineData("ignored", false)]
    [InlineData("written", true)]
    public async Task Coding_sandbox_proves_a_write_before_advertising_it(string result, bool ready)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        using var temp = new TempDirectory();
        var codex = Path.Combine(temp.Path, "codex");
        ExecutableScript.Write(codex, $$"""
            #!/bin/sh
            [ "$1" = -c ] && [ "$2" = 'sandbox_mode="workspace-write"' ] && [ "$3" = sandbox ] || exit 64
            [ "$4" = --help ] && exit 0
            shift 3
            [ "$2" = sandbox_workspace_write.network_access=false ] &&
            [ "$4" = sandbox_workspace_write.exclude_slash_tmp=true ] &&
            [ "$6" = sandbox_workspace_write.exclude_tmpdir_env_var=true ] && [ "$7" = -- ] || exit 65
            shift 7
            case '{{result}}' in
                denied) echo 'bwrap: No permissions to create a new namespace.' >&2; exit 1 ;;
                ignored) exit 0 ;;
                written) exec "$@" ;;
            esac
            """);
        var options = CodingOptions(temp.Path, codex);
        var proof = await CodexReviewSandboxProbe.WriteResultsAsync(options, CancellationToken.None);
        Assert.Equal(ready, proof.Ready);
        if (result == "denied") Assert.Contains("bwrap:", proof.Detail);
        var advertised = RunnerCapabilityProbe.Advertise(options, gitPushReady: true,
            codexResultsWrite: new(proof.Ready, proof.Detail));
        Assert.Equal(ready ? "ready" : "unavailable",
            Assert.Single(advertised, item => item.Key == CapabilityProtocol.CodexResultsWrite).Status);
        Assert.DoesNotContain(CapabilityProtocol.CodexResultsWrite, RunnerCapabilityProbe.CodingHostRequirements(options));
        Assert.Contains(advertised, item => item.Key == CapabilityProtocol.CodingExecutor && item.Status == "ready");
    }

    [Fact]
    public async Task Coding_write_proof_refreshes_on_startup_binary_replacement_and_the_review_interval()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        using var temp = new TempDirectory();
        var codex = Path.Combine(temp.Path, "codex");
        var clock = new FakeTimeProvider();
        var options = CodingOptions(temp.Path, codex);
        var check = new CodexResultsWriteCheck(options, _ => { });
        await check.RefreshIfDueAsync(clock, default);
        Assert.True(check.Changed());
        Assert.False(check.Current!.Ready);
        clock.Advance(TimeSpan.FromMinutes(5));
        await check.RefreshIfDueAsync(clock, default);
        Assert.False(check.Changed());
        Assert.False(check.Current!.Ready);
        ExecutableScript.Write(codex, """
            #!/bin/sh
            while [ $# -gt 0 ] && [ "$1" != -- ]; do shift; done
            [ $# -gt 0 ] || exit 0
            shift
            exec "$@"
            """);
        await check.RefreshIfDueAsync(clock, default);
        Assert.True(check.Changed());
        Assert.True(check.Current!.Ready);
        check.Revoke("bwrap: Operation not permitted");
        Assert.False(check.Current!.Ready);
        clock.Advance(TimeSpan.FromSeconds(59));
        await check.RefreshIfDueAsync(clock, default);
        Assert.True(check.Changed());
        Assert.False(check.Current!.Ready);
        await check.RefreshIfDueAsync(clock, default);
        Assert.False(check.Changed());
        clock.Advance(TimeSpan.FromSeconds(1));
        await check.RefreshIfDueAsync(clock, default);
        Assert.True(check.Changed());
        Assert.True(check.Current!.Ready);
    }

    [Theory]
    [InlineData("codex", RunWebAccess.ReadOnly, true)]
    [InlineData("codex", RunWebAccess.NoWeb, false)]
    [InlineData("claude", RunWebAccess.ReadOnly, false)]
    public void Namespace_denial_overrides_a_results_blocker_only_in_the_Codex_web_sandbox(
        string provider, string webAccess, bool hostFailure)
    {
        using var temp = new TempDirectory();
        var options = CodingOptions(temp.Path, "codex");
        var at = new FakeTimeProvider().GetUtcNow().UtcDateTime;
        var lease = new RunLeaseInfoDto("AGT-WEB", options.RunnerId, options.RunnerId, "test-host",
            Environment.ProcessId, "test", "lease-web", 1, at, at.AddMinutes(2),
            AttemptId: "attempt-web");
        var workspace = new GitWorkspace(options, lease.TaskKey, _ => { });
        const string error = "bwrap: No permissions to create a new namespace, "
            + "likely because the kernel does not allow non-privileged user namespaces.";
        var output = $$$"""
            {"type":"item.completed","item":{"type":"command_execution","exit_code":1,"aggregated_output":"{{{error}}}"}}
            {"type":"item.completed","item":{"type":"agent_message","text":"Failed to write file /tmp/results/status.md\n[[TASK_BLOCKED:results-directory-write-failure]]"}}
            """;
        var execution = RemoteTaskRunner.ClassifyDetachedResult(lease, workspace, new ProcessResult(0, output, ""),
            false, 0, new CliSelection.Selection(provider, provider, null, null, true, "test"), webAccess: webAccess).Result;

        Assert.Equal(hostFailure ? RunOutcomeKind.EnvironmentFailure : RunOutcomeKind.Blocked, execution.Outcome.Kind);
        Assert.Equal(hostFailure, execution.Decision.IsInfrastructureOutcome);
        Assert.Equal(hostFailure ? error : null, execution.Decision.RawFacts.CodexSandboxFailure);
    }

    [Fact]
    public void Allowed_warning_event_is_authenticated_provider_evidence()
    {
        const string eventLine =
            "{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"status\":\"allowed_warning\"," +
            "\"rateLimitType\":\"seven_day\",\"utilization\":0.84,\"resetsAt\":1790000000}}";

        var evidence = ProviderAccessClassifier.Classify(0, eventLine, null);

        Assert.Equal(ProviderAccessEvidenceKind.Authenticated, evidence.Kind);
        Assert.Null(evidence.LimitedUntil);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Gate_role_advertises_dedicated_claim_and_materialization_capabilities(bool hostAdapter)
    {
        var options = new RunnerOptions
        {
            ServerUrl = "http://127.0.0.1:5031",
            RunnerId = "gate-a",
            RunnerName = "gate-a",
            Hostname = "host-a",
            BackendName = "test",
            Role = "gate",
            HostAdapter = hostAdapter,
            WorkDir = Path.GetTempPath(),
            BaseBranch = "main",
        };

        var registered = RunnerCapabilityProbe.GateRegistrationCapabilities(options);
        var advertised = RunnerCapabilityProbe.Advertise(options, gitPushReady: false);
        Assert.Contains(GateCapabilities.Executor, registered);
        Assert.Contains(GateCapabilities.PostMerge, registered);
        Assert.Contains(advertised, item => item.Key == GateCapabilities.PostMerge);
        Assert.Contains(advertised, item => item.Key == GateCapabilities.Executor);
        Assert.Equal(hostAdapter, advertised.Any(item => item.Key == CapabilityProtocol.HostAgentAdapter
            && item.Identity == "gate" && item.Status == "ready"));
        Assert.Contains(advertised, item => item.Key == GateCapabilities.GitMaterialization);
        Assert.Contains(advertised, item => item.Key == GateCapabilities.BundleMaterialization);
        Assert.DoesNotContain(advertised, item => item.Key == CapabilityProtocol.ReviewExecutor);
        Assert.DoesNotContain(advertised, item => item.Key == CapabilityProtocol.CodingExecutor);
        var operatingSystemClass = OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsLinux() ? "linux"
            : OperatingSystem.IsMacOS() ? "macos" : "other";
        Assert.Contains(advertised, item => item.Key == $"platform:{operatingSystemClass}"
                                           && item.Status == "ready");
    }

    /// <summary>
    /// AGT-2981: compose-render is advertised only when the compose plugin
    /// answers, so a host with a bare docker binary never claims a render step.
    /// </summary>
    [Fact]
    public void Compose_render_is_advertised_only_when_the_compose_plugin_answers()
    {
        var available = new List<AdvertisedCapabilityDto>();
        RunnerCapabilityProbe.AddComposeRender(available, () => "2.40.3");
        var capability = Assert.Single(available);
        Assert.Equal(CapabilityProtocol.ComposeRender, capability.Key);
        Assert.Equal("toolchain", capability.Category);
        Assert.Equal("2.40.3", capability.Version);

        var missing = new List<AdvertisedCapabilityDto>();
        RunnerCapabilityProbe.AddComposeRender(missing, () => null);
        Assert.Empty(missing);
    }

    /// <summary>
    /// AGT-2987: sealed library-v1 plans require toolchain keys, and both Task
    /// Server implementations match plans against the registration set. The
    /// review registration must therefore carry every library toolchain key the
    /// probe finds, the same keys the advertisement reports.
    /// </summary>
    [Fact]
    public void Review_registration_carries_every_library_toolchain_key_the_probe_finds()
    {
        var options = new RunnerOptions
        {
            ServerUrl = "http://127.0.0.1:5031",
            RunnerId = "review-a",
            RunnerName = "review-a",
            Hostname = "host-a",
            BackendName = "test",
            Role = "review",
            WorkDir = Path.GetTempPath(),
            BaseBranch = "main",
            ClaudeCliBin = "sh",
        };

        var everything = RunnerCapabilityProbe.ReviewRegistrationCapabilities(options, onPath: _ => true);
        var dotnetOnly = RunnerCapabilityProbe.ReviewRegistrationCapabilities(
            options, onPath: tool => tool == "dotnet");

        Assert.All(ReviewLibraryStepPolicy.ToolchainRequirements,
            requirement => Assert.Contains(requirement.Key, everything));
        Assert.Contains(CapabilityProtocol.DotNet, dotnetOnly);
        Assert.DoesNotContain(CapabilityProtocol.Node, dotnetOnly);
        Assert.DoesNotContain(CapabilityProtocol.Playwright, dotnetOnly);
        Assert.Contains(CapabilityProtocol.ComposeRender,
            RunnerCapabilityProbe.ReviewRegistrationCapabilities(
                options, onPath: _ => false, composeRenderVersion: () => "2.40.3"));
        Assert.DoesNotContain(CapabilityProtocol.ComposeRender,
            RunnerCapabilityProbe.ReviewRegistrationCapabilities(
                options, onPath: _ => false, composeRenderVersion: () => null));
        // Registration and advertisement read the same probe on this host.
        var advertisedToolchains = RunnerCapabilityProbe.Advertise(options, gitPushReady: false)
            .Select(item => item.Key)
            .Intersect(ReviewLibraryStepPolicy.ToolchainRequirements.Select(requirement => requirement.Key))
            .Order(StringComparer.Ordinal);
        var registeredToolchains = RunnerCapabilityProbe.ReviewRegistrationCapabilities(options)
            .Intersect(ReviewLibraryStepPolicy.ToolchainRequirements.Select(requirement => requirement.Key))
            .Order(StringComparer.Ordinal);
        Assert.Equal(advertisedToolchains, registeredToolchains);
    }

    [Fact]
    public async Task Capability_snapshot_reports_cli_version_and_resolved_install_path()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var temp = new TempDirectory();
        var codex = Path.Combine(temp.Path, "codex");
        var claude = Path.Combine(temp.Path, "claude");
        ExecutableScript.Write(codex, "#!/bin/sh\necho 'codex-cli 0.154.0'\n");
        ExecutableScript.Write(claude, "#!/bin/sh\necho '2.1.269 (Claude Code)'\n");
        var options = new RunnerOptions
        {
            ServerUrl = "http://task-server",
            RunnerId = "runner-test",
            RunnerName = "runner-test",
            Hostname = "host-test",
            BackendName = "test",
            WorkDir = temp.Path,
            GitRemote = "https://example.invalid/repo.git",
            BaseBranch = "main",
            CliType = CliSelection.CodexCli,
            ClaudeCliBin = claude,
            CodexCliBin = codex,
        };

        var advertised = RunnerCapabilityProbe.Advertise(options, gitPushReady: true);

        var codexCapability = Assert.Single(advertised,
            item => item.Key == CapabilityProtocol.CliExecution("codex"));
        Assert.Equal("0.154.0", codexCapability.Version);
        Assert.Equal(codex, codexCapability.Identity);
        var claudeCapability = Assert.Single(advertised,
            item => item.Key == CapabilityProtocol.CliExecution("claude"));
        Assert.Equal("2.1.269", claudeCapability.Version);
        Assert.Equal(claude, claudeCapability.Identity);
    }

    [Theory]
    [InlineData(CliSelection.CodexCli, false)]
    [InlineData(CliSelection.CodexCli, true)]
    [InlineData(CliSelection.ClaudeCli, false)]
    [InlineData(CliSelection.ClaudeCli, true)]
    public void Coding_host_probes_automatic_card_models_even_with_unrelated_routes(string provider, bool economyMode)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        using var temp = new TempDirectory();
        var options = new RunnerOptions
        {
            ServerUrl = "http://127.0.0.1:5031", RunnerId = "runner-test",
            RunnerName = "runner-test", Hostname = "host-test", BackendName = "test",
            Role = "coding", WorkDir = temp.Path, BaseBranch = "main",
            ClaudeCliBin = Path.Combine(temp.Path, "claude"), CodexCliBin = Path.Combine(temp.Path, "codex"),
        };
        ExecutableScript.Write(options.ClaudeCliBin, $"#!/bin/sh\necho '{ClaudeCliRelease.Release56MinimumVersion} (Claude Code)'\n");
        ExecutableScript.Write(options.CodexCliBin, $"#!/bin/sh\necho 'codex-cli {CodexCliRelease.Gpt62MinimumVersion}'\n");
        var candidates = RunnerCapabilityProbe.ModelCandidates(options, [(provider, "review-only")]);

        var policy = new ModelRoutingPolicyRegistry();
        var card = new TaskInfo { CliType = provider, TaskType = TaskTypes.Chore, ModelExplicit = false };
        TaskInfo[] cards =
        [
            card,
            card with { Tags = ["docs"] },
            card with { TaskType = TaskTypes.Feature },
            card with { TaskType = TaskTypes.Feature, EstimatedSize = ModelRoutingPolicyRegistry.LargeEstimate },
            card with { TaskType = TaskTypes.Bug },
            card with { Title = "Prevent data loss" },
            card with { Mode = TaskModes.Research },
        ];
        foreach (var input in cards)
        {
            var pick = policy.RecommendCard(input, "", economyMode);
            Assert.Contains((provider, pick.Model), candidates);
        }
    }

    [Theory]
    [InlineData("0.155.0", false, false)]
    [InlineData("0.166.0", true, false)]
    [InlineData("0.177.0", true, false)]
    [InlineData("0.177.4", true, true)]
    public async Task Version_gated_codex_acceptance_is_advertised_and_only_probed_at_verified_cli_floor(
        string version, bool gpt6xProbeable, bool gpt63Probeable)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var temp = new TempDirectory();
        var codex = Path.Combine(temp.Path, "codex");
        ExecutableScript.Write(codex,
            $"#!/bin/sh\nif [ \"$1\" = --version ]; then echo 'codex-cli {version}'; else echo '{{\"models\":[]}}'; fi\n");
        var options = new RunnerOptions
        {
            ServerUrl = "http://127.0.0.1:5031", RunnerId = "runner-test",
            RunnerName = "runner-test", Hostname = "host-test", BackendName = "test",
            Role = "coding", WorkDir = temp.Path, BaseBranch = "main",
            CodexCliBin = codex,
            ClaudeCliBin = Path.Combine(temp.Path, "missing-claude"),
        };

        var candidates = RunnerCapabilityProbe.ModelCandidates(options,
            [(CliSelection.CodexCli, "gpt-6-sol")]);
        Assert.Contains(CodexCliRelease.Gpt62Sol, CodexCliRelease.VersionGatedModels);
        Assert.Contains(CodexCliRelease.Gpt62Astra, CodexCliRelease.VersionGatedModels);
        Assert.Contains(CodexCliRelease.Gpt63Astra, CodexCliRelease.VersionGatedModels);
        bool Probeable(string model) => model == CodexCliRelease.Gpt63Astra ? gpt63Probeable : gpt6xProbeable;
        foreach (var model in CodexCliRelease.VersionGatedModels)
            Assert.Equal(Probeable(model), candidates.Contains((CliSelection.CodexCli, model)));

        var advertised = RunnerCapabilityProbe.Advertise(options, gitPushReady: false);
        foreach (var model in CodexCliRelease.VersionGatedModels)
        {
            var capability = Assert.Single(advertised,
                item => item.Key == CapabilityProtocol.ModelAcceptance("codex", model));
            if (!Probeable(model))
            {
                Assert.Equal("unavailable", capability.Status);
                Assert.Contains("This CLI version does not offer", capability.Detail);
                Assert.Contains($"requires {CodexCliRelease.MinimumVersionForModel(model)} or newer", capability.Detail);
            }
            else Assert.Equal("unknown", capability.Status);
        }
        if (!gpt63Probeable)
            Assert.Contains("requires 0.177.1 or newer", Assert.Single(advertised, item =>
                item.Key == CapabilityProtocol.ModelAcceptance("codex", CodexCliRelease.Gpt63Astra)).Detail);
    }

    [Fact]
    public async Task Codex_catalogue_filters_configured_and_version_gated_acceptance_probes()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var temp = new TempDirectory();
        var codex = Path.Combine(temp.Path, "codex");
        ExecutableScript.Write(codex,
            """
            #!/bin/sh
            if [ "$1" = --version ]; then
                echo 'codex-cli 0.166.0'
            elif [ "$1 $2" = 'debug models' ]; then
                echo '{"models":[{"slug":"gpt-6-sol","visibility":"list"},{"slug":"gpt-5.5","visibility":"hide"}]}'
            else
                exit 1
            fi
            """);
        (string Provider, string Model)[] configured = [("codex", "gpt-5.5"), ("codex", "gpt-6-sol")];
        var options = new RunnerOptions
        {
            ServerUrl = "http://127.0.0.1:5031", RunnerId = "runner-test",
            RunnerName = "runner-test", Hostname = "host-test", BackendName = "test",
            Role = "review", WorkDir = temp.Path, BaseBranch = "main", CodexCliBin = codex,
            ClaudeCliBin = Path.Combine(temp.Path, "missing-claude"),
        };

        Assert.Equal(new[] { ("codex", "gpt-6-sol") }, RunnerCapabilityProbe.ModelCandidates(options, configured));
        Assert.Contains(("codex", "gpt-5.5"),
            RunnerCapabilityProbe.ModelCandidates(options, configured, includeUnlisted: true));
    }

    [Theory]
    [InlineData("2.1.292", false)]
    [InlineData("2.1.293-beta.1", false)]
    [InlineData("2.1.293", true)]
    public async Task Haiku55_is_probed_only_at_the_claude_cli_floor(string version, bool probeable)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var temp = new TempDirectory();
        var claude = Path.Combine(temp.Path, "claude");
        ExecutableScript.Write(claude, $"#!/bin/sh\necho '{version} (Claude Code)'\n");
        var options = new RunnerOptions
        {
            ServerUrl = "http://127.0.0.1:5031", RunnerId = "runner-test",
            RunnerName = "runner-test", Hostname = "host-test", BackendName = "test",
            Role = "coding", WorkDir = temp.Path, BaseBranch = "main",
            ClaudeCliBin = claude, CodexCliBin = Path.Combine(temp.Path, "missing-codex"),
        };
        var candidates = RunnerCapabilityProbe.ModelCandidates(options, [("claude", "claude-haiku-5.5")]);
        Assert.Equal(probeable, candidates.Contains(("claude", ClaudeCliRelease.Haiku55)));
        Assert.Contains(("claude", "claude-haiku-4-5"), candidates);
        Assert.Contains(("claude", "claude-fable-5-2"), candidates);
        Assert.Contains(("claude", "claude-sonnet-4-5"), candidates);
        Assert.Contains(("claude", "claude-opus-5"), candidates);
        var capability = Assert.Single(RunnerCapabilityProbe.Advertise(options, gitPushReady: false),
            item => item.Key == CapabilityProtocol.ModelAcceptance("claude", ClaudeCliRelease.Haiku55));
        Assert.Equal(probeable ? "unknown" : "unavailable", capability.Status);
    }

    [Theory]
    [InlineData(1, "", "HTTP 401 Missing bearer authentication", true)]
    [InlineData(1, "", "login required", true)]
    [InlineData(1, "", "ordinary product failure", false)]
    [InlineData(1, "", "rate limit exceeded; resets at 2026-09-01T18:00:00Z", false)]
    [InlineData(1, "", "ERROR codex_core::tools::router: error=apply_patch verification failed: Failed to find context 'public sealed class V1ReviewExecutorRegistry' in /home/agent/runner-work/PROJ-002/worktrees/AGT-2694/backend/Features/Runner/V1ReviewPlaneEndpoints.cs", false)]
    [InlineData(0, "", "HTTP 401 in historical output", false)]
    public void Provider_authentication_failure_requires_a_nonzero_typed_signal(
        int exitCode,
        string stdout,
        string stderr,
        bool expected)
        => Assert.Equal(
            expected,
            RunnerCapabilityProbe.IsProviderAuthenticationFailure(
                new ProcessResult(exitCode, stdout, stderr)));

    [Theory]
    [InlineData("Selected model is at capacity. Please try a different model.")]
    [InlineData("The model is at capacity right now.")]
    public void Provider_capacity_is_transient_without_a_provider_hold(string message)
    {
        var observedAt = new DateTimeOffset(2026, 8, 31, 6, 45, 42, TimeSpan.Zero);

        var evidence = ProviderAccessClassifier.Classify(
            1,
            stdout: null,
            stderr: message,
            observedAt: observedAt);

        Assert.Equal(ProviderAccessEvidenceKind.ModelCapacity, evidence.Kind);
        Assert.Null(evidence.LimitedUntil);
        Assert.False(evidence.ResetTimeReported);
        Assert.False(RunnerCapabilityProbe.IsProviderAuthenticationFailure(
            new ProcessResult(1, "", message)));
    }

    [Theory]
    [InlineData("Selected model is at capacity.\nRetry failed: too many requests (HTTP 429).")]
    [InlineData("Retry failed: too many requests (HTTP 429).\nSelected model is at capacity.")]
    public void November_capacity_fixture_is_model_scoped_in_either_line_order(string output)
    {
        // Synthetic fixture: the 2 November 2026 raw run log is absent from the job folder.
        var evidence = ProviderAccessClassifier.ClassifyRun(1, null, output);
        Assert.Equal(ProviderAccessEvidenceKind.ModelCapacity, evidence.Kind);
        Assert.Null(evidence.LimitedUntil);
        Assert.Null(AgentStudio.Runner.ProviderLimitDetector.Detect("codex", [output],
            new DateTime(2026, 11, 2, 15, 37, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void Capacity_with_explicit_quota_reset_is_account_rate_limit()
    {
        var evidence = ProviderAccessClassifier.ClassifyRun(1, null,
            "Selected model is at capacity.\nHTTP 429: usage limit; resets at 2026-11-02T16:00:00Z.");
        Assert.Equal(ProviderAccessEvidenceKind.RateLimited, evidence.Kind);
        Assert.True(evidence.ResetTimeReported);
    }

    [Fact]
    public void Capacity_uses_provider_retry_hint_without_a_provider_limit()
    {
        var now = new DateTimeOffset(2026, 11, 2, 15, 37, 0, TimeSpan.Zero);
        var evidence = ProviderAccessClassifier.ClassifyRun(1, null,
            "Selected model is at capacity. Retry after 20 minutes. HTTP 429 too many requests.",
            observedAt: now);
        Assert.Equal(ProviderAccessEvidenceKind.ModelCapacity, evidence.Kind);
        Assert.Equal(now.AddMinutes(20), evidence.LimitedUntil);
    }

    [Fact]
    public void Unsupported_provider_parameter_is_not_authentication_or_transient_access_failure()
    {
        const string frame = """
            {"type":"turn.failed","error":{"type":"error","error":{"type":"invalid_request_error","code":"unsupported_parameter","message":"The access_programs parameter is not enabled for this organization.","param":"access_programs.cyber"},"status":400}}
            """;

        var evidence = ProviderAccessClassifier.Classify(1, frame, null);

        Assert.Equal(ProviderAccessEvidenceKind.RequestRejected, evidence.Kind);
        Assert.False(RunnerCapabilityProbe.IsProviderAuthenticationFailure(
            new ProcessResult(1, frame, "")));
    }

    [Fact]
    public void Multi_frame_codex_refusal_is_request_rejected_without_provider_auth_mutation_signal()
    {
        const string frames = """
            {"type":"error","message":"{ \"type\": \"error\", \"error\": { \"type\": \"invalid_request_error\", \"code\": \"unsupported_parameter\", \"message\": \"The access_programs parameter is not enabled for this organization.\", \"param\": \"access_programs.cyber\" }, \"status\": 400 }"}
            {"type":"turn.failed","error":{"type":"error","error":{"type":"invalid_request_error","code":"unsupported_parameter","message":"The access_programs parameter is not enabled for this organization.","param":"access_programs.cyber"},"status":400}}
            """;

        var evidence = ProviderAccessClassifier.Classify(1, frames, null);

        Assert.Equal(ProviderAccessEvidenceKind.RequestRejected, evidence.Kind);
    }

    [Fact]
    public void Failed_run_does_not_treat_tool_output_as_provider_access_evidence()
    {
        const string stdout = """
            {"type":"item.completed","item":{"type":"command_execution","aggregated_output":"401 Unauthorized; not logged in; usage limit"}}
            {"type":"turn.failed","error":{"message":"The agent stopped after a tool failure."}}
            """;

        var evidence = ProviderAccessClassifier.ClassifyRun(1, stdout, null);

        Assert.Equal(ProviderAccessEvidenceKind.IndeterminateFailure, evidence.Kind);
    }

    [Theory]
    [InlineData("401 Unauthorized", ProviderAccessEvidenceKind.AuthenticationFailure)]
    [InlineData("not logged in", ProviderAccessEvidenceKind.AuthenticationFailure)]
    [InlineData("access token expired", ProviderAccessEvidenceKind.AuthenticationFailure)]
    [InlineData("usage limit reached", ProviderAccessEvidenceKind.RateLimited)]
    [InlineData("selected model is at capacity", ProviderAccessEvidenceKind.ModelCapacity)]
    public void Run_stderr_retains_provider_failure_classification(
        string stderr,
        ProviderAccessEvidenceKind expected)
        => Assert.Equal(expected, ProviderAccessClassifier.ClassifyRun(1, null, stderr).Kind);

    [Theory]
    [InlineData("/usr/local/bin/codex", "codex")]
    [InlineData("claude.exe", "claude")]
    public void Provider_identity_is_stable_across_binary_paths(string binary, string expected)
        => Assert.Equal(expected, RunnerCapabilityProbe.Provider(binary));

    [Theory]
    [InlineData(
        "remote: refusing to allow a Personal Access Token to create or update workflow `.github/workflows/release.yml` without `workflow` scope",
        true)]
    [InlineData(
        "remote: GitHub App is not permitted to update workflow file .github/workflows/release.yml without Workflows permission",
        true)]
    [InlineData("remote: permission denied to refs/heads/runner/test", false)]
    [InlineData("fatal: Authentication failed for https://github.com/example/repo.git", false)]
    public void Workflow_scope_failure_requires_a_workflow_specific_rejection(
        string error,
        bool expected)
        => Assert.Equal(expected, GitPushProbe.IsWorkflowScopeFailure(error));

    [Fact]
    public void Workflow_scope_failure_ignores_successful_historical_output()
        => Assert.False(GitPushProbe.IsWorkflowScopeFailure(new ProcessResult(
            0,
            "previous warning mentioned .github/workflows and workflow scope",
            "")));

    [Fact]
    public void Capability_advertisement_reports_workflow_scope_without_making_it_a_claim_requirement()
    {
        var options = new RunnerOptions
        {
            ServerUrl = "http://task-server",
            RunnerId = "runner-test",
            RunnerName = "runner-test",
            Hostname = "test-host",
            BackendName = "test",
            GitRemote = "https://github.com/example/repo.git",
            WorkDir = Path.GetTempPath(),
            BaseBranch = "main",
            ClaudeCliBin = "codex",
        };

        var advertised = RunnerCapabilityProbe.Advertise(
            options,
            gitPushReady: true,
            gitWorkflowPushReady: false,
            gitDetail: "workflow scope missing");

        Assert.Equal(
            "ready",
            Assert.Single(advertised, item => item.Key == CapabilityProtocol.GitPush).Status);
        var workflow = Assert.Single(
            advertised,
            item => item.Key == CapabilityProtocol.GitWorkflowPush);
        Assert.Equal(GitPushProbe.ReadyNoWorkflowScope, workflow.Status);
        Assert.Equal("workflow scope missing", workflow.Detail);
        Assert.DoesNotContain(
            CapabilityProtocol.GitWorkflowPush,
            RunnerCapabilityProbe.CodingRequirements(options));
        Assert.DoesNotContain(
            CapabilityProtocol.GitPush,
            RunnerCapabilityProbe.CodingRequirements(options));
    }

    [Fact]
    public async Task Capability_advertisement_reports_each_executable_card_cli_independently()
    {
        using var temp = new TempDirectory();
        var claude = Path.Combine(temp.Path, "claude");
        var codex = Path.Combine(temp.Path, "codex");
        await File.WriteAllTextAsync(claude, "");
        await File.WriteAllTextAsync(codex, "");
        var options = new RunnerOptions
        {
            ServerUrl = "http://task-server",
            RunnerId = "runner-test",
            RunnerName = "runner-test",
            Hostname = "test-host",
            BackendName = "test",
            GitRemote = "https://github.com/example/repo.git",
            WorkDir = temp.Path,
            BaseBranch = "main",
            CliType = CliSelection.CodexCli,
            ClaudeCliBin = claude,
            CodexCliBin = codex,
        };
        var probe = new ProviderAuthProbe(
            (binary, _, _) => Task.FromResult(
                Path.GetFileName(binary) == "claude"
                    ? new ProcessResult(1, "", "Not logged in")
                    : new ProcessResult(0, "Logged in", "")),
            File.Exists);
        await probe.RefreshAsync(claude, CancellationToken.None);
        await probe.RefreshAsync(claude, CancellationToken.None);
        await probe.RefreshAsync(codex, CancellationToken.None);

        var advertised = RunnerCapabilityProbe.Advertise(
            options,
            gitPushReady: true,
            providerAuth: probe);

        Assert.Equal(
            "ready",
            Assert.Single(
                advertised,
                item => item.Key == CapabilityProtocol.CliExecution("claude")).Status);
        Assert.Equal(
            "ready",
            Assert.Single(
                advertised,
                item => item.Key == CapabilityProtocol.CliExecution("codex")).Status);
        Assert.Equal(
            ProviderAuthProbe.Unavailable,
            Assert.Single(
                advertised,
                item => item.Key == CapabilityProtocol.ProviderAuthentication("claude")).Status);
        Assert.Equal(
            ProviderAuthProbe.Ready,
            Assert.Single(
                advertised,
                item => item.Key == CapabilityProtocol.ProviderAuthentication("codex")).Status);
    }

    [Theory]
    [InlineData(true, ProviderAuthProbe.Ready)]
    [InlineData(false, ProviderAuthProbe.Unavailable)]
    public async Task Claude_setup_token_environment_drives_provider_auth_advertisement(
        bool tokenProvisioned,
        string expectedStatus)
    {
        using var temp = new TempDirectory();
        var claude = Path.Combine(temp.Path, "claude");
        await File.WriteAllTextAsync(claude, "");
        using var environment = new EnvironmentVariableScope(
            ProviderAuthEnvironment.ClaudeCodeOAuthToken,
            tokenProvisioned ? "dummy-claude-setup-token-for-unit-test" : null);
        var options = new RunnerOptions
        {
            ServerUrl = "http://task-server",
            RunnerId = "runner-test",
            RunnerName = "runner-test",
            Hostname = "test-host",
            BackendName = "test",
            GitRemote = "https://github.com/example/repo.git",
            WorkDir = temp.Path,
            BaseBranch = "main",
            ClaudeCliBin = claude,
        };
        var probe = new ProviderAuthProbe(
            (_, _, _) => Task.FromResult(
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(
                    ProviderAuthEnvironment.ClaudeCodeOAuthToken))
                    ? new ProcessResult(1, "", "Not logged in")
                    : new ProcessResult(0, "Authenticated", "")),
            File.Exists);
        await probe.RefreshAsync(claude, CancellationToken.None);
        if (!tokenProvisioned)
            await probe.RefreshAsync(claude, CancellationToken.None);

        var advertised = RunnerCapabilityProbe.Advertise(
            options,
            gitPushReady: true,
            providerAuth: probe);

        Assert.Equal(
            expectedStatus,
            Assert.Single(
                advertised,
                item => item.Key == CapabilityProtocol.ProviderAuthentication("claude")).Status);
    }

    [Fact]
    public void Car_engine_is_the_only_advertised_execution_capability()
    {
        var options = new RunnerOptions
        {
            ServerUrl = "http://task-server",
            RunnerId = "runner-test",
            RunnerName = "runner-test",
            Hostname = "test-host",
            BackendName = "test",
            GitRemote = "https://github.com/example/repo.git",
            WorkDir = Path.GetTempPath(),
            BaseBranch = "main",
            ClaudeCliBin = "codex",
        };

        var capabilities = RunnerCapabilityProbe.Advertise(options, gitPushReady: true);
        Assert.Equal("ready", Assert.Single(capabilities, item => item.Key == "exec-engine:car").Status);
        Assert.DoesNotContain(
            capabilities,
            item => item.Key.StartsWith("exec-engine:", StringComparison.Ordinal)
                    && item.Key != "exec-engine:car");
    }

    [Fact]
    public void Missing_secondary_cli_is_advertised_as_unavailable()
    {
        var options = new RunnerOptions
        {
            ServerUrl = "http://task-server",
            RunnerId = "runner-test",
            RunnerName = "runner-test",
            Hostname = "test-host",
            BackendName = "test",
            GitRemote = "https://github.com/example/repo.git",
            WorkDir = Path.GetTempPath(),
            BaseBranch = "main",
            ClaudeCliBin = "/bin/sh",
            CodexCliBin = Path.Combine(
                Path.GetTempPath(),
                $"missing-codex-{Guid.NewGuid():N}"),
        };

        var advertised = RunnerCapabilityProbe.Advertise(options, gitPushReady: true);

        Assert.Equal(
            ProviderAuthProbe.Unavailable,
            Assert.Single(
                advertised,
                item => item.Key == CapabilityProtocol.CliExecution("codex")).Status);
    }

    [Fact]
    public void Connectivity_outage_is_an_unavailable_capability_with_route_context()
    {
        var options = new RunnerOptions
        {
            ServerUrl = "http://127.0.0.1:15031",
            RunnerId = "runner-test",
            RunnerName = "runner-test",
            Hostname = "test-host",
            BackendName = "test",
            WorkDir = Path.GetTempPath(),
            BaseBranch = "main",
            ClaudeCliBin = "/bin/sh",
        };
        var failureAt = new DateTime(2026, 8, 1, 15, 30, 0, DateTimeKind.Utc);

        var advertised = RunnerCapabilityProbe.Advertise(
            options,
            gitPushReady: true,
            connectivity: new TaskServerConnectivitySnapshot(
                TaskServerConnectivityStates.Unreachable,
                failureAt.AddMinutes(5),
                failureAt,
                11,
                failureAt.AddMinutes(5),
                "connection refused",
                null));

        var route = Assert.Single(
            advertised,
            capability => capability.Key == CapabilityProtocol.TaskServerConnectivity);
        Assert.Equal("unavailable", route.Status);
        Assert.Equal("127.0.0.1:15031", route.Identity);
        Assert.Contains("11 consecutive request failures", route.Detail);
    }

    [Theory]
    [InlineData(1, 120, "ready")]
    [InlineData(2, 120, "ready")]
    [InlineData(3, 59, "ready")]
    [InlineData(3, 60, "unavailable")]
    public void Connectivity_requires_three_failures_and_a_minute(int failures, int seconds, string expected)
    {
        var options = new RunnerOptions
        {
            ServerUrl = "http://127.0.0.1:15031", RunnerId = "runner-test",
            RunnerName = "runner-test", Hostname = "test-host", BackendName = "test",
            WorkDir = Path.GetTempPath(), BaseBranch = "main", ClaudeCliBin = "/bin/sh",
        };
        var first = new DateTime(2026, 8, 1, 15, 30, 0, DateTimeKind.Utc);
        var monitor = new TaskServerConnectivityMonitor(_ => { });
        for (var index = 0; index < failures; index++)
            monitor.RecordFailure(first.AddSeconds(index == 0 ? 0 : index == failures - 1 ? seconds : index),
                "POST /api/runner/claim", new HttpRequestException("origin timeout", null,
                    (System.Net.HttpStatusCode)524), TimeSpan.Zero, 0);
        var route = Assert.Single(RunnerCapabilityProbe.Advertise(options, true,
            connectivity: monitor.Snapshot), item => item.Key == CapabilityProtocol.TaskServerConnectivity);
        Assert.Equal(expected, route.Status);
        Assert.Contains($"{failures} consecutive request failures", route.Detail);
        Assert.Equal(first, route.Since);
        Assert.Equal(524, route.HttpStatus);
        Assert.Equal("POST /api/runner/claim", route.Request);
        var roundTrip = System.Text.Json.JsonSerializer.Deserialize<AdvertisedCapabilityDto>(
            System.Text.Json.JsonSerializer.Serialize(route))!;
        Assert.Equal((route.Since, route.HttpStatus, route.Request),
            (roundTrip.Since, roundTrip.HttpStatus, roundTrip.Request));

        monitor.RecordSuccess(first.AddSeconds(seconds + 1), "POST /api/runner/claim");
        var recovered = Assert.Single(RunnerCapabilityProbe.Advertise(options, true,
            connectivity: monitor.Snapshot), item => item.Key == CapabilityProtocol.TaskServerConnectivity);
        Assert.Equal("ready", recovered.Status);
        Assert.Null(recovered.Since);
        Assert.Null(recovered.HttpStatus);
        Assert.Null(recovered.Request);
    }

    [Fact]
    public void Salvage_gate_adds_the_token_scope_fix_for_a_real_workflow_rejection()
    {
        var rejection = new InvalidOperationException(
            "remote: refusing to allow a Personal Access Token to update workflow " +
            ".github/workflows/release.yml without workflow scope");
        var exception = new WorktreeSalvageException(
            "/runner/worktrees/AGT-2347",
            "runner/host/AGT-2347",
            rejection,
            localCommitSha: "abc123",
            remoteCommitSha: "def456");

        var gate = RemoteTaskRunner.BuildUnsecuredWorktreeGate("runner-host", exception);

        Assert.Contains("host=runner-host", gate);
        Assert.Contains("worktree=/runner/worktrees/AGT-2347", gate);
        Assert.Contains("branch=runner/host/AGT-2347", gate);
        Assert.Contains("expected contents-only scope", gate);
        Assert.Contains("mark the card changing-ci", gate);
        Assert.Contains("human review the retained attempt", gate);
        Assert.Contains(GitPushProbe.TokenRequirementsPath, gate);
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"runner-capability-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch { /* best effort */ }
        }
    }

    private sealed class EnvironmentVariableScope : IDisposable
    {
        private readonly string _name;
        private readonly string? _original;

        public EnvironmentVariableScope(string name, string? value)
        {
            _name = name;
            _original = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _original);
    }
}
