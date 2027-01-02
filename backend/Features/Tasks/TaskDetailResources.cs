using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;
using AgentStudio.Cli;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TestRuns;
using AgentStudio.Tokens;

namespace AgentStudio.Tasks;

/// <summary>Independent task detail reads. None invokes the legacy full-detail handler.</summary>
public static class TaskDetailResources
{
    public static void MapTaskDetailResources(this RouteGroupBuilder group)
    {
        group.MapGet("/{jobId}/details/overview", (string jobId, string? project, long? generation,
            HttpContext context, ProjectRegistry projects, TaskIndexCache index,
            ITaskCoreRuntime runtime, TaskScannerService scanner, TaskListGitProjectionCache snapshots,
            ProjectSettingsService projectSettings, AgentStudio.Dispatch.DispatchStore forecasts,
            AgentStudio.Review.AttemptAuthorityService attemptAuthority, CliRouter router, TaskRunnerService runners,
            ITokenPricing pricing, TaskLiveStatusProjection liveStatus) =>
        {
            var lookup = Resolve(jobId, project, generation, context, projects, index);
            if (lookup.Error is not null) return lookup.Error;
            var core = lookup.Core!;
            var facts = index.GetDetailFacts(core.Id, core.WatchPath);
            var task = facts.Info;
            if (task is null || task.TaskKey != core.TaskKey) return Results.NotFound();
            var dependencies = TaskEndpointHelpers.BuildDependencyGraphLookups([task], scanner,
                ProjectAccessAuthorization.FilterTasks(context, index.GetResidentTasks(), projects)
                    .Where(job => !job.Fixture), attemptAuthority, snapshots, projectSettings);
            var presentation = TaskEndpointHelpers.WithRuntime(pricing, task, router, runners,
                null, null, dependencies.WaitsOn, dependencies.TransitiveWaiters);
            presentation = CardWaitingReason.Attach(presentation with
            { LiveStatus = liveStatus.BuildLookup([task], publishedRunnerStatus: true).GetValueOrDefault(task.TaskKey) });
            var data = new TaskOverviewResource(task.Decision,
                TaskEndpointHelpers.BuildPlanningSpawnSummary(task),
                TaskEndpointHelpers.BuildConceptDossierSummary(task),
                task.OlderBriefDelivery, task.RelatedWikiPages, task.CreationSource,
                task.CompletionClaim, task.ParkedBlocker, task.NeedsInput,
                task.References, presentation.WaitsOn,
                // AGT-3096: the core-first detail needs the same acceptance
                // lineage gap the legacy full-detail read projects.
                AcceptanceAttemptLineagePolicy.ReadGap(task, attemptAuthority),
                ExecutionLocation(task, router, runners), task.PendingIntent)
            {
                TouchForecast = forecasts.Read(task.ProjectName, task.TaskKey),
                WaitingReason = presentation.WaitingReason,
                PlainReason = presentation.PlainReason,
                TransitiveWaiters = presentation.TransitiveWaiters,
                BriefCheck = task.BriefCheck,
                Exclusive = task.Exclusive,
                Quick = task.Quick,
                Improvement = task.Improvement,
            };
            return Reply(context, core, lookup.ProjectId!, runtime, "overview", "ready", data,
                null, Modified(Path.Combine(core.FolderPath, "task.json")));
        });

        group.MapGet("/{jobId}/details/git", (string jobId, string? project, long? generation,
            HttpContext context, ProjectRegistry projects, TaskIndexCache index,
            ITaskCoreRuntime runtime, TaskListGitProjectionCache snapshots,
            TaskScannerService scanner, ProjectSettingsService projectSettings,
            TaskIntegrationStatusService integrationStatus, ILoggerFactory loggerFactory) =>
        {
            using var gitTelemetry = AgentStudio.Git.GitProcessTelemetry.BeginRequest("tasks/detail/git",
                loggerFactory.CreateLogger("TaskGitResource"), includeNested: true);
            var lookup = Resolve(jobId, project, generation, context, projects, index);
            if (lookup.Error is not null) return lookup.Error;
            var core = lookup.Core!;
            var key = core.TaskKey;
            var resident = index.GetDetailFacts(core.Id, core.WatchPath).Info;
            var task = ResidentOrStub(resident, core);
            var snapshot = snapshots.ReadCacheOnly([task]);
            var freshness = snapshots.ReadFreshness([task]);
            var integration = IntegrationOf(snapshot, task, ReferenceEquals(task, resident), integrationStatus, projectSettings);
            var data = new TaskGitResource(
                snapshot.Merge.GetValueOrDefault(key), integration,
                snapshot.Publish.GetValueOrDefault(key), snapshot.TestRuns.GetValueOrDefault(key),
                core.Commit, core.Commits, resident?.Provenance);
            var state = freshness.GitStateAt is null ? "unavailable" : freshness.Stale ? "stale" : "ready";
            var reason = state == "unavailable" ? "git-snapshot-pending" :
                state == "stale" ? freshness.Restored ? "git-snapshot-restored" : "git-snapshot-refreshing" : null;
            return Reply(context, core, lookup.ProjectId!, runtime, "git", state, data, reason, freshness.GitStateAt?.UtcDateTime);
        });

        group.MapGet("/{jobId}/details/usage", async (string jobId, string? project, long? generation,
            HttpContext context, ProjectRegistry projects, TaskIndexCache index,
            ITaskCoreRuntime runtime, TaskScannerService scanner, TaskTokenUsageCache tokens) =>
        {
            var lookup = Resolve(jobId, project, generation, context, projects, index);
            if (lookup.Error is not null) return lookup.Error;
            var core = lookup.Core!;
            var summary = await tokens.GetAsync(core.ProjectName, core.WatchPath, core.Id, context.RequestAborted);
            var data = new TaskUsageResource(summary, core.LastUsage,
                scanner.ReadContextUsage(core.FolderPath));
            return Reply(context, core, lookup.ProjectId!, runtime, "usage", "ready", data, null,
                Modified(Path.Combine(core.FolderPath, "task.json")));
        });

        group.MapGet("/{jobId}/details/review", (string jobId, string? project, long? generation,
            bool? evidence,
            HttpContext context, ProjectRegistry projects, TaskIndexCache index,
            ITaskCoreRuntime runtime, TaskListGitProjectionCache snapshots, ReviewProjectionService reviews,
            AttemptAuthorityService attemptAuthority) =>
        {
            var lookup = Resolve(jobId, project, generation, context, projects, index);
            if (lookup.Error is not null) return lookup.Error;
            var core = lookup.Core!;
            // AGT-3845: the projection is signed per task (AGT-3704), so a
            // key-only stub never matched it and every card read null. Read
            // the resident task the same way GET /api/tasks/{id} does.
            var resident = index.GetDetailFacts(core.Id, core.WatchPath).Info;
            var task = resident is not null && resident.TaskKey == core.TaskKey
                ? resident : new TaskInfo { TaskKey = core.TaskKey, WatchPath = core.WatchPath };
            var read = snapshots.ReadTask(task);
            var projection = ReviewProjectionOf(read, ReferenceEquals(task, resident) ? task : null, reviews);
            var state = read.State switch
            {
                "warming" => "warming",
                "unavailable" => "unavailable",
                // Ready only once the published projection carries every report.
                "ready" when !ReviewProjectionPending(core.FolderPath, read.Data?.ReviewProjection)
                    && !(ReferenceEquals(task, resident) && ReviewEvidencePending(task, attemptAuthority))
                    => "ready",
                _ => "stale",
            };
            var data = new TaskReviewResource(projection,
                evidence == true ? ReviewEvidenceLog.ReadLatestPerId(core.FolderPath) : null);
            return Reply(context, core, lookup.ProjectId!, runtime, "review", state, data,
                state == "ready" ? null : "review-projection-pending", read.ComputedAt?.UtcDateTime);
        });

        group.MapGet("/{jobId}/details/documents", (string jobId, string? project, long? generation,
            string? name, HttpContext context, ProjectRegistry projects, TaskIndexCache index,
            ITaskCoreRuntime runtime, TaskScannerService scanner) =>
        {
            if (name is not ("prompt" or "status")) return Results.BadRequest(new { error = "name must be prompt or status" });
            var lookup = Resolve(jobId, project, generation, context, projects, index);
            if (lookup.Error is not null) return lookup.Error;
            var core = lookup.Core!;
            var path = Path.Combine(core.FolderPath, name + ".md");
            string? markdown;
            try { markdown = File.Exists(path) ? File.ReadAllText(path) : null; }
            catch (IOException) { return Reply(context, core, lookup.ProjectId!, runtime, "documents", "unavailable",
                new TaskDocumentResource(name, null, null), "document-read-failed", null); }
            catch (UnauthorizedAccessException) { return Reply(context, core, lookup.ProjectId!, runtime, "documents", "unavailable",
                new TaskDocumentResource(name, null, null), "document-access-denied", null); }
            var summary = name == "status" ? scanner.ResolveSummaryState(core.TaskKey, markdown) : null;
            var assessment = name == "status" ? SummaryAssessmentStore.ReadFor(core.FolderPath, markdown) : null;
            return Reply(context, core, lookup.ProjectId!, runtime, "documents", "ready",
                new TaskDocumentResource(name, markdown, summary) { Assessment = assessment }, null, Modified(path));
        });

        group.MapGet("/{jobId}/details/history", (string jobId, string? project, long? generation,
            HttpContext context, ProjectRegistry projects, TaskIndexCache index, ITaskCoreRuntime runtime) =>
        {
            var lookup = Resolve(jobId, project, generation, context, projects, index);
            if (lookup.Error is not null) return lookup.Error;
            var core = lookup.Core!;
            var data = new TaskHistoryResource(
                TaskScannerService.ReadPromptHistory(core.FolderPath),
                TitleHistoryLog.Read(core.FolderPath),
                TaskScannerService.BuildLog(core.FolderPath));
            return Reply(context, core, lookup.ProjectId!, runtime, "history", "ready", data, null,
                Directory.Exists(core.FolderPath) ? Directory.GetLastWriteTimeUtc(core.FolderPath) : null);
        });

        // AGT-5864: where the change is, how it got there and with which deploy it goes live.
        group.MapGet("/{jobId}/details/delivery", (string jobId, string? project, long? generation,
            HttpContext context, ProjectRegistry projects, TaskIndexCache index, ITaskCoreRuntime runtime,
            TaskListGitProjectionCache snapshots, ProjectSettingsService projectSettings,
            TaskIntegrationStatusService integrationStatus, CardDeliveryReader deliveries) =>
        {
            var lookup = Resolve(jobId, project, generation, context, projects, index);
            if (lookup.Error is not null) return lookup.Error;
            var core = lookup.Core!;
            if (index.GetDetailFacts(core.Id, core.WatchPath).Info is not { } task || task.TaskKey != core.TaskKey)
                return Results.NotFound();
            var integration = IntegrationOf(snapshots.ReadCacheOnly([task]), task, resident: true, integrationStatus, projectSettings);
            return Reply(context, core, lookup.ProjectId!, runtime, "delivery", "ready",
                deliveries.Read(task, lookup.ProjectId!, integration), null, null);
        });

        // AGT-5868: what the card needed, what builds on it, who brought it and who changed the same files.
        group.MapGet("/{jobId}/details/connections", (string jobId, string? project, long? generation,
            HttpContext context, ProjectRegistry projects, TaskIndexCache index, ITaskCoreRuntime runtime,
            TaskListGitProjectionCache snapshots, ProjectSettingsService projectSettings,
            TaskIntegrationStatusService integrationStatus, CardConnectionsReader connections) =>
        {
            var lookup = Resolve(jobId, project, generation, context, projects, index);
            if (lookup.Error is not null) return lookup.Error;
            var core = lookup.Core!;
            var facts = index.GetDetailFacts(core.Id, core.WatchPath);
            if (facts.Info is not { } task || task.TaskKey != core.TaskKey) return Results.NotFound();
            var integration = IntegrationOf(snapshots.ReadCacheOnly([task]), task, resident: true, integrationStatus, projectSettings);
            return Reply(context, core, lookup.ProjectId!, runtime, "connections", "ready",
                connections.Read(task, integration, facts.References,
                    card => ProjectAccessAuthorization.ShowsProject(context, card.ProjectName, projects)), null, null);
        });

        // AGT-5262: the Developer skill receipts of every attempt, read from the card's results.
        group.MapGet("/{jobId}/details/skills", (string jobId, string? project, long? generation,
            HttpContext context, ProjectRegistry projects, TaskIndexCache index, ITaskCoreRuntime runtime) =>
        {
            var lookup = Resolve(jobId, project, generation, context, projects, index);
            if (lookup.Error is not null) return lookup.Error;
            var core = lookup.Core!;
            var data = TaskSkillReceiptReader.Read(core.FolderPath);
            return Reply(context, core, lookup.ProjectId!, runtime, "skills", "ready", data, null,
                data.Receipts.Count == 0 ? null : data.Receipts.Max(receipt => receipt.WrittenUtc));
        });
    }

