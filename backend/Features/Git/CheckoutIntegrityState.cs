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
}
