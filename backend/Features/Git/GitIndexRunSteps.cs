using System.Diagnostics;

namespace AgentStudio.Git;

/// <summary>
/// Where the time of one index run went. A step that runs twice is the sum of
/// both; a step the run did not reach is zero. The names are the ones of the
/// <c>git-index-run</c> log line.
/// </summary>
internal sealed record GitIndexRunSteps(
    long ReadTasksMs,
    long CaptureInputMs,
    long ProjectionMs,
    long CardFactPassMs,
    long StorePublishMs)
{
    /// <summary>The step that took the longest, or null when no step took a millisecond.</summary>
    internal (string Step, long Ms)? Slowest()
    {
        var slowest = new (string Step, long Ms)[]
        {
            ("readTasks", ReadTasksMs), ("captureInput", CaptureInputMs), ("projection", ProjectionMs),
            ("cardFactPass", CardFactPassMs), ("storePublish", StorePublishMs),
        }.MaxBy(step => step.Ms);
        return slowest.Ms > 0 ? slowest : null;
    }
}

internal enum GitIndexRunStep { ReadTasks, CaptureInput, Projection, CardFactPass, StorePublish }

/// <summary>Measures the steps of one run. A step that throws still counts the time until the throw.</summary>
internal sealed class GitIndexRunStepTimer
{
    private readonly TimeSpan[] _elapsed = new TimeSpan[Enum.GetValues<GitIndexRunStep>().Length];

    internal Measurement Measure(GitIndexRunStep step) => new(this, step, Stopwatch.GetTimestamp());

    internal GitIndexRunSteps ToSteps() => new(
        Ms(GitIndexRunStep.ReadTasks), Ms(GitIndexRunStep.CaptureInput), Ms(GitIndexRunStep.Projection),
        Ms(GitIndexRunStep.CardFactPass), Ms(GitIndexRunStep.StorePublish));

    private long Ms(GitIndexRunStep step) => (long)_elapsed[(int)step].TotalMilliseconds;

    internal readonly struct Measurement(GitIndexRunStepTimer timer, GitIndexRunStep step, long startedAt)
        : IDisposable
    {
        public void Dispose() => timer._elapsed[(int)step] += Stopwatch.GetElapsedTime(startedAt);
    }
}
