extern alias Runner;

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Net.Http.Json;
using System.Net;
using System.Diagnostics;
using AgentStudio.TestSupport;
using AgentStudio.Pipeline;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Xunit;

// Exercise the real runner client against the monolith lease and ingestion routes.
using Contract = AgentStudio.TaskServer.Contracts;
using RClient = Runner::AgentRunner.TaskServerClient;
using RAcquire = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseAcquireRequest;
using RHeartbeat = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseHeartbeatRequest;
using RRelease = AgentStudio.TaskServer.Contracts.RunnerWire.RunLeaseReleaseRequest;
using RClaim = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimRequest;
using RTelemetry = AgentStudio.TaskServer.Contracts.RunnerWire.HostTelemetrySample;
using RClaimStatus = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimStatus;
using RGitCapability = Runner::AgentRunner.RunnerGitCapabilityRequest;
using RLogIngest = AgentStudio.TaskServer.Contracts.RunnerWire.LogIngestRequest;
using RResultPushOutbox = Runner::AgentRunner.MonolithResultPushOutbox;
using RCliLine = AgentStudio.TaskServer.Contracts.RunnerWire.CliOutputLine;
using RArtifactIngest = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactIngestRequest;
using RArtifact = AgentStudio.TaskServer.Contracts.RunnerWire.RunnerArtifactUpload;
using RArtifactIssue = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactTransferIssue;
using RArtifactReport = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactTransferReportRequest;
using RRemoteComplete = AgentStudio.TaskServer.Contracts.RunnerWire.RemoteRunCompletionRequest;
using ROptions = Runner::AgentRunner.RunnerOptions;
using RTaskRunner = Runner::AgentRunner.RemoteTaskRunner;
using RDurableAgentProcess = Runner::AgentRunner.DurableAgentProcess;
using RRemoteCompletionResponse = AgentStudio.TaskServer.Contracts.RunnerWire.RemoteRunCompletionResponse;
using RReviewDaemon = Runner::AgentRunner.RemoteReviewDaemon;
using RReviewStateStore = Runner::AgentRunner.ReviewStateStore;
using RReviewWorkspace = Runner::AgentRunner.RemoteReviewWorkspace;

namespace AgentStudio.Tests;

/// <summary>
/// RM-5 acceptance, proven in-process: the standalone runner's <b>real</b>
/// <see cref="RClient"/> drives one task through the whole remote lifecycle
/// against the <b>real</b> Task Server endpoints hosted by
/// <see cref="WebApplicationFactory{TEntryPoint}"/> — fenced lease → heartbeat →
/// prompt fetch → log ship → artifact upload → out-of-band completion → release.
///
/// <para>
/// This closes the gap the code review flagged: the transport hinges on the
/// RM-3/RM-4 endpoints and record shapes in <c>TaskServer.Contracts</c>,
/// which unit tests on either side cannot prove alone. Here the runner's own
/// HTTP client sends the shared wire records through the
/// server's serialization and endpoint logic, and the task physically re-enters
/// the board in <c>5-human-review</c> with the runner's logs and evidence — the
/// acceptance shape ("result + logs appear in the local board"), minus only the
/// physical Hetzner host, which is a deployment detail the runbook covers.
/// </para>
///
/// <para>
/// The project is named <c>agent-runner-01</c> (the acceptance project) but has
/// no saved runner mode, so the in-process <c>TaskRunnerService</c> stays in
/// manual mode and never races the runner for the seeded card.
/// </para>
/// </summary>
// MachineBound: real server/API, git processes, persisted timestamps, and host
// scheduling make these end-to-end cases intentionally machine-dependent.
[Collection(RemoteRunnerSerialCollection.Name)]
[Trait("Category", "MachineBound")]
[Trait("Category", "ReviewFlaky")]
public sealed partial class RemoteRunnerEndToEndTests : IDisposable
{
    private static readonly JsonSerializerOptions ApiJson = CreateApiJson();
    private const string ProjectName = "agent-runner-01";
    private const string RunnerId = "agent-runner-e2e";
    private const string TaskKey = "AGT-RUNNER-E2E";

    private readonly string _workspace;
    private readonly string _watchPath;

    public RemoteRunnerEndToEndTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "atp-runner-e2e-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspace, "projects", ProjectName);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); }
        catch (Exception ex) { SilentCatch.Note(ex, "Remote runner end-to-end cleanup is best-effort."); }
    }

    private sealed class DelayedRedGate : IBuildTestGateRunner
    {
        private readonly TaskCompletionSource<BuildTestGateRequest> _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BuildTestGateRequest> Started => _started.Task;
        public void Release() => _release.TrySetResult();

        public async Task<BuildTestGateResult> RunAsync(BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles, AgentStudio.Shared.BuildProfile? profile,
            PostStepMode mode, TimeSpan timeout, CancellationToken ct)
        {
            _started.TrySetResult(request);
            await _release.Task.WaitAsync(ct);
            return new BuildTestGateResult(BuildTestGateVerdict.Fail, 1, 10,
                "dotnet test failed", "test gate red", true, false)
            {
                ExpectedSha = request.ExpectedSha,
                TestedSha = request.ExpectedSha,
                GateId = request.GateId,
                FailureKind = BuildTestGateFailureKind.Code,
            };
        }
    }

    private WebApplicationFactory<Program> BuildFactory(
        IAtomicJsonFileWriter? writer = null,
        int? remoteRequeueGraceSeconds = null,
        string? additionalProjectName = null,
        string? additionalWatchPath = null,
        ICliOneShot? summaryOneShot = null,
        string? repositoryPath = null,
        string? primaryProjectName = null,
        string? primaryWatchPath = null,
        Func<DateTime>? authorityNow = null,
        int? remoteClaimFailureBudget = null,
        Func<IServiceProvider, ICauseWaitRelease>? causeWaitReleaseFactory = null,
        ICauseWaitMarkerStore? causeWaitMarkers = null,
        TimeProvider? clock = null,
        IBuildTestGateRunner? gateRunner = null,
        Func<DateTime>? leaseNow = null,
        AgentStudio.Security.RunnerPrincipal? claimingRunner = null,
        LeaseRace? leaseRace = null,
        TimeProvider? shortVersionClock = null) =>
        new WebApplicationFactory<Program>()
            .WithWebHostBuilder(b =>
            {
                b.UseEnvironment("Test");
                // These end-to-end runs exercise the product workers and the
                // startup sweeps (watcher, runner, review evidence projection,
                // journaled continuations), so they keep the production startup.
                b.UseSetting("Startup:HostedServices", "true");
                b.UseSetting("Startup:RepairSweeps", "true");
                if (claimingRunner is not null)
                    b.ConfigureServices(services => services.AddSingleton<IStartupFilter>(
                        new RunnerPrincipalInjection(claimingRunner, "/api/runner/claim")));
                b.ConfigureAppConfiguration((_, cfg) =>
                {
                    var values = new Dictionary<string, string?>
                    {
                        // A runner claim must not depend on the test host's installed CLIs or subscriptions.
                        [AgentStudio.Cli.DemoQuotaSnapshots.ModeKey] = AgentStudio.Cli.DemoQuotaSnapshots.EmptyFixtureMode,
                        ["TaskRepository"] = _workspace,
                        ["WatchPaths:0:Name"] = primaryProjectName ?? ProjectName,
                        ["WatchPaths:0:Path"] = primaryWatchPath ?? _watchPath,
                        ["WatchPaths:0:RootPath"] = repositoryPath ?? _watchPath,
                        ["WatchPaths:0:RepositoryPath"] = repositoryPath ?? _watchPath,
                        ["ReviewDecisionOrchestrator:Enabled"] = "false",
                        ["Runner:RunLiveness:Enabled"] = authorityNow is null ? null : "false",
                        ["Runner:ReviewInfrastructureRetry:Enabled"] = authorityNow is null ? null : "false",
                        ["Runner:RemoteRequeue:GraceSeconds"] =
                            remoteRequeueGraceSeconds?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["Runner:RemoteClaimFailureBudget"] =
                            remoteClaimFailureBudget?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    };
                    if (!string.IsNullOrWhiteSpace(additionalProjectName)
                        && !string.IsNullOrWhiteSpace(additionalWatchPath))
                    {
                        values["WatchPaths:1:Name"] = additionalProjectName;
                        values["WatchPaths:1:Path"] = additionalWatchPath;
                        values["WatchPaths:1:RootPath"] = additionalWatchPath;
                        values["WatchPaths:1:RepositoryPath"] = additionalWatchPath;
                    }
                    cfg.AddInMemoryCollection(values);
                });
                b.ConfigureTestServices(services =>
                {
                    // Repeated claims must be independent of the host's live CLI credentials.
                    services.RemoveAll<AgentStudio.Cli.IQuotaProbe>();
                    // These tests count model calls. A test that wants the short
                    // version worker passes the clock that paces it. A host started
                    // with Startup:HostedServices=false never registers the worker.
                    foreach (var worker in services.Where(service => service.ServiceType == typeof(IHostedService)
                        && service.ImplementationType == typeof(AgentStudio.Tasks.CardShortVersionWorker)).ToArray())
                        services.Remove(worker);
                    if (shortVersionClock is not null)
                        services.AddSingleton<IHostedService>(sp => ActivatorUtilities
                            .CreateInstance<AgentStudio.Tasks.CardShortVersionWorker>(sp, shortVersionClock));
                    if (leaseRace is not null)
                        services.AddSingleton<AgentStudio.Cli.IModelSelectionService>(sp => new LeaseRaceSelection(
                            sp.GetRequiredService<AgentStudio.Cli.ModelSelectionService>(),
                            sp.GetRequiredService<RunLeaseService>, leaseRace));
                    if (gateRunner is not null)
                    {
                        services.RemoveAll<IBuildTestGateRunner>();
                        services.AddSingleton(gateRunner);
                    }
                    if (writer is not null)
                        services.AddSingleton<IAtomicJsonFileWriter>(writer);
                    if (causeWaitReleaseFactory is not null)
                        services.AddSingleton(causeWaitReleaseFactory);
                    if (causeWaitMarkers is not null)
                        services.AddSingleton(causeWaitMarkers);
                    if (clock is not null)
                        services.AddSingleton(clock);
                    if (summaryOneShot is not null)
                    {
                        services.AddSingleton(sp => new CliOneShotRegistry([summaryOneShot],
                            modelSelection: shortVersionClock is null
                                ? null : sp.GetRequiredService<AgentStudio.Cli.IModelSelectionService>()));
                    }
                    if (authorityNow is not null)
                    {
                        services.RemoveAll<AttemptAuthorityService>();
                        services.AddSingleton(sp => new AttemptAuthorityService(
                            sp.GetRequiredService<IConfiguration>(),
                            sp.GetRequiredService<ILogger<AttemptAuthorityService>>(),
                            authorityNow,
                            sp.GetRequiredService<IAtomicJsonFileWriter>()));
                    }
                    if (leaseNow is not null)
                    {
                        services.RemoveAll<RunLeaseService>();
                        services.AddSingleton(sp => new RunLeaseService(
                            sp.GetRequiredService<ILogger<RunLeaseService>>(),
                            sp.GetRequiredService<AttemptAuthorityService>(), leaseNow));
                        services.RemoveAll<AgentStudio.Runner.RemoteRunStopRequestStore>();
                        services.AddSingleton(new AgentStudio.Runner.RemoteRunStopRequestStore(
                            _workspace, leaseNow));
                    }
                });
            });

    /// <summary>
    /// AGT-2850 fixture: the queued Haiku summary one-shot dies with the load
    /// throttle's <see cref="TaskCanceledException"/> for the first
    /// <c>cancelledCalls</c> summary calls, then recovers.
    /// </summary>
    private sealed class CancellingSummaryOneShot(int cancelledCalls) : ICliOneShot
    {
        private readonly object _gate = new();

        public string CliType => CliTypes.Claude;

        public int SummaryCalls { get; private set; }

        public Task<CliOneShotResult> RunAsync(
            CliOneShotRequest request,
            CancellationToken ct = default)
        {
            var isSummary = string.Equals(
                request.Source,
                AdHocUsageSources.SummaryGeneration,
                StringComparison.Ordinal);
            bool cancel;
            lock (_gate)
            {
                if (isSummary) SummaryCalls++;
                cancel = isSummary && SummaryCalls <= cancelledCalls;
            }
            if (cancel) throw new TaskCanceledException("A task was canceled.");

            const string markdown = """
                # Status

                - Result: Success
                - Case: bugfix
                - Duration: Unknown

                ## Overview

                - Problem: A saturated host refused the Result summary.
                - Solution: Done and verified by the remote result fixture.

                ## What Was Done

                - Published the owed summary from the queued retry.

                ## Open Items

                - None.
                """;
            var requestedAt = DateTime.UtcNow;
            var completedAt = requestedAt.AddMilliseconds(1);
            return Task.FromResult(new CliOneShotResult(
                Ok: true,
                ExitCode: 0,
                Stdout: markdown,
                Stderr: string.Empty,
                Duration: TimeSpan.FromMilliseconds(1),
                ParsedText: markdown,
                Usage: null,
                RichUsage: null,
                Latency: new AgentMessageLatency(
                    RequestedAt: requestedAt,
                    CompletedAt: completedAt,
                    TotalMs: 1),
                Error: null));
        }
    }

    private sealed class StubSummaryOneShot : ICliOneShot
    {
        private readonly object _gate = new();
        private readonly Queue<bool> _outcomes;
        private bool _lastOutcome;

        public StubSummaryOneShot(params bool[] outcomes)
        {
            _outcomes = new Queue<bool>(outcomes.Length == 0 ? [true] : outcomes);
            _lastOutcome = _outcomes.Last();
        }

        public string CliType => CliTypes.Claude;

        public int Calls { get; private set; }

        public Task<CliOneShotResult> RunAsync(
            CliOneShotRequest request,
            CancellationToken ct = default)
        {
            var isSummary = string.Equals(
                request.Source,
                AdHocUsageSources.SummaryGeneration,
                StringComparison.Ordinal);
            bool succeed;
            lock (_gate)
            {
                if (isSummary)
                {
                    Calls++;
                    if (_outcomes.Count > 0) _lastOutcome = _outcomes.Dequeue();
                    succeed = _lastOutcome;
                }
                else
                {
                    succeed = _lastOutcome;
                }
            }
            const string markdown = """
                # Status

                - Result: Success
                - Case: bugfix
                - Duration: Unknown

                ## Overview

                - Problem: The remote task needed a durable result protocol.
                - Solution: Done and verified by the remote result fixture.

                ## What Was Done

                - Uploaded all remote evidence before teardown.

                ## Open Items

                - None.
                """;
            var requestedAt = DateTime.UtcNow;
            var completedAt = requestedAt.AddMilliseconds(1);
            return Task.FromResult(new CliOneShotResult(
                Ok: succeed,
                ExitCode: succeed ? 0 : 1,
                Stdout: succeed ? markdown : string.Empty,
                Stderr: succeed ? string.Empty : isSummary ? "summary fixture failed" : "not a summary fixture",
                Duration: completedAt - requestedAt,
                ParsedText: succeed ? markdown : string.Empty,
                Usage: null,
                RichUsage: null,
                Latency: new AgentMessageLatency(
                    RequestedAt: requestedAt,
                    CompletedAt: completedAt,
                    TotalMs: 1),
                Error: succeed ? null : isSummary ? "summary fixture failed" : "not a summary fixture"));
        }
    }

    private ReviewAttemptDto SeedReviewAttempt(
        IServiceProvider services,
        bool includeResultEnvelope,
        string taskKey = TaskKey,
        Contract.ReviewPlanDto? plan = null,
        string seed = "",
        string resultSha = "589c462f589c462f589c462f589c462f589c462f")
    {
        const string baseSha = "4136f00d4136f00d4136f00d4136f00d4136f00d";
        const string repositoryUrl = "https://example.invalid/agent-studio.git";
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(repositoryUrl)!;
        var authority = services.GetRequiredService<AttemptAuthorityService>();
        var run = authority.AcquireRun(
            taskKey,
            repositoryId,
            null,
            RunnerId,
            "coding-host",
            120,
            "seed-review-run" + seed).RunAttempt!;
        var envelope = includeResultEnvelope
            ? new Contract.ImmutableResultEnvelope(
                repositoryId,
                run.AttemptId,
                baseSha,
                resultSha,
                "refs/heads/agent-studio/results/review-budget",
                null,
                "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                RepositoryUrl: repositoryUrl)
            : null;
        var settled = authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId,
                run.LastFence,
                run.AuthorityEpoch,
                "seed-review-completion" + seed),
            Outcome = "done",
            ResultSha = resultSha,
            ResultEnvelope = envelope,
        });
        Assert.True(settled.Accepted);
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey,
            repositoryId,
            resultSha,
            run.AttemptId,
            "requirements",
            "policy",
            [],
            "seed-review-attempt" + seed,
            RepositoryUrl: repositoryUrl,
            Plan: plan));
        Assert.True(created.Accepted);
        return created.ReviewAttempt!;
    }

    /// <summary>
    /// The review registration a current review host sends
    /// (<c>RunnerCapabilityProbe.ReviewRegistrationCapabilities</c>). Since the
    /// versioned review library, a plan built by <c>RemoteReviewPlanBuilder</c>
    /// is sealed as library version 1, and only an executor that registered
    /// <c>review:library-step:v1</c> plus the CLI and provider keys of its
    /// semantic aspects (Codex by default) can claim it.
    /// </summary>
    private static readonly string[] ReviewExecutorCapabilities =
    [
        Contract.ReviewCapabilities.ReviewExecutor,
        Contract.ReviewCapabilities.BaselineComparison,
        Contract.ReviewCapabilities.DependencyPreparation,
        Contract.ReviewCapabilities.GitMaterialization,
        Contract.ReviewCapabilities.SemanticReview,
        Contract.ReviewCapabilities.LibraryStepV1,
        Contract.ReviewCapabilities.ToolStepDependencies,
        Contract.CapabilityProtocol.CliExecution(CliTypes.Codex),
        Contract.CapabilityProtocol.ProviderAuthentication(CliTypes.Codex),
    ];

    internal static async Task RegisterReviewExecutorAsync(
        HttpClient http,
        string runnerId,
        string instanceId)
    {
        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{runnerId}",
            new Contract.RegisterRunnerRequest(
                runnerId,
                "review-host",
                instanceId,
                "1.0.0",
                Contract.TaskServerProtocol.Current,
                ReviewExecutorCapabilities));
        registration.EnsureSuccessStatusCode();
        var registered = (await registration.Content.ReadFromJsonAsync<Contract.RunnerDto>())!;
        await AdvertiseCheckoutReadAsync(http, runnerId, instanceId, registered.LastSeenAt);
    }

    /// <summary>
    /// AGT-4429: a plan with a Codex step is claimed only by a host that proved
    /// Codex can read the review checkout there.
    /// </summary>
    private static async Task AdvertiseCheckoutReadAsync(
        HttpClient http, string runnerId, string instanceId, DateTime observedAt)
    {
        var capability = await http.PutAsJsonAsync($"/api/v1/runners/{runnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(runnerId, instanceId,
                Contract.CapabilityProtocol.CurrentSchemaVersion, observedAt, 300, 1,
                [new Contract.AdvertisedCapabilityDto(Contract.ReviewCapabilities.CodexCheckoutRead, "review", "ready")]));
        capability.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// One green candidate evidence row per sealed plan command. A Pass report
    /// on a library-version-1 plan must account for every required step and
    /// echo its envelope, or the report is refused as a step digest mismatch.
    /// </summary>
    private static Contract.ReviewCommandEvidenceDto[] SealedPlanEvidence(Contract.ReviewClaimResponse claim)
    {
        var lease = claim.Lease!;
        var subject = claim.Subject!;
        return subject.Plan.Commands
            .Select(command => new Contract.ReviewCommandEvidenceDto(
                command.StepId,
                command.Aspect,
                command.FileName,
                command.Arguments,
                subject.ExpectedResultSha,
                subject.ExpectedResultSha,
                new string('c', 40),
                lease.AcquiredAt,
                lease.AcquiredAt,
                0,
                null,
                new string('d', 64),
                new string('e', 64),
                ExecutionKind: command.ExecutionKind,
                ExecutorId: lease.ExecutorId,
                HostId: lease.HostId,
                AttemptId: lease.AttemptId,
                LibraryStep: command.LibraryStep))
            .ToArray();
    }

    /// <summary>
    /// One pass verdict per planned aspect. AGT-4691: a report without a verdict
    /// for a planned content aspect settles as review infrastructure, not as Pass.
    /// </summary>
    private static Contract.ReviewVerdictDto[] PassingPlanVerdicts(Contract.ReviewClaimResponse claim)
        => claim.Subject!.Plan.Commands
            .Select(command => command.Aspect)
            .Distinct(StringComparer.Ordinal)
            .Select(aspect => new Contract.ReviewVerdictDto(aspect, "pass", "Verified", $"{aspect} passed."))
            .ToArray();

    /// <summary>
    /// Reports a review and waits for the server's own answer. That answer comes
    /// after the merge of a passed delivery. The runner client stops waiting
    /// after ten seconds and replays, so on a loaded host it cannot show the
    /// lane the first answer names.
    /// </summary>
    private static async Task<Contract.ReviewReportDto> ReportReviewUntilSettledAsync(
        HttpClient http, string attemptId, Contract.ReviewReportRequest report, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync($"/api/v1/reviews/attempts/{attemptId}/report", report, ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(ct));
        return (await response.Content.ReadFromJsonAsync<Contract.ReviewReportDto>(ct))!;
    }

    private static Contract.ReviewReportRequest InfrastructureReport(
        Contract.ReviewClaimResponse claim,
        string runnerId,
        string instanceId,
        string idempotencyKey,
        string failureClassification = "SnapshotUnavailable",
        string summary = "The immutable snapshot was unavailable.")
    {
        return new Contract.ReviewReportRequest(
            runnerId,
            instanceId,
            claim.Lease!.LeaseId,
            claim.Lease.Fence,
            idempotencyKey,
            "ReviewInfra",
            failureClassification,
            summary,
            new Contract.ReviewWorkspaceProofDto(
                claim.Subject!.RepositoryId,
                claim.Subject.ExpectedResultSha,
                claim.Subject.ExpectedResultSha,
                "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                false,
                false,
                "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
                claim.Lease.ResourceNamespace),
            new Contract.ReviewEnvironmentDto(
                "review-host",
                runnerId,
                instanceId,
                "linux",
                "x64",
                "10.0",
                new Dictionary<string, string>(),
                new Dictionary<string, string>()),
            [],
            [],
            [],
            claim.Lease.AuthorityEpoch);
    }

    private static async Task<AgentStudio.TaskServer.Contracts.RunnerWire.RunnerClaimResponse> ClaimWithSuccessfulPreflightAsync(
        RClient client,
        RClaim request)
    {
        var offered = await client.ClaimAsync(request, CancellationToken.None);
        Assert.Equal(RClaimStatus.PreflightRequired, offered.Status);
        Assert.False(string.IsNullOrWhiteSpace(offered.ProjectId));
        Assert.False(string.IsNullOrWhiteSpace(offered.RepositoryUrl));
        Assert.False(string.IsNullOrWhiteSpace(offered.RegistrationFingerprint));

        return await client.ClaimAsync(WithPreflight(request, offered), CancellationToken.None);
    }

    private static async Task<string> RegisterCodingRunnerAsync(
        RClient client,
        HttpClient http,
        CancellationToken ct = default,
        IReadOnlyDictionary<string, string>? cliStatuses = null,
        DateTime? advertisedAt = null,
        IReadOnlyDictionary<string, string>? cliVersions = null)
    {
        var clientId = await client.RegisterAsync(ProjectName, "service", ct);
        var instanceId = $"{Environment.MachineName}:{Environment.ProcessId}";
        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}",
            new Contract.RegisterRunnerRequest(
                ProjectName,
                "test-host",
                instanceId,
                "1.0.0",
                Contract.TaskServerProtocol.Current,
                [Contract.ReviewCapabilities.CodingExecutor]),
            ct);
        registration.EnsureSuccessStatusCode();
        await AdvertiseCodingCapabilitiesAsync(
            http,
            cliStatuses
            ?? new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["claude"] = "ready",
                ["codex"] = "ready",
            },
            advertisedAt,
            cliVersions,
            ct);
        return clientId;
    }

    private static async Task AdvertiseCodingCapabilitiesAsync(
        HttpClient http,
        IReadOnlyDictionary<string, string> cliStatuses,
        DateTime? advertisedAt = null,
        IReadOnlyDictionary<string, string>? cliVersions = null,
        CancellationToken ct = default)
    {
        // Standard coding hosts offer both providers' current automatic routes.
        // Tests for older releases supply their own advertised versions.
        cliVersions ??= new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CliTypes.Claude] = Contract.ClaudeCliRelease.MinimumVersionForModel(ModelIds.ClaudeOpus56)!,
            [CliTypes.Codex] = Contract.CodexCliRelease.Gpt62MinimumVersion,
        };
        var capabilities = new List<Contract.AdvertisedCapabilityDto>
        {
            new(Contract.CapabilityProtocol.CodingExecutor, "executor"),
            new(Contract.CapabilityProtocol.GitFetch, "source"),
            new(Contract.CapabilityProtocol.GitPush, "source"),
            new(Contract.CapabilityProtocol.RepositoryAccess, "source"),
            new(Contract.CapabilityProtocol.Disk, "foundation"),
            new(Contract.CapabilityProtocol.TaskServerConnectivity, "foundation"),
        };
        foreach (var (cliType, status) in cliStatuses)
        {
            capabilities.Add(new Contract.AdvertisedCapabilityDto(
                Contract.CapabilityProtocol.CliExecution(cliType),
                "cli-execution",
                status,
                Version: cliVersions is not null && cliVersions.TryGetValue(cliType, out var version)
                    ? version
                    : null));
            capabilities.Add(new Contract.AdvertisedCapabilityDto(
                Contract.CapabilityProtocol.ProviderAuthentication(cliType),
                "provider-auth",
                status));
        }
        foreach (var (provider, model) in new[]
                 {
                     (CliTypes.Codex, ModelIds.Gpt62Sol),
                     (CliTypes.Codex, ModelIds.Gpt6Sol),
                     (CliTypes.Codex, ModelIds.Gpt56Sol),
                     (CliTypes.Codex, ModelIds.Gpt55),
                     (CliTypes.Claude, ModelIds.ClaudeOpus48),
                 })
            if (cliVersions?.ContainsKey(provider) == true && cliStatuses.TryGetValue(provider, out var status))
                capabilities.Add(new Contract.AdvertisedCapabilityDto(
                    Contract.CapabilityProtocol.ModelAcceptance(provider, model), "model-acceptance", status));
        if (cliStatuses.TryGetValue(CliTypes.Claude, out var claudeStatus)
            && cliVersions?.TryGetValue(CliTypes.Claude, out var installed) == true)
            foreach (var model in Contract.ClaudeCliRelease.VersionGatedModels)
                capabilities.Add(new Contract.AdvertisedCapabilityDto(
                    Contract.CapabilityProtocol.ModelAcceptance(CliTypes.Claude, model), "model-acceptance",
                    Contract.ClaudeCliRelease.Offers(model, installed) ? claudeStatus : "unavailable"));
        var response = await http.PutAsJsonAsync(
            $"/api/v1/runners/{RunnerId}/capabilities",
            new Contract.CapabilityAdvertisementRequest(
                RunnerId,
                $"{Environment.MachineName}:{Environment.ProcessId}",
                Contract.CapabilityProtocol.CurrentSchemaVersion,
                advertisedAt ?? DateTime.UtcNow,
                180,
                DateTime.UtcNow.Ticks,
                capabilities),
            ct);
        response.EnsureSuccessStatusCode();
    }

    private static JsonSerializerOptions CreateApiJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    private static async Task AddRepositoryUrlAsync(
        HttpClient http,
        string repositoryUrl,
        string projectId = "PROJ-001")
    {
        var response = await http.PostAsJsonAsync(
            $"/api/projects/{projectId}/urls",
            new { label = "repo", url = repositoryUrl });
        response.EnsureSuccessStatusCode();
    }

    private static async Task AssignRemoteAsync(
        HttpClient http,
        string projectName = ProjectName)
    {
        var assignment = await http.PutAsJsonAsync(
            $"/api/projects/{projectName}/execution-runner",
            new { executionRunner = ProjectName, remoteExecutionEnabled = true });
        assignment.EnsureSuccessStatusCode();
    }

    private ROptions RunnerOptions(
        string cliBin,
        int hostMaxParallelism = 1,
        string? claudeCliBin = null) => new()
    {
        ServerUrl = "http://in-process",
        RunnerId = RunnerId,
        RunnerName = ProjectName,
        Hostname = Environment.MachineName,
        BackendName = "remote-runner",
        WorkDir = Path.Combine(_workspace, "remote-runner-work"),
        StateDir = Path.Combine(_workspace, "remote-runner-work", ".runner-state"),
        BaseBranch = "main",
        CliType = cliBin.Contains("codex", StringComparison.OrdinalIgnoreCase) ? "codex" : "claude",
        ClaudeCliBin = claudeCliBin ?? cliBin,
        TtlSeconds = 120,
        HeartbeatSeconds = 30,
        RunTimeoutSeconds = 30,
        HostMaxParallelism = hostMaxParallelism,
        PollSeconds = 1,
    };

    /// <summary>
    /// AGT-5331: a direct lease start needs a card in Progress. Boot adoption
    /// requeues a seeded Progress card that has no run, and a failed delivery
    /// returns the card to Ready. The claim would move it back; this does.
    /// </summary>
    private void StartInProgress(WebApplicationFactory<Program> factory, string key, string? watchPath = null)
    {
        var path = watchPath ?? _watchPath;
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(key, path)!;
        if (card.State == TaskStates.Progress) return;
        var move = factory.Services.GetRequiredService<TaskStateMachine>().MoveJob(
            card.Id, TaskStates.Progress, path, expectedSourceState: TaskStates.Ready);
        Assert.Equal(MoveJobStatus.Success, move.Status);
    }

    private void SeedTask(
        string state, string key, string title, string promptBody,
        string kind = TaskKinds.Task, string? cliType = null, string? model = null,
        string? thinkingLevel = null, string? watchPath = null, int order = 1,
        DateTime? enteredLaneAt = null, string? publicKey = null, bool? requiresIntegration = null)
    {
        var dir = Path.Combine(watchPath ?? _watchPath, state, key);
        Directory.CreateDirectory(dir);
        var task = new Dictionary<string, object?> { ["id"] = key };
        if (publicKey is not null) task["key"] = publicKey;
        task["title"] = title;
        task["state"] = state;
        task["order"] = order;
        task["agent"] = cliType ?? "claude";
        task["kind"] = kind;
        task["cliType"] = cliType;
        task["model"] = model;
        task["thinkingLevel"] = thinkingLevel;
        task["enteredLaneAt"] = enteredLaneAt ?? DateTime.UtcNow;
        if (requiresIntegration is not null) task["requiresIntegration"] = requiresIntegration;
        File.WriteAllText(Path.Combine(dir, "task.json"), JsonSerializer.Serialize(task));
        File.WriteAllText(Path.Combine(dir, "prompt.md"), promptBody);
        File.WriteAllText(Path.Combine(dir, "status.md"), "Result: pending.");
    }

    private async Task<string> SeedOriginAsync()
    {
        var origin = Path.Combine(_workspace, "origin.git");
        var seed = Path.Combine(_workspace, "origin-seed");
        // Pin the bare HEAD: without it the origin's default branch is whatever
        // the host's init.defaultBranch says, and a clone then may or may not
        // auto-check-out "main" (Git for Windows configures "main" system-wide,
        // stock git still defaults to "master").
        await GitAsync(_workspace, "init", "--bare", "--initial-branch=main", origin);
        await GitAsync(_workspace, "init", seed);
        await File.WriteAllTextAsync(Path.Combine(seed, "README.md"), "seed");
        await GitAsync(seed, "add", "--all");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "seed");
        await GitAsync(seed, "branch", "-M", "main");
        await GitAsync(seed, "remote", "add", "origin", origin);
        await GitAsync(seed, "push", "-u", "origin", "main");
        return origin;
    }

    /// <summary>Idle host: the review-slot admission gate opens.</summary>
    private static RTelemetry IdleHostTelemetry(int activeSlots) => new(
        DateTime.UtcNow, 1, 0.0, 0.0, 0.0, 1_000_000_000, 64_000_000_000,
        0, 0, 0, 0, Environment.ProcessorCount, activeSlots);

    /// <summary>One full load per core: the admission gate closes.</summary>
    private static RTelemetry BusyHostTelemetry(int activeSlots) => new(
        DateTime.UtcNow, 100, Environment.ProcessorCount, Environment.ProcessorCount,
        Environment.ProcessorCount, 32_000_000_000, 64_000_000_000,
        0, 0, 0, 0, Environment.ProcessorCount, activeSlots);

    /// <summary>
    /// A review-plan command that appends one line to a file. The plan carries
    /// a concrete executable, and the production plans name the Linux review
    /// host's <c>/bin/sh</c> - which does not exist on the Windows dev host
    /// this MachineBound class also runs on, where the always-present
    /// <c>powershell.exe</c> stands in.
    /// </summary>
    private static Contract.ReviewCommandDto AppendLineCommand(
        string stepId, string path, string line)
        => OperatingSystem.IsWindows()
            ? new Contract.ReviewCommandDto(
                stepId,
                "build-tests",
                "powershell",
                ["-NoProfile", "-Command", $"Add-Content -LiteralPath '{path}' -Value '{line}'"])
            : new Contract.ReviewCommandDto(
                stepId,
                "build-tests",
                "/bin/sh",
                ["-c", $"printf '{line}\\n' >> '{path}'"]);

    /// <summary>
    /// Like <see cref="AppendLineCommand"/> but parks until
    /// <paramref name="awaitedFile"/> exists first - the in-flight command a
    /// daemon restart must adopt rather than repeat.
    /// </summary>
    private static Contract.ReviewCommandDto AwaitFileThenAppendLineCommand(
        string stepId, string awaitedFile, string path, string line)
        => OperatingSystem.IsWindows()
            ? new Contract.ReviewCommandDto(
                stepId,
                "build-tests",
                "powershell",
                [
                    "-NoProfile",
                    "-Command",
                    $"while (-not (Test-Path -LiteralPath '{awaitedFile}')) {{ Start-Sleep -Milliseconds 50 }}; "
                    + $"Add-Content -LiteralPath '{path}' -Value '{line}'",
                ])
            : new Contract.ReviewCommandDto(
                stepId,
                "build-tests",
                "/bin/sh",
                [
                    "-c",
                    $"while [ ! -f '{awaitedFile}' ]; do sleep 0.05; done; "
                    + $"printf '{line}\\n' >> '{path}'",
                ]);

    private ROptions ReviewRunnerOptions(
        string runnerId,
        int hostMaxParallelism = 1,
        double claimMaxLoadPerCore = 1.5,
        string? codexCliBin = null) => new()
    {
        ServerUrl = "http://in-process",
        RunnerId = runnerId,
        RunnerName = runnerId,
        Hostname = "review-host",
        BackendName = "remote-review",
        Role = "review",
        WorkDir = Path.Combine(_workspace, "coding-work-not-used"),
        ReviewWorkDir = Path.Combine(_workspace, "review-work"),
        StateDir = Path.Combine(_workspace, "review-state"),
        BaseBranch = "main",
        ClaudeCliBin = "unused",
        CodexCliBin = codexCliBin ?? "codex",
        TtlSeconds = 120,
        HeartbeatSeconds = 1,
        RunTimeoutSeconds = 30,
        HostMaxParallelism = hostMaxParallelism,
        PollSeconds = 1,
        ClaimMaxLoadPerCore = claimMaxLoadPerCore,
    };

    /// <summary>
    /// Reads all lines, or null while another process still holds the file
    /// (the marker writer's own handle, for the instant of the append).
    /// </summary>
    private static string[]? TryReadAllLines(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return File.ReadAllLines(path);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static Task WaitUntilAsync(
        Func<bool> condition,
        string failure,
        int attempts = 200)
        => WaitUntilAsync(condition, () => failure, attempts);

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        Func<string> failure,
        int attempts = 200,
        int delayMs = 50)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (condition()) return;
            await Task.Delay(delayMs);
        }
        Assert.Fail(failure());
    }

    /// <summary>
    /// task.json is written without a naming policy, so persisted commit entries
    /// keep their CLR casing while the HTTP projection is camelCase. Reading the
    /// card directly has to tolerate both.
    /// </summary>
    private static string? CommitField(JsonElement commit, string name, string cardJson)
    {
        foreach (var property in commit.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value.GetString();
        }
        Assert.Fail($"Persisted commit has no '{name}' field: {cardJson}");
        return null;
    }

    private static async Task<LocalGitResult> GitAsync(
        string cwd, params string[] args)
        => await GitAsync(cwd, args, allowFailure: false);

    private static async Task<LocalGitResult> GitAsync(
        string cwd, string[] args, bool allowFailure)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (!allowFailure && process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr}");
        return new LocalGitResult(process.ExitCode, stdout, stderr);
    }

    private void SetCardIntegrationBranch(string state, string integrationBranch)
    {
        var path = Path.Combine(_watchPath, state, TaskKey, "task.json");
        var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            File.ReadAllText(path))!;
        fields["integrationBranch"] = JsonSerializer.SerializeToElement(integrationBranch);
        File.WriteAllText(path, JsonSerializer.Serialize(fields));
    }

    private string? ReadCardIntegrationBranch(string state)
    {
        var path = Path.Combine(_watchPath, state, TaskKey, "task.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.TryGetProperty("integrationBranch", out var value)
            ? value.GetString()
            : null;
    }

    private List<JsonElement> ReadTimeline(string state)
    {
        var path = Path.Combine(_watchPath, state, TaskKey, "logs", "timeline.jsonl");
        return ReadTimelineAt(path);
    }

    private static List<JsonElement> ReadTimelineAt(string jobFolderOrTimelinePath)
    {
        var path = jobFolderOrTimelinePath.EndsWith("timeline.jsonl", StringComparison.OrdinalIgnoreCase)
            ? jobFolderOrTimelinePath
            : Path.Combine(jobFolderOrTimelinePath, "logs", "timeline.jsonl");
        if (!File.Exists(path)) return [];
        return File.ReadAllLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();
    }

    /// <summary>
    /// The report endpoint checks lease expiry against the wall clock, so a
    /// fake authority clock in these tests starts at it.
    /// </summary>
    private static DateTime WallClockNow() => DateTime.UtcNow;

    private static int CountLines(string text, string prefix) => text
        .Split('\n')
        .Count(line => line.StartsWith(prefix, StringComparison.Ordinal));

        }

internal sealed record LocalGitResult(int ExitCode, string StdOut, string StdErr);
