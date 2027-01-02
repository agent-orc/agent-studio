using System.Globalization;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    private const int CapabilityFailureThreshold = 2;
    private const int CapabilityBaseCooldownSeconds = 120;
    private static readonly HashSet<string> WholeHostCapabilities = new(StringComparer.Ordinal)
    {
        CapabilityProtocol.Disk,
        CapabilityProtocol.LeaseAuthority,
        CapabilityProtocol.HostNetwork,
        CapabilityProtocol.RepositoryFileSystem,
        CapabilityProtocol.TaskServerAuthority,
    };

    public async Task<RunnerCapabilitySnapshotDto> AdvertiseCapabilitiesAsync(
        CapabilityAdvertisementRequest request,
        string actorId,
        CancellationToken ct)
    {
        RequireWritable();
        if (request.SchemaVersion is not (CapabilityProtocol.LegacySchemaVersion or CapabilityProtocol.CurrentSchemaVersion))
            throw new ArgumentException(
                $"Capability schema {request.SchemaVersion} is unsupported; expected 1 or {CapabilityProtocol.CurrentSchemaVersion}.");
        if (request.FreshForSeconds is < 30 or > 900)
            throw new ArgumentException("Capability freshness must be between 30 and 900 seconds.");
        if (request.Generation <= 0 || request.Capabilities.Count == 0)
            throw new ArgumentException("Capability generation and at least one capability are required.");
        if (request.CredentialHealthVersion is not null and not (1 or 2) ||
            request.SchemaVersion == CapabilityProtocol.LegacySchemaVersion && request.CredentialHealthVersion is not null)
            throw new ArgumentException("Credential health version requires capability schema 2.");

        foreach (var capability in request.Capabilities)
            capability.ValidateSignInPlaces();

        IReadOnlyList<ConfiguredModelRouteDto> configuredRoutes = [];
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var runner = await ReadCapabilityRunnerAsync(
                connection, transaction, request.RunnerId, request.InstanceId, ct);
            // Generation and observation time order one instance's own
            // advertisements. Other instances are fenced by instance ownership
            // above, so a restart is not held back by the previous instance's
            // clock. Rows without a recorded instance keep fencing everyone.
            const string SameInstance =
                "runner_id = $runner AND (advertised_instance_id IS NULL OR advertised_instance_id = $instance)";
            var generationValue = await ScalarAsync(
                    connection,
                    $"SELECT MAX(generation) FROM runner_capabilities WHERE {SameInstance};",
                    ct,
                    transaction,
                    ("$runner", request.RunnerId),
                    ("$instance", request.InstanceId));
            var currentGeneration = generationValue is null or DBNull
                ? 0L
                : Convert.ToInt64(generationValue, CultureInfo.InvariantCulture);
            if (request.Generation < currentGeneration)
                throw new TaskServerConflictException(
                    "stale-capability-advertisement",
                    $"Capability generation {request.Generation} is older than {currentGeneration}.");
            // Observation time fences independently of the generation: a
            // delayed advertisement must not advance the generation over newer
            // metadata.
            var advertisedAt = request.AdvertisedAt.ToUniversalTime();
            var latestAt = await ScalarAsync(connection,
                $"SELECT MAX(advertised_at) FROM runner_capabilities WHERE {SameInstance};",
                ct, transaction, ("$runner", request.RunnerId), ("$instance", request.InstanceId));
            if (latestAt is string prior && advertisedAt < Parse(prior))
                throw new TaskServerConflictException("stale-capability-advertisement",
                    "A newer capability observation already exists for this runner.");
            if (advertisedAt > UtcNow.AddMinutes(2))
                throw new ArgumentException("Capability advertisement time is too far in the future.");
            var freshUntil = advertisedAt.AddSeconds(request.FreshForSeconds);
            var carriesCredentialObservation = request.SchemaVersion != CapabilityProtocol.LegacySchemaVersion;
            var now = Iso(UtcNow);
            var claudeVersion = request.Capabilities.FirstOrDefault(capability =>
                NormalizeCapability(capability.Key) == CapabilityProtocol.CliExecution("claude"))?.Version;
            foreach (var capability in request.Capabilities)
            {
                ValidateCredentialCapability(request, capability);
                var key = NormalizeCapability(capability.Key);
                if (key.Length == 0 || string.IsNullOrWhiteSpace(capability.Category))
                    throw new ArgumentException("Capability key and category are required.");
                if (capability.CredentialObservedAt is { } credentialObserved &&
                    await ScalarAsync(connection, $"""
                        SELECT credential_observed_at FROM runner_capabilities
                         WHERE {SameInstance} AND capability_key = $key;
                        """, ct, transaction, ("$runner", request.RunnerId),
                        ("$instance", request.InstanceId), ("$key", key))
                        is string priorObserved &&
                    credentialObserved.ToUniversalTime() < Parse(priorObserved))
                    throw new TaskServerConflictException("stale-capability-advertisement",
                        $"A newer credential observation already exists for {key}.");
                var advertisedStatus = capability.Status.Trim().ToLowerInvariant();
                if (key.StartsWith("model-acceptance:", StringComparison.Ordinal))
                    advertisedStatus = await ApplyModelRejectionAsync(connection, transaction, request,
                        key, advertisedStatus, capability.ProbeSequence, ct);
                var advertisedDetail = advertisedStatus == "unavailable" &&
                                       string.Equals(capability.Status, "ready", StringComparison.OrdinalIgnoreCase)
                    ? ModelRefusedDetail
                    : capability.Detail;
                const string claudeModelPrefix = "model-acceptance:claude:";
                if (advertisedStatus == "ready" && key.StartsWith(claudeModelPrefix, StringComparison.Ordinal)
                    && ClaudeCliRelease.MinimumVersionForModel(key[claudeModelPrefix.Length..]) is { } minimum)
                {
                    var version = claudeVersion ?? await ReadReadyClaudeVersionAsync(
                        connection, transaction, request.RunnerId, ct);
                    if (!InstalledCliVersionPolicy.IsAtLeast(version, minimum))
                    {
                        advertisedStatus = "unavailable";
                        advertisedDetail = $"Model acceptance requires a reported Claude Code version of {minimum} or newer.";
                    }
                }
                var tracksProbeHistory = key.StartsWith("provider-auth:", StringComparison.Ordinal);
                var positiveRecovery = key == ReviewCapabilities.CodexCheckoutRead && advertisedStatus == "ready"
                    && await ScalarAsync(connection, """
                        SELECT advertised_instance_id FROM runner_capabilities
                         WHERE runner_id = $runner AND capability_key = $key;
                        """, ct, transaction, ("$runner", request.RunnerId), ("$key", key)) is string oldInstance
                    && oldInstance != request.InstanceId;
                positiveRecovery |= request.CredentialHealthVersion != 2 && tracksProbeHistory
                                       && advertisedStatus == ProviderAuthProbeStatuses.Ready
                                       && capability.Signal is ProviderAuthProbeSignals.Ok
                                           or ProviderAuthProbeSignals.CredentialsExpiring;
                var previous = tracksProbeHistory
                    ? await ReadCapabilityRowAsync(connection, transaction, request.RunnerId, key, ct)
                    : null;
                var probeHistory = previous?.RecoveryHistory ?? [];
                if (tracksProbeHistory && request.CredentialHealthVersion == 2
                    && capability.HealthOutcome is { } outcome)
                {
                    var oldOutcome = await ScalarAsync(connection, """
                        SELECT health_outcome FROM runner_capabilities
                         WHERE runner_id = $runner AND capability_key = $key;
                        """, ct, transaction, ("$runner", request.RunnerId), ("$key", key)) as string;
                    if (oldOutcome != outcome)
                        probeHistory = AppendHistory(probeHistory, new CapabilityRecoveryEventDto(
                            advertisedAt, oldOutcome ?? "unknown", outcome,
                            "Provider credential health outcome changed."));
                }
                if (previous is not null
                    && !string.Equals(previous.AdvertisedStatus, advertisedStatus, StringComparison.Ordinal))
                {
                    probeHistory = AppendHistory(
                        probeHistory,
                        new CapabilityRecoveryEventDto(
                            advertisedAt,
                            previous.AdvertisedStatus,
                            advertisedStatus,
                            $"Provider authentication probe changed from {previous.AdvertisedStatus} to {advertisedStatus}."));
                }
                if (previous is not null
                    && positiveRecovery
                    && previous.HealthState != CapabilityHealthStates.Healthy)
                {
                    probeHistory = AppendHistory(
                        probeHistory,
                        new CapabilityRecoveryEventDto(
                            advertisedAt,
                            previous.HealthState,
                            CapabilityHealthStates.Healthy,
                            "Provider authentication probe confirmed recovery."));
                }
                await ExecuteAsync(connection, """
                    INSERT INTO runner_capabilities(
                        runner_id, capability_key, category, schema_version,
                        advertised_status, health_state, reason, version,
                        identity_value, detail, failure_since, http_status, request, signal, credential_expires_at,
                        limited_until, credential_modified_at, evidence_id, evidence_excerpt, supported_models_json,
                        credential_generation, credential_observed_at, last_real_success_at, expiry_provenance,
                        access_token_expires_at, effective_source, native_file_shadowed, evidence_refs_json,
                        health_outcome, service_availability, credential_health,
                        places_in_use, place_limit, advertised_instance_id, advertised_at, fresh_until,
                        generation, recovery_history_json, updated_at)
                    VALUES (
                        $runner, $key, $category, $schema, $status, 'healthy',
                        NULL, $version, $identity, $detail, $failure_since, $http_status, $request, $signal, $expires,
                        $limited, $credential_modified, $evidence_id, $evidence_excerpt, $supported_models,
                        $credential_generation, $credential_observed, $last_real_success, $expiry_provenance,
                        $access_expires, $effective_source, $native_shadowed, $evidence_refs,
                        $health_outcome, $service_availability, $credential_health,
                        $places_in_use, $place_limit, $instance, $advertised,
                        $fresh, $generation, $history, $updated)
                    ON CONFLICT(runner_id, capability_key) DO UPDATE SET
                        category = excluded.category,
                        schema_version = excluded.schema_version,
                        advertised_status = excluded.advertised_status,
                        health_state = CASE WHEN $positive_recovery = 1 THEN 'healthy' ELSE runner_capabilities.health_state END,
                        reason = CASE WHEN $positive_recovery = 1 THEN NULL ELSE runner_capabilities.reason END,
                        first_failure_at = CASE WHEN $positive_recovery = 1 THEN NULL ELSE runner_capabilities.first_failure_at END,
                        last_failure_at = CASE WHEN $positive_recovery = 1 THEN NULL ELSE runner_capabilities.last_failure_at END,
                        cooldown_until = CASE WHEN $positive_recovery = 1 THEN NULL ELSE runner_capabilities.cooldown_until END,
                        canary_claim_id = CASE WHEN $positive_recovery = 1 THEN NULL ELSE runner_capabilities.canary_claim_id END,
                        consecutive_failures = CASE WHEN $positive_recovery = 1 THEN 0 ELSE runner_capabilities.consecutive_failures END,
                        version = excluded.version,
                        identity_value = excluded.identity_value,
                        detail = excluded.detail,
                        failure_since = excluded.failure_since,
                        http_status = excluded.http_status,
                        request = excluded.request,
                        signal = excluded.signal,
                        credential_expires_at = excluded.credential_expires_at,
                        limited_until = excluded.limited_until,
                        credential_modified_at = excluded.credential_modified_at,
                        evidence_id = excluded.evidence_id,
                        evidence_excerpt = excluded.evidence_excerpt,
                        supported_models_json = excluded.supported_models_json,
                        credential_generation = excluded.credential_generation,
                        credential_observed_at = excluded.credential_observed_at,
                        last_real_success_at = excluded.last_real_success_at,
                        expiry_provenance = excluded.expiry_provenance,
                        access_token_expires_at = excluded.access_token_expires_at,
                        effective_source = excluded.effective_source,
                        native_file_shadowed = excluded.native_file_shadowed,
                        evidence_refs_json = excluded.evidence_refs_json,
                        health_outcome = excluded.health_outcome,
                        service_availability = excluded.service_availability,
                        credential_health = excluded.credential_health,
                        places_in_use = excluded.places_in_use,
                        place_limit = excluded.place_limit,
                        advertised_instance_id = excluded.advertised_instance_id,
                        advertised_at = excluded.advertised_at,
                        fresh_until = excluded.fresh_until,
                        generation = excluded.generation,
                        recovery_history_json = CASE
                            WHEN $tracks_history = 1 THEN excluded.recovery_history_json
                            ELSE runner_capabilities.recovery_history_json
                        END,
                        updated_at = excluded.updated_at;
                    """, ct, transaction,
                    ("$runner", request.RunnerId),
                    ("$key", key),
                    ("$category", capability.Category.Trim().ToLowerInvariant()),
                    ("$schema", request.SchemaVersion),
                    ("$status", advertisedStatus),
                    ("$version", capability.Version),
                    ("$identity", capability.Identity),
                    ("$detail", advertisedDetail),
                    ("$failure_since", capability.Since is { } since ? Iso(since.ToUniversalTime()) : null),
                    ("$http_status", capability.HttpStatus),
                    ("$request", capability.Request),
                    ("$signal", capability.Signal),
                    ("$expires", capability.ExpiresAt is null ? null : Iso(capability.ExpiresAt.Value.ToUniversalTime())),
                    ("$limited", capability.LimitedUntil is null ? null : Iso(capability.LimitedUntil.Value.ToUniversalTime())),
                    ("$credential_modified", capability.CredentialModifiedAt is null ? null : Iso(capability.CredentialModifiedAt.Value.ToUniversalTime())),
                    ("$evidence_id", capability.EvidenceId),
                    ("$evidence_excerpt", capability.EvidenceExcerpt),
                    ("$supported_models", capability.SupportedModels is null ? null : JsonSerializer.Serialize(capability.SupportedModels)),
                    ("$credential_generation", carriesCredentialObservation ? capability.CredentialGeneration : null),
                    ("$credential_observed", carriesCredentialObservation && capability.CredentialObservedAt is { } observed ? Iso(observed.ToUniversalTime()) : null),
                    ("$last_real_success", carriesCredentialObservation && capability.LastRealSuccessAt is { } success ? Iso(success.ToUniversalTime()) : null),
                    ("$expiry_provenance", carriesCredentialObservation ? capability.ExpiryProvenance : null),
                    ("$access_expires", carriesCredentialObservation && capability.AccessTokenExpiresAt is { } access ? Iso(access.ToUniversalTime()) : null),
                    ("$effective_source", carriesCredentialObservation ? capability.EffectiveSource : null),
                    ("$native_shadowed", carriesCredentialObservation && capability.NativeFileShadowed is { } shadowed ? shadowed ? 1 : 0 : null),
                    ("$evidence_refs", carriesCredentialObservation && capability.EvidenceRefs is not null ? JsonSerializer.Serialize(capability.EvidenceRefs) : null),
                    ("$health_outcome", request.CredentialHealthVersion == 2 ? capability.HealthOutcome : null),
                    ("$service_availability", request.CredentialHealthVersion == 2 ? capability.ServiceAvailability : null),
                    ("$credential_health", request.CredentialHealthVersion == 2 ? capability.CredentialHealth : null),
                    ("$places_in_use", capability.PlacesInUse),
                    ("$place_limit", capability.PlaceLimit),
                    ("$instance", request.InstanceId),
                    ("$advertised", Iso(advertisedAt)),
                    ("$fresh", Iso(freshUntil)),
                    ("$generation", request.Generation),
                    ("$history", JsonSerializer.Serialize(probeHistory)),
                    ("$tracks_history", tracksProbeHistory ? 1 : 0),
                    ("$positive_recovery", positiveRecovery ? 1 : 0),
                    ("$updated", now));
                await ObserveProviderFleetAsync(connection, transaction, request, capability, ct);
            }
            if (request.Telemetry is not null)
            {
                var previousTelemetryJson = Convert.ToString(await ScalarAsync(connection,
                    "SELECT payload_json FROM runner_telemetry_latest WHERE runner_id = $runner;",
                    ct, transaction, ("$runner", request.RunnerId)), CultureInfo.InvariantCulture);
                var previousGate = string.IsNullOrWhiteSpace(previousTelemetryJson)
                    ? null
                    : JsonSerializer.Deserialize<HostTelemetrySnapshotDto>(previousTelemetryJson)?.ClaimLoadGate;
                var currentGate = request.Telemetry.ClaimLoadGate;
                if (currentGate is not null && currentGate.State != previousGate?.State
                    && (currentGate.State == "closed" || previousGate?.State == "closed"))
                {
                    var closedSeconds = currentGate.State == "open" && previousGate?.Since is { } since
                        ? Math.Max(0, (long)(request.Telemetry.ObservedAt - since).TotalSeconds) : 0;
                    var transitionDetail = new
                    {
                        runnerId = request.RunnerId,
                        hostId = runner.HostId,
                        state = currentGate.State,
                        currentGate.LoadPerCore,
                        currentGate.Threshold,
                        currentGate.SustainedSeconds,
                        since = currentGate.State == "closed" ? currentGate.Since : previousGate?.Since,
                        closedSeconds,
                        currentGate.ActiveSlots,
                    };
                    await AppendStudioStreamEventAsync(connection, transaction,
                        currentGate.State == "closed" ? "runner.claim-load-gate.closed" : "runner.claim-load-gate.opened",
                        null, null, transitionDetail, UtcNow, ct);
                    await AuditAsync(connection, transaction, actorId,
                        currentGate.State == "closed" ? "runner.claim-load-gate.closed" : "runner.claim-load-gate.opened",
                        "runner", request.RunnerId, JsonSerializer.Serialize(transitionDetail), ct);
                }
                await ExecuteAsync(connection, """
                    INSERT INTO runner_telemetry_latest(runner_id, payload_json, observed_at)
                    VALUES ($runner, $payload, $observed)
                    ON CONFLICT(runner_id) DO UPDATE SET
                        payload_json = excluded.payload_json,
                        observed_at = excluded.observed_at;
                    """, ct, transaction,
                    ("$runner", request.RunnerId),
                    ("$payload", JsonSerializer.Serialize(request.Telemetry)),
                    ("$observed", Iso(request.Telemetry.ObservedAt.ToUniversalTime())));
            }
            // The heartbeat re-declares the release identity so an in-place
            // upgrade is visible without waiting for the next registration.
            await ExecuteAsync(
                connection,
                """
                UPDATE runners
                   SET last_seen_at = $now,
                       release_identity_json = COALESCE($release, release_identity_json)
                 WHERE id = $runner;
                """,
                ct,
                transaction,
                ("$now", now),
                ("$release", request.Release is null ? null : JsonSerializer.Serialize(request.Release)),
                ("$runner", request.RunnerId));
            await AuditAsync(
                connection,
                transaction,
                actorId,
                "runner.capabilities-advertised",
                "runner",
                request.RunnerId,
                JsonSerializer.Serialize(new
                {
                    runner.HostId,
                    request.SchemaVersion,
                    request.Generation,
                    advertisedAt,
                    freshUntil,
                    capabilities = request.Capabilities.Select(item => item.Key),
                    telemetryAt = request.Telemetry?.ObservedAt,
                }),
                ct);
            configuredRoutes = await ReadConfiguredModelRoutesAsync(connection, transaction, UtcNow, ct);
        }, ct);
        await EvaluateHostCliPolicyAsync(request.RunnerId, actorId, ct);
        return (await ListRunnerCapabilitySnapshotsAsync(ct))
            .Single(item => string.Equals(item.RunnerId, request.RunnerId, StringComparison.Ordinal))
            with { ConfiguredModelRoutes = configuredRoutes };
    }

    private static void ValidateCredentialCapability(
        CapabilityAdvertisementRequest request,
        AdvertisedCapabilityDto capability)
    {
        if (request.SchemaVersion == CapabilityProtocol.LegacySchemaVersion) return;
        if (capability.CredentialGeneration is { } generation &&
            (generation.Length > 128 || !generation.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.') ||
             generation.Length == 64 && generation.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("Credential generation must be an opaque identifier, not a token hash.");
        if (capability.ExpiryProvenance is not null and not
            ("unknown" or "issuer" or "operator" or "none" or "access-token-unverified"))
            throw new ArgumentException("Credential expiry provenance is unsupported.");
        if (capability.EffectiveSource is not null and not
            ("environment-file" or "native-cli-store" or "credential-helper" or "docker-secret" or
             "service-secret" or "ssh-private-key" or "network-key" or "external-vault" or "absent" or "unknown"))
            throw new ArgumentException("Effective credential source is unsupported.");
        if (capability.CredentialObservedAt is { } observed && observed > request.AdvertisedAt.AddMinutes(2))
            throw new ArgumentException("Credential observation cannot be newer than its advertisement.");
        if (capability.EvidenceRefs is { } refs &&
            (refs.Count > 16 || refs.Any(reference => reference.Length > 128 ||
                !reference.StartsWith("evidence:", StringComparison.Ordinal) ||
                reference.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not (':' or '-' or '_' or '.')))))
            throw new ArgumentException("Credential evidence references must be bounded opaque identifiers.");
        if (request.CredentialHealthVersion == 2 &&
            (capability.HealthOutcome is not null and not
                ("healthy" or "unverified" or "indeterminate" or "credential_invalid" or "provider_incident" or
                 "quota_exhausted" or "network_failure") ||
             capability.ServiceAvailability is not null and not
                ("available" or "unavailable" or "limited" or "unknown") ||
             capability.CredentialHealth is not null and not ("valid" or "invalid" or "unknown")))
            throw new ArgumentException("Credential health outcome or service availability is unsupported.");
        if (request.CredentialHealthVersion == 2
            && capability.Key.StartsWith("provider-auth:", StringComparison.Ordinal)
            && (capability.HealthOutcome is null || capability.CredentialHealth is null
                || capability.ServiceAvailability is null))
            throw new ArgumentException("Provider authentication requires separated credential and service health.");
    }

    public async Task<CapabilityFailureResponse> ReportCapabilityFailureAsync(
        CapabilityFailureRequest request,
        string actorId,
        CancellationToken ct)
    {
        RequireWritable();
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey)
            || string.IsNullOrWhiteSpace(request.Classification)
            || string.IsNullOrWhiteSpace(request.Reason))
            throw new ArgumentException("Capability failure classification, reason, and idempotency key are required.");

        CapabilityFailureResponse? response = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var runner = await ReadCapabilityRunnerAsync(
                connection, transaction, request.RunnerId, request.InstanceId, ct);
            var payloadHash = HashJson(request);
            await using (var replayCommand = Command(connection, """
                SELECT payload_sha256, response_json
                  FROM capability_failure_deliveries
                 WHERE runner_id = $runner AND idempotency_key = $key;
                """, transaction, ("$runner", request.RunnerId), ("$key", request.IdempotencyKey)))
            await using (var replayReader = await replayCommand.ExecuteReaderAsync(ct))
            {
                if (await replayReader.ReadAsync(ct))
                {
                    if (!string.Equals(replayReader.GetString(0), payloadHash, StringComparison.Ordinal))
                        throw new TaskServerConflictException(
                            "idempotency-conflict",
                            "Capability failure idempotency key is bound to another payload.");
                    response = JsonSerializer.Deserialize<CapabilityFailureResponse>(replayReader.GetString(1))
                        ?? throw new InvalidDataException("Stored capability failure response is invalid.");
                    return;
                }
            }

            var capability = await ReadCapabilityRowAsync(
                connection, transaction, request.RunnerId, NormalizeCapability(request.CapabilityKey), ct)
                ?? throw new KeyNotFoundException("Advertised capability was not found.");
            var occurredAt = request.OccurredAt.ToUniversalTime();
            if (occurredAt > UtcNow.AddMinutes(2))
                throw new ArgumentException("Capability failure time is too far in the future.");
            if (occurredAt < capability.AdvertisedAt)
                throw new TaskServerConflictException(
                    "stale-capability-failure",
                    "Capability failure predates the current advertisement.");
            if (capability.LastFailureAt is not null && occurredAt < capability.LastFailureAt)
                throw new TaskServerConflictException(
                    "stale-capability-failure",
                    "Capability failure is older than the current failure state.");
            if (capability.CanaryClaimId is not null
                && request.ClaimId is not null
                && !string.Equals(capability.CanaryClaimId, request.ClaimId, StringComparison.Ordinal))
                throw new TaskServerConflictException(
                    "stale-capability-canary",
                    "Capability failure does not belong to the active half-open canary.");
            await ValidateCapabilityClaimCorrelationAsync(
                connection,
                transaction,
                request,
                ct);

            var wholeHost = WholeHostCapabilities.Contains(capability.Key);
            var signInExpired = capability.Key == CapabilityProtocol.ProviderAuthentication("claude")
                && request.Classification == nameof(ExecutionOutcomeKind.ProviderSignInExpired);
            var unauthorizedProvider = signInExpired || (capability.Key.StartsWith("provider-auth:", StringComparison.Ordinal)
                && request.Classification == "ProviderUnauthorized");
            var sandboxUnavailable = capability.Key == ReviewCapabilities.CodexCheckoutRead
                && request.Classification == ReviewCheckoutReadPolicy.FailureClassification;
            var failures = capability.ConsecutiveFailures + 1;
            var nextState = capability.HealthState switch
            {
                _ when unauthorizedProvider || sandboxUnavailable => CapabilityHealthStates.Draining,
                CapabilityHealthStates.HalfOpen => CapabilityHealthStates.Draining,
                CapabilityHealthStates.Draining => CapabilityHealthStates.Draining,
                _ when wholeHost || failures >= CapabilityFailureThreshold => CapabilityHealthStates.Draining,
                _ => CapabilityHealthStates.Suspect,
            };
            DateTime? cooldownUntil = unauthorizedProvider || sandboxUnavailable ? DateTime.MaxValue
                : nextState == CapabilityHealthStates.Draining
                ? UtcNow.AddSeconds(CapabilityBaseCooldownSeconds * (1 << Math.Min(Math.Max(0, failures - 2), 4)))
                : null;
            var history = AppendHistory(
                capability.RecoveryHistory,
                new CapabilityRecoveryEventDto(
                    UtcNow,
                    capability.HealthState,
                    nextState,
                    request.Reason,
                    request.ClaimId));
            await ExecuteAsync(connection, """
                UPDATE runner_capabilities
                   SET health_state = $state,
                       reason = $reason,
                       advertised_status = CASE WHEN $expired = 1 THEN 'unavailable' ELSE advertised_status END,
                       signal = CASE WHEN $expired = 1 THEN $signal ELSE signal END,
                       health_outcome = CASE WHEN $expired = 1 THEN 'credential_invalid' ELSE health_outcome END,
                       credential_health = CASE WHEN $expired = 1 THEN 'invalid' ELSE credential_health END,
                       first_failure_at = COALESCE(first_failure_at, $occurred),
                       last_failure_at = $occurred,
                       cooldown_until = $cooldown,
                       canary_claim_id = NULL,
                       consecutive_failures = $failures,
                       recovery_history_json = $history,
                       updated_at = $updated
                 WHERE runner_id = $runner AND capability_key = $capability;
                """, ct, transaction,
                ("$state", nextState),
                ("$expired", signInExpired ? 1 : 0),
                ("$signal", request.Reason == ProviderAccessClassifier.InteractiveClaudeUnsupported
                    ? ProviderAccessClassifier.InteractiveSignInUnsupportedSignal : ProviderAccessClassifier.SignInExpiredSignal),
                ("$reason", signInExpired ? request.Reason : $"{request.Classification}: {request.Reason}"),
                ("$occurred", Iso(occurredAt)),
                ("$cooldown", cooldownUntil is null ? null : Iso(cooldownUntil.Value)),
                ("$failures", failures),
                ("$history", JsonSerializer.Serialize(history)),
                ("$updated", Iso(UtcNow)),
                ("$runner", request.RunnerId),
                ("$capability", capability.Key));
            if (unauthorizedProvider)
            {
                var healthVersion = await ScalarAsync(connection, """
                    SELECT health_outcome FROM runner_capabilities
                     WHERE runner_id = $runner AND capability_key = $key;
                    """, ct, transaction, ("$runner", request.RunnerId), ("$key", capability.Key));
                if (healthVersion is string)
                {
                    var source = await ScalarAsync(connection, """
                        SELECT effective_source FROM runner_capabilities
                         WHERE runner_id = $runner AND capability_key = $key;
                        """, ct, transaction, ("$runner", request.RunnerId), ("$key", capability.Key));
                    var generation = await ScalarAsync(connection, """
                        SELECT credential_generation FROM runner_capabilities
                         WHERE runner_id = $runner AND capability_key = $key;
                        """, ct, transaction, ("$runner", request.RunnerId), ("$key", capability.Key));
                    await ObserveProviderFleetAsync(connection, transaction,
                        new CapabilityAdvertisementRequest(request.RunnerId, request.InstanceId, 2,
                            occurredAt, 180, 1, [], CredentialHealthVersion: 2),
                        new AdvertisedCapabilityDto(capability.Key, "provider-auth",
                            CredentialGeneration: generation as string, CredentialObservedAt: occurredAt,
                            EffectiveSource: source as string, HealthOutcome: signInExpired ? "credential_invalid" : "indeterminate",
                            ServiceAvailability: "unknown"), ct);
                }
            }
            if (wholeHost)
            {
                await ExecuteAsync(connection, """
                    INSERT INTO host_admission(
                        host_id, automatic_drain_reason, automatic_drain_at, updated_at)
                    VALUES ($host, $reason, $now, $now)
                    ON CONFLICT(host_id) DO UPDATE SET
                        automatic_drain_reason = excluded.automatic_drain_reason,
                        automatic_drain_at = excluded.automatic_drain_at,
                        updated_at = excluded.updated_at;
                    """, ct, transaction,
                    ("$host", runner.HostId),
                    ("$reason", $"{capability.Key}: {request.Classification}: {request.Reason}"),
                    ("$now", Iso(UtcNow)));
            }
            response = new CapabilityFailureResponse(
                "accepted",
                capability.Key,
                nextState,
                cooldownUntil,
                wholeHost);
            await ExecuteAsync(connection, """
                INSERT INTO capability_failure_deliveries(
                    runner_id, idempotency_key, payload_sha256, response_json, received_at)
                VALUES ($runner, $key, $hash, $response, $now);
                """, ct, transaction,
                ("$runner", request.RunnerId),
                ("$key", request.IdempotencyKey),
                ("$hash", payloadHash),
                ("$response", JsonSerializer.Serialize(response)),
                ("$now", Iso(UtcNow)));
            await AuditAsync(
                connection,
                transaction,
                actorId,
                wholeHost ? "host.automatic-drain" : "runner.capability-failed",
                wholeHost ? "host" : "runner-capability",
                wholeHost ? runner.HostId : $"{request.RunnerId}/{capability.Key}",
                JsonSerializer.Serialize(new
                {
                    capability = capability.Key,
                    nextState,
                    request.Classification,
                    request.Reason,
                    request.ClaimKind,
                    request.ClaimId,
                    request.Fence,
                    cooldownUntil,
                    wholeHost,
                }),
                ct);
        }, ct);
        return response!;
    }

    public async Task<IReadOnlyList<RunnerCapabilitySnapshotDto>> ListRunnerCapabilitySnapshotsAsync(
        CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        var runners = new List<CapabilityRunner>();
        await using (var command = Command(connection, """
            SELECT id, name, host_id, instance_id, runner_version, protocol_version,
                   status, registered_at, last_seen_at, effective_max_parallelism,
                   runtime_capacity_applied_at, runtime_capacity_applied_version,
                   role_max_parallelism, release_identity_json
              FROM runners
             ORDER BY host_id, name, id;
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                runners.Add(new CapabilityRunner(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetInt32(5),
                    reader.GetString(6),
                    Parse(reader.GetString(7)),
                    Parse(reader.GetString(8)),
                    reader.IsDBNull(9) ? null : reader.GetInt32(9),
                    reader.IsDBNull(10) ? null : Parse(reader.GetString(10)),
                    reader.IsDBNull(11) ? null : reader.GetInt64(11),
                    reader.IsDBNull(12) ? null : reader.GetInt32(12),
                    ReadReleaseIdentity(reader, 13)));
        }

        var vetoes = new List<(string HostId, string Provider)>();
        await using (var command = Command(connection, $"""
            SELECT DISTINCT failed.host_id, capability.capability_key
            {ActiveProviderAuthorizationVetoSql}
            ORDER BY failed.host_id, capability.capability_key;
            """, ("$now", Iso(UtcNow))))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                vetoes.Add((reader.GetString(0), reader.GetString(1)["provider-auth:".Length..]));
        var vetoesByHost = vetoes.ToLookup(veto => veto.HostId, veto => veto.Provider, StringComparer.Ordinal);

        var result = new List<RunnerCapabilitySnapshotDto>();
        foreach (var runner in runners)
        {
            var hostAdmission = await ReadHostAdmissionAsync(connection, null, runner.HostId, ct);
            var runtimeCapacity = CapacityForRoleHost(
                await ReadPhysicalCapacityAsync(connection, null, runner.HostId, ct), runner.HostId);
            var projectPolicy = await ReadHostProjectPolicyAsync(
                connection,
                null,
                runner.HostId,
                ct);
            var capabilities = new List<CapabilityHealthDto>();
            await using (var command = Command(connection, """
                SELECT capability_key, category, advertised_status, health_state,
                       reason, advertised_at, fresh_until, first_failure_at,
                       last_failure_at, cooldown_until, canary_claim_id,
                       consecutive_failures, version, identity_value, detail,
                       recovery_history_json, signal, credential_expires_at,
                       limited_until, credential_modified_at, evidence_id, evidence_excerpt, supported_models_json,
                       credential_generation, credential_observed_at, last_real_success_at, expiry_provenance,
                       access_token_expires_at, effective_source, native_file_shadowed, evidence_refs_json,
                       health_outcome, service_availability, credential_health,
                       failure_since, http_status, request, places_in_use, place_limit
                  FROM runner_capabilities
                 WHERE runner_id = $runner
                   AND (capability_key NOT LIKE 'model-acceptance:%' OR advertised_instance_id = $instance)
                 ORDER BY category, capability_key;
                """, ("$runner", runner.Id), ("$instance", runner.InstanceId)))
            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    var key = reader.GetString(0);
                    var freshUntil = Parse(reader.GetString(6));
                    capabilities.Add(new CapabilityHealthDto(
                        key,
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4),
                        Parse(reader.GetString(5)),
                        freshUntil,
                        freshUntil > UtcNow,
                        reader.IsDBNull(7) ? null : Parse(reader.GetString(7)),
                        reader.IsDBNull(8) ? null : Parse(reader.GetString(8)),
                        reader.IsDBNull(9) ? null : Parse(reader.GetString(9)),
                        reader.IsDBNull(10) ? null : reader.GetString(10),
                        reader.GetInt32(11),
                        reader.IsDBNull(12) ? null : reader.GetString(12),
                        reader.IsDBNull(13) ? null : reader.GetString(13),
                        reader.IsDBNull(14) ? null : reader.GetString(14),
                        await AffectedClaimsAsync(connection, runner.Id, key, ct),
                        DeserializeHistory(reader.GetString(15)),
                        reader.IsDBNull(16) ? null : reader.GetString(16),
                        reader.IsDBNull(17) ? null : Parse(reader.GetString(17)),
                        reader.IsDBNull(18) ? null : Parse(reader.GetString(18)),
                        reader.IsDBNull(19) ? null : Parse(reader.GetString(19)),
                        reader.IsDBNull(20) ? null : reader.GetString(20),
                        reader.IsDBNull(21) ? null : reader.GetString(21),
                        reader.IsDBNull(22) ? null : JsonSerializer.Deserialize<string[]>(reader.GetString(22)),
                        reader.IsDBNull(23) ? null : reader.GetString(23),
                        reader.IsDBNull(24) ? null : Parse(reader.GetString(24)),
                        reader.IsDBNull(25) ? null : Parse(reader.GetString(25)),
                        reader.IsDBNull(26) ? null : reader.GetString(26),
                        reader.IsDBNull(27) ? null : Parse(reader.GetString(27)),
                        reader.IsDBNull(28) ? null : reader.GetString(28),
                        reader.IsDBNull(29) ? null : reader.GetInt32(29) != 0,
                        reader.IsDBNull(30) ? null : JsonSerializer.Deserialize<string[]>(reader.GetString(30)),
                        reader.IsDBNull(31) ? null : reader.GetString(31),
                        reader.IsDBNull(32) ? null : reader.GetString(32),
                        reader.IsDBNull(33) ? null : reader.GetString(33),
                        reader.IsDBNull(34) ? null : Parse(reader.GetString(34)),
                        reader.IsDBNull(35) ? null : reader.GetInt32(35),
                        reader.IsDBNull(36) ? null : reader.GetString(36),
                        PlacesInUse: reader.IsDBNull(37) ? null : reader.GetInt32(37),
                        PlaceLimit: reader.IsDBNull(38) ? null : reader.GetInt32(38)));
                }
            }
            if (runner.Status == "active"
                && capabilities.Any(capability => capability.Key is CapabilityProtocol.CodingExecutor or CapabilityProtocol.ReviewExecutor)
                && !capabilities.Any(capability => capability.Key.StartsWith("model-acceptance:", StringComparison.Ordinal)))
            {
                var executor = capabilities.First(capability => capability.Key is CapabilityProtocol.CodingExecutor or CapabilityProtocol.ReviewExecutor);
                capabilities.Add(executor with
                {
                    Key = "host-upgrade:model-acceptance",
                    Category = "host-upgrade",
                    AdvertisedStatus = "unknown",
                    HealthState = CapabilityHealthStates.Suspect,
                    Reason = "Upgrade required for model acceptance.",
                    Detail = "This host uses the legacy claim route until it advertises model acceptance.",
                    AdvertisedAt = runner.RegisteredAt,
                    FreshUntil = runner.LastSeenAt.AddMinutes(10),
                    IsFresh = runner.LastSeenAt >= UtcNow.AddMinutes(-10),
                    AffectedClaims = [],
                    RecoveryHistory = []
                });
            }
            // Project persisted drift into the existing host-health surface. This is
            // advisory and does not change execution admission or capability facts.
            await using (var driftCommand = Command(connection, """
                SELECT cli_name, first_detected_at, target_version FROM studio_host_cli_drift
                 WHERE host_id = $host AND first_detected_at < $cutoff;
                """, ("$host", runner.HostId), ("$cutoff", Iso(UtcNow.AddHours(-1)))))
            await using (var driftReader = await driftCommand.ExecuteReaderAsync(ct))
            {
                while (await driftReader.ReadAsync(ct))
                {
                    var cli = driftReader.GetString(0);
                    var key = cli == "agy" ? CapabilityProtocol.HostAgyInstallation : CapabilityProtocol.CliExecution(cli);
                    var index = capabilities.FindIndex(item => item.Key == key);
                    if (index < 0) continue;
                    var capability = capabilities[index];
                    var target = InstalledCliProjection.TargetVersion(
                        cli, _options.CodexCliTargetVersion, _options.ClaudeCliTargetVersion, _options.AgyCliTargetVersion);
                    if (driftReader.GetString(2) != target
                        || !InstalledCliVersionPolicy.IsBelow(capability.Version, target)) continue;
                    var reason = $"{runner.Name} ({runner.HostId}): {driftReader.GetString(0)} {capability.Version} " +
                        $"has stayed below target {target} for more than one hour. Run on this host: {CliUpgradeCommand(cli)}.";
                    capabilities.Add(capability with
                    {
                        Key = $"host-upgrade:cli:{driftReader.GetString(0)}",
                        Category = "host-upgrade",
                        HealthState = CapabilityHealthStates.Suspect,
                        Reason = reason,
                        Detail = $"Advisory version drift. {reason}",
                        FirstFailureAt = Parse(driftReader.GetString(1)),
                        AffectedClaims = [],
                        RecoveryHistory = [],
                    });
                }
            }
            HostTelemetrySnapshotDto? telemetry = null;
            await using (var telemetryCommand = Command(connection, """
                SELECT t.payload_json
                  FROM runner_telemetry_latest t
                  JOIN runners r ON r.id = t.runner_id
                 WHERE t.runner_id = $runner AND r.instance_id = $instance
                   AND (r.instance_started_at IS NULL OR t.observed_at >= r.instance_started_at);
                """, ("$runner", runner.Id), ("$instance", runner.InstanceId)))
            {
                var json = Convert.ToString(await telemetryCommand.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(json))
                    telemetry = JsonSerializer.Deserialize<HostTelemetrySnapshotDto>(json);
            }
            DateTime? restartedAt = null;
            var reviewsLost = 0;
            await using (var restartCommand = Command(connection, """
                SELECT restarted_at, reviews_lost
                  FROM runner_review_restarts
                 WHERE runner_id = $runner
                   AND instance_id = $instance;
                """, ("$runner", runner.Id), ("$instance", runner.InstanceId)))
            await using (var restartReader = await restartCommand.ExecuteReaderAsync(ct))
            {
                if (await restartReader.ReadAsync(ct))
                {
                    var observedRestart = Parse(restartReader.GetString(0));
                    if (observedRestart >= UtcNow.AddHours(-24))
                    {
                        restartedAt = observedRestart;
                        reviewsLost = restartReader.GetInt32(1);
                    }
                }
            }
            var activeGateCount = Convert.ToInt32(await ScalarAsync(connection, """
                SELECT count(*) FROM gate_attempts
                 WHERE host_id = $host
                   AND state IN ('claimed','materializing','running','reporting','cleaning');
                """, ct, ("$host", runner.HostId)) ?? 0);
            PinnedCodingProviderReadinessDto[] pinnedCodingProviders;
            using (var transaction = connection.BeginTransaction(deferred: true))
            {
                pinnedCodingProviders =
                [
                    await ReadPinnedCodingProviderReadinessAsync(connection, transaction, runner.Id, "claude", ct),
                    await ReadPinnedCodingProviderReadinessAsync(connection, transaction, runner.Id, "codex", ct),
                ];
            }
            var codexPolicy = _codexRunsPerSignIn.ResolveForHost(runner.HostId);
            result.Add(new RunnerCapabilitySnapshotDto(
                runner.Id,
                runner.Name,
                runner.HostId,
                runner.InstanceId,
                runner.RunnerVersion,
                runner.ProtocolVersion,
                runner.Status,
                runner.RegisteredAt,
                runner.LastSeenAt,
                hostAdmission,
                capabilities,
                telemetry,
                runtimeCapacity,
                runner.EffectiveMaxParallelism,
                runner.RuntimeCapacityAppliedAt,
                runner.RuntimeCapacityAppliedVersion,
                projectPolicy,
                runner.RoleMaxParallelism,
                RestartedAt: restartedAt,
                ReviewsLost: reviewsLost,
                InstalledClis: InstalledCliProjection.FromCapabilities(
                    capabilities,
                    _options.CodexCliTargetVersion,
                    _options.ClaudeCliTargetVersion,
                    _options.AgyCliTargetVersion),
                CliUpdate: await ReadHostCliUpdateAsync(connection, null, runner.HostId, ct),
                Release: runner.Release,
                ActiveGateCount: activeGateCount,
                Containers: telemetry?.Containers,
                ProviderAuthorizationVetoes: vetoesByHost[runner.HostId].ToArray(),
                PinnedCodingProviders: pinnedCodingProviders,
                // AGT-5789: every role advertises capabilities on this same path, so a
                // review- or gate-only host adopts a changed limit here, not only on a coding claim.
                CodexRunsPerSignIn: codexPolicy.Limit,
                CodexRunsPerSignInPending: codexPolicy.Pending));
        }
        return result;
    }

    public async Task<RemoteHostAdmissionDto> RequestOperatorHostDrainAsync(
        string hostId,
        OperatorHostDrainRequest request,
        string actorId,
        CancellationToken ct)
    {
        RequireWritable();
        if (string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(request.Reason))
            throw new ArgumentException("Host id and operator drain reason are required.");
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var exists = Convert.ToInt32(
                await ScalarAsync(
                    connection,
                    "SELECT COUNT(*) FROM runners WHERE host_id = $host;",
                    ct,
                    transaction,
                    ("$host", hostId)) ?? 0,
                CultureInfo.InvariantCulture);
            if (exists == 0) throw new KeyNotFoundException("Host was not found.");
            await ExecuteAsync(connection, """
                INSERT INTO host_admission(
                    host_id, operator_drain_reason, operator_drain_at, updated_at)
                VALUES ($host, $reason, $now, $now)
                ON CONFLICT(host_id) DO UPDATE SET
                    operator_drain_reason = excluded.operator_drain_reason,
                    operator_drain_at = excluded.operator_drain_at,
                    updated_at = excluded.updated_at;
                """, ct, transaction,
                ("$host", hostId),
                ("$reason", request.Reason.Trim()),
                ("$now", Iso(UtcNow)));
            await AuditAsync(
                connection,
                transaction,
                actorId,
                "host.operator-drain-requested",
                "host",
                hostId,
                JsonSerializer.Serialize(new { request.Reason }),
                ct);
        }, ct);
        await using var read = await OpenReadyAsync(ct);
        return await ReadHostAdmissionAsync(read, null, hostId, ct);
    }

    public async Task<RemoteHostAdmissionDto> ClearAutomaticHostDrainAsync(
        string hostId,
        ClearAutomaticHostDrainRequest request,
        string actorId,
        CancellationToken ct)
    {
        RequireWritable();
        if (string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(request.Reason))
            throw new ArgumentException("Host id and automatic drain recovery reason are required.");
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var changed = await ExecuteAsync(connection, """
                UPDATE host_admission
                   SET automatic_drain_reason = NULL,
                       automatic_drain_at = NULL,
                       updated_at = $now
                 WHERE host_id = $host AND automatic_drain_at IS NOT NULL;
                """, ct, transaction, ("$now", Iso(UtcNow)), ("$host", hostId));
            if (changed == 0)
                throw new TaskServerConflictException(
                    "host-not-automatically-drained",
                    "The host has no automatic capability drain to clear.");
            await AuditAsync(
                connection,
                transaction,
                actorId,
                "host.automatic-drain-cleared",
                "host",
                hostId,
                JsonSerializer.Serialize(new { request.Reason }),
                ct);
        }, ct);
        await using var read = await OpenReadyAsync(ct);
        return await ReadHostAdmissionAsync(read, null, hostId, ct);
    }

    private async Task<CapabilityAdmission> EvaluateCapabilityAdmissionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string runnerId,
        string hostId,
        IReadOnlyList<string>? requested,
        CancellationToken ct,
        bool healthyOnly = false)
    {
        if (await CodingRoleRemovalStateAsync(connection, transaction, runnerId, ct) is { } removal)
            return CapabilityAdmission.Blocked(
                removal == CodingRoleRemovalStates.Draining
                    ? HostAdmissionReasons.CodingRoleDraining
                    : HostAdmissionReasons.CodingRoleRemoved,
                $"Coding role '{runnerId}' is {removal}; it takes no new claims.");
        var host = await ReadHostAdmissionAsync(connection, transaction, hostId, ct);
        if (host.AutomaticDrainAt is not null)
            return CapabilityAdmission.Blocked(
                HostAdmissionReasons.HostDraining,
                $"Host '{hostId}' is under automatic whole-host drain: {host.AutomaticDrainReason}.");
        if (host.OperatorDrainAt is not null)
            return CapabilityAdmission.Blocked(
                HostAdmissionReasons.HostDraining,
                $"Host '{hostId}' is under operator-requested whole-host drain: {host.OperatorDrainReason}.");

        var required = (requested ?? [])
            .Select(NormalizeCapability)
            .Where(key => key.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var canaries = new List<string>();
        foreach (var key in required)
        {
            var capability = await ReadCapabilityRowAsync(connection, transaction, runnerId, key, ct);
            if (capability is null)
                return CapabilityAdmission.Blocked(
                    HostAdmissionReasons.ForCapability(key, HostAdmissionReasons.CapabilityMissing),
                    $"Required capability '{key}' was not advertised.");
            if (capability.FreshUntil <= UtcNow)
                return CapabilityAdmission.Blocked(
                    HostAdmissionReasons.CapabilityStale,
                    $"Required capability '{key}' is stale since {capability.FreshUntil:O}.");
            if (key.StartsWith("provider-auth:", StringComparison.Ordinal))
            {
                var provider = key["provider-auth:".Length..];
                var binding = await BindingScopeAsync(connection, transaction,
                    runnerId, provider, null, null, ct);
                var held = await ReadProviderCircuitAsync(connection, transaction, ServiceCohort(provider), ct)
                    ?? await ReadProviderCircuitAsync(connection, transaction, binding.Key, ct);
                if (held is not null)
                    return CapabilityAdmission.Blocked(HostAdmissionReasons.CapabilityDraining,
                        $"Required capability '{key}' is held for {held.Outcome}; next retry {held.NextRetryAt:O}.");
                var currentOutcome = await ScalarAsync(connection, """
                    SELECT health_outcome FROM runner_capabilities
                     WHERE runner_id = $runner AND capability_key = $key;
                    """, ct, transaction, ("$runner", runnerId), ("$key", key));
                if (currentOutcome is "credential_invalid" or "provider_incident" or
                    "indeterminate" or "network_failure")
                    return CapabilityAdmission.Blocked(HostAdmissionReasons.CapabilityUnavailable,
                        $"Required capability '{key}' reports {currentOutcome}.");
            }
            if (!Claimable(capability.AdvertisedStatus))
                return CapabilityAdmission.Blocked(
                    HostAdmissionReasons.ForCapability(key, HostAdmissionReasons.CapabilityUnavailable),
                    CapabilityMismatchMessage(key, capability));
            if (healthyOnly && capability.HealthState != CapabilityHealthStates.Healthy)
                return CapabilityAdmission.Blocked(HostAdmissionReasons.CapabilityDraining,
                    $"Required capability '{key}' is not healthy.");
            if (capability.HealthState == CapabilityHealthStates.Draining)
            {
                if (capability.CooldownUntil is null || capability.CooldownUntil > UtcNow)
                    return CapabilityAdmission.Blocked(
                        HostAdmissionReasons.CapabilityDraining,
                        $"Required capability '{key}' is draining until {capability.CooldownUntil:O}.");
                var history = AppendHistory(
                    capability.RecoveryHistory,
                    new CapabilityRecoveryEventDto(
                        UtcNow,
                        CapabilityHealthStates.Draining,
                        CapabilityHealthStates.HalfOpen,
                        "cooldown elapsed; one canary may be admitted"));
                await ExecuteAsync(connection, """
                    UPDATE runner_capabilities
                       SET health_state = 'half-open',
                           recovery_history_json = $history,
                           updated_at = $now
                     WHERE runner_id = $runner AND capability_key = $key;
                    """, ct, transaction,
                    ("$history", JsonSerializer.Serialize(history)),
                    ("$now", Iso(UtcNow)),
                    ("$runner", runnerId),
                    ("$key", key));
                capability = capability with
                {
                    HealthState = CapabilityHealthStates.HalfOpen,
                    RecoveryHistory = history,
                };
            }
            if (capability.HealthState == CapabilityHealthStates.HalfOpen)
            {
                if (!string.IsNullOrWhiteSpace(capability.CanaryClaimId))
                    return CapabilityAdmission.Blocked(
                        HostAdmissionReasons.CapabilityDraining,
                        $"Required capability '{key}' already has canary claim '{capability.CanaryClaimId}'.");
                canaries.Add(key);
            }
        }
        return new CapabilityAdmission(true, null, required, canaries, null);
    }

    private static async Task ValidateCapabilityClaimCorrelationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CapabilityFailureRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ClaimKind)
            && string.IsNullOrWhiteSpace(request.ClaimId)
            && request.Fence is null)
            return;
        if (string.IsNullOrWhiteSpace(request.ClaimKind)
            || string.IsNullOrWhiteSpace(request.ClaimId)
            || request.Fence is null)
            throw new ArgumentException(
                "Capability failure claim kind, claim id, and fence must be supplied together.");

        var review = string.Equals(request.ClaimKind, "review", StringComparison.OrdinalIgnoreCase);
        var sql = review
            ? """
              SELECT executor_id, fence, status, required_capabilities_json
                FROM review_attempts
               WHERE id = $claim;
              """
            : """
              SELECT runner_id, fence, status, required_capabilities_json
                FROM runs
               WHERE id = $claim;
              """;
        await using var command = Command(
            connection,
            sql,
            transaction,
            ("$claim", request.ClaimId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new TaskServerConflictException(
                "stale-capability-claim",
                "Capability failure claim was not found.");
        var owner = reader.IsDBNull(0) ? null : reader.GetString(0);
        var fence = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
        var status = reader.GetString(2);
        var required = JsonSerializer.Deserialize<string[]>(reader.GetString(3)) ?? [];
        var current = review
            ? status is "leased" or "process-unknown"
            : status is "running" or "process-unknown";
        if (!string.Equals(owner, request.RunnerId, StringComparison.Ordinal)
            || fence != request.Fence
            || !current)
            throw new TaskServerConflictException(
                "stale-capability-claim",
                "Capability failure is not bound to the current active claim authority.");
        if (!required.Contains(NormalizeCapability(request.CapabilityKey), StringComparer.Ordinal))
            throw new TaskServerConflictException(
                "capability-not-required-by-claim",
                "Capability failure is not correlated with the active claim's required capability set.");
    }

    private async Task ReserveCanariesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string runnerId,
        IReadOnlyList<string> capabilities,
        string claimId,
        CancellationToken ct)
    {
        foreach (var key in capabilities)
        {
            var updated = await ExecuteAsync(connection, """
                UPDATE runner_capabilities
                   SET canary_claim_id = $claim, updated_at = $now
                 WHERE runner_id = $runner
                   AND capability_key = $key
                   AND health_state = 'half-open'
                   AND canary_claim_id IS NULL;
                """, ct, transaction,
                ("$claim", claimId),
                ("$now", Iso(UtcNow)),
                ("$runner", runnerId),
                ("$key", key));
            if (updated != 1)
                throw new TaskServerConflictException(
                    "capability-canary-race",
                    $"Capability '{key}' canary was claimed concurrently.");
        }
    }

    private async Task ResolveCanarySuccessAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string runnerId,
        string claimId,
        string reason,
        CancellationToken ct)
    {
        var rows = new List<CapabilityRow>();
        await using (var command = Command(connection, """
            SELECT capability_key, category, advertised_status, health_state,
                   reason, advertised_at, fresh_until, first_failure_at,
                   last_failure_at, cooldown_until, canary_claim_id,
                   consecutive_failures, recovery_history_json, signal,
                   credential_expires_at, limited_until, credential_modified_at,
                   evidence_id, evidence_excerpt, supported_models_json
              FROM runner_capabilities
             WHERE runner_id = $runner AND canary_claim_id = $claim;
            """, transaction, ("$runner", runnerId), ("$claim", claimId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct)) rows.Add(ReadCapabilityRow(reader));
        }
        foreach (var row in rows)
        {
            var history = AppendHistory(
                row.RecoveryHistory,
                new CapabilityRecoveryEventDto(
                    UtcNow,
                    CapabilityHealthStates.HalfOpen,
                    CapabilityHealthStates.Healthy,
                    reason,
                    claimId));
            await ExecuteAsync(connection, """
                UPDATE runner_capabilities
                   SET health_state = 'healthy',
                       reason = NULL,
                       first_failure_at = NULL,
                       last_failure_at = NULL,
                       cooldown_until = NULL,
                       canary_claim_id = NULL,
                       consecutive_failures = 0,
                       recovery_history_json = $history,
                       updated_at = $now
                 WHERE runner_id = $runner AND capability_key = $key
                   AND canary_claim_id = $claim;
                """, ct, transaction,
                ("$history", JsonSerializer.Serialize(history)),
                ("$now", Iso(UtcNow)),
                ("$runner", runnerId),
                ("$key", row.Key),
                ("$claim", claimId));
        }
    }

    private async Task<CapabilityRunner> ReadCapabilityRunnerAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string runnerId,
        string instanceId,
        CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT id, name, host_id, instance_id, runner_version, protocol_version,
                   status, registered_at, last_seen_at,
                   effective_max_parallelism, runtime_capacity_applied_at,
                   runtime_capacity_applied_version, role_max_parallelism,
                   release_identity_json
              FROM runners WHERE id = $runner;
            """, transaction, ("$runner", runnerId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new KeyNotFoundException("Runner was not found.");
        var runner = new CapabilityRunner(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.GetString(6),
            Parse(reader.GetString(7)),
            Parse(reader.GetString(8)),
            reader.IsDBNull(9) ? null : reader.GetInt32(9),
            reader.IsDBNull(10) ? null : Parse(reader.GetString(10)),
            reader.IsDBNull(11) ? null : reader.GetInt64(11),
            reader.IsDBNull(12) ? null : reader.GetInt32(12),
            ReadReleaseIdentity(reader, 13));
        if (!string.Equals(runner.InstanceId, instanceId, StringComparison.Ordinal))
            throw new TaskServerConflictException(
                "runner-instance-mismatch",
                "Runner instance does not own this capability advertisement.");
        if (!string.Equals(runner.Status, "active", StringComparison.Ordinal))
            throw new TaskServerConflictException(
                "runner-not-active",
                $"Runner status is '{runner.Status}'.");
        return runner;
    }

    private async Task<CapabilityRow?> ReadCapabilityRowAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string runnerId,
        string key,
        CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT capability_key, category, advertised_status, health_state,
                   reason, advertised_at, fresh_until, first_failure_at,
                   last_failure_at, cooldown_until, canary_claim_id,
                   consecutive_failures, recovery_history_json, signal,
                   credential_expires_at, limited_until, credential_modified_at,
                   evidence_id, evidence_excerpt, supported_models_json
              FROM runner_capabilities
             WHERE runner_id = $runner AND capability_key = $key;
            """, transaction, ("$runner", runnerId), ("$key", key));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadCapabilityRow(reader) : null;
    }

    private static CapabilityRow ReadCapabilityRow(SqliteDataReader reader)
        => new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            Parse(reader.GetString(5)),
            Parse(reader.GetString(6)),
            reader.IsDBNull(7) ? null : Parse(reader.GetString(7)),
            reader.IsDBNull(8) ? null : Parse(reader.GetString(8)),
            reader.IsDBNull(9) ? null : Parse(reader.GetString(9)),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.GetInt32(11),
            DeserializeHistory(reader.GetString(12)),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reader.IsDBNull(14) ? null : Parse(reader.GetString(14)),
            reader.IsDBNull(15) ? null : Parse(reader.GetString(15)),
            reader.IsDBNull(16) ? null : Parse(reader.GetString(16)),
            reader.IsDBNull(17) ? null : reader.GetString(17),
            reader.IsDBNull(18) ? null : reader.GetString(18),
            reader.IsDBNull(19) ? null : JsonSerializer.Deserialize<string[]>(reader.GetString(19)));

    private async Task<RemoteHostAdmissionDto> ReadHostAdmissionAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string hostId,
        CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT automatic_drain_reason, automatic_drain_at,
                   operator_drain_reason, operator_drain_at
              FROM host_admission WHERE host_id = $host;
            """, transaction, ("$host", hostId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return new RemoteHostAdmissionDto(hostId, "open", null, null, null, null);
        DateTime? automaticAt = reader.IsDBNull(1) ? null : Parse(reader.GetString(1));
        DateTime? operatorAt = reader.IsDBNull(3) ? null : Parse(reader.GetString(3));
        return new RemoteHostAdmissionDto(
            hostId,
            automaticAt is not null ? "automatic-draining" : operatorAt is not null ? "operator-draining" : "open",
            reader.IsDBNull(0) ? null : reader.GetString(0),
            automaticAt,
            reader.IsDBNull(2) ? null : reader.GetString(2),
            operatorAt);
    }

    private async Task<IReadOnlyList<string>> AffectedClaimsAsync(
        SqliteConnection connection,
        string runnerId,
        string capability,
        CancellationToken ct)
    {
        var affected = new List<string>();
        await using (var command = Command(connection, """
            SELECT id, required_capabilities_json
              FROM runs
             WHERE runner_id = $runner AND status IN ('running', 'process-unknown');
            """, ("$runner", runnerId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var required = JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? [];
                if (required.Contains(capability, StringComparer.Ordinal)) affected.Add($"run:{reader.GetString(0)}");
            }
        }
        await using (var command = Command(connection, """
            SELECT id, required_capabilities_json
              FROM review_attempts
             WHERE executor_id = $runner AND status IN ('leased', 'process-unknown');
            """, ("$runner", runnerId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var required = JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? [];
                if (required.Contains(capability, StringComparer.Ordinal)) affected.Add($"review:{reader.GetString(0)}");
            }
        }
        return affected;
    }

    private static string NormalizeCapability(string value)
        => value?.Trim().ToLowerInvariant() ?? string.Empty;

    private static bool Claimable(string status)
        => string.Equals(status, "ready", StringComparison.Ordinal)
           || string.Equals(status, "degraded", StringComparison.Ordinal);

    private static string CapabilityMismatchMessage(string key, CapabilityRow capability)
    {
        if (!string.Equals(capability.AdvertisedStatus, "limited", StringComparison.Ordinal))
            return $"Required capability '{key}' is advertised as {capability.AdvertisedStatus}.";
        var until = capability.LimitedUntil is { } reset
            ? $" until {reset.ToUniversalTime():HH:mm} UTC"
            : string.Empty;
        var evidence = string.IsNullOrWhiteSpace(capability.EvidenceId)
            ? string.Empty
            : $" (evidence: run {capability.EvidenceId}, '{capability.EvidenceExcerpt ?? "no excerpt"}')";
        return $"Required capability '{key}' is limited{until}{evidence}.";
    }

    private static IReadOnlyList<CapabilityRecoveryEventDto> DeserializeHistory(string json)
        => JsonSerializer.Deserialize<List<CapabilityRecoveryEventDto>>(json) ?? [];

    private static IReadOnlyList<CapabilityRecoveryEventDto> AppendHistory(
        IReadOnlyList<CapabilityRecoveryEventDto> history,
        CapabilityRecoveryEventDto item)
        => history.Append(item).TakeLast(20).ToArray();

    private sealed record CapabilityAdmission(
        bool Eligible,
        string? Message,
        IReadOnlyList<string> Required,
        IReadOnlyList<string> Canaries,
        string? Reason)
    {
        public static CapabilityAdmission Blocked(string reason, string message)
            => new(false, message, [], [], reason);
    }

    private sealed record CapabilityRunner(
        string Id,
        string Name,
        string HostId,
        string InstanceId,
        string RunnerVersion,
        int ProtocolVersion,
        string Status,
        DateTime RegisteredAt,
        DateTime LastSeenAt,
        int? EffectiveMaxParallelism = null,
        DateTime? RuntimeCapacityAppliedAt = null,
        long? RuntimeCapacityAppliedVersion = null,
        int? RoleMaxParallelism = null,
        RunnerReleaseIdentityDto? Release = null);

    /// <summary>
    /// A release identity persisted by an incompatible build must not take the
    /// whole host listing down; an unreadable payload reads as "not reported".
    /// </summary>
    private static RunnerReleaseIdentityDto? ReadReleaseIdentity(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        try
        {
            return JsonSerializer.Deserialize<RunnerReleaseIdentityDto>(reader.GetString(ordinal));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record CapabilityRow(
        string Key,
        string Category,
        string AdvertisedStatus,
        string HealthState,
        string? Reason,
        DateTime AdvertisedAt,
        DateTime FreshUntil,
        DateTime? FirstFailureAt,
        DateTime? LastFailureAt,
        DateTime? CooldownUntil,
        string? CanaryClaimId,
        int ConsecutiveFailures,
        IReadOnlyList<CapabilityRecoveryEventDto> RecoveryHistory,
        string? Signal,
        DateTime? ExpiresAt,
        DateTime? LimitedUntil,
        DateTime? CredentialModifiedAt,
        string? EvidenceId,
        string? EvidenceExcerpt,
        IReadOnlyList<string>? SupportedModels);
}

internal static class ProviderAuthProbeStatuses
{
    public const string Ready = "ready";
}

internal static class ProviderAuthProbeSignals
{
    public const string Ok = "ok";
    public const string CredentialsExpiring = "credentials-expiring";
}
