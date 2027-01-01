using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Contracts.RunnerWire;

namespace AgentRunner;

internal static class RunnerCapabilityProbe
{
    public static async Task RefreshDueCanariesAsync(
        RunnerOptions options, TaskServerClient client, Action<string> log, CancellationToken ct)
        => await RefreshPermittedProvidersAsync(
            CodingCliBinaries(options).Select(item => item.Binary),
            client.ReserveProviderCanaryAsync, ProviderAuthProbe.Shared, log, ct);

    internal static async Task RefreshPermittedProvidersAsync(
        IEnumerable<string> binaries,
        Func<string, CancellationToken, Task<ProviderCanaryPermitDto>> reserve,
        ProviderAuthProbe probe,
        Action<string> log,
        CancellationToken ct)
    {
        foreach (var binary in binaries.Distinct(StringComparer.Ordinal))
        {
            var provider = Provider(binary);
            ProviderCanaryPermitDto permit;
            try { permit = await reserve(provider, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                log($"provider canary permit unavailable provider={provider}: {exception.Message}");
                continue;
            }
            if (!permit.Allowed || permit.Reason is not ("canary" or "no-hold")) continue;
            var status = await probe.RefreshAsync(binary, ct);
            log($"provider auth probe completed provider={provider} outcome={status.Outcome}");
        }
    }

    internal static IReadOnlyList<(string Provider, string Model)> ModelCandidates(
        RunnerOptions options,
        IReadOnlyList<(string Provider, string Model)>? configured = null,
        bool includeUnlisted = false)
        => ModelCandidates(options, InspectCli(options.ClaudeCliBin), InspectCli(options.CodexCliBin),
            configured, includeUnlisted)
            .Concat(AgyInstallation(options) is null ? [] :
                GeminiCandidates(configured ?? RunnerModelAcceptanceProbe.Shared.ConfiguredModels)
                    .Select(model => (CliSelection.GeminiCli, model)))
            .ToArray();

    private static string[] GeminiCandidates(IReadOnlyList<(string Provider, string Model)> routes)
        => routes.Where(route => route.Provider == CliSelection.GeminiCli
                && route.Model.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                && RunnerModelAcceptanceProbe.IsProbeableModelId(route.Model))
            .Select(route => route.Model).Distinct().ToArray();

    private static IReadOnlyList<(string Provider, string Model)> ModelCandidates(
        RunnerOptions options, CliInstallation? claude, CliInstallation? codex,
        IReadOnlyList<(string Provider, string Model)>? configured = null, bool includeUnlisted = false)
    {
        // The server supplies routed models, including pending review plans.
        // Only a host without configured routes needs the built-in catalogue.
        var providers = CodingCliBinaries(options).Select(item => item.CliType).ToHashSet(StringComparer.Ordinal);
        var routed = (configured ?? RunnerModelAcceptanceProbe.Shared.ConfiguredModels)
                .Where(route => providers.Contains(route.Provider)
                    && RunnerModelAcceptanceProbe.IsProbeableModelId(route.Model))
            .Select(route => (route.Provider, Model: route.Provider == CliSelection.ClaudeCli
                && ClaudeCliRelease.MinimumVersionForModel(route.Model) is not null
                    ? ExecutionModelIdentity.Normalize(route.Model) : route.Model))
            .Distinct()
            .ToArray();
        var baseline = routed.Length > 0 ? routed : BuiltInModelCandidates(options);
        // Probe declared siblings and policy equivalents before a rejection.
        // A server-supplied primary list otherwise hides the built-in routes.
        var fallbackCandidates = options.Role == "coding" ? baseline.SelectMany(route => route switch
        {
            (CliSelection.CodexCli, CodexRoutingPolicy.StandardModel or CodexRoutingPolicy.StrongModel
                or "gpt-6-sol" or "gpt-6.1-sol" or "gpt-5.6-sol") => new[]
            {
                (CliSelection.ClaudeCli, "claude-sonnet-5"),
                (CliSelection.ClaudeCli, "claude-opus-5"),
            },
            _ => Array.Empty<(string, string)>(),
        }).Where(route => providers.Contains(route.Item1))
            : Enumerable.Empty<(string, string)>();
        baseline = baseline.Concat(fallbackCandidates).Distinct().ToArray();
        if (claude is not null)
            baseline = baseline.Concat([(CliSelection.ClaudeCli, "claude-haiku-4-5"),
                (CliSelection.ClaudeCli, "claude-fable-5-2")]).Distinct().ToArray();
        if (claude is not null && options.Role == "coding")
            baseline = baseline.Concat([(CliSelection.ClaudeCli, "claude-sonnet-4-5"),
                (CliSelection.ClaudeCli, "claude-opus-5")]).Distinct().ToArray();
        // Include the version-gated models in cached host probes before routing
        // switches to them. Old CLIs cannot serve them, so skip the paid calls.
        var catalogue = codex is null ? null : CodexModels(codex);
        if (configured is null && codex is not null && catalogue is not null)
            RunnerModelAcceptanceProbe.Shared.NoteCatalogueRefresh(
                CliSelection.CodexCli, $"{codex.Version}:{string.Join(',', catalogue.Order(StringComparer.Ordinal))}");
        if (configured is null && claude is not null)
            RunnerModelAcceptanceProbe.Shared.NoteCatalogueRefresh(CliSelection.ClaudeCli, claude.Version);
        var offeredCodex = CodexCliRelease.VersionGatedModels
            .Where(model => codex is not null && CodexCliRelease.Offers(model, codex.Version))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var offeredClaude = ClaudeCliRelease.VersionGatedModels
            .Where(model => ClaudeCliRelease.Offers(model, claude?.Version))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return baseline.Where(route => route.Provider != CliSelection.CodexCli
                || CodexCliRelease.MinimumVersionForModel(route.Model) is null || offeredCodex.Contains(route.Model))
            .Where(route => route.Provider != CliSelection.ClaudeCli
                || ClaudeCliRelease.MinimumVersionForModel(route.Model) is null || offeredClaude.Contains(route.Model))
            .Concat(ClaudeCliRelease.VersionGatedModels.Where(offeredClaude.Contains)
                .Select(model => (CliSelection.ClaudeCli, model)))
            .Concat(CodexCliRelease.VersionGatedModels.Where(offeredCodex.Contains)
                .Select(model => (CliSelection.CodexCli, model)))
            .Where(route => includeUnlisted || route.Item1 != CliSelection.CodexCli || catalogue is null
                || catalogue.Contains(route.Item2, StringComparer.OrdinalIgnoreCase))
            .Distinct().ToArray();
    }

    private static IReadOnlyList<(string Provider, string Model)> BuiltInModelCandidates(
        RunnerOptions options)
        => CodingCliBinaries(options).SelectMany(item =>
        {
            if (item.CliType == CliSelection.CodexCli)
            {
                string[] routes = [CodexRoutingPolicy.StandardModel, CodexRoutingPolicy.StrongModel,
                    "gpt-6-sol", CodexCliRelease.Gpt61Sol, "gpt-5.6-sol",
                    "gpt-5.5", "gpt-6-luna", "gpt-5.6-terra", "gpt-5.6-luna",
                    "gpt-6-astra"];
                return routes.Select(model => (item.CliType, model));
            }
            return new[] { "claude-opus-5", "claude-sonnet-5", "claude-fable-5-2", "claude-fable-5-1", "claude-sonnet-4-6",
                    "claude-sonnet-4-5", "claude-opus-4-8", "claude-opus-4-7",
                    "claude-opus-4-6", "claude-opus-4-5", "claude-haiku-4-5" }
                .Select(model => (item.CliType, model));
        }).Distinct().ToArray();
    public static IReadOnlyList<AdvertisedCapabilityDto> Advertise(
        RunnerOptions options,
        bool gitPushReady,
        bool gitWorkflowPushReady = true,
        string? gitDetail = null,
        ProviderAuthProbe? providerAuth = null,
        TaskServerConnectivitySnapshot? connectivity = null,
        ReviewRepositoryReadProbe? repositoryRead = null,
        TimeProvider? clock = null,
        string? hostBootId = null,
        CodexReviewSandboxProbe? codexReviewSandbox = null,
        string? repositoryAccessRefusal = null,
        Func<string>? postMergeEnvelope = null,
        string? postMergeEnvelopeRefusal = null,
        string? postMergeAdmissionRefusal = null,
        CodexResultsWriteProbe? codexResultsWrite = null)
    {
        var list = new List<AdvertisedCapabilityDto>
        {
            Capability(
                options.Role == "review"
                    ? CapabilityProtocol.ReviewExecutor
                    : options.Role == "gate" ? GateCapabilities.Executor : CapabilityProtocol.CodingExecutor,
                "executor",
                typeof(RunnerCapabilityProbe).Assembly.GetName().Version?.ToString(),
                options.Role),
            new(TeamMemberLeaseProtocol.RoutedExecutor, "executor"),
            new(TeamMemberLeaseProtocol.CardPlanningExecutor, "executor"),
            Capability(CapabilityProtocol.GitFetch, "source", ToolVersion("git"), "git",
                (options.Role == "gate" || options.IsWorkstation) && !OnPath("git")
                    ? "unavailable" : "ready"),
            Capability(CapabilityProtocol.RepositoryAccess, "source", null, options.GitRemote ?? "server-routed"),
            Capability(CapabilityProtocol.Disk, "foundation", null, Path.GetPathRoot(options.WorkDir)),
            Capability(
                CapabilityProtocol.TaskServerConnectivity,
                "foundation",
                null,
                new Uri(options.ServerUrl).Authority,
                ConnectivityUnavailable(connectivity) ? "unavailable" : "ready",
                ConnectivityDetail(connectivity)) with
                {
                    Since = connectivity?.FailureStartedAt,
                    HttpStatus = connectivity?.HttpStatus,
                    Request = connectivity?.Request,
                },
            Capability($"platform:{Platform()}", "platform", RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString()),
            Capability($"platform:{PlatformClass()}", "platform", RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString()),
        };
        if (options.Role == "coding" && !string.IsNullOrEmpty(options.AuthToken) && ProviderFederationHost.IsAvailable())
            list.Add(new(ModelProviderAuthentication.Capability, "executor"));
        if (options.Role is "coding" or "review")
            list.Add(Capability(CapabilityProtocol.RepositoryCredentialAccess, "source", null, "GitHub App",
                repositoryAccessRefusal is null ? "ready" : "unavailable", repositoryAccessRefusal));
        var agy = AgyInstallation(options);
        if (OperatingSystem.IsLinux() && (options.Role is "coding" or "review")
            && File.Exists("/etc/agent-host/agy-release.json"))
        {
            const string pinnedPath = "/usr/local/bin/agy";
            var pinned = agy?.Path == pinnedPath ? agy : InspectCli(pinnedPath, agy: true);
            list.Add(Capability(CapabilityProtocol.HostAgyInstallation, "toolchain", pinned?.Version,
                pinnedPath, pinned is null ? "unavailable" : "ready"));
        }
        if (agy is not null)
        {
            list.Add(Capability(CapabilityProtocol.CliExecution(CliSelection.GeminiCli),
                "cli-execution", agy.Version, agy.Path));
            foreach (var capability in RunnerModelAcceptanceProbe.Shared.Snapshot(
                         CliSelection.GeminiCli, GeminiCandidates(RunnerModelAcceptanceProbe.Shared.ConfiguredModels)))
                list.Add(capability);
        }
        if (OperatingSystem.IsWindows())
        {
            AddToolchain(list, "toolchain:msbuild", "msbuild");
            AddToolchain(list, "toolchain:vswhere", "vswhere");
            AddToolchain(list, "toolchain:pwsh", "pwsh");
            AddToolchain(list, "toolchain:powershell", "powershell");
        }
        if (options.IsWorkstation)
        {
            list.Add(Capability("host-class:workstation", "host-class", null, options.Hostname));
            foreach (var root in options.WorkstationRepositoryRoots)
                list.Add(Capability(root.CapabilityKey, "local-repository", null, root.Name,
                    WorkstationProfile.RootAvailable(root) ? "ready" : "unavailable"));
            foreach (var tool in options.WorkstationRequiredTools)
            {
                if (list.Any(capability => capability.Key == $"toolchain:{tool}")) continue;
                list.Add(Capability($"toolchain:{tool}", "toolchain", ToolVersion(tool), tool,
                    OnPath(tool) ? "ready" : "unavailable"));
            }
            if (options.WorkstationPreview is { } preview)
                list.Add(Capability(preview.CapabilityKey, "preview", null,
                    preview.Origin.GetLeftPart(UriPartial.Authority),
                    detail: $"reachableFrom={preview.Reachability}; maxLifetimeSeconds={preview.MaxLifetimeSeconds}"));
        }
        if (options.Role == "coding")
        {
            if (codexResultsWrite is not null)
                list.Add(Capability(CapabilityProtocol.CodexResultsWrite, "coding", null, options.CodexCliBin,
                    codexResultsWrite.Ready ? "ready" : "unavailable", codexResultsWrite.Detail));
            // AGT-4760: the detail names the test envelope this daemon's post-merge commands get.
            // A plan refusal keeps placement open so the daemon can recheck a changed tip.
            // A daemon with no usable boundary at startup skips discovery entirely.
            var planRefusal = options.CheckContainer?.PlanRefusal;
            var kind = options.CheckContainer is null ? null : planRefusal is null ? "container" : "unavailable";
            var reason = planRefusal ?? postMergeAdmissionRefusal;
            list.Add(Capability(CapabilityProtocol.CodingPostMerge, "executor", null, null,
                postMergeEnvelopeRefusal is not null ? "unavailable" : options.PostMergeEnabled ? "ready" : "disabled",
                postMergeEnvelopeRefusal
                ?? (options.PostMergeEnabled
                    ? PostMergeEnvironmentFaultPolicy.CapabilityDetailPrefix
                        + (kind ?? (postMergeEnvelope ?? PostMergeEnvelopeProbe.TestEnvelopeKind)())
                        + (reason is null ? ""
                            : PostMergeEnvironmentFaultPolicy.CapabilityDetailSeparator + reason)
                    : postMergeAdmissionRefusal)));
            // The advertised status is the only lever that keeps a card away from
            // a host whose provider login is gone: the task server admits a claim
            // only while every required capability reads exactly "ready"
            // (task-server/TaskServerCapabilityStore.cs:506). Reporting mere PATH
            // presence as "ready" is what burns cards after an expired token, so
            // this asks the CLI itself - see docs/operations/token-refresh-ohne-tunnel.md.
            AddCodingCliCapabilities(
                list,
                options,
                providerAuth ?? ProviderAuthProbe.Shared);
            list.Add(Capability(
                CapabilityProtocol.GitPush,
                "source",
                ToolVersion("git"),
                options.GitPushRemote ?? options.GitRemote ?? "server-routed",
                gitPushReady ? "ready" : "unavailable",
                gitDetail));
            list.Add(Capability(
                CapabilityProtocol.GitWorkflowPush,
                "source",
                ToolVersion("git"),
                options.GitPushRemote ?? options.GitRemote ?? "server-routed",
                !gitPushReady
                    ? "unavailable"
                    : gitWorkflowPushReady
                        ? GitPushProbe.Ready
                        : GitPushProbe.ReadyNoWorkflowScope,
                gitDetail));
            list.Add(Capability(
                "exec-engine:car",
                "executor",
                typeof(CodingAgentRunner.CliRunner).Assembly.GetName().Version?.ToString(),
                "car"));
        }
        else if (options.Role == "review")
        {
            AddCodingCliCapabilities(
                list,
                options,
                providerAuth ?? ProviderAuthProbe.Shared);
            list.Add(Capability(CapabilityProtocol.Vision, "review", null, "remote-review"));
            if (codexReviewSandbox is not null)
                list.Add(Capability(ReviewCapabilities.CodexCheckoutRead, "review", null,
                    options.CodexCliBin, codexReviewSandbox.Ready ? "ready" : "unavailable", codexReviewSandbox.Detail));
            list.Add(Capability(ReviewCapabilities.SemanticReview, "review", null, "remote-review"));
            list.Add(Capability(ReviewCapabilities.GitMaterialization, "review", ToolVersion("git"), "git"));
            list.Add(Capability(ReviewCapabilities.SourceBundleMaterialization, "review", null, "artifact"));
            list.Add(Capability(ReviewCapabilities.BaselineComparison, "review", null, "merge-base"));
            list.Add(Capability(ReviewCapabilities.DependencyPreparation, "review", null, "build-profile"));
            list.Add(Capability(ReviewCapabilities.LibraryStepV1, "review", "1", "review-library"));
            list.Add(Capability(ReviewCapabilities.ToolStepDependencies, "review", null, "tool-step-scheduler"));
            // AGT-3077: the status is the last credentialed ls-remote, not the
            // presence of a line in the credentials file.
            foreach (var (key, proof) in (repositoryRead ?? ReviewRepositoryReadProbe.Shared).Proofs
                         .OrderBy(item => item.Key, StringComparer.Ordinal))
                list.Add(Capability(key, "source", null, "review-git-credentials", proof.Status, proof.Detail));
        }
        else
        {
            if (options.Role == "gate") list.Add(Capability(GateCapabilities.PostMerge, "gate", null, "post-merge"));
            list.Add(Capability(GateCapabilities.GitMaterialization, "gate", ToolVersion("git"), "git",
                OnPath("git") ? "ready" : "unavailable"));
            list.Add(Capability(GateCapabilities.BundleMaterialization, "gate", null, "artifact"));
        }
        foreach (var requirement in ReviewLibraryStepPolicy.ToolchainRequirements)
            AddToolchain(list, requirement.Key, requirement.ProbeExecutable);
        AddComposeRender(list, ComposeRenderVersion);
        if (!string.IsNullOrWhiteSpace(options.ZonePolicyStatePath)
            && ZonePolicyCapability.Describe(options.ZonePolicyStatePath, ZoneKinds.Work, clock ?? TimeProvider.System,
                hostBootId ?? ZonePolicyStateStore.CurrentBootId()) is { } zonePolicy)
            list.Add(zonePolicy);
        list.Add(WorkContainers.AttemptContainmentCapability.Describe(
            WorkContainers.AttemptContainmentCapability.Decide(options, clock: clock)));
        if (options.HostAdapter)
            list.Add(Capability(CapabilityProtocol.HostAgentAdapter, "executor", null, options.Role));

        return list;
    }

    public static IReadOnlyList<string> CodingRequirements(RunnerOptions options)
        => new[]
        {
            CapabilityProtocol.CodingExecutor,
            CapabilityProtocol.CliExecution(options.CliType),
            CapabilityProtocol.ProviderAuthentication(options.CliType),
            CapabilityProtocol.GitFetch,
            CapabilityProtocol.RepositoryAccess,
            CapabilityProtocol.Disk,
            CapabilityProtocol.TaskServerConnectivity,
        }
        .Concat(options.RequiredCapabilities)
        .Concat(WorkContainers.AttemptContainmentCapability.Requirement(options))
        .Concat(options.IsWorkstation
            ? options.WorkstationRequiredTools.Select(tool => $"toolchain:{tool}")
            : [])
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    /// <summary>
    /// Host-wide requirements for the legacy card-selecting claim plane. The
    /// server adds the candidate card's CLI execution and authentication keys,
    /// so a mixed host is not accidentally forced through its configured
    /// default provider when it claims a card for its other CLI.
    /// </summary>
    public static IReadOnlyList<string> CodingHostRequirements(RunnerOptions options)
        => new[]
        {
            CapabilityProtocol.CodingExecutor,
            CapabilityProtocol.GitFetch,
            CapabilityProtocol.RepositoryAccess,
            CapabilityProtocol.Disk,
            CapabilityProtocol.TaskServerConnectivity,
        }
        .Concat(options.RequiredCapabilities)
        .Concat(WorkContainers.AttemptContainmentCapability.Requirement(options))
        .Concat(options.IsWorkstation
            ? options.WorkstationRequiredTools.Select(tool => $"toolchain:{tool}")
            : [])
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    public static IReadOnlyList<string> ReviewRequirements(RunnerOptions options)
        => new[]
        {
            CapabilityProtocol.ReviewExecutor,
            CapabilityProtocol.GitFetch,
            CapabilityProtocol.RepositoryAccess,
            CapabilityProtocol.Disk,
            CapabilityProtocol.TaskServerConnectivity,
            ReviewCapabilities.SemanticReview,
            ReviewCapabilities.BaselineComparison,
            ReviewCapabilities.DependencyPreparation,
            ReviewCapabilities.LibraryStepV1,
            ReviewCapabilities.ToolStepDependencies,
        }
        .Concat(options.RequiredCapabilities)
        .Concat(WorkContainers.AttemptContainmentCapability.Requirement(options))
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    /// <summary>
    /// The review-claim identity. Both Task Server implementations match a
    /// sealed library-v1 plan against THIS set, not against the minutely
    /// advertisement, so it carries every toolchain key the review library can
    /// require whose executable the host probe finds (AGT-2987). Before that,
    /// toolchain keys lived only in the advertisement and every dotnet or npm
    /// plan was silently unclaimable. <c>RUNNER_REQUIRED_CAPABILITIES</c> stays
    /// an additive override through <see cref="ReviewRequirements"/>.
    /// </summary>
    public static IReadOnlyList<string> ReviewRegistrationCapabilities(
        RunnerOptions options,
        Func<string, bool>? onPath = null,
        Func<string?>? composeRenderVersion = null)
        => ReviewRequirements(options)
            .Concat(new[]
            {
                ReviewCapabilities.ReviewExecutor,
                ReviewCapabilities.GitMaterialization,
                ReviewCapabilities.SourceBundleMaterialization,
                ReviewCapabilities.VisionReview,
            })
            .Concat(CodingCliBinaries(options).SelectMany(item => new[]
            {
                CapabilityProtocol.CliExecution(item.CliType),
                CapabilityProtocol.ProviderAuthentication(item.CliType),
            }))
            .Concat(ReviewToolchainCapabilities(onPath ?? OnPath))
            .Concat(ReviewRepositoryReadCapabilities(options))
            .Concat((composeRenderVersion ?? ComposeRenderVersion)() is not null
                ? [CapabilityProtocol.ComposeRender]
                : Array.Empty<string>())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// AGT-3077: one <c>review:repository-read:&lt;host/path&gt;</c> key per
    /// private repository the executor profile holds a scoped read credential
    /// for. A file that became unreadable after start-up registers none, so
    /// the claim filter names the missing key instead of a clone failing.
    /// Registration names the configured key; claim admission additionally
    /// requires the advertised <see cref="ReviewRepositoryReadProbe"/> proof.
    /// </summary>
    public static IReadOnlyList<string> ReviewRepositoryReadCapabilities(RunnerOptions options)
    {
        if (options.Role != "review") return [];
        try { return ReviewRepositoryCredentials.LoadForHost(options.StateDir, options.ReviewGitCredentialsFile,
            options.EnrolledRepositoryIdentity).CapabilityKeys; }
        catch (Exception exception) when (exception is ArgumentException or IOException
                                              or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Review-library toolchain keys whose probe executable is present on this host.</summary>
    public static IReadOnlyList<string> ReviewToolchainCapabilities(Func<string, bool> onPath)
        => ReviewLibraryStepPolicy.ToolchainRequirements
            .Where(requirement => onPath(requirement.ProbeExecutable))
            .Select(requirement => requirement.Key)
            .ToArray();

    public static IReadOnlyList<string> GateRegistrationCapabilities(RunnerOptions options)
        => new[]
        {
            GateCapabilities.Executor, GateCapabilities.PostMerge, GateCapabilities.GitMaterialization,
            GateCapabilities.BundleMaterialization, CapabilityProtocol.GitFetch,
            CapabilityProtocol.RepositoryAccess, CapabilityProtocol.Disk,
            CapabilityProtocol.TaskServerConnectivity,
        }.Concat(options.RequiredCapabilities).Distinct(StringComparer.Ordinal).ToArray();

    public static HostTelemetrySnapshotDto? Telemetry(
        HostTelemetrySample? sample,
        ReviewPlaneBudgetDto? reviewPlane = null,
        SalvageStoreDto? salvageStore = null,
        ClaimLoadGateDto? claimLoadGate = null,
        OneShotClaimRouteConditionDto? oneShotClaimRoute = null,
        RunnerClaimHoldDto? claimHold = null)
        => sample is null
            ? claimHold is null ? null : new HostTelemetrySnapshotDto(claimHold.ObservedAt,
                null, null, null, null, null, null, null, null, null, null, 0,
                claimLoadGate?.ActiveSlots ?? 0, ClaimLoadGate: claimLoadGate, ClaimHold: claimHold)
            : new HostTelemetrySnapshotDto(
                sample.Timestamp,
                sample.CpuPercent,
                sample.Load1,
                sample.Load5,
                sample.Load15,
                sample.MemoryUsedBytes,
                sample.MemoryTotalBytes,
                sample.SwapInBytesPerSecond,
                sample.SwapOutBytesPerSecond,
                sample.CpuStealPercent,
                sample.IoWaitPercent,
                sample.CpuCores,
                sample.ActiveSlots,
                DiskFreeBytes(),
                DiskTotalBytes(),
                sample.TaskServerConnectionStatus,
                sample.TaskServerConnectionObservedAt,
                sample.TaskServerConnectionFailureStartedAt,
                sample.TaskServerConnectionConsecutiveFailures,
                sample.TaskServerConnectionEscalatedAt,
                sample.TaskServerConnectionLastError,
                sample.TaskServerConnectionLastRecoveredAt,
                CliProcessReaper.ReapedCount,
                reviewPlane,
                salvageStore,
                BuildNodeSweep.Latest?.DotnetProcesses,
                BuildNodeSweep.Latest?.StaleBuildNodes,
                BuildNodeSweep.Latest is null ? null : BuildNodeSweep.TerminatedTotal,
                BuildNodeSweep.Latest?.ObservedAt,
                ClaimLoadGate: claimLoadGate,
                OneShotClaimRoute: oneShotClaimRoute,
                Filesystems: sample.Filesystems,
                Placement: sample.Placement,
                NetworkReceiveBytesPerSecond: sample.NetworkReceiveBytesPerSecond,
                NetworkTransmitBytesPerSecond: sample.NetworkTransmitBytesPerSecond,
                SwapUsedBytes: sample.SwapUsedBytes, SwapTotalBytes: sample.SwapTotalBytes,
                MemoryAvailableBytes: sample.MemoryAvailableBytes,
                CpuPressureAvg10: sample.CpuPressureAvg10,
                MemoryPressureAvg10: sample.MemoryPressureAvg10,
                IoPressureAvg10: sample.IoPressureAvg10,
                ClaimHold: claimHold);

    /// <summary>A missing Docker daemon leaves the optional inventory absent for older hosts.</summary>
    public static async Task<IReadOnlyList<HostContainerSummaryDto>?> ContainersAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var result = await ProcessRunner.RunAsync("docker",
                ["ps", "-a", "--no-trunc", "--format", "{{.ID}}"],
                ct: deadline.Token);
            if (!result.Success) return null;
            var ids = result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (ids.Length == 0) return [];
            if (ids.Length > 200) return null;
            var inspected = await ProcessRunner.RunAsync("docker",
                ["inspect", "--format", "{{.Name}}\t{{.Image}}\t{{.State.Status}}\t{{.Id}}", .. ids],
                ct: deadline.Token);
            if (!inspected.Success) return null;
            return inspected.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.TrimEnd('\r').Split('\t'))
                .Where(parts => parts.Length is 3 or 4 && parts[0].Length > 0)
                .Select(parts => new HostContainerSummaryDto(parts[0].TrimStart('/'),
                    parts[1].StartsWith("sha256:", StringComparison.Ordinal) ? parts[1] : null,
                    parts[2],
                    // The short id is the default host name inside the container (AGT-3954).
                    parts.Length == 4 && parts[3].Length >= 12 ? parts[3][..12] : null))
                .ToArray();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException
                                   || ex is OperationCanceledException && !ct.IsCancellationRequested)
        { return null; }
    }