    // AGT-3704: the projection is signed per task, so only the resident
    // task facts match it. A key-only stub never matched and dropped
    // every Git fact, which read as integration null on every card.
    private static TaskInfo ResidentOrStub(TaskInfo? resident, TaskCoreRecord core)
        => resident is not null && resident.TaskKey == core.TaskKey
            ? resident : new TaskInfo { TaskKey = core.TaskKey, WatchPath = core.WatchPath };

    // Same contract fallback as the full detail read (AGT-3621): a
    // code-free card is not-applicable before its first Git fact.
    internal static TaskIntegrationStatus? IntegrationOf(TaskListGitProjection snapshot, TaskInfo task, bool resident,
        TaskIntegrationStatusService integrationStatus, ProjectSettingsService projectSettings)
    {
        var integration = snapshot.Integration.GetValueOrDefault(task.TaskKey);
        return !resident ? integration : TaskEndpointHelpers.WithContractIntegration(
            new[] { task with { Integration = integration } }
                .WithRecordedIntegrationFailure(integrationStatus).Single(),
            projectSettings.Get(task.ProjectName).IntegrationBranch).Integration;
    }

    /// <summary>
    /// The card's review projection: the published one, or, while it is
    /// withheld (a lane move changed the card's Git signature) or misses a
    /// grade report written after it, the same view read from the card's files
    /// (AGT-3845). Review facts need no Git, so they never wait for the next
    /// index run. Read directly, not from the watcher-driven memo, which may
    /// not have seen the newest report yet.
    /// </summary>
    internal static ReviewProjectionView? ReviewProjectionOf(TaskGitSnapshot read, TaskInfo? resident,
        ReviewProjectionService reviews)
    {
        var published = read.Data?.ReviewProjection;
        if (resident is null || string.IsNullOrWhiteSpace(resident.FolderPath)) return published;
        if (published is not null && !ReviewProjectionPending(resident.FolderPath, published))
            return published;
        return reviews.Read(resident);
    }

