using System.Collections.Concurrent;
using AgentStudio.Git;
using AgentStudio.Projects;
using AgentStudio.Registry;

namespace AgentStudio.Integration;

/// <summary>
/// AGT-5585: the fault rate of each project. The changes are counted in Git, so
/// the count is kept until a run or an incident changes what it is made of.
/// </summary>
public sealed class ProjectFaultRates(PostMergeRunStore runs, ProjectRegistry registry, GitService git,
    ProjectSettingsService settings, TimeProvider clock, ILogger<ProjectFaultRates> logger)
{
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, Counted> _counted = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _running = new(StringComparer.Ordinal);

    /// <param name="RetryAt">Set when Git could not answer; the value before stays until then.</param>
    private sealed record Counted(string Key, FaultRate Rate, DateTimeOffset? RetryAt);

    /// <summary>The rate for a background worker. This can start Git.</summary>
    public FaultRate Read(string project)
    {
        if (registry.FindByIdOrDisplayName(project) is not { } record) return FaultRatePolicy.Decide(0, 0);
        var facts = Facts(record);
        if (FaultRatePolicy.Range(facts, clock.GetUtcNow()) is not { } range) return FaultRatePolicy.Decide(0, 0);
        var key = Key(range, facts);
        _counted.TryGetValue(record.Id, out var before);
        if (before is not null && IsCurrent(before, key)) return before.Rate;
        var changes = Changes(record, range);
        if (changes is null)
            logger.LogWarning("The changes of {Project} up to {Tip} could not be counted; the fault rate stays as it was", record.Id, range.Tip);
        var counted = changes is null ? new Counted(key, before?.Rate ?? FaultRatePolicy.Decide(0, 0), clock.GetUtcNow() + RetryAfter)
            : new Counted(key, FaultRatePolicy.Count(changes, facts), null);
        _counted[record.Id] = counted;
        return counted.Rate;
    }

    /// <summary>
    /// The same rate for a read request, which never starts Git (Git facts D6).
    /// An outdated count is answered once more while a detached count runs; null
    /// before the first count.
    /// </summary>
    public FaultRate? Published(string project)
    {
        if (registry.FindByIdOrDisplayName(project) is not { } record) return FaultRatePolicy.Decide(0, 0);
        var facts = Facts(record);
        if (FaultRatePolicy.Range(facts, clock.GetUtcNow()) is not { } range) return FaultRatePolicy.Decide(0, 0);
        _counted.TryGetValue(record.Id, out var counted);
        if (counted is not null && IsCurrent(counted, Key(range, facts))) return counted.Rate;
        using (GitReadRequestGuard.Detach())
        {
            var work = new Task(() => Count(record));
            if (_running.TryAdd(record.Id, work)) work.Start(TaskScheduler.Default);
        }
        return counted?.Rate;
    }

    /// <summary>When the last full check gave a result, green or red.</summary>
    public DateTimeOffset? LastFullCheck(string project)
        => registry.FindByIdOrDisplayName(project) is { } record ? Facts(record).Results.LastOrDefault()?.AtUtc : null;

    /// <summary>The days the kept runs cover when that is less than the 60 days of the rate; otherwise null.</summary>
    public int? CoveredDays(string project)
        => registry.FindByIdOrDisplayName(project) is { } record ? FaultRatePolicy.CoveredDays(Facts(record), clock.GetUtcNow()) : null;

    private void Count(ProjectRecord project)
    {
        try { Read(project.Id); }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The fault rate of {Project} could not be counted; the next read tries again", project.Id);
        }
        finally { _running.TryRemove(project.Id, out _); }
    }

    private FaultRateFacts Facts(ProjectRecord project)
        => runs.ReadAcceptanceEvidence(project.Id)?.FaultRate ?? FaultRateFacts.None;

    private bool IsCurrent(Counted counted, string key)
        => counted.Key == key && !(counted.RetryAt <= clock.GetUtcNow());

    private static string Key(CheckedCommits range, FaultRateFacts facts)
        => string.Join('\n', [range.From, range.IncludesFrom.ToString(), range.Tip, .. facts.FaultMerges]);

    private IReadOnlyList<string>? Changes(ProjectRecord project, CheckedCommits range)
    {
        if (git.ResolveRepoRootForProject(project.DisplayName) is not { } repo) return null;
        if (!git.HasCommitObject(repo, range.Tip))
            git.FetchIntegrationBranch(repo, git.ResolveIntegrationBranch(repo, settings.Get(project.DisplayName).IntegrationBranch),
                CancellationToken.None);
        return git.ListFirstParentCommits(repo, range.From, range.IncludesFrom, range.Tip);
    }
}
