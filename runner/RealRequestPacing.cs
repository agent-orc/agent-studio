namespace AgentRunner;

/// <summary>
/// AGT-3948: when the next real request for one binding may run after one that
/// did not prove access. The delay doubles from
/// <see cref="ProviderAuthProbe.RecoveryBackoffBase"/> up to
/// <see cref="ProviderAuthProbe.RecoveryBackoffCeiling"/>; a reported reset
/// within the ceiling schedules the request at the reset itself.
/// </summary>
internal sealed record RealRequestPacing(
    string? CredentialGeneration,
    string EffectiveSource,
    int Failures,
    DateTimeOffset NotBefore)
{
    public bool SameBinding(ProviderAuthStatus status)
        => status.CredentialGeneration == CredentialGeneration && status.EffectiveSource == EffectiveSource;

    public static RealRequestPacing After(
        RealRequestPacing? previous, ProviderAuthStatus status, DateTimeOffset now, DateTimeOffset? resetAt)
    {
        var failures = (previous is not null && previous.SameBinding(status) ? previous.Failures : 0) + 1;
        var ceiling = ProviderAuthProbe.RecoveryBackoffCeiling;
        var delay = TimeSpan.FromTicks(ProviderAuthProbe.RecoveryBackoffBase.Ticks << Math.Min(failures - 1, 8));
        if (delay > ceiling) delay = ceiling;
        if (resetAt is { } reset && reset > now)
            delay = reset - now < ceiling ? reset - now : ceiling;
        return new(status.CredentialGeneration, status.EffectiveSource, failures, now + delay);
    }
}
