using AgentStudio.Projects;
using AgentStudio.Runtime;

namespace AgentStudio.Deploy;

/// <summary>The latest deploy of one production environment and the recorded full checks of its commit.</summary>
public sealed record ProductionCommit(string Environment, string Commit, ProductionDeployOutcome Deploy,
    IReadOnlyList<FullCheckFact> Checks);

/// <summary>
/// AGT-5469: what production runs, read from the deploy records. The records of
/// the installation itself describe its source project; for another project the
/// records of its declared production environments count, one row for each
/// environment and tenant. An environment without a record runs nothing yet.
/// </summary>
public sealed class ProductionReleaseEvidence(DeployRecordStore records, DeployStore deployments,
    InstanceDeployService instance, ProjectEnvironmentService environments, FullCheckEvidence checks, GitService git,
    TimeProvider clock, BuildIdentity? identity = null)
{
    /// <summary>How long recorded checks and an unanswered git question are reused between two passes.</summary>
    private static readonly TimeSpan Reuse = TimeSpan.FromMinutes(1);
    private const int Capacity = 512;

    // The caller runs one pass at a time, so plain dictionaries are enough.
    private readonly Dictionary<(string Project, string Commit), (DateTimeOffset At, IReadOnlyList<FullCheckFact> Checks)> _checks = [];
    private readonly Dictionary<(string Project, string Delivery, string Commit), (DateTimeOffset At, bool? Contained)> _contained = [];

    public async Task<IReadOnlyList<ProductionCommit>> ReadAsync(string project, CancellationToken ct)
    {
        var rows = new List<ProductionCommit>();
        foreach (var (environment, deploy) in LatestDeploys(project))
        {
            var recorded = await ChecksAsync(project, deploy.ToCommit, ct).ConfigureAwait(false);
            rows.Add(new(environment, deploy.ToCommit, Outcome(deploy),
                deploy.Project is null && FullCheckEvidence.DeployStep(deploy) is { } step ? [step, .. recorded] : recorded));
        }
        return rows;
    }

    public DeliveryContainment Contains(string project, CurrentDelivery delivery, string commit)
    {
        var merged = Ancestor(project, delivery.Sha, commit);
        if (merged != true && delivery.VerifiedIn is { } verified && verified != delivery.Sha)
            merged = Ancestor(project, verified, commit) switch { true => true, null => null, false => merged };
        return merged switch
        {
            true => DeliveryContainment.Contained,
            false => DeliveryContainment.NotContained,
            null => DeliveryContainment.Unreadable,
        };
    }

    private IEnumerable<(string Environment, DeployRecord Deploy)> LatestDeploys(string project)
    {
        // An attempt that stopped before the switch left production as it was.
        var attempts = records.Records().Where(row => row.Outcome != "stopped-before-switch");
        if (instance.IsSource(project))
            return attempts.Where(row => row.Project is null).OrderByDescending(row => row.StartedAtUtc).Take(1)
                .Select(row => (InstanceDeployService.EnvironmentName, row.At(clock.GetUtcNow())));
        var production = (environments.Declarations(project)
                ?? throw new InvalidOperationException($"The environments of {project} cannot be read."))
            .Where(environment => environment.Kind == EnvironmentKinds.Production)
            .ToDictionary(environment => environment.Id, environment => environment.Name, StringComparer.Ordinal);
        if (production.Count == 0) return [];
        var tenants = deployments.ReadDeployments(project).ToDictionary(run => run.Id, run => run.Tenant, StringComparer.Ordinal);
        return attempts.Where(row => row.EnvironmentId is { } id && production.ContainsKey(id)
                && string.Equals(row.Project, project, StringComparison.OrdinalIgnoreCase))
            .GroupBy(row => (Environment: row.EnvironmentId!, Tenant: tenants.GetValueOrDefault(row.Id)))
            .Select(group => (group.Key.Tenant is { } tenant ? $"{production[group.Key.Environment]} ({tenant})"
                    : production[group.Key.Environment], group.MaxBy(row => row.StartedAtUtc)!.At(clock.GetUtcNow())))
            .ToArray();
    }

    private ProductionDeployOutcome Outcome(DeployRecord deploy) => deploy.Outcome switch
    {
        "succeeded" when deploy.Project is null && identity is { Legacy: false }
            && !deploy.ToCommit.StartsWith(identity.Commit, StringComparison.OrdinalIgnoreCase) => ProductionDeployOutcome.RunsAnotherCommit,
        "succeeded" => ProductionDeployOutcome.Succeeded,
        "running" => ProductionDeployOutcome.Unfinished,
        _ => ProductionDeployOutcome.NotSuccessful,
    };

    private async Task<IReadOnlyList<FullCheckFact>> ChecksAsync(string project, string commit, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (_checks.TryGetValue((project, commit), out var known) && now - known.At < Reuse) return known.Checks;
        var read = await checks.ReadAsync(project, commit, ct).ConfigureAwait(false);
        if (_checks.Count >= Capacity) _checks.Clear();
        _checks[(project, commit)] = (now, read);
        return read;
    }

    private bool? Ancestor(string project, string ancestor, string commit)
    {
        if (string.Equals(ancestor, commit, StringComparison.OrdinalIgnoreCase)) return true;
        var now = clock.GetUtcNow();
        // A definite answer never changes; only a question git could not answer is asked again.
        if (_contained.TryGetValue((project, ancestor, commit), out var known)
            && (known.Contained is not null || now - known.At < Reuse)) return known.Contained;
        var answer = git.ResolveRepoRootForProject(project) is { } repository ? git.TryIsAncestor(repository, ancestor, commit) : null;
        if (_contained.Count >= Capacity) _contained.Clear();
        _contained[(project, ancestor, commit)] = (now, answer);
        return answer;
    }
}