    private static string ConnectivityDetail(TaskServerConnectivitySnapshot? connectivity)
    {
        if (connectivity is null || connectivity.Status == TaskServerConnectivityStates.Unknown)
            return "Task Server route has not completed its first observed request yet.";
        if (connectivity.Status == TaskServerConnectivityStates.Reachable)
            return $"Task Server route reachable; observed {connectivity.ObservedAt:o}.";
        return $"Task Server route {(ConnectivityUnavailable(connectivity) ? "unavailable" : "has failures")} "
               + $"since {connectivity.FailureStartedAt:o}; " +
               $"{connectivity.ConsecutiveFailures} consecutive request failures. " +
               (connectivity.LastError ?? "No transport detail was captured.");
    }

    private static bool ConnectivityUnavailable(TaskServerConnectivitySnapshot? connectivity)
        => connectivity is { Status: TaskServerConnectivityStates.Unreachable,
            ConsecutiveFailures: >= 3, FailureStartedAt: { } since, ObservedAt: { } observed }
           && observed - since >= TimeSpan.FromSeconds(60);

    public static string Provider(string cliBinary)
    {
        var name = Path.GetFileNameWithoutExtension(cliBinary).Trim().ToLowerInvariant();
        return name.Length == 0 ? "unknown" : name;
    }

