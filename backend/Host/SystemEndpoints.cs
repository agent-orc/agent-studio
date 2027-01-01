

namespace AgentStudio.Host;

using System.Reflection;
using AgentStudio.Registry;
using AgentStudio.Security;

/// <summary>
/// Cross-cutting routes that don't fit any of the resource-scoped
/// groups: workspace enumeration, environment flags consumed by the
/// frontend bootstrap, the agent-rules overlay descriptor, the global
/// git-summary cache for board pills, and the health probe.
/// </summary>
public static class SystemEndpoints
{
    public static void MapSystemEndpoints(this WebApplication app)
    {
        app.MapGet("/api/watch-paths", (HttpContext context, TaskScannerService scanner, ProjectRegistry projects) =>
        {
            var entries = scanner.GetWatchPaths().AsEnumerable();
            if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human)
                entries = entries.Where(entry => ProjectAccessAuthorization.Allows(human.User, entry.Name, projects)
                                                 || ProjectAccessAuthorization.Allows(human.User, entry.Path, projects));
            // A Product session files cards by project name and storage path;
            // the host's checkout and repository folders stay private.
            if (ContributorAccessPolicy.IsProductSession(context))
                entries = entries.Select(entry => entry with { RootPath = "", RepositoryPath = "" });
            return Results.Ok(entries);
        });

        // Returns flags that vary by per-checkout local config (appsettings.Local.json).
        // The frontend reads this before bootstrap to decide whether to show the DEV
        // banner and swap the PWA icon / favicon to the dev variants. It is also the
        // first request a public-demo browser makes, so the edge allowlists it
        // unconditionally - see PublicDemoReadAllowlist.
        app.MapGet("/api/environment", (IConfiguration config) =>
        {
            var isDev = config.GetValue<bool>("Environment:IsDev");
            var devTools = new
            {
                updateStableEnabled = config.GetValue<bool>("DevTools:UpdateStableEnabled"),
                deleteE2EJobsEnabled = config.GetValue<bool>("DevTools:DeleteE2EJobsEnabled")
            };
            var publicDemo = new
            {
                active = SecurityProfiles.IsPublicDemo(config),
                profile = SecurityProfiles.ActiveProfile(config),
            };
            return Results.Ok(new { isDev, devTools, publicDemo });
        });

        // Runtime identity comes only from the immutable manifest copied beside
        // the running backend. Checkout state and folder timestamps are not
        // evidence of what this process loaded.
        // Capture once at process start. Re-reading a mutable file on every
        // request would report the checkout/cache identity rather than the
        // code this process actually loaded.
        var buildIdentity = app.Services.GetRequiredService<BuildIdentity>();
        BuildIdentity ReadBuildIdentity() => buildIdentity;
        object About(AgentStudio.Deploy.QuickMasterService quick) {
            var identity = ReadBuildIdentity();
            return new {
                identity.SchemaVersion, identity.Application, identity.Tag,
                identity.Version, identity.Commit, identity.Dirty,
                identity.BuiltAt, deployedAt = identity.BuiltAt,
                identity.Integrity, identity.CodingAgentRunner,
                identity.CodingAgentChat, identity.Legacy,
                // AGT-5570: set only while a quick change makes the interface differ from the server.
                interfaceCommit = quick.InterfaceCommit()
            };
        }
        app.MapGet("/api/system/restart", (AgentStudio.Deploy.QuickMasterService quick)
            => Results.Ok(new { restarting = quick.Restarting() }));
        app.MapGet("/api/system/version", (AgentStudio.Deploy.QuickMasterService quick) => Results.Ok(About(quick)));
        app.MapGet("/api/system/about", (AgentStudio.Deploy.QuickMasterService quick) => Results.Ok(About(quick)));

