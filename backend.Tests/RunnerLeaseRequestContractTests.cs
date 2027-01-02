extern alias Runner;

using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

using AgentStudio.TaskServer.Contracts;
using AgentStudio.Shared;
using Xunit;

using RunnerClient = Runner::AgentRunner.TaskServerClient;
using LegacyArtifactIngestRequest = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactIngestRequest;
using Server = AgentStudio.TaskServer.Contracts;
using VersionedArtifactIngestRequest = AgentStudio.TaskServer.Contracts.ArtifactIngestRequest;

namespace AgentStudio.Tests;

public sealed class RunnerLeaseRequestContractTests
{
    private static readonly DateTime ObservedAt = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions WireJson = RunnerClient.Json;
    private static readonly JsonSerializerOptions StrictWireJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private sealed record LegacyReviewHeartbeat(string LeaseId, int? CodexSteps);

    [Fact]
    public void Review_heartbeat_keeps_the_total_for_older_servers_and_accepts_older_hosts()
    {
        var request = new ReviewLeaseRenewRequest("worker", "instance", "lease", 1, "heartbeat",
            CodexSteps: 3, CodexWaitingSteps: 1);
        var options = RunnerClient.RequestJson(typeof(ReviewLeaseRenewRequest));
        var current = JsonSerializer.SerializeToElement(request, options);
        Assert.Equal(1, current.GetProperty("codexWaitingSteps").GetInt32());
        Assert.Equal(new LegacyReviewHeartbeat("lease", 3), current.Deserialize<LegacyReviewHeartbeat>(WireJson));

        var previous = request with { CodexWaitingSteps = null };
        var legacy = JsonSerializer.SerializeToElement(previous, options);
        Assert.False(legacy.TryGetProperty("codexWaitingSteps", out _));
        Assert.Equal(previous, legacy.Deserialize<ReviewLeaseRenewRequest>(WireJson));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Monolith_reads_runner_claim_fields(bool includeTelemetry)
    {
        var request = new RunnerClaimRequest(
            "runner-1", "Runner 1", "runner-host", 42, "remote-runner",
            RequestedTtlSeconds: 120,
            Telemetry: includeTelemetry ? Telemetry() : null,
            AvailableSlots: 2,
            ActiveSlots: 1,
            IdempotencyKey: "claim-1",
            ActiveTaskKeys: ["AGT-1"],
            Inventory: Inventory(),
            ProjectPreflight: new("PROJ-1", "fingerprint", true, "checked", ObservedAt,
                "https://example.test/fetch", "https://example.test/push"),
            EffectiveMaxParallelism: 4,
            EffectiveMaxParallelismAppliedAt: ObservedAt,
            BootstrapMaxParallelism: 3,
            CapabilityInstanceId: "instance-1",
            RequiredCapabilities: ["coding-executor"],
            RepositoryCredentialGeneration: "generation-1",
            EnforcesWebAccess: true, CodexResultsWrite: new(false, "Sandbox unavailable."));

        var sent = AssertReadsAllFields(request, typeof(RunnerClaimRequest));
        AssertPropertyNames(sent, """
            runnerId runnerName hostname pid backendName requestedTtlSeconds telemetry availableSlots activeSlots
            idempotencyKey activeTaskKeys inventory projectPreflight effectiveMaxParallelism
            effectiveMaxParallelismAppliedAt bootstrapMaxParallelism capabilityInstanceId requiredCapabilities
            repositoryCredentialGeneration enforcesWebAccess codexResultsWrite
            """);
    }

    [Fact]
    public void Monolith_reads_runner_heartbeat_fields()
    {
        var request = new RunLeaseHeartbeatRequest(
            "AGT-1", "lease-1", 2, "runner-1",
            RequestedTtlSeconds: 120,
            AttemptId: "run-1",
            AuthorityEpoch: 3,
            IdempotencyKey: "renew-1",
            Inventory: Inventory(),
            StartedPromptSha256: new string('a', 64),
            Finalizing: true,
            CodingBaseCommit: new string('b', 40));

        var sent = AssertReadsAllFields(request, typeof(RunLeaseHeartbeatRequest));
        AssertPropertyNames(sent, """
            taskKey leaseId fencingToken runnerId requestedTtlSeconds attemptId authorityEpoch idempotencyKey
            inventory startedPromptSha256 finalizing codingBaseCommit
            """);
    }

    [Fact]
    public void Monolith_reads_runner_completion_fields_and_legacy_enum_values()
    {
        var request = (RemoteRunCompletionRequest)RunnerRequestSamples.Create(typeof(RemoteRunCompletionRequest), WireJson);
        var sent = AssertReadsAllFields(request, typeof(RemoteRunCompletionRequest));

        AssertPropertyNames(sent, """
            taskKey leaseId fencingToken runnerId outcome reason source exitCode salvageBranch salvageCommitSha
            salvageBranchUrl resultSha attemptChainId salvageResolution salvageLocalCommitSha salvageRecoveryBranch
            salvageRecoveryCommitSha salvageRecoveryBranchUrl salvageAuthoritativeBaseBranch salvageAuthoritativeBaseSha
            repository attemptId authorityEpoch idempotencyKey gateItems outcomeDecision baseSha immutableResultRef
            artifactManifestDigest integrationBranch needsInputMessage sessionContinuation
            """);
        Assert.Equal(JsonValueKind.String, sent.GetProperty("outcomeDecision").GetProperty("outcome").ValueKind);
        Assert.Equal("preflightRequired", JsonSerializer.SerializeToElement(RunnerClaimStatus.PreflightRequired, StrictWireJson).GetString());
    }

    [Theory]
    [InlineData(typeof(RunLeaseAcquireRequest), typeof(RunLeaseAcquireRequest))]
    [InlineData(typeof(RunLeaseReleaseRequest), typeof(RunLeaseReleaseRequest))]
    [InlineData(typeof(LogIngestRequest), typeof(LogIngestRequest))]
    [InlineData(typeof(LegacyArtifactIngestRequest), typeof(LegacyArtifactIngestRequest))]
    [InlineData(typeof(ArtifactTransferReportRequest), typeof(ArtifactTransferReportRequest))]
    [InlineData(typeof(RemoteChatWorkClaimRequest), typeof(RemoteChatWorkClaimRequest))]
    [InlineData(typeof(RemoteChatWorkRenewRequest), typeof(RemoteChatWorkRenewRequest))]
    [InlineData(typeof(RemoteChatWorkProgressRequest), typeof(RemoteChatWorkProgressRequest))]
    [InlineData(typeof(RemoteChatWorkCompletionRequest), typeof(RemoteChatWorkCompletionRequest))]
    [InlineData(typeof(RunTargetObservedReport), typeof(RunTargetObservedReport))]
    [InlineData(typeof(Runner::AgentRunner.ClientRegisterRequest), typeof(RegisterClientRequest))]
    [InlineData(typeof(Runner::AgentRunner.RunnerGitCapabilityRequest), typeof(AgentStudio.Shared.RunnerGitCapabilityRequest))]
    [InlineData(typeof(Runner::AgentRunner.RunnerEventIngestRequest), typeof(RunnerEventIngestRequest))]
    [InlineData(typeof(Runner::AgentRunner.TeamMemberLeaseCompletionWire), typeof(AgentStudio.TeamMembers.TeamMemberLeaseCompletion))]
    public void Monolith_reads_each_runner_request_with_all_fields_set(Type runnerType, Type serverType)
        => AssertReadsAllFields(RunnerRequestSamples.Create(runnerType, WireJson), serverType);

    [Fact]
    public async Task Monolith_reads_run_target_job_and_credential_requests_from_the_client()
    {
        using var transport = new RunTargetTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://studio.example.test/") };
        var client = new Runner::AgentRunner.RunTargets.RunTargetClient(http, "host-1");

        Assert.True(await client.ReportJobAsync(new("example", "job-1", "lease-1", true, "health-ok", ["run-v1.omgai.dev"]), default));
        var report = transport.Body.Deserialize<AgentStudio.Projects.DeployReportRequest>(StrictWireJson);
        Assert.Equal("lease-1", report?.LeaseToken);
        Assert.Equal("health-ok", report?.Evidence);
        Assert.True(report?.Healthy);
        Assert.Equal(["run-v1.omgai.dev"], report?.DeployedHostnames);
        AssertPropertyNames(transport.Body, "leaseToken healthy evidence deployedHostnames");

        Assert.Null(await client.ReadAsync("example", "prod", "secret://example/db", default));
        var credential = transport.Body.Deserialize<AgentStudio.Secrets.ResolveSecretRequest>(StrictWireJson);
        Assert.Equal("secret://example/db", credential?.Reference);
        Assert.Equal("run-target:managed-database", credential?.Purpose);
        Assert.Equal("prod", credential?.Workload?.EnvironmentId);
    }

    [Theory]
    [InlineData(typeof(Server.ArtifactChunkCompleteRequest))]
    [InlineData(typeof(Server.ArtifactChunkRequest))]
    [InlineData(typeof(VersionedArtifactIngestRequest))]
    [InlineData(typeof(Server.AuthorCheckParent))]
    [InlineData(typeof(Server.AuthorCheckRouteRequest))]
    [InlineData(typeof(Server.AuthorCheckSettlement))]
    [InlineData(typeof(Server.AuthorCheckSourceGrant))]
    [InlineData(typeof(Server.AuthorCheckSubmission))]
    [InlineData(typeof(Server.CapabilityAdvertisementRequest))]
    [InlineData(typeof(Server.CapabilityFailureRequest))]
    [InlineData(typeof(Server.CheckoutReadProbeRequest))]
    [InlineData(typeof(Server.ClaimRequest))]
    [InlineData(typeof(Server.ClaimedModelInvocation))]
    [InlineData(typeof(Server.CodexCallBatch))]
    [InlineData(typeof(Server.CodingModelInvocation))]
    [InlineData(typeof(Server.CompleteRunRequest))]
    [InlineData(typeof(Server.DeviceLoginCompletionRequest))]
    [InlineData(typeof(Server.DeviceLoginInstructionsRequest))]
    [InlineData(typeof(Server.EventIngestRequest))]
    [InlineData(typeof(Server.GateClaimRequest))]
    [InlineData(typeof(Server.GateContainmentRequest))]
    [InlineData(typeof(Server.GatePhaseRequest))]
    [InlineData(typeof(Server.GateRenewRequest))]
    [InlineData(typeof(Server.HostCliUpdateResultRequest))]
    [InlineData(typeof(Server.HostQuotaClaimRequest))]
    [InlineData(typeof(Server.HostQuotaReportRequest))]
    [InlineData(typeof(Server.HostReportRequest))]
    [InlineData(typeof(Server.IntegrationClaimRequest))]
    [InlineData(typeof(Server.IntegrationLeaseRenewRequest))]
    [InlineData(typeof(Server.IntegrationReportRequest))]
    [InlineData(typeof(Server.LeaseReleaseRequest))]
    [InlineData(typeof(Server.LeaseRenewRequest))]
    [InlineData(typeof(Server.OneShotJobClaimRequest))]
    [InlineData(typeof(Server.OneShotJobCompletion))]
    [InlineData(typeof(Server.OneShotLedgerDelivery))]
    [InlineData(typeof(Server.OrchestratorDecisionJobClaimRequest))]
    [InlineData(typeof(Server.OrchestratorDecisionJobCompletion))]
    [InlineData(typeof(Server.PostMergeClaimRequest))]
    [InlineData(typeof(Server.PostMergeRunRecord))]
    [InlineData(typeof(Server.PostMergeWindowClosure))]
    [InlineData(typeof(Server.PostMergeWindowObservation))]
    [InlineData(typeof(Server.PostStepClaimRequest))]
    [InlineData(typeof(Server.PostStepCompleteRequest))]
    [InlineData(typeof(Server.PostWorkAuthority))]
    [InlineData(typeof(Server.PostWorkClaimRequest))]
    [InlineData(typeof(Server.PostWorkContainmentRequest))]
    [InlineData(typeof(Server.PostWorkRenewRequest))]
    [InlineData(typeof(Server.ProjectRepositoryProbeRequest))]
    [InlineData(typeof(Server.ProtocolCompatibilityRequest))]
    [InlineData(typeof(Server.ReadRunnerEnrollmentRequest))]
    [InlineData(typeof(Server.RecordFailureFingerprintRequest))]
    [InlineData(typeof(Server.RedeemRunnerEnrollmentRequest))]
    [InlineData(typeof(Server.RegisterRunnerRequest))]
    [InlineData(typeof(Server.ReportRunnerGitKeyRequest))]
    [InlineData(typeof(Server.ReportRunnerGitProofRequest))]
    [InlineData(typeof(Server.ResultFinalizationRequest))]
    [InlineData(typeof(Server.ResultHandoffRequest))]
    [InlineData(typeof(Server.ReviewClaimRequest))]
    [InlineData(typeof(Server.ReviewCleanupRequest))]
    [InlineData(typeof(Server.ReviewLeaseRenewRequest))]
    [InlineData(typeof(Server.ReviewPackageClaimRequest))]
    [InlineData(typeof(Server.ReviewPackageRenewRequest))]
    [InlineData(typeof(Server.ReviewPackageReportRequest))]
    [InlineData(typeof(Server.ReviewReClaimRequest))]
    [InlineData(typeof(Server.ReviewReportRequest))]
    [InlineData(typeof(Server.ReviewVerifyReceiptLookupRequest))]
    [InlineData(typeof(Server.ReviewVerifyReceiptPublishRequest))]
    [InlineData(typeof(Server.RevokedRunReferenceRequest))]
    [InlineData(typeof(Server.RunReconcileRequest))]
    [InlineData(typeof(Server.RunnerCredentialRenewalRequest))]
    [InlineData(typeof(Server.RunnerOutboxStatusRequest))]
    [InlineData(typeof(Server.SourceBlamePublishRequest))]
    [InlineData(typeof(Server.SourceDiffObjectPublishRequest))]
    [InlineData(typeof(Server.SourceFactDemandCompleteRequest))]
    [InlineData(typeof(Server.SourceFactDemandRequest))]
    [InlineData(typeof(Server.SourcePathHistoryPublishRequest))]
    [InlineData(typeof(Server.SourceProducerLeaseRequest))]
    [InlineData(typeof(Server.SourceReachabilityPublishRequest))]
    [InlineData(typeof(Server.StartRunnerEnrollmentRequest))]
    [InlineData(typeof(Server.SubmitGateReportRequest))]
    [InlineData(typeof(Server.SubmitPostWorkReportRequest))]
    [InlineData(typeof(Server.UpsertHostPlacementRequest))]
    [InlineData(typeof(Server.WorkPermitAcceptRequest))]
    [InlineData(typeof(Server.GitHubApp.RepositoryCredentialsRequest))]
    [InlineData(typeof(string[]))]
    public void Server_reads_shared_runner_requests_with_all_fields_set(Type requestType)
    {
        var requestJson = RunnerClient.RequestJson(requestType);
        var request = RunnerRequestSamples.Create(requestType, requestJson);
        var sent = JsonSerializer.SerializeToElement(request, requestType, requestJson);

        // These common DTOs are also the endpoints' body types. Use the same
        // enum policy as their sending route and reject unknown JSON members.
        var strict = new JsonSerializerOptions(requestJson)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };
        var received = sent.Deserialize(requestType, strict);
        Assert.NotNull(received);
        Assert.True(JsonElement.DeepEquals(sent, JsonSerializer.SerializeToElement(received, requestType, requestJson)),
            $"The server did not preserve the {requestType.Name} payload.");
    }