    public static bool IsProviderAuthenticationFailure(ProcessResult result)
    {
        if (result.ExitCode == 0) return false;
        return ProviderAccessClassifier.ClassifyRun(
                result.ExitCode,
                result.StdOut,
                result.StdErr)
            .Kind == ProviderAccessEvidenceKind.AuthenticationFailure;
    }

    private static void AddToolchain(
        ICollection<AdvertisedCapabilityDto> capabilities,
        string key,
        string executable)
    {
        if (capabilities.Any(capability => capability.Key == key)) return;
        if (!OnPath(executable)) return;
        capabilities.Add(Capability(key, "toolchain", ToolVersion(executable), executable));
    }

    /// <summary>
    /// AGT-2981: advertise <see cref="CapabilityProtocol.ComposeRender"/> only
    /// when <c>docker compose version</c> answers. A bare <c>docker</c> on PATH
    /// does not prove the compose plugin that <c>docker compose config</c>
    /// needs; no daemon is contacted.
    /// </summary>
    internal static void AddComposeRender(
        ICollection<AdvertisedCapabilityDto> capabilities,
        Func<string?> composeVersion)
    {
        var version = composeVersion();
        if (version is null) return;
        capabilities.Add(Capability(
            CapabilityProtocol.ComposeRender, "toolchain", version, "docker compose"));
    }

    private static readonly TimeSpan ComposeRenderProbeTtl = TimeSpan.FromMinutes(10);
    private static (DateTime ObservedAt, string? Version)? _composeRenderProbe;

    /// <summary>
    /// The compose plugin version, or null when this host cannot render
    /// Compose. Cached for ten minutes so a heartbeat does not spawn Docker.
    /// </summary>
    private static string? ComposeRenderVersion()
    {
        var cached = _composeRenderProbe;
        if (cached is { } hit && DateTime.UtcNow - hit.ObservedAt < ComposeRenderProbeTtl)
            return hit.Version;
        var version = ProbeComposeVersion();
        _composeRenderProbe = (DateTime.UtcNow, version);
        return version;
    }

    private static string? ProbeComposeVersion()
    {
        var docker = ResolveExecutable("docker");
        if (docker is null) return null;
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = docker,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                }
            };
            process.StartInfo.ArgumentList.Add("compose");
            process.StartInfo.ArgumentList.Add("version");
            process.StartInfo.ArgumentList.Add("--short");
            if (!process.Start()) return null;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            Task.WaitAll([stdout, stderr], 1_000);
            if (process.ExitCode != 0) return null;
            var version = stdout.Result.Trim();
            return version.Length == 0 ? "available" : version;
        }
        catch
        {
            return null;
        }
    }

    private static void AddCodingCliCapabilities(
        ICollection<AdvertisedCapabilityDto> capabilities,
        RunnerOptions options,
        ProviderAuthProbe providerAuth)
    {
        var installations = CodingCliBinaries(options).Select(item =>
        {
            var binaryAvailable = ProviderAuthProbe.ExecutableExists(item.Binary);
            return (item.CliType, item.Binary, Available: binaryAvailable,
                Installation: binaryAvailable ? InspectCli(item.Binary) : null);
        }).ToArray();
        var candidates = ModelCandidates(options,
            installations.First(item => item.CliType == CliSelection.ClaudeCli).Installation,
            installations.First(item => item.CliType == CliSelection.CodexCli).Installation, includeUnlisted: true);
        foreach (var (cliType, binary, binaryAvailable, installation) in installations)
        {
            var auth = providerAuth.Current(binary);
            var supportedModels = string.Equals(cliType, CliSelection.CodexCli, StringComparison.OrdinalIgnoreCase)
                && installation is not null
                ? CodexModels(installation)
                : null;
            capabilities.Add(Capability(
                CapabilityProtocol.CliExecution(cliType),
                "cli-execution",
                installation?.Version,
                installation?.Path ?? binary,
                binaryAvailable ? ProviderAuthProbe.Ready : ProviderAuthProbe.Unavailable,
                binaryAvailable
                    ? $"CLI binary '{binary}' is available for {cliType} cards."
                    : $"CLI binary '{binary}' was not found; {cliType} cards cannot execute.",
                supportedModels: supportedModels));
            capabilities.Add(Capability(
                CapabilityProtocol.ProviderAuthentication(cliType),
                "provider-auth",
                binaryAvailable ? "available" : null,
                cliType,
                auth.Status,
                auth.Detail,
                auth.Signal,
                auth.ExpiresAt,
                auth.LimitedUntil,
                auth.CredentialModifiedAt,
                auth.EvidenceId,
                auth.EvidenceExcerpt,
                credentialGeneration: auth.CredentialGeneration,
                credentialObservedAt: auth.ObservedAt,
                lastRealSuccessAt: auth.LastRealSuccessAt,
                expiryProvenance: auth.ExpiryProvenance,
                accessTokenExpiresAt: auth.AccessTokenExpiresAt,
                effectiveSource: auth.EffectiveSource,
                nativeFileShadowed: auth.NativeFileShadowed,
                evidenceRefs: auth.EvidenceId is { } reference &&
                    reference.StartsWith("evidence:", StringComparison.Ordinal)
                        ? [reference] : [],
                healthOutcome: auth.Outcome switch
                {
                    ProviderProbeOutcome.Healthy => "healthy",
                    ProviderProbeOutcome.Unverified => "unverified",
                    ProviderProbeOutcome.CredentialInvalid => "credential_invalid",
                    ProviderProbeOutcome.ProviderIncident => "provider_incident",
                    ProviderProbeOutcome.QuotaExhausted => "quota_exhausted",
                    ProviderProbeOutcome.NetworkFailure => "network_failure",
                    _ => "indeterminate",
                },
                serviceAvailability: auth.Outcome switch
                {
                    ProviderProbeOutcome.Healthy => "available",
                    ProviderProbeOutcome.ProviderIncident or ProviderProbeOutcome.NetworkFailure => "unavailable",
                    ProviderProbeOutcome.QuotaExhausted => "limited",
                    _ => "unknown",
                },
                credentialHealth: auth.Outcome switch
                {
                    ProviderProbeOutcome.Healthy => "valid",
                    ProviderProbeOutcome.CredentialInvalid => "invalid",
                    _ => "unknown",
                }) with
                {
                    // AGT-3948: lets the queue watchdogs tell a latched binding
                    // (indeterminate behind an active session) from a real failure.
                    Since = auth.IndeterminateSince?.UtcDateTime,
                    StatusSessionActive = auth.StatusSessionActive,
                });
            if (cliType == CliSelection.CodexCli)
            {
                foreach (var entry in ProviderProcessAdmission.ForHost().CodexInventory())
                    capabilities.Add(new AdvertisedCapabilityDto($"codex-sign-in:{entry.Id}", "codex-sign-in",
                        "ready", Identity: entry.Id.ToString(),
                        Signal: entry.Full ? "busy" : entry.SignedIn ? "ok" : "signed-out",
                        CredentialHealth: entry.SignedIn ? "valid" : "invalid",
                        PlacesInUse: entry.PlacesInUse, PlaceLimit: entry.PlaceLimit));
                CodexPoolProbe.RefreshEntries(binary);
            }
            foreach (var modelCapability in RunnerModelAcceptanceProbe.Shared.Snapshot(
                         cliType, candidates
                             .Where(candidate => candidate.Provider == cliType)
                             .Select(candidate => candidate.Model).ToArray()))
                capabilities.Add(supportedModels is not null && modelCapability.Identity is { } identity
                    && !supportedModels.Contains(identity[(cliType.Length + 1)..], StringComparer.OrdinalIgnoreCase)
                    ? modelCapability with
                    {
                        Status = "unknown",
                        Detail = "The signed-in CLI does not list this model.",
                        ExpiresAt = null,
                    }
                    : modelCapability);
            if (cliType == CliSelection.ClaudeCli && installation is not null)
            {
                foreach (var model in ClaudeCliRelease.VersionGatedModels)
                {
                    var minimum = ClaudeCliRelease.MinimumVersionForModel(model);
                    if (!InstalledCliVersionPolicy.IsBelow(installation.Version, minimum)) continue;
                    capabilities.Add(new AdvertisedCapabilityDto(
                        CapabilityProtocol.ModelAcceptance(cliType, model), "model-acceptance", "unavailable",
                        Identity: $"{cliType}/{model}",
                        Detail: $"Claude Code {installation.Version} requires an update to {minimum} or newer for {model}."));
                }
            }
            if (cliType == CliSelection.CodexCli && installation is not null)
            {
                foreach (var model in CodexCliRelease.VersionGatedModels)
                {
                    if (CodexCliRelease.Offers(model, installation.Version)) continue;
                    capabilities.Add(new AdvertisedCapabilityDto(
                        CapabilityProtocol.ModelAcceptance(cliType, model), "model-acceptance", "unavailable",
                        Identity: $"{cliType}/{model}",
                        Detail: $"This CLI version does not offer {model}: codex-cli {installation.Version} requires {CodexCliRelease.MinimumVersionForModel(model)} or newer."));
                }
            }
        }
    }

    internal static IReadOnlyList<(string CliType, string Binary)> CodingCliBinaries(
        RunnerOptions options)
    {
        return new List<(string CliType, string Binary)>
        {
            (CliSelection.ClaudeCli, options.ClaudeCliBin),
            (CliSelection.CodexCli, options.CodexCliBin),
        };
    }

    private static AdvertisedCapabilityDto Capability(
        string key,
        string category,
        string? version,
        string? identity,
        string status = "ready",
        string? detail = null,
        string? signal = null,
        DateTimeOffset? expiresAt = null,
        DateTimeOffset? limitedUntil = null,
        DateTimeOffset? credentialModifiedAt = null,
        string? evidenceId = null,
        string? evidenceExcerpt = null,
        IReadOnlyList<string>? supportedModels = null,
        string? credentialGeneration = null,
        DateTimeOffset? credentialObservedAt = null,
        DateTimeOffset? lastRealSuccessAt = null,
        string? expiryProvenance = null,
        DateTimeOffset? accessTokenExpiresAt = null,
        string? effectiveSource = null,
        bool? nativeFileShadowed = null,
        IReadOnlyList<string>? evidenceRefs = null,
        string? healthOutcome = null,
        string? serviceAvailability = null,
        string? credentialHealth = null)
        => new(
            key,
            category,
            status,
            version,
            identity,
            detail,
            signal,
            expiresAt?.UtcDateTime,
            limitedUntil?.UtcDateTime,
            credentialModifiedAt?.UtcDateTime,
            evidenceId,
            evidenceExcerpt,
            supportedModels,
            credentialGeneration,
            credentialObservedAt?.UtcDateTime,
            lastRealSuccessAt?.UtcDateTime,
            expiryProvenance,
            accessTokenExpiresAt?.UtcDateTime,
            effectiveSource,
            nativeFileShadowed,
            evidenceRefs,
            healthOutcome,
            serviceAvailability,
            credentialHealth);

    private static string Platform()
        => $"{(OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "other")}:{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";

    private static string PlatformClass()
        => OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsLinux() ? "linux"
            : OperatingSystem.IsMacOS() ? "macos" : "other";

    internal static bool OnPath(string executable)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path)) return false;
        var names = OperatingSystem.IsWindows()
            ? new[] { executable, executable + ".exe", executable + ".cmd" }
            : new[] { executable };
        return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => names.Any(name => File.Exists(Path.Combine(directory, name))));
    }

    private static string? ToolVersion(string executable)
        => OnPath(executable) ? "available" : null;

    internal static CliInstallation? AgyInstallation(RunnerOptions options)
        => options.Role is "coding" or "review"
            ? InspectCli(options.AgyCliBin, agy: true)
            : null;

    private static CliInstallation? InspectCli(string executable, bool agy = false)
    {
        var path = ResolveExecutable(executable);
        if (path is null) return null;
        var environment = agy ? new Dictionary<string, string?>
        {
            ["HOME"] = Environment.GetEnvironmentVariable("HOME"),
            ["PATH"] = Environment.GetEnvironmentVariable("PATH"),
        } : null;
        var result = ReadCliVersionOutput(path, 5_000, environment: environment, agy: agy);
        if (result is null || (agy && !result.Success)) return null;
        var output = $"{result.StdOut} {result.StdErr}";
        var match = Regex.Match(output, @"(?<!\d)(\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z.-]+)?)(?!\d)");
        return match.Success ? new CliInstallation(match.Groups[1].Value, path) : null;
    }

    // The first-line callback can run after process exit when the thread pool is busy.
    // Full-output callers keep their existing one-second wait for both streams to close.
    internal static int VersionOutputWaitMilliseconds(
        bool firstStdoutLineOnly, int timeoutMilliseconds, long elapsedMilliseconds)
        => firstStdoutLineOnly ? (int)Math.Max(0, timeoutMilliseconds - elapsedMilliseconds) : 1_000;

    // Host-owned metadata probe. The execution layer still owns all agent turns.
    internal static ProcessResult? ReadCliVersionOutput(
        string executable, int timeoutMilliseconds, string? workingDirectory = null,
        IDictionary<string, string?>? environment = null, bool firstStdoutLineOnly = false, bool agy = false,
        Action<string>? log = null)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    WorkingDirectory = workingDirectory ?? string.Empty,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                }
            };
            if (environment is not null)
            {
                process.StartInfo.Environment.Clear();
                foreach (var entry in environment)
                    process.StartInfo.Environment[entry.Key] = entry.Value;
            }
            if (agy) process.StartInfo.Environment[AgySandboxProbe.DisableAutoUpdate] = "true";
            process.StartInfo.ArgumentList.Add("--version");
            if (!process.Start())
            {
                log?.Invoke("CLI version probe failed to start.");
                return null;
            }
            Task<string> stdout;
            Task<string>? stderr = null;
            if (firstStdoutLineOnly)
            {
                // Drain both streams while the command runs. A descendant may keep either pipe open.
                var firstLine = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                process.OutputDataReceived += (_, data) => firstLine.TrySetResult(data.Data ?? string.Empty);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                stdout = firstLine.Task;
            }
            else
            {
                stdout = process.StandardOutput.ReadToEndAsync();
                stderr = process.StandardError.ReadToEndAsync();
            }
            var elapsed = Stopwatch.StartNew();
            if (!process.WaitForExit(timeoutMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                log?.Invoke($"CLI version probe did not exit within {timeoutMilliseconds} ms.");
                return null;
            }
            var drainMilliseconds = VersionOutputWaitMilliseconds(
                firstStdoutLineOnly, timeoutMilliseconds, elapsed.ElapsedMilliseconds);
            if (!Task.WaitAll(stderr is null ? [stdout] : [stdout, stderr], drainMilliseconds))
            {
                log?.Invoke($"CLI version probe exited {process.ExitCode}, output pending after {drainMilliseconds} ms "
                    + $"(stdout={stdout.Status}, stderr={stderr?.Status}).");
                return null;
            }
            return new ProcessResult(process.ExitCode, stdout.Result, stderr?.Result ?? string.Empty);
        }
        catch (Exception ex)
        {
            log?.Invoke($"CLI version probe failed ({ex.GetType().Name}).");
            return null;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ModelCatalogCache>
        CodexModelCatalogs = new(StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyList<string>? CodexModels(CliInstallation installation)
    {
        var generation = RunnerModelAcceptanceProbe.Shared.CredentialGeneration(CliSelection.CodexCli);
        var cacheKey = installation.Path;
        if (CodexModelCatalogs.TryGetValue(cacheKey, out var cached)
            && cached.Version == installation.Version && cached.CredentialGeneration == generation
            && DateTime.UtcNow - cached.ObservedAt < TimeSpan.FromMinutes(cached.Models is null ? 1 : 60))
            return cached.Models;

        var models = ReadCodexModels(installation.Path);
        CodexModelCatalogs[cacheKey] = new ModelCatalogCache(installation.Version, generation, DateTime.UtcNow, models);
        return models;
    }

    private static IReadOnlyList<string>? ReadCodexModels(string binary)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = ProcessRunner.RunAsync(binary, ["debug", "models"], stdin: "",
                isolateProcessGroup: OperatingSystem.IsLinux(), ct: deadline.Token).GetAwaiter().GetResult();
            if (!result.Success) return null;

            var output = result.StdOut;
            var first = output.IndexOf('{');
            var last = output.LastIndexOf('}');
            if (first < 0 || last <= first) return null;
            using var document = JsonDocument.Parse(output[first..(last + 1)]);
            if (!document.RootElement.TryGetProperty("models", out var models)
                || models.ValueKind != JsonValueKind.Array)
                return null;
            var offered = models.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.Object
                               && item.TryGetProperty("visibility", out var visibility)
                               && string.Equals(visibility.GetString(), "list", StringComparison.OrdinalIgnoreCase))
                .Select(item => item.TryGetProperty("slug", out var slug) ? slug.GetString()?.Trim() : null)
                .Where(model => !string.IsNullOrWhiteSpace(model))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return offered.Length == 0 ? null : offered;
        }
        catch
        {
            return null;
        }
    }

    internal static string? ResolveExecutable(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable)) return null;
        if (executable.Contains(Path.DirectorySeparatorChar)
            || executable.Contains(Path.AltDirectorySeparatorChar))
            return File.Exists(executable) ? Path.GetFullPath(executable) : null;
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path)) return null;
        var names = OperatingSystem.IsWindows()
            ? new[] { executable, executable + ".exe", executable + ".cmd" }
            : [executable];
        return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(directory => names.Select(name => Path.Combine(directory, name)))
            .FirstOrDefault(File.Exists) is { } candidate ? Path.GetFullPath(candidate) : null;
    }

    internal sealed record CliInstallation(string Version, string Path);
    private sealed record ModelCatalogCache(
        string Version, string? CredentialGeneration, DateTime ObservedAt, IReadOnlyList<string>? Models);

    private static long? DiskFreeBytes()
    {
        try { return new DriveInfo(Path.GetPathRoot(Environment.CurrentDirectory)!).AvailableFreeSpace; }
        catch { return null; }
    }

    private static long? DiskTotalBytes()
    {
        try { return new DriveInfo(Path.GetPathRoot(Environment.CurrentDirectory)!).TotalSize; }
        catch { return null; }
    }
}

