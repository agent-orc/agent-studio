using AgentStudio.Projects;

namespace AgentStudio.Deploy;

/// <summary>
/// AGT-5570: which quick changes the Master of Studio itself runs, and when a
/// checked one may go live there. Pure: the caller reads the records, the
/// settings and the instance deploy record.
/// </summary>
public static class QuickMasterPolicy
{
    public static bool HoldsServer(QuickChangeRecord record) => record.Server
        && (record.State is QuickChangeStates.Prepared or QuickChangeStates.Checking or QuickChangeStates.CheckGreen
            or QuickChangeStates.Live || QuickRollback.Pending(record));

    public const string NoProgram = "Quick changes need the program studio-quick on the Studio host.";
    public const string DeployRunning = "A deploy is running.";
    public const string VersionUnknown = "Studio does not know which version is live in Master.";
    public const string BaseChanged = "Another version went live in Master during the check. Start the quick change again.";
    public const string LinkChanged = "The Studio host shows another interface than Studio expects.";
    public const string NoLongerLive = "The Studio host does not show this change any more.";

    /// <summary>How long after its last question the program counts as running.</summary>
    public static readonly TimeSpan ProgramAsksEvery = TimeSpan.FromMinutes(2);

    /// <summary>How long a job that could not be done waits for its next try.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    /// <param name="Final">True ends the quick way of the change; false keeps it until the condition is met.</param>
    public sealed record Refusal(string Reason, bool Final);

    /// <summary>
    /// The changes the interface consists of, in the order they went live. The
    /// first one was built on the commit of the server, each further one on the
    /// change before. A deploy brings another commit or replaces the web
    /// container, so the changes from before it are no part of this any more.
    /// </summary>
    public static IReadOnlyList<QuickChangeRecord> LiveChanges(string? serverCommit, DateTime? interfaceSwitchedAt,
        IReadOnlyList<QuickChangeRecord> records)
    {
        var candidates = records.Where(record => record is
                { Target: QuickMarkTargets.Master, State: QuickChangeStates.Live or QuickChangeStates.Tested, QuickCommit: not null, Live: { } live }
                && !(live.AtUtc <= interfaceSwitchedAt))
            .OrderBy(record => record.Live!.AtUtc).ToList();
        var changes = new List<QuickChangeRecord>();
        var commit = serverCommit;
        // A server switch keeps the web link. Walk down through the stored server
        // versions first, then follow the quick commits up through the interface.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (commit is not null && seen.Add(commit)
               && candidates.FindLast(record => record.Server && Same(record.QuickCommit, commit)) is { } server)
            commit = server.Live!.PreviousServerCommit ?? server.BaseCommit;
        while (commit is not null && candidates.FindLast(record => Same(record.BaseCommit, commit)) is { } next)
        {
            candidates.Remove(next);
            changes.Add(next);
            commit = next.QuickCommit;
        }
        return changes;
    }

    /// <summary>Why a change with a green short check may not go live now; null when it may.</summary>
    /// <param name="liveCommit">The commit of the interface; null when it is unknown.</param>
    public static Refusal? SwitchRefusal(DeploySettingsResponse settings, bool deployRunning, string? liveCommit, string? baseCommit)
        => settings.QuickChanges != QuickChangeModes.BetaAndMaster
                ? new(settings.QuickChanges == QuickChangeModes.Off ? QuickReleasePolicy.Off : QuickReleasePolicy.NotToMaster, false)
            : settings.HoldAutomatic ? new(QuickReleasePolicy.OnHold, false)
            : deployRunning ? new(DeployRunning, false)
            : liveCommit is null ? new(VersionUnknown, false)
            : !Same(liveCommit, baseCommit) ? new(BaseChanged, true) : null;

    public static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