    private static JsonElement AssertReadsAllFields(object request, Type serverType)
    {
        var sent = JsonSerializer.SerializeToElement(request, RunnerClient.RequestJson(request.GetType()));
        var received = sent.Deserialize(serverType, StrictWireJson);
        Assert.NotNull(received);
        var returned = JsonSerializer.SerializeToElement(received, WireJson);
        // Some compatibility endpoints accept additional fields used by other clients.
        foreach (var field in sent.EnumerateObject())
        {
            Assert.True(returned.TryGetProperty(field.Name, out var value) && JsonElement.DeepEquals(field.Value, value),
                $"The monolith did not preserve {serverType.Name}.{field.Name}.");
        }
        return sent;
    }

    private static void AssertPropertyNames(JsonElement sent, string expected)
        => Assert.Equal(expected.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal),
            sent.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));

    private sealed class RunTargetTransport : HttpMessageHandler
    {
        internal JsonElement Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Body = json.RootElement.Clone();
            return new HttpResponseMessage(request.RequestUri!.AbsolutePath.EndsWith("/report", StringComparison.Ordinal)
                ? HttpStatusCode.OK
                : HttpStatusCode.Forbidden);
        }
    }

    private static RunnerProcessInventory Inventory() => new(
        ObservedAt,
        [new("run-1", "AGT-1", 42, "/worktrees/AGT-1", ObservedAt.AddMinutes(-2))],
        [new("report-1", "worktree-hygiene", ObservedAt, "reported", "sample report", "run-1", "AGT-1", 42)],
        ["action-1"]);

    private static HostTelemetrySample Telemetry() => new(
        ObservedAt, 25, 1, 2, 3, 4096, 8192, 10, 20, 1, 2, 8, 1,
        TaskServerConnectionStatus: "connected",
        TaskServerConnectionObservedAt: ObservedAt,
        TaskServerConnectionFailureStartedAt: ObservedAt.AddMinutes(-2),
        TaskServerConnectionConsecutiveFailures: 1,
        TaskServerConnectionEscalatedAt: ObservedAt.AddMinutes(-1),
        TaskServerConnectionLastError: "sample error",
        TaskServerConnectionLastRecoveredAt: ObservedAt,
        Filesystems: [new("worktree", "/worktrees", 100, 200, new Dictionary<string, long> { ["worktrees"] = 25 })],
        Placement: new("container", "runner-container", "machine-1", [new("machine-1", "vm")],
            "kvm", "kernel-1", "runner-host", "kvm", "kvm", "docker"),
        NetworkReceiveBytesPerSecond: 50,
        NetworkTransmitBytesPerSecond: 60,
        SwapUsedBytes: 100,
        SwapTotalBytes: 200,
        MemoryAvailableBytes: 2048,
        CpuPressureAvg10: 1,
        MemoryPressureAvg10: 2,
        IoPressureAvg10: 3);
}
