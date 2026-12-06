namespace AgentStudio.TaskServer.Contracts;

public sealed record HostBinaryIdentity(string ReleaseId, Guid ModuleVersionId)
{
    public bool IsValid() => ReleaseId is { Length: > 0 and <= 256 }
        && !ReleaseId.Any(char.IsControl) && ModuleVersionId != Guid.Empty;
}

public static class PortableScriptCapabilities
{
    public const string NamedAuthorCheck = "named-author-check-v1";
    public const string BoundRunbook = "bound-runbook-v1";
}

public sealed record RunbookScript(string Name, string Sha256);

public sealed record RunbookScriptPlan(string RequiredCapability, IReadOnlyList<RunbookScript> Scripts)
{
    public const int MaxScriptBytes = 16 * 1024 * 1024;

    public bool IsValid() => Scripts is { Count: > 0 } && Scripts.All(script =>
        script is not null && AuthorCheckProtocol.IsHex(script.Sha256, 64));
}
