using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Tasks;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

public static class PostMergeRunEndpoints
{
    public static void MapPostMergeRunEndpoints(this WebApplication app)
    {
        app.MapGet("/api/develop-states", (HttpContext context, ProjectRegistry registry,
            PostMergeRunStore store, TimeProvider clock, PostMergeIncidentService incidents) =>
        {
            var allowed = GateEconomicsEndpoints.AccessFilter(context, registry);
            return Results.Ok(registry.List().Where(project => !project.Archived
                && (allowed is null || allowed(project.DisplayName)))
                .Select(project =>
                {
                    var state = store.Read(project.Id);
                    return new DevelopStateSummary(project.DisplayName,
                        state.Runs.Count == 0 && state.ActiveRun is null ? null : state.DevelopState,
                        state.LastGreenSha, state.PendingWindow is { } pending
                            ? pending with { ObservedAtUtc = clock.GetUtcNow() } : null, state.FlakyCount,
                        (state.FlakyHistory ?? []).Where(item => item.AtUtc >= clock.GetUtcNow().AddDays(-14)
                            && item.AtUtc <= clock.GetUtcNow())
                            .GroupBy(item => item.Test, StringComparer.Ordinal)
                            .Select(group => new PostMergeFlakyTest(group.Key,
                                group.Select(item => item.RunId).Distinct().Count(), group.Max(item => item.AtUtc)))
                            .OrderByDescending(item => item.Runs).ThenBy(item => item.Test, StringComparer.Ordinal)
                            .ToArray())
                    {
                        Quarantines = incidents.ActiveQuarantines(project), LineStop = state.LineStop,
                        ClosedWindow = state.ClosedWindow, GateSubjectId = state.GateSubjectId,
                        InconclusiveReason = state.InconclusiveReason, LastRed = DevelopLastRedRun.From(state),
                    };
                }).ToArray());
        });
        app.MapGet("/api/projects/{project}/post-merge-runs", (string project, HttpContext context,
            ProjectRegistry registry, PostMergeRunStore store) =>
        {
            var record = registry.FindByIdOrDisplayName(project);
            var allowed = GateEconomicsEndpoints.AccessFilter(context, registry);
            if (record is null || record.Archived || allowed?.Invoke(record.DisplayName) == false) return Results.NotFound();
            var state = store.Read(record.Id);
            var runs = state.ActiveRun is { } active ? state.Runs.Append(active) : state.Runs;
            return Results.Ok(runs.Reverse().Select(run => new PostMergeRunSummary(run.Id, run.Kind, run.Status,
                run.TipSha, run.StartedAtUtc, run.ExecutionHost)).ToArray());
        });
        app.MapGet("/api/runner/post-merge/projects", async (HttpContext context, ProjectRegistry registry,
            ProjectSettingsService settings, IFullCheckPriority priority, PostMergeRunStore store, TimeProvider clock) =>
        {
            RunnerCapabilitySnapshotDto? host = null;
            if (!PostMergeWindowClaims.IsLocalManual(context))
            {
                if (PostMergeWindowClaims.Instance(context) is null
                    || await PostMergeWindowClaims.HostAsync(context) is not { } eligible
                    || !PostMergeWindowClaims.Enabled(eligible) || eligible.HostAdmission.AdmissionState != "open")
                    return Results.Ok(Array.Empty<PostMergeProjectTarget>());
                host = eligible;
            }
            // AGT-5585: a host takes the projects in this order, so the next free place goes to the first one with work.
            var now = clock.GetUtcNow();
            return Results.Ok(registry.List().Where(project => PostMergeWindowClaims.Allows(context, registry, project, host))
                .Select(project => PostMergeWindowClaims.Target(project, settings)).OfType<PostMergeProjectTarget>()
                .Select(target => target with
                {
                    NightlyPriority = MonolithTransitionAdapter.PostMergeNightly(store.Read(target.ProjectId), now).TakesPriority,
                })
                .OrderByDescending(target => priority.ComesFirst(target.Project)).ToArray());
        });
        app.MapPost("/api/runner/post-merge/projects/{project}/claim", async (string project, PostMergeClaimRequest request,
            HttpContext context, ProjectRegistry registry, ProjectSettingsService settings, PostMergeRunStore store,
            TimeProvider clock, IBatchGateSubjectAuthority gates, CancellationToken ct) =>
        {
            var record = registry.FindByIdOrDisplayName(project) ?? registry.FindByShortCode(project);
            if (record is null || PostMergeWindowClaims.Target(record, settings) is not { } target) return Results.NotFound();
            if (PostMergeWindowClaims.Instance(context) is null
                || await PostMergeWindowClaims.HostAsync(context) is not { } host)
                return PostMergeWindowClaims.RefuseClaim(context, "The coding instance is missing or its registration is stale.");
            if (!PostMergeWindowClaims.Allows(context, registry, record, host))
                return PostMergeWindowClaims.RefuseClaim(context, "Host project policy excludes this project.");
            return await PostMergeWindowClaims.ClaimAsync(record, target, request, host, store, clock, gates, context, ct);
        }).AddEndpointFilter(PostMergeWindowClaims.SerializeAsync);
        app.MapPost("/api/runner/post-merge/projects/{project}/grant", async (string project, bool? release, HttpContext context,
            ProjectRegistry registry, PostMergeRunStore store, TimeProvider clock) =>
        {
            var record = (registry.FindByIdOrDisplayName(project) ?? registry.FindByShortCode(project))!;
            var now = clock.GetUtcNow();
            var current = store.ReadGrant(record.Id);
            if (!PostMergeWindowClaims.Owns(context, current, now))
                return release == true ? Results.NoContent()
                    : PostMergeWindowClaims.Refuse(context, PostMergeWindowClaims.GrantRefusal(context, current, now));
            if (release == true)
            {
                store.WriteGrant(record.Id, null);
                return Results.NoContent();
            }
            if (await PostMergeWindowClaims.HostAsync(context) is not { } host)
                return PostMergeWindowClaims.Refuse(context, "The coding instance is missing or its registration is stale.");
            if (PostMergeWindowClaims.EnvelopeUnavailable(host))
                return PostMergeWindowClaims.Refuse(context, PostMergeClaimProtocol.EnvelopeUnavailable);
            var grant = current!.Lease with { ExpiresAtUtc = now + PostMergeClaimProtocol.GrantDuration };
            store.WriteGrant(record.Id, current with { Lease = grant });
            // AGT-5583: a dedicated host that holds the window still asks for it, so no other host takes it between two runs.
            // AGT-5701: a drained host keeps its running check but asks for no further window.
            if (PostMergeWindowClaims.IsDrained(context))
                store.LeaveWindow(record.Id, host.RunnerId, host.HostId);
            else if (store.ReadDedicatedRequest(record.Id) is { } asked && asked.RunnerId == host.RunnerId)
                store.WriteDedicatedRequest(record.Id, asked with { AskedAtUtc = now });
            return Results.Ok(grant);
        }).AddEndpointFilter(PostMergeWindowClaims.SerializeAsync);
        app.MapPost("/api/runner/post-merge/projects/{project}/placement", async (string project,
            PostMergeWindowObservation observation, string? kind, ProjectRegistry registry,
            PostMergeGateScheduler scheduler, ProjectSettingsService settings, HttpContext context,
            PostMergeRunStore store, CancellationToken ct) =>
        {
            var record = registry.FindByIdOrDisplayName(project) ?? registry.FindByShortCode(project);
            if (record is null) return Results.NotFound();
            if (!IsSha(observation.TipSha) || kind is not (null or "window" or "nightly"))
                return Results.BadRequest();
            // AGT-5701: a drain after the claim also ends here, before the host queues or starts a check.
            if (context.Items[typeof(PostMergeWindowGrant)] is PostMergeWindowGrant grant && PostMergeWindowClaims.IsDrained(context))
            {
                store.LeaveWindow(record.Id, grant.RunnerId, grant.HostId);
                return PostMergeWindowClaims.Refuse(context, PostMergeClaimProtocol.RunnerDrained);
            }
            var branch = settings.Get(record.DisplayName).IntegrationBranch;
            return Results.Ok(await scheduler.PlaceAsync(record, observation.TipSha,
                new(record.DisplayName, string.IsNullOrWhiteSpace(branch) ? "develop" : branch, kind ?? "window"), ct));
        }).AddEndpointFilter(PostMergeWindowClaims.SerializeAsync)
          .AddEndpointFilter(PostMergeWindowClaims.AuthorizeWriteAsync);
        app.MapPost("/api/runner/post-merge/projects/{project}/close-window", (string project,
            PostMergeWindowClosure closure, ProjectRegistry registry, PostMergeRunStore store, TimeProvider clock) =>
        {
            var record = registry.FindByIdOrDisplayName(project) ?? registry.FindByShortCode(project);
            if (record is null) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(closure.Reason) || closure.Reason.Length > 256
                || store.Read(record.Id).PendingWindow?.TipSha != closure.TipSha)
                return Results.Conflict();
            store.CloseWindow(record.Id, closure.Reason, clock.GetUtcNow(), closure.TipSha);
            return Results.NoContent();
        }).AddEndpointFilter(PostMergeWindowClaims.SerializeAsync)
          .AddEndpointFilter(PostMergeWindowClaims.AuthorizeExecutionAsync);
        app.MapPost("/api/runner/post-merge/projects/{project}/window", (string project,
            PostMergeWindowObservation observation, HttpContext context, ProjectRegistry registry, PostMergeRunStore store) =>
        {
            var record = registry.FindByIdOrDisplayName(project) ?? registry.FindByShortCode(project);
            if (record is null) return Results.NotFound();
            if (observation.TipSha is not { Length: 40 } || !observation.TipSha.All(Uri.IsHexDigit)
                || observation.WindowMinutes < 0 || observation.AdmissionReason?.Length > 256
                || observation.OwnerRunId is { Length: > 80 or 0 })
                return Results.BadRequest(new { error = "invalid post-merge window observation" });
            store.ObserveWindow(record.Id, observation with
                { HostId = (context.Items[typeof(PostMergeWindowGrant)] as PostMergeWindowGrant)?.HostId });
            return Results.NoContent();
        }).AddEndpointFilter(PostMergeWindowClaims.SerializeAsync)
          .AddEndpointFilter(PostMergeWindowClaims.AuthorizeWriteAsync);
        app.MapGet("/api/runner/post-merge/projects/{project}", (string project,
            ProjectRegistry registry, PostMergeRunStore store, ProjectSettingsService settings, PostMergeIncidentService incidents,
            HttpContext context, TimeProvider clock, bool? runtimeReaders, StudioRuntimeReaders readers,
            IFullCheckPriority priority) =>
        {
            var record = registry.FindByIdOrDisplayName(project) ?? registry.FindByShortCode(project);
            if (record is null || !PostMergeWindowClaims.Allows(context, registry, record)) return Results.NotFound();
            var grant = store.ReadGrant(record.Id);
            var now = clock.GetUtcNow();
            if (PostMergeWindowClaims.Instance(context) is not null && !PostMergeWindowClaims.Owns(context, grant, now))
                return PostMergeWindowClaims.Refuse(context, PostMergeWindowClaims.GrantRefusal(context, grant, now));
            var state = store.Read(record.Id);
            var projectSettings = settings.Get(record.DisplayName);
            var strategy = TestingStrategies.Resolve(projectSettings);
            if (TestingStrategies.ExpectsPostMergeRuns(strategy))
                state = state with
                {
                    WindowMaxMerges = projectSettings.BatchGate.MaximumSize,
                    WindowMinutes = Math.Max(0, projectSettings.BatchGate.LookAheadMinutes),
                    // AGT-3965: fast selects the affected routine suites, balanced every routine suite.
                    WindowSuites = TestingStrategies.WindowSuites(strategy),
                };
            // AGT-5585: the next window starts with the first merge and runs every routine suite, so it is a full check.
            if (TestingStrategies.ExpectsPostMergeRuns(strategy) && priority.ComesFirst(record.DisplayName))
                state = state with { WindowMaxMerges = 1, WindowSuites = PostMergeWindowSuiteModes.Routine };
            return Results.Ok(state with
            {
                Quarantines = incidents.ActiveQuarantines(record), Holds = incidents.ActiveHolds(record),
                RuntimeReaders = runtimeReaders == true ? readers.ReadLocal() : null,
            });
        });
        app.MapPost("/api/runner/post-merge/projects/{project}/escalation-check", (string project,
            ProjectRegistry registry, PostMergeIncidentService incidents) =>
        {
            var record = registry.FindByIdOrDisplayName(project) ?? registry.FindByShortCode(project);
            if (record is null) return Results.NotFound();
            incidents.AskOwnerWhenOverdue(record);
            return Results.NoContent();
        }).AddEndpointFilter(PostMergeWindowClaims.SerializeAsync)
          .AddEndpointFilter(PostMergeWindowClaims.AuthorizeWriteAsync);
        app.MapPost("/api/runner/post-merge/projects/{project}/runs", async (string project,
            PostMergeRunRecord run, ProjectRegistry registry, PostMergeRunStore store, TestRuns.FullCheckRecorder history,
            PostMergeIncidentService incidents, HttpContext context, TimeProvider clock, IBatchGateSubjectAuthority gates) =>
        {
            var record = registry.FindByIdOrDisplayName(project) ?? registry.FindByShortCode(project);
            if (record is null) return Results.NotFound();
            if (run.Project != record.DisplayName || string.IsNullOrWhiteSpace(run.Id)
                || run.Id.Length > 80 || run.TipSha is null || run.TipSha.Length != 40
                || !run.TipSha.All(Uri.IsHexDigit) || run.MergeCount < 0
                || run.Kind is not ("window" or "nightly")
                || run.Status is not ("running" or "green" or "red" or "inconclusive" or "skipped")
                || run.Commands is null || run.Verdicts is null
                || run.StartOccupiedSlots < 0
                || run.StartLoadPerCore is { } load && (!double.IsFinite(load) || load < 0)
                || run.Commands.Count > 64 || run.Verdicts.Count > 64
                || run.Status == "running" && (PostMergeRunStore.HasBlankCommandEvidence(run)
                    || run.Commands.Distinct(StringComparer.Ordinal).Count() != run.Commands.Count)
                || run.Verdicts.Any(verdict => verdict is null
                    || verdict.SuiteId is { } suiteId && (string.IsNullOrWhiteSpace(suiteId) || suiteId.Length > 128)
                    || verdict.FailureMessages?.Count > 64
                    || verdict.FailureMessages?.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > 256
                        || pair.Value is null || pair.Value.Length > 2000) == true
                    || verdict.OutputTail?.Length > 2000
                    || verdict.FlakyTests?.Count > 64
                    || verdict.FlakyTests?.Any(test => string.IsNullOrWhiteSpace(test) || test.Length > 256) == true
                    || verdict.FailedTests?.Count > 64
                    || verdict.FailedTests?.Any(test => test.Length > 256) == true)
                || run.Failure is { } failure && !ValidFailure(failure)
                || run.FurtherFailures is { } further && (run.Failure is null || further.Count > 64
                    || further.Any(item => item is null || !ValidFailure(item)))
                || run.Verdicts.Any(verdict => verdict.DurationMs < 0)
                || !ValidRt3Evidence(run) || !TestRuns.FullCheckPolicy.ValidReports(run))
                return Results.BadRequest(new { error = "invalid post-merge run" });
            var owner = context.Request.Headers["X-Post-Merge-Owner"].FirstOrDefault();
            var fenceText = context.Request.Headers["X-Post-Merge-Fence"].FirstOrDefault();
            var fence = 0L;
            if (owner is not null && (owner.Length != 32 || !owner.All(Uri.IsHexDigit)
                || !long.TryParse(fenceText, out fence) || fence < 0)) return Results.BadRequest();
            var grant = context.Items[typeof(PostMergeWindowGrant)] as PostMergeWindowGrant;
            if (grant is null && RunnerProjectBinding.Runner(context) is { } runner
                && (store.Read(record.Id).GateSubjectId != run.Id
                    || await gates.GetAsync(run.Id, context.RequestAborted) is not { } gate
                    || gate.Subject.Kind != GateSubjectKinds.PostMerge
                    || !run.TipSha.Equals(gate.Subject.ExpectedSha, StringComparison.OrdinalIgnoreCase)
                    || gate.Subject.Plan.PostMerge?.Kind != run.Kind
                    || gate.ActiveHost is null || gate.Attempts.LastOrDefault()?.ExecutorId != runner.RunnerId))
                return Results.Conflict(new { error = "A current post-merge assignment is required." });
            var hostEnvelopeUnavailable = grant is not null
                && await PostMergeWindowClaims.HostAsync(context) is { } host && PostMergeWindowClaims.EnvelopeUnavailable(host);
            if (hostEnvelopeUnavailable && run.Status == "running")
                return PostMergeWindowClaims.Refuse(context, PostMergeClaimProtocol.EnvelopeUnavailable);
            var operation = context.Request.Headers["X-Post-Merge-Operation"].FirstOrDefault();
            if (operation is not null)
            {
                var recovery = context.Request.Headers["X-Post-Merge-Recovery-Id"].FirstOrDefault();
                if (operation is not ("renew" or "recover") || owner is null || fence < 1 || run.Status != "running"
                    || operation == "recover" && (recovery is not { Length: 32 } || !recovery.All(Uri.IsHexDigit)))
                    return Results.BadRequest();
                var renewedCustody = store.RenewCustody(record.Id, run.Id, owner, fence, clock.GetUtcNow(),
                    operation == "recover", recovery);
                return renewedCustody is null ? PostMergeWindowClaims.Refuse(context, "Run custody is stale.") : Results.Ok(renewedCustody);
            }
            var redacted = run with
            {
                ExecutionHost = grant?.HostId ?? run.ExecutionHost,
                Reports = null,
                HostEnvelopeUnavailable = null,
                Verdicts = run.Verdicts.Select(verdict => verdict with
                { OutputTail = verdict.OutputTail is null ? null : CredentialRedactor.Redact(verdict.OutputTail),
                    FailureMessages = verdict.FailureMessages?.ToDictionary(pair => pair.Key,
                        pair => CredentialRedactor.Redact(pair.Value), StringComparer.Ordinal) }).ToArray(),
                Failure = run.Failure is null ? null : Redact(run.Failure),
                FurtherFailures = run.FurtherFailures?.Select(Redact).ToArray(),
            };
            // AGT-4760: a red receipt without the reference envelope is environment evidence.
            var safe = PostMergeEnvironmentFault.Normalize(redacted);
            var state = store.Record(record.Id, safe, owner, fence, clock.GetUtcNow(), hostEnvelopeUnavailable);
            // A receipt stored before that rule may be delivered again after a lost acknowledgement.
            // AGT-4738: compare the stored receipt as reported, without the read projection or the host flag.
            if (state is null && !ReferenceEquals(safe, redacted)
                && store.ReadReceiptEvidence(record.Id).Runs.FirstOrDefault(stored => stored.Id == run.Id) is { } prior
                && System.Text.Json.JsonSerializer.Serialize(prior with { HostEnvelopeUnavailable = null })
                    == System.Text.Json.JsonSerializer.Serialize(redacted))
            {
                if (!history.PostMerge(record.Id, prior, run.Reports))
                    return HistoryUnavailable();
                return Results.Ok(store.Read(record.Id) with { Quarantines = incidents.ActiveQuarantines(record), Holds = incidents.ActiveHolds(record) });
            }
            if (state is null && PostMergeRunStore.HasBlankCommandEvidence(safe))
                return Results.BadRequest(new { error = "invalid post-merge run" });
            if (state is not null && owner is not null && store.ReadCustody(record.Id) is { } custody)
                context.Response.Headers["X-Post-Merge-Fence"] = custody.Fence.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (state is not null)
            {
                var recorded = true;
                if (safe.Status == "running" && state.Runs.LastOrDefault() is
                    { Status: "inconclusive", Reason: PostMergeRunStore.ExpiredCustodyReason } interrupted)
                    recorded = history.PostMerge(record.Id, interrupted, null);
                var accepted = state.Runs.LastOrDefault(receipt => receipt.Id == safe.Id) ?? safe;
                incidents.Apply(record, accepted);
                if (!recorded || !history.PostMerge(record.Id, accepted, run.Reports))
                    return HistoryUnavailable();
            }
            if (state is null)
                context.Response.Headers[PostMergeClaimProtocol.RefusalHeader] = "Run receipt does not match active or recorded custody.";
            return state is null ? Results.Conflict(new { error = "post-merge run already claimed or stale" })
                : Results.Ok(store.Read(record.Id) with { Quarantines = incidents.ActiveQuarantines(record), Holds = incidents.ActiveHolds(record) });
        }).AddEndpointFilter(PostMergeWindowClaims.SerializeAsync)
          .AddEndpointFilter(PostMergeWindowClaims.AuthorizeExecutionAsync);
    }

    private static PostMergeFailureEvidence Redact(PostMergeFailureEvidence failure)
        => failure with { LogExcerpt = CredentialRedactor.Redact(failure.LogExcerpt) };

    private static bool ValidFailure(PostMergeFailureEvidence failure)
        => !string.IsNullOrWhiteSpace(failure.Fingerprint) && failure.Fingerprint.Length <= 64
            && failure.LogExcerpt is { Length: <= 2000 }
            && failure.FailingTests is { Count: <= 64 } && failure.FailingTests.All(test => test.Length <= 256)
            && failure.FailingPaths is { Count: <= 128 } && failure.SuspectMerges is { Count: <= 512 }
            && (failure.SuiteId is null || !string.IsNullOrWhiteSpace(failure.SuiteId) && failure.SuiteId.Length <= 128)
            && (failure.Attribution is null || ValidAttribution(failure.Attribution));

    // RT-3 (AGT-3988) receipt fields. All are optional, so receipts of older
    // runners stay valid; present fields are bounded and use the shared vocabulary.
    private static IResult HistoryUnavailable() => Results.Problem(
        "Run accepted. Retry the same receipt to complete test history.", statusCode: StatusCodes.Status503ServiceUnavailable);

    private static bool ValidRt3Evidence(PostMergeRunRecord run)
    {
        if (run.TestVerdicts is { } tests && (tests.Count > 256 || tests.Any(test => test is null
                || string.IsNullOrWhiteSpace(test.Test) || test.Test.Length > 256
                || string.IsNullOrWhiteSpace(test.SuiteId) || test.SuiteId.Length > 128
                || string.IsNullOrWhiteSpace(test.SuiteCategory) || test.SuiteCategory.Length > 32
                || !PostMergeClassificationHints.All.Contains(test.ClassificationHint ?? "")
                || test.Attempts is null || test.Attempts.Count > 32
                || test.Attempts.Any(attempt => attempt is null
                    || !PostMergeRunPhases.All.Contains(attempt.Phase ?? "")
                    || !PostMergeTestResults.All.Contains(attempt.Result ?? "")
                    || attempt.DurationMs < 0 || attempt.Sha is not null && !IsSha(attempt.Sha))
                || test.TestFile?.Length > 256
                || test.CoveringFolders is { } folders && (folders.Count > 64
                    || folders.Any(folder => folder is null || folder.Length > 256)))))
            return false;
        if (run.FocusedRuns is { } focused && (focused.Count > 512 || focused.Any(item => item is null
                || !PostMergeRunPhases.All.Contains(item.Phase ?? "") || !IsSha(item.Sha)
                || item.Tests < 0 || item.Tests > 64 || item.DurationMs < 0)))
            return false;
        if (run.CommandMemory is { } commands && (commands.Count > 4096 || commands.Any(item => item is null
            || item.CommandDigest is not { Length: 64 } || !item.CommandDigest.All(Uri.IsHexDigit)
            || item.Memory is null || !ValidMemory(item.Memory)))) return false;
        return ValidEnvelope(run.Envelope) && ValidEnvelope(run.ReferenceEnvelope);
    }

    private static bool ValidMemory(TestMemoryEvidence? memory)
        => memory is not ({ MaxBytes: < 0 } or { HighBytes: < 0 } or { PeakBytes: < 0 }
            or { HighEvents: < 0 } or { FullStallMicroseconds: < 0 }
            or { LowEvents: < 0 } or { OomGroupKills: < 0 } or { OomKills: < 0 }
            or { MaxEvents: < 0 } or { OomEvents: < 0 } or { PartialStallMicroseconds: < 0 }
            or { ContainerLifetimePeakBytes: < 0 } or { SampledRunPeakBytes: < 0 });

    private static bool ValidEnvelope(PostMergeEnvelopeFingerprint? envelope)
        => envelope is null
            || ValidMemory(envelope.Memory) && IsDigest(envelope.AllowlistDigest) && IsDigest(envelope.DeclaredEnvironmentDigest)
            && envelope.CgroupKind is "worker" or "container" or "daemon" or "process" or "none" or "unavailable"
            && envelope.CpuMax is not { Length: > 64 }
            && envelope.ProcessorCount is >= 0 and <= 4096
            && envelope.SdkVersion is not { Length: > 64 }
            && envelope.ShardPlan is { Length: <= 512 }
            && ValidLoad(envelope.StartLoadPerCore) && ValidLoad(envelope.PeakLoadPerCore);

    private static bool ValidAttribution(PostMergeAttributionEvidence attribution)
        => (attribution.LastGreenSha is null || IsSha(attribution.LastGreenSha))
            && attribution.ControlResults is { Count: <= 2 }
            && attribution.ControlResults.All(result => PostMergeTestResults.All.Contains(result ?? ""))
            && attribution.Points is { Count: <= 64 }
            && attribution.Points.All(point => point is not null && IsSha(point.Sha)
                && point.Results is { Count: <= 2 }
                && point.Results.All(result => PostMergeTestResults.All.Contains(result ?? ""))
                && (point.ParentResults is null || point.ParentResults is { Count: 2 }
                    && point.ParentResults.All(result => PostMergeTestResults.All.Contains(result ?? "")))
                && point.Verdict is "pass" or "fail" or "mixed")
            && PostMergeClassificationHints.All.Contains(attribution.Classification ?? "")
            && attribution.StopReason is not { Length: > 256 }
            && attribution.BuildCommand is not { Length: > 1024 };

    private static bool IsSha(string? value) => value is { Length: 40 } && value.All(Uri.IsHexDigit);
    private static bool IsDigest(string? value) => value is { Length: > 0 and <= 64 } && value.All(Uri.IsHexDigit);
    private static bool ValidLoad(double? load) => load is not { } value || double.IsFinite(value) && value >= 0;
}

