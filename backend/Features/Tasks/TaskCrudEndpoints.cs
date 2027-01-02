using AgentStudio.DecisionRecords;
using System.Diagnostics;

using static AgentStudio.Tasks.TaskEndpointHelpers;
using AgentStudio.Prompts;
using AgentStudio.Host;
using StudioBoardWindow = AgentStudio.TaskServer.Contracts.StudioBoardWindow;
using TaskSummaryText = AgentStudio.TaskServer.Contracts.TaskSummaryText;
using MagazineDeliverableContract = AgentStudio.TaskServer.Contracts.MagazineDeliverableContract;
using MagazineDeliverableDeclaration = AgentStudio.TaskServer.Contracts.MagazineDeliverableDeclaration;
namespace AgentStudio.Tasks;

/// <summary>
/// Job CRUD + state transitions: list, detail, create, delete, move,
/// reorder, change-project, plus the "set one job field" PUTs (model,
/// cli-type, title). These are the routes that read or rewrite the
/// canonical <c>task.json</c> on disk.
/// </summary>
public static partial class TaskCrudEndpoints
{
    public static void MapTaskCrudEndpoints(this RouteGroupBuilder group)
    {
        var pricing = ((IEndpointRouteBuilder)group).ServiceProvider.GetRequiredService<ITokenPricing>();
        group.MapGet("/commit-owner/{sha}", (string sha, HttpContext context,
            TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            if (sha.Length is < 7 or > 64 || !sha.All(Uri.IsHexDigit))
                return Results.BadRequest(new { error = "A commit SHA is required" });
            var jobs = ProjectAccessAuthorization.FilterTasks(context, scanner.ScanAllJobsWithArchive(), projects);
            foreach (var job in jobs)
            foreach (var commit in job.Commits)
                if (commit.Sha is { Length: > 0 } commitSha
                    && (commitSha.StartsWith(sha, StringComparison.OrdinalIgnoreCase)
                        || sha.StartsWith(commitSha, StringComparison.OrdinalIgnoreCase)))
                    return Results.Ok(new { job = BoardCardSummary.AsJsonElement(job), commit });
            return Results.NotFound();
        });

        // AGT-2050: one lightweight read for every task reference on a rendered
        // document/chat turn. The scanner and merge reachability service are both
        // cached, and merge membership is calculated once for the whole requested
        // set, never once per key.
        group.MapPost("/reference-status", (TaskReferenceStatusRequest req,
            HttpContext context,
            TaskScannerService scanner,
            TaskListGitProjectionCache gitProjection,
            AgentStudio.Registry.ProjectRegistry projects,
            ILoggerFactory loggerFactory) =>
        {
            var started = Stopwatch.GetTimestamp();
            var requested = (req.Keys ?? [])
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(200)
                .ToArray();

            var registry = projects.List()
                .Where(project => context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal human
                                  || ProjectAccessAuthorization.Allows(human.User, project.Id, projects))
                .ToList();
            var knownCodes = registry
                .Where(p => !string.IsNullOrWhiteSpace(p.ShortCode))
                .ToDictionary(p => p.ShortCode, StringComparer.OrdinalIgnoreCase);
            var jobs = ProjectAccessAuthorization.FilterTasks(
                context, scanner.ScanAllJobsWithArchive(), projects).ToList();
            var byKey = jobs
                .Where(j => !string.IsNullOrWhiteSpace(j.Key))
                .GroupBy(j => j.Key!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var matched = requested.Where(byKey.ContainsKey).Select(k => byKey[k]).ToArray();
            var merges = gitProjection.ReadCacheOnly(matched).Merge;

            var items = requested.Select(key =>
            {
                var dash = key.LastIndexOf('-');
                var code = dash > 0 ? key[..dash] : "";
                if (!knownCodes.TryGetValue(code, out var project)) return null;
                if (!byKey.TryGetValue(key, out var job))
                    return TaskReferenceStatusItem.Ghost(key, project.Id, project.DisplayName, project.Color);

                merges.TryGetValue(job.TaskKey, out var merge);
                var grade = job.Tags
                    .FirstOrDefault(t => t.StartsWith("code-review:grade-", StringComparison.OrdinalIgnoreCase))?
                    .Split('-').LastOrDefault()?.ToUpperInvariant();
                return new TaskReferenceStatusItem(
                    key, true, job.TaskKey, job.Title, job.State,
                    project.Id, project.DisplayName, project.Color, merge, grade);
            }).Where(x => x is not null).ToArray();

            loggerFactory.CreateLogger("TaskReferenceStatus")
                .LogInformation("task-reference-status-batch requested={Requested} returned={Returned} elapsedMs={ElapsedMs}",
                    requested.Length, items.Length, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return Results.Ok(new TaskReferenceStatusResponse(items!));
        });

        group.MapGet("/", async (string? project, bool? includeFixtures, HttpContext ctx, TaskScannerService scanner, CliRouter router, TaskRunnerService runners, TaskListGitProjectionCache gitProjection, AgentStudio.Registry.ProjectRegistry projects, BoardCardProjector cards, BoardReadSignatureSource boardSignature, BoardReadConcurrencyGate boardReads, RestoredBoard restoredBoard, ILoggerFactory loggerFactory) =>
        {
            using var work = scanner.BeginIndexWork("board-list");
            using var gitTelemetry = GitProcessTelemetry.BeginRequest(
                "tasks/list",
                loggerFactory.CreateLogger("TaskListProjection"),
                includeNested: true);
            var projectRequested = !string.IsNullOrWhiteSpace(project);
            var projectWatchPath = ResolveWatchPath(projects, project, watchPath: null);
            if (projectRequested && string.IsNullOrWhiteSpace(projectWatchPath))
                return Results.NotFound(new { error = $"Unknown project '{project}'" });

            // AGT-3088: one published index generation serves the whole read,
            // including the runner status the validator folds; see /grouped.
            // S5: before the first publication the persisted board answers.
            TaskIndexPublication? publication;
            using (TaskSwitchTrace.Span("snapshot"))
            {
                if (!scanner.TryAcquireBoardRead(out publication))
                {
                    if (TaskQueryRequest.FromQuery(ctx.Request.Query) is not { IsActive: true }
                        && restoredBoard.List(ctx, ProjectVisible(ctx, projects),
                            projectRequested ? path => WatchPathComparison.PathsEqual(path, projectWatchPath) : null,
                            includeFixtures == true, "tasks/list" + (ctx.Request.QueryString.Value ?? string.Empty))
                            is { } restored)
                    {
                        scanner.NoteRestoredBoardServed();
                        return restored;
                    }
                    publication = await scanner.AcquireBoardReadAsync(BoardReadClientId(ctx), ctx.RequestAborted);
                }
            }
            using var pin = scanner.PinBoardRead(publication);
            ApplyBoardStateHeaders(ctx, publication);

            List<TaskInfo> raw;
            using (TaskSwitchTrace.Span("filter"))
            {
                raw = ProjectAccessAuthorization.FilterTasks(ctx, scanner.ScanAllJobs(), projects).ToList();
                if (projectRequested)
                    raw = raw.Where(job => WatchPathComparison.PathsEqual(job.WatchPath, projectWatchPath)).ToList();
                if (includeFixtures != true)
                {
                    TaskIndexWork.FilterRows(raw.Count);
                    raw = raw.Where(j => !j.Fixture).ToList();
                }
            }
            GitProjectionFreshness freshness;
            using (TaskSwitchTrace.Span("git-freshness"))
                freshness = gitProjection.ReadFreshness(raw);
            ApplyGitStateHeaders(ctx, freshness);

            // AGT-2703: everything above is a cache read over an already
            // scanned task set. Everything below - the token / verdict /
            // dependency / Git / live-status lookups, the per-card overlay and
            // the serialisation of the result - only runs once per signature;
            // concurrent and later readers of that signature share the body,
            // whose tag is derived from its bytes. The query string is part of
            // the variant because it selects both the filter and the response shape.
            var variant = ctx.Request.QueryString.Value ?? string.Empty;
            string signature;
            using (TaskSwitchTrace.Span("compose"))
                signature = BoardReadValidator.FormatETag(boardSignature.Compose(
                    "tasks/list",
                    variant,
                    raw,
                    freshness,
                    router,
                    runners));

            List<TaskInfo> BuildJobs() => cards.Project(raw);
            if (TaskQueryRequest.FromQuery(ctx.Request.Query) is { IsActive: true } query)
            {
                // A query answer is not cached, so it keeps the signature tag.
                if (BoardReadValidator.NotModified(ctx, signature) is { } queryNotModified) return queryNotModified;
                List<TaskInfo> jobs;
                using (TaskSwitchTrace.Span("body"))
                    jobs = BuildJobs();
                // The endpoint already resolved the path-free project handle and
                // scoped the source set. Do not compare a registry id/short code
                // with TaskInfo.ProjectName inside the analysis engine.
                query = query with { Project = [] };
                var response = TaskQueryEngine.Execute(jobs, query);
                // A rejected query is not a representation of the board, so it
                // must not be published under the board's validator.
                if (response.Error is { Length: > 0 })
                    return Results.BadRequest(new { error = response.Error });
                return BoardReadValidator.Ok(ctx, signature, response);
            }
            BoardReadBody body;
            using (TaskSwitchTrace.Span("body"))
                body = await boardReads.GetOrBuildAsync(signature, "tasks/list" + variant, () =>
                {
                    // The shared build may outlive this request; it pins its
                    // own generation rather than relying on the request scope.
                    using var buildPin = scanner.PinBoardRead(publication);
                    return BoardCardSummary.SerializeList(BuildJobs());
                }, ctx.RequestAborted);
            return BoardReadValidator.NotModified(ctx, body.ETag)
                ?? BoardReadValidator.Bytes(ctx, body.ETag, body.Bytes);
        });

        group.MapGet("/grouped", async (bool? includeFixtures, bool? includeLegacyReviewLane, bool? completedSummary, HttpContext context, TaskScannerService scanner, CliRouter router, TaskRunnerService runners, TaskListGitProjectionCache gitProjection, AgentStudio.Registry.ProjectRegistry projects, BoardCardProjector cards, BoardReadSignatureSource boardSignature, BoardReadConcurrencyGate boardReads, BoardSourceSettings boardSource, BoardShadowWorker boardShadow, TaskServerBoardSource taskServerBoard, RestoredBoard restoredBoard, ILoggerFactory loggerFactory) =>
        {
            StudioBoardWindow? window = null;
            HashSet<string>? requestedCards = null;
            var brief = false;
            if (context.Items.ContainsKey(StudioV1LegacyRouteAlias.OriginalPathItem))
            {
                var query = context.Request.Query;
                var expand = query["expand"].ToString();
                var full = query["full"].ToString();
                var references = query["card"];
                var view = query["view"].ToString();
                brief = view == "brief";
                var fullBoard = bool.TryParse(full, out var value) && value;
                if (!StudioBoardWindow.TryParse(expand, BoardCardSummary.SortedGroupedLanes.Select(lane => lane.Name), out var paging)
                    || (full.Length > 0 && !bool.TryParse(full, out _))
                    || references.Count > StudioBoardWindow.PageSize
                    || (references.Count > 0 && (fullBoard || expand.Length > 0))
                    || (view.Length > 0 && !brief)
                    || (brief && (fullBoard || expand.Length > 0 || references.Count > 0)))
                    return Results.BadRequest(new { error = "Invalid board paging parameters." });

                if (references.Count > 0)
                    requestedCards = references.OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
                else if (!fullBoard)
                    window = paging;
            }
            var viewVariant = requestedCards is not null
                ? "&cards=" + string.Join(',', requestedCards.Order(StringComparer.OrdinalIgnoreCase).Select(Uri.EscapeDataString))
                : window is not null ? "&window=" + window : "";
            if (brief) viewVariant += "&view=brief";

            using var work = scanner.BeginIndexWork("board-grouped");
            using var gitTelemetry = GitProcessTelemetry.BeginRequest(
                "tasks/grouped",
                loggerFactory.CreateLogger("TaskListProjection"),
                includeNested: true);

            // AGT-3088: the read takes one already published index generation
            // and pins it for board cards and runner status. Dependency targets
            // use the separately published core graph; the live-status strip
            // read, the generation folded into the tag - answers from that one
            // generation and none of them refreshes on this thread. A dirty
            // index starts a background refresh. A cold start answers from the
            // persisted board marked restored (S5) and waits for the first
            // publication only when no board was ever persisted.
            var legacyReviewLane = includeLegacyReviewLane != false;
            TaskIndexPublication? publication;
            using (TaskSwitchTrace.Span("snapshot"))
            {
                if (!scanner.TryAcquireBoardRead(out publication))
                {
                    if (restoredBoard.Grouped(context, ProjectVisible(context, projects), includeFixtures == true,
                            legacyReviewLane,
                            $"tasks/grouped?fixtures={includeFixtures == true}&legacyReviewLane={legacyReviewLane}&completedSummary={completedSummary == true}{viewVariant}",
                            completedSummary == true, window, requestedCards, brief)
                        is { } restored)
                    {
                        context.Response.Headers["X-Board-Source"] = BoardSourceSetting.Format(boardSource.Mode);
                        scanner.NoteRestoredBoardServed();
                        return restored;
                    }
                    publication = await scanner.AcquireBoardReadAsync(BoardReadClientId(context), context.RequestAborted);
                }
            }
            using var pin = scanner.PinBoardRead(publication);
            ApplyBoardStateHeaders(context, publication);

            // Board:Source (pipeline delivery target M1 and M2): the shadow
            // answers from the workspace and only asks the mirror worker for a
            // comparison; task-server takes lanes and card core from the Task
            // Server and enriches them from this pinned generation.
            var source = boardSource.Mode;
            IEnumerable<TaskInfo> boardTasks;
            var sourceVariant = "";
            if (source == BoardSourceMode.TaskServer)
            {
                TaskServerBoardAnswer answer;
                using (TaskSwitchTrace.Span("task-server"))
                    answer = await taskServerBoard.ReadAsync(publication, context.RequestAborted);
                boardTasks = answer.Tasks;
                sourceVariant = "&source=task-server&board=" + Uri.EscapeDataString(answer.Version);
                if (!answer.Synced || answer.Degraded.Count > 0)
                    context.Response.Headers["X-Board-Source-Degraded"] = answer.Degraded.Count > 0
                        ? string.Join(",", answer.Degraded)
                        : "mirror-behind";
            }
            else
            {
                boardTasks = scanner.ScanAllJobs();
                if (source == BoardSourceMode.TaskServerShadow) boardShadow.RequestComparison();
            }
            context.Response.Headers["X-Board-Source"] = BoardSourceSetting.Format(source);

            List<TaskInfo> raw;
            using (TaskSwitchTrace.Span("filter"))
            {
                raw = ProjectAccessAuthorization.FilterTasks(context, boardTasks, projects).ToList();
                if (includeFixtures != true) raw = raw.Where(j => !j.Fixture).ToList();
            }
            var scoped = raw;
            if (requestedCards is not null)
                raw = scoped.Where(job => requestedCards.Contains(BoardCardSummary.Reference(job).Identity)).ToList();
            GitProjectionFreshness gitFreshness;
            using (TaskSwitchTrace.Span("git-freshness"))
                gitFreshness = gitProjection.ReadFreshness(raw);
            ApplyGitStateHeaders(context, gitFreshness);

            var variant = GroupedVariant(includeFixtures == true, legacyReviewLane, completedSummary == true, sourceVariant, viewVariant);
            var body = await GroupedBodyAsync(scanner, publication, cards, boardSignature, boardReads,
                router, runners, raw, scoped, gitFreshness, variant, legacyReviewLane, completedSummary == true,
                window, brief, context.RequestAborted);
            // Git spawns of this read (acceptance of the board read model card:
            // zero per request on the board, measured per response).
            if (GitProcessTelemetry.CurrentTally() is { } tally)
                context.Response.Headers["X-Board-Git-Spawns"] = tally.Spawns.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return BoardReadValidator.NotModified(context, body.ETag)
                ?? BoardReadValidator.Bytes(context, body.ETag, body.Bytes);
        });

        // ASS-1727: dedicated paged read for the terminal 7-archive lane. The
        // board /grouped response keeps Archive empty (hundreds of terminal
        // cards would bloat every poll), so the Archive view lazy-loads through
        // here. Slim by construction: it reuses the slim-hydrated archive
        // partition the index cache already built from its single shared disk
        // walk (no per-request full scan) and projects only the fields an
        // archived card renders. Query: watchPath (optional project filter),
        // offset/limit (paging), search (case-insensitive title/key/id), and
        // includeFixtures (default false, mirroring the board endpoints).
        group.MapGet("/archive", (string? project, string? watchPath, int? offset, int? limit, string? search, bool? includeFixtures, HttpContext context,
            TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects, ILoggerFactory loggerFactory) =>
        {
            var projectRequested = !string.IsNullOrWhiteSpace(project);
            watchPath = ResolveWatchPath(projects, project, watchPath);
            // A project-scoped archive must never degrade to the workspace-wide
            // archive when a UI sends an unknown/stale handle. That leak made a
            // Token Economy tab display Agent Studio's 1,000+ archived cards.
            if (projectRequested && string.IsNullOrWhiteSpace(watchPath))
                return Results.NotFound(new { error = $"Unknown project '{project}'" });
            var logger = loggerFactory.CreateLogger("TaskArchiveEndpoint");
            var sw = Stopwatch.StartNew();
            var all = ProjectAccessAuthorization.FilterTasks(context, scanner.ScanArchivedJobs(), projects).ToList();
            IEnumerable<TaskInfo> archived = all;

            if (!string.IsNullOrWhiteSpace(watchPath))
                archived = archived.Where(j => WatchPathComparison.PathsEqual(j.WatchPath, watchPath));
            if (includeFixtures != true)
                archived = archived.Where(j => !j.Fixture);

            var term = search?.Trim();
            var hasSearch = !string.IsNullOrWhiteSpace(term);
            if (!string.IsNullOrWhiteSpace(term))
            {
                archived = archived.Where(j =>
                    j.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || (j.Key?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                    || j.Id.Contains(term, StringComparison.OrdinalIgnoreCase));
            }

            // Newest-archived first. A terminal card has no live freshness
            // signal, so EnteredLaneAt (when it entered 7-archive) is the
            // natural ordering, with LastActivity as a stable tiebreaker.
            var ordered = archived
                .OrderByDescending(j => j.EnteredLaneAt)
                .ThenByDescending(j => j.LastActivity)
                .ToList();

            var total = ordered.Count;
            var off = Math.Max(0, offset ?? 0);
            var lim = Math.Clamp(limit ?? 50, 1, 200);
            var items = ordered.Skip(off).Take(lim).Select(ArchivedTaskInfo.From).ToList();

            sw.Stop();
            // A typed Archive filter is a user-visible query path, so it gets
            // its own stable event. Without this a "the filter found nothing"
            // report is undiagnosable from the api log - you can't tell an
            // empty archive from a term that simply matched no card. Logging
            // matched-vs-scanned makes both cases obvious post-hoc.
            if (hasSearch)
            {
                logger.LogInformation(
                    "task-archive-search term={SearchTerm} matched={Matched} of {ArchivedScanned} archived (watchPath={HasWatchPath})",
                    term, total, all.Count, !string.IsNullOrWhiteSpace(watchPath));
            }
            logger.LogInformation(
                "GET /api/tasks/archive returned {Returned}/{Total} archived tasks (offset={Offset}, limit={Limit}, search={HasSearch}) in {ElapsedMs}ms",
                items.Count, total, off, lim, hasSearch, sw.ElapsedMilliseconds);

            return Results.Ok(new ArchivedTasksResponse
            {
                Items = items,
                Total = total,
                Offset = off,
                Limit = lim,
            });
        });

        group.MapGet("/{jobId}", async (string jobId, HttpContext context, TaskScannerService scanner, TaskIndexCache index, AgentStudio.Dispatch.DispatchStore dispatch, AgentStudio.Registry.ProjectRegistry projects, CliRouter router, TaskRunnerService runners, AttemptAuthorityService attemptAuthority, TaskTokenUsageCache tokenCache, IConfiguration configuration, TaskListGitProjectionCache gitProjection, TaskLiveStatusProjection liveStatus, ProjectSettingsService projectSettings, BetterCandidateService betterCandidates, AgentStudio.Operator.OperatorCoordinationStore attention, AgentStudio.Review.ReviewProjectionService reviews, TaskIntegrationStatusService integrationStatus, ILoggerFactory loggerFactory) =>
        {
            using var gitTelemetry = GitProcessTelemetry.BeginRequest("tasks/detail",
                loggerFactory.CreateLogger("TaskDetail"), includeNested: true);
            var project = AddressedTaskProject(context);
            var watchPath = project?.WatchPath;
            var facts = await index.GetDetailFactsAsync(jobId, watchPath, context.RequestAborted);
            if (project is not null && facts.Info is { } addressedCard
                && !WatchPathComparison.PathsEqual(addressedCard.WatchPath, watchPath))
                return Results.NotFound();
            if (facts.Info is null)
            {
                if (facts.Warming)
                {
                    context.Response.Headers["X-Task-Detail-Freshness"] = "warming";
                    return Results.Accepted(value: new { state = "warming", reason = "task-index-warming" });
                }
                return Results.NotFound();
            }
            if (project is null && !ProjectAccessAuthorization.AllowsTasks(context, [facts.Info.ProjectName], IamPermissions.ProjectRead, projects))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            context.Response.Headers["X-Task-Detail-Freshness"] = facts.Stale ? "stale" : "ready";
            var detail = scanner.GetJobDetailFromInfo(facts.Info) with
            { TouchForecast = dispatch.Read(facts.Info.ProjectName, facts.Info.TaskKey) };
            // Detail and the Git resource consume the same completed repository
            // snapshot. A stale result for an older task attempt is withheld.
            var gitRead = TaskSwitchTrace.Run("index.lookup", () => gitProjection.ReadTask(detail.Info));
            var gitFacts = gitRead.Data;
            // AGT-3845: a lane move withholds the card's Git facts until the
            // next index run; its review facts come from files and stay.
            var reviewProjection = TaskDetailResources.ReviewProjectionOf(gitRead, detail.Info, reviews);
            if (gitFacts?.ReconstructedCommits is { } commits)
                detail = detail with { Info = detail.Info with { Commits = commits.ToList() } };
            // The ledger fold runs only in the usage resource or a background
            // warm. Legacy detail consumers retain the last cached summary.
            var tokenSummary = tokenCache.GetCached(detail.Info, out var tokenReady);
            context.Response.Headers["X-Task-Token-Freshness"] = tokenReady ? "ready" : "warming";
            IReadOnlyDictionary<string, TaskTokenSummary>? tokenLookup = tokenSummary is null
                ? null : new Dictionary<string, TaskTokenSummary> { [detail.Info.TaskKey] = tokenSummary };
            var verdictLookup = TaskSwitchTrace.Run("runtime", () => BuildOrchestratorVerdictLookup(new[] { detail.Info }, configuration));
            var needsDependencyProjection = detail.Info.References.DependsOn.Count > 0
                || detail.Info.State is TaskStates.HumanReview or TaskStates.Escalated or TaskStates.CodeNotComplete
                || detail.Info.ParkedBlocker is not null;
            var eligibleWaiters = needsDependencyProjection
                ? ProjectAccessAuthorization.FilterTasks(context, index.GetResidentTasks(), projects)
                    .Where(job => !job.Fixture)
                : Enumerable.Empty<TaskInfo>();
            var dependencyLookups = TaskSwitchTrace.Run("dependencies", () => BuildDependencyGraphLookups(
                new[] { detail.Info }, scanner, eligibleWaiters, attemptAuthority, gitProjection, projectSettings));
            var withRuntime = WithRuntime(pricing, detail, router, runners, tokenLookup, verdictLookup, dependencyLookups.WaitsOn, dependencyLookups.TransitiveWaiters);
            withRuntime = TaskSwitchTrace.Run("runtime", () => withRuntime with
            {
                Info = betterCandidates.Attach(withRuntime.Info, projectSettings.Get(withRuntime.Info.ProjectName)),
            });
            var liveLookup = TaskSwitchTrace.Run("runtime", () => liveStatus.BuildLookup(
                new[] { withRuntime.Info }, publishedRunnerStatus: true));
            if (liveLookup.TryGetValue(withRuntime.Info.TaskKey, out var currentLiveStatus))
                withRuntime = withRuntime with { Info = withRuntime.Info with { LiveStatus = currentLiveStatus } };
            withRuntime = withRuntime with { Info = CardWaitingReason.Attach(withRuntime.Info) };
            if (gitFacts is not null)
                withRuntime = withRuntime with { Info = withRuntime.Info with
                {
                    MergeSignal = gitFacts.Merge,
                    Integration = gitFacts.Integration,
                    PublishSignal = gitFacts.Publish,
                    TestEvidence = gitFacts.TestEvidence,
                } };
            withRuntime = withRuntime with { Info = withRuntime.Info with
            {
                ReviewProjection = reviewProjection ?? withRuntime.Info.ReviewProjection,
                ReviewEvidencePending = TaskDetailResources.ReviewEvidencePending(detail.Info, attemptAuthority),
                DesignDecisions = detail.Info.State == TaskStates.HumanReview
                    ? context.RequestServices.GetService<AgentStudio.Review.DesignReviewDecisions>()?.ForDelivery(detail.Info, attemptAuthority)
                    : null,
            } };
            withRuntime = withRuntime with { Info = WithContractIntegration(
                new[] { withRuntime.Info }.WithRecordedIntegrationFailure(integrationStatus).Single(),
                projectSettings.Get(withRuntime.Info.ProjectName).IntegrationBranch) };
            if (AcceptanceAttemptLineagePolicy.ReadGap(withRuntime.Info, attemptAuthority) is { } attemptGap)
                withRuntime = withRuntime with { Info = withRuntime.Info with { AcceptanceAttemptGap = attemptGap } };
            context.Response.Headers.ETag = AgentStudio.Operator.OperatorCoordinationStore.Revision(withRuntime.Info.FolderPath);
            withRuntime = withRuntime with { Info = withRuntime.Info with
            {
                AttentionHolder = attention.Current(withRuntime.Info.TaskKey)?.Holder,
            } };
            return Results.Ok(withRuntime);
        }).WithTaskProjectAddress(IamPermissions.ProjectRead);

        // Promote a finished planning task to a pre-filled coding task. Returns
        // a fully-populated draft (title + prompt body from the report's
        // `## Proposed task prompt` section, copyable image references,
        // mode=coding, state=1-preparation) that the frontend feeds into the
        // existing create-task modal. The modal stays the single source of
        // truth for create UX; this endpoint only reads. See
        // docs/concepts/planning-research-task-kinds-2026-05.md.
        group.MapGet("/{jobId}/promote-to-coding", (string jobId, string? project, string? watchPath, TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info is null) return Results.NotFound();
            if (TaskModes.Normalize(info.Mode) != TaskModes.Planning)
                return Results.BadRequest(new { error = "Only planning tasks can be promoted to a coding task." });

            var plan = scanner.BuildPromoteToCodingPlan(jobId, watchPath);
            if (plan is null) return Results.NotFound();

            var watchPathQuery = string.IsNullOrEmpty(plan.WatchPath)
                ? ""
                : $"?watchPath={Uri.EscapeDataString(plan.WatchPath)}";
            var attachments = plan.Attachments
                .Select(a => a with
                {
                    Url = $"/api/tasks/{Uri.EscapeDataString(jobId)}/{a.Source}/{Uri.EscapeDataString(a.FileName)}{watchPathQuery}"
                })
                .ToList();

            return Results.Ok(plan with { Attachments = attachments });
        });

        // Concept promotion is an explicit operator action after sight review.
        // It reads only validated implementation proposals from the published
        // Dossier and creates coding cards in preparation. It never moves the
        // concept card: accepting the concept is the separate Human review to
        // Accepted move, so a refused acceptance can never hide created cards
        // behind an error status (AGT-3701).
        group.MapGet("/{jobId}/promote-concept", (string jobId, string? project, string? watchPath,
            TaskScannerService scanner,
            AgentStudio.Registry.ProjectRegistry projects,
            AgentStudio.Concept.ConceptPromotionService promotion) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info is null) return Results.NotFound();
            if (!TaskModes.IsConcept(info.Mode))
                return Results.BadRequest(new { error = "Only concept tasks have implementation-card proposals." });

            var read = scanner.ReadPromoteConceptPlan(info.Id, info.WatchPath);
            return read.Plan is not { } plan
                ? Results.Conflict(new { error = read.Refusal, code = read.RefusalCode })
                : Results.Ok(promotion.WithPromotedSlices(info, plan) with
                {
                    Recovery = AgentStudio.Concept.ConceptPromotionRecoveryStore.Read(info.FolderPath) is null
                        ? null : promotion.GetRecovery(info),
                });
        });

        group.MapPost("/{jobId}/promote-concept", (
            string jobId,
            string? project,
            string? watchPath,
            PromoteConceptRequest request,
            TaskScannerService scanner,
            AgentStudio.Registry.ProjectRegistry projects,
            AgentStudio.Concept.ConceptPromotionService promotion) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info is null) return Results.NotFound();
            if (!TaskModes.IsConcept(info.Mode))
                return Results.BadRequest(new { error = "Only concept tasks can be promoted." });
            if (info.State is not (TaskStates.HumanReview or TaskStates.Completed))
                return Results.Conflict(new { error = "Complete sight review before promoting implementation cards." });

            var read = scanner.ReadPromoteConceptPlan(info.Id, info.WatchPath);
            if (read.Plan is not { } plan)
                return Results.Conflict(new { error = read.Refusal, code = read.RefusalCode });
            if (plan.Items.Count == 0)
                return Results.Conflict(new
                {
                    error = $"The concept Dossier of {info.Key ?? info.Id} proposes no validated implementation cards.",
                    code = ConceptPromotionRefusals.NoProposals,
                });

            try
            {
                return Results.Ok(promotion.Promote(info, plan, request));
            }
            catch (ArgumentOutOfRangeException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                return Results.Conflict(new
                {
                    error = "concept-promotion-incomplete",
                    message = ex.Message,
                    recovery = promotion.GetRecovery(info),
                });
            }
        });

        // AGT-2069 — declare (or clear) "bewusst keine Umsetzung" (deliberately
        // no follow-up) for a planning task. This is the escape hatch that lets a
        // planning task satisfy the spawn-contract completion gate without
        // producing follow-up cards, by an explicit operator call rather than a
        // silent slip past the AGT-1915 trap. Writes the app-owned
        // .metadata/planning-closure.json sidecar (never task.json) and returns
        // the recomputed spawn summary so the UI updates without a re-fetch.
        group.MapPost("/{jobId}/planning-closure", (string jobId, string? project, string? watchPath,
            SetPlanningClosureRequest req,
            TaskScannerService scanner,
            AgentStudio.Registry.ProjectRegistry projects,
            ILoggerFactory loggerFactory) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info is null) return Results.NotFound();
            if (!PlanningCompletionGate.Applies(info.Mode))
                return Results.BadRequest(new { error = "Only planning tasks carry a follow-up declaration." });
            if (string.IsNullOrWhiteSpace(info.FolderPath))
                return Results.BadRequest(new { error = "Task folder is unavailable." });

            var logger = loggerFactory.CreateLogger("PlanningClosure");
            var ok = PlanningClosureStore.Write(
                info.FolderPath, req?.Declared ?? false, req?.Reason, req?.DeclaredBy, logger);
            if (!ok)
                return Results.Json(new { error = "Failed to persist the planning declaration." },
                    statusCode: StatusCodes.Status500InternalServerError);

            logger.LogInformation(
                "planning-closure {Action} for {Project}/{Key} (declared={Declared})",
                (req?.Declared ?? false) ? "declared" : "cleared",
                info.ProjectName, info.Key ?? info.Id, req?.Declared ?? false);

            return Results.Ok(BuildPlanningSpawnSummary(info) ?? new PlanningSpawnSummary());
        });

        // Interim dossier correction surface for concept cards. The path is
        // written into both task result documents because those files are the
        // only reference carrier until references.workbenches lands. A
        // deliberate no-dossier outcome is kept in a small app-owned sidecar.
        group.MapPost("/{jobId}/concept-dossier", (string jobId, string? project, string? watchPath,
            SetConceptDossierRequest req,
            TaskScannerService scanner,
            TaskMutationService mutations,
            AgentStudio.Registry.ProjectRegistry projects,
            ILoggerFactory loggerFactory) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info is null) return Results.NotFound();
            if (!TaskModes.IsConcept(info.Mode))
                return Results.BadRequest(new { error = "Only concept tasks carry a dossier decision." });

            var logger = loggerFactory.CreateLogger("ConceptDossier");
            if (req.NoDossierNeeded)
            {
                if (!string.IsNullOrWhiteSpace(req.Path))
                    return Results.BadRequest(new { error = "Choose either a dossier path or no dossier needed." });
                if (string.IsNullOrWhiteSpace(req.Reason))
                    return Results.BadRequest(new { error = "Explain why no dossier is needed." });
                if (!ConceptDossierClosureStore.Write(info.FolderPath, req.Reason, logger))
                {
                    return Results.Json(
                        new { error = "Failed to persist the no-dossier explanation." },
                        statusCode: StatusCodes.Status500InternalServerError);
                }
                if (!mutations.SetJobDossier(info.Id, null, info.WatchPath))
                    return Results.Problem("Failed to clear the Dossier link.");
            }
            else
            {
                var path = ConceptDossierContract.NormalizePath(req.Path);
                if (!ConceptDossierContract.IsDossierPath(path))
                    return Results.BadRequest(new { error = "Use a repository-relative docs/.../index.html dossier path." });

                var context = ResolveProjectContext(projects, scanner, info);
                var repositoryRoot = context?.Entry.RepositoryPath;
                if (string.IsNullOrWhiteSpace(repositoryRoot)) repositoryRoot = context?.Entry.RootPath;
                if (string.IsNullOrWhiteSpace(repositoryRoot))
                    return Results.BadRequest(new { error = "The project repository is unavailable." });

                var root = Path.GetFullPath(repositoryRoot).TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
                var dossierFile = Path.GetFullPath(Path.Combine(
                    root,
                    path!.Replace('/', Path.DirectorySeparatorChar)));
                var pathComparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (!dossierFile.StartsWith(root + Path.DirectorySeparatorChar, pathComparison)
                    || !File.Exists(dossierFile))
                {
                    return Results.BadRequest(new { error = $"Dossier file does not exist in the project repository: {path}" });
                }

                try
                {
                    ConceptDossierContract.WriteReference(info.FolderPath, path);
                    ConceptDossierClosureStore.Clear(info.FolderPath, logger);
                    if (!mutations.SetJobDossier(info.Id, new TaskDossier { Path = path! }, info.WatchPath))
                        return Results.Problem("Failed to link the Dossier.");
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not write dossier references for {Project}/{Task}", info.ProjectName, info.Key ?? info.Id);
                    return Results.Json(
                        new { error = "Failed to write the dossier path into the task result documents." },
                        statusCode: StatusCodes.Status500InternalServerError);
                }
            }

            var summary = BuildConceptDossierSummary(scanner.FindJob(info.Id, info.WatchPath) ?? info)!;
            logger.LogInformation(
                "concept-dossier updated for {Project}/{Task}: path={Path} noDossierNeeded={NoDossierNeeded}",
                info.ProjectName,
                info.Key ?? info.Id,
                summary.RepoRelativePath ?? string.Empty,
                summary.NoDossierNeeded);
            return Results.Ok(summary);
        });

        group.MapPut("/{jobId}/state", async (string jobId, MoveJobRequest req,
            HttpContext ctx,
            TaskTransitionService transitions,
            TaskScannerService scanner,
            RunLeaseService leases,
            AttemptAuthorityService authority,
            TimelineLog timeline,
            AgentStudio.Gates.BatchIsolationGuard isolation,
            CancellationToken ct) =>
        {
            var project = AddressedTaskProject(ctx);
            var watchPath = project?.WatchPath;
            if (ContributorAccessPolicy.IsProductSession(ctx)
                && !ContributorAccessPolicy.AllowsTransition(scanner.FindJob(jobId, watchPath)?.State,
                    req.TargetState, req.OperatorOverride, req.ArchiveOverride))
                return ProductMoveRefusal(scanner.FindJob(jobId, watchPath)?.State, req.TargetState);
            var validation = ValidateTargetState(req.TargetState);
            if (validation != null) return validation;
            if (req.OperatorOverride && req.TargetState != TaskStates.Completed)
                return Results.BadRequest(new { error = "operatorOverride is valid only for a move to 6-completed." });
            // AGT-2817: an override is a claim the card will carry and show.
            // It needs a written reason, checked here at the boundary.
            if (req.OperatorOverride && CheckAcceptanceOverride(ctx, project?.Id ?? OverrideProject(scanner, jobId, watchPath),
                    req.Reason) is { } refusal)
                return refusal;
            if (req.ArchiveOverride && req.TargetState != TaskStates.Archive)
                return Results.BadRequest(new { error = "archiveOverride is valid only for a move to 7-archive." });
            if (req.ArchiveOverride && CheckArchiveOverride(ctx, project?.Id ?? OverrideProject(scanner, jobId, watchPath),
                    req) is { } archiveRefusal)
                return archiveRefusal;

            // T2b: these two routes are the operator-initiated move (board drag /
            // detail-view lane button), so the lane-change ledger trigger is the
            // human. Auto paths (runner pickup, orchestrator, sweeps) reach
            // MoveJob without a cause and are recorded as system.
            return await MoveOperatorWithRunIntentAsync(jobId, watchPath, req, ctx,
                transitions, scanner, leases, authority, timeline, isolation, ct);
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start).WithTaskProjectAddress(IamPermissions.ProjectCardsWrite);

        group.MapPost("/{jobId}/move", (string jobId, MoveJobRequest req,
            HttpContext ctx,
            TaskTransitionService transitions,
            TaskScannerService scanner,
            RunLeaseService leases,
            AttemptAuthorityService authority,
            TimelineLog timeline,
            AgentStudio.Gates.BatchIsolationGuard isolation,
            CancellationToken ct) =>
            MoveRouteAsync(jobId, AddressedTaskProject(ctx), req, ctx,
                transitions, scanner, leases, authority, timeline, isolation, ct))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start).WithTaskProjectAddress(IamPermissions.ProjectCardsWrite);

        // scope=full (AGT-3845): a fresh review of every aspect on the
        // current build, for a card a non-Stable review host graded. The
        // default reviews only the brief fit against the current brief.
        group.MapPost("/{jobId}/content-review", async (string jobId, string? project,
            string? watchPath, string? scope, HttpContext context, TaskScannerService scanner,
            TaskTransitionService transitions, AttemptAuthorityService authority,
            AgentStudio.Review.RemoteReviewPlanBuilder plans,
            AgentStudio.Projects.ProjectSettingsService projectSettings,
            AgentStudio.Git.GitService git, TimelineLog timeline,
            AgentStudio.Registry.ProjectRegistry projects, CancellationToken ct) =>
        {
            if (!ProjectAccessAuthorization.HasOperatorAuthority(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var card = scanner.FindJob(jobId, watchPath);
            if (card is null) return Results.NotFound();
            if (card.State != TaskStates.HumanReview)
                return Results.Conflict(new { code = "content-review-state", error = "Review again is available in Human Review." });
            var taskKey = card.Key ?? card.Id;
            var run = authority.GetTaskProjection(taskKey).CurrentRunAttempt;
            if (run is not { State: AttemptLifecycleState.Completed, ResultEnvelope: not null, ResultSha: not null })
                return Results.Conflict(new { code = "content-review-delivery", error = "The current delivery has no completed run to review." });
            var required = AgentStudio.TaskServer.Contracts.ContentVerdictPolicy.RequiredAspect(TaskModes.IsConcept(card.Mode));
            var currentBrief = BriefVersionStore.ReadCurrent(card.FolderPath);
            var repository = git.ResolveRepoRootForWatchPath(card.WatchPath);
            var settings = projectSettings.Get(card.ProjectName);
            var projectRecord = projects.FindByStorageLocation(card.WatchPath)
                ?? projects.FindByIdOrDisplayName(card.ProjectName);
            var integrationRef = V1ReviewPlaneEndpoints.ResolveBaselineBranch(card, projectRecord, projectSettings).IntegrationRef;
            var plan = plans.Build(card, repository, settings, integrationRef,
                run.ResultSha, immutableResultRef: run.ResultEnvelope.ImmutableRemoteRef, ct: ct);
            if (plan.PublishedPlanWaitReason is { } wait)
                return Results.Conflict(new { code = AgentStudio.TaskServer.Contracts.ReviewClaimEmptyReasons.PublishedPlanUnavailable, error = wait });
            var full = string.Equals(scope, "full", StringComparison.OrdinalIgnoreCase);
            var commands = full ? plan.Commands.ToArray()
                : plan.Commands.Where(command => command.Aspect == required).ToArray();
            if (commands.Length == 0)
                return Results.Conflict(new { code = "content-review-unavailable",
                    error = full ? "No review command is configured for this card."
                        : $"No {required} review command is configured for this card." });
            // A fresh review reuses no verdict or verify result of the build
            // that graded the card before.
            plan = full ? plan with
            {
                BriefSha256 = currentBrief,
                CarriedVerdicts = null,
                ScopedReview = null,
                VerifyReuseFromAttemptIds = null,
            } : plan with
            {
                Commands = commands,
                RequiredAspects = [required],
                BriefSha256 = currentBrief,
                RequiresVisualReview = false,
                CarriedVerdicts = null,
                ScopedReview = null,
                DeepReviewDecision = null,
                VerifyReuseFromAttemptIds = null,
                BuildTestDeferredToBatch = false,
                VerifyDefinitionMissing = null,
            };
            var promptPath = Path.Combine(card.FolderPath, "prompt.md");
            var requirements = File.Exists(promptPath) ? File.ReadAllText(promptPath) : card.Id;
            var moved = await transitions.MoveAsync(jobId, TaskStates.AutoReview, watchPath, ct,
                cause: OperatorActor(context), reason: full
                    ? "Review again on the current build" : "Review content against the current brief");
            if (moved.Status != MoveJobStatus.Success)
                return MoveResult(moved);
            var review = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
                taskKey, run.RepositoryId, run.ResultSha, run.AttemptId,
                AttemptAuthorityService.Hash(requirements),
                AttemptAuthorityService.Hash("remote-review-policy:v1:current-brief"),
                run.EvidenceDigests, $"content-review:{run.AttemptId}:{currentBrief}:{Guid.NewGuid():N}",
                RepositoryUrl: run.ResultEnvelope.RepositoryUrl,
                ResultRef: run.ResultEnvelope.ImmutableRemoteRef,
                Plan: plan));
            if (!review.Accepted)
            {
                await transitions.MoveAsync(jobId, TaskStates.HumanReview, watchPath, ct,
                    cause: TimelineActors.System, reason: "Content review request failed");
                return Results.Conflict(new { code = "content-review-create-failed", error = review.Message });
            }
            timeline.Append(moved.NewFolderPath ?? card.FolderPath, TimelineEventKinds.ContentReviewRequested,
                OperatorActor(context), full
                    ? $"Reviewing every aspect again on the current build against brief {currentBrief}."
                    : $"Reviewing {required} again against brief {currentBrief}.",
                details: new Dictionary<string, string>
                {
                    ["briefVersion"] = currentBrief,
                    ["reviewAttemptId"] = review.AttemptId,
                    ["aspect"] = full ? "all" : required,
                    ["scope"] = full ? "full" : "content",
                });
            return Results.Ok(new { reviewAttemptId = review.AttemptId, briefVersion = currentBrief });
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Review);

        group.MapPost("/{jobId}/older-brief-delivery/decision", async (
            string jobId, string? project, string? watchPath,
            OlderBriefDeliveryDecisionRequest req, HttpContext context,
            TaskScannerService scanner, TaskTransitionService transitions,
            AttemptAuthorityService authority, TimelineLog timeline,
            AgentStudio.Registry.ProjectRegistry projects, StudioDecisionStore decisions, CancellationToken ct) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            if (req.Decision is not ("accept" or "starting-point" or "discard"))
                return Results.BadRequest(new { error = "Decision must be accept, starting-point, or discard." });
            await LeaseEndpoints.ClaimGate.WaitAsync(ct);
            try
            {
                var card = scanner.FindJob(jobId, watchPath);
                if (card is null) return Results.NotFound();
                var offer = OlderBriefDeliveryStore.Read(card.FolderPath);
                if (offer is null || offer.Status != "pending")
                    return Results.Conflict(new { error = "No pending older-brief delivery is available." });
                var actor = OperatorActor(context);
                var target = req.Decision == "accept" ? TaskStates.AutoReview : TaskStates.Ready;
                if (offer.PendingChoice is { } pending && pending != req.Decision)
                    return Results.Conflict(new { error = "An older-brief choice is already being applied." });
                if (offer.DecisionId is not null && offer.PendingChoice == req.Decision && card.State == target)
                    return Complete(new MoveJobOutcome(MoveJobStatus.Success, NewFolderPath: card.FolderPath));
                if (card.State != TaskStates.Escalated)
                    return Results.Conflict(new { error = "The card is no longer parked for an older-brief decision." });
                // Remote claims and the attempts API use the public key when the card has one.
                var current = authority.GetTaskProjection(card.Key ?? card.TaskKey).CurrentRunAttempt;
                if (current?.AttemptId != offer.AttemptId || current.State != AttemptLifecycleState.Completed)
                {
                    var offeredState = authority.GetRun(offer.AttemptId)?.State;
                    return Results.Conflict(new
                    {
                        error = $"Offered attempt {offer.AttemptId} ({AttemptStateName(offeredState) ?? "missing"}). "
                            + $"Current attempt {current?.AttemptId ?? "missing"} ({AttemptStateName(current?.State) ?? "missing"}). "
                            + "The offered attempt must be current and completed.",
                        offeredAttemptId = offer.AttemptId,
                        offeredAttemptState = AttemptStateName(offeredState),
                        currentAttemptId = current?.AttemptId,
                        currentAttemptState = AttemptStateName(current?.State),
                    });
                }
                if (req.Decision == "accept" && !TaskModes.IsReportOnly(card.Mode)
                    && current.ResultEnvelope is null)
                    return Results.Conflict(new { error = "This result has no immutable envelope to accept." });
                var startingRef = offer.ResultRef ?? offer.SalvageBranch;
                var startingSha = offer.ResultRef is null ? offer.SalvageCommitSha : offer.ResultSha;
                if (req.Decision == "starting-point"
                    && (string.IsNullOrWhiteSpace(startingRef) || string.IsNullOrWhiteSpace(startingSha)))
                    return Results.Conflict(new { error = "No published result or salvage ref is available as a starting point." });

                if (offer is { DecisionId: null })
                {
                    var requested = new StudioDecisionStep("older-brief-delivery", DateTime.UtcNow, StudioDecisionStatuses.Open,
                        null, null, []);
                    var source = StudioDecisionWriter.Source("older-brief-delivery", offer.AttemptId);
                    decisions.WriteChoice(source, card.ProjectName, $"Delivery for {card.Key ?? card.Id} used an older brief",
                        card.Key ?? card.Id, requested, id =>
                        {
                            offer = offer with { DecisionId = id, PendingChoice = req.Decision };
                            OlderBriefDeliveryStore.Write(card.FolderPath, offer);
                            return true;
                        });
                }
                else if (offer.PendingChoice is null)
                {
                    offer = offer with { PendingChoice = req.Decision };
                    OlderBriefDeliveryStore.Write(card.FolderPath, offer);
                }
                var previousBase = req.Decision == "starting-point" ? ContinuationBaseStore.Read(card.FolderPath) : null;
                var startingBase = req.Decision == "starting-point"
                    ? new ContinuationBaseRecord(startingRef!, startingSha!, "older-brief-starting-point",
                        offer.AttemptId, DateTime.UtcNow)
                    : null;
                if (startingBase is not null && !ContinuationBaseStore.TrySaveWhen(
                        card.FolderPath, previousBase, startingBase, () => Directory.Exists(card.FolderPath)))
                    return Results.Problem("Could not save the older-brief delivery as a continuation base.",
                        statusCode: StatusCodes.Status503ServiceUnavailable);

                MoveJobOutcome moved;
                try
                {
                    moved = await transitions.MoveAsync(card.Id, target, card.WatchPath, ct,
                        cause: actor,
                        reason: $"Operator chose {req.Decision} for older-brief delivery {offer.AttemptId}.",
                        expectedSourceState: TaskStates.Escalated,
                        acceptOlderBriefDelivery: req.Decision == "accept"
                            && !TaskModes.IsReportOnly(card.Mode));
                }
                finally
                {
                    // The base travels with a successful move. If the card stayed
                    // parked, undo only this decision's write.
                    if (startingBase is not null && Directory.Exists(card.FolderPath))
                    {
                        if (previousBase is null)
                            ContinuationBaseStore.TryClearWhen(card.FolderPath, startingBase);
                        else
                            ContinuationBaseStore.TrySaveWhen(card.FolderPath, startingBase,
                                previousBase, () => Directory.Exists(card.FolderPath));
                    }
                }
                if (moved.Status != MoveJobStatus.Success)
                {
                    if (Directory.Exists(card.FolderPath))
                        OlderBriefDeliveryStore.Write(card.FolderPath, offer with { PendingChoice = null });
                    return MoveResult(moved);
                }
                return Complete(moved);

                IResult Complete(MoveJobOutcome outcome)
                {
                    var folder = outcome.NewFolderPath ?? scanner.FindJob(card.Id, card.WatchPath)?.FolderPath ?? card.FolderPath;
                    var at = DateTime.UtcNow;
                    var step = StudioDecisionWriter.Step("older-brief-delivery", at, req.Decision, null,
                        actor, StudioDecisionDecider.ActorKind(actor));
                    decisions.Append(offer.DecisionId!, "settled", step, _ =>
                    {
                        OlderBriefDeliveryStore.Write(folder, offer with
                        {
                            Status = req.Decision,
                            DecidedAtUtc = at,
                            PendingChoice = null,
                        });
                        return true;
                    });
                    timeline.Append(folder, TimelineEventKinds.OlderBriefDeliveryOffered, actor,
                        $"Operator chose {req.Decision} for run {offer.AttemptId} delivered against an older brief.",
                        offer.AttemptId,
                        details: new Dictionary<string, string> { ["decision"] = req.Decision, ["decisionId"] = offer.DecisionId! });
                    scanner.PublishCoreFromKnownFolder(folder);
                    scanner.InvalidateCache();
                    return MoveResult(outcome);
                }
            }
            finally { LeaseEndpoints.ClaimGate.Release(); }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        // Lift a folder out of 3a-failed-pickup back into 2-ready and
        // rename it to drop the -pickup-failed-<utc> suffix. Closes the
        // gap that previously forced operators to fall back to `mv` +
        // manual rename - exactly the bypass the architecture test +
        // AGENTS.md "API first" rule are meant to stop. The state-machine
        // owns the move + slug rewrite atomically; the endpoint logs a
        // forensics row to <workspace>/logs/pickup-failures.jsonl so the
        // dead-letter -> restore lifecycle is reviewable per-slug.
        group.MapPost("/{jobId}/restore-from-failed-pickup",
            (string jobId, string? project, string? watchPath, RestoreFromFailedPickupRequest? req,
                TaskScannerService scanner,
                TaskStateMachine states,
                AgentStudio.Registry.ProjectRegistry projects,
                PickupFailureLog pickupFailures) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var keepDeadLetterSlug = req?.KeepDeadLetterSlug ?? false;

            // Capture the project name before the move so the forensics row
            // can attribute the restore even if a post-move FindJob race
            // returns null between the move and the scanner cache refresh.
            var preMove = scanner.FindJob(jobId, watchPath);
            var projectName = preMove?.ProjectName ?? "";

            var outcome = states.RestoreFromFailedPickup(jobId, watchPath, keepDeadLetterSlug);

            switch (outcome.Status)
            {
                case RestoreFromFailedPickupStatus.Success:
                    pickupFailures.AppendRestore(new PickupRestoreRecord
                    {
                        At = DateTime.UtcNow,
                        Kind = PickupFailureKinds.PickupRestored,
                        ProjectName = projectName,
                        Slug = outcome.OriginalSlug ?? "",
                        SourceSlug = outcome.SourceSlug ?? jobId,
                        RestoredAs = outcome.RestoredSlug ?? "",
                        TargetState = TaskStates.Ready,
                        Reason = keepDeadLetterSlug
                            ? "Operator restore via API; dead-letter slug suffix preserved."
                            : "Operator restore via API; original slug recovered."
                    });
                    return Results.Ok(new
                    {
                        status = "restored",
                        restoredSlug = outcome.RestoredSlug,
                        originalSlug = outcome.OriginalSlug,
                        sourceSlug = outcome.SourceSlug,
                        targetState = TaskStates.Ready
                    });
                case RestoreFromFailedPickupStatus.NoOp:
                    return Results.Ok(new
                    {
                        status = "no-op",
                        restoredSlug = outcome.RestoredSlug,
                        originalSlug = outcome.OriginalSlug,
                        sourceSlug = outcome.SourceSlug,
                        message = outcome.Message
                    });
                case RestoreFromFailedPickupStatus.NotFound:
                    return Results.NotFound(new { error = outcome.Message ?? "Folder not found in 3a-failed-pickup." });
                case RestoreFromFailedPickupStatus.TargetFolderExists:
                    return Results.Conflict(new { error = outcome.Message });
                case RestoreFromFailedPickupStatus.InvalidSlug:
                    return Results.BadRequest(new { error = outcome.Message });
                default:
                    return Results.Problem(outcome.Message ?? "Restore failed");
            }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        group.MapDelete("/orphan-folder", ([Microsoft.AspNetCore.Mvc.FromBody] OrphanFolderDeleteRequest req, TaskStateMachine states) =>
        {
            var outcome = states.DeleteOrphanFolder(req.WatchPath ?? "", req.Lane ?? "", req.Folder ?? "");
            return outcome.Status switch
            {
                OrphanFolderDeleteStatus.Success => Results.Ok(new { status = "deleted" }),
                OrphanFolderDeleteStatus.InvalidRequest => Results.BadRequest(new { error = outcome.Message }),
                OrphanFolderDeleteStatus.NonTerminalLane => Results.BadRequest(new { error = outcome.Message }),
                OrphanFolderDeleteStatus.HasJobJson => Results.Conflict(new { error = outcome.Message }),
                OrphanFolderDeleteStatus.NotFound => Results.NotFound(new { error = outcome.Message }),
                _ => Results.Problem(outcome.Message ?? "Orphan folder deletion failed")
            };
        });

        group.MapDelete("/{jobId}", (string jobId, string? project, string? watchPath, string? reason, TaskStateMachine states,
            AgentStudio.Registry.ProjectRegistry projects, ILoggerFactory loggers) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var outcome = states.DeleteJobChecked(jobId, watchPath);
            // Draft deletion notes remain in the log. Protected work uses the
            // archive route's authority, reason and retained evidence instead.
            if (outcome.Status == DeleteJobStatus.Success && !string.IsNullOrWhiteSpace(reason))
                loggers.CreateLogger("AgentStudio.Tasks.TaskDelete").LogWarning(
                    "task-deleted-with-reason job={JobId} watchPath={WatchPath} reason={Reason}",
                    jobId, watchPath, reason.Trim());
            return outcome.Status switch
            {
                DeleteJobStatus.Success => Results.Ok(),
                DeleteJobStatus.NotFound => Results.NotFound(),
                DeleteJobStatus.Conflict => Results.Conflict(new { error = outcome.Code, message = outcome.Message }),
                _ => Results.Problem(outcome.Message),
            };
        }).WithDescription("Deletes an unstarted draft. Execution or delivery evidence returns 409 and must be retained through the guarded archive move. A DELETE reason does not bypass that protection.");

        group.MapPost("/", CreateTask);
        ResearchMagazineDeliverable.MapAttachment(group);

        group.MapPost("/batch", async (CreateTaskBatchRequest request,
            HttpContext ctx,
            TaskMutationService mutations,
            AgentStudio.Registry.ProjectRegistry projects,
            AgentStudio.Registry.ComponentRoutingService routing,
            AgentStudio.Tags.AreaRegistryService areas,
            ModelRoutingPolicyRegistry modelRouting,
            IModelRoutingModeProvider routingMode,
            CliRouter cliRouter,
            QuotaAdmissionService quotaAdmission,
            AgentStudio.Tags.AutoTagCreationWorker autoTag,
            IConfiguration configuration,
            CancellationToken ct) =>
        {
            IReadOnlyList<CreateTaskRequest> cards;
            try { cards = AgentStudio.Dispatch.DispatchSourceMetadata.Prepare(request.Cards); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            var created = new List<object>();
            foreach (var card in cards)
            {
                var result = await CreateTask(card, ctx, mutations, projects, routing, areas, modelRouting,
                    routingMode, cliRouter, quotaAdmission, autoTag, configuration, ct);
                if (result is not IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK })
                    return Results.Json(new { error = "Batch creation stopped; completed cards remain in their landing lane.",
                        created, failedIndex = created.Count, failure = (result as IValueHttpResult)?.Value, status = (result as IStatusCodeHttpResult)?.StatusCode },
                        statusCode: (result as IStatusCodeHttpResult)?.StatusCode ?? 409);
                created.Add(new { card = (result as IValueHttpResult)?.Value, card.WaveId });
            }
            return Results.Ok(new { created });
        });


        group.MapPost("/reorder", (ReorderRequest req, HttpContext ctx, TaskStateMachine states,
            TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            var jobs = req.Jobs.Count > 0
                ? req.Jobs
                : req.JobIds.Select(id => new TaskOrderItem { JobId = id }).ToList();

            // reorder is body-addressed, so the networked middleware defers
            // project-scope enforcement to here. A scoped non-owner human may only
            // reorder tasks inside its own projects; resolve every affected task's
            // project and fail closed on any that is out of scope or unresolvable.
            var reorderProjects = jobs
                .Select(j => scanner.FindJob(j.JobId, string.IsNullOrWhiteSpace(j.WatchPath) ? null : j.WatchPath)?.ProjectName)
                .ToList();
            if (!ProjectAccessAuthorization.AllowsTasks(ctx, reorderProjects, IamPermissions.ProjectCardsWrite, projects)
                || reorderProjects.Any(project => ProjectAccessAuthorization.IsProductRoleIn(ctx, project)))
                return Results.Json(
                    new { error = "project-scope-denied", message = "This account is not a member of every task in the reorder set." },
                    statusCode: StatusCodes.Status403Forbidden);

            var success = states.ReorderJobs(jobs);
            return success ? Results.Ok() : Results.BadRequest("Reorder failed");
        });

        // AGT-4775: Ready in the order the remote claim scan offers it. The
        // board answers each project's lane one after the other, possibly from
        // the Task Server mirror; the claim reads the workspace index and
        // interleaves projects by queue rank. Read only: nothing is planned or
        // recorded. Positions are 1-based, overall and within the project.
        group.MapGet("/ready-queue", (string? project, HttpContext ctx, TaskScannerService scanner,
            ProjectSettingsService settings, AgentStudio.Registry.ProjectRegistry projects,
            AgentStudio.Cli.DistributionRoundService distribution, TimeProvider clock) =>
        {
            var ready = ProjectAccessAuthorization.FilterTasks(ctx,
                    scanner.GetLiveSnapshotWithReferenceIndex().Live.Where(t => !t.Fixture && t.State == TaskStates.Ready), projects)
                .Where(t => string.IsNullOrWhiteSpace(project)
                    || string.Equals(t.ProjectName, project, StringComparison.OrdinalIgnoreCase));
            var now = clock.GetUtcNow();
            var quota = distribution.DispatchTerms(null, now);
            var queue = LaneSortApplier.ReadyQueue(ready, settings.Get, quota.Hints, quota.Holds, now);
            var projectPositions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            return Results.Ok(new
            {
                cards = queue.Select((t, index) => new
                {
                    position = index + 1,
                    projectPosition = projectPositions[t.ProjectName] = projectPositions.GetValueOrDefault(t.ProjectName) + 1,
                    key = t.Key ?? t.TaskKey,
                    id = t.Id,
                    project = t.ProjectName,
                    watchPath = t.WatchPath,
                    order = t.Order,
                    enteredLaneAt = t.EnteredLaneAt,
                    cliType = t.CliType,
                    model = t.Model,
                    thinkingLevel = t.ThinkingLevel,
                    waitingForEngineDecision = t.WaitingForEngineDecision,
                }).ToList(),
            });
        });

        // "Do Next" from the detail view: surface TaskStateMachine.PromoteToReadyTop
        // so the user can push a queued task to the head of the project's ready
        // queue with one click. The state machine handles the reorder atomically
        // on disk and preserves the relative position of any other queued
        // jobs that already carry a PendingIntent.
        group.MapPost("/{jobId}/move-to-top", (string jobId, string? project, string? watchPath, HttpContext ctx, TaskStateMachine states, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var reviewCard = ctx.RequestServices.GetRequiredService<TaskScannerService>().FindJob(jobId, watchPath);
            if (reviewCard?.State == TaskStates.AutoReview)
            {
                if (!ProjectAccessAuthorization.AllowsTasks(ctx, [reviewCard.ProjectName], projects))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (string.IsNullOrWhiteSpace(ctx.Request.Headers["X-Client-Id"]))
                    return Results.BadRequest(new { error = "X-Client-Id is required" });
                var authority = ctx.RequestServices.GetRequiredService<AttemptAuthorityService>();
                var reviewKey = ReviewAuthorityKey(reviewCard);
                if (!authority.SetReviewPriority(reviewKey, "urgent",
                    () => ctx.RequestServices.GetRequiredService<TaskScannerService>()
                        .FindJob(jobId, watchPath)?.State == TaskStates.AutoReview))
                    return Results.NotFound();
                var recorded = ctx.RequestServices.GetRequiredService<TimelineLog>().Append(reviewCard.FolderPath,
                    TimelineEventKinds.ReviewPriorityChanged, OperatorActor(ctx), "Review priority set to urgent",
                    details: new() { ["priority"] = "urgent" });
                if (!recorded) return Results.Problem("Review priority changed but the operator ledger could not be written.");
                var queue = authority.ReadReviewQueue();
                int? reviewPosition = queue.TryGetValue(reviewKey, out var entry) ? entry.Position : null;
                return Results.Ok(new { position = reviewPosition, priority = "urgent" });
            }
            // Operator-initiated like the two move routes: the human actor lets
            // the ledger derive the operator cause of a lane change into Ready.
            var position = states.PromoteToReadyTop(jobId, watchPath, cause: OperatorActor(ctx));
            return position == 0 ? Results.NotFound() : Results.Ok(new { position });
        });

        group.MapPost("/{jobId}/review-priority", (string jobId, string? project, string? watchPath,
            SetReviewPriorityRequest req, HttpContext ctx, TaskScannerService scanner,
            AttemptAuthorityService authority, TimelineLog timeline, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            if (req.Priority is not ("urgent" or "normal"))
                return Results.BadRequest(new { error = "priority must be urgent or normal" });
            if (string.IsNullOrWhiteSpace(ctx.Request.Headers["X-Client-Id"]))
                return Results.BadRequest(new { error = "X-Client-Id is required" });
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var card = scanner.FindJob(jobId, watchPath);
            if (card is null || card.State != TaskStates.AutoReview) return Results.NotFound();
            if (!ProjectAccessAuthorization.AllowsTasks(ctx, [card.ProjectName], projects))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var reviewKey = ReviewAuthorityKey(card);
            if (!authority.SetReviewPriority(reviewKey, req.Priority,
                () => scanner.FindJob(jobId, watchPath)?.State == TaskStates.AutoReview))
                return Results.NotFound();
            var recorded = timeline.Append(card.FolderPath, TimelineEventKinds.ReviewPriorityChanged,
                OperatorActor(ctx), $"Review priority set to {req.Priority}",
                details: new() { ["priority"] = req.Priority });
            if (!recorded) return Results.Problem("Review priority changed but the operator ledger could not be written.");
            var queue = authority.ReadReviewQueue();
            int? position = queue.TryGetValue(reviewKey, out var entry) ? entry.Position : null;
            return Results.Ok(new { priority = req.Priority, position });
        });

        group.MapPost("/{jobId}/change-project", async (string jobId, string? project, string? watchPath, ChangeProjectRequest req, HttpContext ctx, TaskStateMachine states, TaskScannerService scanner, RunLeaseService leases, AgentStudio.Registry.ProjectRegistry projects, CancellationToken ct) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            // The target project is likewise addressable by a path-free handle;
            // resolve it so a caller can move a task with {"targetProject":"ASS"}.
            var targetWatchPath = ResolveWatchPath(projects, req.TargetProject, req.TargetWatchPath);
            if (string.IsNullOrWhiteSpace(targetWatchPath))
                return Results.BadRequest("A valid target project is required");
            var target = projects.FindByStorageLocation(targetWatchPath);
            if (target is null)
                return Results.BadRequest("A registered target project is required");
            if (!ProjectAccessAuthorization.AllowsTasks(ctx, [target.Id], IamPermissions.ProjectCardsWrite, projects)
                || ProjectAccessAuthorization.IsProductRoleIn(ctx, target.Id))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            // AGT-5439: a new key would orphan the run filed under the old one.
            // The claim gate keeps a runner from claiming the card in between.
            await LeaseEndpoints.ClaimGate.WaitAsync(ct);
            try
            {
                if (scanner.FindJob(jobId, watchPath) is { } card && leases.FindLive(card).Lease is { } live)
                    return Results.Json(new
                    {
                        error = "live-run",
                        message = $"{(string.IsNullOrWhiteSpace(card.Key) ? card.Id : card.Key)} has a running agent ({live.AttemptId ?? live.LeaseId}). "
                            + "Stop the run or wait until it has ended, then change the project.",
                    }, statusCode: StatusCodes.Status409Conflict);
                var success = states.ChangeProject(jobId, targetWatchPath, watchPath);
                return success ? Results.Ok() : Results.BadRequest("Failed to change project");
            }
            finally { LeaseEndpoints.ClaimGate.Release(); }
        });

        static IResult RoutingWriteResult(bool applied, string jobId, string? watchPath, TaskScannerService scanner)
            => applied ? Results.Ok()
                : scanner.FindJob(jobId, watchPath) is null ? Results.NotFound()
                : Results.Conflict(new { error = "Card routing could not be changed in its current state." });

        group.MapPut("/{jobId}/model", (string jobId, string? project, string? watchPath, SetJobModelRequest req, TaskMutationService mutations, TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            if (req.PinMode is not ("preference" or "hard")) return Results.BadRequest(new { error = "pinMode must be preference or hard." });
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var success = mutations.SetJobModel(jobId, req.Model, watchPath, req.PinMode, req.ThinkingLevel);
            return RoutingWriteResult(success, jobId, watchPath, scanner);
        });

        group.MapPut("/{jobId}/thinking-level", (string jobId, string? project, string? watchPath, SetJobThinkingLevelRequest req, TaskMutationService mutations, TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            if (req.PinMode is not ("preference" or "hard")) return Results.BadRequest(new { error = "pinMode must be preference or hard." });
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var success = mutations.SetJobThinkingLevel(jobId, req.ThinkingLevel, watchPath, req.PinMode);
            return RoutingWriteResult(success, jobId, watchPath, scanner);
        });

        group.MapPut("/{jobId}/cli-type", (string jobId, string? project, string? watchPath, SetJobCliTypeRequest req, TaskMutationService mutations, TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            if (req is null || !CliTypes.IsValid(req.CliType))
                return Results.BadRequest(new { error = $"cliType must be one of {string.Join(", ", CliTypes.All)}" });
            if (req.PinMode is not ("preference" or "hard")) return Results.BadRequest(new { error = "pinMode must be preference or hard." });
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var ok = mutations.SetJobCliType(jobId, req.CliType, watchPath, req.PinMode, req.UseOwnSession);
            return RoutingWriteResult(ok, jobId, watchPath, scanner);
        });

        // AGT-4746: the whole route in one fenced write, recorded on the card timeline.
        // A running card keeps the route its run started with.
        group.MapPut("/{jobId}/route", (string jobId, string? project, string? watchPath, SetJobRouteRequest req,
            HttpContext context, TaskMutationService mutations, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            if (req is null || !CliTypes.IsValid(req.CliType))
                return Results.BadRequest(new { error = "invalid-cli-type", message = $"cliType must be one of {string.Join(", ", CliTypes.All)}." });
            if (req.PinMode is not ("preference" or "hard" or "auto"))
                return Results.BadRequest(new { error = "invalid-pin-mode", message = "pinMode must be preference, hard or auto." });
            if (req.PinMode == "auto" && (req.Model is not null || req.ThinkingLevel is not null))
                return Results.BadRequest(new { error = "invalid-auto-route", message = "Omit model and thinkingLevel for automatic routing." });
            watchPath = ResolveWatchPath(projects, project, watchPath);
            // Like the move route: an operator API token holds the card's attention lease and sends its revision.
            if (context.RequestServices.GetRequiredService<TaskScannerService>().FindJob(jobId, watchPath) is not { } card)
                return Results.NotFound(new { error = "not-found" });
            if (CheckCardWriteCoordination(context, card,
                    context.RequestServices.GetRequiredService<AgentStudio.Operator.OperatorCoordinationStore>(), requireRevision: false) is { } refusal)
                return refusal;
            var write = mutations.SetJobRoute(jobId, req.CliType, req.Model, req.ThinkingLevel, req.PinMode, watchPath,
                OperatorActor(context));
            return write.Status switch
            {
                CardRouteWriteStatus.Applied => Results.Ok(new { from = write.From, to = write.To }),
                CardRouteWriteStatus.NotFound => Results.NotFound(new { error = "not-found" }),
                CardRouteWriteStatus.Running => Results.Conflict(new
                {
                    error = "card-running",
                    message = "The card is running; its run keeps the route it started with. Set the route after the run ends.",
                }),
                _ => Results.Conflict(new { error = "card-route-refused", message = "Card routing could not be changed in its current state." }),
            };
        });

        group.MapPut("/{jobId}/dossier", (string jobId, string? project, string? watchPath,
            TaskDossier? req, TaskScannerService scanner, TaskMutationService mutations,
            AgentStudio.Registry.ProjectRegistry projects, AgentStudio.Docs.WorkbenchCatalogueService workbenches) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info == null) return Results.NotFound();
            if (req != null && (!ConceptDossierContract.IsDossierPath(req.Path)
                || workbenches.List(info.ProjectName, includeHistory: true)?.Items.Any(item =>
                    item.Valid && string.Equals(item.EntryPath, req.Path, StringComparison.OrdinalIgnoreCase)) != true))
                return Results.BadRequest(new { error = "Choose a Dossier in this project." });
            return mutations.SetJobDossier(jobId, req, watchPath) ? Results.Ok() : Results.NotFound();
        });

        group.MapPut("/{jobId}/title", (HttpContext context, string jobId, SetJobTitleRequest req, TaskMutationService mutations) =>
        {
            if (req is null || string.IsNullOrWhiteSpace(req.Title))
                return Results.BadRequest(new { error = "Title is required" });

            var watchPath = AddressedTaskProject(context)?.WatchPath;
            var result = mutations.WriteJobTitle(jobId, req.Title, watchPath);
            if (result.Status != TaskJsonWriteStatus.Persisted) return TaskWriteError(result.Status);
            context.Response.Headers.ETag = result.Revision;
            return Results.Ok(new { title = result.Value, revision = result.Revision });
        }).WithTaskProjectAddress(IamPermissions.ProjectCardsWrite);

        group.MapPut("/{jobId}/short-version", (HttpContext context, string jobId, SetShortVersionRequest req,
            TaskMutationService mutations) =>
        {
            if (req is null || !CardShortVersion.Valid(req.ShortVersion)) return InvalidShortVersion();
            var result = mutations.WriteShortVersion(jobId, req.ShortVersion, AddressedTaskProject(context)?.WatchPath);
            if (result.Status != TaskJsonWriteStatus.Persisted) return TaskWriteError(result.Status);
            context.Response.Headers.ETag = result.Revision;
            return Results.Ok(new { shortVersion = result.Value, shortVersionGenerated = false, revision = result.Revision });
        }).WithTaskProjectAddress(IamPermissions.ProjectCardsWrite);

        group.MapPut("/{jobId}/summary", (HttpContext context, string jobId, SetJobSummaryRequest req,
            TaskMutationService mutations, TaskRunnerService runner) =>
        {
            if (TaskSummaryText.IsTooLong(req.Summary)) return SummaryTooLong();
            var watchPath = AddressedTaskProject(context)?.WatchPath;
            if (runner.IsJobLive(jobId, watchPath))
                return Results.Conflict(new { error = "task-running", message = "Stop the run before editing the summary." });
            var result = mutations.WriteJobSummary(jobId, req.Summary, watchPath);
            if (result.Status != TaskJsonWriteStatus.Persisted) return TaskWriteError(result.Status);
            context.Response.Headers.ETag = result.Revision;
            return Results.Ok(new { summary = result.Value, revision = result.Revision });
        }).WithTaskProjectAddress(IamPermissions.ProjectCardsWrite);

        // AGT-4782: an operator park takes a card out of dispatch without moving
        // it; the claim scan and the local pickup skip it until it is unparked.
        group.MapPost("/{jobId}/park", (HttpContext context, string jobId, OperatorParkRequest? req,
            TaskMutationService mutations, TaskRunnerService runner, RunLeaseService leases) =>
        {
            var reason = req?.Reason?.Trim();
            if (string.IsNullOrEmpty(reason) || reason.Length > OperatorPark.ReasonMaxLength || reason.Contains('\n') || reason.Contains('\r'))
                return Results.BadRequest(new { error = "park-reason-required",
                    message = $"Give one line of 1 to {OperatorPark.ReasonMaxLength} characters saying why the card is parked." });
            var watchPath = AddressedTaskProject(context)?.WatchPath;
            var outcome = mutations.SetOperatorPark(jobId, watchPath, reason, OperatorActor(context),
                card => LiveRun(card, runner, leases));
            return OperatorParkResult(context, outcome);
        }).WithTaskProjectAddress(IamPermissions.ProjectCardsWrite);

        group.MapPost("/{jobId}/unpark", (HttpContext context, string jobId, TaskMutationService mutations) =>
        {
            var watchPath = AddressedTaskProject(context)?.WatchPath;
            return OperatorParkResult(context, mutations.SetOperatorPark(jobId, watchPath, null, OperatorActor(context), _ => null));
        }).WithTaskProjectAddress(IamPermissions.ProjectCardsWrite);

        // AGT-5029: the operator mark "run alone in this project". Setting needs a
        // one-line reason; clearing needs none. Both append one timeline row.
        group.MapPut("/{jobId}/exclusive", (HttpContext context, string jobId, SetExclusiveMarkRequest? req,
            TaskMutationService mutations) =>
        {
            if (req?.Exclusive is not bool exclusive)
                return Results.BadRequest(new { error = "exclusive-required",
                    message = "Send exclusive: true with a reason to mark the card, or exclusive: false to clear the mark." });
            var reason = req.Reason?.Trim();
            if (exclusive && (string.IsNullOrEmpty(reason) || reason.Length > ExclusiveMark.ReasonMaxLength
                || reason.Contains('\n') || reason.Contains('\r')))
                return Results.BadRequest(new { error = "exclusive-reason-required",
                    message = $"Give one line of 1 to {ExclusiveMark.ReasonMaxLength} characters saying why the card runs alone." });
            var watchPath = AddressedTaskProject(context)?.WatchPath;
            var outcome = mutations.SetExclusiveMark(jobId, watchPath, exclusive ? reason : null, OperatorActor(context));
            return ExclusiveMarkResult(context, outcome);
        }).WithTaskProjectAddress(IamPermissions.ProjectCardsWrite);

        MapQuickMark(group);

        group.MapPut("/{jobId}/task-type", (HttpContext context, string jobId, string? project, string? watchPath, SetJobTaskTypeRequest req, TaskMutationService mutations, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            if (req is null || string.IsNullOrWhiteSpace(req.TaskType))
                return Results.BadRequest(new { error = "taskType is required" });
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var result = mutations.WriteJobTaskType(jobId, req.TaskType, watchPath);
            if (result.Status != TaskJsonWriteStatus.Persisted) return TaskWriteError(result.Status);
            context.Response.Headers.ETag = result.Revision;
            return Results.Ok(new { taskType = result.Value, revision = result.Revision });
        });

        group.MapPut("/{jobId}/requires-integration", (string jobId, string? project,
            string? watchPath, SetJobRequiresIntegrationRequest req,
            TaskMutationService mutations, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var status = mutations.WriteJobRequiresIntegration(jobId, req.RequiresIntegration, watchPath);
            return status == TaskJsonWriteStatus.Persisted ? Results.Ok() : TaskWriteError(status);
        });

        // Explicit content release for references.dependsOn edges with
        // releaseGate=true. Completion never sets this implicitly: the endpoint
        // is the operator/release-step seam that records the additional approval.
        group.MapPut("/{jobId}/release", (HttpContext ctx, string jobId, string? project, string? watchPath, SetJobReleasedRequest req, TaskMutationService mutations, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var success = mutations.SetJobReleased(jobId, req?.Released == true, watchPath, OperatorActor(ctx));
            return success ? Results.Ok(new { released = req?.Released == true }) : Results.NotFound();
        });

        // AGT-3580: the "Re-offer the card" way out of a dispatch-rejection hold.
        // Clears only the recorded refusal; the next dispatch tick offers the
        // card again and records a fresh refusal if the runner still refuses.
        group.MapDelete("/{jobId}/dispatch-rejection", (string jobId, string? project, string? watchPath,
            TaskScannerService scanner, AgentStudio.Runner.RemoteDispatchRejectionStore rejections,
            AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var card = scanner.FindJob(jobId, watchPath);
            if (card is null) return Results.NotFound();
            rejections.Clear(card);
            return Results.Ok(new { message = "The refusal is cleared; the next dispatch tick offers the card again." });
        });

        group.MapPost("/{jobId}/decision", async (HttpContext ctx, string jobId, string? project, string? watchPath,
            DecideCardRequest req, DecisionCardService decisions, AgentStudio.Registry.ProjectRegistry projects,
            CancellationToken ct) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            return DecisionResult(await decisions.DecideAsync(jobId, watchPath, req, DecisionActor(ctx), ct,
                ProjectAccessAuthorization.DecisionRole(ctx), ctx.Request.Headers.IfMatch.FirstOrDefault()));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        group.MapPost("/{jobId}/decision/reopen", async (HttpContext ctx, string jobId, string? project, string? watchPath,
            ReopenDecisionRequest? req, DecisionCardService decisions, AgentStudio.Registry.ProjectRegistry projects,
            CancellationToken ct) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            return DecisionResult(await decisions.ReopenAsync(jobId, watchPath, req, DecisionActor(ctx), ct,
                ProjectAccessAuthorization.DecisionRole(ctx)));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        // Operator-run one-off conversion. The prompt digest makes a reviewed
        // dry-run plan stale rather than silently migrating changed prose.
        group.MapPost("/{jobId}/decision/migrate", (string jobId, string? project, string? watchPath,
            MigrateDecisionRequest req, TaskScannerService scanner, TaskMutationService mutations,
            TaskStateMachine states, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var card = scanner.FindJob(jobId, watchPath);
            if (card is null) return Results.NotFound();
            if (!string.Equals(card.Kind, TaskKinds.Task, StringComparison.OrdinalIgnoreCase)
                || card.State is not (TaskStates.Preparation or TaskStates.Escalated))
                return Results.Conflict(new { error = "Only active prose requests in preparation or escalated may be migrated." });
            var promptPath = Path.Combine(card.FolderPath, "prompt.md");
            if (!File.Exists(promptPath)) return Results.Conflict(new { error = "The decision request prompt is missing." });
            var prompt = File.ReadAllText(promptPath);
            if (!prompt.Contains("decision needed", StringComparison.OrdinalIgnoreCase)
                && !prompt.Contains("open decision", StringComparison.OrdinalIgnoreCase)
                && !prompt.Contains("operator question", StringComparison.OrdinalIgnoreCase))
                return Results.Conflict(new { error = "No recognisable decision request was found." });
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(prompt))).ToLowerInvariant();
            if (!string.Equals(digest, req.ExpectedPromptSha256, StringComparison.OrdinalIgnoreCase))
                return Results.Conflict(new { error = "The prompt changed since the migration inventory." });
            if (req.Decision is null) return Results.BadRequest(new { error = "Decision content is required." });
            var decision = req.Decision with { Status = DecisionStatuses.Pending,
                ChosenOptionId = null, OwnAnswer = false, Rationale = null, DecidedBy = null, DecidedAt = null,
                RecordPath = null, DecisionId = null, History = [], RemindedAt = null };
            var errors = DecisionCardPolicy.ValidateContent(decision);
            if (errors.Count > 0) return Results.BadRequest(new { errors });
            var migration = mutations.MigrateJobToDecision(jobId, decision, states, watchPath);
            if (!migration.Success)
                return Results.Conflict(new { error = migration.Error });
            return Results.Ok(new { key = card.Key ?? card.Id, kind = TaskKinds.Decision,
                state = TaskStates.Preparation, options = decision.Options.Count });
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        // Replace-all: the request's Tags array becomes the new full set on
        // the job. Empty list clears tags. AGT-2803: unknown tag ids are refused
        // at this boundary against the project's effective vocabulary (workspace
        // registry plus the project's areas). Reads stay lenient - a tag retired
        // after the write still renders as a ghost chip rather than breaking the
        // card - and platform stamps keep using the merge-add writer.
        group.MapPut("/{jobId}/tags", (string jobId, string? project, string? watchPath, SetJobTagsRequest req,
            TaskMutationService mutations, TaskScannerService scanner,
            AgentStudio.Tags.AreaRegistryService areas,
            AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var job = scanner.FindJob(jobId, watchPath);
            if (job == null) return Results.NotFound();
            var validation = areas.ValidateTags(job.ProjectName, req?.Tags);
            if (!validation.Ok) return Results.BadRequest(new { error = validation.Error });
            var success = mutations.SetJobTags(jobId, validation.TagIds, watchPath);
            return success ? Results.Ok(new { tags = validation.TagIds }) : Results.NotFound();
        });

        AgentStudio.Improvements.ImprovementCardEndpoints.MapCardImprovement(group);

        // F34 / AGT-2029: replace-all write of the structured cross-reference
        // object. Validated against the whole workspace (archive-inclusive so an
        // already-completed/archived waits-on target still resolves): a task may
        // not reference itself and the dependsOn graph must stay a DAG (no
        // cycles) - both hard errors returning 400 with a per-edge list. An
        // unknown key is NOT a hard failure (AGT-2029): the waits-on target may
        // be created later, so the write persists and the unknown edges come
        // back as `warnings` for the FE to surface as an open dependency chip.
        group.MapPut("/{jobId}/references", (string jobId, string? project, string? watchPath, SetTaskReferencesRequest req,
            TaskScannerService scanner, TaskMutationService mutations, AgentStudio.Registry.ProjectRegistry projects,
            AgentStudio.Docs.WorkbenchCatalogueService workbenches) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info == null) return Results.NotFound();

            var proposed = (req ?? new SetTaskReferencesRequest()).ToReferences();
            var index = scanner.GetReferenceIndex();
            var owningProject = !string.IsNullOrWhiteSpace(info.ProjectName)
                ? info.ProjectName
                : project;
            var validation = TaskReferenceValidator.Validate(
                info.Key ?? "", proposed, index.KnownKeys, index.DependsOnGraph,
                string.IsNullOrWhiteSpace(owningProject)
                    ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    : workbenches.KnownKeys(owningProject));

            if (!validation.IsValid)
                return Results.BadRequest(new
                {
                    error = "Invalid references",
                    errors = validation.Errors.Select(e => new
                    {
                        code = e.Code.ToString(),
                        kind = e.Kind,
                        target = e.Target,
                        message = e.Message
                    })
                });

            bool success;
            try { success = mutations.SetTaskReferences(jobId, proposed, watchPath, req?.ExpectedReferences); }
            catch (AgentStudio.Security.SecurityOperationException ex)
            { return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: ex.Status); }
            if (!success) return Results.NotFound();
            return Results.Ok(new
            {
                references = proposed,
                warnings = validation.Warnings.Select(w => new
                {
                    code = w.Code.ToString(),
                    kind = w.Kind,
                    target = w.Target,
                    message = w.Message
                })
            });
        });

        // Incremental and audited dependency edit. Add + remove in one request
        // is the atomic re-point used by an unsatisfiable-hold decision.
        group.MapPut("/{jobId}/waits-on", (string jobId, string? project, string? watchPath,
            EditTaskWaitsOnRequest req, HttpContext ctx,
            TaskScannerService scanner, TaskMutationService mutations,
            AgentStudio.Registry.ProjectRegistry projects) =>
        {
            if (req is null || string.IsNullOrWhiteSpace(req.Reason))
                return Results.BadRequest(new { error = "A reason is required for a waits-on edit." });
            if ((req.Add?.Count ?? 0) == 0 && (req.Remove?.Count ?? 0) == 0)
                return Results.BadRequest(new { error = "Add or remove at least one dependency." });

            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info == null) return Results.NotFound();
            var removed = (req.Remove ?? []).Where(key => !string.IsNullOrWhiteSpace(key))
                .Select(key => key.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var index = scanner.GetReferenceIndex();
            if (req.RequireCycleEdge)
            {
                if ((req.Add?.Count ?? 0) != 0 || removed.Count != 1)
                    return Results.BadRequest(new
                    {
                        error = "A cycle-edge decision must remove exactly one dependency and cannot add one.",
                    });

                var target = removed.Single();
                if (!WaitsOnEvaluator.IsCycleEdge(info.Key, target, index.DependsOnGraph))
                    return Results.Ok(new
                    {
                        waitsOn = info.References?.DependsOn ?? [],
                        changed = false,
                        cycleResolved = !WaitsOnEvaluator.SitsOnCycle(info.Key, index.DependsOnGraph),
                        message = "The cycle was already broken; no dependency was changed.",
                        warnings = Array.Empty<object>(),
                    });
            }

            var proposed = TaskReferenceValidator.Normalize((info.References ?? new TaskReferences()) with
            {
                DependsOn = (info.References?.DependsOn ?? [])
                    .Where(edge => !removed.Contains(edge.Key))
                    .Concat(req.Add ?? [])
                    .ToList(),
            });
            var validation = TaskReferenceValidator.Validate(
                info.Key ?? "", proposed, index.KnownKeys, index.DependsOnGraph);
            if (!validation.IsValid)
                return Results.BadRequest(new
                {
                    error = "Invalid waits-on edit",
                    errors = validation.Errors.Select(error => new
                    {
                        code = error.Code.ToString(),
                        kind = error.Kind,
                        target = error.Target,
                        message = error.Message,
                    }),
                });

            TaskJsonWriteStatus writeStatus;
            try { writeStatus = mutations.WriteTaskWaitsOn(
                jobId, req.Add ?? [], removed, req.Reason, OperatorActor(ctx), watchPath); }
            catch (AgentStudio.Security.SecurityOperationException ex)
            { return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: ex.Status); }
            if (writeStatus != TaskJsonWriteStatus.Persisted) return TaskWriteError(writeStatus);
            var cycleResolved = !req.RequireCycleEdge
                || !WaitsOnEvaluator.SitsOnCycle(
                    info.Key,
                    scanner.GetReferenceIndex().DependsOnGraph);
            return Results.Ok(new
            {
                waitsOn = proposed.DependsOn,
                changed = true,
                cycleResolved,
                message = req.RequireCycleEdge && cycleResolved
                    ? "The cycle is resolved."
                    : "The waits-on dependencies were updated.",
                warnings = validation.Warnings.Select(warning => new
                {
                    code = warning.Code.ToString(),
                    target = warning.Target,
                    message = warning.Message,
                }),
            });
        });

        // F34 reverse-index: tasks that reference this one. Optional ?kind=
        // narrows to a single relation (dependsOn / relatedTo / blockedBy /
        // supersedes / followUpOf / raisedFollowUps). Drives the detail-view "referenced by" list and the
        // "show dependents of X" board filter. A keyless task (pre-F33) can
        // never be referenced, so it returns an empty list.
        group.MapGet("/{jobId}/dependents", (string jobId, string? project, string? watchPath, string? kind,
            TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info == null) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(info.Key))
                return Results.Ok(Array.Empty<TaskReferenceLink>());

            var index = scanner.GetReferenceIndex();
            return Results.Ok(index.Dependents(info.Key, kind));
        });
    }

    // Before background writers and Git refreshers start, populate the same
    // signature gate that serves the default unpaged workspace board. Visibility
    // remains part of the signature, including on the very first HTTP request.
    internal static async Task WarmGroupedBoardAsync(IServiceProvider services, TaskIndexPublication publication)
    {
        if (services.GetRequiredService<BoardSourceSettings>().Mode == BoardSourceMode.TaskServer)
            return;
        var scanner = services.GetRequiredService<TaskScannerService>();
        using var pin = scanner.PinBoardRead(publication);
        var visible = publication.Live.Where(job => !job.Fixture).ToList();
        if (visible.Count == 0) return;
        await GroupedBodyAsync(scanner, publication, services.GetRequiredService<BoardCardProjector>(),
            services.GetRequiredService<BoardReadSignatureSource>(), services.GetRequiredService<BoardReadConcurrencyGate>(),
            services.GetRequiredService<CliRouter>(), services.GetRequiredService<TaskRunnerService>(),
            visible, visible, services.GetRequiredService<TaskListGitProjectionCache>().ReadFreshness(visible),
            GroupedVariant(false, true, false, "", ""), true, false, null, false, CancellationToken.None);
    }

    private static string GroupedVariant(bool fixtures, bool legacyReviewLane, bool completedSummary,
        string sourceVariant, string viewVariant)
        => $"fixtures={fixtures}&legacyReviewLane={legacyReviewLane}&completedSummary={completedSummary}{sourceVariant}{viewVariant}";

    private static async Task<BoardReadBody> GroupedBodyAsync(
        TaskScannerService scanner, TaskIndexPublication? publication, BoardCardProjector cards,
        BoardReadSignatureSource boardSignature, BoardReadConcurrencyGate boardReads,
        CliRouter router, TaskRunnerService runners, List<TaskInfo> raw, List<TaskInfo> scoped,
        GitProjectionFreshness gitFreshness, string variant, bool legacyReviewLane, bool completedSummary,
        StudioBoardWindow? window, bool brief, CancellationToken ct)
    {
        // The board poll was the single biggest response this API
        // produced (8.5 MB measured on Stable), and on an unchanged board every byte
        // of it is a byte the client already has. Everything up to here is a
        // cache read over an already scanned task set; the enrichment
        // lookups, the per-lane sort and the serialisation below run once
        // per signature, and a rebuilt body that matches the client's copy
        // still answers 304 because its tag is derived from its bytes.
        string signature;
        using (TaskSwitchTrace.Span("compose"))
            signature = BoardReadValidator.FormatETag(boardSignature.Compose(
                "tasks/grouped",
                variant,
                raw,
                gitFreshness,
                router,
                runners,
                completedSummary));

        byte[] BuildPayload()
        {
            var completed = raw.Where(job => job.State == TaskStates.Completed).ToList();
            var projectInputs = raw;
            if (completedSummary || (window is not null && completed.Count > 0))
            {
                projectInputs = raw.Where(job => job.State != TaskStates.Completed).ToList();
                if (!completedSummary && window is not null)
                {
                    var limit = window.Limit("completed", completed.Count, done: true);
                    projectInputs.AddRange(BoardCardSummary.OrderCompleted(completed.Select(job => (job, BoardCardSummary.Reference(job))))
                        .Take(limit).Select(row => row.Item));
                }
            }
            var jobs = TaskSwitchTrace.Run("body.project", () => cards.Project(projectInputs, eligibleWaiters: scoped));
            if (completedSummary && window is null) jobs.AddRange(completed);

            // Open lanes use their configured board sort. The completed
            // window needs every identity and date to compute totals, but
            // enriches only the cards that will be serialized.
            var lanes = TaskSwitchTrace.Run("body.sort", () => BoardCardSummary.GroupedLanes(cards.LaneSorter(jobs), legacyReviewLane));
            if (window is not null)
            {
                var enriched = lanes["completed"].ToDictionary(job => job.TaskKey, StringComparer.Ordinal);
                lanes["completed"] = completed.Select(job => enriched.GetValueOrDefault(job.TaskKey, job)).ToList();
            }
            return TaskSwitchTrace.Run("body.serialize", () => BoardCardSummary.SerializeGrouped(lanes, gitFreshness.GitStateAt, gitFreshness.Stale,
                job => completedSummary && job.State == TaskStates.Completed
                    ? BoardCardSummary.SerializeCompleted(job) : BoardCardSummary.Serialize(job), window, brief));
        }
        BoardReadBody body;
        using (TaskSwitchTrace.Span("body"))
            body = await boardReads.GetOrBuildAsync(signature, "tasks/grouped?" + variant, () =>
            {
                // The shared build may outlive this request; it pins its
                // own generation rather than relying on the request scope.
                using var buildPin = scanner.PinBoardRead(publication);
                return BuildPayload();
            }, ct);
        return body;
    }

    /// <summary>
    /// AGT-2817 - an operator override completes a card against the completion
    /// contract. The reason is stored on the card and shown wherever the card
    /// claims completion, so an empty one is refused at the boundary.
    /// </summary>
    internal static readonly string OverrideReasonRequired =
        "operatorOverride needs a written reason of at least "
        + $"{CompletionContractPolicy.MinimumOverrideReasonLength} characters. It is stored on the "
        + "card and shown wherever the card claims completion.";

    internal static readonly string OperatorAuthorityRequired =
        "operatorOverride needs project.cards.override in this project: the Admin or Owner role, "
        + "or for an operator session the Owner's approval of this request.";

    internal static readonly string ArchiveOverrideAuthorityRequired =
        "archiveOverride needs project.cards.override in this project: the Admin or Owner role, "
        + "or for an operator session the Owner's approval of this request.";

    /// <summary>
    /// The boundary checks of an <c>archiveOverride</c>. For an operator
    /// principal <see cref="OperatorArchivePolicy"/> checks the reason and the
    /// confirmation level under the claim gate (AGT-5883); everyone else needs
    /// <c>project.cards.override</c> and a usable reason here.
    /// </summary>
    private static IResult? CheckArchiveOverride(HttpContext context, string? project, MoveJobRequest request)
    {
        if (OperatorArchivePolicy.Applies(context, request, project)) return null;
        if (!ProjectAccessAuthorization.HoldsCardOverride(context, project))
            return OverridePermissionRefusal(ArchiveOverrideAuthorityRequired);
        return CompletionContractPolicy.IsUsableReason(request.Reason?.Trim()) ? null
            : Results.BadRequest(new { error = OverrideReasonRequired });
    }

    /// <summary>
    /// AGT-4782: the live run of a card, local or remote, or null. A local CLI
    /// execution or an unexpired run lease counts; a run whose completion is
    /// pending has ended and does not. A runner may hold the lease under the
    /// card's key, task key or id, so each is read.
    /// </summary>
    internal static string? LiveRun(TaskInfo card, TaskRunnerService runner, RunLeaseService leases)
    {
        if (runner.IsJobLive(card.Id, card.WatchPath)) return "local CLI run";
        return new[] { card.Key, card.TaskKey, card.Id }
            .Where(key => !string.IsNullOrWhiteSpace(key)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(key => leases.Peek(key!).Lease).FirstOrDefault(lease => lease is not null) is { } held
            ? $"run attempt {held.AttemptId ?? held.LeaseId} held by {held.RunnerName}" : null;
    }

    private static IResult OperatorParkResult(HttpContext context, OperatorParkOutcome outcome)
    {
        var card = outcome.Card;
        if (card is not null && outcome.Status is OperatorParkStatus.Done or OperatorParkStatus.Unchanged)
            context.Response.Headers.ETag = AgentStudio.Operator.OperatorCoordinationStore.Revision(card.FolderPath);
        return outcome.Status switch
        {
            OperatorParkStatus.Done or OperatorParkStatus.Unchanged => Results.Ok(new
            {
                key = card!.Key ?? card.Id,
                state = card.State,
                operatorPark = outcome.Park,
                wasParked = outcome.Park is null ? (bool?)(outcome.Status == OperatorParkStatus.Done) : null,
            }),
            OperatorParkStatus.NotFound => Results.NotFound(),
            OperatorParkStatus.Busy => Results.Conflict(new { error = "card-park-busy", message = outcome.Message }),
            OperatorParkStatus.RunLive => Results.Conflict(new { error = "run-live", message = outcome.Message }),
            OperatorParkStatus.Terminal => Results.Conflict(new { error = "card-terminal", message = outcome.Message }),
            _ => TaskWriteError(outcome.Write),
        };
    }

    private static IResult ExclusiveMarkResult(HttpContext context, ExclusiveMarkOutcome outcome)
    {
        var card = outcome.Card;
        if (card is not null && outcome.Status is ExclusiveMarkStatus.Done or ExclusiveMarkStatus.Unchanged)
            context.Response.Headers.ETag = AgentStudio.Operator.OperatorCoordinationStore.Revision(card.FolderPath);
        return outcome.Status switch
        {
            ExclusiveMarkStatus.Done or ExclusiveMarkStatus.Unchanged => Results.Ok(new
            {
                key = card!.Key ?? card.Id,
                state = card.State,
                exclusive = outcome.Mark,
                changed = outcome.Status == ExclusiveMarkStatus.Done,
            }),
            ExclusiveMarkStatus.NotFound => Results.NotFound(),
            ExclusiveMarkStatus.Busy => Results.Conflict(new { error = "card-exclusive-busy", message = outcome.Message }),
            ExclusiveMarkStatus.Terminal => Results.Conflict(new { error = "card-terminal", message = outcome.Message }),
            ExclusiveMarkStatus.ReadOnly => Results.Conflict(new { error = "card-read-only", message = outcome.Message }),
            _ => TaskWriteError(outcome.Write),
        };
    }

    internal static IResult TaskWriteError(TaskJsonWriteStatus status) => status switch
    {
        TaskJsonWriteStatus.Missing => Results.NotFound(),
        TaskJsonWriteStatus.Failed => Results.Json(new
        {
            error = "task-write-failed",
            message = "The card could not be saved.",
        }, statusCode: StatusCodes.Status500InternalServerError),
        TaskJsonWriteStatus.Uncertain => Results.Conflict(new
        {
            error = "task-write-uncertain",
            message = "The change may already be on disk. Reload the card before retrying.",
        }),
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Expected an unsuccessful task write."),
    };

    private static string? AttemptStateName(AttemptLifecycleState? state) =>
        state?.ToString().ToLowerInvariant();

    /// <summary>
    /// The typed refusal of an override without <c>project.cards.override</c>.
    /// The code stays <c>operator-authority-required</c>, which the acceptance
    /// form already shows with the server's words.
    /// </summary>
    private static IResult OverridePermissionRefusal(string message)
        => Results.Json(new { error = "operator-authority-required", message, permission = IamPermissions.ProjectCardsOverride },
            statusCode: StatusCodes.Status403Forbidden);

    internal static IResult? CheckAcceptanceOverride(HttpContext context, string? project, string? reason)
    {
        if (!CompletionContractPolicy.IsUsableReason(reason?.Trim()))
            return Results.BadRequest(new { error = OverrideReasonRequired });
        return ProjectAccessAuthorization.HoldsCardOverride(context, project)
            ? null : OverridePermissionRefusal(OperatorAuthorityRequired);
    }

    /// <summary>The project of the card an override addresses; blank when the card is unknown, which fails closed.</summary>
    private static string? OverrideProject(TaskScannerService scanner, string jobId, string? watchPath)
        => scanner.FindJob(jobId, watchPath)?.ProjectName;

    internal static IResult ProductMoveRefusal(string? currentState, string? targetState)
    {
        var message = currentState == TaskStates.HumanReview && targetState == TaskStates.Ready
            ? "Your role can accept this card but cannot move it back to Ready; ask a project Admin or Owner to send it back."
            : "Your role cannot move this card to that lane; ask a project Admin or Owner to make the move.";
        return Results.Json(new { code = "product-move-forbidden", message },
            statusCode: StatusCodes.Status403Forbidden);
    }

    internal static IResult? CheckCardWriteCoordination(HttpContext context, TaskInfo card,
        AgentStudio.Operator.OperatorCoordinationStore attention, bool requireRevision)
    {
        var apiToken = context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem]
            is ServiceAccountPrincipal { Origin: ServiceAccountOrigins.ApiToken };
        if (apiToken && attention.Current(card.TaskKey)?.Holder != AgentStudio.Operator.OperatorEndpoints.Actor(context))
            return Results.Conflict(new { error = "attention-lease-required" });
        if (!apiToken && !requireRevision) return null;
        if (context.Request.Headers.IfMatch.Count == 0)
            return Results.Json(new { error = "card-revision-required" }, statusCode: StatusCodes.Status428PreconditionRequired);
        return context.Request.Headers.IfMatch.ToString() == AgentStudio.Operator.OperatorCoordinationStore.Revision(card.FolderPath)
            ? null : Results.Json(new { error = "stale-card-revision" }, statusCode: StatusCodes.Status412PreconditionFailed);
    }

    internal static string OperatorActor(HttpContext context)
    {
        if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal account)
            return account.ActorId;
        if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human)
            return TimelineActors.Human(human.User.DisplayName);
        var clientId = context.Items["ClientId"] as string
            ?? context.Request.Headers["X-Client-Id"].FirstOrDefault();
        return TimelineActors.Human(clientId ?? string.Empty);
    }


    /// <summary>
    /// AGT-2795: the decider identity for a decision-card write. Unlike
    /// <see cref="OperatorActor"/> this returns the raw client id (not a
    /// <c>human:</c>-prefixed timeline actor), because it is stored as the
    /// decision record's author and the timeline layer re-wraps it.
    /// </summary>
    private static string DecisionActor(HttpContext context) =>
        context.Items["ClientId"] as string
        ?? context.Request.Headers["X-Client-Id"].FirstOrDefault()
        ?? DecisionDeciders.Operator;

    /// <summary>Maps a <see cref="DecisionCardOutcome"/> to an HTTP result.</summary>
    private static IResult DecisionResult(DecisionCardOutcome outcome) => outcome.Status switch
    {
        DecisionCardStatus.Success => Results.Ok(new
        {
            decision = outcome.Decision,
            targetState = outcome.TargetState,
        }),
        DecisionCardStatus.NotFound => Results.NotFound(),
        DecisionCardStatus.NotDecision => Results.BadRequest(new { error = "This card is not a decision card." }),
        DecisionCardStatus.Forbidden => Results.Json(new { error = outcome.Message }, statusCode: StatusCodes.Status403Forbidden),
        DecisionCardStatus.Conflict => Results.Conflict(new { error = outcome.Message ?? "The decision is not in a valid state for this action." }),
        DecisionCardStatus.InvalidRequest => Results.BadRequest(new
        {
            error = "Invalid decision",
            errors = (outcome.Errors ?? []).Select(e => new { code = e.Code.ToString(), message = e.Message }),
        }),
        _ => Results.StatusCode(500),
    };

    private static IResult InvalidShortVersion() => Results.BadRequest(new
    {
        error = "invalid-short-version", field = "shortVersion",
        message = "Use plain text with at most 280 characters and three sentences.",
    });

    private static IResult SummaryTooLong() => Results.BadRequest(new
    {
        error = TaskSummaryText.TooLongCode, field = "summary", message = TaskSummaryText.TooLongMessage,
    });

    /// <summary>
    /// The handler of <c>POST /api/tasks/{jobId}/move</c>. Chat action
    /// proposals (CH-7) call it with the approving person's request, so a chat
    /// move passes the same product-role, override and lane checks as the board.
    /// A confirmed Dossier answer (AGT-5556) calls it too and passes
    /// <paramref name="beforeMove"/>, which runs under the claim gate, and the
    /// <paramref name="operationId"/> of the lane-change row.
    /// </summary>
    internal static async Task<IResult> MoveRouteAsync(string jobId, ResolvedTaskProject? project, MoveJobRequest req,
        HttpContext ctx,
        TaskTransitionService transitions,
        TaskScannerService scanner,
        RunLeaseService leases,
        AttemptAuthorityService authority,
        TimelineLog timeline,
        AgentStudio.Gates.BatchIsolationGuard isolation,
        CancellationToken ct,
        Func<TaskInfo, Task<IResult?>>? beforeMove = null, string? operationId = null)
    {
        var watchPath = project?.WatchPath;
        if (ContributorAccessPolicy.IsProductSession(ctx)
            && !ContributorAccessPolicy.AllowsTransition(scanner.FindJob(jobId, watchPath)?.State,
                req.TargetState, req.OperatorOverride, req.ArchiveOverride))
            return ProductMoveRefusal(scanner.FindJob(jobId, watchPath)?.State, req.TargetState);
        var validation = ValidateTargetState(req.TargetState);
        if (validation != null) return validation;
        if (req.OperatorOverride && req.TargetState != TaskStates.Completed)
            return Results.BadRequest(new { error = "operatorOverride is valid only for a move to 6-completed." });
        // AGT-2817: an override is a claim the card will carry and show.
        // It needs a written reason, checked here at the boundary.
        if (req.OperatorOverride && CheckAcceptanceOverride(ctx, project?.Id ?? OverrideProject(scanner, jobId, watchPath),
                req.Reason) is { } refusal)
            return refusal;
        if (req.ArchiveOverride && req.TargetState != TaskStates.Archive)
            return Results.BadRequest(new { error = "archiveOverride is valid only for a move to 7-archive." });
        if (req.ArchiveOverride && CheckArchiveOverride(ctx, project?.Id ?? OverrideProject(scanner, jobId, watchPath),
                req) is { } archiveRefusal)
            return archiveRefusal;

        return await MoveOperatorWithRunIntentAsync(jobId, watchPath, req, ctx,
            transitions, scanner, leases, authority, timeline, isolation, ct,
            beforeMove: beforeMove, operationId: operationId);
    }

    internal static async Task<IResult> CreateTask(
        CreateTaskRequest req,
        HttpContext ctx,
        TaskMutationService mutations,
        AgentStudio.Registry.ProjectRegistry projects,
        AgentStudio.Registry.ComponentRoutingService routing,
        AgentStudio.Tags.AreaRegistryService areas,
        ModelRoutingPolicyRegistry modelRouting,
        IModelRoutingModeProvider routingMode,
        CliRouter cliRouter,
        QuotaAdmissionService quotaAdmission,
        AgentStudio.Tags.AutoTagCreationWorker autoTag,
        IConfiguration configuration,
        CancellationToken ct)
    {
        if (!CardShortVersion.Valid(req.ShortVersion)) return InvalidShortVersion();
        if (TaskSummaryText.IsTooLong(req.Summary)) return SummaryTooLong();
        if (req.CompatibilityFields?.Keys.Any(key =>
            string.Equals(key, "epicId", StringComparison.OrdinalIgnoreCase)) == true)
        {
            ctx.Response.Headers["Deprecation"] = "true";
            ctx.Response.Headers.Warning = "299 - \"epicId is deprecated and ignored\"";
        }
        // The Product role's lane and run-control limits apply per project:
        // a Developer binding elsewhere does not lift them here.
        var requestedProject = string.IsNullOrWhiteSpace(req.Project) ? req.WatchPath : req.Project;
        var productUser = ProjectAccessAuthorization.IsProductRoleIn(ctx, requestedProject)
            ? (ctx.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal)?.User
            : null;
        if (productUser is not null)
        {
            if (req.MagazineDeliverable is not null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var effectiveState = string.IsNullOrWhiteSpace(req.TargetState)
                ? TaskKinds.IsDecision(req.Kind) ? TaskStates.Preparation : TaskStates.Backlog
                : req.TargetState;
            if (effectiveState is not (TaskStates.Backlog or TaskStates.Ready))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            req = ContributorAccessPolicy.ForProductCreate(req, productUser.Id);
        }
        if (!AgentStudio.Dispatch.DispatchSourceMetadata.Valid(req))
            return Results.BadRequest(new { error = "Use a nonempty wave id of at most 200 characters and at most 200 repository-relative cited paths." });
        if (string.IsNullOrWhiteSpace(req.Title))
            return Results.BadRequest("Title is required");
        if (req.Kind is not null && !TaskKinds.All.Contains(req.Kind.Trim(), StringComparer.OrdinalIgnoreCase))
            return Results.BadRequest(new { error = "kind must be task or decision." });
        if (TaskKinds.IsDecision(req.Kind))
        {
            var errors = DecisionCardPolicy.ValidateContent(req.Decision);
            if (errors.Count > 0)
                return Results.BadRequest(new { error = "Invalid decision card", errors });
            if (req.TargetState is not null && req.TargetState != TaskStates.Preparation)
                return Results.BadRequest(new { error = "Decision cards must start in 1-preparation." });
        }
        if (configuration.GetValue("DeliveryChain:Guarded", true)
            && AcceptanceIntegrationPolicy.IsIntegrationRequiredAtCreation(req)
            && req.TargetState is (TaskStates.HumanReview or TaskStates.Completed or TaskStates.Archive))
            return Results.BadRequest(new { error = "Create the card in an earlier lane, then complete its integration and review before entering a protected lane." });

        // A networked human principal is the initiating identity. The
        // attribution header must never override the authenticated user.
        if (ctx.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human)
        {
            if (!ProjectAccessAuthorization.AllowsTasks(ctx, [requestedProject], IamPermissions.ProjectCardsWrite, projects))
                return Results.Json(new { error = "project-scope-denied", message = "This account is not a member of the requested project." }, statusCode: StatusCodes.Status403Forbidden);
            req = req with { OwnerClientId = human.User.Id };
        }
        else if (string.IsNullOrWhiteSpace(req.OwnerClientId))
        {
            var headerOwner = ctx.Request.Headers["X-Client-Id"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(headerOwner))
            {
                req = req with { OwnerClientId = headerOwner };
            }
        }


        AgentStudio.Registry.ComponentRoutingResolution? resolvedRouting = null;
        if (req.Routing != null)
        {
            var routingRequest = req.Routing with
            {
                NavigationProjectId = string.IsNullOrWhiteSpace(req.Routing.NavigationProjectId)
                    ? req.Project
                    : req.Routing.NavigationProjectId,
            };
            resolvedRouting = routing.Resolve(routingRequest);
            if (resolvedRouting.RequiresQuestion || resolvedRouting.PrimaryProject == null)
            {
                return Results.Conflict(new
                {
                    error = "Task ownership must be resolved before creation.",
                    routing = resolvedRouting,
                });
            }
            if (productUser is not null
                && !ProjectAccessAuthorization.Allows(productUser, resolvedRouting.StorageProjectId, projects))
                return Results.Json(new { error = "project-scope-denied", message = "This account is not a member of the destination project." }, statusCode: StatusCodes.Status403Forbidden);
            if (!string.IsNullOrWhiteSpace(req.RequestedTaskPrefix)
                && !string.Equals(req.RequestedTaskPrefix, resolvedRouting.AllowedTicketPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return Results.BadRequest(new
                {
                    error = $"Task prefix '{req.RequestedTaskPrefix}' is not valid for destination project {resolvedRouting.StorageProjectId}; expected '{resolvedRouting.AllowedTicketPrefix}'.",
                    routing = resolvedRouting,
                });
            }

            // Routing may move the card to another project; that one must
            // grant the same permission and lane limit.
            if (ctx.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal
                && (!ProjectAccessAuthorization.AllowsTasks(ctx, [resolvedRouting.StorageProjectId], IamPermissions.ProjectCardsWrite, projects)
                    || (ProjectAccessAuthorization.IsProductRoleIn(ctx, resolvedRouting.StorageProjectId)
                        && req.TargetState is not (null or TaskStates.Backlog or TaskStates.Ready))))
                return Results.Json(new { error = "project-scope-denied", message = "This account cannot create cards in the routed project." }, statusCode: StatusCodes.Status403Forbidden);
            var prompt = AppendDeliveryAcceptanceCriteria(req.PromptMarkdown, resolvedRouting);
            req = req with
            {
                Project = resolvedRouting.StorageProjectId,
                WatchPath = "",
                PromptMarkdown = prompt,
                RequestedTaskPrefix = resolvedRouting.AllowedTicketPrefix,
            };
        }

        var destination = mutations.ResolveCreationProject(req);
        if (req.TriggeredBy is { } triggeredBy)
        {
            if (destination is null || StudioDecisionEndpoints.ResolveTrigger(ctx, triggeredBy) is not { } trigger)
                return Results.NotFound(new { error = "decision-not-found" });
            req = req with { TriggeredBy = trigger };
        }
        if (destination is not null && req.Tags is { Count: > 0 })
        {
            var validation = areas.ValidateTags(destination.Name, req.Tags);
            var unknown = validation.Unknown.ToHashSet(StringComparer.OrdinalIgnoreCase);
            req = req with { Tags = validation.TagIds.Where(id => !unknown.Contains(id)).ToList() };
        }

        TaskImprovement? improvement = null;
        if (destination is not null && req.Improvement is { } requestedImprovement)
        {
            var decision = ctx.RequestServices.GetRequiredService<AgentStudio.Improvements.ImprovementEffectService>()
                .Decide(projects.FindByStorageLocation(destination.Path)?.Id, requestedImprovement);
            if (decision.Refusal is { } refusal) return Results.BadRequest(refusal);
            improvement = decision.Improvement;
        }

        var modelExplicit = !string.IsNullOrWhiteSpace(req.Model) && req.ModelExplicit != false;
        var thinkingExplicit = !string.IsNullOrWhiteSpace(req.ThinkingLevel) && req.ThinkingLevelExplicit != false;
        var requestedCli = mutations.ResolveCreationCli(req);
        var clientRoute = mutations.ResolveCreationClientRoute(req, requestedCli);
        if (!ModelRoutingPolicyRegistry.UsesDial(requestedCli) && clientRoute.Model is not null && !modelExplicit
            && (!thinkingExplicit || req.ThinkingLevel is not null))
        {
            req = req with
            {
                Model = clientRoute.Model,
                ThinkingLevel = thinkingExplicit ? req.ThinkingLevel : clientRoute.ThinkingLevel,
                ModelExplicit = false,
                ThinkingLevelExplicit = thinkingExplicit,
            };
        }
        else if ((!modelExplicit || !thinkingExplicit)
            && CliTypes.IsValid(requestedCli))
        {
            try
            {
                // AGT-3709: a cold catalogue starts the CLI in a PTY; create
                // never waits for that and answers from the registry instead.
                var catalogue = ModelRoutingPolicyRegistry.UsesDial(requestedCli)
                    ? null : await RequestPathModelCatalogue.GetAsync(cliRouter, requestedCli!, ct);
                var recommendation = modelRouting.RecommendCard(new TaskInfo
                {
                    CliType = requestedCli,
                    Title = req.Title,
                    TaskType = TaskTypes.Normalize(req.TaskType),
                    Mode = TaskModes.Normalize(req.Mode),
                    Tags = req.Tags ?? [],
                    EstimatedSize = modelRouting.EstimateSizeFromSavedTags(req.Tags),
                }, req.PromptMarkdown ?? "", routingMode.EconomyMode, catalogue);
                var effectiveModel = modelExplicit ? req.Model : recommendation.Model;
                var effectiveThinking = thinkingExplicit
                    ? req.ThinkingLevel
                    : string.Equals(effectiveModel, recommendation.Model, StringComparison.OrdinalIgnoreCase)
                        ? recommendation.ThinkingLevel
                        : ModelMetadataRegistry.ResolveThinkingLevel(
                            requestedCli,
                            effectiveModel,
                            recommendation.ThinkingLevel);
                req = req with
                {
                    Model = effectiveModel,
                    ThinkingLevel = effectiveThinking,
                    ModelExplicit = modelExplicit,
                    ThinkingLevelExplicit = thinkingExplicit,
                };
                if (!modelExplicit)
                {
                    var selection = quotaAdmission.Plan(new QuotaAdmissionRequest(
                        requestedCli, req.Model, req.ThinkingLevel,
                        req.Project, 0, "card-creation"));
                    if (selection is { ShouldLaunch: true, IsFallback: true })
                        req = req with
                        {
                            CliType = selection.CliType,
                            Model = selection.Model,
                            ThinkingLevel = selection.ThinkingLevel,
                        };
                }
            }
            catch (Exception ex)
            {
                // Creation stays available when a live CLI catalogue is
                // temporarily unavailable. The pre-run qualification step
                // retries the same policy before execution.
                SilentCatch.Note(ex, "TaskCrudEndpoints: create-time model policy preview unavailable");
            }
        }

        MagazineDeliverableDeclaration? declaration = null;
        if (req.MagazineDeliverable is { } magazine)
        {
            if (!MagazineDeliverableContract.IsResearch(req.Mode, req.Kind)
                || req.TargetState is TaskStates.Completed or TaskStates.Archive)
                return Results.BadRequest(new { error = "Declare a Magazine destination on a research card before acceptance." });
            var destinationProject = string.IsNullOrWhiteSpace(req.Project) ? req.WatchPath : req.Project;
            if (!ProjectAccessAuthorization.AllowsTasks(ctx, [destinationProject], IamPermissions.ProjectCardsWrite, projects))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var resolved = ResearchMagazineDeliverable.Authorize(ctx, magazine, projects,
                ctx.RequestServices.GetRequiredService<AgentStudio.Registry.WorkspaceRegistry>(),
                ctx.RequestServices.GetRequiredService<AgentStudio.TeamMembers.TeamMemberCatalogue>());
            if (resolved.Refusal is { } refusal) return refusal;
            declaration = new(resolved.Scope!.ToString(), magazine.Slug ?? "", magazine.TeamMemberId,
                magazine.RoleId, magazine.ReportingWindow, ResearchMagazineDeliverable.Actor(ctx), DateTimeOffset.UtcNow)
            {
                ExpectedRevision = magazine.ExpectedRevision, MatchRevision = magazine.MatchRevision,
            };
        }
        var jobId = destination is null ? null : mutations.CreateJobWithMagazineDeclaration(req, declaration, destination, improvement);
        if (jobId is not null) autoTag.Wake();
        // `taskKey` is the stable card key clients address the card by; `id` stays the folder id.
        return jobId is null
            ? Results.Conflict("Job already exists or invalid input")
            : Results.Ok(new { id = jobId, taskKey = mutations.CreatedTaskKey(jobId, destination!), routing = resolvedRouting });
    }

    internal static string? AppendDeliveryAcceptanceCriteria(
        string? prompt,
        AgentStudio.Registry.ComponentRoutingResolution route)
    {
        if (route.ConsumerProjects.Count == 0 && route.DeploymentSteps.Count == 0) return prompt;
        var sb = new System.Text.StringBuilder(prompt?.TrimEnd() ?? "");
        if (sb.Length > 0) sb.AppendLf().AppendLf();
        sb.AppendLf("## Ownership and delivery acceptance criteria");
        sb.AppendLf();
        sb.AppendLf($"- Primary implementation: {route.PrimaryProject!.Id} ({route.PrimaryProject.ShortCode}), repository/package `{route.Repository ?? route.PackageOrModule ?? "unspecified"}`.");
        if (route.ConsumerProjects.Count > 0)
            sb.AppendLf($"- Integrate in consumer project(s): {string.Join(", ", route.ConsumerProjects.Select(p => $"{p.Id} ({p.ShortCode})"))}.");
        foreach (var step in route.DeploymentSteps) sb.AppendLf($"- {step.Trim().TrimEnd('.')}.");
        if (route.Environments.Count > 0)
            sb.AppendLf($"- Verify integration in: {string.Join(", ", route.Environments)}.");
        sb.AppendLf($"- Routing evidence: {string.Join("; ", route.Evidence)} (mapping {route.MappingId ?? "local"} v{route.MappingVersion?.ToString() ?? "1"}).");
        return sb.ToString();
    }

    /// <summary>
    /// Validates the target state for move/state endpoints. Returns null on
    /// success. Surfaces a directed error when the caller used a pre-ADR-0025
    /// numbered lane name (<c>4-review</c>, <c>5-completed</c>,
    /// <c>6-archive</c>) so client code can be migrated without guessing.
    /// </summary>
    private static IResult? ValidateTargetState(string targetState)
    {
        if (TaskStates.All.Contains(targetState)) return null;

        if (TaskStates.NumberedLegacyMap.TryGetValue(targetState, out var newName))
        {
            return Results.BadRequest(
                $"Lane '{targetState}' was renamed in ADR-0025. " +
                $"Use '{newName}' instead. Full lane order: {string.Join(", ", TaskStates.All)}.");
        }

        return Results.BadRequest($"Invalid state. Allowed: {string.Join(", ", TaskStates.All)}");
    }

    /// <summary>
    /// Surfaces the background Git-index freshness stamp on a response whose
    /// body shape is a bare array (<c>GET /api/tasks</c>) or otherwise not
    /// worth widening, so a client can still show "as of" without a wire
    /// contract change. <c>GET /api/tasks/grouped</c> carries the same values
    /// as body fields as well, since its response is already an object.
    /// </summary>
    private static Func<string, bool> ProjectVisible(HttpContext context, AgentStudio.Registry.ProjectRegistry projects)
        => projectName => ProjectAccessAuthorization.ShowsProject(context, projectName, projects);

    private static string ReviewAuthorityKey(TaskInfo card) => TaskIdentity.AuthorityKey(card);

    private static void ApplyBoardStateHeaders(HttpContext context, TaskIndexPublication? publication)
    {
        context.Response.Headers[RestoredBoard.StateHeader] = RestoredBoard.Ready;
        if (publication is not null)
            context.Response.Headers[RestoredBoard.GenerationHeader] =
                publication.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void ApplyGitStateHeaders(HttpContext context, GitProjectionFreshness freshness)
    {
        if (freshness.GitStateAt is { } at)
            context.Response.Headers["X-Git-State-At"] = at.ToString("O");
        context.Response.Headers["X-Git-State-Stale"] = freshness.Stale ? "true" : "false";
    }
}

/// <summary>
/// AGT-2069 — body for <c>POST /api/tasks/{id}/planning-closure</c>.
/// <see cref="Declared"/> true records a deliberate "no follow-up intended"
/// declaration (with an optional <see cref="Reason"/>); false clears it.
/// </summary>
public sealed record SetPlanningClosureRequest(bool Declared, string? Reason, string? DeclaredBy);

public sealed record OlderBriefDeliveryDecisionRequest(string Decision);
public sealed record SetReviewPriorityRequest(string Priority);

public sealed record TaskReferenceStatusRequest(IReadOnlyList<string>? Keys);

public sealed record TaskReferenceStatusResponse(IReadOnlyList<TaskReferenceStatusItem> Items);

public sealed record TaskReferenceStatusItem(
    string Key,
    bool Exists,
    string? TaskKey,
    string? Title,
    string? Lane,
    string ProjectId,
    string ProjectName,
    string? ProjectColor,
    TaskMergeSignal? Merge,
    string? ReviewGrade)
{
    public static TaskReferenceStatusItem Ghost(string key, string projectId, string projectName, string? projectColor) =>
        new(key, false, null, null, null, projectId, projectName, projectColor, null, null);
}
