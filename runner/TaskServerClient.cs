using System.Security.Cryptography.X509Certificates;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;
using ArtifactIngestRequest = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactIngestRequest;
using AgentRunner.WorkContainers;
using Contract = AgentStudio.TaskServer.Contracts;
using VersionedArtifactIngestRequest = AgentStudio.TaskServer.Contracts.ArtifactIngestRequest;

namespace AgentRunner;

/// <summary>
/// Thin typed HTTP client over the Task Server's Runner API surface: the fenced
/// lease (RM-3), log + artifact ingestion (RM-4), fenced run completion, and the
/// task-file read used to fetch prompt.md. The runner talks to the server only
/// through these routes - it never writes the task store directly.
/// </summary>
public sealed partial class TaskServerClient : IDisposable, AgentRunner.SourceFacts.ISourceFactsClient
{
    private const int ArtifactChunkBytes = Contract.ArtifactChunkProtocol.MaxChunkBytes;
    internal static readonly JsonSerializerOptions Json = CreateJsonOptions();
    private static readonly JsonSerializerOptions TaskServerContractJson =
        new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private readonly string? _configuredClientId;
    private readonly string? _runnerInstanceIdOverride;
    private readonly RunnerOptions? _options;
    private readonly string _deviceLoginRunnerId;
    // Per-run caches, evicted on release after pre-settlement evidence transport
    // so the long-lived daemon does not retain every claimed task's lease and prompt.
    private readonly ConcurrentDictionary<string, (string RunId, RunLeaseInfoDto Lease, string InstanceId)> _v1Leases = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _v1CompletedLeases = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _v1TaskBodies = new(StringComparer.OrdinalIgnoreCase);
    private bool _useV1;
    private bool _supportsCapabilityAdvertisement;
    private bool _supportsCredentialObservationV2;
    private bool _supportsCredentialHealthV2;
    private bool _supportsLiveProbeAdmission;
    private bool _supportsHostOrchestrator;
    private readonly bool _usesServiceCredential;
    private readonly SemaphoreSlim _hostProtocolGate = new(1, 1);
    private readonly ConcurrentDictionary<string, Contract.WorkPermitAcceptanceDto> _hostAcceptedWork =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Contract.RunnerAttemptAdoption> _registrationAdoptions =
        new(StringComparer.Ordinal);
    private readonly TaskCompletionSource<long> _hostReportReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastHostReportSequence;
    private int? _centralHostMaxParallelism;
    private DateTime? _centralHostMaxParallelismAppliedAt;
    private int? _roleMaxParallelism;
    private long? _centralRuntimeCapacityVersion;
    private Contract.RuntimeCapacitySettingsDto? _runtimeCapacity;
    private readonly object _physicalLaunchGate = new();
    private long? _verifiedPhysicalVersion;
    private long? _failedPhysicalVersion;
    private DateTime _retryPhysicalAfterUtc;
    private readonly RuntimeCapacityCache? _runtimeCapacityCache;
    private readonly Action<string> _capacityWarning;
    private bool _restoredCapacityFromCache;
    private bool _capacityWarningWritten;

    public TaskServerClient(RunnerOptions options) : this(options, TimeProvider.System)
    {
    }

