namespace AgentStudio.TaskServer.Contracts;

/// <summary>Metadata for the currently configured key generation.</summary>
public sealed record RootKeyStatusDto(string Id, string Source, string? Fingerprint,
    DateTimeOffset? GenerationAt = null, DateTimeOffset? EscrowConfirmedAt = null)
{
    public const string Secrets = "secret-store";
    public const string Attempts = "attempt-wrapping";
    public const string Backup = "backup";
}
