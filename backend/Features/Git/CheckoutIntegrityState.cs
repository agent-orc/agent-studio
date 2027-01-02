namespace AgentStudio.Git;

/// <summary>
/// What one process knows about the object store of one common Git directory.
/// It is held in memory only, so a restart always leads to a full check.
/// Read and written under the integrity lock of that directory.
/// </summary>
internal sealed class CheckoutIntegrityState
{
    /// <summary>Clock timestamp of the last successful full check, or null.</summary>
    internal long? LastSuccess { get; set; }

    /// <summary>The <see cref="GitObjectDamageReports"/> count that check covered.</summary>
    internal long CoveredReports { get; set; }

    /// <summary>Damage was found and no later full check succeeded.</summary>
    internal bool Damaged { get; set; }

    /// <summary>The <see cref="GitObjectDamageReports"/> count when the last finished check started.</summary>
    internal long CheckedReports { get; set; }

    /// <summary>How many repairs failed since the last successful check.</summary>
    internal int FailedRepairs { get; private set; }

    /// <summary>Clock timestamp of the last failed repair; null when none failed or a new one has started.</summary>
    internal long? LastRepairFailure { get; private set; }

    /// <summary>The damage the last failed repair reported.</summary>
    internal string? RecordedDamage { get; private set; }

    private readonly HashSet<string> _knownEmptyFiles = new(StringComparer.Ordinal);
    private readonly HashSet<string> _knownSubjects = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether an empty object file or a damage report exists that the last
    /// failed repair did not know. Commands that fail on the recorded damage
    /// keep reporting it, so a repeated report is not new.
    /// </summary>
    internal bool HasNewDamage(string common, IReadOnlyList<string> emptyFiles)
        => emptyFiles.Any(file => !_knownEmptyFiles.Contains(file))
            || GitObjectDamageReports.SubjectsAfter(common, CheckedReports).Any(subject => !_knownSubjects.Contains(subject));

    /// <summary>Ends the pause, so that a cancelled repair does not wait for it.</summary>
    internal void RepairStarted() => LastRepairFailure = null;

    internal void RepairFailed(string common, string damage, IEnumerable<string> emptyFiles, long now)
    {
        Damaged = true;
        FailedRepairs++;
        LastRepairFailure = now;
        RecordedDamage = damage;
        _knownEmptyFiles.Clear();
        _knownEmptyFiles.UnionWith(emptyFiles);
        _knownSubjects.UnionWith(GitObjectDamageReports.ObjectIds(damage));
        _knownSubjects.UnionWith(GitObjectDamageReports.SubjectsAfter(common, CoveredReports, CheckedReports));
    }

    /// <summary>A check found no damage: the next failed repair counts as the first one.</summary>
    internal void Healthy()
    {
        FailedRepairs = 0;
        LastRepairFailure = null;
        RecordedDamage = null;
        _knownEmptyFiles.Clear();
        _knownSubjects.Clear();
    }
}