    internal TaskServerClient(RunnerOptions options, TimeProvider clock)
    {
        _capacityWarning = message => Console.Error.WriteLine($"WARNING: {message}");
        _options = options;
        _deviceLoginRunnerId = options.RunnerId;
        _http = new HttpClient(CreateServiceHandler(options, clock))
        {
            BaseAddress = new Uri(options.ServerUrl),
            Timeout = EffectiveRequestTimeout(options.ServerRequestTimeoutSeconds),
        };
        _configuredClientId = options.ClientId;
        _usesServiceCredential = options.HasServiceCredential;
        _http.DefaultRequestHeaders.TryAddWithoutValidation("X-Principal-Consumer-Id", options.RunnerId);
        if (options.HostCertificateFile is null && !string.IsNullOrWhiteSpace(options.AuthToken) && string.IsNullOrWhiteSpace(options.AuthTokenFile))
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.AuthToken);
        // X-Client-Id is attribution only. Seed it with the configured label or
        // Runner id; authentication is supplied independently by the service
        // credential in the networked profile.
        SetClientId(options.ClientId ?? options.RunnerId);
        _http.DefaultRequestHeaders.Add(Contract.TaskServerProtocol.HeaderName, RunnerOptions.ProtocolVersion.ToString());
        _http.DefaultRequestHeaders.Add(Contract.TaskServerProtocol.ClientVersionHeaderName, typeof(TaskServerClient).Assembly.GetName().Version?.ToString(3) ?? "unknown");
        _runtimeCapacityCache = ConfigureRuntimeCapacityCache(options);
        RestoreRuntimeCapacityCache();
    }

    /// <summary>
    /// TLS pin and reloading service credential of a Runner principal. The
    /// run-target role uses the same handler for its Studio calls.
    /// </summary>
    internal static HttpMessageHandler CreateServiceHandler(RunnerOptions options, TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        if (options.HostCertificateFile is not null)
            return new HostCertificateCredentialHandler(options, clock,
                certificate => CreateTransport(options, clock, certificate, allowAutoRedirect: false));

        HttpMessageHandler handler = CreateTransport(options, clock);
        var origin = new Uri(options.ServerUrl);
        var renews = !string.IsNullOrWhiteSpace(options.AuthTokenFile) && origin.Scheme == Uri.UriSchemeHttps;
        if (renews)
            handler = new RunnerCredentialRenewalHandler(options.AuthTokenFile!, origin, handler, clock);
        if (!string.IsNullOrWhiteSpace(options.AuthTokenFile))
            handler = new ReloadingPrincipalCredentialHandler(options.AuthTokenFile, handler);
        return new CredentialExpiryWarningHandler(handler, message => Console.Error.WriteLine(message), clock, renews);
    }

    private static HttpClientHandler CreateTransport(RunnerOptions options, TimeProvider clock,
        X509Certificate2? clientCertificate = null, bool allowAutoRedirect = true)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = allowAutoRedirect };
        if (clientCertificate is not null) handler.ClientCertificates.Add(clientCertificate);
        if (options.TlsServerCertificateSha256 is { Length: > 0 } expectedFingerprint)
        {
            handler.ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
                certificate is not null
                && (errors & ~System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors) == 0
                && certificate.NotBefore.ToUniversalTime() <= clock.GetUtcNow().UtcDateTime
                && certificate.NotAfter.ToUniversalTime() >= clock.GetUtcNow().UtcDateTime
                && string.Equals(Convert.ToHexString(SHA256.HashData(certificate.RawData)),
                    expectedFingerprint, StringComparison.OrdinalIgnoreCase);
        }
        return handler;
    }

    /// <summary>
    /// Test seam: drive the client against an already-configured <see cref="HttpClient"/>
    /// such as one produced by the backend's in-memory WebApplicationFactory, so the
    /// runner's real HTTP + WireModels round-trip is exercised end-to-end against the
    /// live server endpoints without a socket. Not for production use; the production
    /// path is the <see cref="RunnerOptions"/> constructor above.
    /// </summary>
    internal TaskServerClient(
        HttpClient http,
        string runnerId,
        string? configuredClientId = null,
        string? authToken = null,
        bool usesDurableTaskServer = false,
        RunnerOptions? options = null,
        string? runnerInstanceId = null,
        bool supportsHostOrchestrator = false,
        Action<string>? capacityWarning = null)
    {
        _capacityWarning = capacityWarning ?? (message => Console.Error.WriteLine($"WARNING: {message}"));
        _http = http;
        _options = options;
        _deviceLoginRunnerId = runnerId;
        if (options is not null)
        {
            var configuredTimeout = EffectiveRequestTimeout(options.ServerRequestTimeoutSeconds);
            if (_http.Timeout == Timeout.InfiniteTimeSpan || _http.Timeout > configuredTimeout)
                _http.Timeout = configuredTimeout;
        }
        _configuredClientId = configuredClientId;
        _runnerInstanceIdOverride = runnerInstanceId;
        _usesServiceCredential = !string.IsNullOrWhiteSpace(authToken);
        if (_usesServiceCredential)
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
        SetClientId(configuredClientId ?? runnerId);
        _useV1 = usesDurableTaskServer;
        _supportsCapabilityAdvertisement = usesDurableTaskServer;
        _supportsHostOrchestrator = usesDurableTaskServer && supportsHostOrchestrator;
        _runtimeCapacityCache = ConfigureRuntimeCapacityCache(options);
        RestoreRuntimeCapacityCache();
    }

    /// <summary>
    /// Negotiates the published version range before registration or claim. A
    /// 404 keeps the local legacy profile working against the co-hosted backend;
    /// a separated Task Server that answers the endpoint is authoritative and
    /// rejects an unsupported runner before any work can be claimed.
    /// </summary>
    public async Task EnsureCompatibleAsync(CancellationToken ct)
    {
        var clientVersion = typeof(TaskServerClient).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        using var response = await _http.PostAsJsonAsync(
            "/api/v1/protocol/compatibility",
            new Contract.ProtocolCompatibilityRequest("runner", clientVersion, RunnerOptions.ProtocolVersion),
            Json,
            ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _useV1 = false;
            UsesStandaloneTaskServer = false;
            _supportsCapabilityAdvertisement = false;
            _supportsCredentialObservationV2 = false;
            _supportsCredentialHealthV2 = false;
            _supportsLiveProbeAdmission = false;
            _supportsHostOrchestrator = false;
            ServerVersion = null;
            return;
        }

        var detail = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new TaskServerException((int)response.StatusCode, $"Task Server protocol negotiation failed: {Trim(detail)}");
        var compatibility = JsonSerializer.Deserialize<Contract.ProtocolCompatibilityResponse>(detail, Json);
        if (compatibility?.Supported != true || compatibility.Server.Current < RunnerOptions.ProtocolVersion)
            throw new TaskServerException(426, compatibility?.Reason ?? "Task Server protocol is not compatible.");
        ServerVersion = compatibility.Server.ServerVersion;
        var serverCapabilities = compatibility.Server.Capabilities ?? [];
        SupportsHostPlacementObservation = serverCapabilities.Contains(Contract.HostPlacementProtocol.Capability, StringComparer.Ordinal);
        UsesStandaloneTaskServer = serverCapabilities.Contains("management-plane", StringComparer.Ordinal);
        _supportsCredentialObservationV2 = serverCapabilities.Contains("credential-observation-v2", StringComparer.Ordinal);
        _supportsCredentialHealthV2 = _supportsCredentialObservationV2
            && serverCapabilities.Contains("credential-health-v2", StringComparer.Ordinal);
        _supportsLiveProbeAdmission = serverCapabilities.Contains(
            Contract.LiveProbeAdmissionProtocol.Capability, StringComparer.Ordinal);
        _supportsCapabilityAdvertisement =
            serverCapabilities.Contains("capability-advertisement", StringComparer.Ordinal)
            || serverCapabilities.Contains("coding-plane", StringComparer.Ordinal);
        _supportsHostOrchestrator =
            _options?.Role != "review"
            && serverCapabilities.Contains("host-orchestrator", StringComparer.Ordinal);
        _useV1 = _options?.Role is "review" or "gate"
            ? serverCapabilities.Contains("review-plane", StringComparer.Ordinal)
            : serverCapabilities.Contains("coding-plane", StringComparer.Ordinal);
    }

    internal string? CheckoutReadProbeToken { get; private set; }

    /// <summary>
    /// The release version the server answered in protocol negotiation; null
    /// before negotiation and for a server without the endpoint. A runner pod
    /// compares it with its own before it opens admission (AGT-5033).
    /// </summary>
    internal string? ServerVersion { get; private set; }

    /// <summary>
    /// Register the runner as a client identity and adopt the server-assigned id as
    /// the X-Client-Id for every subsequent write. Idempotent on the display name;
    /// the registration route is an open path so it works with the provisional id.
    /// Returns the adopted client id (falls back to the provisional id on an empty
    /// reply so a misconfigured open-auth server still gets a stable header).
    /// </summary>
    public async Task<string> RegisterAsync(
        string displayName,
        string kind,
        CancellationToken ct,
        IReadOnlyList<Contract.RunnerActiveAttempt>? activeAttempts = null)
    {
        if (_useV1 || _supportsCapabilityAdvertisement)
        {
            var options = _options ?? throw new InvalidOperationException("Runner options are unavailable for v1 registration.");
            var runnerId = options.RunnerId;
            string[] capabilities = options.Role == "integration"
                ? [Contract.IntegrationCapabilities.Executor, Contract.IntegrationCapabilities.RuntimeCompatibility]
                : options.Role == "post"
                ? AuthorCheckWorker.Configured
                    ? [Contract.PostWorkCapabilities.Executor, Contract.AuthorCheckProtocol.Kind]
                    : [Contract.PostWorkCapabilities.Executor]
                : options.Role is "review" or "gate"
                ? [.. options.Role == "gate"
                    ? RunnerCapabilityProbe.GateRegistrationCapabilities(options)
                    : RunnerCapabilityProbe.ReviewRegistrationCapabilities(options)]
                : [
                    Contract.ReviewCapabilities.CodingExecutor,
                    .. (options.PostMergeEnabled && PostMergeEnvelopeRefusal is null ? new[] { Contract.CapabilityProtocol.CodingPostMerge } : []),
                    "claim",
                    "events",
                    "artifacts",
                    "fenced-completion",
                    "durable-result-handoff",
                    "host-outbox-replay",
                    .. (_supportsHostOrchestrator
                        ? new[] { "permits", "local-queue", "host-post-processing" }
                        : []),
                ];
            var request = new Contract.RegisterRunnerRequest(
                displayName,
                options.Hostname,
                RunnerInstanceId,
                RunnerReleaseIdentity.Current,
                RunnerOptions.ProtocolVersion,
                capabilities,
                HostOrchestratorMinimum: _supportsHostOrchestrator
                    ? Contract.HostOrchestratorContract.MinimumSupported
                    : null,
                HostOrchestratorMaximum: _supportsHostOrchestrator
                    ? Contract.HostOrchestratorContract.MaximumSupported
                    : null,
                BootstrapMaxParallelism: options.HostMaxParallelism,
                ActiveAttempts: activeAttempts,
                AttemptLeaseTtlSeconds: options.TtlSeconds,
                Release: RunnerReleaseIdentity.CurrentIdentity,
                RunTimeoutSeconds: options.Role == "coding" ? options.RunTimeoutSeconds : null);
            try
            {
                var registered = await SendJsonAsync<Contract.RegisterRunnerRequest, Contract.RunnerDto>(
                    HttpMethod.Put,
                    $"/api/v1/runners/{Uri.EscapeDataString(runnerId)}",
                    request,
                    ct);
                foreach (var adoption in registered?.AttemptAdoptions ?? [])
                    _registrationAdoptions[adoption.AttemptId] = adoption;
                AdoptRuntimeCapacity(registered?.RuntimeCapacity);
                CheckoutReadProbeToken = registered?.CheckoutReadProbeToken;
                SetClientId(runnerId);
                if (_useV1)
                    return runnerId;
            }
            catch (TaskServerException ex) when (ex.StatusCode == 409 && options.Role != "review")
            {
                // Compatibility guard for an older monolith that advertises the
                // V1 review plane but still rejects coding registration. Current
                // monoliths register coding identities for capability admission
                // while keeping their claims on the legacy card-selection route.
                _useV1 = false;
                // fall through to the legacy registration path below.
            }
        }

        // Networked-profile runners are enrolled by an owner. Their bearer
        // credential is the authentication boundary; X-Client-Id remains an
        // optional attribution label and open self-registration is forbidden.
        if (_usesServiceCredential)
            return ClientId;

        if (!string.IsNullOrWhiteSpace(_configuredClientId))
        {
            var escapedClientId = Uri.EscapeDataString(_configuredClientId);
            using var verify = await _http.GetAsync(
                $"/api/clients/{escapedClientId}", ct);
            var detail = await verify.Content.ReadAsStringAsync(ct);
            if (!verify.IsSuccessStatusCode)
            {
                throw new TaskServerException(
                    (int)verify.StatusCode,
                    $"Configured RUNNER_CLIENT_ID '{_configuredClientId}' was not accepted by the Task Server " +
                    $"(GET /api/clients/{escapedClientId} -> {(int)verify.StatusCode}: {Trim(detail)}). " +
                    "Choose the registered host identity shown in Remote Hosts; startup will not create a replacement identity.");
            }

            ClientIdentityDetail? identityDetail;
            try
            {
                identityDetail = JsonSerializer.Deserialize<ClientIdentityDetail>(detail, Json);
            }
            catch (JsonException ex)
            {
                throw InvalidConfiguredIdentity(
                    $"the response was not a client identity ({ex.Message})", detail);
            }

            var identity = identityDetail?.Identity;
            if (identity is null
                || string.IsNullOrWhiteSpace(identity.Id)
                || !string.Equals(identity.Id, _configuredClientId, StringComparison.OrdinalIgnoreCase))
            {
                throw InvalidConfiguredIdentity("the response named a different or empty identity", detail);
            }

            if (string.Equals(identity.Kind, "retired", StringComparison.OrdinalIgnoreCase))
            {
                throw InvalidConfiguredIdentity("the identity is retired", detail);
            }

            SetClientId(identity.Id);
            return identity.Id;
        }

        var resp = await PostJsonAsync<ClientRegisterRequest, ClientRegisterResponse>(
            "/api/clients/register", new ClientRegisterRequest(displayName, kind), ct);
        if (!string.IsNullOrWhiteSpace(resp?.Id))
            SetClientId(resp!.Id);
        return resp?.Id ?? string.Empty;
    }

    internal async Task<bool> ReRegisterAttemptAsync(
        Contract.RunnerActiveAttempt attempt,
        CancellationToken ct)
        => await ReAdoptAttemptAsync(attempt, ct) is not null;

    /// <summary>
    /// Re-registers one positively present attempt and returns the server's
    /// adoption only when it was accepted. The adoption expiry is a new server
    /// confirmation for the exact attempt identity, never an offline renewal.
    /// </summary>
    internal async Task<Contract.RunnerAttemptAdoption?> ReAdoptAttemptAsync(
        Contract.RunnerActiveAttempt attempt,
        CancellationToken ct)
    {
        if (_options is null || (!_useV1 && !_supportsCapabilityAdvertisement))
            return null;
        _registrationAdoptions.TryRemove(attempt.AttemptId, out _);
        _ = await RegisterAsync(
            _options.RunnerName,
            _options.Role == "review" ? "review-executor" : "service",
            ct,
            [attempt]);
        return _registrationAdoptions.TryGetValue(attempt.AttemptId, out var adoption)
               && string.Equals(adoption.Status, "adopted", StringComparison.Ordinal)
            ? adoption
            : null;
    }

    internal Contract.RunnerActiveAttempt CodingAttemptFor(RunLeaseInfoDto lease)
    {
        if (_v1Leases.TryGetValue(lease.TaskKey, out var authority))
        {
            return new Contract.RunnerActiveAttempt(
                Contract.RunnerAttemptKinds.Coding,
                authority.RunId,
                lease.TaskKey,
                authority.Lease.LeaseId,
                authority.Lease.FencingToken,
                authority.Lease.AuthorityEpoch,
                authority.InstanceId);
        }
        return new Contract.RunnerActiveAttempt(
            Contract.RunnerAttemptKinds.Coding,
            lease.AttemptId ?? lease.LeaseId,
            lease.TaskKey,
            lease.LeaseId,
            lease.FencingToken,
            lease.AuthorityEpoch,
            RunnerInstanceId);
    }

    private TaskServerException InvalidConfiguredIdentity(string reason, string detail)
        => new(
            (int)HttpStatusCode.Conflict,
            $"Configured RUNNER_CLIENT_ID '{_configuredClientId}' was not accepted by the Task Server: {reason}. " +
            $"Response: {Trim(detail)}. Choose an active registered host identity; startup will not create a replacement identity.");

    /// <summary>The client id this runner presents as X-Client-Id (server-assigned after registration).</summary>
    public string ClientId { get; private set; } = string.Empty;

    public bool UsesDurableTaskServer => _useV1;
    internal bool UsesStandaloneTaskServer { get; private set; }

    internal bool UsesEnrolledRepositoryIdentity => UsesStandaloneTaskServer || _usesServiceCredential;
    internal bool SupportsHostPlacementObservation { get; private set; }

    internal long AcknowledgedWorkAllocationVersion => _restoredCapacityFromCache
        ? 0 : AppliedAllocationVersion() ?? 0;

    internal IWorkContainerCredentialSource CreateClaimGitCredentialSource(PersistedRunnerSlot slot)
    {
        if (!UsesDurableTaskServer || !_usesServiceCredential
            || !_v1Leases.TryGetValue(slot.TaskKey, out var authority)
            || authority.RunId != slot.AttemptId || authority.InstanceId != slot.LeaseInstanceId
            || authority.Lease.RunnerId != slot.Lease.RunnerId || authority.Lease.LeaseId != slot.Lease.LeaseId
            || authority.Lease.FencingToken != slot.Lease.FencingToken)
            throw new InvalidOperationException("The Git checkout requires a live, service-authenticated coding claim.");
        return CreatePersistedGitCredentialSource(slot);
    }

    internal ProviderFederationClient? CreateProviderFederationClient(PersistedRunnerSlot slot, TimeProvider clock)
        => CreateProviderFederationClient(slot.TaskKey, slot.Lease, clock);

    internal ProviderFederationClient? CreateProviderFederationClient(string taskKey, RunLeaseInfoDto lease, TimeProvider clock)
        => _usesServiceCredential && !UsesStandaloneTaskServer && lease.AttemptId is { Length: > 0 } attempt
            ? new(_http, new("task-run", taskKey, attempt, lease.LeaseId), clock)
            : null;

    internal IWorkContainerCredentialSource CreatePersistedGitCredentialSource(PersistedRunnerSlot slot)
    {
        if (!UsesDurableTaskServer || !_usesServiceCredential || slot.Lease.RunnerId != _deviceLoginRunnerId
            || slot.ClaimSubjectId is not { Length: > 0 } subject || slot.LeaseInstanceId is not { Length: > 0 } instance)
            throw new InvalidOperationException("The persisted credential issuance requires its original service identity.");
        return new TaskServerWorkCredentialSource(_http, slot.Lease.RunnerId, instance, subject);
    }

    public bool UsesHostOrchestrator => _useV1 && _supportsHostOrchestrator;
    internal bool HasAcceptedHostWork(string taskKey)
        => _hostAcceptedWork.ContainsKey(taskKey);
    internal string? PostMergeEnvelopeRefusal { get; set; }
    internal string? PostMergeAdmissionRefusal { get; set; }
    /// <summary>
    /// What a due post-merge window that reserved coding capacity waits for, with
    /// value and limit; null while no reservation holds (AGT-5344).
    /// </summary>
    internal volatile string? PostMergeReservation;

    internal string RunnerInstanceId => _runnerInstanceIdOverride
                                        ?? $"{_options?.Hostname ?? Environment.MachineName}:{Environment.ProcessId}";
    internal int HostMaxParallelism => Math.Clamp(
        _centralHostMaxParallelism ?? _options?.HostMaxParallelism ?? 1,
        1,
        256);
    internal long? RuntimeCapacityVersion => _centralRuntimeCapacityVersion;

    internal Contract.CodingPlacementReport CodingPlacementReport()
    {
        var options = _options ?? throw new InvalidOperationException("Runner options are unavailable.");
        var allocation = AppliedAllocationVersion();
        return new(RunnerCapabilityProbe.CodingRequirements(options), allocation, PhysicalLaunchReady(allocation));
    }

    public async Task<Contract.HostReportResponse> ReportHostAsync(
        Contract.HostReportRequest request,
        CancellationToken ct)
    {
        if (!UsesHostOrchestrator)
            throw new TaskServerException(409, "Host reporting requires the negotiated host-orchestrator contract.");
        var options = _options ?? throw new InvalidOperationException("Runner options are unavailable.");
        await _hostProtocolGate.WaitAsync(ct);
        try
        {
            var response = await SendJsonAsync<Contract.HostReportRequest, Contract.HostReportResponse>(
                               HttpMethod.Post,
                               $"/api/v1/runners/{Uri.EscapeDataString(options.RunnerId)}/reports",
                               request,
                               ct)
                           ?? throw new TaskServerException(502, "Task Server returned an empty host report acknowledgement.");
            Interlocked.Exchange(ref _lastHostReportSequence, response.AcceptedSequence);
            _hostReportReady.TrySetResult(response.AcceptedSequence);
            return response;
        }
        finally
        {
            _hostProtocolGate.Release();
        }
    }

    public async Task<Contract.WorkPermitAcceptanceDto> AcceptWorkPermitAsync(
        Contract.WorkPermitDto permit,
        long reportSequence,
        long policyVersion,
        CancellationToken ct)
    {
        if (!UsesHostOrchestrator)
            throw new TaskServerException(409, "Work permits require the negotiated host-orchestrator contract.");
        var options = _options ?? throw new InvalidOperationException("Runner options are unavailable.");
        await _hostProtocolGate.WaitAsync(ct);
        try
        {
            if (_runtimeCapacity?.PhysicalReservation is not null)
                await GetHostAllocationVersionAsync(options.Hostname, ct);
            var applied = AppliedAllocationVersion();
            var acceptance = await SendJsonAsync<Contract.WorkPermitAcceptRequest, Contract.WorkPermitAcceptanceDto>(
                                     HttpMethod.Post,
                                     $"/api/v1/work-permits/{Uri.EscapeDataString(permit.PermitId)}/accept",
                                     new Contract.WorkPermitAcceptRequest(
                                         Contract.HostOrchestratorContract.Current,
                                         options.Hostname,
                                         RunnerInstanceId,
                                         options.RunnerId,
                                         reportSequence,
                                         policyVersion,
                                         $"host-permit:{options.RunnerId}:{permit.PermitId}",
                                         options.TtlSeconds,
                                         applied, PhysicalLaunchReady(applied)),
                                     ct)
                                 ?? throw new TaskServerException(502, "Task Server returned an empty work permit acceptance.");
            AdoptWorkPermit(acceptance);
            return acceptance;
        }
        catch (TaskServerException exception) when (exception.ErrorCode is "allocation-version-mismatch" or "physical-launch-not-applied")
        {
            await GetHostAllocationVersionAsync(options.Hostname, ct);
            throw;
        }
        finally
        {
            _hostProtocolGate.Release();
        }
    }

    public RunnerClaimResponse AdoptWorkPermit(Contract.WorkPermitAcceptanceDto acceptance)
        => AdoptWorkPermitCore(acceptance, allowPriorInstance: false);

    internal RunnerClaimResponse RestoreHostWorkAuthority(
        Contract.WorkPermitAcceptanceDto acceptance)
        => AdoptWorkPermitCore(acceptance, allowPriorInstance: true);

    private RunnerClaimResponse AdoptWorkPermitCore(
        Contract.WorkPermitAcceptanceDto acceptance,
        bool allowPriorInstance)
    {
        var options = _options ?? throw new InvalidOperationException("Runner options are unavailable.");
        if (!string.Equals(acceptance.Lease.RunnerId, options.RunnerId, StringComparison.Ordinal)
            || (!allowPriorInstance
                && !string.Equals(acceptance.Lease.InstanceId, RunnerInstanceId, StringComparison.Ordinal))
            || acceptance.Run.Fence != acceptance.Lease.Fence)
        {
            throw new InvalidDataException(
                $"Work permit '{acceptance.PermitId}' does not carry this runner's exact fenced authority.");
        }

        var lease = new RunLeaseInfoDto(
            acceptance.Task.TaskKey,
            acceptance.Lease.RunnerId,
            options.RunnerName,
            options.Hostname,
            Environment.ProcessId,
            options.BackendName,
            acceptance.Lease.LeaseId,
            acceptance.Lease.Fence,
            acceptance.Lease.AcquiredAt,
            acceptance.Lease.ExpiresAt,
            acceptance.Run.RunId);
        _hostAcceptedWork[acceptance.Task.TaskKey] = acceptance;
        _v1Leases[acceptance.Task.TaskKey] = (
            acceptance.Run.RunId,
            lease,
            acceptance.Lease.InstanceId);
        if (!string.IsNullOrWhiteSpace(acceptance.Task.Body))
            _v1TaskBodies[acceptance.Task.TaskKey] = acceptance.Task.Body;
        var route = ModelSelectionPlanner.ClaimRoute(
            acceptance.MechanicalFreshRoute, null, null, acceptance.ModelSelection);
        return new RunnerClaimResponse(
            RunnerClaimStatus.Claimed,
            acceptance.Task.TaskKey,
            acceptance.Task.TaskId,
            ProjectName: acceptance.Task.ProjectId,
            Lease: lease,
            ProjectId: RepositoryIdentity(options.GitRemote),
            RepositoryUrl: options.GitRemote,
            DefaultBranch: options.BaseBranch,
            RunId: acceptance.Run.RunId,
            LeaseInstanceId: acceptance.Lease.InstanceId,
            PreviousSession: acceptance.PreviousSession,
            MechanicalDelta: acceptance.MechanicalDelta,
            // AGT-3061: a permit carries the review fix round like a claim.
            RunSpec: route.HasRoute
                ? new RunSpecDto(route.CliType, route.Model, route.ThinkingLevel,
                    ContextMode: route.CleanContext ? CodingAgentRunner.Model.CliContextModes.Clean : null,
                    FollowUp: acceptance.FollowUp, TaskTitle: acceptance.Task.Title,
                    StatusCommandIntervalSeconds: acceptance.StatusCommandIntervalSeconds,
                    CommitCoAuthor: Contract.CommitCoAuthor.Normalize(acceptance.CommitCoAuthor),
                    LedgerProjectId: acceptance.Task.ProjectId, CardMode: acceptance.Task.Mode, TaskSummary: acceptance.Task.Summary)
                : new RunSpecDto(FollowUp: acceptance.FollowUp, TaskTitle: acceptance.Task.Title,
                    StatusCommandIntervalSeconds: acceptance.StatusCommandIntervalSeconds,
                    CommitCoAuthor: Contract.CommitCoAuthor.Normalize(acceptance.CommitCoAuthor),
                    LedgerProjectId: acceptance.Task.ProjectId, CardMode: acceptance.Task.Mode, TaskSummary: acceptance.Task.Summary),
            FreshRunReason: acceptance.MechanicalDelta is null
                ? acceptance.MechanicalFreshRoute?.Reason : null,
            ContinuationBaseRef: acceptance.ContinuationBaseRef,
            ContinuationBaseSha: acceptance.ContinuationBaseSha,
            ContinuationBaseReason: acceptance.ContinuationBaseReason, PhysicalGrant: acceptance.PhysicalGrant);
    }

    public async Task ReconcileHostRunAsync(
        Contract.WorkPermitAcceptanceDto acceptance,
        long reportSequence,
        CancellationToken ct)
    {
        if (!UsesHostOrchestrator) return;
        var options = _options ?? throw new InvalidOperationException("Runner options are unavailable.");
        await _hostProtocolGate.WaitAsync(ct);
        try
        {
            var response = await SendJsonAsync<Contract.RunReconcileRequest, Contract.RunReconcileResponse>(
                               HttpMethod.Post,
                               $"/api/v1/runs/{Uri.EscapeDataString(acceptance.Run.RunId)}/reconcile",
                               new Contract.RunReconcileRequest(
                                   Contract.HostOrchestratorContract.Current,
                                   options.Hostname,
                                   RunnerInstanceId,
                                   options.RunnerId,
                                   acceptance.Lease.LeaseId,
                                   acceptance.Lease.Fence,
                                   reportSequence,
                                   options.TtlSeconds,
                                   acceptance.Lease.InstanceId),
                               ct)
                           ?? throw new TaskServerException(502, "Task Server returned an empty host reconciliation.");
            if (_v1Leases.TryGetValue(acceptance.Task.TaskKey, out var authority))
                _v1Leases[acceptance.Task.TaskKey] = (
                    authority.RunId,
                    authority.Lease with { ExpiresAt = response.Lease.ExpiresAt },
                    authority.InstanceId);
        }
        finally
        {
            _hostProtocolGate.Release();
        }
    }

    public async Task CompleteHostPostProcessingAsync(
        string taskKey,
        string? evidenceHash,
        CancellationToken ct)
    {
        if (!_hostAcceptedWork.TryGetValue(taskKey, out var acceptance)) return;
        var options = _options ?? throw new InvalidOperationException("Runner options are unavailable.");
        if (Volatile.Read(ref _lastHostReportSequence) == 0)
            await _hostReportReady.Task.WaitAsync(ct);

        await _hostProtocolGate.WaitAsync(ct);
        try
        {
            var reportSequence = Volatile.Read(ref _lastHostReportSequence);
            foreach (var step in acceptance.PostProcessingPlan)
            {
                if (!string.Equals(step.StepId, Contract.HostPostStepIds.WorktreeContainment, StringComparison.Ordinal)
                    && !string.Equals(step.StepId, Contract.HostPostStepIds.ResultFinalization, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Host post-step '{step.StepId}' has no runner implementation. " +
                        "The host refuses to report an unexecuted step as complete.");
                }
                var claimKey =
                    $"host-post-claim:{acceptance.Run.RunId}:{step.StepExecutionId}:{acceptance.Lease.Fence}";
                var claim = await SendJsonAsync<Contract.PostStepClaimRequest, Contract.PostStepClaimResponse>(
                                HttpMethod.Post,
                                $"/api/v1/runs/{Uri.EscapeDataString(acceptance.Run.RunId)}/post-steps/{Uri.EscapeDataString(step.StepExecutionId)}/claim",
                                new Contract.PostStepClaimRequest(
                                    Contract.HostOrchestratorContract.Current,
                                    options.Hostname,
                                    RunnerInstanceId,
                                    options.RunnerId,
                                    acceptance.Lease.LeaseId,
                                    acceptance.Lease.Fence,
                                    reportSequence,
                                    claimKey,
                                    acceptance.Lease.InstanceId),
                                ct)
                            ?? throw new TaskServerException(502, "Task Server returned an empty post-step claim.");
                if (string.Equals(claim.Status, "completed", StringComparison.Ordinal)) continue;

                string outcome;
                IReadOnlyList<string> hashes;
                if (string.Equals(step.StepId, Contract.HostPostStepIds.ResultFinalization, StringComparison.Ordinal))
                {
                    var finalization = await FinalizeResultWithRetryAsync(taskKey, ct);
                    outcome = finalization.Status == Contract.ResultFinalizationStatus.Ready
                        ? "passed"
                        : "degraded";
                    hashes = string.IsNullOrWhiteSpace(finalization.ArtifactSha256)
                        ? []
                        : new[] { finalization.ArtifactSha256 };
                }
                else
                {
                    outcome = "passed";
                    hashes = string.IsNullOrWhiteSpace(evidenceHash) ? [] : new[] { evidenceHash };
                }
                _ = await SendJsonAsync<Contract.PostStepCompleteRequest, Contract.PostStepCompleteResponse>(
                    HttpMethod.Post,
                    $"/api/v1/runs/{Uri.EscapeDataString(acceptance.Run.RunId)}/post-steps/{Uri.EscapeDataString(step.StepExecutionId)}/complete",
                    new Contract.PostStepCompleteRequest(
                        Contract.HostOrchestratorContract.Current,
                        options.Hostname,
                        RunnerInstanceId,
                        options.RunnerId,
                        acceptance.Lease.LeaseId,
                        acceptance.Lease.Fence,
                        claim.ClaimFence,
                        outcome,
                        hashes,
                        $"host-post-complete:{acceptance.Run.RunId}:{step.StepExecutionId}:{acceptance.Lease.Fence}",
                        acceptance.Lease.InstanceId),
                    ct);
            }
        }
        finally
        {
            _hostProtocolGate.Release();
        }
    }

    internal RunOutboxAuthority OutboxAuthority(string taskKey)
    {
        var authority = V1Authority(taskKey);
        return new RunOutboxAuthority(
            authority.RunId,
            taskKey,
            authority.Lease.RunnerId,
            authority.InstanceId,
            authority.Lease.LeaseId,
            authority.Lease.FencingToken);
    }

    /// <summary>How long the liveness probe waits before it calls the server unreachable.</summary>
    private const int HealthProbeTimeoutSeconds = 10;

    /// <summary>
    /// Liveness probe against the Task Server's open <c>/healthz</c> route. Returns
    /// <c>null</c> when the server answers 200; otherwise a short human-readable
    /// reason (HTTP status, timeout, or transport error). It never throws for an
    /// unreachable server - a dropped reverse tunnel is an expected, recoverable
    /// state, so the caller can report "connection lost" cleanly instead of letting
    /// a raw transport exception cascade through register/lease/launch. The probe
    /// uses its own short timeout so a black-holed tunnel fails fast rather than
    /// blocking on the 60 s request timeout.
    /// </summary>
    public async Task<string?> ProbeHealthAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(HealthProbeTimeoutSeconds));
        try
        {
            using var resp = await _http.GetAsync("/healthz", timeout.Token);
            return resp.IsSuccessStatusCode
                ? null
                : $"server answered /healthz with HTTP {(int)resp.StatusCode}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // a real shutdown, not a health failure - let the caller unwind
        }
        catch (OperationCanceledException)
        {
            return $"no response within {HealthProbeTimeoutSeconds}s (reverse tunnel down?)";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// AGT-2869: "is the Task Server answering again?" for a finalization that
    /// is waiting to be re-driven. It probes <c>/api/system/about</c>, the route
    /// an operator uses to identify the running build, and falls back to the
    /// open <c>/healthz</c> route on a server that does not mount it.
    ///
    /// <para>
    /// Any HTTP answer - including 401 from a server that has forgotten this
    /// runner's registration while restarting - proves the server is back, so
    /// only transport failures and timeouts count as unreachable. Returns
    /// <c>null</c> when the server answered; otherwise a short reason.
    /// </para>
    /// </summary>
    public async Task<string?> ProbeServerAvailableAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(HealthProbeTimeoutSeconds));
        try
        {
            using var resp = await _http.GetAsync("/api/system/about", timeout.Token);
            if (resp.StatusCode != System.Net.HttpStatusCode.NotFound) return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // a real shutdown, not an availability verdict
        }
        catch (OperationCanceledException)
        {
            return $"no response within {HealthProbeTimeoutSeconds}s";
        }
        catch (Exception ex)
        {
            return OneLine(ex.Message);
        }

        return await ProbeHealthAsync(ct);
    }

    private static string OneLine(string value)
        => value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private void SetClientId(string clientId)
    {
        ClientId = clientId;
        _http.DefaultRequestHeaders.Remove("X-Client-Id");
        if (!string.IsNullOrWhiteSpace(clientId))
            _http.DefaultRequestHeaders.Add("X-Client-Id", clientId);
    }

    public async Task<RunLeaseResponse> AcquireLeaseAsync(RunLeaseAcquireRequest req, CancellationToken ct)
    {
        if (_useV1)
            throw new TaskServerException(409, "Protocol v1 admits work through server-side claims; direct task-key acquisition is not supported.");
        return await PostJsonAsync<RunLeaseAcquireRequest, RunLeaseResponse>("/api/runner/lease/acquire", req, ct)
               ?? new RunLeaseResponse("Invalid", false, null, "Empty lease response.");
    }

    public async Task<RunnerClaimResponse> ClaimAsync(RunnerClaimRequest req, CancellationToken ct)
    {
        if (!_useV1)
        {
            var stamped = req with
            {
                EffectiveMaxParallelism = req.EffectiveMaxParallelism ?? HostMaxParallelism,
                EffectiveMaxParallelismAppliedAt =
                    req.EffectiveMaxParallelismAppliedAt ?? _centralHostMaxParallelismAppliedAt,
                BootstrapMaxParallelism = req.BootstrapMaxParallelism ?? _options?.HostMaxParallelism,
                CapabilityInstanceId = RunnerInstanceId,
                RepositoryCredentialGeneration = req.RepositoryCredentialGeneration ?? RepositoryCredentialRouting.Generation,
                RequiredCapabilities = _options is null
                    ? req.RequiredCapabilities
                    : RunnerCapabilityProbe.CodingHostRequirements(_options),
            };
            var legacy = await PostJsonAsync<RunnerClaimRequest, RunnerClaimResponse>(
                             "/api/runner/claim", stamped, ct);
            if (legacy is null)
                return new RunnerClaimResponse(RunnerClaimStatus.Empty, Message: "Empty claim response.");
            // The legacy claim plane carries the same central host policy as the
            // v1 plane, so a ceiling changed in Studio takes effect on the next
            // poll without restarting the daemon.
            AdoptCentralMaxParallelism(legacy.DesiredMaxParallelism);
            AdoptClaimLoadThreshold(legacy.ClaimLoadThreshold);
            AdoptCodexRunsPerSignIn(legacy.CodexRunsPerSignIn);
            return legacy;
        }

        var applied = AppliedAllocationVersion();
        var requiredCapabilities = _options is null ? null
            : _options.CliType == CliSelection.ClaudeCli
                && ProviderAuthProbe.Shared.Current(_options.ClaudeCliBin).Signal is
                    (Contract.ProviderAccessClassifier.SignInExpiredSignal or Contract.ProviderAccessClassifier.InteractiveSignInUnsupportedSignal)
                ? RunnerCapabilityProbe.CodingHostRequirements(_options)
                : RunnerCapabilityProbe.CodingRequirements(_options);
        var claim = await PostJsonAsync<Contract.ClaimRequest, Contract.ClaimResponse>(
            $"/api/v1/runners/{Uri.EscapeDataString(req.RunnerId)}/claims",
            new Contract.ClaimRequest(
                req.RunnerId,
                RunnerInstanceId,
                req.RequestedTtlSeconds ?? 120,
                req.AvailableSlots,
                req.Inventory,
                requiredCapabilities,
                req.EffectiveMaxParallelism ?? HostMaxParallelism,
                applied, PhysicalLaunchReady(applied)),
            ct);
        AdoptRuntimeCapacity(claim?.RuntimeCapacity);
        if (claim is { CodexRunsPerSignInPending: false })
            AdoptCodexRunsPerSignIn(claim.CodexRunsPerSignIn);
        if (claim is null || !string.Equals(claim.Status, "claimed", StringComparison.OrdinalIgnoreCase)
            || claim.Task is null || claim.Run is null || claim.Lease is null)
            return new RunnerClaimResponse(
                RunnerClaimStatus.Empty,
                Message: claim?.Message ?? "No task available.",
                ReconciliationActions: claim?.ReconciliationActions,
                ReprobeCapabilities: claim?.ReprobeCapabilities,
                AdmissionReason: claim?.PlacementReason);

        var legacyLease = new RunLeaseInfoDto(
            claim.Task.TaskKey,
            claim.Lease.RunnerId,
            _options?.RunnerName ?? req.RunnerName,
            _options?.Hostname ?? req.Hostname,
            Environment.ProcessId,
            _options?.BackendName ?? req.BackendName,
            claim.Lease.LeaseId,
            claim.Lease.Fence,
            claim.Lease.AcquiredAt,
            claim.Lease.ExpiresAt,
            claim.Run.RunId);
        _v1Leases[claim.Task.TaskKey] = (claim.Run.RunId, legacyLease, RunnerInstanceId);
        if (!string.IsNullOrWhiteSpace(claim.Task.Body)) _v1TaskBodies[claim.Task.TaskKey] = claim.Task.Body;
        // The route rule (mechanical route, then an explicit operator
        // selection, then a provider-refusal fallback) is the shared
        // model-selection planner's (MS-5).
        var route = ModelSelectionPlanner.ClaimRoute(
            claim.MechanicalFreshRoute, claim.ContinuationIntent, claim.ModelFallback, claim.ModelSelection, claim.PrimaryRoute);
        return new RunnerClaimResponse(
            RunnerClaimStatus.Claimed,
            claim.Task.TaskKey,
            claim.Task.TaskId,
            ProjectName: claim.Task.ProjectId,
            Lease: legacyLease,
            // The separated v1 resource contract currently carries task-project
            // identity but no repository registration. Use the runner's
            // configured fallback URL plus its stable repository identity for
            // the isolated compatibility profile. Reusing the Task Server
            // project id here would leave the durable result context unbound to
            // a repository; omitting it would release the claim before launch.
            ProjectId: RepositoryIdentity(_options?.GitRemote),
            RepositoryUrl: _options?.GitRemote,
            DefaultBranch: _options?.BaseBranch,
            RunId: claim.Run.RunId,
            LeaseInstanceId: RunnerInstanceId,
            ReconciliationActions: claim.ReconciliationActions,
            // A required mechanical route wins. Otherwise operator fields
            // resolve with normal host settings as one route.
            RunSpec: !route.HasRoute && claim.MechanicalFreshRoute is null && claim.FollowUp is null
                ? new RunSpecDto(BriefVersion: claim.Run.BriefVersion, TaskTitle: claim.Task.Title,
                    StatusCommandIntervalSeconds: claim.StatusCommandIntervalSeconds,
                    CommitCoAuthor: Contract.CommitCoAuthor.Normalize(claim.CommitCoAuthor),
                    LedgerProjectId: claim.Task.ProjectId, CardMode: claim.Task.Mode, TaskSummary: claim.Task.Summary)
                : new RunSpecDto(
                    route.CliType,
                    route.Model,
                    route.ThinkingLevel,
                    ContextMode: route.CleanContext ? CodingAgentRunner.Model.CliContextModes.Clean : null,
                    FollowUp: claim.FollowUp,
                    BriefVersion: claim.Run.BriefVersion,
                    TaskTitle: claim.Task.Title,
                    StatusCommandIntervalSeconds: claim.StatusCommandIntervalSeconds,
                    CommitCoAuthor: Contract.CommitCoAuthor.Normalize(claim.CommitCoAuthor),
                    LedgerProjectId: claim.Task.ProjectId, CardMode: claim.Task.Mode, TaskSummary: claim.Task.Summary),
            ContinuationBaseRef: claim.ContinuationBaseRef,
            ContinuationBaseSha: claim.ContinuationBaseSha,
            ContinuationBaseReason: claim.ContinuationBaseReason,
            PreviousSession: claim.PreviousSession,
            MechanicalDelta: claim.MechanicalDelta,
            FreshRunReason: claim.MechanicalDelta is null
                ? claim.MechanicalFreshRoute?.Reason : null,
            RequiredCapabilities: claim.RequiredCapabilities, PhysicalGrant: claim.PhysicalGrant);
    }

    private void AdoptRuntimeCapacity(Contract.RuntimeCapacitySettingsDto? capacity)
    {
        if (capacity is not
            {
                Version: > 0,
                MaxParallelism: >= 1 and <= 256,
                TargetLoadPercent: >= 50 and <= 95,
            }
            || capacity.RampStrategy is not ("conservative" or "balanced" or "aggressive"))
        {
            return;
        }
        if (_options is not null && !string.Equals(capacity.HostId, _options.Hostname, StringComparison.OrdinalIgnoreCase))
        {
            WarnCapacityOnce("Discarding runtime capacity for a foreign host.");
            return;
        }
        var allocationVersion = capacity.AllocationVersion > 0
            ? capacity.AllocationVersion : capacity.Version;
        if (_restoredCapacityFromCache && _centralRuntimeCapacityVersion > allocationVersion)
            WarnCapacityOnce("Discarding runtime capacity cache version not issued by this server for this host.");
        if (!_restoredCapacityFromCache && _centralRuntimeCapacityVersion > allocationVersion) return;
        if (!_restoredCapacityFromCache && _centralRuntimeCapacityVersion == allocationVersion
            && _centralHostMaxParallelism == capacity.MaxParallelism)
        {
            return;
        }

        var adoptedAt = DateTime.UtcNow;
        _centralHostMaxParallelism = capacity.MaxParallelism;
        _centralHostMaxParallelismAppliedAt = adoptedAt;
        _runtimeCapacity = capacity;
        _centralRuntimeCapacityVersion = allocationVersion;
        _restoredCapacityFromCache = false;
        _runtimeCapacityCache?.Save(capacity, adoptedAt);
    }

    private long? AppliedAllocationVersion()
    {
        var capacity = _runtimeCapacity;
        if (capacity?.PhysicalReservation is null) return _centralRuntimeCapacityVersion;
        if (_restoredCapacityFromCache || _options is null) return null;
        lock (_physicalLaunchGate)
        {
            if (_failedPhysicalVersion == capacity.AllocationVersion && DateTime.UtcNow < _retryPhysicalAfterUtc)
                return null;
            if (_verifiedPhysicalVersion == capacity.AllocationVersion) return capacity.AllocationVersion;
            try
            {
                PhysicalLaunch.Verify(_options, capacity, _capacityWarning);
                _verifiedPhysicalVersion = capacity.AllocationVersion;
                _failedPhysicalVersion = null;
                return capacity.AllocationVersion;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or ArgumentException)
            {
                HoldPhysicalLaunch(capacity.AllocationVersion, exception.Message);
                return null;
            }
        }
    }

    private bool PhysicalLaunchReady(long? version)
        => version is not null && _runtimeCapacity?.PhysicalReservation is not null && version == _verifiedPhysicalVersion;

    internal void HoldPhysicalLaunch(long version, string reason)
    {
        lock (_physicalLaunchGate)
        {
            if (_verifiedPhysicalVersion == version) _verifiedPhysicalVersion = null;
            _failedPhysicalVersion = version;
            _retryPhysicalAfterUtc = DateTime.UtcNow.AddMinutes(1);
            _capacityWarning($"physical-launch-not-applied version={version} reason={reason}");
        }
    }

    private void WarnCapacityOnce(string message)
    {
        if (_capacityWarningWritten) return;
        _capacityWarningWritten = true;
        _capacityWarning(message);
    }

    /// <summary>
    /// Adopt a server-owned ceiling and remember when it took effect, so the
    /// host row can show whether the daemon is already running the central
    /// value or is still draining down to it.
    /// </summary>
    private void AdoptCentralMaxParallelism(int? maxParallelism)
    {
        if (maxParallelism is not (>= 1 and <= 256)) return;
        if (_centralHostMaxParallelism == maxParallelism) return;
        _centralHostMaxParallelism = maxParallelism;
        _centralHostMaxParallelismAppliedAt = DateTime.UtcNow;
    }

    private int? _adoptedCodexRunsPerSignIn = -1; // sentinel: not yet adopted this process

    /// <summary>
    /// AGT-5789: adopts the limit this poll answer carried (or "no choice", null) by writing it into
    /// the sign-in pool, so every process sharing it - including one already running - uses it on
    /// its next admission decision without a restart. Skips the write when unchanged from the last
    /// poll, so a steady value does not re-touch the file every 30 seconds. Records adoption only
    /// once the pool file actually reflects it, so a failed write or delete is retried on the next
    /// poll instead of being skipped forever as "already adopted".
    /// </summary>
    private void AdoptCodexRunsPerSignIn(int? limit)
    {
        if (limit is not (null or (>= 1 and <= ProviderProcessAdmission.MaximumCodexLimit))) return;
        if (_adoptedCodexRunsPerSignIn == limit) return;
        if (ProviderProcessAdmission.WriteAdoptedRunsPerSignIn(ProviderProcessAdmission.ResolveCodexHome(), limit))
            _adoptedCodexRunsPerSignIn = limit;
    }

    private static RuntimeCapacityCache? ConfigureRuntimeCapacityCache(
        RunnerOptions? options)
        => options is null || string.Equals(options.Role, "review", StringComparison.Ordinal)
            ? null
            : new RuntimeCapacityCache(options.StateDir);

    private void RestoreRuntimeCapacityCache()
    {
        if (_runtimeCapacityCache is null || _options is null) return;
        var cached = _runtimeCapacityCache.Load(_options.Hostname, WarnCapacityOnce);
        if (cached is null) return;
        _restoredCapacityFromCache = true;
        _runtimeCapacity = cached.Capacity;
        _centralHostMaxParallelism = cached.Capacity.MaxParallelism;
        _centralHostMaxParallelismAppliedAt = cached.AdoptedAt;
        _centralRuntimeCapacityVersion = cached.Capacity.AllocationVersion > 0
            ? cached.Capacity.AllocationVersion : cached.Capacity.Version;
    }

    /// <summary>
    /// Restore the v1 run-id and original attempt instance after a daemon restart.
    /// The Task Server fences attempts by this stable instance id; the replacement
    /// daemon process must not invent a new attempt while reattaching execution.
    /// </summary>
    public void RestoreRunAuthority(
        string taskKey,
        string? runId,
        string? leaseInstanceId,
        RunLeaseInfoDto lease)
    {
        if (!_useV1) return;
        if (string.IsNullOrWhiteSpace(runId) || string.IsNullOrWhiteSpace(leaseInstanceId))
            throw new InvalidDataException($"Persisted v1 authority for task '{taskKey}' is incomplete.");
        _v1Leases[taskKey] = (runId, lease, leaseInstanceId);
    }

    public async Task<Contract.ReviewClaimResponse> ClaimReviewAsync(
        Contract.ReviewClaimRequest request,
        CancellationToken ct)
    {
        if (!_useV1)
            throw new TaskServerException(409, "Remote review execution requires the versioned Task Server.");
        var applied = AppliedAllocationVersion();
        var response = await PostJsonAsync<Contract.ReviewClaimRequest, Contract.ReviewClaimResponse>(
                   $"/api/v1/runners/{Uri.EscapeDataString(request.ExecutorId)}/review-claims",
                   request with
                   {
                       RuntimeCapacityAppliedVersion = applied ?? (_runtimeCapacity?.PhysicalReservation is null
                           ? request.RuntimeCapacityAppliedVersion : null),
                       PhysicalLaunchReady = PhysicalLaunchReady(applied),
                       RequiredCapabilities = request.RequiredCapabilities
                           ?? (_options is null
                               ? null
                               : RunnerCapabilityProbe.ReviewRequirements(_options)),
                   },
                   ct)
                ?? new Contract.ReviewClaimResponse("empty", Message: "Empty review claim response.");
        AdoptRuntimeCapacity(response.RuntimeCapacity);
        return response;
    }

    public async Task<Contract.IntegrationClaimResponse> ClaimIntegrationAsync(
        Contract.IntegrationClaimRequest request, CancellationToken ct)
        => await PostJsonAsync<Contract.IntegrationClaimRequest, Contract.IntegrationClaimResponse>(
               "/api/v1/integrations/claims", request, ct)
           ?? throw new TaskServerException(500, "Empty integration claim response.");

    public async Task<Contract.PostMergeProjectState?> GetPostMergeStateAsync(string projectId,
        CancellationToken ct, bool includeRuntimeReaders = false)
    {
        // Standalone Task Server has no monolith develop containment ledger.
        // An explicitly configured ledger still has to answer before publishing.
        if (UsesStandaloneTaskServer && _options?.PostMergeStateUrl is null)
            return null;
        var path = $"/api/runner/post-merge/projects/{Uri.EscapeDataString(projectId)}";
        if (includeRuntimeReaders) path += "?runtimeReaders=true";
        var url = _options?.PostMergeStateUrl is { } baseUrl ? baseUrl + path : path;
        using var response = await _http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Contract.PostMergeProjectState>(TaskServerContractJson, ct)
            ?? throw new TaskServerException(500, "Empty post-merge project state.");
    }

    public async Task<Contract.RuntimeReaderCohort> GetRuntimeReadersAsync(string projectId, CancellationToken ct)
    {
        using var response = await _http.GetAsync("/api/v1/integrations/runtime-readers", ct);
        response.EnsureSuccessStatusCode();
        var server = await response.Content.ReadFromJsonAsync<Contract.RuntimeReaderCohort>(TaskServerContractJson, ct);
        if (server is null || !server.Readers.Any(reader => reader.Role == Contract.RuntimeReaderRoles.TaskServer))
            throw new InvalidDataException("Active Task Server identity is unavailable.");
        var studio = (await GetPostMergeStateAsync(projectId, ct, includeRuntimeReaders: true))?.RuntimeReaders
            ?? throw new InvalidDataException("Active Studio reader cohort is unavailable.");
        return new([.. studio.Readers, .. server.Readers]);
    }

    public async Task<Contract.PublicationLeaseDto> RenewPublicationLeaseAsync(
        string integrationId, Contract.IntegrationLeaseRenewRequest request, CancellationToken ct)
        => await PostJsonAsync<Contract.IntegrationLeaseRenewRequest, Contract.PublicationLeaseDto>(
               $"/api/v1/integrations/{Uri.EscapeDataString(integrationId)}/lease/renew", request, ct)
           ?? throw new TaskServerException(500, "Empty publication lease renewal response.");

    public async Task<Contract.IntegrationReportResponse> ReportIntegrationAsync(
        string integrationId, Contract.IntegrationReportRequest request, CancellationToken ct)
        => await PostJsonAsync<Contract.IntegrationReportRequest, Contract.IntegrationReportResponse>(
               $"/api/v1/integrations/{Uri.EscapeDataString(integrationId)}/report", request, ct)
           ?? throw new TaskServerException(500, "Empty integration report response.");

    public async Task<Contract.GateClaimResponse> ClaimGateAsync(Contract.GateClaimRequest request, CancellationToken ct)
    {
        var applied = AppliedAllocationVersion();
        var response = await PostJsonAsync<Contract.GateClaimRequest, Contract.GateClaimResponse>(
            "/api/v1/gates/claims", request with
            {
                RuntimeCapacityAppliedVersion = applied ?? (_runtimeCapacity?.PhysicalReservation is null
                    ? request.RuntimeCapacityAppliedVersion : null),
                PhysicalLaunchReady = PhysicalLaunchReady(applied),
            }, ct) ?? throw new TaskServerException(500, "Empty gate claim response.");
        AdoptRuntimeCapacity(response.RuntimeCapacity);
        return response;
    }

    public async Task<Contract.GateLease> RenewGateAsync(
        string attemptId, Contract.GateRenewRequest request, CancellationToken ct)
        => await PostJsonAsync<Contract.GateRenewRequest, Contract.GateLease>(
               $"/api/v1/gates/attempts/{Uri.EscapeDataString(attemptId)}/renew", request, ct)
           ?? throw new TaskServerException(500, "Empty gate renewal response.");

    public async Task<Contract.GateAttempt> AdvanceGateAsync(
        string attemptId, Contract.GatePhaseRequest request, CancellationToken ct)
        => await PostJsonAsync<Contract.GatePhaseRequest, Contract.GateAttempt>(
               $"/api/v1/gates/attempts/{Uri.EscapeDataString(attemptId)}/phase", request, ct)
           ?? throw new TaskServerException(500, "Empty gate phase response.");

    public async Task<Contract.GateStatus> ReportGateAsync(
        string attemptId, Contract.SubmitGateReportRequest request, CancellationToken ct)
        => await PostJsonAsync<Contract.SubmitGateReportRequest, Contract.GateStatus>(
               $"/api/v1/gates/attempts/{Uri.EscapeDataString(attemptId)}/report", request, ct)
           ?? throw new TaskServerException(500, "Empty gate report response.");

    public async Task<Contract.GateStatus> ConfirmGateContainmentAsync(
        string attemptId, Contract.GateContainmentRequest request, CancellationToken ct)
        => await PostJsonAsync<Contract.GateContainmentRequest, Contract.GateStatus>(
               $"/api/v1/gates/attempts/{Uri.EscapeDataString(attemptId)}/containment", request, ct)
           ?? throw new TaskServerException(500, "Empty gate containment response.");

    public async Task<Contract.PostWorkClaimResponse> ClaimPostWorkAsync(
        Contract.PostWorkClaimRequest request, CancellationToken ct)
        => await PostJsonAsync<Contract.PostWorkClaimRequest, Contract.PostWorkClaimResponse>(
               "/api/v1/post-work/claims",
               request with { PhysicalLaunchReady = PhysicalLaunchReady(request.RuntimeCapacityAppliedVersion) }, ct)
           ?? throw new TaskServerException(500, "Empty post-work claim response.");

    public async Task<Contract.PostWorkLease> RenewPostWorkAsync(
        string attemptId, Contract.PostWorkRenewRequest request, CancellationToken ct)
        => await PostJsonAsync<Contract.PostWorkRenewRequest, Contract.PostWorkLease>(
               $"/api/v1/post-work/attempts/{Uri.EscapeDataString(attemptId)}/renew", request, ct)
           ?? throw new TaskServerException(500, "Empty post-work renewal response.");

    internal async Task ConfirmPostWorkContainmentAsync(
        string attemptId, Contract.PostWorkContainmentRequest request, CancellationToken ct)
    {
        if (!await PostJsonAsync<Contract.PostWorkContainmentRequest, bool>(
                $"/api/v1/post-work/attempts/{Uri.EscapeDataString(attemptId)}/containment", request, ct))
            throw new InvalidDataException("The Task Server did not confirm post-work containment.");
    }

    public async Task<Contract.PostWorkSubject> ReportPostWorkAsync(
        string attemptId, Contract.SubmitPostWorkReportRequest request, CancellationToken ct)
        => await PostJsonAsync<Contract.SubmitPostWorkReportRequest, Contract.PostWorkSubject>(
               $"/api/v1/post-work/attempts/{Uri.EscapeDataString(attemptId)}/report", request, ct)
           ?? throw new TaskServerException(500, "Empty post-work report response.");

    /// <summary>The host's current AGT-3019 allocation version, which a post-work claim must acknowledge.</summary>
    public async Task<long> GetHostAllocationVersionAsync(string hostId, CancellationToken ct)
    {
        using var response = await _http.GetAsync($"/api/v1/hosts/{Uri.EscapeDataString(hostId)}/runtime-capacity", ct);
        await ThrowIfRouteAbsentAsync(response, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return 0;
        var detail = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new TaskServerException((int)response.StatusCode, $"Runtime capacity read failed: {Trim(detail)}");
        var capacity = JsonSerializer.Deserialize<Contract.RuntimeCapacitySettingsDto>(detail, Json);
        AdoptRuntimeCapacity(capacity);
        if (capacity?.PhysicalReservation is not null)
            return AppliedAllocationVersion() ?? 0;
        return capacity is null ? 0 : capacity.AllocationVersion > 0 ? capacity.AllocationVersion : capacity.Version;
    }

    /// <summary>
    /// Downloads one immutable gate bundle (DP-S4) and refuses any body that is
    /// not exactly the declared size. The caller still verifies the digest
    /// before the bundle is materialized.
    /// </summary>
    public async Task<byte[]> DownloadGateBundleAsync(Contract.GateBundleLocator bundle, CancellationToken ct)
    {
        if (bundle.SizeBytes is < 1 or > Contract.GateBundleLimits.MaxBytes)
            throw new InvalidDataException("Gate bundle declares a size outside the transport limit.");
        using var response = await _http.GetAsync(bundle.Locator, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(ct);
            throw new TaskServerException((int)response.StatusCode, $"Gate bundle fetch failed: {Trim(detail)}");
        }
        if (response.Content.Headers.ContentLength is { } announced && announced != bundle.SizeBytes)
            throw new InvalidDataException("Gate bundle size differs from its subject.");
        var content = new byte[bundle.SizeBytes];
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var offset = 0;
        while (offset < content.Length)
        {
            var read = await stream.ReadAsync(content.AsMemory(offset), ct);
            if (read == 0) throw new InvalidDataException("Gate bundle is shorter than its subject declares.");
            offset += read;
        }
        if (await stream.ReadAsync(new byte[1], ct) != 0)
            throw new InvalidDataException("Gate bundle is longer than its subject declares.");
        return content;
    }

    public async Task<Contract.GateStatus?> GetGateStatusAsync(string subjectId, CancellationToken ct)
    {
        using var response = await _http.GetAsync($"/api/v1/gates/subjects/{Uri.EscapeDataString(subjectId)}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        var detail = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new TaskServerException((int)response.StatusCode, $"Gate status failed: {Trim(detail)}");
        return JsonSerializer.Deserialize<Contract.GateStatus>(detail, Json);
    }

    /// <summary>Registered projects, used to map a card key prefix to its project (salvage retention).</summary>
    public async Task<IReadOnlyList<Contract.ProjectDto>> ListProjectsAsync(CancellationToken ct)
    {
        using var response = await _http.GetAsync("/api/v1/projects", ct);
        var detail = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new TaskServerException((int)response.StatusCode, $"Project list failed: {Trim(detail)}",
                TryReadApiErrorCode(detail));
        var projects = JsonSerializer.Deserialize<Contract.ProjectDto[]>(detail, TaskServerContractJson) ?? [];
        // A monolith aliases this path to the Studio project summary, which has
        // no projectId. It has no Task Server project list, so say that instead
        // of handing callers projects without an id.
        if (projects.Any(project => string.IsNullOrWhiteSpace(project?.ProjectId)))
            throw new TaskServerException(404,
                "This server answers /api/v1/projects with the Studio project summary, not the Task Server project list.",
                RouteAbsenceContract.ErrorCode);
        return projects;
    }

    public async Task<Contract.ProjectRepositoryStatusDto?> GetProjectRepositoryAsync(
        string projectId, CancellationToken ct)
    {
        using var response = await _http.GetAsync(
            $"/api/v1/projects/{Uri.EscapeDataString(projectId)}/repository", ct);
        await ThrowIfRouteAbsentAsync(response, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Contract.ProjectRepositoryStatusDto>(
            TaskServerContractJson, ct);
    }

    public async Task<Contract.ProjectRepositoryProbeDto> ReportProjectRepositoryProbeAsync(
        string runnerId, string projectId, Contract.ProjectRepositoryProbeRequest request,
        CancellationToken ct)
        => await PostJsonAsync<Contract.ProjectRepositoryProbeRequest, Contract.ProjectRepositoryProbeDto>(
               $"/api/v1/runners/{Uri.EscapeDataString(runnerId)}/project-probes/{Uri.EscapeDataString(projectId)}",
               request, ct)
           ?? throw new TaskServerException(500, "Empty repository probe response.");

    private static string HostPlacementPath(string hostId)
        => $"/api/v1/hosts/{Uri.EscapeDataString(hostId)}/placement-advertisement";

    internal async Task<long> GetHostPlacementVersionAsync(string hostId, CancellationToken ct)
    {
        using var response = await _http.GetAsync(HostPlacementPath(hostId), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return 0;
        response.EnsureSuccessStatusCode();
        var current = await response.Content.ReadFromJsonAsync<Contract.HostPlacementAdvertisement>(
            TaskServerContractJson, ct);
        return current?.Version ?? throw new TaskServerException(500, "Empty host placement response.");
    }

    internal Task<Contract.HostPlacementAdvertisement?> AdvertiseHostPlacementAsync(
        string hostId, Contract.UpsertHostPlacementRequest request, CancellationToken ct)
        => SendJsonAsync<Contract.UpsertHostPlacementRequest, Contract.HostPlacementAdvertisement>(
            HttpMethod.Put, HostPlacementPath(hostId), request, ct);

    public async Task<Contract.RunnerGitSetupWork?> ClaimGitSetupAsync(string runnerId, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(
            $"/api/v1/runners/{Uri.EscapeDataString(runnerId)}/git-setups/claim", new { }, ct);
        // A monolith has no setup queue: its first-run setup runs on the Studio host itself.
        await ThrowIfRouteAbsentAsync(response, ct);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound) return null;
        await ThrowForClaimStatusAsync(response, "Git setup claim", ct);
        return await response.Content.ReadFromJsonAsync<Contract.RunnerGitSetupWork>(
            TaskServerContractJson, ct);
    }

    /// <summary>
    /// This host's GitHub App tokens. Null when no App is connected or the server
    /// does not offer them yet. A refusal surfaces as the status of the exception.
    /// </summary>
    public async Task<Contract.GitHubApp.RepositoryCredentialsResponse?> GetRepositoryCredentialsAsync(
        string runnerId, string access, string? hostKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/api/v1/runners/{Uri.EscapeDataString(runnerId)}/repository-credentials")
        {
            Content = JsonContent.Create(new Contract.GitHubApp.RepositoryCredentialsRequest(access)),
        };
        if (hostKey is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", hostKey);
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound) return null;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            var code = TryReadError<RepositoryCredentialError>(body)?.Error;
            // Older local servers use the same write refusal as the service credential route.
            // The reloading service handler can replace the host key before sending the request.
            if (response.StatusCode == HttpStatusCode.Forbidden && code == Contract.GitHubApp.RepositoryCredentialErrors.WriteDenied
                && hostKey is not null && string.Equals((response.RequestMessage ?? request).Headers.Authorization?.Parameter,
                    hostKey, StringComparison.Ordinal))
                code = Contract.GitHubApp.RepositoryCredentialErrors.HostKeyWriteDenied;
            throw new TaskServerException((int)response.StatusCode, "Repository credentials refused.", code);
        }
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Contract.GitHubApp.RepositoryCredentialsResponse>(
            TaskServerContractJson, ct);
    }

    public async Task ReportGitSetupKeyAsync(string runnerId, string id, string publicKey, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(
            $"/api/v1/runners/{Uri.EscapeDataString(runnerId)}/git-setups/{Uri.EscapeDataString(id)}/key",
            new Contract.ReportRunnerGitKeyRequest(publicKey), ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task ReportGitSetupProofAsync(string runnerId, string id, string step,
        bool fetchVerified, bool pushVerified, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(
            $"/api/v1/runners/{Uri.EscapeDataString(runnerId)}/git-setups/{Uri.EscapeDataString(id)}/{step}",
            new Contract.ReportRunnerGitProofRequest(fetchVerified, pushVerified), ct);
        response.EnsureSuccessStatusCode();
    }

    internal async Task<string[]> GetTerminalCleanContextHashesAsync(string[] hashes, CancellationToken ct)
        => await PostJsonAsync<string[], string[]>(
            $"/api/v1/runners/{Uri.EscapeDataString(_deviceLoginRunnerId)}/clean-context/terminal", hashes, ct) ?? [];

    /// <summary>One card's lifecycle state by project and key. Returns null on 404.</summary>
    public async Task<Contract.TaskDto?> GetTaskAsync(string projectId, string taskKey, CancellationToken ct)
    {
        using var response = await _http.GetAsync(
            $"/api/v1/projects/{Uri.EscapeDataString(projectId)}/tasks/{Uri.EscapeDataString(taskKey)}",
            ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        var detail = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new TaskServerException((int)response.StatusCode, $"Task lookup failed: {Trim(detail)}");
        return JsonSerializer.Deserialize<Contract.TaskDto>(detail, TaskServerContractJson);
    }

    public async Task<Contract.ReviewLeaseDto> RenewReviewLeaseAsync(
        string attemptId,
        Contract.ReviewLeaseRenewRequest request,
        CancellationToken ct)
        => await PostJsonAsync<Contract.ReviewLeaseRenewRequest, Contract.ReviewLeaseDto>(
               $"/api/v1/reviews/attempts/{Uri.EscapeDataString(attemptId)}/lease/renew",
               request,
               ct)
           ?? throw new TaskServerException(500, "Empty review lease renewal response.");

    /// <summary>
    /// Takes one specific ReviewAttempt over under a higher fence. Only a
    /// replacement daemon that still owns the attempt's live detached worker may
    /// call this; the previous lease identity travels with the request as the
    /// continuity proof.
    /// </summary>
    public async Task<Contract.ReviewClaimResponse> ReClaimReviewAsync(
        string attemptId,
        Contract.ReviewReClaimRequest request,
        CancellationToken ct)
        => await PostJsonAsync<Contract.ReviewReClaimRequest, Contract.ReviewClaimResponse>(
               $"/api/v1/reviews/attempts/{Uri.EscapeDataString(attemptId)}/reclaim",
               request,
               ct)
           ?? throw new TaskServerException(500, "Empty review re-claim response.");

    public async Task<Contract.ReviewAttemptDto?> GetReviewAttemptAsync(
        string attemptId,
        CancellationToken ct)
    {
        using var response = await _http.GetAsync(
            $"/api/v1/reviews/attempts/{Uri.EscapeDataString(attemptId)}",
            ct);
        var detail = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
        {
            throw new TaskServerException(
                (int)response.StatusCode,
                $"Review attempt lookup failed: {Trim(detail)}",
                TryReadApiErrorCode(detail));
        }
        return JsonSerializer.Deserialize<Contract.ReviewAttemptDto>(detail, Json)
               ?? throw new TaskServerException(500, "Empty review attempt response.");
    }

    /// <summary>
    /// The report endpoint settles the attempt authority synchronously and
    /// defers evidence projection to a background queue (AGT-2762), so a
    /// short timeout is enough to cover the acknowledged path even under host
    /// load. A shorter-than-global timeout here (rather than raising
    /// <see cref="_http"/>'s <see cref="HttpClient.Timeout"/>) keeps every
    /// other request on the configured <c>ServerRequestTimeoutSeconds</c>.
    /// </summary>
    internal static readonly TimeSpan ReviewReportAckTimeout = TimeSpan.FromSeconds(10);

    public async Task<IReadOnlyList<Contract.FailureFingerprintHistoryDto>> ReadFailureFingerprintsAsync(
        string fingerprint, CancellationToken ct)
    {
        using var response = await _http.GetAsync(
            $"/api/v1/failure-fingerprints?fingerprint={Uri.EscapeDataString(fingerprint)}" +
            $"&sinceUtc={Uri.EscapeDataString(DateTime.UtcNow.AddHours(-24).ToString("O"))}", ct);
        var detail = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new TaskServerException((int)response.StatusCode, $"Fingerprint history failed: {Trim(detail)}");
        return JsonSerializer.Deserialize<Contract.FailureFingerprintHistoryDto[]>(detail, Json) ?? [];
    }

    public async Task RecordFailureFingerprintAsync(
        Contract.RecordFailureFingerprintRequest request, CancellationToken ct)
        => await PostJsonAsync<Contract.RecordFailureFingerprintRequest, Contract.FailureFingerprintHistoryDto>(
            "/api/v1/failure-fingerprints", request, ct);

    public async Task<Contract.ReviewReportDto> ReportReviewAsync(
        string attemptId,
        Contract.ReviewReportRequest request,
        CancellationToken ct)
    {
        using var timeoutCts = new CancellationTokenSource(ReviewReportAckTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        return await PostJsonAsync<Contract.ReviewReportRequest, Contract.ReviewReportDto>(
                   $"/api/v1/reviews/attempts/{Uri.EscapeDataString(attemptId)}/report",
                   request,
                   linked.Token)
               ?? throw new TaskServerException(500, "Empty review report response.");
    }

    /// <summary>
    /// AGT-4753: the stored green verification receipts for these keys, read
    /// under the attempt's review lease.
    /// </summary>
    public async Task<Contract.ReviewVerifyReceiptLookupResponse> LookupReviewVerifyReceiptsAsync(
        string attemptId,
        Contract.ReviewVerifyReceiptLookupRequest request,
        CancellationToken ct)
        => await PostJsonAsync<Contract.ReviewVerifyReceiptLookupRequest, Contract.ReviewVerifyReceiptLookupResponse>(
               $"/api/v1/reviews/attempts/{Uri.EscapeDataString(attemptId)}/verify-receipts/lookup",
               request,
               ct)
           ?? throw new TaskServerException(500, "Empty verification receipt lookup response.");

    /// <summary>AGT-4753: publishes the attempt's executed verification results under its review lease.</summary>
    public async Task<Contract.ReviewVerifyReceiptPublishResponse> PublishReviewVerifyReceiptsAsync(
        string attemptId,
        Contract.ReviewVerifyReceiptPublishRequest request,
        CancellationToken ct)
        => await PostJsonAsync<Contract.ReviewVerifyReceiptPublishRequest, Contract.ReviewVerifyReceiptPublishResponse>(
               $"/api/v1/reviews/attempts/{Uri.EscapeDataString(attemptId)}/verify-receipts",
               request,
               ct)
           ?? throw new TaskServerException(500, "Empty verification receipt publish response.");

    public async Task<Contract.ReviewCleanupResponse> CleanupReviewAsync(
        string attemptId,
        Contract.ReviewCleanupRequest request,
        CancellationToken ct)
        => await PostJsonAsync<Contract.ReviewCleanupRequest, Contract.ReviewCleanupResponse>(
               $"/api/v1/reviews/attempts/{Uri.EscapeDataString(attemptId)}/cleanup",
               request,
               ct)
           ?? throw new TaskServerException(500, "Empty review cleanup response.");

    public async Task<Contract.ArtifactContentDto?> GetArtifactContentAsync(
        string runId,
        string artifactId,
        CancellationToken ct, bool includeEarlier = false)
    {
        using var response = await _http.GetAsync(
            $"/api/v1/runs/{Uri.EscapeDataString(runId)}/artifacts/{Uri.EscapeDataString(artifactId)}/content"
            + (includeEarlier ? "?includeEarlier=true" : string.Empty), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        var detail = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new TaskServerException((int)response.StatusCode, ArtifactReadFailure("Artifact fetch", response.StatusCode, detail));
        return JsonSerializer.Deserialize<Contract.ArtifactContentDto>(detail, Json);
    }

    public async Task<IReadOnlyList<Contract.ArtifactDto>> ListRunArtifactsAsync(
        string runId, CancellationToken ct, bool includeEarlier = false)
    {
        using var response = await _http.GetAsync(
            $"/api/v1/runs/{Uri.EscapeDataString(runId)}/artifacts"
            + (includeEarlier ? "?includeEarlier=true" : string.Empty), ct);
        var detail = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new TaskServerException((int)response.StatusCode, ArtifactReadFailure("Artifact list", response.StatusCode, detail));
        return JsonSerializer.Deserialize<Contract.ArtifactDto[]>(detail, Json) ?? [];
    }

    /// <summary>Names the status even when the answer has no body, as for a route the server does not have.</summary>
    private static string ArtifactReadFailure(string operation, HttpStatusCode status, string detail)
        => $"{operation} failed (HTTP {(int)status})"
           + (string.IsNullOrWhiteSpace(detail) ? string.Empty : $": {Trim(detail)}");

    /// <summary>
    /// AGT-3063: a shadow orchestrator decision call queued on the monolith
    /// authority. The runner runs it with its own provider credential.
    /// </summary>
    public async Task<OrchestratorDecisionJobClaimResponse> ClaimOrchestratorDecisionJobAsync(
        OrchestratorDecisionJobClaimRequest request,
        CancellationToken ct)
    {
        if (_useV1)
            return new OrchestratorDecisionJobClaimResponse(DecisionJobClaimStatuses.Empty);
        try
        {
            return await PostJsonAsync<OrchestratorDecisionJobClaimRequest, OrchestratorDecisionJobClaimResponse>(
                       "/api/runner/orchestrator-decisions/claim",
                       request with { CapabilityInstanceId = request.CapabilityInstanceId ?? RunnerInstanceId }, ct)
                   ?? new OrchestratorDecisionJobClaimResponse(DecisionJobClaimStatuses.Empty);
        }
        catch (TaskServerException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            // A Studio release without the decision plane has no jobs to hand out.
            return new OrchestratorDecisionJobClaimResponse(DecisionJobClaimStatuses.Empty);
        }
    }

    public async Task<bool> CompleteOrchestratorDecisionJobAsync(
        OrchestratorDecisionJobCompletion completion,
        CancellationToken ct)
    {
        try
        {
            _ = await PostJsonAsync<OrchestratorDecisionJobCompletion, object>(
                "/api/runner/orchestrator-decisions/complete", completion, ct);
            return true;
        }
        catch (TaskServerException ex) when (ex.StatusCode == (int)HttpStatusCode.Conflict)
        {
            return false;
        }
    }

    public async Task<RemoteChatWorkClaimResponse> ClaimProjectChatWorkAsync(
        RemoteChatWorkClaimRequest request,
        CancellationToken ct)
    {
        // Project chat is still a legacy monolith surface. A Runner connected
        // to the standalone v1 owner must not probe an endpoint that the Task
        // Server deliberately does not own.
        if (_useV1)
            return new RemoteChatWorkClaimResponse(RemoteChatWorkClaimStatuses.Empty);
        var stamped = request with
        {
            CapabilityInstanceId = request.CapabilityInstanceId ?? RunnerInstanceId,
        };
        return await PostJsonAsync<RemoteChatWorkClaimRequest, RemoteChatWorkClaimResponse>(
                   "/api/runner/project-chat/claim", stamped, ct)
               ?? new RemoteChatWorkClaimResponse(RemoteChatWorkClaimStatuses.Empty);
    }

    public async Task<Contract.DeviceLoginClaimDto?> ClaimDeviceLoginAsync(CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(
            $"/api/v1/runners/{Uri.EscapeDataString(_deviceLoginRunnerId)}/device-login/claim",
            new { }, Json, ct);
        await ThrowIfRouteAbsentAsync(response, ct);
        // The Task Server answers an empty queue with an empty 200; the monolith with 204.
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound) return null;
        await ThrowForClaimStatusAsync(response, "Device sign-in claim", ct);
        if (response.Content.Headers.ContentLength == 0) return null;
        return await response.Content.ReadFromJsonAsync<Contract.DeviceLoginClaimDto>(Json, ct);
    }

    public async Task ReportDeviceLoginInstructionsAsync(string handle,
        Contract.DeviceLoginInstructionsRequest instructions, CancellationToken ct)
        => await PostJsonWithoutResponseAsync(
            $"/api/v1/runners/{Uri.EscapeDataString(_deviceLoginRunnerId)}/device-login/{Uri.EscapeDataString(handle)}/instructions",
            instructions, ct);

    /// <summary>The session state only; null once the Task Server no longer knows the session.</summary>
    public async Task<string?> DeviceLoginStateAsync(string handle, CancellationToken ct)
    {
        using var response = await _http.GetAsync(
            $"/api/v1/runners/{Uri.EscapeDataString(_deviceLoginRunnerId)}/device-login/{Uri.EscapeDataString(handle)}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Contract.DeviceLoginRunnerStateDto>(Json, ct))?.State;
    }

    /// <summary>
    /// The Owner's pasted Claude authorization code. The server hands it out once; null until the
    /// Owner submits it. The caller writes it to the CLI and never logs it.
    /// </summary>
    public async Task<string?> TakeDeviceLoginCodeAsync(string handle, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(
            $"/api/v1/runners/{Uri.EscapeDataString(_deviceLoginRunnerId)}/device-login/{Uri.EscapeDataString(handle)}/code",
            new { }, Json, ct);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength == 0) return null;
        return (await response.Content.ReadFromJsonAsync<Contract.DeviceLoginCodeDto>(Json, ct))?.Code;
    }

    public async Task CompleteDeviceLoginAsync(string handle,
        Contract.DeviceLoginCompletionRequest completion, CancellationToken ct)
        => await PostJsonWithoutResponseAsync(
            $"/api/v1/runners/{Uri.EscapeDataString(_deviceLoginRunnerId)}/device-login/{Uri.EscapeDataString(handle)}/completion",
            completion, ct);

    /// <summary>
    /// Renew a chat claim. The answer can ask to stop the turn and carry messages
    /// to steer into it; an older backend answers only <c>renewed</c>. Null when
    /// the claim is stale.
    /// </summary>
    public async Task<RemoteChatWorkRenewResponse?> RenewProjectChatWorkAsync(
        RemoteChatWorkRenewRequest request,
        CancellationToken ct)
    {
        try
        {
            return await PostJsonAsync<RemoteChatWorkRenewRequest, RemoteChatWorkRenewResponse>(
                "/api/runner/project-chat/renew", request, ct) ?? new RemoteChatWorkRenewResponse(true);
        }
        catch (TaskServerException ex) when (ex.StatusCode == (int)HttpStatusCode.Conflict)
        {
            return null;
        }
    }

    public Task ReportProjectChatProgressAsync(RemoteChatWorkProgressRequest request, CancellationToken ct)
        => PostJsonWithoutResponseAsync("/api/runner/project-chat/progress", request, ct);

    public async Task<bool> CompleteProjectChatWorkAsync(
        RemoteChatWorkCompletionRequest request,
        CancellationToken ct)
    {
        try
        {
            _ = await PostJsonAsync<RemoteChatWorkCompletionRequest, object>(
                "/api/runner/project-chat/complete", request, ct);
            return true;
        }
        catch (TaskServerException ex) when (ex.StatusCode == (int)HttpStatusCode.Conflict)
        {
            return false;
        }
    }

    public async Task ReportGitCapabilityAsync(string clientId, RunnerGitCapabilityRequest request, CancellationToken ct)
    {
        if (_useV1) return;
        // This endpoint belongs to the localhost client registry. Networked
        // Runner identities prove git capability locally before claiming work;
        // they do not gain access to legacy host administration routes.
        if (_usesServiceCredential)
            return;

        _ = await PostJsonAsync<RunnerGitCapabilityRequest, object>(
            $"/api/clients/{Uri.EscapeDataString(clientId)}/runner-git-capability", request, ct);
    }

    private double? _advertisementRoundTripMs;
    private IReadOnlyList<Contract.AdvertisedCapabilityDto> _placementCapabilities = [];
    internal IReadOnlyList<Contract.AdvertisedCapabilityDto> PlacementCapabilities
        => Volatile.Read(ref _placementCapabilities);
    private readonly LinuxStructureCollector? _structureCollector = OperatingSystem.IsLinux() ? LinuxStructureCollector.Local() : null;

    internal async Task RenewCheckoutReadProbeAsync(CancellationToken ct)
    {
        var options = _options ?? throw new InvalidOperationException("Runner options are unavailable.");
        try
        {
            var response = await SendJsonAsync<Contract.CheckoutReadProbeRequest, Contract.CheckoutReadProbeResponse>(
                HttpMethod.Put,
                $"/api/v1/runners/{Uri.EscapeDataString(options.RunnerId)}/checkout-read-probe",
                new(RunnerInstanceId),
                ct);
            CheckoutReadProbeToken = response?.Token;
        }
        catch (TaskServerException exception) when (exception.StatusCode == 404)
        {
            // Older authorities have no renewal route. Keep their original challenge.
        }
    }

    public async Task AdvertiseCapabilitiesAsync(
        IReadOnlyList<Contract.AdvertisedCapabilityDto> capabilities,
        Contract.HostTelemetrySnapshotDto? telemetry,
        long generation,
        CancellationToken ct,
        string? checkoutReadProbeToken = null)
    {
        if (!_useV1 && !_supportsCapabilityAdvertisement) return;
        var options = _options ?? throw new InvalidOperationException("Runner options are unavailable.");
        if (telemetry is not null)
            telemetry = telemetry with
            {
                Structure = _structureCollector?.Sample(options, telemetry, HostMaxParallelism),
                Containers = Directory.Exists("/sys/fs/cgroup/studio.slice") ? null : await RunnerCapabilityProbe.ContainersAsync(ct),
                // AGT-3954: the previous advertisement's round trip is the probed latency of this link.
                TaskServerRoundTripMs = _advertisementRoundTripMs,
            };
        var request = new Contract.CapabilityAdvertisementRequest(
            options.RunnerId,
            RunnerInstanceId,
            _supportsCredentialObservationV2
                ? Contract.CapabilityProtocol.CurrentSchemaVersion
                : Contract.CapabilityProtocol.LegacySchemaVersion,
            DateTime.UtcNow,
            180,
            generation,
            _supportsCredentialObservationV2 ?
                (_supportsCredentialHealthV2 ? capabilities : capabilities.Select(item => item with
                { HealthOutcome = null, ServiceAvailability = null, CredentialHealth = null }).ToArray())
                : capabilities.Select(item => item with
            {
                CredentialGeneration = null,
                CredentialObservedAt = null,
                LastRealSuccessAt = null,
                ExpiryProvenance = null,
                AccessTokenExpiresAt = null,
                EffectiveSource = null,
                NativeFileShadowed = null,
                EvidenceRefs = null,
                HealthOutcome = null,
                ServiceAvailability = null,
                CredentialHealth = null,
            }).ToArray(),
            telemetry,
            RunnerReleaseIdentity.CurrentIdentity,
            _supportsCredentialHealthV2 ? 2 : _supportsCredentialObservationV2 ? 1 : null)
        {
            CheckoutReadProbeToken = checkoutReadProbeToken,
        };
        var roundTrip = System.Diagnostics.Stopwatch.StartNew();
        var snapshot = await SendJsonAsync<Contract.CapabilityAdvertisementRequest, Contract.RunnerCapabilitySnapshotDto>(
            HttpMethod.Put,
            $"/api/v1/runners/{Uri.EscapeDataString(options.RunnerId)}/capabilities",
            request,
            ct);
        _advertisementRoundTripMs = Math.Round(roundTrip.Elapsed.TotalMilliseconds, 1);
        AdoptRoleMaxParallelism(snapshot?.RoleMaxParallelism);
        AdoptClaimLoadThreshold(snapshot?.ClaimLoadThreshold);
        // AGT-5789: every role advertises capabilities, including a review- or gate-only host that
        // never sends a coding claim and so never reaches the other AdoptCodexRunsPerSignIn calls.
        if (snapshot is not null)
        {
            if (!snapshot.CodexRunsPerSignInPending)
                AdoptCodexRunsPerSignIn(snapshot.CodexRunsPerSignIn);
            foreach (var sent in capabilities.Where(item => item.Category == "model-acceptance"))
            {
                var received = snapshot.Capabilities.FirstOrDefault(item => item.Key == sent.Key);
                if (received is not null)
                    RunnerModelAcceptanceProbe.Shared.AcknowledgeAdvertisement(sent, received.AdvertisedStatus);
            }
        }
        if (snapshot?.ConfiguredModelRoutes is { } configuredRoutes)
            RunnerModelAcceptanceProbe.Shared.UseConfiguredModels(configuredRoutes);
        if (SupportsHostPlacementObservation && options.Role == "coding")
            Volatile.Write(ref _placementCapabilities, capabilities);
    }

    public async Task<Contract.HostQuotaClaimResponse?> ClaimHostQuotaAsync(
        Contract.HostQuotaClaimRequest request, CancellationToken ct)
    {
        if (!_useV1 && !_supportsCapabilityAdvertisement) return null;
        try
        {
            return await PostJsonAsync<Contract.HostQuotaClaimRequest, Contract.HostQuotaClaimResponse>(
                $"/api/v1/runners/{Uri.EscapeDataString(_deviceLoginRunnerId)}/quota/claim", request, ct);
        }
        catch (TaskServerException ex) when (ex.StatusCode == 404) { return null; }
    }

    public async Task ReportHostQuotaAsync(Contract.HostQuotaReportRequest request, CancellationToken ct)
    {
        _ = await SendJsonAsync<Contract.HostQuotaReportRequest, object>(HttpMethod.Put,
            $"/api/v1/runners/{Uri.EscapeDataString(_deviceLoginRunnerId)}/quota/report", request, ct);
    }

    /// <summary>
    /// AGT-2820: the review plane's own parallelism recommendation, adopted on
    /// the minutely capability advertisement. This is the review counterpart of
    /// <see cref="AdoptCentralMaxParallelism"/>: before it, the recommendation
    /// was published on a diagnostics endpoint nothing consumed, and a review
    /// host kept claiming up to its static RUNNER_MAX_PARALLELISM while the
    /// product was already answering "2".
    /// </summary>
    private void AdoptRoleMaxParallelism(int? roleMaxParallelism)
    {
        if (roleMaxParallelism is not (>= 0 and <= 256)) return;
        _roleMaxParallelism = roleMaxParallelism;
    }

    /// <summary>
    /// Slots this host may run for its role. The adopted recommendation wins over
    /// the bootstrap RUNNER_MAX_PARALLELISM; an active slot is never cancelled by
    /// a lowered ceiling, it only stops new claims (see ReviewSlotAdmissionPolicy).
    /// </summary>
    internal int RoleMaxParallelism => Math.Clamp(
        _roleMaxParallelism ?? _options?.HostMaxParallelism ?? 1,
        0,
        256);

    public async Task<Contract.HostCliUpdateDto?> GetCliUpdateAsync(CancellationToken ct)
    {
        if (!_useV1) return null;
        var options = _options ?? throw new InvalidOperationException("Runner options are unavailable.");
        var url = $"/api/v1/runners/{Uri.EscapeDataString(options.RunnerId)}/cli-update" +
                  $"?instanceId={Uri.EscapeDataString(RunnerInstanceId)}";
        using var response = await _http.GetAsync(url, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            throw new TaskServerException((int)response.StatusCode, $"GET {url} failed: {Trim(text)}");
        }
        return await response.Content.ReadFromJsonAsync<Contract.HostCliUpdateDto>(Json, ct);
    }

    public async Task<Contract.HostCliUpdateDto?> RecordCliUpdateResultAsync(
        string state,
        string? detail,
        CancellationToken ct)
    {
        if (!_useV1) return null;
        var options = _options ?? throw new InvalidOperationException("Runner options are unavailable.");
        return await PostJsonAsync<Contract.HostCliUpdateResultRequest, Contract.HostCliUpdateDto>(
            $"/api/v1/runners/{Uri.EscapeDataString(options.RunnerId)}/cli-update/result",
            new Contract.HostCliUpdateResultRequest(state, detail),
            ct);
    }

    public async Task<Contract.ProviderCanaryPermitDto> ReserveProviderCanaryAsync(string provider, CancellationToken ct)
    {
        if (!_supportsCredentialHealthV2) return new(true, null, "no-hold");
        var options = _options ?? throw new InvalidOperationException("Runner options are unavailable.");
        var permit = await PostJsonAsync<object, Contract.ProviderCanaryPermitDto>(
            $"/api/v1/runners/{Uri.EscapeDataString(options.RunnerId)}/provider-canary/{Uri.EscapeDataString(provider)}?instanceId={Uri.EscapeDataString(RunnerInstanceId)}",
            new { }, ct);
        return permit ?? new(false, null, "permit-unavailable");
    }

    /// <summary>
    /// AGT-5031: asks the Task Server right before one real provider request of a
    /// live probe. A server that does not announce the admission keeps the old
    /// behaviour and admits it; a DEV server answers under its spend and concurrency cap.
    /// </summary>
    public async Task<Contract.LiveProbeAdmissionDto> AdmitLiveProbeAsync(string provider, CancellationToken ct)
    {
        if (!_supportsLiveProbeAdmission)
            return new(true, null, Contract.LiveProbeAdmissionProtocol.ServerWithoutAdmission);
        var options = _options ?? throw new InvalidOperationException("Runner options are unavailable.");
        var admission = await PostJsonAsync<object, Contract.LiveProbeAdmissionDto>(
            $"/api/v1/runners/{Uri.EscapeDataString(options.RunnerId)}/live-probe/{Uri.EscapeDataString(provider)}?instanceId={Uri.EscapeDataString(RunnerInstanceId)}",
            new { }, ct);
        return admission ?? new(false, null, "admission-unavailable");
    }

    public async Task ReportCapabilityFailureAsync(
        string capabilityKey,
        string classification,
        string reason,
        string idempotencyKey,
        string? claimKind,
        string? claimId,
        long? fence,
        CancellationToken ct)
    {
        if (!_useV1 && !_supportsCapabilityAdvertisement) return;
        var options = _options ?? throw new InvalidOperationException("Runner options are unavailable.");
        var request = new Contract.CapabilityFailureRequest(
            options.RunnerId,
            RunnerInstanceId,
            capabilityKey,
            classification,
            reason,
            DateTime.UtcNow,
            idempotencyKey,
            claimKind,
            claimId,
            fence);
        _ = await PostJsonAsync<Contract.CapabilityFailureRequest, Contract.CapabilityFailureResponse>(
            $"/api/v1/runners/{Uri.EscapeDataString(options.RunnerId)}/capability-failures",
            request,
            ct);
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers = { PreserveLegacyRequestShape },
            },
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    private static void PreserveLegacyRequestShape(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Type == typeof(HostTelemetrySample))
        {
            // Studio omits nulls from its telemetry reads. Runner claims have
            // always included these fields, even when the host cannot sample them.
            foreach (var property in typeInfo.Properties)
            {
                if (property.Name is "placement" or "networkReceiveBytesPerSecond" or "networkTransmitBytesPerSecond")
                    property.ShouldSerialize = (_, _) => true;
            }
        }
        else if (typeInfo.Type == typeof(OrchestratorTokenUsage))
        {
            // Studio also stores call provenance that older chat runners omitted.
            foreach (var property in typeInfo.Properties)
            {
                if (property.Name is "usageNormalization" or "thinkingLevel" or "sessionMode" or "cliType" or "host" or "pinnedModel")
                    property.ShouldSerialize = (_, value) => value is not null;
                else if (property.Name is "modelMismatch")
                    property.ShouldSerialize = (_, value) => value is true;
            }
        }
    }

    public async Task<RunLeaseResponse> RenewLeaseAsync(RunLeaseHeartbeatRequest req, CancellationToken ct,
        bool exactContainerAuthority = false)
    {
        if (!_useV1)
            return await PostJsonAsync<RunLeaseHeartbeatRequest, RunLeaseResponse>("/api/runner/lease/renew", req, ct)
                   ?? new RunLeaseResponse("Invalid", false, null, "Empty renew response.");
        var authority = V1Authority(req.TaskKey);
        var response = await PostJsonAsync<Contract.LeaseRenewRequest, Contract.LeaseResponse>(
            $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/lease/renew",
            new Contract.LeaseRenewRequest(
                req.RunnerId,
                authority.InstanceId,
                req.LeaseId,
                req.FencingToken,
                req.RequestedTtlSeconds ?? 120,
                req.Inventory,
                req.StartedPromptSha256),
            ct);
        if (response?.Lease is not null)
        {
            // The v1 coding lease uses its fence as the container authority epoch.
            if (exactContainerAuthority && (response.Lease.RunId != req.AttemptId
                || response.Lease.LeaseId != req.LeaseId || response.Lease.Fence != req.FencingToken
                || response.Lease.Fence != (req.AuthorityEpoch > 0 ? req.AuthorityEpoch : req.FencingToken)
                || response.Lease.RunnerId != req.RunnerId || response.Lease.InstanceId != authority.InstanceId))
                return new RunLeaseResponse("Superseded", false, null, "Container lease identity changed.");
            var updated = authority.Lease with { ExpiresAt = response.Lease.ExpiresAt };
            _v1Leases[req.TaskKey] = (authority.RunId, updated, authority.InstanceId);
            return new RunLeaseResponse(
                "Renewed",
                true,
                updated,
                ReconciliationActions: response.ReconciliationActions,
                StopRequest: FromContract(response.StopRequest));
        }
        return new RunLeaseResponse(
            response?.Status ?? "Invalid",
            false,
            authority.Lease,
            response?.Message,
            StopRequest: FromContract(response?.StopRequest),
            ReconciliationActions: response?.ReconciliationActions);
    }

    internal async Task<RunLeaseInfoDto> ReconcileOutboxAuthorityAsync(
        RunOutboxAuthority authority,
        int requestedTtlSeconds,
        CancellationToken ct)
    {
        if (!_useV1)
            throw new InvalidOperationException(
                "Durable outbox reconciliation requires the versioned Task Server.");
        var response = await PostJsonAsync<Contract.LeaseRenewRequest, Contract.LeaseResponse>(
            $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/lease/renew",
            new Contract.LeaseRenewRequest(
                authority.RunnerId,
                authority.InstanceId,
                authority.LeaseId,
                authority.Fence,
                requestedTtlSeconds),
            ct);
        var lease = response?.Lease
                    ?? throw new TaskServerException(
                        409,
                        response?.Message
                        ?? "Task Server did not confirm durable outbox authority.");
        if (!string.Equals(lease.RunId, authority.RunId, StringComparison.Ordinal)
            || !string.Equals(lease.RunnerId, authority.RunnerId, StringComparison.Ordinal)
            || !string.Equals(lease.InstanceId, authority.InstanceId, StringComparison.Ordinal)
            || !string.Equals(lease.LeaseId, authority.LeaseId, StringComparison.Ordinal)
            || lease.Fence != authority.Fence)
        {
            throw new InvalidDataException(
                $"Task Server renewed mismatched outbox authority for run '{authority.RunId}'.");
        }
        var restored = new RunLeaseInfoDto(
            authority.TaskKey,
            authority.RunnerId,
            authority.RunnerId,
            _options?.Hostname ?? "recovery",
            Environment.ProcessId,
            _options?.BackendName ?? "task-server",
            authority.LeaseId,
            authority.Fence,
            lease.AcquiredAt,
            lease.ExpiresAt,
            authority.RunId);
        _v1Leases[authority.TaskKey] = (authority.RunId, restored, authority.InstanceId);
        return restored;
    }

    /// <summary>
    /// Restore the exact completed lease for bounded artifact replay. The Task
    /// Server checks runner, instance, lease, and fence on each write and
    /// rejects replay after a successor fence is issued.
    /// </summary>
    public void RestoreCompletedOutboxAuthority(RunOutboxAuthority authority)
    {
        if (!_useV1)
            throw new InvalidOperationException("Completed artifact replay requires the versioned Task Server.");
        _v1Leases[authority.TaskKey] = (
            authority.RunId,
            new RunLeaseInfoDto(
                authority.TaskKey,
                authority.RunnerId,
                authority.RunnerId,
                _options?.Hostname ?? "recovery",
                Environment.ProcessId,
                _options?.BackendName ?? "task-server",
                authority.LeaseId,
                authority.Fence,
                DateTime.UtcNow,
                DateTime.UtcNow,
                authority.RunId),
            authority.InstanceId);
    }

    private static RunStopDirectiveDto? FromContract(Contract.RunStopDirective? directive)
        => directive is null
            ? null
            : new RunStopDirectiveDto(
                directive.TaskKey,
                directive.Reason,
                directive.RequestedAtUtc,
                directive.AttemptId,
                directive.RequestedBy,
                directive.CommandId,
                directive.FencingToken);

    public async Task<RunLeaseResponse> ReleaseLeaseAsync(RunLeaseReleaseRequest req, CancellationToken ct)
    {
        if (!_useV1)
            return await PostJsonAsync<RunLeaseReleaseRequest, RunLeaseResponse>("/api/runner/lease/release", req, ct)
                   ?? new RunLeaseResponse("Invalid", false, null, "Empty release response.");
        if (_v1CompletedLeases.TryGetValue(req.TaskKey, out var completedLeaseId)
            && _v1Leases.TryGetValue(req.TaskKey, out var completedAuthority)
            && string.Equals(completedLeaseId, req.LeaseId, StringComparison.Ordinal)
            && string.Equals(completedAuthority.Lease.RunnerId, req.RunnerId, StringComparison.Ordinal)
            && completedAuthority.Lease.FencingToken == req.FencingToken)
        {
            ForgetCompletedLease(req.TaskKey, req.LeaseId);
            return new RunLeaseResponse("Released", false, null, "Run already completed by Task Server.");
        }
        if (!_v1Leases.TryGetValue(req.TaskKey, out var cached))
        {
            _v1TaskBodies.TryRemove(req.TaskKey, out _);
            _hostAcceptedWork.TryRemove(req.TaskKey, out _);
            return new RunLeaseResponse("Released", false, null, "Run already completed and closed by Task Server.");
        }
        var authority = cached;
        Contract.LeaseResponse? response;
        try
        {
            response = await PostJsonAsync<Contract.LeaseReleaseRequest, Contract.LeaseResponse>(
                $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/lease/release",
                new Contract.LeaseReleaseRequest(
                    req.RunnerId,
                    authority.InstanceId,
                    req.LeaseId,
                    req.FencingToken,
                    req.Outcome ?? "runner-process-missing",
                    string.IsNullOrWhiteSpace(req.SalvageBranch)
                    || string.IsNullOrWhiteSpace(req.SalvageCommitSha)
                        ? null
                        : new Contract.LeaseReleaseSalvage(
                            req.SalvageBranch,
                            req.SalvageCommitSha,
                            req.Detail),
                    req.Detail),
                ct);
        }
        catch (TaskServerException ex) when (RemoteTaskRunner.IsSettledReleaseRefusal(ex))
        {
            // The server holds no lease for this runner any more; drop the cached
            // authority as a settled release would, and let the caller settle.
            ForgetReleasedLease(req.TaskKey);
            throw;
        }
        ForgetReleasedLease(req.TaskKey);
        return new RunLeaseResponse(response?.Status ?? "Released", false, authority.Lease, response?.Message);
    }

    private void ForgetReleasedLease(string taskKey)
    {
        _v1Leases.TryRemove(taskKey, out _);
        _v1TaskBodies.TryRemove(taskKey, out _);
        _hostAcceptedWork.TryRemove(taskKey, out _);
    }

    internal void ForgetCompletedLease(string taskKey, string leaseId)
    {
        if (!_v1Leases.TryGetValue(taskKey, out var authority)
            || !string.Equals(authority.Lease.LeaseId, leaseId, StringComparison.Ordinal))
            return;
        _v1CompletedLeases.TryRemove(taskKey, out _);
        _v1Leases.TryRemove(taskKey, out _);
        _v1TaskBodies.TryRemove(taskKey, out _);
        _hostAcceptedWork.TryRemove(taskKey, out _);
    }

    /// <summary>
    /// Best-effort diagnostic event on the card's runner-event journal, which
    /// the card timeline reads. The durable Task Server records the same text
    /// through the shipped log line instead. A failed write is logged, never thrown.
    /// </summary>
    public async Task RecordRunnerDiagnosticAsync(string taskKey, RunLeaseInfoDto lease, string code,
        string message, Action<string>? log, CancellationToken ct)
    {
        if (_useV1) return;
        try
        {
            await PostJsonWithoutResponseAsync(
                "/api/runner/events",
                new RunnerEventIngestRequest(
                    taskKey, "diagnostic", DateTime.UtcNow, message, lease.RunnerId, lease.LeaseId,
                    lease.FencingToken, $"{code}:{lease.AttemptId ?? lease.LeaseId}", Severity: "warning", Code: code),
                ct);
        }
        catch (Exception ex) when (ex is TaskServerException or HttpRequestException or TaskCanceledException
                                       && !ct.IsCancellationRequested)
        {
            log?.Invoke($"runner-diagnostic-event-failed task={taskKey} code={code}: {ex.Message}");
        }
    }

    public async Task<LogIngestResponse?> IngestLogsAsync(LogIngestRequest req, CancellationToken ct)
    {
        if (!_useV1)
        {
            var response = await PostJsonAsync<LogIngestRequest, LogIngestResponse>(
                "/api/runner/logs",
                req,
                ct);
            foreach (var line in req.Lines)
            {
                if (!Contract.ProtocolNoveltyTelemetry.TryParseMarker(line.Text, out var novelty))
                    continue;
                var eventId = $"protocol-novelty:{req.AttemptId ?? req.LeaseId ?? req.TaskKey}:" +
                              $"{novelty.Cli}:{novelty.FrameType}:{novelty.Occurrence}:{novelty.PayloadSha256}";
                await PostJsonWithoutResponseAsync(
                    "/api/runner/events",
                    new RunnerEventIngestRequest(
                        req.TaskKey,
                        "diagnostic",
                        line.Timestamp,
                        novelty.ToDiagnosticMessage(),
                        req.RunnerId,
                        req.LeaseId,
                        req.FencingToken,
                        eventId,
                        novelty.Cli,
                        Severity: "warning",
                        Code: "cli-frame-unknown"),
                    ct);
            }
            return response;
        }
        var authority = V1Authority(req.TaskKey);
        var appended = 0;
        foreach (var line in req.Lines)
        {
            var key = $"runner-log:{authority.RunId}:{line.Timestamp:O}:{appended}:{Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(line.Text)))[..12]}";
            var kind = ClassifyV1Event(line);
            await PostJsonAsync<Contract.EventIngestRequest, Contract.EventDto>(
                $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/events",
                new Contract.EventIngestRequest(
                    $"evt_{Guid.NewGuid():N}",
                    kind,
                    JsonSerializer.Serialize(line, Json),
                    key,
                    authority.Lease.FencingToken,
                    line.Timestamp),
                ct);
            appended++;
        }
        return new LogIngestResponse(req.TaskKey, appended);
    }

    internal static string ClassifyV1Event(CliOutputLine line)
    {
        if (string.Equals(line.Stream, "system", StringComparison.OrdinalIgnoreCase))
        {
            if (line.Text.StartsWith(Contract.StatusCommandRunSummary.LogPrefix, StringComparison.Ordinal))
                return Contract.StatusCommandRunSummary.EventKind;
            if (Contract.ProtocolNoveltyTelemetry.TryParseMarker(line.Text, out _))
                return Contract.LifecycleEventKinds.ProtocolUnknownFrame;
            if (line.Text.Contains("runner transport disconnected", StringComparison.Ordinal))
                return Contract.LifecycleEventKinds.RunnerDisconnected;
            if (line.Text.Contains("runner transport reconnected", StringComparison.Ordinal))
                return Contract.LifecycleEventKinds.RunnerReconnected;
            return Contract.LifecycleEventKinds.RunnerTrace;
        }
        if (!string.Equals(line.Stream, "stdout", StringComparison.OrdinalIgnoreCase))
            return "runner.diagnostic";

        try
        {
            using var document = JsonDocument.Parse(line.Text);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("type", out var typeElement))
            {
                var type = typeElement.GetString();
                if (type is not null
                    && (type.Contains("tool", StringComparison.OrdinalIgnoreCase)
                        || type.Contains("command", StringComparison.OrdinalIgnoreCase)))
                    return Contract.LifecycleEventKinds.ToolTrace;
            }
        }
        catch (JsonException)
        {
            // Plain agent text is still a typed agent-message event. The raw
            // line remains inside the bounded event payload for canonical replay.
        }

        return Contract.LifecycleEventKinds.AgentMessage;
    }

    public async Task<ArtifactIngestResponse?> UploadArtifactsAsync(ArtifactIngestRequest req, CancellationToken ct)
    {
        if (!_useV1) return await PostJsonAsync<ArtifactIngestRequest, ArtifactIngestResponse>("/api/runner/artifacts", req, ct);
        // The runner, instance, lease, and fence bind each upload to its attempt
        // before completion.
        var authority = OutboxAuthority(req.TaskKey);
        var files = new List<string>();
        if (req.Artifacts.Count > 1)
        {
            var package = await PostJsonAsync<Contract.ArtifactPackageRequest, Contract.ArtifactPackageResponse>(
                $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/artifacts/package",
                new Contract.ArtifactPackageRequest(
                    req.Artifacts.Select(artifact =>
                    {
                        var sha = artifact.Sha256 ?? Convert.ToHexString(
                            SHA256.HashData(Convert.FromBase64String(artifact.ContentBase64))).ToLowerInvariant();
                        return new Contract.ArtifactPackageFile(
                            $"art_{Guid.NewGuid():N}", artifact.Path, MediaType(artifact.Path),
                            artifact.ContentBase64, sha, ArtifactKey(authority.RunId, artifact.Path, sha));
                    }).ToList(),
                    authority.Fence, authority.RunnerId, authority.InstanceId, authority.LeaseId),
                ct) ?? throw new TaskServerException(502, "Task Server returned an empty artifact package acknowledgement.");
            return new ArtifactIngestResponse(req.TaskKey, package.Stored.Count, package.Stored.ToList(),
                Refused: package.Refused.ToList());
        }
        foreach (var artifact in req.Artifacts)
        {
            var bytes = Convert.FromBase64String(artifact.ContentBase64);
            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var key = ArtifactKey(authority.RunId, artifact.Path, sha);
            if (bytes.Length > ArtifactChunkBytes)
            {
                await UploadArtifactChunksAsync(authority, artifact.Path, bytes, sha, key, ct);
            }
            else
            {
                await PostJsonAsync<VersionedArtifactIngestRequest, Contract.ArtifactDto>(
                    $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/artifacts",
                    new VersionedArtifactIngestRequest(
                        $"art_{Guid.NewGuid():N}",
                        artifact.Path,
                        MediaType(artifact.Path),
                        artifact.ContentBase64,
                        sha,
                        key,
                        authority.Fence,
                        authority.RunnerId,
                        authority.InstanceId,
                        authority.LeaseId),
                    ct);
            }
            files.Add(artifact.Path);
        }
        if (!req.FinalizeResult)
            return new ArtifactIngestResponse(req.TaskKey, files.Count, files);

        var finalization = await FinalizeResultWithRetryAsync(req.TaskKey, ct);
        return new ArtifactIngestResponse(
            req.TaskKey,
            files.Count,
            files,
            ResultDocumentGenerated: finalization.Status == Contract.ResultFinalizationStatus.Ready,
            ResultDocumentStatus: finalization.Status == Contract.ResultFinalizationStatus.Ready
                ? "generated"
                : $"degraded:{finalization.Error ?? "summary retry budget exhausted"}");
    }

    /// <summary>The same for a file sent alone and in a package, so neither stores a second copy.</summary>
    private static string ArtifactKey(string runId, string path, string sha) => $"runner-artifact:{runId}:{path}:{sha}";

    /// <summary>A larger file travels alone; the versioned plane sends it in chunks.</summary>
    internal long LargestPackagedFileBytes
        => _useV1 ? ArtifactChunkBytes : Contract.ArtifactPackageProtocol.MaxContentBytes;

    private async Task UploadArtifactChunksAsync(
        RunOutboxAuthority authority, string path, byte[] bytes,
        string sha, string key, CancellationToken ct, long? sequence = null,
        string? artifactId = null)
    {
        var baseUrl = $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/artifact-chunks";
        var count = (bytes.Length + ArtifactChunkBytes - 1) / ArtifactChunkBytes;
        using var response = await _http.GetAsync(
            $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/artifact-chunks/{sha}?count={count}&sizeBytes={bytes.LongLength}", ct);
        if (!response.IsSuccessStatusCode)
            throw new TaskServerException((int)response.StatusCode,
                $"Artifact chunk status failed: {(int)response.StatusCode}",
                ProxyErrorCode((int)response.StatusCode));
        var status = await response.Content.ReadFromJsonAsync<Contract.ArtifactChunkStatus>(Json, ct)
            ?? throw new InvalidDataException("Task Server returned empty artifact chunk status.");
        var received = status.ReceivedIndices.ToHashSet();
        for (var index = 0; index < count; index++)
        {
            if (received.Contains(index)) continue;
            var offset = index * ArtifactChunkBytes;
            var length = Math.Min(ArtifactChunkBytes, bytes.Length - offset);
            await PostJsonAsync<Contract.ArtifactChunkRequest, Contract.ArtifactChunkStatus>(
                baseUrl,
                new Contract.ArtifactChunkRequest(path, MediaType(path), sha, bytes.LongLength,
                    index, count, Convert.ToBase64String(bytes.AsSpan(offset, length))), ct);
        }
        await PostJsonAsync<Contract.ArtifactChunkCompleteRequest, Contract.ArtifactDto>(
            $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/artifact-chunks/complete",
            new Contract.ArtifactChunkCompleteRequest(artifactId ?? $"art_{Guid.NewGuid():N}", path,
                MediaType(path), sha, bytes.LongLength, count, key, authority.Fence,
                authority.RunnerId, authority.InstanceId, authority.LeaseId, sequence), ct);
    }

    public async Task<ArtifactTransferLimitsResponse> GetArtifactTransferLimitsAsync(
        string taskKey,
        CancellationToken ct)
    {
        var url = _useV1
            ? "/api/v1/artifact-limits"
            : $"/api/runner/artifacts/limits?taskKey={Uri.EscapeDataString(taskKey)}";
        using var response = await _http.GetAsync(url, ct);
        if (response.IsSuccessStatusCode)
        {
            return await response.Content.ReadFromJsonAsync<ArtifactTransferLimitsResponse>(Json, ct)
                   ?? throw new InvalidDataException("Task Server returned empty artifact limits.");
        }
        var detail = await response.Content.ReadAsStringAsync(ct);
        throw new TaskServerException(
            (int)response.StatusCode,
            $"GET {url} -> {(int)response.StatusCode}: {Trim(detail)}");
    }

    public async Task ReportArtifactTransferAsync(
        ArtifactTransferReportRequest request,
        CancellationToken ct)
    {
        if (!_useV1)
        {
            await PostJsonWithoutResponseAsync("/api/runner/artifacts/outcome", request, ct);
            return;
        }
        var authority = V1Authority(request.TaskKey);
        var payload = JsonSerializer.Serialize(request, Json);
        var key = $"artifact-outcome:{authority.RunId}:{WireDigest.Hash(payload)}";
        await SendJsonAsync<Contract.EventIngestRequest, Contract.EventDto>(
            HttpMethod.Post,
            $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/events",
            new Contract.EventIngestRequest(
                $"evt_{HashId(key)}",
                "runner.artifact-partial",
                payload,
                key,
                authority.Lease.FencingToken,
                DateTime.UtcNow,
                authority.Lease.RunnerId,
                authority.InstanceId,
                authority.Lease.LeaseId),
            ct);
    }

    private async Task<Contract.ResultFinalizationDto> FinalizeResultWithRetryAsync(
        string taskKey,
        CancellationToken ct)
    {
        var authority = V1Authority(taskKey);
        var attempt = 1;
        while (true)
        {
            var response = await PostJsonAsync<Contract.ResultFinalizationRequest, Contract.ResultFinalizationDto>(
                               $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/result-finalization",
                               new Contract.ResultFinalizationRequest(
                                   authority.Lease.RunnerId,
                                   authority.InstanceId,
                                   authority.Lease.LeaseId,
                                   authority.Lease.FencingToken,
                                   attempt,
                                   $"result-finalization:{authority.RunId}:{authority.Lease.FencingToken}:{attempt}"),
                               ct)
                           ?? throw new TaskServerException(
                               502,
                               "Task Server returned an empty Result-finalization acknowledgement.");
            if (response.Status is Contract.ResultFinalizationStatus.Ready
                or Contract.ResultFinalizationStatus.Degraded)
                return response;
            if (response.Status != Contract.ResultFinalizationStatus.Retryable)
                throw new InvalidDataException(
                    $"Task Server returned unsupported Result-finalization status '{response.Status}'.");
            if (response.Attempt >= response.MaxAttempts)
                throw new InvalidDataException(
                    "Task Server left Result finalization retryable after its retry budget was exhausted.");
            attempt = response.Attempt + 1;
        }
    }

    public async Task<RemoteRunCompletionResponse?> CompleteRunAsync(RemoteRunCompletionRequest req, CancellationToken ct)
    {
        if (!_useV1) return await PostJsonAsync<RemoteRunCompletionRequest, RemoteRunCompletionResponse>("/api/runner/completion", req, ct);
        var authority = V1Authority(req.TaskKey);
        var typedOutcome = req.OutcomeDecision?.Outcome.ToString() ?? req.Outcome;
        _ = await PostJsonAsync<Contract.CompleteRunRequest, Contract.RunDto>(
            $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/completion",
            new Contract.CompleteRunRequest(
                req.RunnerId,
                authority.InstanceId,
                req.LeaseId,
                req.FencingToken,
                typedOutcome,
                req.Reason,
                IdempotencyKey: req.IdempotencyKey,
                OutcomeDecision: req.OutcomeDecision,
                NeedsInputMessage: req.NeedsInputMessage,
                SalvageBranch: req.SalvageRecoveryBranch ?? req.SalvageBranch,
                SalvageCommitSha: req.SalvageRecoveryCommitSha ?? req.SalvageCommitSha,
                // AGT-2820: gate items are not legacy-only. A completion that
                // names an incident must name it on both planes.
                GateItems: req.GateItems,
                SessionContinuation: req.SessionContinuation),
            ct);
        _v1CompletedLeases[req.TaskKey] = req.LeaseId;
        var targetState = string.Equals(typedOutcome,
            Contract.ExecutionOutcomeKind.MechanicalFallback.ToString(), StringComparison.Ordinal)
            || string.Equals(typedOutcome,
                Contract.ExecutionOutcomeKind.TransientModelCapacity.ToString(), StringComparison.Ordinal)
            || req.OutcomeDecision?.Outcome == Contract.ExecutionOutcomeKind.ProviderSignInExpired
            ? "2-ready"
            : !string.IsNullOrWhiteSpace(req.NeedsInputMessage)
                || req.OutcomeDecision?.Outcome == Contract.ExecutionOutcomeKind.ProviderRejectedRequest
                ? "5-human-review" : "4-auto-review";
        return new RemoteRunCompletionResponse(req.TaskKey, typedOutcome, targetState);
    }

    public async Task ReportRevokedReferenceAsync(
        RunLeaseInfoDto lease, string branch, string commitSha, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(lease.AttemptId)) return;
        var instanceId = _useV1 ? V1Authority(lease.TaskKey).InstanceId : RunnerInstanceId;
        if (string.IsNullOrWhiteSpace(instanceId)) return;
        var url = _useV1
            ? $"/api/v1/runs/{Uri.EscapeDataString(lease.AttemptId)}/revoked-reference"
            : $"/api/runner/lease/{Uri.EscapeDataString(lease.AttemptId)}/revoked-reference";
        await PostJsonWithoutResponseAsync(url,
            new Contract.RevokedRunReferenceRequest(
                lease.RunnerId, instanceId, lease.LeaseId, lease.FencingToken,
                branch, commitSha), ct);
    }

    public async Task<ResultHandoffAck> AcknowledgeResultHandoffAsync(
        RunOutboxAuthority authority,
        RunOutboxItem item,
        ImmutableResultEnvelope envelope,
        CancellationToken ct)
    {
        var digest = ResultEnvelopeDigest.Compute(envelope);
        return await SendJsonAsync<ResultHandoffRequest, ResultHandoffAck>(
                   HttpMethod.Put,
                   $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/result-handoff",
                   new ResultHandoffRequest(
                       authority.RunnerId,
                       authority.InstanceId,
                       authority.LeaseId,
                       authority.Fence,
                       item.Sequence,
                       item.IdempotencyKey,
                       digest,
                       envelope),
                   ct)
               ?? throw new TaskServerException(502, "Task Server returned an empty result handoff acknowledgement.");
    }

    public async Task SendOutboxItemAsync(
        RunOutboxAuthority authority,
        RunOutboxItem item,
        CancellationToken ct)
    {
        switch (item.Kind)
        {
            case "artifact":
            {
                var payload = JsonSerializer.Deserialize<DurableArtifactPayload>(item.PayloadJson, Json)
                              ?? throw new InvalidDataException("Durable artifact payload is empty.");
                var bytes = Convert.FromBase64String(payload.ContentBase64);
                if (bytes.Length > ArtifactChunkBytes)
                {
                    await UploadArtifactChunksAsync(authority, payload.Name, bytes,
                        payload.Sha256, item.IdempotencyKey, ct, item.Sequence,
                        $"art_{HashId(item.IdempotencyKey)}");
                    return;
                }
                await SendJsonAsync<VersionedArtifactIngestRequest, Contract.ArtifactDto>(
                    HttpMethod.Post,
                    $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/artifacts",
                    new VersionedArtifactIngestRequest(
                        $"art_{HashId(item.IdempotencyKey)}",
                        payload.Name,
                        payload.MediaType,
                        payload.ContentBase64,
                        payload.Sha256,
                        item.IdempotencyKey,
                        authority.Fence,
                        authority.RunnerId,
                        authority.InstanceId,
                        authority.LeaseId,
                        item.Sequence),
                    ct);
                return;
            }
            case "final-result":
            {
                var envelope = JsonSerializer.Deserialize<ImmutableResultEnvelope>(item.PayloadJson, Json)
                               ?? throw new InvalidDataException("Durable result envelope payload is empty.");
                _ = await AcknowledgeResultHandoffAsync(authority, item, envelope, ct);
                return;
            }
            case "completion":
            {
                var payload = JsonSerializer.Deserialize<DurableCompletionPayload>(item.PayloadJson, Json)
                              ?? throw new InvalidDataException("Durable completion payload is empty.");
                var request = new Contract.CompleteRunRequest(
                    authority.RunnerId,
                    authority.InstanceId,
                    authority.LeaseId,
                    authority.Fence,
                    payload.Outcome,
                    payload.Summary,
                    payload.ResultEnvelopeDigest,
                    item.IdempotencyKey,
                    item.Sequence,
                    payload.OutcomeDecision,
                    payload.NeedsInputMessage,
                    payload.SalvageBranch,
                    payload.SalvageCommitSha,
                    payload.GateItems,
                    payload.SessionContinuation);
                var path = $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/completion";
                Contract.RunDto? receipt;
                try
                {
                    receipt = await SendJsonAsync<Contract.CompleteRunRequest, Contract.RunDto>(
                        HttpMethod.Post, path, request, ct);
                }
                catch (TaskServerException ex) when (
                    ex.StatusCode == 409 && ex.ErrorCode == "host-post-processing-incomplete"
                    && _hostAcceptedWork.TryGetValue(authority.TaskKey, out var acceptance)
                    && acceptance.Run.RunId == authority.RunId
                    && acceptance.Lease.LeaseId == authority.LeaseId
                    && acceptance.Lease.Fence == authority.Fence
                    && acceptance.Lease.InstanceId == authority.InstanceId
                    && acceptance.Lease.RunnerId == authority.RunnerId)
                {
                    // Older journals could contain a completion before its host
                    // steps ran. A settled replay returns the receipt directly.
                    await CompleteHostPostProcessingAsync(authority.TaskKey, payload.ResultEnvelopeDigest, ct);
                    receipt = await SendJsonAsync<Contract.CompleteRunRequest, Contract.RunDto>(
                        HttpMethod.Post, path, request, ct);
                }
                if (receipt is null || !string.Equals(receipt.RunId, authority.RunId, StringComparison.Ordinal)
                    || receipt.Fence != authority.Fence)
                    throw new TaskServerException(502, "Task Server returned no matching completion acknowledgement.");
                _v1CompletedLeases[authority.TaskKey] = authority.LeaseId;
                return;
            }
            default:
                var eventKind = $"runner.{item.Kind}";
                if (string.Equals(item.Kind, "log", StringComparison.Ordinal))
                {
                    var line = JsonSerializer.Deserialize<CliOutputLine>(item.PayloadJson, Json)
                               ?? throw new InvalidDataException("Durable log payload is empty.");
                    eventKind = ClassifyV1Event(line);
                }
                await SendJsonAsync<Contract.EventIngestRequest, Contract.EventDto>(
                    HttpMethod.Post,
                    $"/api/v1/runs/{Uri.EscapeDataString(authority.RunId)}/events",
                    new Contract.EventIngestRequest(
                        $"evt_{HashId(item.IdempotencyKey)}",
                        eventKind,
                        item.PayloadJson,
                        item.IdempotencyKey,
                        authority.Fence,
                        item.CreatedAt,
                        authority.RunnerId,
                        authority.InstanceId,
                        authority.LeaseId,
                        item.Sequence),
                    ct);
                return;
        }
    }

    public async Task ReportOutboxAsync(
        string runnerId,
        string instanceId,
        DurableRunOutbox outbox,
        CancellationToken ct)
    {
        var snapshot = outbox.Snapshot;
        _ = await SendJsonAsync<RunnerOutboxStatusRequest, RunnerOutboxStatusDto>(
            HttpMethod.Put,
            $"/api/v1/runners/{Uri.EscapeDataString(runnerId)}/outbox-status",
            new RunnerOutboxStatusRequest(
                instanceId,
                snapshot.LastSequence,
                snapshot.LastAcknowledgedSequence,
                snapshot.BacklogCount,
                snapshot.OldestUnacknowledgedSequence,
                snapshot.FinalHandoffState,
                outbox.Authority.RunId,
                snapshot.EnvelopeDigest,
                DateTime.UtcNow),
            ct);
    }

    /// <summary>Fetch a text file from the task's job folder, e.g. prompt.md. Returns null on 404.</summary>
    public async Task<string?> ReadTaskFileAsync(string jobId, string relativePath, CancellationToken ct)
    {
        if (_useV1 && string.Equals(relativePath, "prompt.md", StringComparison.OrdinalIgnoreCase))
            return _v1TaskBodies.TryGetValue(jobId, out var body) ? body : null;
        var url = $"/api/tasks/{Uri.EscapeDataString(jobId)}/files/{relativePath}";
        using var resp = await _http.GetAsync(url, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    /// <summary>Fetch a task attachment through the same authenticated HTTP client as the claim.</summary>
    public async Task<byte[]> ReadTaskAttachmentAsync(
        string taskKey, string fileName, long maxBytes, CancellationToken ct)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        var url = _useV1
            ? $"/api/v1/runner/tasks/{Uri.EscapeDataString(taskKey)}/attachments/{Uri.EscapeDataString(fileName)}"
            : $"/api/tasks/{Uri.EscapeDataString(taskKey)}/attachments/{Uri.EscapeDataString(fileName)}";
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new TaskServerException((int)response.StatusCode,
                $"GET task attachment '{fileName}' failed with {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException($"Task attachment '{fileName}' exceeds the server request limit.");
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        using var destination = new MemoryStream();
        var buffer = new byte[81920];
        int count;
        while ((count = await source.ReadAsync(buffer, ct)) > 0)
        {
            if (destination.Length + count > maxBytes)
                throw new InvalidDataException($"Task attachment '{fileName}' exceeds the server request limit.");
            await destination.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        return destination.ToArray();
    }

    public async Task<ProviderComparisonSnapshot> ReadProviderComparisonAsync(
        ProviderComparisonQuery query, CancellationToken ct)
    {
        if (_options is null) return new(null, null);
        var url = $"/api/v1/runners/{Uri.EscapeDataString(_options.RunnerId)}/provider-comparison"
            + $"?provider={Uri.EscapeDataString(query.Provider)}"
            + $"&generation={Uri.EscapeDataString(query.Generation ?? "")}"
            + $"&requestShape={Uri.EscapeDataString(query.RequestShape)}"
            + $"&effectiveSource={Uri.EscapeDataString(query.EffectiveSource)}"
            + $"&failureSignature={Uri.EscapeDataString(query.FailureSignature)}";
        using var response = await _http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode) return new(null, null);
        var metadata = await response.Content.ReadFromJsonAsync<Contract.ProviderProbeComparisonResponseDto>(Json, ct);
        var evidence = metadata?.Comparison;
        return new(metadata?.CredentialIdentity,
            evidence is null ? null : new ProviderComparisonEvidence(
                evidence.Provider, evidence.Service, evidence.RequestShape,
                evidence.FailureSignature, evidence.LastIndependentSuccessAt,
                evidence.ObservedAt, evidence.IndependentCredential,
                evidence.ComparableEndpoint, evidence.HostId,
                evidence.CredentialIdentity, evidence.ExecutedOnComparisonHost));
    }

    private async Task<TResp?> PostJsonAsync<TReq, TResp>(string url, TReq body, CancellationToken ct)
        => await SendJsonAsync<TReq, TResp>(HttpMethod.Post, url, body, ct);

    private async Task PostJsonWithoutResponseAsync<TReq>(string url, TReq body, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(url, body, Json, ct);
        if (response.IsSuccessStatusCode) return;

        var text = await response.Content.ReadAsStringAsync(ct);
        throw new TaskServerException(
            (int)response.StatusCode,
            $"POST {url} -> {(int)response.StatusCode}: {Trim(text)}",
            TryReadApiErrorCode(text));
    }

    internal static JsonSerializerOptions RequestJson(Type requestType)
        => requestType.Assembly == typeof(Contract.ProtocolRangeDto).Assembly
            && requestType.Namespace != typeof(RunnerClaimRequest).Namespace
            ? TaskServerContractJson
            : Json;

    private async Task<TResp?> SendJsonAsync<TReq, TResp>(HttpMethod method, string url, TReq body,
        CancellationToken ct, bool allowEmptyResponse = false, bool allowNoContentResponse = false)
    {
        // The standalone Task Server's established HTTP contract uses numeric
        // enum values. Legacy monolith DTOs continue to use string enums.
        var requestJson = RequestJson(typeof(TReq));
        using var request = new HttpRequestMessage(method, url)
        {
            Content = JsonContent.Create(body, options: requestJson),
        };
        using var resp = await _http.SendAsync(request, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var text = await resp.Content.ReadAsStringAsync(ct);
            var errorCode = TryReadApiErrorCode(text)
                ?? (url == "/api/runner/completion"
                    ? TryReadError<RemoteRunCompletionResponse>(text)?.FailureClassification
                    : null);
            throw new TaskServerException(
                (int)resp.StatusCode,
                $"POST {url} -> {(int)resp.StatusCode}: {(resp.StatusCode == HttpStatusCode.RequestEntityTooLarge ? text : Trim(text))}",
                ProxyErrorCode((int)resp.StatusCode) ?? errorCode);
        }
        if (allowNoContentResponse && resp.StatusCode == HttpStatusCode.NoContent) return default;
        if (allowEmptyResponse)
        {
            if (resp.StatusCode == HttpStatusCode.NoContent) return default;
            var responseBody = await resp.Content.ReadAsStringAsync(ct);
            return string.IsNullOrWhiteSpace(responseBody)
                ? default : JsonSerializer.Deserialize<TResp>(responseBody, Json);
        }
        return await resp.Content.ReadFromJsonAsync<TResp>(Json, ct);
    }

    private (string RunId, RunLeaseInfoDto Lease, string InstanceId) V1Authority(string taskKey)
        => _v1Leases.TryGetValue(taskKey, out var authority)
            ? authority
            : throw new TaskServerException(409, $"No v1 run authority is cached for task '{taskKey}'.");

    private static string MediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".json" => "application/json",
        ".html" or ".htm" => "text/html",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".md" or ".txt" or ".log" => "text/plain",
        _ => "application/octet-stream",
    };

    internal static string MediaTypeForPath(string path) => MediaType(path);

    private static string HashId(string value)
        => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))
            .ToLowerInvariant()[..32];

    internal static string? RepositoryIdentity(string? repositoryUrl)
        => RepositoryIdentityContract.FromUrl(repositoryUrl);

    private static string Trim(string s) => s.Length <= 300 ? s : s[..300] + "...";

    /// <summary>
    /// Throws when the server answered that it does not map the called route,
    /// so a caller that reads a 404 as "nothing there" does not poll an absent
    /// feature as if it were idle (<see cref="FeatureRouteAbsence"/>).
    /// </summary>
    /// <summary>
    /// A refused claim carries its status and error code, so the poll loop can log
    /// why it fails instead of a bare <see cref="HttpRequestException"/>.
    /// </summary>
    private static async Task ThrowForClaimStatusAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var detail = await response.Content.ReadAsStringAsync(ct);
        throw new TaskServerException((int)response.StatusCode,
            $"{operation} failed with {(int)response.StatusCode}.", TryReadRefusalCode(detail));
    }

    /// <summary>The Task Server's <c>code</c>, or the monolith's <c>error</c> refusal field.</summary>
    private static string? TryReadRefusalCode(string response)
    {
        try
        {
            using var document = JsonDocument.Parse(response);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in new[] { "code", "error" })
                if (document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    return value.GetString();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task ThrowIfRouteAbsentAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode != HttpStatusCode.NotFound) return;
        var detail = await response.Content.ReadAsStringAsync(ct);
        if (TryReadApiErrorCode(detail) == RouteAbsenceContract.ErrorCode)
            throw new TaskServerException(404,
                $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.AbsolutePath} is not mapped on this server.",
                RouteAbsenceContract.ErrorCode);
    }

    private static string? ProxyErrorCode(int statusCode) => statusCode switch
    {
        413 => "ProxyBodyLimitExceeded",
        524 => "ProxyOriginTimeout",
        _ => null,
    };

    internal static TimeSpan EffectiveRequestTimeout(int configuredSeconds)
        => TimeSpan.FromSeconds(Math.Clamp(configuredSeconds, 1, 90));

    private sealed record RepositoryCredentialError(string? Error);

    private static string? TryReadApiErrorCode(string response) => TryReadError<Contract.ApiError>(response)?.Code;

    private static T? TryReadError<T>(string response)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(response, TaskServerContractJson);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>A non-success HTTP reply from the Task Server, carrying the status code for branching.</summary>
public sealed class TaskServerException(int statusCode, string message, string? errorCode = null)
    : Exception(statusCode switch
    {
        413 => $"ProxyBodyLimitExceeded: {message}",
        524 => $"ProxyOriginTimeout: {message}",
        _ => message,
    })
{
    public int StatusCode { get; } = statusCode;
    public string? ErrorCode { get; } = statusCode switch
    {
        413 => "ProxyBodyLimitExceeded",
        524 => "ProxyOriginTimeout",
        _ => errorCode,
    };
}
