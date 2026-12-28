using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Runner;

/// <summary>
/// One ended lookup (AGT-5519): what was asked of whom, on which model, what it cost and how it
/// ended. The answer itself is not kept. <see cref="Tokens"/> is null when the CLI reported no
/// usage, for example because the lookup was stopped.
/// </summary>
public sealed record ChatLookupRecord(
    string Id,
    DateTime At,
    string Question,
    string Member,
    string Handle,
    string CliType,
    string Model,
    long DurationMs,
    ChatLookupTokens? Tokens,
    string? Mark,
    string State,
    string? Error);

public sealed record ChatLookupTokens(int Input, int Output, int CacheRead, int CacheWrite);

/// <summary>Appends ended lookups to <c>.orchestrator/chat-lookups.jsonl</c> beside the project's chat.</summary>
public sealed class ChatLookupStore(IJsonlAppender appender)
{
    internal static string PathFor(string watchPath) => Path.Combine(watchPath, ".orchestrator", "chat-lookups.jsonl");

    internal Task AppendAsync(string watchPath, ChatLookupRecord record) => appender.AppendAsync(PathFor(watchPath), record);
}
