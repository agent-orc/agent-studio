

using AgentStudio.DecisionRecords;
using AgentStudio.TaskServer.Contracts;
using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Tasks;

/// <summary>
/// CLI execution surface for one job: <c>start</c>, <c>stop</c>,
/// <c>continue</c>, the <c>output</c> buffer the protocol pane polls,
/// the session-event log that drives the "session continued / lost"
/// chip, and the manual <c>summary/regenerate</c> + <c>context-usage/refresh</c>
/// triggers. All routes funnel through <see cref="TaskRunnerService"/>;
/// this file is the HTTP shell.
/// </summary>
public static class TaskRunnerEndpoints
{
    public static void MapTaskRunnerEndpoints(this RouteGroupBuilder group)
    {
        var pricing = ((IEndpointRouteBuilder)group).ServiceProvider.GetRequiredService<ITokenPricing>();
        group.MapPost("/{jobId}/start", async (string jobId, string? project, string? watchPath, StartJobRequest? req, TaskRunnerService runner, TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects, CancellationToken ct) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var job = scanner.FindJob(jobId, watchPath);
            if (job == null)
                return Results.NotFound(new { error = "Job not found" });

            if (job.State is not (TaskStates.Ready or TaskStates.Progress))
                return Results.BadRequest(new { error = $"Job is in state '{job.State}' - only jobs in 'ready' or 'progress' can be started" });

            try
            {
                var resp = await runner.StartJobAsync(jobId, watchPath, req?.Model, req?.CliType, req?.ThinkingLevel, ct);
                return resp.Status is "queued" or "saved"
                    ? Results.Accepted(value: resp)
                    : Results.Ok(resp);
            }
            catch (TaskOperationException ex)
            {
                if (ex.Message.StartsWith(RemoteExecutionRequirement.Code, StringComparison.Ordinal))
                    return Results.Json(new { code = RemoteExecutionRequirement.Code, error = ex.Message }, statusCode: ex.Status);
                return Results.Json(new { error = ex.Message }, statusCode: ex.Status);
            }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        // Stop works for both execution locations. An active local CLI is
        // signalled directly. Without a local process, the request is recorded
        // for the held attempt; its owner observes it at the next boundary,
        // salvages, and hands back with outcome 'Stopped' (AGT-2870). Before
        // this, a remote run answered 404 and the only way to stop it was to
        // kill the process on the host by hand.
        group.MapPost("/{jobId}/stop", (
            string jobId,
            string? project,
            string? watchPath,
            string? reason,
            string? commandId,
            TaskRunnerService runner,
            TaskScannerService scanner,
            RunLeaseService leases,
            RemoteRunStopRequestStore stops,
            TimelineLog timeline,
            AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            // 'reason' is a hint that travels into RunStatusClassifier so the
            // resulting CliExecution.Status reads as 'stopped' instead of
            // 'failed'. UI sends 'followup' for Pause & Send so the next
            // continue does not look like a crash recovery; everything else
            // (manual Pause button, no value) is a UserStop. Unknown values
            // fall back to UserStop rather than rejecting the request.
            var parsed = (reason ?? "user").Trim().ToLowerInvariant() switch
            {
                "followup" or "followup-pause" => RunStopReason.FollowupPause,
                "watchdog" => RunStopReason.Watchdog,
                _ => RunStopReason.UserStop
            };
            var info = scanner.FindJob(jobId, watchPath);
            if (info is null) return Results.NotFound(new { error = "Job not found" });
            var authorityKey = TaskIdentity.AuthorityKey(info);
            if (commandId?.Trim().Length > 128)
                return Results.BadRequest(new { error = "Stop command id is too long." });

            if (!string.IsNullOrWhiteSpace(commandId) && stops.GetReceipt(commandId.Trim()) is { } replay)
            {
                if ((!string.Equals(replay.TaskKey, authorityKey, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(replay.TaskKey, info.TaskKey, StringComparison.OrdinalIgnoreCase))
                    || !string.Equals(replay.Reason, RemoteRunStopReasons.From(parsed), StringComparison.Ordinal))
                    return Results.Conflict(new { error = "Stop command id is bound to different input." });
                if (replay.TerminalAtUtc is null)
                    replay = stops.ReconcileWithLease(replay, leases.Peek(replay.TaskKey));
                return Results.Accepted(value: StopReceipt(replay));
            }

            // The local holder uses this gate during launch and release. Keep
            // process signalling, lease inspection, and the durable record in
            // one critical section so a stop cannot pass a pending launch.
            var stopGate = leases.LocalStopGate(authorityKey);
            stopGate.Wait();
            try
            {
                var localProcessStopped = runner.StopJob(jobId, watchPath, parsed);
                var heldLease = leases.Peek(authorityKey);
                if (heldLease.Outcome != "Held" && !string.Equals(authorityKey, info.TaskKey, StringComparison.OrdinalIgnoreCase))
                    heldLease = leases.Peek(info.TaskKey);
                var dispatch = RemoteRunStopPolicy.Decide(new RunStopFacts(
                    localProcessStopped,
                    string.Equals(heldLease.Outcome, "Held", StringComparison.OrdinalIgnoreCase)));
                if (dispatch != RunStopDispatch.RemoteStopRequested)
                    return dispatch == RunStopDispatch.StoppedLocally
                        ? Results.Ok()
                        : Results.Conflict(new { error = "No running attempt holds this task." });

                var lease = heldLease.Lease;
                if (lease is null || string.IsNullOrWhiteSpace(lease.AttemptId)) return Results.Conflict(new { error = "No current attempt holds this task." });
                RemoteRunStopRequest request;
                try
                {
                    request = stops.Record(
                        lease.TaskKey,
                        RemoteRunStopReasons.From(parsed),
                        lease.AttemptId,
                        lease.RunnerName ?? lease.RunnerId,
                        lease.FencingToken,
                        commandId,
                        lease.RunnerId);
                    request = stops.ReconcileWithLease(request, leases.Peek(lease.TaskKey));
                }
                catch (InvalidOperationException ex)
                {
                    return Results.Conflict(new { error = ex.Message });
                }
                if (request.TerminalAtUtc is not null)
                    return Results.Conflict(StopReceipt(request));
                timeline.Append(
                    info.FolderPath,
                    TimelineEventKinds.RemoteStopRequested,
                    TimelineActors.Human(string.Empty),
                    $"Stop requested for the run on {lease?.RunnerName ?? lease?.RunnerId ?? "the assigned host"}.",
                    runId: lease?.AttemptId,
                    details: new Dictionary<string, string>
                    {
                        ["reason"] = request.Reason,
                        ["runnerId"] = lease?.RunnerId ?? string.Empty,
                    });
                return Results.Accepted(value: StopReceipt(request));
            }
            finally { stopGate.Release(); }
        });

        group.MapGet("/{jobId}/stop/{commandId}", (
            string jobId,
            string commandId,
            string? project,
            string? watchPath,
            TaskScannerService scanner,
            RemoteRunStopRequestStore stops,
            AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info is null) return Results.NotFound();
            var receipt = stops.GetReceipt(commandId);
            return receipt is not null
                && (string.Equals(receipt.TaskKey, TaskIdentity.AuthorityKey(info), StringComparison.OrdinalIgnoreCase)
                    || string.Equals(receipt.TaskKey, info.TaskKey, StringComparison.OrdinalIgnoreCase))
                ? Results.Ok(receipt)
                : Results.NotFound();
        });

        // AGT-3582: the run base a continue round would start from, read only,
        // for the task detail's Continue form.
        group.MapGet("/{jobId}/continue/base", (string jobId, string? project, string? watchPath, TaskRunnerService runner, AgentStudio.Registry.ProjectRegistry projects, TaskScannerService scanner) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info is null) return Results.NotFound(new { error = "Task not found." });
            return Results.Ok(new { @base = runner.PreviewContinueBase(info) });
        });