    /// <summary>
    /// True while the card's current Remote Review attempt is settled but its
    /// grade report is not written yet (AGT-3845). The settlement moves the
    /// card first; the evidence projection writes the report right after.
    /// A journal that needs repair, or a report already on disk, is not pending.
    /// </summary>
    internal static bool ReviewEvidencePending(TaskInfo task, AttemptAuthorityService authority)
        => !string.IsNullOrWhiteSpace(task.FolderPath) && ReviewEvidencePending(task.FolderPath,
            authority.GetTaskProjection(task.Key ?? task.Id).CurrentReviewAttempt?.AttemptId);

    internal static bool ReviewEvidencePending(string folder, string? currentReviewAttemptId)
    {
        if (string.IsNullOrWhiteSpace(currentReviewAttemptId)) return false;
        if (File.Exists(Path.Combine(folder, RemoteReviewReportEvidence.EvidenceFileName(currentReviewAttemptId))))
            return false;
        var journal = RemoteReviewSettlementJournal.Read(folder, currentReviewAttemptId);
        return journal.Status == RemoteReviewSettlementReadStatus.Ready
            && journal.Entry is { EvidenceComplete: false, RepairReason: null };
    }

    /// <summary>
    /// True when the task folder holds a Remote Review grade report that the
    /// projection does not carry (AGT-3845): the projection is missing, or it
    /// was computed before the report landed. Decided by content, not by file
    /// time, since a report can land while an index run is in flight. A report
    /// the reader cannot parse never shows in a projection, so it never counts.
    /// </summary>
    internal static bool ReviewProjectionPending(string folder, ReviewProjectionView? projection)
    {
        var reports = TaskScopedTestEvidenceReader.ReadRemoteReviewAttempts(new TaskInfo { FolderPath = folder });
        if (reports.Count == 0) return false;
        var projected = projection?.Attempts
            .Where(attempt => attempt.Plane == ReviewPlane.Remote)
            .Select(attempt => attempt.ReportRef)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        return reports.Any(report => !projected.Contains(report.ReportRef));
    }