/// <summary>One observed provider-authentication verdict plus the sentence an operator can act on.</summary>
/// <param name="Status">Exactly what goes on the wire: <c>ready</c>, <c>limited</c>, or <c>unavailable</c>.</param>
/// <param name="Detail">One line, no secrets, safe to show on the capability panel.</param>
/// <param name="ObservedAt">When the verdict was taken - the TTL is measured from here.</param>
/// <param name="ProbeDegraded">Whether the latest probe was indeterminate and this verdict was retained.</param>
/// <param name="StatusSessionActive">Whether the latest status command confirmed an active session.
/// Added to every status the probe returns; never stored.</param>
/// <param name="IndeterminateSince">AGT-3948: since when the outcome has stayed indeterminate while the
/// status command confirmed an active session. Added to every status the probe returns; never stored.</param>
public sealed record ProviderAuthStatus(
    string Status,
    string Detail,
    DateTimeOffset ObservedAt,
    bool ProbeDegraded = false,
    string Signal = ProviderAuthProbe.SignalOk,
    DateTimeOffset? ExpiresAt = null,
    DateTimeOffset? LimitedUntil = null,
    DateTimeOffset? CredentialModifiedAt = null,
    string? EvidenceId = null,
    string? EvidenceExcerpt = null,
    string? CredentialGeneration = null,
    DateTimeOffset? LastRealSuccessAt = null,
    string ExpiryProvenance = "unknown",
    DateTimeOffset? AccessTokenExpiresAt = null,
    string EffectiveSource = "unknown",
    bool NativeFileShadowed = false,
    ProviderProbeOutcome Outcome = ProviderProbeOutcome.Indeterminate,
    bool StatusSessionActive = false,
    DateTimeOffset? IndeterminateSince = null)
{
    public bool IsReady => Status == ProviderAuthProbe.Ready;
}

/// <summary>
/// Runs one bounded, non-agent status command and returns its exit code and output.
/// This is the seam that keeps the actual child process out of the capability
/// layer: the composition root supplies it (see <see cref="ProviderAuthProbe"/>),
/// tests supply a fake, and this file never starts a coding-agent CLI itself.
/// </summary>
public delegate Task<ProcessResult> ProviderAuthLauncher(
    string fileName,
    IReadOnlyList<string> arguments,
    CancellationToken ct);

/// <summary>
/// Honest <c>provider-auth</c> status for the capability advertisement
/// (docs/operations/token-refresh-ohne-tunnel.md, stage S2 "aktive Probe").
///
/// <para>Until now the runner advertised <c>ready</c> as soon as the CLI binary
/// sat on PATH, so a host with an expired or revoked login kept claiming coding
/// cards and burned every one of them. This asks the CLI whether it still has a
/// session - <c>claude auth status</c> / <c>codex login status</c> - under a
/// bounded timeout, and maps the answer onto the explicit auth states claim
/// admission and operator visibility understand.</para>
///
/// <para><b>Cached, never per claim.</b> The verdict is taken at most once per
/// <see cref="DefaultTtl"/>; the advertisement loop (every 60 s) and every claim
/// read the cached value. An expired entry is refreshed behind the last known
/// verdict, so no daemon loop ever waits on a child process.</para>
///
/// <para><b>Last-good with negative confirmation.</b> Repeated explicit logout
/// output may replace a ready verdict with <c>unavailable</c>. A timeout,
/// empty output, launch failure, unsupported command, or lone 401 is
/// indeterminate. Degraded probes preserve the original successful observation
/// time and mark that evidence indeterminate after ten minutes. The legacy
/// admission status remains unchanged in this slice.</para>
///
/// <para><b>Wiring (open connection point).</b> Without a launcher the probe
/// degrades to the old PATH check - it just says so in the detail instead of
/// claiming proof. The composition root wires the real one in a single line, and
/// it belongs there rather than here because the CLI-invocation guard keeps
/// coding-agent spawns inside the execution layer.</para>
/// </summary>
public sealed class ProviderAuthProbe
{
    public const string Ready = "ready";
    public const string Unavailable = "unavailable";
    public const string Limited = "limited";
    public const string Degraded = "degraded";
    public const string SignalOk = "ok";
    public const string SignalTransient = "transient-auth-error";
    public const string SignalLimited = "rate-limited";
    public const string SignalSignedOut = "signed-out";
    public const string SignalExpiring = "credentials-expiring";
    public const string ConceptPath = "docs/operations/token-refresh-ohne-tunnel.md";

    /// <summary>
    /// Stable clean-context task identity for the idle auth probe (composition
    /// root wiring, see runner/Program.cs). Fixed and distinct from any real
    /// task id so the probe gets its own linked-credential, transcript-free home
    /// instead of ever sharing config or session state with an active run.
    /// </summary>
    public const string CleanContextIdentity = "provider-auth-probe";

    /// <summary>Idle cost is one child process per host per five minutes.</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);

    /// <summary>Node-based CLIs may need this long to start on a saturated review host.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>A legacy limited verdict without a reset is never permanent.</summary>
    public static readonly TimeSpan UnknownLimitTtl = TimeSpan.FromMinutes(60);

    /// <summary>Two explicit logout answers are required before claim admission closes.</summary>
    public const int DefaultNegativeConfirmations = 2;

    /// <summary>The instance the advertisement reads from when no probe is passed in.</summary>
    public static ProviderAuthProbe Shared { get; } = new(
        unknownLimitTtl: TimeSpan.FromMinutes(RunnerOptions.EnvInt(
            "RUNNER_PROVIDER_UNKNOWN_LIMIT_MINUTES", (int)UnknownLimitTtl.TotalMinutes)));

