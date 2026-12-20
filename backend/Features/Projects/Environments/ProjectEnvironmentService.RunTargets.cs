using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Projects;

// IP-1 run-target protocol on top of the deploy queue. Both routes run under
// the queue's gate. A project Studio cannot read completely contributes
// neither specs nor removals: the host keeps its apps exactly as they are.
// A production or stage environment leaves its host only after an operator
// confirms the pending removal or the repository holds a tombstone for it.
public sealed partial class ProjectEnvironmentService
{
    internal DeployJob? HostedAppDeployment(string project, string environment, string artifact, string host)
    {
        lock (_gate)
        {
            var (declarations, _, _) = ReadRunTargetDeclarations(project);
            if (declarations?.Any(item => item.Id == environment && item.TargetHostId == host
                    && item.Hosting?.RuntimeIdentity == true) != true
                || TryLoad(project) is not { } state
                || !state.Placements.Any(item => item.EnvironmentId == environment && item.HostId == host
                    && item.MissingSince is null))
                return null;

            var matching = state.Jobs.Where(job => job.EnvironmentId == environment && job.Artifact == artifact
                && !job.IsStop && job.Tenant is null);
            var now = _clock.GetUtcNow().UtcDateTime;
            var candidate = matching.LastOrDefault(job => job.Status == "claimed" && job.HostId == host
                && RunTargetDesiredStatePolicy.Lease(job, now) == RunTargetLeaseAction.Renew);
            if (candidate is not null)
                return VerifyRelease(project, candidate, state, requireRelease: false).Job is { Hosting.RuntimeIdentity: true } verified
                    ? verified with { EnvironmentKind = SnapshotKind(verified, state) } : null;

            var settled = state.History.LastOrDefault(item => item.EnvironmentId == environment
                && item.Item.Status is "healthy" or "rolled-back" or "stopped")?.Item;
            // The kept previous revision can start during a local crash rollback, before Studio receives the report.
            if (settled is null || settled.Status == "stopped"
                || settled.Artifact != artifact && settled.PreviousArtifact != artifact) return null;
            var deployed = matching.LastOrDefault(job => job.Status == "healthy");
            if (deployed?.Hosting?.RuntimeIdentity != true || deployed.HostId != host) return null;
            return deployed with { EnvironmentKind = SnapshotKind(deployed, state) };
        }
    }