    private static (TaskCoreRecord? Core, string? ProjectId, IResult? Error) Resolve(string jobId, string? project,
        long? generation, HttpContext context, ProjectRegistry projects, TaskIndexCache index)
    {
        if (string.IsNullOrWhiteSpace(project)) return (null, null, Results.BadRequest(new { error = "project is required" }));
        var record = projects.FindByIdOrDisplayName(project) ?? projects.FindByShortCode(project);
        if (record is null) return (null, null, Results.NotFound());
        if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
            && !ProjectAccessAuthorization.Allows(human.User, record.Id, projects))
            return (null, null, Results.StatusCode(StatusCodes.Status403Forbidden));
        var lookup = index.GetCore(jobId, record.StorageLocation);
        var core = lookup.Record;
        // A re-hydrating index cannot tell a missing task from one it has not
        // placed yet; answer like the core route so clients retry, not revoke.
        if (core is null)
            return (null, null, lookup.Warming
                ? Results.Json(new { state = "warming", reason = "task-index-warming" }, statusCode: StatusCodes.Status202Accepted)
                : Results.NotFound());
        if (generation is not null && generation != core.Version)
            return (null, null, Results.Conflict(new { state = "stale", reason = "core-generation-changed" }));
        return (core, record.Id, null);
    }

    private static IResult Reply<T>(HttpContext context, TaskCoreRecord core, string projectId,
        ITaskCoreRuntime runtime, string resource, string state, T data, string? reason, DateTime? computedAt)
    {
        var attemptId = runtime.Read(core).AttemptId;
        // Serialized once, with the host's shared HTTP options: the same bytes
        // are hashed into `version` and embedded as the wire `data`.
        var json = context.RequestServices.GetRequiredService<IOptions<HttpJsonOptions>>().Value.SerializerOptions;
        var content = JsonSerializer.SerializeToUtf8Bytes(data, json);
        var version = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        var etag = $"\"{resource}-{state}-{reason}-{version}-{core.Version:x}-{attemptId}\"";
        context.Response.Headers.ETag = etag;
        context.Response.Headers.CacheControl = "private, no-cache";
        if (context.Request.Headers.IfNoneMatch.Any(value => value == etag))
            return Results.StatusCode(StatusCodes.Status304NotModified);
        return Results.Ok(new TaskDetailResource(core.Id, core.TaskKey,
            projectId, attemptId, core.Version,
            resource, version, computedAt, state, new PreSerializedJson(content), reason));
    }

    /// <summary>
    /// The full execution location (branch, worktree, trust reason, activity
    /// stamp) that the board card leaves out. Same resident reads as the
    /// board overlay; no scan, Git or disk access.
    /// </summary>
    private static TaskExecutionLocation ExecutionLocation(TaskInfo task, CliRouter router, TaskRunnerService runners)
    {
        var progress = task.State == TaskStates.Progress;
        var execution = progress ? router.Get(task.CliType).GetExecution(task.TaskKey) : null;
        var activity = progress
            ? TaskRunActivityClassifier.Classify(runners.GetRunActivityForJob(task.Id, task.ProjectName), execution, outcomeIssue: null)
            : null;
        return runners.ResolveExecutionLocation(task, execution, activity);
    }

    private static DateTime? Modified(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
}