    private readonly object _sync = new();
    private readonly Func<string, bool> _executableExists;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _ttl;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _unknownLimitTtl;
    private readonly int _negativeConfirmations;
    private readonly Func<string, ProviderCredentialFreshness> _credentialFreshness;
    private CancellationToken _backgroundRefreshStop;
    private ProviderAuthLauncher? _launcher;
    private Action<string>? _diagnosticLog;
    private readonly Dictionary<string, ProviderAuthCacheEntry> _observed =
        new(StringComparer.Ordinal);
    private readonly HashSet<string> _refreshInFlight =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _activeRuns = new(StringComparer.Ordinal);
    // Bumped whenever a completed run publishes evidence. A probe that started
    // before the bump holds older evidence and must not overwrite the run's.
    // A sequence, not a timestamp: fake or stepped clocks can tie both events.
    private readonly Dictionary<string, long> _runEvidenceVersions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _singleFlights = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTimeOffset Window, int Used)> _realBudgets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RealRequestPacing> _realPacing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastRealAttempts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _statusSessionActive = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _indeterminateSince = new(StringComparer.Ordinal);
    private ProviderAuthLauncher? _realLauncher;
    private ProviderStatusIncidentAdapter? _incidentAdapter;
    private Func<ProviderComparisonQuery, CancellationToken, Task<ProviderComparisonSnapshot>>? _comparisonAdapter;
    private Func<string, CancellationToken, Task<ProviderCanaryPermitDto>>? _canaryPermit;
    private Func<string, CancellationToken, Task<LiveProbeAdmissionDto>>? _liveProbeAdmission;
    private string _hostId = "";
    public static readonly TimeSpan HealthyRealCheckCeiling = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan LastGoodWindow = TimeSpan.FromMinutes(10);
    public const int DailyRealRequestBudget = 48;

    /// <summary>
    /// AGT-3948: first delay after a real request that did not prove access.
    /// Each further failure doubles it up to <see cref="RecoveryBackoffCeiling"/>.
    /// </summary>
    public static readonly TimeSpan RecoveryBackoffBase = TimeSpan.FromMinutes(5);

    /// <summary>
    /// AGT-3948: the longest wait between two recovery requests, also with a
    /// known reset further away: the request after a known reset is made at
    /// the reset itself. Beyond the daily budget this is also the minimum
    /// spacing of recovery requests, so a spent budget slows recovery checks
    /// but never stops them.
    /// </summary>
    public static readonly TimeSpan RecoveryBackoffCeiling = TimeSpan.FromMinutes(30);

    public void UseCanaryPermit(Func<string, CancellationToken, Task<ProviderCanaryPermitDto>> permit)
    {
        lock (_sync) _canaryPermit = permit;
    }

    /// <summary>
    /// AGT-5031 (AGT-4893 D7): asked right before each real provider request, after
    /// the local pacing and budget allow it. A refusal (the DEV installation's spend
    /// or concurrency cap) skips the request and keeps the current status.
    /// </summary>
    public void UseLiveProbeAdmission(Func<string, CancellationToken, Task<LiveProbeAdmissionDto>> admission)
    {
        lock (_sync) _liveProbeAdmission = admission;
    }

    public void UseRealRequest(ProviderAuthLauncher launcher, ProviderStatusIncidentAdapter incidentAdapter)
    {
        lock (_sync) { _realLauncher = launcher; _incidentAdapter = incidentAdapter; }
    }

    /// <summary>
    /// Verifies a newly issued credential with one real request. This deliberately bypasses
    /// advertisement state, the daily budget and the healthy-result ceiling: none of those
    /// describe the candidate credential. The caller scopes it to the probe child environment.
    /// No result from this request is written to the shared advertisement cache.
    /// </summary>
    public async Task<bool> VerifyCandidateAsync(string cliBinary, CancellationToken ct)
    {
        ProviderAuthLauncher? launcher;
        lock (_sync) launcher = _realLauncher;
        if (launcher is null) return false;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(_timeout);
        try
        {
            var result = await launcher(cliBinary, [], bounded.Token);
            return result.ExitCode == 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    public void UseRealRequest(
        ProviderAuthLauncher launcher, ProviderStatusIncidentAdapter incidentAdapter,
        Func<ProviderComparisonQuery, CancellationToken, Task<ProviderComparisonSnapshot>> comparisonAdapter,
        string hostId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostId);
        lock (_sync)
        {
            _realLauncher = launcher;
            _incidentAdapter = incidentAdapter;
            _comparisonAdapter = comparisonAdapter;
            _hostId = hostId;
        }
    }

    public ProviderAuthProbe(
        ProviderAuthLauncher? launcher = null,
        Func<string, bool>? executableExists = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? ttl = null,
        TimeSpan? timeout = null,
        int negativeConfirmations = DefaultNegativeConfirmations,
        Action<string>? diagnosticLog = null,
        Func<string, ProviderCredentialFreshness>? credentialFreshness = null,
        TimeSpan? unknownLimitTtl = null)
    {
        if (negativeConfirmations < 1)
            throw new ArgumentOutOfRangeException(nameof(negativeConfirmations));
        if (unknownLimitTtl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(unknownLimitTtl));
        _launcher = launcher;
        _executableExists = executableExists ?? ExecutableExists;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _ttl = ttl ?? DefaultTtl;
        _timeout = timeout ?? DefaultTimeout;
        _unknownLimitTtl = unknownLimitTtl ?? UnknownLimitTtl;
        _negativeConfirmations = negativeConfirmations;
        _diagnosticLog = diagnosticLog;
        _credentialFreshness = credentialFreshness ?? (binary => ProviderCredentialMonitor.Inspect(binary));
    }

    /// <summary>
    /// Connection point for the composition root: hand the probe a way to start a
    /// short-lived status command. Any verdict taken before this point was a
    /// presence check only and is dropped.
    /// </summary>
    public void UseLauncher(ProviderAuthLauncher launcher, Action<string>? diagnosticLog = null)
        => UseLauncher(launcher, diagnosticLog, CancellationToken.None);

    internal void UseLauncher(ProviderAuthLauncher launcher, Action<string>? diagnosticLog,
        CancellationToken backgroundRefreshStop)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        lock (_sync)
        {
            _launcher = launcher;
            _backgroundRefreshStop = backgroundRefreshStop;
            _diagnosticLog = diagnosticLog;
            _observed.Clear();
            _refreshInFlight.Clear();
        }
    }

    /// <summary>
    /// The status to advertise right now. Never blocks: a fresh verdict is
    /// returned as is, a stale one is served while a refresh runs behind it, and
    /// the very first call answers from what can be decided without a child
    /// process - marked "unverified" so the detail never overstates the evidence.
    /// </summary>
    public ProviderAuthStatus Current(string cliBinary)
    {
        lock (_sync) return Annotate(cliBinary, CurrentCore(cliBinary));
    }

    /// <summary>
    /// AGT-3948: adds the advertisement-only facts to a returned status. The indeterminate clock runs
    /// while the outcome is indeterminate and the status command still confirms
    /// a session, the state that latched the fleet on 13 October and 17 November.
    /// </summary>
    private ProviderAuthStatus Annotate(string cliBinary, ProviderAuthStatus status)
    {
        if (RunnerCapabilityProbe.Provider(cliBinary) == "claude"
            && _credentialFreshness(cliBinary).SignInKind is { } kind)
            status = status with { Detail = $"{status.Detail} Sign-in kind: {kind}." };
        var session = _statusSessionActive.GetValueOrDefault(cliBinary);
        if (!session || status.Outcome != ProviderProbeOutcome.Indeterminate)
        {
            _indeterminateSince.Remove(cliBinary);
            return status with { StatusSessionActive = session, IndeterminateSince = null };
        }
        if (!_indeterminateSince.TryGetValue(cliBinary, out var since))
            _indeterminateSince[cliBinary] = since = _clock();
        return status with { StatusSessionActive = true, IndeterminateSince = since };
    }

    internal void UsageWindowChanged(string binary, DateTime observedAt)
    {
        lock (_sync)
        {
            if (!_observed.TryGetValue(binary, out var entry) || entry.Status.Status != Limited
                || entry.Status.ObservedAt > observedAt) return;
            _observed[binary] = entry with { Status = entry.Status with { LimitedUntil = _clock() } };
            _realPacing.Remove(binary);
            _runEvidenceVersions[binary] = _runEvidenceVersions.GetValueOrDefault(binary) + 1;
        }
    }

    private ProviderAuthStatus CurrentCore(string cliBinary)
    {
        lock (_sync)
        {
            _observed.TryGetValue(cliBinary, out var known);
            if (known is not null)
            {
                var fresh = ExpireStaleHealthy(known.Status, _clock());
                if (fresh != known.Status)
                {
                    known = known with { Status = fresh };
                    _observed[cliBinary] = known;
                }
            }
            var forceRefresh = false;
            if (known?.Status.Status == Limited
                && LimitDeadline(known.Status, _unknownLimitTtl) <= _clock())
            {
                // Re-admit work while checking again. Unsupported status commands
                // cannot supply the success that would otherwise release this latch.
                var previous = known;
                known = known with
                {
                    Status = ExpireLimit(known.Status, _clock(), _unknownLimitTtl),
                };
                _observed[cliBinary] = known;
                LogTransition(cliBinary, previous, known, Indeterminate(known.Status.Detail));
                forceRefresh = true;
            }
            if (!forceRefresh && known is not null && _clock() - (known.LastAttemptAt ?? known.Status.ObservedAt) < _ttl)
                return known.Status;

            var stop = _backgroundRefreshStop;
            if (_launcher is not null && !stop.IsCancellationRequested && _refreshInFlight.Add(cliBinary))
            {
                _ = Task.Run(async () =>
                {
                    // A failed refresh must never take the daemon loop with it;
                    // ObserveAsync already turns every failure into a verdict.
                    try { await RefreshAsync(cliBinary, stop); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                    catch (Exception exception)
                    {
                        _diagnosticLog?.Invoke($"provider-auth refresh failed binary={cliBinary} error={exception.GetType().Name}");
                    }
                });
            }
            if (known is not null) return known.Status;

            var bootstrap = PresenceOnly(cliBinary, probeWired: _launcher is not null);
            _observed[cliBinary] = new ProviderAuthCacheEntry(bootstrap, 0);
            return bootstrap;
        }
    }

    /// <summary>
    /// Takes a verdict now and caches it. Awaitable so a host can prove its login
    /// before the first advertisement instead of one refresh interval later.
    /// </summary>
    public async Task<ProviderAuthStatus> RefreshAsync(string cliBinary, CancellationToken ct)
    {
        var status = await RefreshCoreAsync(cliBinary, ct);
        lock (_sync) return Annotate(cliBinary, status);
    }

    private async Task<ProviderAuthStatus> RefreshCoreAsync(string cliBinary, CancellationToken ct)
    {
        try
        {
            SemaphoreSlim gate;
            lock (_sync)
            {
                if (!_singleFlights.TryGetValue(cliBinary, out gate!))
                    _singleFlights[cliBinary] = gate = new SemaphoreSlim(1, 1);
            }
            await gate.WaitAsync(ct);
            try
            {
                long runEvidenceVersion;
                lock (_sync) runEvidenceVersion = _runEvidenceVersions.GetValueOrDefault(cliBinary);
                var observation = await ObserveAsync(cliBinary, ct);
                ProviderAuthCacheEntry decision;
                ProviderAuthCacheEntry? previous;
                lock (_sync)
                {
                    _observed.TryGetValue(cliBinary, out previous);
                    _statusSessionActive[cliBinary] = observation.Kind == ProviderAuthObservationKind.Authenticated;
                    if (previous is not null
                        && _runEvidenceVersions.GetValueOrDefault(cliBinary) != runEvidenceVersion
                        && previous.Status.EffectiveSource == observation.EffectiveSource
                        && previous.Status.CredentialGeneration == observation.CredentialGeneration)
                    {
                        // Run evidence for this credential arrived while the status
                        // command was running, so this answer is older. A changed
                        // source or generation is still published as a new binding.
                        _observed[cliBinary] = previous with { LastAttemptAt = _clock() };
                        return previous.Status;
                    }
                    runEvidenceVersion = _runEvidenceVersions.GetValueOrDefault(cliBinary);
                    decision = Decide(previous, observation, _negativeConfirmations, _clock(), _unknownLimitTtl);
                    if (previous?.Status.Signal is ProviderAccessClassifier.SignInExpiredSignal or ProviderAccessClassifier.InteractiveSignInUnsupportedSignal
                        && observation.Kind != ProviderAuthObservationKind.CredentialInvalid
                        && (_realLauncher is not null || observation.Kind != ProviderAuthObservationKind.Authenticated))
                        decision = previous with { LastAttemptAt = _clock(), Status = previous.Status with
                        {
                            EffectiveSource = observation.EffectiveSource,
                            CredentialGeneration = observation.CredentialGeneration,
                            LastRealSuccessAt = null,
                        } };
                    var sourceDecision = ProviderProbeClassifier.Classify(new ProviderProbeRequest(
                        RunnerCapabilityProbe.Provider(cliBinary), "configured",
                        RunnerCapabilityProbe.Provider(cliBinary) == "codex" ? "codex-exec" : "claude-code",
                        observation.EffectiveSource, observation.CredentialGeneration, _clock(),
                        ExplicitNonRefreshableExpiry: observation.ExpiresAt));
                    if (sourceDecision.Outcome == ProviderProbeOutcome.CredentialInvalid
                        && decision.Status.Signal is not (ProviderAccessClassifier.SignInExpiredSignal or ProviderAccessClassifier.InteractiveSignInUnsupportedSignal))
                        decision = decision with { Status = decision.Status with
                        {
                            Outcome = ProviderProbeOutcome.CredentialInvalid,
                            Signal = "credential_invalid",
                            Detail = sourceDecision.Detail,
                            EffectiveSource = observation.EffectiveSource,
                            CredentialGeneration = observation.CredentialGeneration,
                            ExpiryProvenance = observation.ExpiryProvenance,
                            ExpiresAt = observation.ExpiresAt,
                        } };
                    _observed[cliBinary] = decision;
                }
                LogTransition(cliBinary, previous, decision, observation);
                return await MaybeRealRequestAsync(cliBinary, decision.Status,
                    observation.Kind == ProviderAuthObservationKind.Unauthorized, runEvidenceVersion, ct,
                    recoveryFromSignInFailure: decision.Status.Signal is ProviderAccessClassifier.SignInExpiredSignal or ProviderAccessClassifier.InteractiveSignInUnsupportedSignal
                        && observation.Kind == ProviderAuthObservationKind.Authenticated);
            }
            finally { gate.Release(); }
        }
        finally
        {
            lock (_sync) _refreshInFlight.Remove(cliBinary);
        }
    }

    private async Task<ProviderAuthStatus> MaybeRealRequestAsync(
        string cliBinary, ProviderAuthStatus status, bool statusUnauthorized, long runEvidenceVersion,
        CancellationToken ct, bool recoveryFromSignInFailure = false)
    {
        ProviderAuthLauncher? launcher;
        ProviderStatusIncidentAdapter? incidents;
        Func<ProviderComparisonQuery, CancellationToken, Task<ProviderComparisonSnapshot>>? comparisons;
        Func<string, CancellationToken, Task<ProviderCanaryPermitDto>>? canaryPermit;
        Func<string, CancellationToken, Task<LiveProbeAdmissionDto>>? liveProbeAdmission;
        string hostId;
        lock (_sync)
        {
            launcher = _realLauncher;
            incidents = _incidentAdapter;
            comparisons = _comparisonAdapter;
            canaryPermit = _canaryPermit;
            liveProbeAdmission = _liveProbeAdmission;
            hostId = _hostId;
        }
        if (launcher is null || status.Status == Limited
            || status.Outcome == ProviderProbeOutcome.CredentialInvalid && !recoveryFromSignInFailure) return status;
        var provider = RunnerCapabilityProbe.Provider(cliBinary);
        // AGT-3948: any outcome other than a proven success needs a real
        // request to clear it. A status command only proves the login, so
        // before this a degraded or indeterminate binding waited for a canary
        // permit and then for the daily budget, and only a restart cleared it.
        var recovery = recoveryFromSignInFailure || (status.Outcome != ProviderProbeOutcome.Healthy
            && status.Status is Ready or Degraded);
        var now = _clock();
        RealRequestPacing? pacing;
        lock (_sync)
        {
            pacing = _realPacing.GetValueOrDefault(cliBinary);
            if (pacing is not null && !pacing.SameBinding(status)) pacing = null;
        }
        // Paced before the permit: a deferred request must not hold the
        // cohort's canary slot it will not use. A fresh unauthorized status
        // answer is new evidence that still asks for corroboration.
        if (!statusUnauthorized && pacing is not null && now < pacing.NotBefore) return status;
        var forceCanary = false;
        if (canaryPermit is not null)
        {
            try
            {
                var permit = await canaryPermit(provider, ct);
                if (!permit.Allowed) return status;
                forceCanary = permit.Reason == "canary";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return status; }
        }
        if (!forceCanary && !statusUnauthorized && !recovery
            && (status.Status != Ready || status.ProbeDegraded))
            return status;
        now = _clock();
        if (!forceCanary && !statusUnauthorized && !recovery && status.LastRealSuccessAt is { } last
            && now - last < HealthyRealCheckCeiling) return status;
        var charged = false;
        lock (_sync)
        {
            var budget = _realBudgets.GetValueOrDefault(provider);
            if (now - budget.Window >= TimeSpan.FromDays(1)) budget = (now, 0);
            if (budget.Used < DailyRealRequestBudget)
            {
                _realBudgets[provider] = (budget.Window, budget.Used + 1);
                charged = true;
            }
            // A spent budget slows recovery requests to one per ceiling but
            // never stops them, so the request after a reset always remains.
            else if (!recovery || _lastRealAttempts.TryGetValue(cliBinary, out var lastAttempt)
                     && now - lastAttempt < RecoveryBackoffCeiling)
            {
                if (!_observed.TryGetValue(cliBinary, out var existing)) return status;
                if (existing.Status.CredentialGeneration != status.CredentialGeneration
                    || existing.Status.EffectiveSource != status.EffectiveSource
                    || _runEvidenceVersions.GetValueOrDefault(cliBinary) != runEvidenceVersion)
                    return existing.Status;
                var expired = ExpireStaleHealthy(existing.Status, now);
                if (expired != existing.Status)
                    _observed[cliBinary] = existing with { Status = expired };
                return expired;
            }
            _lastRealAttempts[cliBinary] = now;
        }
        if (liveProbeAdmission is not null)
        {
            LiveProbeAdmissionDto admission;
            try { admission = await liveProbeAdmission(provider, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                admission = new(false, null, "admission-unavailable:" + exception.GetType().Name);
            }
            if (!admission.Allowed)
            {
                Action<string>? refusedLog;
                lock (_sync)
                {
                    refusedLog = _diagnosticLog;
                    // The request was not made, so it does not spend the local daily budget.
                    if (charged && _realBudgets.TryGetValue(provider, out var unused) && unused.Used > 0)
                        _realBudgets[provider] = (unused.Window, unused.Used - 1);
                }
                refusedLog?.Invoke($"provider-auth live probe not admitted provider={provider} "
                    + $"reason={admission.Reason} meter={admission.MeterLabel ?? "none"}");
                return status;
            }
        }
        // One deadline spans the real request, the incident lookup and the
        // comparison wait, so a probe holds this provider's single flight for
        // at most _timeout. Evidence the deadline cuts off stays unknown.
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(_timeout);
        ProcessResult? result;
        try { result = await launcher(cliBinary, [], bounded.Token); }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            result = new ProcessResult(1, "", exception.GetType().Name);
        }
        var official = new ProviderIncidentSnapshot([], _clock(), false, "not-retrieved");
        if (result.ExitCode != 0 && incidents is not null)
        {
            try { official = await incidents.GetAsync(RunnerCapabilityProbe.Provider(cliBinary), bounded.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                official = new ProviderIncidentSnapshot([], _clock(), false, "official-status-deadline-exceeded");
            }
        }
        var unauthorizedSignature = result.ExitCode != 0
            ? ProviderProbeClassifier.Classify(new ProviderProbeRequest(
                RunnerCapabilityProbe.Provider(cliBinary), "configured", RunnerCapabilityProbe.Provider(cliBinary) == "codex" ? "codex-exec" : "claude-code",
                status.EffectiveSource, status.CredentialGeneration, _clock(), result)).FailureSignature
            : null;
        var comparison = new ProviderComparisonSnapshot(null, null);
        var officialDecision = ProviderProbeClassifier.Classify(new ProviderProbeRequest(
            provider, "configured", provider == "codex" ? "codex-exec" : "claude-code",
            status.EffectiveSource, status.CredentialGeneration, _clock(), result,
            Incidents: official.Incidents));
        if (unauthorizedSignature is not null && comparisons is not null && hostId.Length > 0
            && officialDecision.Outcome != ProviderProbeOutcome.ProviderIncident)
        {
            try
            {
                comparison = await comparisons(new ProviderComparisonQuery(provider,
                    provider == "codex" ? "codex-exec" : "claude-code",
                    "minimal-text-v1", unauthorizedSignature, status.EffectiveSource,
                    status.CredentialGeneration),
                    bounded.Token);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Missing independent evidence leaves the unauthorized result indeterminate.
            }
        }
        var request = new ProviderProbeRequest(
            RunnerCapabilityProbe.Provider(cliBinary), "configured", RunnerCapabilityProbe.Provider(cliBinary) == "codex" ? "codex-exec" : "claude-code",
            status.EffectiveSource, status.CredentialGeneration, _clock(), result,
            Incidents: official.Incidents,
            Comparison: comparison.Comparison, HostId: hostId,
            CredentialIdentity: comparison.CredentialIdentity ?? "");
        var decision = ProviderProbeClassifier.Classify(request);
        var limitAnswer = result.ExitCode != 0
            ? ProviderAccessClassifier.ClassifyRun(result.ExitCode, result.StdOut, result.StdErr, observedAt: _clock())
            : null;
        var limited = decision.Outcome == ProviderProbeOutcome.QuotaExhausted
            || limitAnswer?.Kind == ProviderAccessEvidenceKind.RateLimited;
        var resetAt = decision.ResetAt
            ?? (limitAnswer is { Kind: ProviderAccessEvidenceKind.RateLimited, ResetTimeReported: true }
                ? limitAnswer.LimitedUntil : null);
        var nextPacing = decision.Outcome == ProviderProbeOutcome.Healthy
            ? null
            : RealRequestPacing.After(pacing, status, _clock(), resetAt);
        Action<string>? log;
        lock (_sync)
        {
            log = _diagnosticLog;
            if (nextPacing is null) _realPacing.Remove(cliBinary);
            else _realPacing[cliBinary] = nextPacing;
            // A provider limit answer is not evidence about the binding, so the
            // limit window cannot spend the requests the reset needs.
            if (limited && charged && _realBudgets.TryGetValue(provider, out var spent) && spent.Used > 0)
                _realBudgets[provider] = (spent.Window, spent.Used - 1);
        }
        if (nextPacing is not null)
            log?.Invoke($"provider-auth recovery request deferred provider={provider} "
                + $"outcome={decision.Outcome} failures={nextPacing.Failures} "
                + $"notBefore={nextPacing.NotBefore.UtcDateTime:o} resetKnown={resetAt is not null}");
        else if (pacing is not null)
            log?.Invoke($"provider-auth recovery request succeeded provider={provider} "
                + $"failedRequests={pacing.Failures}");
        var signInExpired = provider == "claude" && decision.Detail == ProviderAccessClassifier.ClaudeSignInExpiredDetail;
        var updated = recoveryFromSignInFailure && decision.Outcome != ProviderProbeOutcome.Healthy && !signInExpired
            ? status
            : status with
        {
            Status = signInExpired ? Unavailable : recoveryFromSignInFailure ? Ready : status.Status,
            ObservedAt = signInExpired || recoveryFromSignInFailure ? _clock() : status.ObservedAt,
            ProbeDegraded = recoveryFromSignInFailure ? false : status.ProbeDegraded,
            Outcome = decision.Outcome,
            Detail = decision.Detail,
            Signal = signInExpired ? ProviderAccessClassifier.SignInExpiredSignal : decision.Outcome switch
            {
                ProviderProbeOutcome.CredentialInvalid => "credential_invalid",
                ProviderProbeOutcome.ProviderIncident => "provider_incident",
                ProviderProbeOutcome.QuotaExhausted => "quota_exhausted",
                ProviderProbeOutcome.NetworkFailure => "network_failure",
                ProviderProbeOutcome.Healthy => "healthy",
                _ => "indeterminate",
            },
            EvidenceId = decision.EvidenceId,
            EvidenceExcerpt = decision.FailureSignature,
            LastRealSuccessAt = decision.Outcome == ProviderProbeOutcome.Healthy ? _clock() : status.LastRealSuccessAt,
        };
        lock (_sync)
        {
            if (_observed.TryGetValue(cliBinary, out var existing))
            {
                // A completed run, successful or not, is newer evidence than a
                // request started before it.
                if (existing.Status.CredentialGeneration != status.CredentialGeneration
                    || existing.Status.EffectiveSource != status.EffectiveSource
                    || _runEvidenceVersions.GetValueOrDefault(cliBinary) != runEvidenceVersion)
                    return existing.Status;
                _observed[cliBinary] = existing with { Status = updated };
            }
        }
        return updated;
    }

    private static ProviderAuthStatus ExpireStaleHealthy(ProviderAuthStatus status, DateTimeOffset now)
    {
        if (status.Status != Ready || status.Outcome != ProviderProbeOutcome.Healthy)
            return status;
        if (status.LastRealSuccessAt is { } last
            && now >= last && now - last < HealthyRealCheckCeiling)
            return status;
        return status with
        {
            Outcome = ProviderProbeOutcome.Indeterminate,
            Signal = "indeterminate",
            Detail = "Real provider verification is stale; a fresh request is required.",
            ProbeDegraded = true,
            EvidenceId = null,
            EvidenceExcerpt = null,
        };
    }

    /// <summary>
    /// The status command per provider, or null when this runner has none for it.
    /// Null means "keep the presence check": inventing a command for an unknown
    /// wrapper binary would drain the host on its first advertisement.
    /// </summary>
    public static IReadOnlyList<string>? AuthStatusArguments(string provider) => provider switch
    {
        "claude" => ["auth", "status", "--text"],
        "codex" => ["login", "status"],
        _ => null,
    };

    /// <summary>
    /// Builds the low-contention Linux invocation used by the composition root.
    /// ArgumentList keeps configured paths and arguments out of shell parsing.
    /// </summary>
    internal static ProviderAuthProcessInvocation LowPriorityInvocation(
        string fileName,
        IReadOnlyList<string> arguments,
        Func<string, bool>? fileExists = null)
    {
        fileExists ??= File.Exists;
        if (!OperatingSystem.IsLinux())
            return new ProviderAuthProcessInvocation(fileName, arguments, false);

        var nice = new[] { "/usr/bin/nice", "/bin/nice" }.FirstOrDefault(fileExists);
        return nice is null
            ? new ProviderAuthProcessInvocation(fileName, arguments, false)
            : new ProviderAuthProcessInvocation(
                nice,
                ["-n", "10", "--", fileName, .. arguments],
                true);
    }

    private async Task<ProviderAuthObservation> ObserveAsync(string cliBinary, CancellationToken ct)
    {
        ProviderAuthLauncher? launcher;
        lock (_sync) launcher = _launcher;
        if (launcher is null)
            return Indeterminate("no auth probe launcher is wired");

        var provider = RunnerCapabilityProbe.Provider(cliBinary);
        if (!_executableExists(cliBinary))
            return new ProviderAuthObservation(
                ProviderAuthObservationKind.BinaryMissing,
                $"CLI binary '{cliBinary}' was not found; provider '{provider}' cannot authenticate a run.");

        var source = _credentialFreshness(cliBinary);
        ProviderAuthObservation WithSource(ProviderAuthObservation value) => value with
        {
            EffectiveSource = source.EffectiveSource,
            CredentialGeneration = source.CredentialGeneration,
            ExpiresAt = source.ExpiryProvenance is "issuer" or "operator" ? source.ExpiresAt : null,
            ExpiryProvenance = source.ExpiryProvenance,
        };

        if (source.SignInKind == ProviderCredentialMonitor.InteractiveClaudeFile)
            return WithSource(new ProviderAuthObservation(ProviderAuthObservationKind.CredentialInvalid,
                ProviderAccessClassifier.InteractiveClaudeUnsupported, ProviderAccessClassifier.InteractiveSignInUnsupportedSignal));

        var arguments = AuthStatusArguments(provider);
        if (arguments is null)
            return WithSource(Indeterminate(
                $"unverified: no auth status command is known for provider '{provider}'; "
                + $"binary presence only. See {ConceptPath}."));

        var command = $"{provider} {string.Join(' ', arguments)}";
        ProcessResult result;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(_timeout);
        try
        {
            result = await launcher(cliBinary, arguments, bounded.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return WithSource(Indeterminate($"'{command}' did not answer within {_timeout.TotalSeconds:0}s."));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return WithSource(Indeterminate(
                $"'{command}' could not be started: "
                + Excerpt($"{exception.GetType().Name}: {exception.Message}")));
        }

        var observation = provider == "claude" && !LooksLikeAgentStreamOutput(result.StdOut)
            && ProviderAccessClassifier.IsClaudeSignInExpired(result.ExitCode, result.StdOut, result.StdErr, statusProbe: true)
            ? new ProviderAuthObservation(ProviderAuthObservationKind.CredentialInvalid,
                ProviderAccessClassifier.ClaudeSignInExpiredDetail, ProviderAccessClassifier.SignInExpiredSignal)
            : Interpret(command, result);
        var freshness = source;
        // Only a verified login expiry drives the warning; a native
        // access-token hint is refreshed by the CLI and is not login expiry.
        var expiresAt = freshness.ExpiryProvenance is "issuer" or "operator"
            ? freshness.ExpiresAt
            : null;
        var expiring = expiresAt is not null
                       && expiresAt <= _clock().Add(ProviderCredentialMonitor.ExpiryWarningWindow);
        var freshnessDetail = freshness.ModifiedAt is null
            ? freshness.Detail
            : $"{freshness.Detail} Credential file last changed {freshness.ModifiedAt:o}.";
        return observation with
        {
            Detail = observation.Kind == ProviderAuthObservationKind.Authenticated && expiring
                    ? $"{observation.Detail} Credentials expire at {expiresAt:o}; refresh or re-authentication may be needed soon. {freshnessDetail}"
                    : $"{observation.Detail} {freshnessDetail}",
            Signal = observation.Kind == ProviderAuthObservationKind.Authenticated
                ? expiring ? SignalExpiring : SignalOk : observation.Signal,
            ExpiresAt = expiresAt,
            CredentialModifiedAt = freshness.ModifiedAt,
            AccessTokenExpiresAt = freshness.AccessTokenExpiresAt,
            ExpiryProvenance = freshness.ExpiryProvenance,
            EffectiveSource = freshness.EffectiveSource,
            NativeFileShadowed = freshness.NativeFileShadowed,
            CredentialGeneration = freshness.CredentialGeneration,
        };
    }

    private ProviderAuthObservation Interpret(string command, ProcessResult result)
    {
        var text = $"{result.StdOut}\n{result.StdErr}";
        if (LooksLikeAgentStreamOutput(text))
            return Indeterminate(
                $"unverified: '{command}' returned agent session output instead of a status answer "
                + $"(probe isolation gap, content not evaluated); binary presence only. See {ConceptPath}.");
        if (IndicatesUnsupportedCommand(text))
            return Indeterminate(
                $"unverified: '{command}' is not supported by the installed CLI (exit {result.ExitCode}): "
                + $"{Excerpt(text)} Binary presence only. See {ConceptPath}.");
        var evidence = ProviderAccessClassifier.Classify(
            result.ExitCode,
            result.StdOut,
            result.StdErr,
            statusProbe: true,
            observedAt: _clock());
        if (evidence.Kind == ProviderAccessEvidenceKind.AuthenticationFailure)
        {
            if (text.Contains("401", StringComparison.OrdinalIgnoreCase)
                || text.Contains("invalid api key", StringComparison.OrdinalIgnoreCase)
                || text.Contains("incorrect api key", StringComparison.OrdinalIgnoreCase))
                return new ProviderAuthObservation(ProviderAuthObservationKind.Unauthorized,
                    $"'{command}' reported an unauthorized response requiring corroboration.");
            return new ProviderAuthObservation(
                ProviderAuthObservationKind.LoggedOut,
                $"'{command}' reports no usable session (exit {result.ExitCode}): {Excerpt(text)}",
                SignalSignedOut);
        }
        if (evidence.Kind == ProviderAccessEvidenceKind.RateLimited)
            // The shared classifier supplies a short retry for other callers.
            // The provider-auth cache uses its own configured unknown-reset window.
            return new ProviderAuthObservation(
                ProviderAuthObservationKind.Limited,
                $"'{command}' reports a provider limit: {Excerpt(text)}",
                SignalLimited,
                LimitedUntil: evidence.ResetTimeReported ? evidence.LimitedUntil : null);
        if (evidence.Kind == ProviderAccessEvidenceKind.TransientFailure)
            return new ProviderAuthObservation(
                ProviderAuthObservationKind.Transient,
                $"'{command}' hit a transient provider error (exit {result.ExitCode}): {Excerpt(text)}",
                SignalTransient);
        if (evidence.Kind == ProviderAccessEvidenceKind.Authenticated)
            return new ProviderAuthObservation(
                ProviderAuthObservationKind.Authenticated,
                $"'{command}' confirmed an active session.",
                SignalOk);
        return Indeterminate(string.IsNullOrWhiteSpace(text)
            ? $"'{command}' returned empty output (exit {result.ExitCode})."
            : $"'{command}' failed without a logout signal (exit {result.ExitCode}): {Excerpt(text)}");
    }

    /// <summary>
    /// Feeds a completed coding process into the same classifier as the idle
    /// probe. Ordinary tool failures are ignored, provider limits become a
    /// limited capability, and only explicit login failures advance the
    /// negative-confirmation counter.
    /// </summary>
    public ProviderAuthStatus RecordProcessResult(
        string cliBinary,
        ProcessResult result,
        string? evidenceId = null,
        bool operatorStopped = false,
        int? signal = null,
        bool hostShutdown = false,
        string? credentialGeneration = null,
        DateTimeOffset? usageRetry = null)
    {
        // A run that exited 0 reached the provider. Its output is agent content
        // (files and docs it read, rate_limit_event warnings), which can contain
        // "rate-limited" or "usage limit" without any limit being hit.
        if (result.ExitCode == 0)
        {
            ProviderAuthCacheEntry? beforeSuccess = null;
            ProviderAuthCacheEntry? recovered = null;
            lock (_sync)
            {
                if (_observed.TryGetValue(cliBinary, out var last)
                    && last.Status.Signal is not (ProviderAccessClassifier.SignInExpiredSignal or ProviderAccessClassifier.InteractiveSignInUnsupportedSignal)
                    && (last.Status.CredentialGeneration is null
                        || last.Status.CredentialGeneration == credentialGeneration))
                {
                    var now = _clock();
                    var expiredLimit = last.Status.Status == Limited
                        && LimitDeadline(last.Status, _unknownLimitTtl) <= now;
                    var ready = last.Status.Status == Ready || expiredLimit;
                    // Working access interrupts any run of explicit logout answers.
                    _observed[cliBinary] = last with { ConsecutiveLogoutSignals = 0, Status = last.Status with
                    {
                        Status = ready ? Ready : last.Status.Status,
                        ObservedAt = expiredLimit ? now : last.Status.ObservedAt,
                        LimitedUntil = expiredLimit ? null : last.Status.LimitedUntil,
                        LastRealSuccessAt = now,
                        Outcome = ProviderProbeOutcome.Healthy,
                        Signal = ready ? SignalOk : last.Status.Signal,
                        ProbeDegraded = ready ? false : last.Status.ProbeDegraded,
                        Detail = ready ? "Same-generation work confirmed provider access." : last.Status.Detail,
                    } };
                    if (expiredLimit)
                    {
                        beforeSuccess = last;
                        recovered = _observed[cliBinary];
                    }
                    _runEvidenceVersions[cliBinary] = _runEvidenceVersions.GetValueOrDefault(cliBinary) + 1;
                    // Working access is the success a recovery request waits for.
                    _realPacing.Remove(cliBinary);
                }
            }
            if (recovered is not null)
                LogTransition(cliBinary, beforeSuccess, recovered, new ProviderAuthObservation(
                    ProviderAuthObservationKind.Authenticated, recovered.Status.Detail));
            // Current() still owns expired-limit and TTL re-probes.
            return Current(cliBinary);
        }
        if (operatorStopped || signal is not null || hostShutdown)
            return Current(cliBinary);

        var evidence = ProviderAccessClassifier.ClassifyRun(
            result.ExitCode,
            result.StdOut,
            result.StdErr,
            observedAt: _clock());
        var expired = RunnerCapabilityProbe.Provider(cliBinary) == "claude"
            && ProviderAccessClassifier.IsClaudeSignInExpired(result.ExitCode, result.StdOut, result.StdErr);
        var source = expired ? _credentialFreshness(cliBinary) : null;
        ProviderAuthObservation? observation = expired
            ? new(ProviderAuthObservationKind.CredentialInvalid,
                source?.SignInKind == ProviderCredentialMonitor.InteractiveClaudeFile
                    ? ProviderAccessClassifier.InteractiveClaudeUnsupported : ProviderAccessClassifier.ClaudeSignInExpiredDetail,
                source?.SignInKind == ProviderCredentialMonitor.InteractiveClaudeFile
                    ? ProviderAccessClassifier.InteractiveSignInUnsupportedSignal : ProviderAccessClassifier.SignInExpiredSignal,
                EffectiveSource: source!.EffectiveSource, CredentialGeneration: source.CredentialGeneration,
                NativeFileShadowed: source.NativeFileShadowed)
            : evidence.Kind switch
        {
            ProviderAccessEvidenceKind.AuthenticationFailure => new ProviderAuthObservation(
                ProviderAuthObservationKind.Unauthorized,
                $"'{RunnerCapabilityProbe.Provider(cliBinary)}' run reported unauthorized access; incident correlation is pending.",
                SignalTransient),
            ProviderAccessEvidenceKind.RateLimited => new ProviderAuthObservation(
                ProviderAuthObservationKind.Limited,
                $"'{RunnerCapabilityProbe.Provider(cliBinary)}' is rate-limited: {Excerpt(evidence.Detail)}",
                SignalLimited,
                LimitedUntil: usageRetry ?? (evidence.ResetTimeReported ? evidence.LimitedUntil : null),
                EvidenceId: SafeEvidenceId(evidenceId),
                EvidenceExcerpt: Excerpt(evidence.Detail)),
            ProviderAccessEvidenceKind.TransientFailure => new ProviderAuthObservation(
                ProviderAuthObservationKind.Transient,
                $"Transient auth error, retrying: {Excerpt(evidence.Detail)}",
                SignalTransient),
            _ => null,
        };
        if (observation is null) return Current(cliBinary);

        ProviderAuthCacheEntry decision;
        ProviderAuthCacheEntry? previous;
        var hasActiveCounterEvidence = false;
        lock (_sync)
        {
            _observed.TryGetValue(cliBinary, out previous);
            if (!expired && previous?.Status.Signal is (ProviderAccessClassifier.SignInExpiredSignal or ProviderAccessClassifier.InteractiveSignInUnsupportedSignal))
                return Annotate(cliBinary, previous.Status);
            // Earlier requests can still be running when the provider refuses a new
            // launch at the usage window. Keep the counter-evidence rule for ambiguous limits.
            var windowRefused = usageRetry.HasValue
                && ProviderRequestRejectionClassifier.IsUsageWindowRefusal(evidence.Detail);
            if (observation.Kind == ProviderAuthObservationKind.Limited && !windowRefused
                && _activeRuns.GetValueOrDefault(cliBinary) > 0)
            {
                hasActiveCounterEvidence = true;
                observation = observation with
                {
                    Kind = ProviderAuthObservationKind.Transient,
                    Detail = $"counter-evidence: another {RunnerCapabilityProbe.Provider(cliBinary)} run is active; "
                             + $"not applying limit from {evidenceId ?? "unknown run"}. {observation.Detail}",
                    Signal = SignalTransient,
                };
            }
            decision = Decide(previous, observation, _negativeConfirmations, _clock(), _unknownLimitTtl);
            if (hasActiveCounterEvidence)
                decision = decision with
                {
                    Status = decision.Status with
                    {
                        Status = Degraded,
                        ProbeDegraded = true,
                        Signal = SignalTransient,
                    },
                };
            _observed[cliBinary] = decision;
            _runEvidenceVersions[cliBinary] = _runEvidenceVersions.GetValueOrDefault(cliBinary) + 1;
        }
        LogTransition(cliBinary, previous, decision, observation);
        lock (_sync) return Annotate(cliBinary, decision.Status);
    }

    public void RecordRunStarted(string cliBinary)
    {
        lock (_sync) _activeRuns[cliBinary] = _activeRuns.GetValueOrDefault(cliBinary) + 1;
    }

    public void RecordRunCompleted(string cliBinary)
    {
        lock (_sync)
        {
            var remaining = _activeRuns.GetValueOrDefault(cliBinary) - 1;
            if (remaining > 0) _activeRuns[cliBinary] = remaining;
            else _activeRuns.Remove(cliBinary);
        }
    }

    private static ProviderAuthObservation Indeterminate(string detail)
        => new(ProviderAuthObservationKind.Indeterminate, detail);

    private static DateTimeOffset LimitDeadline(ProviderAuthStatus status, TimeSpan unknownLimitTtl)
        => status.LimitedUntil ?? status.ObservedAt.Add(unknownLimitTtl);

    private static ProviderAuthStatus ExpireLimit(
        ProviderAuthStatus status, DateTimeOffset observedAt, TimeSpan unknownLimitTtl)
        => status.Status == Limited && LimitDeadline(status, unknownLimitTtl) <= observedAt
            ? status with
            {
                Status = Ready,
                Detail = "unverified: provider limit evidence expired; provider access has not been confirmed.",
                ObservedAt = observedAt,
                LimitedUntil = null,
                ProbeDegraded = true,
                Outcome = ProviderProbeOutcome.Unverified,
                Signal = SignalOk,
                EvidenceId = null,
                EvidenceExcerpt = null,
            }
            : status;

    internal static ProviderAuthCacheEntry Decide(
        ProviderAuthCacheEntry? previous,
        ProviderAuthObservation observation,
        int negativeConfirmations,
        DateTimeOffset observedAt,
        TimeSpan unknownLimitTtl)
    {
        if (observation.Kind == ProviderAuthObservationKind.CredentialInvalid)
            return new ProviderAuthCacheEntry(new ProviderAuthStatus(
                Unavailable, observation.Detail, observedAt, Signal: observation.Signal,
                EffectiveSource: observation.EffectiveSource, CredentialGeneration: observation.CredentialGeneration,
                NativeFileShadowed: observation.NativeFileShadowed, Outcome: ProviderProbeOutcome.CredentialInvalid), 0);
        if (observation.Kind == ProviderAuthObservationKind.Authenticated)
        {
            if (previous?.Status.Status == Limited
                && LimitDeadline(previous.Status, unknownLimitTtl) > observedAt)
            {
                return new ProviderAuthCacheEntry(
                    previous.Status with
                    {
                        Detail = $"Rate-limited until {LimitDeadline(previous.Status, unknownLimitTtl):o}; the login remains valid and recovery will be checked after reset.",
                        ProbeDegraded = false,
                    },
                    0, observedAt);
            }
            return new ProviderAuthCacheEntry(
                new ProviderAuthStatus(
                    Ready,
                    observation.Detail,
                    observedAt,
                    Signal: previous?.Status.EffectiveSource == observation.EffectiveSource
                        && previous.Status.CredentialGeneration == observation.CredentialGeneration
                        && previous.Status.Outcome == ProviderProbeOutcome.Indeterminate
                        && previous.Status.Signal == "indeterminate"
                        ? "indeterminate" : observation.Signal,
                    ExpiresAt: observation.ExpiresAt,
                    CredentialModifiedAt: observation.CredentialModifiedAt,
                    AccessTokenExpiresAt: observation.AccessTokenExpiresAt,
                    ExpiryProvenance: observation.ExpiryProvenance,
                    EffectiveSource: observation.EffectiveSource,
                    NativeFileShadowed: observation.NativeFileShadowed,
                    CredentialGeneration: observation.CredentialGeneration,
                    LastRealSuccessAt: previous?.Status.EffectiveSource == observation.EffectiveSource
                        && previous.Status.CredentialGeneration == observation.CredentialGeneration
                        ? previous.Status.LastRealSuccessAt : null,
                    Outcome: previous?.Status.EffectiveSource == observation.EffectiveSource
                        && previous.Status.CredentialGeneration == observation.CredentialGeneration
                        && previous.Status.Signal is not (ProviderAccessClassifier.SignInExpiredSignal or ProviderAccessClassifier.InteractiveSignInUnsupportedSignal)
                        ? previous.Status.Outcome : ProviderProbeOutcome.Indeterminate),
                0, observedAt);
        }
        if (observation.Kind == ProviderAuthObservationKind.BinaryMissing)
            return new ProviderAuthCacheEntry(
                new ProviderAuthStatus(
                    Unavailable,
                    observation.Detail,
                    observedAt,
                    Signal: "binary-missing"),
                0);
        if (observation.Kind == ProviderAuthObservationKind.Limited)
            return new ProviderAuthCacheEntry(
                new ProviderAuthStatus(
                    Limited,
                    observation.Detail,
                    observedAt,
                    Signal: SignalLimited,
                    LimitedUntil: observation.LimitedUntil,
                    EvidenceId: observation.EvidenceId,
                    EvidenceExcerpt: observation.EvidenceExcerpt,
                    EffectiveSource: observation.EffectiveSource == "unknown"
                        ? previous?.Status.EffectiveSource ?? "unknown" : observation.EffectiveSource,
                    CredentialGeneration: observation.CredentialGeneration ?? previous?.Status.CredentialGeneration),
                0);

        var retained = previous?.Status
            ?? new ProviderAuthStatus(
                Ready,
                "unverified: the auth probe has not confirmed a session yet; binary presence only.",
                observedAt);
        if (observation.Kind is ProviderAuthObservationKind.Indeterminate or ProviderAuthObservationKind.Transient)
            retained = ExpireLimit(retained, observedAt, unknownLimitTtl);
        if (observation.Kind is ProviderAuthObservationKind.Indeterminate
            or ProviderAuthObservationKind.Unauthorized
            or ProviderAuthObservationKind.Transient)
        {
            var effectiveSource = observation.EffectiveSource == "unknown"
                ? retained.EffectiveSource : observation.EffectiveSource;
            var generation = observation.CredentialGeneration ?? retained.CredentialGeneration;
            var sameBinding = effectiveSource == retained.EffectiveSource
                && generation == retained.CredentialGeneration;
            var recentRealSuccess = sameBinding && retained.Status == Ready
                && retained.LastRealSuccessAt is { } lastRealSuccess
                && (previous?.Status.Status != Limited || lastRealSuccess > previous.Status.ObservedAt)
                && observedAt >= lastRealSuccess
                && observedAt - lastRealSuccess < HealthyRealCheckCeiling;
            return new ProviderAuthCacheEntry(
                retained with
                {
                    Detail = previous?.Status.Status == Limited && retained.Status == Ready
                        ? $"{retained.Detail} Probe degraded: {observation.Detail}"
                        : $"probe degraded: {observation.Detail} Retaining last status '{retained.Status}'.",
                    ObservedAt = retained.ObservedAt,
                    ProbeDegraded = true,
                    Outcome = recentRealSuccess && observation.Kind != ProviderAuthObservationKind.Unauthorized
                        ? ProviderProbeOutcome.Healthy
                        : observation.Kind != ProviderAuthObservationKind.Unauthorized
                        && retained.Outcome == ProviderProbeOutcome.Unverified
                        && retained.Status == Ready && sameBinding
                        ? ProviderProbeOutcome.Unverified : ProviderProbeOutcome.Indeterminate,
                    EffectiveSource = effectiveSource,
                    CredentialGeneration = generation,
                    LastRealSuccessAt = sameBinding ? retained.LastRealSuccessAt : null,
                    EvidenceId = null,
                    EvidenceExcerpt = null,
                    Signal = recentRealSuccess && observation.Kind != ProviderAuthObservationKind.Unauthorized
                        ? SignalOk
                        : observation.Kind != ProviderAuthObservationKind.Unauthorized
                        && retained.Outcome == ProviderProbeOutcome.Unverified
                        && retained.Status == Ready && sameBinding
                        ? SignalOk
                        : observation.Kind == ProviderAuthObservationKind.Unauthorized
                            || observedAt - retained.ObservedAt > LastGoodWindow
                            ? "indeterminate"
                            : observation.Kind == ProviderAuthObservationKind.Transient
                                ? SignalTransient : retained.Signal,
                },
                0, observedAt);
        }

        var failures = Math.Min(negativeConfirmations, (previous?.ConsecutiveLogoutSignals ?? 0) + 1);
        if (failures < negativeConfirmations)
            return new ProviderAuthCacheEntry(
                retained with
                {
                    Detail = $"probe degraded: explicit logout confirmation {failures}/{negativeConfirmations}; "
                             + $"retaining last status '{retained.Status}'. {observation.Detail}",
                    ObservedAt = retained.ObservedAt,
                    ProbeDegraded = true,
                    Outcome = ProviderProbeOutcome.Indeterminate,
                    Signal = observedAt - retained.ObservedAt > LastGoodWindow
                        ? "indeterminate" : SignalTransient,
                },
                failures, observedAt);
        return new ProviderAuthCacheEntry(
            new ProviderAuthStatus(
                Unavailable,
                observation.Detail,
                observedAt,
                Signal: SignalSignedOut),
            failures);
    }

    private void LogTransition(
        string cliBinary,
        ProviderAuthCacheEntry? previous,
        ProviderAuthCacheEntry decision,
        ProviderAuthObservation observation)
    {
        Action<string>? log;
        lock (_sync) log = _diagnosticLog;
        if (log is null) return;
        if (previous?.Status.Status == Limited && decision.Status.Status == Ready)
        {
            log($"provider-auth recovered provider={RunnerCapabilityProbe.Provider(cliBinary)} "
                + $"after={decision.Status.ObservedAt - previous.Status.ObservedAt:c} status={Ready} signal={decision.Status.Signal}");
        }
        else if (previous?.Status.Status != decision.Status.Status)
        {
            log(
                $"provider-auth status={decision.Status.Status} binary={cliBinary} "
                + $"until={decision.Status.LimitedUntil?.UtcDateTime:o} "
                + $"evidence={decision.Status.EvidenceId ?? "none"} "
                + $"excerpt={Excerpt(decision.Status.EvidenceExcerpt ?? decision.Status.Detail)}");
        }
        else if (decision.Status.ProbeDegraded)
        {
            log(
                $"runner-provider-auth-probe-degraded binary={cliBinary} "
                + $"outcome={observation.Kind.ToString().ToLowerInvariant()} "
                + $"retainedStatus={decision.Status.Status} "
                + $"logoutConfirmations={decision.ConsecutiveLogoutSignals}/{_negativeConfirmations} "
                + $"detail={observation.Detail}");
        }
    }

    private ProviderAuthStatus PresenceOnly(string cliBinary, bool probeWired)
    {
        var provider = RunnerCapabilityProbe.Provider(cliBinary);
        if (!_executableExists(cliBinary)) return BinaryMissing(cliBinary, provider);
        return new ProviderAuthStatus(
            Ready,
            probeWired
                ? $"unverified: the auth probe for '{provider}' has not answered yet; binary presence only."
                : $"unverified: no auth probe is wired on this host; '{provider}' binary presence only. "
                  + $"See {ConceptPath}.",
            _clock());
    }

    private ProviderAuthStatus BinaryMissing(string cliBinary, string provider)
        => new(
            Unavailable,
            $"CLI binary '{cliBinary}' was not found; provider '{provider}' cannot authenticate a run.",
            _clock());

    /// <summary>
    /// Phrases that mean the question could not be asked, not that the answer was
    /// no - an argument parser rejecting the status subcommand.
    /// </summary>
    private static readonly string[] UnsupportedCommandSignals =
    [
        "unknown command", "unrecognized subcommand", "unrecognised subcommand",
        "unknown option", "unknown flag", "unexpected argument", "invalid choice",
        "no such command", "did you mean", "usage:", "command not found",
    ];

    /// <summary>
    /// Shape of a Claude Code <c>stream-json</c> frame (docs/system/cli/skills/cli-claude.md,
    /// "Stream-json frame catalogue"). A bounded, isolated status command never emits this -
    /// seeing it means the probe's stdout picked up a running agent session instead of an
    /// auth answer (a probe isolation gap), and the content must never be classified or
    /// echoed as if it were the CLI's own status text.
    /// </summary>
    private static readonly Regex AgentStreamFrameSignal = new(
        @"""type""\s*:\s*""(?:system|user|assistant|result|tool_use|tool_result)""",
        RegexOptions.Compiled);

    public static bool LooksLikeAgentStreamOutput(string? text)
        => !string.IsNullOrWhiteSpace(text) && AgentStreamFrameSignal.IsMatch(text);

    public static bool IndicatesNoUsableSession(string? text)
        => ProviderAccessClassifier.Classify(1, text, null).Kind
           == ProviderAccessEvidenceKind.AuthenticationFailure;

    public static bool IndicatesUnsupportedCommand(string? text)
        => Matches(text, UnsupportedCommandSignals);

    private static bool Matches(string? text, string[] signals)
        => !string.IsNullOrWhiteSpace(text)
           && signals.Any(signal => text.Contains(signal, StringComparison.OrdinalIgnoreCase));

    /// <summary>Anything token-shaped is stripped before a detail reaches the board.</summary>
    private static readonly Regex SecretShaped = new(
        @"\b(?:sk-[A-Za-z0-9_\-]{6,}|[A-Za-z0-9_\-]{40,})\b",
        RegexOptions.Compiled);

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    internal static string Excerpt(string? value, int maxChars = 200)
    {
        var single = Whitespace.Replace(value ?? string.Empty, " ").Trim();
        var redacted = SecretShaped.Replace(single, "[redacted]");
        return redacted.Length <= maxChars ? redacted : redacted[..maxChars] + "...";
    }

    private static string? SafeEvidenceId(string? id)
        => id is { Length: > 0 and <= 120 } &&
           id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.')
            ? id : null;

    /// <summary>PATH lookup that also accepts a configured absolute binary path.</summary>
    public static bool ExecutableExists(string cliBinary)
    {
        if (string.IsNullOrWhiteSpace(cliBinary)) return false;
        if (cliBinary.Contains(Path.DirectorySeparatorChar)
            || cliBinary.Contains(Path.AltDirectorySeparatorChar))
        {
            var candidates = OperatingSystem.IsWindows()
                ? new[] { cliBinary, cliBinary + ".exe", cliBinary + ".cmd" }
                : [cliBinary];
            return candidates.Any(File.Exists);
        }
        return RunnerCapabilityProbe.OnPath(cliBinary);
    }
}

internal enum ProviderAuthObservationKind
{
    Authenticated,
    LoggedOut,
    Limited,
    Transient,
    Indeterminate,
    Unauthorized,
    CredentialInvalid,
    BinaryMissing,
}

internal sealed record ProviderAuthObservation(
    ProviderAuthObservationKind Kind,
    string Detail,
    string Signal = ProviderAuthProbe.SignalTransient,
    DateTimeOffset? ExpiresAt = null,
    DateTimeOffset? LimitedUntil = null,
    DateTimeOffset? CredentialModifiedAt = null,
    string? EvidenceId = null,
    string? EvidenceExcerpt = null,
    DateTimeOffset? AccessTokenExpiresAt = null,
    string ExpiryProvenance = "unknown",
    string EffectiveSource = "unknown",
    bool NativeFileShadowed = false,
    string? CredentialGeneration = null);

/// <summary>
/// AGT-3948: when the next real request for one binding may run after one that
/// did not prove access. The delay doubles from
/// <see cref="ProviderAuthProbe.RecoveryBackoffBase"/> up to
/// <see cref="ProviderAuthProbe.RecoveryBackoffCeiling"/>; a reported reset
/// within the ceiling schedules the request at the reset itself.
/// </summary>
internal sealed record RealRequestPacing(
    string? CredentialGeneration,
    string EffectiveSource,
    int Failures,
    DateTimeOffset NotBefore)
{
    public bool SameBinding(ProviderAuthStatus status)
        => status.CredentialGeneration == CredentialGeneration && status.EffectiveSource == EffectiveSource;

    public static RealRequestPacing After(
        RealRequestPacing? previous, ProviderAuthStatus status, DateTimeOffset now, DateTimeOffset? resetAt)
    {
        var failures = (previous is not null && previous.SameBinding(status) ? previous.Failures : 0) + 1;
        var ceiling = ProviderAuthProbe.RecoveryBackoffCeiling;
        var delay = TimeSpan.FromTicks(ProviderAuthProbe.RecoveryBackoffBase.Ticks << Math.Min(failures - 1, 8));
        if (delay > ceiling) delay = ceiling;
        if (resetAt is { } reset && reset > now)
            delay = reset - now < ceiling ? reset - now : ceiling;
        return new(status.CredentialGeneration, status.EffectiveSource, failures, now + delay);
    }
}

internal sealed record ProviderAuthCacheEntry(
    ProviderAuthStatus Status,
    int ConsecutiveLogoutSignals,
    DateTimeOffset? LastAttemptAt = null);

internal sealed record ProviderAuthProcessInvocation(
    string FileName,
    IReadOnlyList<string> Arguments,
    bool LowerPriority);