        app.MapGet("/api/system/execution-infrastructure", (IConfiguration config,
            AgentStudio.Gates.GateSlotUsageTracker gateSlots,
            AgentStudio.Gates.PullGateStore pullGates,
            AgentStudio.Gates.GateCapacitySettings capacity,
            AgentStudio.Runner.OrchestrationEngineReadiness engine) =>
        {
            var pullHost = pullGates.HealthyHosts().FirstOrDefault();
            var workers = pullGates.Hosts();
            var host = pullHost?.Name ?? config["RemoteGate:SshHost"]?.Trim();
            var slots = gateSlots.ReportedOrLocalSnapshot();
            var reached = gateSlots.LastReachedAt;
            var failed = gateSlots.LastFailureAt;
            var reachability = pullHost is not null ? "reachable"
                : string.IsNullOrWhiteSpace(host) ? "not-configured" : gateSlots.Reachability;
            return Results.Ok(new
            {
                gate = new { host, transport = pullHost is null ? "ssh" : "pull",
                    busy = pullHost?.Busy ?? slots.Busy,
                    total = pullHost?.Slots ?? slots.Total, reachability,
                    capacity = capacity.Current(), capacitySource = capacity.HasOverride ? "stored" : "configuration",
                    lastReachedAt = pullHost?.LastHeartbeat ?? reached, lastFailureAt = failed,
                    workers },
                taskServer = TaskServerLabel(config),
                engine = new { engine.State, engine.Required, engine.LastContact, engine.LastEngineId },
                workstation = Environment.MachineName,
            });
        });

        // Which slot of the gate host runs what and why a gate waits (AGT-3423).
        app.MapGet("/api/system/gate-slots", (AgentStudio.Gates.GateSlotUsageTracker gateSlots)
            => Results.Ok(gateSlots.Board()));

        // Lists the centrally-managed agent-rule files that are appended as a
        // system-prompt overlay to every Claude job. Used by the Job Detail
        // header to show "Active rules" so the user can verify what's in scope.
        app.MapGet("/api/agent-rules", (IConfiguration config) =>
        {
            var configured = config["AgentRules:CorePath"];
            if (string.IsNullOrWhiteSpace(configured))
                return Results.Ok(Array.Empty<object>());

            var candidates = new List<string>();
            if (Path.IsPathRooted(configured))
            {
                candidates.Add(configured);
            }
            else
            {
                candidates.Add(Path.GetFullPath(configured));
                var dir = new DirectoryInfo(AppContext.BaseDirectory);
                while (dir != null)
                {
                    candidates.Add(Path.Combine(dir.FullName, configured));
                    dir = dir.Parent;
                }
            }

            foreach (var candidate in candidates)
            {
                if (!File.Exists(candidate)) continue;
                var fi = new FileInfo(candidate);
                return Results.Ok(new[]
                {
                    new
                    {
                        name = Path.GetFileName(candidate),
                        path = candidate,
                        sizeBytes = fi.Length,
                        modifiedAt = fi.LastWriteTimeUtc
                    }
                });
            }
            return Results.Ok(Array.Empty<object>());
        });

