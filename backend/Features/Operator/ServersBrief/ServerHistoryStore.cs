using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Operator;

/// <summary>Processor and memory are the mean of the day's readings, the disk is the last one.</summary>
internal sealed record ServerDay(double? Processor, int ProcessorReadings, double? Memory, int MemoryReadings, double? Disk);

/// <param name="ReadingAtUtc">The newest reading in <paramref name="Days"/>, so a repeated one never counts twice.</param>
/// <param name="HeldSinceUtc">When a pass first saw a hold on new work that names no start itself.</param>
internal sealed record ServerHistoryDocument(DateTime? ReadingAtUtc, DateTime? HeldSinceUtc,
    IReadOnlyDictionary<string, ServerDay> Days);

/// <summary>One file per machine under <c>&lt;TaskRepository&gt;/server-history/</c>, named by its public id.</summary>
internal sealed class ServerHistoryStore(IConfiguration configuration, IAtomicJsonFileWriter writer,
    ILogger<ServerHistoryStore> logger) : DayHistoryStore<ServerHistoryDocument>(configuration, writer, logger, "server-history")
{
    protected override bool Complete(ServerHistoryDocument document) => document.Days is not null
        && document.Days.All(day => day.Value is not null && ServersBriefRules.IsDay(day.Key));

    // The time decides which reading counts next, so a new time is always written.
    protected override ServerHistoryDocument At(ServerHistoryDocument previous, ServerHistoryDocument next) => previous;
}
