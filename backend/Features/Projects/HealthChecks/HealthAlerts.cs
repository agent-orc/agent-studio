using System.Globalization;
using System.Text;
using AgentStudio.Diagnostics;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.Deploy;

namespace AgentStudio.Projects.HealthChecks;

/// <summary>A check with an open incident, with the probes that show it.</summary>
public sealed record FailingCheck(HealthCheckDefinition Check, HealthIncident Incident, IReadOnlyList<HealthSample> Evidence);

/// <summary>
/// Bounded side effects of the health checks (IP-14): one typed Activity entry and one card
/// per environment incident. Checks of that incident comment on its card.
/// Card creation is idempotent so a retried tick cannot duplicate a card. Targets appear
/// without user info and query strings.
/// </summary>
public sealed class HealthAlerts(TaskScannerService scanner, TaskMutationService mutations, TimelineLog timeline,
    OrchestratorLog activity, TimeProvider clock, ILogger<HealthAlerts> logger,
    TaskStateMachine states, DeployStore deployStore, IHealthIncidentContext? context = null)
{
    public const string Tag = "environment-health";
    private static readonly string[] TerminalLanes = [TaskStates.Completed, TaskStates.Archive];

    /// <returns>The incident with its card and event recorded, as far as they succeeded.</returns>
    public EnvironmentIncident ReportOpened(string project, EnvironmentDeclaration environment, EnvironmentIncident incident,
        EnvironmentHealthState state, IReadOnlyList<FailingCheck> failing)
    {
        var watchPath = WatchPath(project);
        if (watchPath is null) return incident;
        if (incident.CardId is null)
        {
            var slug = $"health-{environment.Id}-{incident.StartedAt:yyyyMMddHHmmss}";
            // A tick that created the card but crashed before saving its id finds it by slug.
            var cardId = OpenCard(slug, watchPath)?.Id;
            if (cardId is null)
            {
                HealthIncidentContext? snapshot = null;
                if (context is not null)
                {
                    try { snapshot = context.Read(project, environment.Id, incident.StartedAt); }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "environment-health incident context unavailable project={Project} incident={Incident}",
                            project, incident.Id);
                    }
                }
                cardId = mutations.CreateJob(IncidentBrief(project, environment, incident, failing, snapshot).Apply(new CreateTaskRequest
                {
                    Id = slug,
                    Title = $"Health incident: {environment.Name} · {Stamp(incident.StartedAt)}",
                    WatchPath = watchPath,
                    TargetState = TaskStates.Backlog,
                    TaskType = TaskTypes.Bug,
                    Tags = [Tag],
                    RequiresIntegration = false,
                    CreationSource = "environment-health",
                    CreatedBy = TimelineActors.System,
                }));
                if (cardId is null)
                    logger.LogWarning("environment-health card creation failed project={Project} incident={Incident}",
                        project, incident.Id);
            }
            incident = incident with { CardId = cardId };
            if (incident.CardId is not null) state.IncidentCardId = incident.CardId;
        }
        if (!incident.OpenedEventRaised)
        {
            var raised = activity.Append(watchPath, new OrchestratorLogEntry
            {
                Ts = clock.GetUtcNow().UtcDateTime,
                Kind = OrchestratorLogKinds.Alert,
                Topic = OrchestratorLogTopics.EnvironmentIncidentOpened,
                Summary = $"{project} {environment.Name}: {Describe(failing)}",
                Reasoning = $"Incident {incident.Id} started {Stamp(incident.StartedAt)}. Targets: "
                    + string.Join(", ", failing.Select(item => HealthTargets.Display(item.Check.Target))) + ".",
                JobId = incident.CardId,
            });
            incident = incident with { OpenedEventRaised = raised };
        }
        return incident;
    }

    /// <returns>True when the card of the environment incident shows that one more check fails.</returns>
    public bool ReportCheckFailing(string project, EnvironmentIncident incident, FailingCheck failing)
        => Card(project, incident.CardId) is { } card && Comment(card,
            $"Also failing: {Describe([failing])}, target {HealthTargets.Display(failing.Check.Target)}.",
            incident, failing.Incident.CheckId, "check-failing");

    /// <returns>True when the card shows that the check no longer fails while others still do.</returns>
    public bool ReportCheckRecovered(string project, EnvironmentIncident incident, HealthIncident check)
        => Card(project, incident.CardId) is { } card && Comment(card,
            $"{Ended(check)} Other checks are still failing.", incident, check.CheckId, "check-recovered");

    public EnvironmentIncident ReportRecovered(string project, EnvironmentIncident incident,
        IReadOnlyList<HealthIncident> checks)
    {
        if ((incident.RecoveryReported && incident.RecoveryCommentReported == true && incident.RecoveryMoveReported)
            || incident.EndedAt is not { } ended) return incident;
        var watchPath = WatchPath(project);
        if (watchPath is null) return incident;
        var duration = Duration(ended - incident.StartedAt);
        var removed = checks.Count > 0 && checks.All(check => check.EndReason == "check-removed");
        var stopped = checks.Count > 0 && checks.All(check => check.EndReason == "not-deployed");
        var how = removed ? "closed because its failing checks were removed from the declaration"
            : stopped ? "closed because the environment was stopped" : "recovered";
        var probes = checks.Sum(check => check.FailedProbes);
        var deployments = deployStore.ReadDeployments(project);
        var linkedDeployments = deployments.Where(run => run.IncidentId == incident.Id).ToArray();
        var linkedRunbooks = deployStore.ReadRunbookRuns(project).Where(run => run.IncidentId == incident.Id).ToArray();
        var releases = deployStore.ReadReleases(project).ToDictionary(item => item.Id, StringComparer.Ordinal);
        var running = deployments.Where(run => run.EnvironmentId == incident.EnvironmentId
                && run.State == DeploymentStates.Succeeded && run.FinishedAtUtc <= ended.UtcDateTime)
            .OrderByDescending(run => run.FinishedAtUtc).FirstOrDefault();
        var runningRelease = running is null ? "unknown" : releases.GetValueOrDefault(running.ReleaseId)?.Version ?? running.ReleaseId;
        var actions = linkedDeployments.Select(run => $"{run.Trigger} by {run.RequestedBy ?? "deploy-host"}"
                + $" release {releases.GetValueOrDefault(run.ReleaseId)?.Version ?? run.ReleaseId}: {run.State}")
            .Concat(linkedRunbooks.Select(run => $"runbook {run.Name} by {run.RequestedBy}"
                + $" release {(run.ReleaseId is null ? "unknown" : releases.GetValueOrDefault(run.ReleaseId)?.Version ?? run.ReleaseId)}: {run.State}")).ToArray();
        if (incident.RecoveryCommentReported != true)
        {
            var card = Card(project, incident.CardId);
            incident = incident with { RecoveryCommentReported = card is null || Comment(card,
                $"Environment {how} {Stamp(ended)} after {duration}; {probes} failed probes since "
                + $"{Stamp(incident.StartedAt)}. Running release: {runningRelease}. "
                + $"Actions: {(actions.Length == 0 ? "none" : string.Join("; ", actions))}. "
                + string.Join(" ", checks.Select(Ended)), incident, null, "recovered") };
        }
        var raised = incident.RecoveryReported || activity.Append(watchPath, new OrchestratorLogEntry
        {
            Ts = clock.GetUtcNow().UtcDateTime,
            Kind = OrchestratorLogKinds.Observation,
            Topic = OrchestratorLogTopics.EnvironmentIncidentRecovered,
            Summary = $"{project} {incident.EnvironmentName}: {how} after {duration} ({probes} failed probes)",
            Reasoning = $"Incident {incident.Id} closed.",
            JobId = incident.CardId,
        });
        var movedToTerminal = incident.RecoveryMoveReported;
        if (!movedToTerminal && incident.CardId is { } cardId)
        {
            var card = Card(project, cardId);
            if (card is not null)
            {
                mutations.SetJobRequiresIntegration(cardId, false, watchPath);
                var moved = states.MoveJob(cardId, TaskStates.Completed, watchPath,
                    cause: TimelineActors.System, expectedSourceState: card.State,
                    reason: $"Environment {how} after {duration}.");
                movedToTerminal = moved.Status == MoveJobStatus.Success;
                if (!movedToTerminal)
                    logger.LogWarning("environment-health card closure failed card={Card} status={Status}", cardId, moved.Status);
            }
            else movedToTerminal = true;
        }
        if (incident.CardId is null) movedToTerminal = true;
        return incident with { RecoveryReported = raised, RecoveryMoveReported = movedToTerminal };
    }

    /// <returns>True when the warning reached the Activity stream.</returns>
    public bool ReportCertificateExpiry(string project, EnvironmentDeclaration environment, HealthCheckDefinition check,
        DateTimeOffset notAfter, int thresholdDays, HealthCheckState state)
    {
        var watchPath = WatchPath(project);
        if (watchPath is null) return false;
        var daysLeft = Math.Max(0, (int)Math.Floor((notAfter - clock.GetUtcNow()).TotalDays));
        var target = HealthTargets.Display(check.Target);
        var text = $"{project} {environment.Name}: TLS certificate of {target} expires {Stamp(notAfter)} ({daysLeft} days left)";
        var card = OpenCard(state.CertificateCardId, watchPath);
        if (card is not null)
            timeline.Append(card.FolderPath, new TimelineEvent
            {
                Ts = clock.GetUtcNow().UtcDateTime,
                Kind = TimelineEventKinds.EnvironmentHealthUpdated,
                Actor = TimelineActors.System,
                Summary = $"Certificate warning at {thresholdDays} days: expires {Stamp(notAfter)}.",
                Details = new() { ["environmentId"] = environment.Id, ["checkId"] = check.Id,
                    ["certificateNotAfter"] = notAfter.ToString("O", CultureInfo.InvariantCulture), ["change"] = "certificate-warning" },
            });
        else
        {
            var slug = $"certificate-{environment.Id}-{check.Id}-{notAfter:yyyyMMdd}";
            var brief = new CardBrief(
                Summary: $"{text}. Renew the certificate before it expires. This card covers check `{check.Id}` only.",
                Goal: $"Renew the TLS certificate of {target} in environment `{environment.Id}` before {Stamp(notAfter)}.",
                Why: $"{text}.\n\n- Project: `{project}`\n- Environment: `{environment.Id}`\n"
                    + $"- Check: `{check.Id}` ({target})\n- Not after: {Stamp(notAfter)}\n- Warning threshold: {thresholdDays} days",
                Do: $"1. Renew or replace the certificate served by {target}.\n2. Confirm that check `{check.Id}` reports the new expiry date.",
                NotInThisCard: "Other checks and other environments. A certificate that later reaches its threshold receives its own card.",
                Acceptance: $"- Check `{check.Id}` reports a certificate that expires after {Stamp(notAfter)}.");
            state.CertificateCardId = scanner.FindJob(slug, watchPath)?.Id ?? mutations.CreateJob(brief.Apply(new CreateTaskRequest
            {
                Id = slug,
                Title = $"Renew TLS certificate: {environment.Name} {target}",
                WatchPath = watchPath,
                TargetState = TaskStates.Backlog,
                TaskType = TaskTypes.Chore,
                Tags = [Tag],
                CreationSource = "environment-health",
                CreatedBy = TimelineActors.System,
            }));
        }
        return activity.Append(watchPath, new OrchestratorLogEntry
        {
            Ts = clock.GetUtcNow().UtcDateTime,
            Kind = OrchestratorLogKinds.Alert,
            Topic = OrchestratorLogTopics.EnvironmentCertificateExpiring,
            Summary = text,
            Reasoning = $"Warning threshold {thresholdDays} days.",
            JobId = state.CertificateCardId,
        });
    }

    private TaskInfo? OpenCard(string? cardId, string watchPath)
        => cardId is null ? null
            : scanner.FindJob(cardId, watchPath) is { } card && !TerminalLanes.Contains(card.State) ? card : null;

    private TaskInfo? Card(string project, string? cardId)
        => cardId is not null && WatchPath(project) is { } watchPath ? scanner.FindJob(cardId, watchPath) : null;

    private bool Comment(TaskInfo card, string summary, EnvironmentIncident incident, string? checkId, string change)
    {
        var details = new Dictionary<string, string> { ["incidentId"] = incident.Id,
            ["environmentId"] = incident.EnvironmentId, ["change"] = change };
        if (checkId is not null) details["checkId"] = checkId;
        return timeline.Append(card.FolderPath, new TimelineEvent
        {
            Ts = clock.GetUtcNow().UtcDateTime,
            Kind = TimelineEventKinds.EnvironmentHealthUpdated,
            Actor = TimelineActors.System,
            Summary = summary,
            Details = details,
        });
    }

    private string? WatchPath(string project)
        => scanner.GetWatchPaths().FirstOrDefault(item =>
            string.Equals(item.Name, project, StringComparison.OrdinalIgnoreCase))?.Path;

    private static string Describe(IReadOnlyList<FailingCheck> failing)
        => string.Join("; ", failing.Select(item =>
            item.Check.Kind == "telemetry"
                ? $"{item.Incident.CheckId} fired ({item.Incident.FirstError})"
                : $"{item.Incident.CheckId} failed {item.Incident.FailedProbes} times in a row ({item.Incident.FirstError})"));

    private static string Ended(HealthIncident check)
        => check.EndReason == "check-removed"
            ? $"Check {check.CheckId} was removed from the declaration; its incident closed {Stamp(check.EndedAt ?? check.StartedAt)}."
            : check.EndReason == "not-deployed"
            ? $"The environment was stopped; check {check.CheckId} stopped probing and its incident closed {Stamp(check.EndedAt ?? check.StartedAt)}."
            : $"Check {check.CheckId} recovered {Stamp(check.EndedAt ?? check.StartedAt)} after {check.FailedProbes} "
                + (check.CheckId.StartsWith("telemetry-", StringComparison.Ordinal) ? "firing evaluations." : "failed probes.");

    private static CardBrief IncidentBrief(string project, EnvironmentDeclaration environment, EnvironmentIncident incident,
        IReadOnlyList<FailingCheck> failing, HealthIncidentContext? context)
    {
        var why = new StringBuilder();
        why.Append($"Health checks or telemetry rules of environment `{environment.Id}` in project `{project}` are failing.\n\n");
        why.Append($"- Incident: `{incident.Id}`\n- Started: {Stamp(incident.StartedAt)}\n");
        why.Append($"- Environment address: {HealthTargets.Display(environment.Address)} on host `{environment.TargetHostId}`\n");
        why.Append($"- Running release: {context?.ReleaseVersion ?? "Unknown (no deployed release recorded)"}\n");
        why.Append($"- Deployed: {(context?.DeployedAtUtc is { } deployed ? Stamp(new DateTimeOffset(deployed, TimeSpan.Zero)) : "Unknown")}\n");
        why.Append($"- Release cards: {(context?.ReleaseCards.Count > 0 ? string.Join(", ", context.ReleaseCards) : "None recorded")}\n");
        why.Append($"- Restart count: {(context?.Restarts?.ToString(CultureInfo.InvariantCulture) ?? "Telemetry unavailable")}\n");
        why.Append("\n### Last crash or error log lines\n\n");
        if (context?.ErrorLines.Count > 0)
            foreach (var line in context.ErrorLines)
                why.Append($"- {Stamp(line.At)} {line.Level}: {LogRedactor.Scrub(line.Message).Replace('\n', ' ').Replace('\r', ' ')}\n");
        else why.Append("No crash or error lines available from telemetry for this incident window.\n");
        foreach (var (check, checkIncident, evidence) in failing)
        {
            why.Append($"\n### Check `{check.Id}`\n\n");
            if (check.Kind == "telemetry")
                why.Append($"Rule fired since {Stamp(checkIncident.StartedAt)}: {checkIncident.FirstError}.\n\n");
            else
                why.Append($"Failed {checkIncident.FailedProbes} times in a row (threshold {check.FailureThreshold}) since {Stamp(checkIncident.StartedAt)}.\n\n");
            why.Append($"- Check: {check.Kind} `{HealthTargets.Display(check.Target)}`");
            if (check.Kind == "http") why.Append($", expects status {check.ExpectedStatus}");
            if (check.BodyContains is not null) why.Append(" and a body marker");
            if (check.Kind == "telemetry") why.Append(", evaluated from environment telemetry\n\n");
            else why.Append($", timeout {check.TimeoutSeconds} s, interval {check.IntervalSeconds} s\n\n");
            why.Append("| Time (UTC) | Result | Status | Latency | Error |\n|---|---|---|---|---|\n");
            foreach (var sample in evidence.TakeLast(10))
                why.Append($"| {Stamp(sample.At)} | {(sample.Ok ? "ok" : "failed")} | {sample.Status?.ToString(CultureInfo.InvariantCulture) ?? "-"} | "
                    + $"{(sample.LatencyMs is { } ms ? ms.ToString(CultureInfo.InvariantCulture) + " ms" : "-")} | {sample.Error ?? "-"} |\n");
        }

        var projectId = Uri.EscapeDataString(context?.ProjectId ?? project);
        var environmentId = Uri.EscapeDataString(environment.Id);
        var window = $"environmentId={environmentId}&since={Uri.EscapeDataString(incident.StartedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture))}";
        return new CardBrief(
            Summary: $"Health incident `{incident.Id}` in environment {environment.Name} of project {project} started {Stamp(incident.StartedAt)}: "
                + $"{Describe(failing)}. Find the cause and restore the failing checks. "
                + "Other checks that fail during this incident appear in this card's timeline; a later incident receives its own card.",
            Goal: $"Find the cause of health incident `{incident.Id}` in environment `{environment.Id}` and restore the failing checks.",
            Why: why.ToString(),
            Do: $"1. Read the log lines and the check samples under Why.\n"
                + $"2. [Open Operations](#/projects/{projectId}/deploy?view=operations&{window}) for the incident window.\n"
                + $"3. When the running release caused the failure, [roll back](#/projects/{projectId}/deploy?view=tools&environmentId={environmentId}); "
                + $"when a runbook covers it, [run the runbook](#/projects/{projectId}/deploy?view=runbooks&environmentId={environmentId}).",
            NotInThisCard: "Other checks that fail during this incident and their recoveries appear in this card's timeline. "
                + "A later incident receives its own card.",
            Acceptance: "- Every check listed under Why passes again and the incident closes.\n- The cause is recorded on this card.");
    }

    private static string Stamp(DateTimeOffset value)
        => value.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private static string Duration(TimeSpan value)
        => value.TotalHours >= 1
            ? $"{(int)value.TotalHours} h {value.Minutes} min"
            : $"{Math.Max(1, (int)Math.Round(value.TotalMinutes))} min";
}