/// <summary>
/// Reply envelope. `CoreVersion` is a decimal string on the wire, as on the
/// core route. `Data` is one of the resource records below, already serialized.
/// </summary>
public sealed record TaskDetailResource(string Id, string TaskKey, string ProjectId,
    string? AttemptId,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    long CoreVersion, string Resource, string Version,
    DateTime? ComputedAt, string State, PreSerializedJson Data, string? Reason);

/// <summary>UTF-8 JSON written verbatim, so a hashed payload is not serialized twice.</summary>
[JsonConverter(typeof(PreSerializedJsonConverter))]
public readonly record struct PreSerializedJson(byte[] Utf8);

internal sealed class PreSerializedJsonConverter : JsonConverter<PreSerializedJson>
{
    public override PreSerializedJson Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return new PreSerializedJson(JsonSerializer.SerializeToUtf8Bytes(document.RootElement));
    }

    public override void Write(Utf8JsonWriter writer, PreSerializedJson value, JsonSerializerOptions options) =>
        writer.WriteRawValue(value.Utf8, skipInputValidation: true);
}
public sealed record TaskGitResource(TaskMergeSignal? MergeSignal,
    TaskIntegrationStatus? Integration, TaskPublishSignal? PublishSignal,
    TaskTestRunEvidence? TestEvidence, TaskCommitInfo? Commit,
    IReadOnlyList<TaskCommitInfo> Commits, TaskProvenance? Provenance);
