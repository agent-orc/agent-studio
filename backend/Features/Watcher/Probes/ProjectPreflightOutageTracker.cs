using AgentStudio.Operator;
using AgentStudio.Shared;

namespace AgentStudio.Watcher;

internal sealed record ProjectPreflightObservation(string Project, string ProjectId,
    IReadOnlyList<(string Host, RunnerProjectPreflight? Proof)> Hosts, IReadOnlyList<TaskInfo> Ready)
{
    internal static ProjectPreflightObservation ForProject(string project, string projectId, string fingerprint,
        ProjectSettings settings, IEnumerable<TaskInfo> ready, IReadOnlyList<CapacityHost> codingHosts)
    {
        var hosts = codingHosts.Where(host => CodingCapacityService.Assigned(settings, host))
            .OrderBy(host => host.Name, StringComparer.OrdinalIgnoreCase)
            .Select(host => (host.Name, host.Identity?.RunnerProjectPreflights.FirstOrDefault(proof =>
                string.Equals(proof.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)
                && proof.RegistrationFingerprint == fingerprint)))
            .ToArray();
        return new(project, projectId, hosts, ready.ToArray());
    }
}

public sealed record ProjectPreflightOutage(string Project, string ProjectId, IReadOnlyList<string> Hosts,
    DateTime FirstFailureUtc, DateTime SinceUtc, string Error, IReadOnlyList<string> ReadyCards)
{
    internal const string Kind = "project-delivery-preflight-outage";
}

internal sealed class ProjectPreflightOutageTracker
{
    private readonly Lock _gate = new();
    private DateTime? _lastSweepUtc;
    private Dictionary<string, DateTime> _sinceByProject = new(StringComparer.OrdinalIgnoreCase);

    internal IReadOnlyList<ProjectPreflightOutage> Observe(IReadOnlyList<ProjectPreflightObservation> projects,
        DateTime now, Func<IReadOnlyCollection<WatcherCase>> readCases)
    {
        lock (_gate)
        {
            var retainedCases = _lastSweepUtc is null
                ? readCases().Where(item => item.LastDetails.GetValueOrDefault("stallKind") == ProjectPreflightOutage.Kind)
                    .ToDictionary(item => item.Subject!, StringComparer.OrdinalIgnoreCase)
                : null;
            var current = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            var outages = new List<ProjectPreflightOutage>();
            foreach (var project in projects)
            {
                if (project.Ready.Count == 0 || project.Hosts.Count == 0
                    || project.Hosts.Any(host => host.Proof is not { Status: "failed" }))
                    continue;

                // Observe the last reported outcome. Claim freshness is checked by the lease path.
                var failures = project.Hosts.Select(host => host.Proof!)
                    .OrderBy(proof => proof.FirstFailedAt ?? proof.CheckedAt).ToArray();
                var firstFailed = failures[0].FirstFailedAt ?? failures[0].CheckedAt;
                var allFailed = failures[^1].FirstFailedAt ?? failures[^1].CheckedAt;
                var oldestReady = project.Ready.Min(card => card.EnteredLaneAt == default ? now : card.EnteredLaneAt);
                var since = allFailed > oldestReady ? allFailed : oldestReady;
                var previousSweep = _lastSweepUtc;
                var previousSince = _sinceByProject.TryGetValue(project.ProjectId, out var observedSince)
                    ? observedSince : (DateTime?)null;
                if (retainedCases?.GetValueOrDefault($"project:{project.ProjectId}") is { } retained)
                {
                    previousSweep = retained.LastSeenUtc;
                    if (retained.State != WatcherCaseStates.Resolved) previousSince = retained.SinceUtc;
                }
                // A card already in Ready at the previous observation bridges a change
                // of oldest card. A newly failed host or a previously clear sweep starts a new window.
                if (previousSweep is { } last && since <= last)
                    since = previousSince ?? last;

                current[project.ProjectId] = since;
                var evidence = failures.FirstOrDefault(proof =>
                    proof.Detail.Contains("! [remote rejected]", StringComparison.Ordinal)
                    || proof.Detail.Contains("! [rejected]", StringComparison.Ordinal)) ?? failures[0];
                outages.Add(new(project.Project, project.ProjectId,
                    project.Hosts.Select(host => host.Host).ToArray(), firstFailed, since, evidence.Detail,
                    project.Ready.Select(card => card.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()));
            }

            _lastSweepUtc = now;
            _sinceByProject = current;
            return outages;
        }
    }
}