    internal bool IsCurrentDeployedHostname(string project, string jobId, string hostname)
    {
        lock (_gate)
        {
            var state = TryLoad(project);
            var job = state?.Jobs.FirstOrDefault(item => item.Id == jobId && item.Status == "healthy");
            if (state is null || job is null || !job.DeployedHostnames.Contains(hostname, StringComparer.Ordinal)
                || RunTargetDesiredStatePolicy.AllowedDomains([hostname], _settings.Get(project).RunTargetDomainSuffixes).Count == 0)
                return false;
            var latest = state.Jobs.LastOrDefault(item => item.EnvironmentId == job.EnvironmentId
                && item.Tenant == job.Tenant && item.RunbookName is null && item.Status is "healthy" or "stopped" or "queued" or "claimed");
            if (latest?.Id != job.Id) return false;
            try
            {
                var path = DomainClaimsPath(job.HostId);
                var claims = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, RunTargetDomainClaim>>(
                    File.ReadAllText(path), _json) : null;
                return claims?.GetValueOrDefault(hostname) is { } claim && claim.EnvironmentId == job.EnvironmentId
                    && string.Equals(claim.Project, project, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return false;
            }
        }
    }

    /// <summary>Runtime incidents without a second declaration read, which may fail for an unrelated broken file.</summary>
    public IReadOnlyDictionary<string, RuntimeIncident> RuntimeIncidents(string project)
    {
        lock (_gate)
        {
            return TryLoad(project)?.RuntimeIncidents
                .GroupBy(row => row.EnvironmentId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last().Incident, StringComparer.Ordinal)
                ?? new Dictionary<string, RuntimeIncident>(StringComparer.Ordinal);
        }
    }

    /// <summary>Last successful container templates owned by one deploy host, including existing deployments.</summary>
    public IReadOnlyList<DeployHostContainerTarget> ContainerTargets(string hostId)
    {
        lock (_gate)
        {
            if (!Identifier.IsMatch(hostId)) return [];
            var targets = new List<DeployHostContainerTarget>();
            foreach (var watch in _scanner.GetWatchPaths())
            {
                var (declarations, _, _) = ReadRunTargetDeclarations(watch.Name);
                var state = TryLoad(watch.Name);
                if (declarations is null || state is null) continue;
                foreach (var environment in declarations.Where(item => item.TargetHostId == hostId
                             && item.Template == "container" && item.Hosting is null && item.SshSteps.Count == 0))
                foreach (var job in state.Jobs.Where(job => job.EnvironmentId == environment.Id && job.HostId == hostId
                             && job.Template == "container" && job.Status == "healthy" && !job.IsStop)
                             .GroupBy(job => job.Tenant, StringComparer.Ordinal)
                             .Select(group => group.Last()).Where(job => job.FederationTarget is null))
                    targets.Add(new(watch.Name, environment.Id, ContainerName(job), job.Artifact));
            }
            return targets;
        }
    }

    private static string ContainerName(DeployJob job)
    {
        var project = job.Project.Length <= 64 && job.Project.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            ? job.Project
            : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(job.Project)))[..16]
                .ToLowerInvariant();
        return "deploy-" + project + "-" + job.EnvironmentId + (job.Tenant is null ? "" : "-" + job.Tenant);
    }

    /// <summary>
    /// Desired state of every edge-hosted environment placed on this host. An
    /// open deploy job is claimed, or its lease renewed, by the same read, so a
    /// polling host keeps the job while it converges. Unreadable projects with
    /// a placement on this host are listed in <see cref="RunTargetDesiredState.Skipped"/>;
    /// an environment leaves the host only through <see cref="RunTargetDesiredState.Removals"/>.
    /// A domain is offered only under the project's operator-owned suffixes.
    /// </summary>
    public RunTargetDesiredState DesiredState(string hostId)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            if (!Identifier.IsMatch(hostId)) return new(hostId, now, [], [], []);
            var skipped = new List<RunTargetSkip>();
            var removals = new List<RunTargetRemoval>();
            var projects = new List<RunTargetProjectRead>();
            foreach (var project in _scanner.GetWatchPaths().Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var (declarations, tombstones, reason) = ReadRunTargetDeclarations(project);
                var state = TryLoad(project);
                if (declarations is null || state is null)
                {
                    // Only a host the project is placed on hears about it. With
                    // unreadable state the placements are unknown, and the host
                    // keeps its apps all the same.
                    if (state?.Placements.Any(item => item.HostId == hostId) == true)
                        skipped.Add(new(project, reason ?? "declarations-missing"));
                    continue;
                }
                var before = JsonSerializer.Serialize(state, _json);
                AdvanceQueue(state);
                var hosted = declarations.Where(item => item.TargetHostId == hostId && item.Hosting is not null).ToArray();
                var placement = RunTargetDesiredStatePolicy.Place(state.Placements, hostId,
                    hosted.Select(item => new RunTargetHostedEnvironment(item.Id, item.Kind)).ToArray(), tombstones, now);
                state.Placements = [.. placement.Placements];
                removals.AddRange(placement.Removals.Select(id => new RunTargetRemoval(project, id)));
                projects.Add(new(project, declarations, hosted, state, before));
            }

            // Lease before claiming domains: the open job's approved snapshot,
            // or the last healthy job's snapshot, owns the running routes.
            var projected = new List<(RunTargetProjectRead Read, RunTargetEnvironmentSpec Spec)>();
            var databaseDeletions = new List<RunTargetDatabaseDeletion>();
            var databaseOperations = new List<RunTargetDatabaseOperation>();
            foreach (var read in projects)
            {
                var databases = new List<(string, IReadOnlyList<ProjectDatabaseDefinition>)>();
                foreach (var declaration in read.Hosted)
                {
                    RefuseMajorDatabaseChange(read, declaration, hostId, now);
                    var job = LeaseJob(read, declaration, hostId, now);
                    var history = read.State.History.Where(row => row.EnvironmentId == declaration.Id)
                        .Select(row => row.Item).ToArray();
                    var settled = history.LastOrDefault(item => item.Status is "healthy" or "rolled-back");
                    var deployedJob = settled is null ? null : read.State.Jobs.LastOrDefault(item =>
                        item.EnvironmentId == declaration.Id && item.Artifact == settled.Artifact && item.Status == "healthy");
                    databases.Add((declaration.Id, (job ?? deployedJob)?.Databases ?? []));
                    projected.Add((read, RunTargetDesiredStatePolicy.Project(read.Project, declaration, job, history, deployedJob, _secretKeys.Canonical(read.Project))));
                }
                TrackDatabases(read.State, hostId, databases);
                databaseDeletions.AddRange(DatabaseDeletions(read.Project, read.State, hostId));
                databaseOperations.AddRange(DatabaseOperations(read.Project, read.State, hostId,
                    read.Hosted.Select(item => item.Id).ToArray(), now));
            }

            // An owner Studio does not see as hosted keeps its domains while the
            // host may still route them: its project was skipped or is gone from
            // Studio, or its removal has not been confirmed yet.
            bool UnseenOwnerKeeps(RunTargetDomainClaim claim)
            {
                var owner = projects.FirstOrDefault(item => string.Equals(item.Project, claim.Project, StringComparison.OrdinalIgnoreCase));
                return owner is null || owner.State.Placements.Any(item => item.HostId == hostId && item.EnvironmentId == claim.EnvironmentId);
            }
            var claimsPath = DomainClaimsPath(hostId);
            var storedClaims = File.Exists(claimsPath) ? File.ReadAllText(claimsPath) : null;
            // A corrupt claims file fails the poll instead of resetting ownership.
            var claims = RunTargetDesiredStatePolicy.ClaimDomains(
                (storedClaims is null ? null : JsonSerializer.Deserialize<Dictionary<string, RunTargetDomainClaim>>(storedClaims, _json))
                    ?? new Dictionary<string, RunTargetDomainClaim>(),
                projected.Select(item => new RunTargetDomainCandidate(item.Spec.Project, item.Spec.EnvironmentId,
                    RunTargetDesiredStatePolicy.AllowedDomains(item.Spec.Domains,
                        _settings.Get(item.Spec.Project).RunTargetDomainSuffixes))).ToArray(),
                UnseenOwnerKeeps, now);

            var environments = new List<RunTargetEnvironmentSpec>();
            foreach (var item in projected)
            {
                var allowed = RunTargetDesiredStatePolicy.AllowedDomains(item.Spec.Domains,
                    _settings.Get(item.Spec.Project).RunTargetDomainSuffixes);
                var restricted = item.Spec with { Domains = allowed,
                    RefusedDomains = item.Spec.Domains.Except(allowed, StringComparer.Ordinal).ToArray() };
                var claimed = RunTargetDesiredStatePolicy.ApplyClaims(restricted, claims);
                if (claimed.JobId is { } jobId)
                {
                    var index = item.Read.State.Jobs.FindIndex(job => job.Id == jobId);
                    if (index >= 0)
                        item.Read.State.Jobs[index] = item.Read.State.Jobs[index] with { OfferedHostnames = claimed.Domains };
                }
                environments.Add(claimed with { RefusedDomains = restricted.RefusedDomains!
                    .Concat(claimed.RefusedDomains ?? []).ToArray() });
            }
            foreach (var read in projects)
            {
                if (JsonSerializer.Serialize(read.State, _json) != read.Before) Save(read.Project, read.State);
            }
            var claimsText = JsonSerializer.Serialize(claims, _json);
            if (claimsText != (storedClaims ?? JsonSerializer.Serialize(new Dictionary<string, RunTargetDomainClaim>(), _json)))
                WriteStoreFile(claimsPath, claimsText);
            return new(hostId, now, environments, skipped, removals, databaseDeletions, databaseOperations);
        }
    }

    /// <summary>
    /// Keeps the latest sanitized observation per environment placed on this
    /// host, ends removal signals the host confirms (keeping a record with the
    /// decision and its actor), and queues a rollback when the host rolled back
    /// from a crash-looping release.
    /// </summary>
    public int RecordObserved(string hostId, RunTargetObservedReport report) => RecordObserved(hostId, report, null);

    /// <param name="measured">Receives each database record the report changed, for the operations intake (AGT-3878).</param>
    public int RecordObserved(string hostId, RunTargetObservedReport report,
        ICollection<(string Project, ManagedDatabaseRecord Record)>? measured)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            var accepted = 0;
            foreach (var group in (report.Environments ?? []).GroupBy(item => item.Project, StringComparer.Ordinal))
            {
                var (declarations, _, reason) = ReadRunTargetDeclarations(group.Key);
                if (declarations is null && reason is null) continue;
                if (TryLoad(group.Key) is not { } state) continue;
                var before = JsonSerializer.Serialize(state, _json);
                foreach (var observation in group)
                {
                    if (observation.State == "removed")
                    {
                        var placement = state.Placements.FirstOrDefault(item => item.HostId == hostId
                            && item.EnvironmentId == observation.EnvironmentId);
                        if (placement is null || !RunTargetDesiredStatePolicy.AcceptsRemoval(placement)) continue;
                        state.Placements.Remove(placement);
                        state.Observed.RemoveAll(row => row.EnvironmentId == observation.EnvironmentId);
                        state.RuntimeIncidents.RemoveAll(row => row.EnvironmentId == observation.EnvironmentId);
                        state.RunTargetRemovals.Add(RunTargetDesiredStatePolicy.Removed(placement, now));
                        _quota?.SetProjectEnvironment(group.Key, SlotKey(observation.EnvironmentId), false);
                        if (state.RunTargetRemovals.Count > RunTargetDesiredStatePolicy.MaxRemovalRecords)
                            state.RunTargetRemovals.RemoveRange(0,
                                state.RunTargetRemovals.Count - RunTargetDesiredStatePolicy.MaxRemovalRecords);
                        accepted++;
                        continue;
                    }
                    // Without a valid declaration the host cannot be checked.
                    var declaration = declarations?.FirstOrDefault(item => item.Id == observation.EnvironmentId);
                    if (declaration is null || declaration.TargetHostId != hostId
                        || declaration.Hosting is null && (declaration.Template != "container" || declaration.SshSteps.Count > 0))
                        continue;
                    var sanitized = RunTargetDesiredStatePolicy.Sanitize(observation, now);
                    if (sanitized is null) continue;
                    accepted++;
                    var stored = state.Observed.LastOrDefault(row => row.EnvironmentId == declaration.Id)?.Observation;
                    if (declaration.Hosting?.RuntimeIdentity == true)
                        sanitized = sanitized with { CrashOutput = [] };
                    else if (sanitized.CrashOutput is { Count: 0 } && stored?.CrashOutput is { Count: > 0 }
                        && sanitized.RunningArtifact == stored.RunningArtifact)
                        sanitized = sanitized with { CrashOutput = stored.CrashOutput };
                    var newRollback = sanitized.Events.Any(item => item.Kind == "crash-rollback"
                        && !(stored?.Events ?? []).Contains(item));
                    var crashKind = sanitized.State == "crash-loop" ? "crash-loop" : newRollback ? "crash-rollback" : null;
                    var incidentRow = state.RuntimeIncidents.LastOrDefault(row => row.EnvironmentId == declaration.Id);
                    if (crashKind is not null)
                    {
                        var prior = incidentRow?.Incident;
                        var incident = prior is { EndedAt: null }
                            ? prior with { Kind = crashKind, UpdatedAt = now, Restarts = sanitized.Restarts }
                            : new RuntimeIncident($"{declaration.Id}/{now:yyyyMMddTHHmmssZ}", crashKind, now, now,
                                sanitized.Restarts);
                        state.RuntimeIncidents.RemoveAll(row => row.EnvironmentId == declaration.Id);
                        state.RuntimeIncidents.Add(new(declaration.Id, incident));
                    }
                    else if (incidentRow?.Incident is { EndedAt: null } open
                        && sanitized.State == "running" && stored is not null && sanitized.ObservedAt > stored.ObservedAt)
                    {
                        state.RuntimeIncidents.Remove(incidentRow);
                        state.RuntimeIncidents.Add(new(declaration.Id, open with { EndedAt = now, UpdatedAt = now }));
                    }
                    if (RunTargetDesiredStatePolicy.Supersedes(stored, sanitized))
                    {
                        state.Observed.RemoveAll(row => row.EnvironmentId == declaration.Id);
                        state.Observed.Add(new(declaration.Id, sanitized));
                    }
                    var deployed = state.History.LastOrDefault(row => row.EnvironmentId == declaration.Id)?.Item.Artifact;
                    if (RunTargetDesiredStatePolicy.NewCrashRollback(stored, sanitized, deployed)
                        && !state.Jobs.Any(job => job.EnvironmentId == declaration.Id && job.Status is "queued" or "claimed"))
                        QueueRollback(group.Key, declaration, state, "crash-rollback");
                }
                if (JsonSerializer.Serialize(state, _json) != before) Save(group.Key, state);
            }
            return accepted + RecordDatabaseObservations(hostId, report.Databases ?? [], now, measured)
                + RecordDatabaseOperationResults(hostId, report.DatabaseOperations ?? [], now);
        }
    }

    /// <summary>Publish durable incident transitions after an authenticated host observation was stored.</summary>
    public int PublishRuntimeIncidentEvents(OrchestratorLog activity, IEnumerable<string>? projects = null)
    {
        lock (_gate)
        {
            var published = 0;
            var requested = projects?.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var watch in _scanner.GetWatchPaths().Where(item => requested is null || requested.Contains(item.Name)))
            {
                if (TryLoad(watch.Name) is not { } state) continue;
                var (declarations, _, _) = ReadRunTargetDeclarations(watch.Name);
                var changed = false;
                foreach (var row in state.RuntimeIncidents.ToArray())
                {
                    var incident = row.Incident;
                    var name = declarations?.FirstOrDefault(item => item.Id == row.EnvironmentId)?.Name
                        ?? row.EnvironmentId;
                    if (!incident.OpenedEventRaised || incident.AlertedKind != incident.Kind)
                    {
                        var raised = activity.Append(watch.Path, new OrchestratorLogEntry
                        {
                            Ts = _clock.GetUtcNow().UtcDateTime,
                            Kind = OrchestratorLogKinds.Alert,
                            Topic = OrchestratorLogTopics.EnvironmentIncidentOpened,
                            Summary = $"{watch.Name} {name}: {(incident.Kind == "crash-rollback" ? "Crash rollback" : "Crash loop")} after {incident.Restarts} restarts",
                            Reasoning = $"Host observed container incident {incident.Id}.",
                        });
                        incident = incident with { OpenedEventRaised = incident.OpenedEventRaised || raised,
                            AlertedKind = raised ? incident.Kind : incident.AlertedKind };
                        changed |= raised;
                        if (raised) published++;
                    }
                    if (incident.EndedAt is not null && incident.OpenedEventRaised && !incident.RecoveryEventRaised)
                    {
                        var raised = activity.Append(watch.Path, new OrchestratorLogEntry
                        {
                            Ts = _clock.GetUtcNow().UtcDateTime,
                            Kind = OrchestratorLogKinds.Observation,
                            Topic = OrchestratorLogTopics.EnvironmentIncidentRecovered,
                            Summary = $"{watch.Name} {name}: container recovered after {incident.Restarts} restarts",
                            Reasoning = $"Host observed container recovery for incident {incident.Id}.",
                        });
                        incident = incident with { RecoveryEventRaised = raised };
                        changed |= raised;
                        if (raised) published++;
                    }
                    if (changed)
                    {
                        state.RuntimeIncidents.Remove(row);
                        state.RuntimeIncidents.Add(row with { Incident = incident });
                    }
                }
                if (changed) Save(watch.Name, state);
            }
            return published;
        }
    }

    /// <summary>
    /// Records the operator's decision to take a pending environment off its
    /// host (one host, or every host it is pending on). False when nothing is
    /// pending: the environment is still declared there, or already removing.
    /// </summary>
    public bool ConfirmRunTargetRemoval(string project, string environmentId, string? hostId, string actor)
    {
        if (!_scanner.GetWatchPaths().Any(item => string.Equals(item.Name, project, StringComparison.OrdinalIgnoreCase)))
            return false;
        lock (_gate)
        {
            if (TryLoad(project) is not { } state) return false;
            var now = _clock.GetUtcNow().UtcDateTime;
            var confirmed = false;
            for (var index = 0; index < state.Placements.Count; index++)
            {
                var placement = state.Placements[index];
                if (placement.EnvironmentId != environmentId || hostId is not null && placement.HostId != hostId) continue;
                if (RunTargetDesiredStatePolicy.ConfirmRemoval(placement, actor, now) is not { } decided) continue;
                state.Placements[index] = decided;
                confirmed = true;
            }
            if (confirmed) Save(project, state);
            return confirmed;
        }
    }

    private sealed record RunTargetProjectRead(string Project, IReadOnlyList<EnvironmentDeclaration> Declarations,
        EnvironmentDeclaration[] Hosted, State State, string Before);

    private DeployJob? LeaseJob(RunTargetProjectRead read, EnvironmentDeclaration declaration, string hostId, DateTime now)
    {
        var state = read.State;
        var job = state.Jobs.FirstOrDefault(item => item.EnvironmentId == declaration.Id
            && item.HostId == hostId && item.Status is "queued" or "claimed");
        if (job is null) return null;
        var action = RunTargetDesiredStatePolicy.Lease(job, now);
        if (action == RunTargetLeaseAction.Expire)
        {
            // A failed deploy step: the usual automatic rollback is queued and handed out on the next poll.
            Complete(read.Project, state, job, success: false, "deploy-step-failed", () => read.Declarations);
            return null;
        }
        var reserved = false;
        if (action == RunTargetLeaseAction.Claim && !TryAdmitClaim(read.Project, job, out reserved))
            return null;
        var leased = job with
        {
            Status = "claimed",
            ClaimedAt = now,
            LeaseToken = action == RunTargetLeaseAction.Renew ? job.LeaseToken : Guid.NewGuid().ToString("N"),
            FirstClaimedAt = job.FirstClaimedAt ?? now,
            ReservedSlot = job.ReservedSlot || reserved,
        };
        state.Jobs[state.Jobs.IndexOf(job)] = leased;
        if (action == RunTargetLeaseAction.Claim && job.Status == "queued")
            _quota?.RecordDeployStart(read.Project, leased.Id, leased.EnvironmentId);
        return leased;
    }

    /// <returns>
    /// The declarations and tombstoned ids of a complete read. Otherwise null
    /// with the skip reason, or with a null reason when Studio does not know
    /// the project.
    /// </returns>
    private (IReadOnlyList<EnvironmentDeclaration>? Declarations, IReadOnlySet<string> Tombstones, string? Skip)
        ReadRunTargetDeclarations(string project)
    {
        var none = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var (source, declarations, tombstones) = ReadDeclarations(project);
            return source switch
            {
                DeclarationSource.Read => (declarations, tombstones, null),
                DeclarationSource.CheckoutMissing => (null, none, "checkout-missing"),
                DeclarationSource.FolderMissing => (null, none, "declarations-missing"),
                _ => (null, none, null),
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            // The project's environment page reports the parse error.
            return (null, none, "declaration-invalid");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, none, "declaration-unreadable");
        }
    }

    private State? TryLoad(string project)
    {
        try
        {
            return Load(project);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string DomainClaimsPath(string hostId)
        => Path.Combine(StoreRoot(), "run-targets", SafeProjectName(hostId) + ".json");

    /// <summary>Flushes to disk before the rename, so a crash leaves the old claims or the new ones, never a torn file.</summary>
    private static void WriteStoreFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(content));
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, true);
    }
}
