using System.Collections.Concurrent;

namespace AgentStudio.MorningRound;

/// <summary>
/// Keeps what each source said for a minute. Every source is read on its own: one that fails or takes long leaves
/// the others alone, and a slow read goes on in the background for the next request.
/// </summary>
internal sealed class RoundReadingCache(ILogger<RoundReadingCache> logger)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<string, object> _slots = new(StringComparer.Ordinal);

    private sealed class Slot<T> where T : class
    {
        internal Task<RoundReading<T>>? Read;
        internal DateTime StartedAtUtc;
        /// <summary>The last finished reading, shown while a newer one takes long.</summary>
        internal RoundReading<T>? Last;
    }

    /// <summary>A started read. <see cref="Now"/> does not wait for it.</summary>
    internal sealed record Pending<T>(Task<RoundReading<T>> Read, RoundReading<T> Meanwhile) where T : class
    {
        internal RoundReading<T> Now => Read.IsCompletedSuccessfully ? Read.Result : Meanwhile;
    }

    /// <summary>The stored reading while it is young enough, else a new read.</summary>
    /// <param name="subject">What is read, as the beginning of a sentence: "The open questions".</param>
    /// <param name="fresh">Reads again even when a young reading is stored.</param>
    internal Pending<T> Start<T>(string key, string subject, DateTime nowUtc, bool fresh, Func<Task<T>> read) where T : class
    {
        var slot = (Slot<T>)_slots.GetOrAdd(key, _ => new Slot<T>());
        lock (slot)
        {
            if (slot.Read is { IsCompletedSuccessfully: true } done) slot.Last = done.Result;
            var usable = slot.Read is { IsCompleted: false }
                || slot.Read is not null && !fresh && nowUtc - slot.StartedAtUtc < Lifetime && nowUtc >= slot.StartedAtUtc;
            if (!usable)
            {
                slot.StartedAtUtc = nowUtc;
                slot.Read = Task.Run(() => Read(subject, nowUtc, read));
            }
            return new(slot.Read!, slot.Last ?? new(nowUtc, null, $"{subject} are still being read. Try again in a moment."));
        }
    }

    private async Task<RoundReading<T>> Read<T>(string subject, DateTime atUtc, Func<Task<T>> read) where T : class
    {
        try
        {
            return new(atUtc, await read(), null);
        }
        catch (RoundNotMeasuredException reason)
        {
            return new(atUtc, null, reason.Message);
        }
        catch (Exception exception)
        {
            // One failing source must not take the other widgets with it.
            logger.LogError(exception, "morning-round-source-failed source={Source}", subject);
            return new(atUtc, null, $"{subject} could not be read.");
        }
    }
}
