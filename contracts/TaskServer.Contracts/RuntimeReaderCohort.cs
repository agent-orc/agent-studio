namespace AgentStudio.TaskServer.Contracts;

public static class RuntimeReaderRoles
{
    public const string Studio = "studio";
    public const string TaskServer = "task-server";
    public const string Runner = "runner";
    public const string Gate = "gate";
}

/// <summary>Recorded identity of an eligible reader or a worker that still holds work.</summary>
public sealed record RuntimeReaderIdentity(
    string Role, string Instance, string? Release, string? Revision, string? Integrity,
    IReadOnlyList<string> Capabilities);

public sealed record RuntimeReaderCohort(IReadOnlyList<RuntimeReaderIdentity> Readers);
