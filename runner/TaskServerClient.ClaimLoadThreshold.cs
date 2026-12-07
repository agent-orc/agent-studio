using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// AGT-4781: the claim load threshold is a field of the runner record in
/// Studio. Every coding poll answer and capability advertisement answer of a
/// server that knows the field states it; the daemon reads
/// <see cref="ClaimMaxLoadPerCore"/> before each admission decision, so a
/// change takes effect without a restart. <c>RUNNER_CLAIM_MAX_LOAD_PER_CORE</c>
/// stays the bootstrap value for a record without a central value and for a
/// server that does not carry the field.
/// </summary>
public sealed partial class TaskServerClient
{
    // NaN means "no central value"; a long keeps the read and the write atomic.
    private long _centralClaimMaxLoadPerCoreBits = BitConverter.DoubleToInt64Bits(double.NaN);

    /// <summary>The threshold new claims are admitted under: the central value, else the bootstrap value.</summary>
    public double ClaimMaxLoadPerCore => CentralClaimMaxLoadPerCore ?? _options?.ClaimMaxLoadPerCore ?? 1.5;

    /// <summary><c>central</c> or <c>bootstrap</c>, see <see cref="ClaimLoadThresholds"/>.</summary>
    public string ClaimMaxLoadPerCoreSource => CentralClaimMaxLoadPerCore is null
        ? ClaimLoadThresholds.Bootstrap
        : ClaimLoadThresholds.Central;

    internal double? CentralClaimMaxLoadPerCore
    {
        get
        {
            var value = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _centralClaimMaxLoadPerCoreBits));
            return double.IsNaN(value) ? null : value;
        }
    }

    /// <summary>
    /// Adopt the server's statement. An absent statement keeps the current
    /// value, so one answer without the field cannot flip the host back to
    /// its bootstrap value; a statement without a value returns to it. A value
    /// outside the accepted range is ignored.
    /// </summary>
    internal void AdoptClaimLoadThreshold(CentralClaimLoadThresholdDto? policy)
    {
        if (policy is null) return;
        if (policy.MaxLoadPerCore is { } value && !ClaimLoadThresholds.IsValid(value)) return;
        Interlocked.Exchange(ref _centralClaimMaxLoadPerCoreBits,
            BitConverter.DoubleToInt64Bits(policy.MaxLoadPerCore ?? double.NaN));
    }
}
