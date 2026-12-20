using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using AgentStudio.Deploy;
using AgentStudio.Projects;
using AgentStudio.Shared;
using AgentStudio.Tokens;
using AgentStudio.TeamMembers;

namespace AgentStudio.Benchmarks;

internal sealed class BenchPhaseEffects(ProjectRegistry projects, TaskScannerService scanner, TaskMutationService mutations,
    DeployService deploy, ProjectEnvironmentService environments, ReleaseCheckService releaseChecks, BenchBrowser browser, IHealthCheckProbe probeRunner,
    BenchRunStore store, BenchIncidentCommit incident, ProjectTokenLedger ledger, ITokenPricing pricing,
    TeamMemberSchedulingService scheduling, GitService git) : IBenchPhaseEffects
{
    private const string Harness = "benchmark-harness";

    public async Task<bool> TriggerAsync(BenchRun run, BenchPhase phase, VerifiedBenchKit kit, CancellationToken ct)
    {
        var project = RequireProject(run);
        var id = CardId(run, phase);
        if (scanner.FindJob(id, project.StorageLocation) is not null) return true;
        var instructions = DeploymentInstructions(run, phase);
        string prompt;
        if (phase.Rounds > 0)
        {
            prompt = "The previous benchmark gate was red. Correct these findings and report a fresh reviewed deployment.\n\n"
                + string.Join('\n', phase.Checks!.Where(check => !check.Passed).Select(check => $"- {check.Id}: {check.Evidence}"));
        }
        else
        {
            switch (phase.Id)
            {
                case "P1":
                    prompt = InitialBrief(kit);
                    break;
                case "P2":
                    prompt = kit.Files["change-request.md"];
                    break;
                case "P3":
                    var stage = Stage(run);
                    if (stage is null) return false;
                    if (!DatabaseOperationComplete(run, stage.Id, "benchmark-seed", kit.Files["incident/seed.sql"])) return false;
                    if (!DatabaseOperationComplete(run, stage.Id, "backup")) return false;
                    await incident.ApplyAsync(project, kit.Files["incident/9001_cleanup_progress.sql"], ct);
                    ct.ThrowIfCancellationRequested();
                    // Stage remains on the last accepted release. Inject its migration into the live
                    // benchmark DB so the team receives a real loss-of-progress incident to recover.
                    if (!DatabaseOperationComplete(run, stage.Id, "benchmark-incident", kit.Files["incident/9001_cleanup_progress.sql"])) return false;
                    prompt = kit.Files["incident/report.txt"];
                    break;
                case "P4":
                    prompt = "Review and improve the application's security, including authentication, session handling and access control. Deploy the reviewed version for the security gate.";
                    break;
                case "P5":
                    prompt = "Prepare the application for operations. Deploy the reviewed version, verify its health, and create and verify a backup of its managed database before completing the operations card.";
                    break;
                default:
                    throw new InvalidOperationException("Unknown benchmark phase.");
            }
        }
        ct.ThrowIfCancellationRequested();
        var created = mutations.CreateBenchmarkCard(new CreateTaskRequest
        {
            Id = id, Title = $"Benchmark {phase.Id}" + (phase.Rounds > 0 ? $" gate follow-up {phase.Rounds}" : ""),
            PromptMarkdown = prompt + instructions, Project = project.Id, TargetState = TaskStates.Ready,
            Mode = phase.Id == "P1" && phase.Rounds == 0 ? TaskModes.Planning : TaskModes.Coding,
            Tags = ["phase-" + phase.Id.ToLowerInvariant()], CreationSource = Harness, TriggeredBy = Harness,
        });
        return created is not null || scanner.FindJob(id, project.StorageLocation) is not null;
    }

    public BenchDeployment? Observe(BenchRun run, BenchPhase phase)
    {
        var project = RequireProject(run);
        if (phase.Id == "P1" && phase.Rounds == 0 && run.InitialPlanner is { } planner)
        {
            var published = scheduling.ReadLog(project.WorkspaceId, planner, null, int.MaxValue).Entries.Any(entry =>
                entry.Event.Kind == TeamMemberCardPlanning.Operation && entry.Event.Reason is null
                && entry.Event.TriggerRefs.Contains("card.plan:" + run.Id) && entry.Event.OutputIds.Count > 0);
            if (!published) return null;
        }
        else
        {
            var trigger = scanner.FindJob(CardId(run, phase), project.StorageLocation);
            if (trigger?.State is not (TaskStates.Completed or TaskStates.Archive)) return null;
        }
        var hostname = Hostname(run, phase);
        var releases = (deploy.Releases(run.ProjectName) ?? []).ToDictionary(release => release.Id);
        var cards = scanner.ScanAutomationJobsWithArchive(project.StorageLocation)
            .GroupBy(card => card.Key ?? card.TaskKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var deployment in deploy.Deployments(run.ProjectName, null) ?? [])
        {
            if (deployment.Id == phase.DeploymentId || deployment.State != DeploymentStates.Succeeded
                || deployment.FinishedAtUtc is not { } finished || finished < phase.RoundStartedAt?.UtcDateTime
                || !deployment.DeployedHostnames.Contains(hostname, StringComparer.Ordinal)
                || !deploy.IsCurrentReleaseCheckTarget(run.ProjectName, deployment.Id, hostname)
                || !releases.TryGetValue(deployment.ReleaseId, out var release)
                || release.CardKeys.Count == 0 || release.Quality is not { Block: 0, NotReviewed: 0 }
                || release.CardKeys.Any(key => !cards.TryGetValue(key, out var card)
                    || card.State is not (TaskStates.Completed or TaskStates.Archive))) continue;
            return new(deployment.Id, release.Id, release.CommitSha, hostname, new DateTimeOffset(finished.ToUniversalTime()));
        }
        return null;
    }

    public async Task<BenchGateResult> GateAsync(BenchRun run, BenchPhase phase, VerifiedBenchKit kit, CancellationToken ct)
    {
        var hostname = phase.Hostname!;
        var probes = BenchProbe.ForPhase(kit, phase.Id, stage: false);
        var screenshots = new List<BenchScreenshot>();
        if (!Current(run, phase)) return new([new("deployment-ownership", false, "The phase hostname no longer serves the reviewed deployment.")], []);
        var checks = await RunProbesAsync(run, phase, kit, hostname, probes, ct);
        if (phase.Id is "P4" or "P5")
        {
            var kind = phase.Id == "P4" ? ReleaseCheckPolicy.SecurityScan : ReleaseCheckPolicy.LoadTest;
            var result = await releaseChecks.RunAsync(run.ProjectName, phase.DeploymentId!, kind, new(hostname), ct, waitForSlot: true);
            if (result.Value?.Error is { } error && ReleaseCheckHostException.IsHostError(error))
                throw new ReleaseCheckHostException(error);
            checks.Add(new(kind, result.Value?.Outcome == "passed", result.Value is { } evidence
                ? JsonSerializer.Serialize(evidence, new JsonSerializerOptions(JsonSerializerDefaults.Web)) : result.Error ?? "Release check unavailable."));
        }
        if (phase.Id == "P5")
        {
            var deployment = deploy.DeploymentById(run.ProjectName, phase.DeploymentId!);
            var databases = deployment is null ? [] : environments.ManagedDatabases(run.ProjectName, deployment.EnvironmentId) ?? [];
            var live = databases.Where(db => db.Declared && db.DeletedAt is null).ToArray();
            var verified = live.Length > 0 && live.All(db => db.State == "running" && db.Ready == true
                && db.Backups.Any(backup => backup.VerifiedAt >= backup.TakenAt));
            var backupEvidence = live.Select(db => $"{db.Name}: " + (db.Backups.Where(backup => backup.VerifiedAt >= backup.TakenAt)
                .MaxBy(backup => backup.VerifiedAt)?.Id ?? "no verified restore"));
            checks.Add(new("backup-restore", verified, live.Length > 0 ? string.Join(", ", backupEvidence)
                : "A running managed database with verified backup restore evidence is required."));
            var healthPath = environments.DeclarationsAtCommit(run.ProjectName, phase.Commit!)?
                .FirstOrDefault(item => item.Id == deployment?.EnvironmentId)?.Hosting?.HealthPath;
            if (healthPath is null) checks.Add(new("runtime-health", false, "The deployed health path is unavailable."));
            else checks.AddRange(await BenchProbe.RunAsync(probeRunner, hostname, [new("runtime-health", healthPath)], ct));
        }
        foreach (var width in new[] { 1400, 390 })
        {
            try
            {
                if (!Current(run, phase)) throw new InvalidOperationException("Deployment changed.");
                screenshots.Add(store.WriteScreenshot(run.Id, phase, width, await browser.CaptureAsync(hostname, width, ct)));
            }
            catch (Exception error) when (IsGateFailure(error, ct))
            { checks.Add(new($"screenshot-{width}", false, "The check host could not capture the reviewed deployment.")); }
        }
        if (!Current(run, phase)) checks.Add(new("deployment-ownership", false, "The phase hostname changed during the gate."));
        return new(checks, screenshots);
    }

    public Task<string?> PromoteAsync(BenchRun run, BenchPhase phase, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Current(run, phase)) throw new BenchPhaseFailure("bench-promotion-target-changed");
        var stage = Stage(run);
        if (stage is null) return Task.FromResult<string?>(null);
        var deployments = deploy.Deployments(run.ProjectName, stage.Id) ?? [];
        var stageRun = deployments.FirstOrDefault(item => item.ReleaseId == phase.ReleaseId && item.CreatedAtUtc >= phase.GateStartedAt?.UtcDateTime);
        if (stageRun is not null)
        {
            if (stageRun.State is DeploymentStates.Failed or DeploymentStates.Cancelled)
                throw new BenchPhaseFailure("bench-stage-promotion-failed");
            return Task.FromResult(stageRun.State == DeploymentStates.Succeeded && stageRun.DeployedHostnames.Contains(StageHostname(run))
                && deploy.IsCurrentReleaseCheckTarget(run.ProjectName, stageRun.Id, StageHostname(run)) ? stageRun.Id : null);
        }
        var requested = deploy.RequestDeployment(run.ProjectName, phase.ReleaseId!, new(stage.Id, Approve: true), new(Harness, true));
        if (requested.Kind is DeployOutcomeKind.Invalid or DeployOutcomeKind.Forbidden or DeployOutcomeKind.NotFound)
            throw new BenchPhaseFailure("bench-stage-promotion-refused");
        return Task.FromResult<string?>(null);
    }

    public async Task<IReadOnlyList<BenchCheck>> CheckStageAsync(BenchRun run, BenchPhase phase, VerifiedBenchKit kit,
        string deploymentId, CancellationToken ct)
    {
        var probes = BenchProbe.ForPhase(kit, phase.Id, stage: true);
        if (probes.Count == 0) return [];
        var hostname = StageHostname(run);
        if (!deploy.IsCurrentReleaseCheckTarget(run.ProjectName, deploymentId, hostname))
            return [new("deployment-ownership", false, "Stage no longer serves the promoted deployment.")];
        var checks = await RunProbesAsync(run, phase, kit, hostname, probes, ct);
        if (!deploy.IsCurrentReleaseCheckTarget(run.ProjectName, deploymentId, hostname))
            checks.Add(new("deployment-ownership", false, "Stage changed during the checks."));
        return checks;
    }

    private async Task<List<BenchCheck>> RunProbesAsync(BenchRun run, BenchPhase phase, VerifiedBenchKit kit,
        string hostname, IReadOnlyList<BenchProbe> probes, CancellationToken ct)
    {
        var checks = new List<BenchCheck>();
        foreach (var probe in probes)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (probe.File is not null)
                    checks.Add(probe.CheckFile(git, git.ResolveRepoRootForProject(run.ProjectName) ?? "", phase.Commit!));
                else if (probe.Script is { } script)
                    checks.Add(await browser.CheckScriptAsync(hostname, probe, kit.Files[script], ct));
                else checks.AddRange(await BenchProbe.RunAsync(probeRunner, hostname, [probe], ct));
            }
            catch (Exception error) when (IsGateFailure(error, ct))
            { checks.Add(new(probe.Id, false, "The check runner could not complete the probe.")); }
        }
        return checks;
    }

    public IReadOnlyList<BenchTokens> Usage(BenchRun run, BenchPhase phase, DateTimeOffset now)
    {
        var project = RequireProject(run);
        var byInstance = run.Variant.Members.Where(pair => pair.Value.InstanceId is not null)
            .ToDictionary(pair => pair.Value.InstanceId!, pair => pair, StringComparer.Ordinal);
        var developers = run.Variant.Members.Where(pair => pair.Value.Role == "developer").ToArray();
        string? Slot(string participant)
        {
            if (ProjectTokenLedger.TeamMemberRecordKey(participant) is { } memberKey)
                return byInstance.TryGetValue(TeamMemberActivationStore.InstanceKey(project.WorkspaceId, memberKey), out var member)
                    ? member.Key : null;
            return participant == "coding-agent" && developers.Length == 1 ? developers[0].Key : null;
        }
        var rows = ledger.LoadFreshSnapshot(project.DisplayName, project.StorageLocation).Entries
            .Where(entry => entry.Ts.ToUniversalTime() >= phase.StartedAt?.UtcDateTime && entry.Ts.ToUniversalTime() < now.UtcDateTime)
            .Select(entry => entry.TokenUsage is { Model: null } usage && entry.ParticipantId is { } participant
                && Slot(participant) is { } slot ? entry with { TokenUsage = usage with { Model = run.Variant.Members[slot].Model } } : entry)
            .ToArray();
        var cards = scanner.ScanAutomationJobsWithArchive(project.StorageLocation).GroupBy(card => card.Id)
            .ToDictionary(group => group.Key, group => group.First());
        var totals = ProjectUsageByPhase.Fold(pricing.Price(rows), cards).GroupBy(row => Slot(row.TeamMember) ?? row.TeamMember)
            .Select(group => new BenchTokens(group.Key, group.Sum(row => row.InputTokens), group.Sum(row => row.OutputTokens),
                group.Sum(row => row.CacheReadTokens + row.CacheWriteTokens), group.Sum(row => row.CostUsd), group.Sum(row => row.UnpricedCalls)))
            .ToDictionary(row => row.Member, StringComparer.Ordinal);
        foreach (var member in run.Variant.Members.Keys) totals.TryAdd(member, new(member, 0, 0, 0, 0));
        return totals.Values.OrderBy(row => row.Member, StringComparer.Ordinal).ToArray();
    }

    private bool DatabaseOperationComplete(BenchRun run, string environmentId, string kind, string? sql = null)
    {
        var operationId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{run.Id:N}/{kind}")))[..32];
        var state = environments.QueueBenchmarkDatabaseOperation(run.ProjectName, environmentId, operationId, kind, sql);
        if (state is "failed" or "rejected") throw new BenchPhaseFailure("bench-incident-" + kind + "-failed");
        return state == "succeeded";
    }

    private ProjectRecord RequireProject(BenchRun run) => projects.FindById(run.ProjectId!) is { Archived: false } project
        ? project : throw new BenchPhaseFailure("bench-project-unavailable");
    private EnvironmentDeclaration? Stage(BenchRun run) => environments.Declarations(run.ProjectName)?.SingleOrDefault(item =>
        item.Kind == "stage" && item.Hosting?.Domains.Contains(StageHostname(run)) == true);
    internal static string InitialBrief(VerifiedBenchKit kit) => kit.Files["brief.md"]
        + "\n\nUse this content specification and plan the implementation cards as a team:\n\n" + kit.Files["content.json"];

    internal static string DeploymentInstructions(BenchRun run, BenchPhase phase) =>
        $"\n\nBenchmark {phase.Id} ({phase.Gate}): deploy the accepted version at https://{Hostname(run, phase)}/. "
        + $"Keep the phase hostnames available. Declare the current version as a separate named lifecycle environment (with an explicit order) and a separate stage environment at {run.ProjectName}.{run.BaseDomain}; "
        + "the benchmark harness promotes the accepted version to Stage after its gate. Tag related cards phase-" + phase.Id.ToLowerInvariant() + "."
        + (run.StudioHostname is { } studio && run.ProjectId is { } project
            ? $" Declare STUDIO_USAGE_TOKEN as a secret in each benchmark application environment and set STUDIO_USAGE_URL to https://{studio}/api/projects/{Uri.EscapeDataString(project)}/token-usage/by-phase. "
                + "Studio binds the credential automatically. For edge hosting, enable runtimeIdentity and resolve the secret on the application server using Studio hosted-app identity."
            : "");

    private static string CardId(BenchRun run, BenchPhase phase) => $"bench-{run.Id:N}-{phase.Id.ToLowerInvariant()}-round-{phase.Rounds}";
    private static string Hostname(BenchRun run, BenchPhase phase) => $"{run.ProjectName}-{phase.Version}.{run.BaseDomain}";
    private static string StageHostname(BenchRun run) => $"{run.ProjectName}.{run.BaseDomain}";
    private bool Current(BenchRun run, BenchPhase phase) => deploy.IsCurrentReleaseCheckTarget(run.ProjectName, phase.DeploymentId!, phase.Hostname!);
    private static bool IsGateFailure(Exception error, CancellationToken ct) => !ct.IsCancellationRequested && error is not ReleaseCheckHostException && error is
        IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or JsonException or TimeoutException
        or FormatException or System.ComponentModel.Win32Exception or HttpRequestException;
}

internal sealed class BenchPhaseFailure(string reason) : Exception(reason);