        // Per-project git summary, used by board tile pills. Cached server-side
        // for ~3 s so the board can call freely without forking N git processes.
        app.MapGet("/api/git/summary", (HttpContext context, GitService git, ProjectRegistry projects) =>
        {
            var summaries = git.GetSummaries().AsEnumerable();
            if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human)
                summaries = summaries.Where(summary => ProjectAccessAuthorization.Allows(human.User, summary.ProjectName, projects));
            return Results.Ok(summaries);
        });

        // Repository hygiene snapshot for the project header badge: dirty
        // working tree, ahead-of-upstream, last commit, etc. Cached for ~3 s
        // and deliberately separate from /api/git/summary because the
        // hygiene shape carries upstream + last-commit info the board pills
        // do not need.
        app.MapGet("/api/git/hygiene", (string project, GitService git) =>
            Results.Ok(git.GetProjectHygiene(project)));

        // Project Hub Git View: read-only branch / worktree / first graph-page
        // inventory for one project. Requests return the last ref-signature
        // keyed background snapshot and never start Git. Deliberately
        // project-scoped (never a global git client): it lists the project's
        // local branches, tags, protected origin lines, indexed delivery refs,
        // active checkouts, on-disk worktrees, and
        // enriched commits so the tree can distinguish integration / feature /
        // task / runner state and hand a browsed SHA to the shared diff renderer.
        // view=branches answers only the branch names, for a branch picker (AGT-5641).
        app.MapGet("/api/git/inventory", (string project, string? view, ProjectGitGraphService graph) =>
            view switch
            {
                null or "" => Results.Ok(graph.BuildInventory(project)),
                "branches" => Results.Ok(GitBranchNamesResponse.From(graph.BuildInventory(project))),
                _ => Results.BadRequest(new { error = "Unknown inventory view." }),
            });

        // Older graph rows are paged from the same bounded background snapshot.
        // Page size is clamped in GitService and every row is enriched through the same
        // cached develop/main presence resolver as the initial inventory page.
        app.MapGet("/api/git/history", (
            string project,
            int? offset,
            int? limit,
            ProjectGitGraphService graph) =>
            Results.Ok(graph.BuildHistory(project, offset ?? 0, limit ?? 50)));

        // First-class integration object: accepted-card queue, curated publisher
        // merges on origin/develop, and the card-granular develop -> main
        // promotion delta. This is deliberately separate from the transient
        // per-card mergeSignal projection. AGT-3323 (Git facts S3): served
        // from the view the Git fact producer published for the current
        // ref/config and task generation, with its generation, age and ETag;
        // before the first publication it answers warming, never a live build.
        app.MapGet("/api/git/integration", (
            string project,
            HttpContext context,
            GitCardFactReader facts,
            ProjectSettingsService settings,
            ProjectRegistry projects) =>
        {
            if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
                && !ProjectAccessAuthorization.Allows(human.User, project, projects))
                return Results.Forbid();
            var lookup = facts.ReadProject(project);
            if (!lookup.Known && projects.FindByIdOrDisplayName(project) is { } record)
                lookup = facts.ReadProject(record.StorageLocation) is { Known: true } byPath ? byPath
                    : facts.ReadProject(record.DisplayName);
            if (!lookup.Known)
            {
                var configured = settings.Get(project).IntegrationBranch?.Trim();
                return Results.Ok(ProjectIntegrationViewService.Empty(project,
                    string.IsNullOrWhiteSpace(configured) ? "origin/HEAD"
                        : configured.StartsWith("origin/", StringComparison.Ordinal) ? configured : "origin/" + configured,
                    BoardMergeStatusService.ReleaseBranch, "Project has no readable git repository."));
            }
            return lookup.Facts?.ProjectView is { } view
                ? GitFactsResults.Ok(view.View, lookup.Facts)
                : GitFactsResults.Warming(new { project }, lookup.Facts);
        });

        // Changed-file list for a commit browsed in the project Git View,
        // resolved through the project's configured repository (no job context).
        app.MapGet("/api/git/project-commit/files", (string project, string sha, GitService git) =>
            Results.Ok(new { sha, files = git.GetProjectCommitFiles(project, sha) }));

        // Unified diff for a commit browsed in the project Git View, optionally
        // scoped to one path. Returns the same { diff, hasDiff, emptyReason }
        // envelope the per-task commit-diff endpoints use so the frontend diff
        // surfaces share one payload contract.
        app.MapGet("/api/git/project-commit/diff", (string project, string sha, string? path, GitService git) =>
        {
            var result = git.GetProjectCommitDiffResult(project, sha, path);
            if (!result.Success)
                return Results.BadRequest(new { error = result.Error ?? "Could not load diff." });
            var hasDiff = !string.IsNullOrWhiteSpace(result.Diff);
            return Results.Ok(new
            {
                diff = result.Diff,
                hasDiff,
                emptyReason = hasDiff ? null : "No diff for this path in the selected commit."
            });
        });

        // Git-Management cleanup (AGT-2009). Dry-run analysis of which merged
        // task/* branches (local + remote), refs/backups/* refs and stale
        // worktree registrations can be pruned against the integration branch.
        // Read-only: nothing is deleted here.
        app.MapGet("/api/git/cleanup/plan", (string project, GitCleanupService cleanup) =>
            Results.Ok(cleanup.BuildPlan(project)));

        // Executes an operator-confirmed subset of the cleanup plan. The service
        // re-derives eligibility from a fresh plan and re-checks merge ancestry
        // immediately before each delete, so only GEMERGTES is ever removed
        // (AGT-1945). Returns the n-deleted / m-kept report.
        app.MapPost("/api/git/cleanup/execute", (string project, GitCleanupRequest req, GitCleanupService cleanup) =>
        {
            var result = cleanup.Execute(project, req ?? new GitCleanupRequest([]));
            return result.IsRepo
                ? Results.Ok(result)
                : Results.BadRequest(new { error = result.Error ?? "Could not run cleanup." });
        });

        // Branch reclaim (AGT-2793) after promotion to main. Promotion runs
        // out-of-process (scripts/release/promote-develop-to-main.sh, on the
        // runner host, outside this backend); this is its in-process
        // counterpart, called by the script once the atomic main+tag push is
        // verified. Never blocks or reverts promotion: a reclaim failure here
        // is only logged, the same as the event-driven triggers on integration
        // and archive.
        app.MapPost("/api/git/branch-reclaim/promotion", (string project, GitService git, BranchReclaimTriggerService reclaim) =>
        {
            var repoPath = git.ResolveProjectRepoRoot(project);
            if (string.IsNullOrWhiteSpace(repoPath))
                return Results.BadRequest(new { error = "Unknown project." });
            reclaim.ReclaimAfterPromotionToMain(project, repoPath);
            return Results.Ok();
        });

        app.MapGet("/healthz", (HttpContext context, PublishedArtifactSha published, MergeIntoDevelopRunner integration, TaskIndexCache index,
            IConfiguration configuration, AgentStudio.Security.NetworkedLoginAddressHealth loginAddressHealth) =>
        {
            var identity = ReadBuildIdentity();
            context.Response.Headers["X-Agent-Studio-Tag"] = identity.Tag;
            if (published.Value is not null)
                context.Response.Headers["X-Agent-Studio-Commit"] = published.Value;
            // AGT-5539: a deploy closes integration admission before it replaces the server. The outage watch
            // on the second host reads this and waits with its alarm.
            if (integration.IsSpeculativeAdmissionHeld)
                context.Response.Headers[AgentStudio.TaskServer.Contracts.HostRecoveryRoutes.PlannedSwitchHeader] = "true";
            if (index.TryAcquireBoardRead() is null)
                return (IResult)Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            IResult result = AgentStudio.Security.SecurityProfiles.IsNetworked(configuration) && !loginAddressHealth.Healthy
                ? Results.Problem("A login resolved to a trusted proxy or private address.", statusCode: 503)
                : Results.Ok("ok");
            return result;
        });

        // Docker probes the loopback listener so a private login diagnostic does
        // not hold the dependent frontend and edge containers unhealthy.
        app.MapGet("/healthz/container", (HttpContext context, TaskIndexCache index) =>
        {
            if (!System.Net.IPAddress.IsLoopback(context.Connection.RemoteIpAddress ?? System.Net.IPAddress.None))
                return Results.NotFound();
            IResult result = index.TryAcquireBoardRead() is null
                ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
                : Results.Ok("ok");
            return result;
        });

        // External stable-process watchdogs consult this immediately before a
        // hard restart. The merge gate is one consistency boundary that must
        // finish its build decision and possible rollback before process exit.
        // Plain text keeps the shell probe dependency-free.
        app.MapGet("/healthz/drain", (MergeIntoDevelopRunner merge) =>
            Results.Text(
                merge.IsMergeGateBusy ? "gate-busy" : "idle",
                "text/plain"));

        // AGT-3060: the engine is the only decider, so an upgrade waits on this
        // probe instead of a monolith fallback. 503 while no engine instance
        // has contacted the orchestration endpoints within the contact window.
        app.MapGet("/healthz/orchestration-engine", (AgentStudio.Runner.OrchestrationEngineReadiness readiness) =>
            Results.Text(readiness.State, "text/plain",
                statusCode: readiness.IsLive ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable));
    }

    public static string TaskServerLabel(IConfiguration configuration)
        => !string.IsNullOrWhiteSpace(configuration["TaskServer:BaseUrl"])
            ? "remote Task Server"
            : SecurityProfiles.IsLocal(configuration) ? "local monolith" : "server monolith";
}