        group.MapPost("/{jobId}/continue", (string jobId, string? project, string? watchPath, ContinueJobRequest req, TaskRunnerService runner, AgentStudio.Registry.ProjectRegistry projects, MonolithOrchestrationStore orchestration, TaskScannerService scanner, AgentStudio.Gates.BatchIsolationGuard isolation, HttpContext context, CancellationToken ct) =>
            ContinueRouteAsync(jobId, ResolveWatchPath(projects, project, watchPath), req, runner, orchestration, scanner, isolation, context, ct))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        group.MapPost("/{jobId}/preview-feedback", async (
            string jobId, string? project, string? watchPath, HttpContext context,
            TaskScannerService scanner, TaskMutationService mutations, TaskRunnerService runner,
            AgentStudio.Registry.ProjectRegistry projects, AgentStudio.Gates.BatchIsolationGuard isolation,
            CancellationToken ct) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            if (scanner.FindJob(jobId, watchPath) is not { } card) return Results.NotFound();
            if (isolation.Find(card) is { } isolating)
                return Results.Json(AgentStudio.Gates.BatchIsolationGuardPolicy.Body(isolating),
                    statusCode: StatusCodes.Status409Conflict);
            if (!context.Request.HasFormContentType)
                return Results.BadRequest(new { error = "A screenshot crop and comment are required." });

            var form = await context.Request.ReadFormAsync(ct);
            var comment = form["comment"].ToString();
            var address = form["previewAddress"].ToString();
            var selector = form["selector"].ToString();
            var error = PreviewFeedbackPrompt.Validate(comment, address, selector);
            if (error is not null) return Results.BadRequest(new { error });

            var crop = form.Files["crop"];
            if (crop is null || crop.Length is <= 0 or > 8_000_000
                || crop.ContentType is not ("image/png" or "image/jpeg" or "image/webp"))
                return Results.BadRequest(new { error = "A PNG, JPEG, or WebP crop under 8 MB is required." });

            using var bytes = new MemoryStream();
            await crop.CopyToAsync(bytes, ct);
            var (fileName, saveError) = mutations.SaveAttachment(
                jobId, watchPath, bytes.ToArray(), crop.FileName, crop.ContentType);
            if (fileName is null) return Results.BadRequest(new { error = saveError });

            var prompt = PreviewFeedbackPrompt.Build(comment, address, selector,
                $"attachments/{fileName}");
            var caller = context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
                ? human.User.DisplayName
                : context.User.Identity?.Name
                    ?? context.Request.Headers["X-Client-Id"].FirstOrDefault()
                    ?? "local-default";
            try
            {
                var result = await runner.ContinueJobAsync(jobId, prompt, watchPath,
                    author: TimelineActors.Human(caller), ct: ct,
                    reason: "preview-feedback", triggeredBy: caller);
                return result.Status is "queued" or "saved"
                    ? Results.Accepted(value: result)
                    : Results.Ok(result);
            }
            catch (TaskOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: ex.Status);
            }
        }).DisableAntiforgery().WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        // Without a position the answer is the whole output as a list. With one it
        // is a TaskOutputResponse that holds only the lines after that position.
        group.MapGet("/{jobId}/output", (string jobId, string? project, string? watchPath, string? position, TaskRunnerService runner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            return position is null
                ? Results.Ok(runner.GetJobOutput(jobId, watchPath))
                : Results.Ok(runner.GetJobOutputAfter(jobId, watchPath, position));
        });

        // Returns the session-event log for a job: one record per start /
        // continue / recovery, with input + captured session ids and a
        // `resumed` boolean. Drives the "session continued / lost" chip and
        // gives the user a paper trail when continuations don't behave as
        // expected. Includes the current sessionChain so the frontend can
        // render a chip without a second round-trip.
        group.MapGet("/{jobId}/session-events", (string jobId, string? project, string? watchPath, TaskScannerService scanner, TaskSessionLog sessions, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info == null) return Results.NotFound(new { error = "Job not found" });
            var events = sessions.ReadSessionEvents(jobId, watchPath);
            return Results.Ok(new
            {
                events,
                sessionChain = info.SessionChain,
                currentSessionId = info.SessionName
            });
        });

        // Agent work summary - a small derived view of "what the agent
        // actually did on this job" folded from logs/session-events.jsonl
        // (one row per CLI start / continue / recovery) and
        // logs/tool-calls.jsonl (one row per tool started / completed).
        // Drives the Overview tab's Agent Work block; replaces the inert
        // raw session-id row the operator flagged as no-value noise. The
        // current session id rides along for the debug tooltip only.
        group.MapGet("/{jobId}/agent-work-summary", (
            string jobId,
            string? project,
            string? watchPath,
            TaskScannerService scanner,
            AgentStudio.Registry.ProjectRegistry projects,
            ITokenAggregator tokens) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info == null) return Results.NotFound(new { error = "Job not found" });
            var tokenLookup = tokens.WorkspacePerJob(info.ProjectName, info.WatchPath);
            TaskTokenSummary? tokenSummary = null;
            foreach (var key in new[] { info.TaskKey, info.Id, info.Key })
            {
                if (!string.IsNullOrWhiteSpace(key) && tokenLookup.TryGetValue(key, out var found))
                {
                    tokenSummary = new RunModelPricing(pricing).Apply(found, info.Model);
                    break;
                }
            }
            return Results.Ok(AgentWorkSummaryReader.Read(info, tokenSummary));
        });

        // Drill-down companion to agent-work-summary: the same tool-calls.jsonl
        // folded into per-tool groups, each carrying the individual calls
        // (started argument paired with the completed outcome) so the Overview
        // tab's Agent Work block can show *what* the agent did - the command /
        // file / pattern of each call - in a grouped, expandable view, not just
        // a per-tool count. Read-only; tolerant of missing / torn logs.
        group.MapGet("/{jobId}/agent-work-detail", (string jobId, string? project, string? watchPath, TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info == null) return Results.NotFound(new { error = "Job not found" });
            return Results.Ok(AgentWorkSummaryReader.ReadDetail(info));
        });

        // The per-job task plan that drives the plan strip above the activity
        // log: the agent's own TodoWrite / update_plan items with derived
        // sub-actions and a soft-estimate band. Folded from
        // logs/plan-snapshots.jsonl + logs/tool-calls.jsonl by PlanReader -
        // read-only, no model call. Live updates ride the SignalR planUpdated
        // event; this endpoint is the initial fetch + refetch target.
        group.MapGet("/{jobId}/plan", (string jobId, string? project, string? watchPath, TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info == null) return Results.NotFound(new { error = "Job not found" });
            return Results.Ok(PlanReader.Read(info));
        });

        // The condensed run timeline that drives the protocol-pane redesign.
        // One record per CLI invocation between user inputs, paired with the
        // [taskboard] Started/exited markers in cli-output.log so the frontend
        // can render line-spans for drill-down. See docs/quality/design-principles.md
        // for the contract this surface has to honour: top-level summary +
        // always-available drill-down.
        group.MapGet("/{jobId}/runs", (string jobId, string? project, string? watchPath, TaskReader reader, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            // T2b (ASS-1740): the run timeline is now one projection of the
            // unified per-task read model instead of a private parse here.
            var model = reader.Read(jobId, watchPath);
            if (model == null) return Results.NotFound(new { error = "Job not found" });
            return Results.Ok(model.BuildRunTimeline());
        });

        // The unified per-task event ledger (logs/timeline.jsonl, ADR-0049):
        // prompt-created, agent runs, pipeline steps, and the orchestrator's
        // completion-loop verdicts (accept / reopen / escalate, ASS-566) in
        // one greppable, time-ordered stream. Drives the Overview attempt
        // indicator and the Timeline tab. Read-only and tolerant of torn
        // trailing lines.
        group.MapGet("/{jobId}/timeline", (string jobId, string? project, string? watchPath, TaskReader reader, SteeringFeedbackProjection feedback, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            // T2b (ASS-1740): the same unified read model also projects the
            // ledger, meshing each lane_changed row with its ASS-1724 anchor.
            var model = reader.Read(jobId, watchPath);
            if (model == null) return Results.NotFound(new { error = "Job not found" });
            var ledger = model.BuildLedger();
            // AGT-3109: the steering receipts reuse the authority projection the
            // reader already loaded, so one request reads the archives once.
            var projection = model.Authority is { } authority
                ? feedback.Build(model.Info, authority)
                : feedback.Build(model.Info);
            var receipts = SteeringFeedbackProjection.Timeline(projection);
            var stoppedAttempts = projection.History.Where(fact => fact.Kind == "stop")
                .Select(fact => fact.AttemptId).ToHashSet(StringComparer.Ordinal);
            var uniqueLedger = ledger.Where(evt => evt.Kind != TimelineEventKinds.RemoteStopRequested
                || evt.RunId is null || !stoppedAttempts.Contains(evt.RunId));
            return Results.Ok(uniqueLedger.Concat(receipts).OrderBy(evt => evt.Ts).ToArray());
        });

        group.MapGet("/{jobId}/steering-feedback", (string jobId, string? project, string? watchPath,
            TaskScannerService scanner, SteeringFeedbackProjection feedback,
            AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            return info is null ? Results.NotFound() : Results.Ok(feedback.Build(info));
        });

        // Per-run software-side change set: the commits authored during
        // this run. Prefers the deterministic SHA range
        // HeadShaBefore..HeadShaAfter captured by ProjectRunner for the
        // run's deterministic commit range; worktree runs stamp the
        // integration-branch range that landed for this task. Falls back
        // to the wall-clock window for older runs without SHAs. The
        // wall-clock fallback is best-effort - the SHA-range path is
        // the source of truth for new runs and is what the integration
        // test pins. Index is 1-based to match RunRecord.Index.
        group.MapGet("/{jobId}/runs/{index:int}/commits", (
            string jobId, int index, string? project, string? watchPath,
            TaskReader reader, GitCardFactReader facts, ProjectSettingsService settings,
            AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var model = reader.Read(jobId, watchPath);
            if (model == null) return Results.NotFound(new { error = "Job not found" });
            var run = model.ResolveRun(index, out var error);
            if (run == null) return Results.NotFound(new { error });

            // AGT-3323 (Git facts S3): the run's commits come from the stored
            // range (or wall-clock window) and commit facts; no read starts Git.
            var bySha = !string.IsNullOrWhiteSpace(run.HeadShaBefore) && !string.IsNullOrWhiteSpace(run.HeadShaAfter);
            var published = TaskGitFactReads.Facts(facts, model.Info, settings);
            var misses = new List<GitFactWork>();
            var commits = published is null ? []
                : bySha ? GitCardFactJoins.RangeCommits(run.HeadShaBefore!, run.HeadShaAfter!, published, misses)
                : GitCardFactJoins.WindowCommits(run.StartedAt, run.EndedAt, published, misses);
            var body = new
            {
                runIndex = run.Index,
                startedAt = run.StartedAt,
                endedAt = run.EndedAt,
                headShaBefore = run.HeadShaBefore,
                headShaAfter = run.HeadShaAfter,
                source = bySha ? "sha-range" : "wall-clock",
                commits,
            };
            // An open run's window answers from its last read while a fresh one is queued.
            var stale = !bySha && run.EndedAt is null && commits.Count > 0;
            if (published is null) return GitFactsResults.Warming(body, null);
            return TaskGitFactReads.Queue(facts, model.Info, misses) && !stale
                ? GitFactsResults.Warming(body, published)
                : GitFactsResults.Ok(body, published);
        });

        // Aggregated file list for a run: every path the tree diff of
        // HeadShaBefore..HeadShaAfter touches, with its +/- counts, from the
        // run's immutable range diff object. Drives the file-tree side of the
        // run's git viewer.
        group.MapGet("/{jobId}/runs/{index:int}/files", (
            string jobId, int index, string? project, string? watchPath,
            TaskReader reader, GitCardFactReader facts, ProjectSettingsService settings,
            AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var model = reader.Read(jobId, watchPath);
            if (model == null) return Results.NotFound(new { error = "Job not found" });
            var run = model.ResolveRun(index, out var error);
            if (run == null) return Results.NotFound(new { error });

            if (string.IsNullOrWhiteSpace(run.HeadShaBefore) || string.IsNullOrWhiteSpace(run.HeadShaAfter))
            {
                return Results.Ok(new
                {
                    runIndex = run.Index,
                    headShaBefore = run.HeadShaBefore,
                    headShaAfter = run.HeadShaAfter,
                    files = new List<GitFileChange>(),
                    note = "Run has no captured SHAs (older run or repo unavailable). The git viewer needs the SHA range."
                });
            }

            var published = TaskGitFactReads.Facts(facts, model.Info, settings);
            var misses = new List<GitFactWork>();
            var manifest = published is null ? null
                : TaskGitFactReads.RangeObject(facts, published, run.HeadShaBefore, run.HeadShaAfter, misses);
            var files = manifest?.Files
                .Where(file => file.Status.Length > 0 && "ACDMR".Contains(file.Status[0]))
                .Select(file => new GitFileChange(file.Status, file.Path, file.Added, file.Removed))
                .OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
                .ToList() ?? [];
            var body = new
            {
                runIndex = run.Index,
                headShaBefore = run.HeadShaBefore,
                headShaAfter = run.HeadShaAfter,
                files
            };
            if (published is null) return GitFactsResults.Warming(body, null);
            return TaskGitFactReads.Queue(facts, model.Info, misses)
                ? GitFactsResults.Warming(body, published)
                : GitFactsResults.Ok(body, published);
        });

        // Unified diff for one path across the run's SHA range, from the same
        // range diff object. Returns the raw diff body so the frontend's
        // existing diff renderer can consume it without re-parsing.
        group.MapGet("/{jobId}/runs/{index:int}/diff", (
            string jobId, int index, string? path, string? project, string? watchPath,
            TaskReader reader, GitCardFactReader facts, ProjectSettingsService settings,
            AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var model = reader.Read(jobId, watchPath);
            if (model == null) return Results.NotFound(new { error = "Job not found" });
            var run = model.ResolveRun(index, out var error);
            if (run == null) return Results.NotFound(new { error });

            if (string.IsNullOrWhiteSpace(run.HeadShaBefore) || string.IsNullOrWhiteSpace(run.HeadShaAfter))
                return Results.Ok(new { diff = "", note = "Run has no captured SHAs." });

            var published = TaskGitFactReads.Facts(facts, model.Info, settings);
            var misses = new List<GitFactWork>();
            var manifest = published is null ? null
                : TaskGitFactReads.RangeObject(facts, published, run.HeadShaBefore, run.HeadShaAfter, misses);
            if (published is null) return GitFactsResults.Warming(new { diff = "" }, null);
            if (TaskGitFactReads.Queue(facts, model.Info, misses) || manifest is null)
                return GitFactsResults.Warming(new { diff = "" }, published);
            return GitFactsResults.Ok(new { diff = TaskGitFactReads.RangeDiff(facts, published, manifest, path) }, published);
        });

        // The exact context handed to the agent for run #index: the rendered
        // prompt template plus the task's prompt.md, attachments list, mode
        // framing, and any foregrounded reissue open-items block. Captured at
        // spawn time into logs/run-context/<ts>.md and referenced from the
        // run's session event (ContextRef). Served on demand so the polled
        // runs list stays lean. Makes reruns / escalations auditable: the run
        // card can show *what* the run was started with. Index is 1-based to
        // match RunRecord.Index.
        group.MapGet("/{jobId}/runs/{index:int}/context", (
            string jobId, int index, string? project, string? watchPath,
            TaskReader reader, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var model = reader.Read(jobId, watchPath);
            if (model == null) return Results.NotFound(new { error = "Job not found" });
            var info = model.Info;
            var run = model.ResolveRun(index, out var error);
            if (run == null) return Results.NotFound(new { error });

            if (string.IsNullOrWhiteSpace(run.ContextRef))
            {
                return Results.Ok(new
                {
                    runIndex = run.Index,
                    context = (string?)null,
                    note = "No passed-context captured for this run (recorded before context capture, or the write failed)."
                });
            }

            // ContextRef is a relative path we wrote ourselves, but it comes
            // off disk - guard against a tampered '..' escaping the job folder.
            var folderFull = Path.GetFullPath(info.FolderPath);
            var contextFull = Path.GetFullPath(Path.Combine(info.FolderPath, run.ContextRef));
            if (!contextFull.StartsWith(folderFull, StringComparison.Ordinal) || !File.Exists(contextFull))
            {
                return Results.Ok(new
                {
                    runIndex = run.Index,
                    context = (string?)null,
                    note = "Context file missing or outside the job folder."
                });
            }

            string context;
            try { context = File.ReadAllText(contextFull); }
            catch { context = string.Empty; }

            return Results.Ok(new
            {
                runIndex = run.Index,
                context,
                promptTokenEstimate = PromptTokenEstimator.EstimateOrNull(context),
                contextTokenEstimate = PromptTokenEstimator.EstimateOrNull(context)
            });
        });

        // Manual re-trigger of the Haiku summary that the runner normally fires
        // post-execution. Surfaced behind a button while we iterate on the prompt
        // and observe failure modes — overwrites status.md when Haiku succeeds.
        // Pre-flight checks (e.g. missing cli-output.log) happen inside
        // GenerateAsync so the failure mode is recorded as a regular Failed
        // SummaryState the UI can render in-place — surfacing the precise
        // reason via the banner instead of a top-level error dialog.
        group.MapPost("/{jobId}/summary/regenerate", (string jobId, string? project, string? watchPath, TaskScannerService scanner, SummaryGenerationService summaries, AgentStudio.Registry.ProjectRegistry projects) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info == null)
                return Results.NotFound(new { error = "Job not found" });

            // Fire-and-forget — the frontend polls summaryState until it flips
            // out of "generating", same path the post-run summary uses.
            _ = summaries.GenerateAsync(info, runOutcome: null, force: true);
            return Results.Accepted();
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Review);

        // Synchronous "interim status" peek while a run is in flight. Runs a
        // one-shot Haiku call against the live cli-output.log and returns the
        // markdown directly; status.md on disk is NOT touched, so the
        // post-run summary still owns it. Surfaced by the "Interim status"
        // button in the protocol pane so the user can check on a long-running
        // task without stopping it.
        group.MapPost("/{jobId}/summary/interim", async (string jobId, string? project, string? watchPath, TaskScannerService scanner, SummaryGenerationService summaries, AgentStudio.Registry.ProjectRegistry projects, CancellationToken ct) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var info = scanner.FindJob(jobId, watchPath);
            if (info == null)
                return Results.NotFound(new { error = "Job not found" });

            var result = await summaries.GenerateInterimAsync(info, ct);
            if (!result.Ok)
                return Results.BadRequest(new { error = result.Error ?? "Interim summary failed" });

            return Results.Ok(new { markdown = result.Markdown, durationMs = result.DurationMs });
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Preview);

        group.MapPost("/{jobId}/context-usage/refresh", async (string jobId, string? project, string? watchPath, TaskRunnerService runner, AgentStudio.Registry.ProjectRegistry projects, CancellationToken ct) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var (snapshot, error) = await runner.RefreshContextUsageAsync(jobId, watchPath, ct);
            return snapshot is not null
                ? Results.Ok(snapshot)
                : Results.BadRequest(new { error = error ?? "Cannot refresh context usage" });
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Preview);
    }

    /// <summary>
    /// The handler of <c>POST /api/tasks/{jobId}/continue</c>. Chat action
    /// proposals (CH-7) call it with the approving person's request.
    /// </summary>
    internal static async Task<IResult> ContinueRouteAsync(string jobId, string? watchPath, ContinueJobRequest req,
        TaskRunnerService runner, MonolithOrchestrationStore orchestration, TaskScannerService scanner,
        AgentStudio.Gates.BatchIsolationGuard isolation, HttpContext context, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req?.Prompt))
            return Results.BadRequest(new { error = "Prompt is required" });

        var mode = ContinueModes.Normalize(req.Mode);
        var prior = scanner.FindCurrentJob(jobId, watchPath);
        string? decisionId = null;
        if (req.TriggeredBy is { } triggeredBy)
        {
            decisionId = StudioDecisionEndpoints.ResolveTrigger(context, triggeredBy);
            if (decisionId is null) return Results.NotFound(new { error = "decision-not-found" });
        }
        // AGT-3483: no continue, steer or extend round for a member of a
        // batch under isolation; eject stays allowed.
        if (prior is not null && isolation.Find(prior) is { } isolating)
            return Results.Json(AgentStudio.Gates.BatchIsolationGuardPolicy.Body(isolating),
                statusCode: StatusCodes.Status409Conflict);
        IReadOnlyList<string> openDecisions = prior is null
            ? [] : orchestration.OpenLaneDecisionIds(prior.ProjectName, prior.Id);
        try
        {
            var caller = context.User.Identity?.Name
                ?? context.Request.Headers["X-Client-Id"].FirstOrDefault()
                ?? "local-default";
            // Claims and completion must see the saved intent and Ready move together.
            var queue = prior is not null && runner.QueuesFollowUp(prior);
            if (queue)
                using (TaskSwitchTrace.Span("lock.claim-gate"))
                    await LeaseEndpoints.ClaimGate.WaitAsync(ct);
            ContinueJobResponse resp;
            try
            {
                // The lookups above ran before the gate; the runner service
                // reads the card again, and a batch may isolate it since.
                if (queue && scanner.FindCurrentJob(jobId, watchPath) is { } card
                    && isolation.Find(card) is { } isolatingNow)
                    return Results.Json(AgentStudio.Gates.BatchIsolationGuardPolicy.Body(isolatingNow),
                        statusCode: StatusCodes.Status409Conflict);
                using var write = TaskSwitchTrace.Span("continue.write");
                resp = await runner.ContinueJobAsync(jobId, req.Prompt, watchPath, req.Model, req.CliType,
                    req.ThinkingLevel, mode, req.ModeOverride, author: TimelineActors.Human(caller), ct: ct,
                    reason: req.Reason, triggeredBy: caller, baseRef: req.BaseRef, decisionId: decisionId);
            }
            finally
            {
                if (queue) LeaseEndpoints.ClaimGate.Release();
            }
            using (TaskSwitchTrace.Span("continue.supersede"))
                if (prior is not null && scanner.FindJob(jobId, watchPath) is { } current)
                    await orchestration.SupersedeRunsAsync(prior.ProjectName, prior.Id,
                        openDecisions, current.State, "operator-continue", ct);
            return resp.Status is "queued" or "saved"
                ? Results.Accepted(value: resp)
                : Results.Ok(resp);
        }
        catch (TaskOperationException ex) when (ex.Code is not null)
        {
            return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: ex.Status);
        }
        catch (TaskOperationException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: ex.Status);
        }
    }

    private static bool MatchesStopTask(TaskInfo info, string taskKey) =>
        string.Equals(taskKey, info.Key, StringComparison.OrdinalIgnoreCase)
        || string.Equals(taskKey, info.TaskKey, StringComparison.OrdinalIgnoreCase)
        || string.Equals(taskKey, info.Id, StringComparison.OrdinalIgnoreCase);

    private static object StopReceipt(RemoteRunStopRequest request) => new
    {
        status = request.TerminalAtUtc is null ? "stop-requested" : "stop-terminal",
        taskKey = request.TaskKey,
        reason = request.Reason,
        commandId = request.CommandId,
        state = request.State,
        requestedAtUtc = request.RequestedAtUtc,
        observedAtUtc = request.ObservedAtUtc,
        terminalAtUtc = request.TerminalAtUtc,
        terminalReason = request.TerminalReason,
        expiresAtUtc = request.ExpiresAtUtc,
        runnerId = request.RunnerId,
        attemptId = request.AttemptId,
        fencingToken = request.FencingToken,
        message = request.TerminalAtUtc is null
            ? "The owning runner stops the attempt at its next lease renewal or pipeline boundary."
            : "This stop command is terminal and will not be delivered again.",
    };
}
