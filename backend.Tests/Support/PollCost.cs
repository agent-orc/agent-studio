using AgentStudio.Git;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

internal static class PollCost
{
    internal static async Task<(int Spawns, int Reads)> MeasureAsync(
        ITestOutputHelper output, string caller, Func<Task> poll)
    {
        var logger = new PollLogger();
        (int Spawns, long GitMs, int FileReads) tally;
        var before = GC.GetTotalAllocatedBytes(precise: true);
        using (GitProcessTelemetry.BeginRequest(caller, logger, includeNested: true))
        {
            await poll();
            tally = GitProcessTelemetry.CurrentTally()!.Value;
        }
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        output.WriteLine($"{caller} allocatedBytes={allocated} {logger.Summary}");
        return (tally.Spawns, tally.FileReads);
    }

    private sealed class PollLogger : ILogger
    {
        public string? Summary { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Summary = formatter(state, exception);
    }
}
