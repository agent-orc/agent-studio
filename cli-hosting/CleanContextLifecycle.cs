namespace AgentStudio.CliHosting;

/// <summary>Wire validation and task-key matching shared by the lifecycle lookups.</summary>
public static class CleanContextLifecycle
{
    public const int MaxHashes = 512;

    public static bool ValidHashes(string[] hashes)
        => hashes.Length <= MaxHashes && hashes.All(hash => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit));

    public static string? MatchTask(string taskKey, IReadOnlySet<string> requested)
    {
        var hash = TaskCleanContextStore.TaskIdentityHash(taskKey);
        return requested.Contains(hash) ? hash : null;
    }
}