public sealed record DevelopStateSummary(string Project, string? DevelopState, string? LastGreenSha,
    PostMergeWindowObservation? PendingWindow = null, int FlakyCount = 0,
    IReadOnlyList<PostMergeFlakyTest>? MostFlakyTests14Days = null)
{
    public IReadOnlyList<ProjectTestQuarantine> Quarantines { get; init; } = [];
    public int QuarantinedCount => Quarantines.Count;
    public int HeldCount => Quarantines.Count(entry => entry.Kind == "held");
    public string? LineStop { get; init; }
    /// <summary>The latest red run while <see cref="LineStop"/> is set; null otherwise.</summary>
    public DevelopLastRedRun? LastRed { get; init; }
    public string? InconclusiveReason { get; init; }
    public PostMergeWindowClosure? ClosedWindow { get; init; }
    public string? GateSubjectId { get; init; }
}

/// <summary>What failed in the latest red run. <see cref="FailedCommands"/> is capped; the count is not.</summary>
public sealed record DevelopLastRedRun(string RunId, string TipSha, DateTimeOffset? FinishedAtUtc,
    IReadOnlyList<string> FailedCommands, int FailedCommandCount)
{
    private const int MaxCommands = 3;

    internal static DevelopLastRedRun? From(PostMergeProjectState state)
    {
        if (state.LineStop is null || state.Runs.LastOrDefault(run => run.Status == "red") is not { } red) return null;
        var failed = red.Verdicts.Where(verdict => verdict.ExitCode != 0).Select(verdict => verdict.Command).ToArray();
        return new(red.Id, red.TipSha, red.FinishedAtUtc, failed.Take(MaxCommands).ToArray(), failed.Length);
    }
}