public sealed record TaskUsageResource(TaskTokenSummary? TokenSummary,
    SessionUsage? LastUsage, ContextUsageSnapshot? ContextUsage);
public sealed record TaskReviewResource(ReviewProjectionView? ReviewProjection,
    IReadOnlyList<ReviewEvidenceEntry>? Evidence);
public sealed record TaskDocumentResource(string Name, string? Markdown, TaskSummaryState? SummaryState)
{
    /// <summary>Closing Result assessment for the status document (AGT-3046); null for prompt or before one ran.</summary>
    public SummaryAssessment? Assessment { get; init; }
}
public sealed record TaskHistoryResource(IReadOnlyList<TaskPromptHistoryEntry> PromptHistory,
    IReadOnlyList<TaskTitleHistoryEntry> TitleHistory, IReadOnlyList<TaskLogEntry> Log);
public sealed record TaskOverviewResource(DecisionContent? Decision,
    PlanningSpawnSummary? PlanningSpawn, ConceptDossierSummary? ConceptDossier,
    OlderBriefDeliveryOffer? OlderBriefDelivery, IReadOnlyList<RelatedWikiPage> RelatedWikiPages,
    string CreationSource, TaskCompletionClaim? CompletionClaim, ParkedBlockerStatus? ParkedBlocker,
    NeedsInputStatus? NeedsInput, TaskReferences References, WaitsOnStatus? WaitsOn,
    AcceptanceAttemptGap? AcceptanceAttemptGap,
    TaskExecutionLocation? ExecutionLocation, PendingIntent? PendingIntent)
{
    public AgentStudio.Shared.TouchForecastV1? TouchForecast { get; init; }
    public string? WaitingReason { get; init; }
    /// <summary>AGT-5405: the reason line for a person who does not know the code; <c>parkedBlocker.reason</c> has the stored text.</summary>
    public string? PlainReason { get; init; }
    public TransitiveWaitersStatus? TransitiveWaiters { get; init; }
    /// <summary>AGT-4727: the card's brief check, with its findings.</summary>
    public BriefCheckRecord? BriefCheck { get; init; }
    /// <summary>AGT-5029: the operator mark "run alone in this project", or null.</summary>
    public ExclusiveMark? Exclusive { get; init; }
    /// <summary>AGT-5565: the quick mark with its target, or null.</summary>
    public QuickMark? Quick { get; init; }
    /// <summary>AGT-5422: the loss this card should reduce, or null.</summary>
    public TaskImprovement? Improvement { get; init; }
}
