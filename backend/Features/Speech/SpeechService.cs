using AgentStudio.Secrets;

namespace AgentStudio.Speech;

/// <summary>What is spoken: a text, the name of a voice and how it speaks.</summary>
internal sealed record SpeechRequest(string Text, string Voice, string Style);

internal enum SpeechOutcome
{
    Spoken,
    /// <summary>No key is stored, or Google refused it.</summary>
    NoKey,
    /// <summary>The monthly limit is reached.</summary>
    Limit,
    /// <summary>The caller withdrew its permission before a request was sent.</summary>
    Withdrawn,
    /// <summary>There is no sound, and the tries are used up.</summary>
    Failed,
}

internal sealed record SpeechResult(SpeechOutcome Outcome, SpokenSound? Sound = null);

/// <summary>
/// Turns a text into sound with a Gemini voice. A sound is stored once and never spoken twice; one request runs at a
/// time, so two callers with the same text share one sound and the limit is checked against everything spent before.
/// It does not know what the text is for: the caller names how long the sound is needed.
/// </summary>
internal sealed class SpeechService(SpeechStore store, SpeechLedger ledger, GeminiSpeechClient google, ISecretProvider secrets,
    TimeProvider clock, ILogger<SpeechService> logger)
{
    private const string Purpose = "speech";
    /// <summary>A refused key is tried again after this time, or as soon as another one is stored.</summary>
    private static readonly TimeSpan RefusedKeyPause = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim _turn = new(1, 1);
    private volatile RefusedKey? _refused;

    private sealed record RefusedKey(DateTime KeyCreatedAt, DateTimeOffset At);

    /// <param name="keepUntilUtc">The caller needs the sound until then; a sound no caller needs is deleted.</param>
    /// <param name="mayWait">Whether to wait for the minute limit; false when a person waits for the answer.</param>
    /// <param name="permitted">Asked before every request to Google.</param>
    internal async Task<SpeechResult> SpeakAsync(SpeechRequest request, DateTime keepUntilUtc, bool mayWait,
        Func<bool>? permitted, CancellationToken ct)
    {
        for (var attempt = SpeechAttempt.First; ;)
        {
            if (attempt.Pause > TimeSpan.Zero) await Task.Delay(attempt.Pause, clock, ct);
            SpeechAnswer answer;
            await _turn.WaitAsync(ct);
            try
            {
                if (store.FindAndKeep(request, keepUntilUtc) is { } known) return new(SpeechOutcome.Spoken, known);
                if (!store.Available) return new(SpeechOutcome.Failed);
                if (permitted?.Invoke() == false) return new(SpeechOutcome.Withdrawn);
                if (ledger.Read().Reached) return new(SpeechOutcome.Limit);
                if (await KeyAsync(ct) is not { } key) return new(SpeechOutcome.NoKey);

                answer = await google.SpeakAsync(attempt.Model, request, key.Value, ct);
                if (answer.Audio is not null || answer.Failure == SpeechFailure.NoSound)
                    Charge(attempt.Model, request, answer.Audio?.Seconds ?? 0);
                if (answer.Audio is { } audio) return Store(request, attempt.Model, audio, keepUntilUtc);
                if (answer.Failure == SpeechFailure.KeyRefused)
                {
                    _refused = new(key.CreatedAt, clock.GetUtcNow());
                    return new(SpeechOutcome.NoKey);
                }
            }
            finally
            {
                _turn.Release();
            }
            if (attempt.After(answer.Failure, answer.RetryAfter, mayWait) is not { } next)
            {
                logger.LogWarning("speech-failed model={Model} attempts={Attempts} failure={Failure}", attempt.Model, attempt.Number, answer.Failure);
                return new(SpeechOutcome.Failed);
            }
            attempt = next;
        }
    }

    /// <summary>The stored sound of a request, without speaking it.</summary>
    internal SpokenSound? Find(SpeechRequest request) => store.Find(request);

    /// <summary>Whether a key is stored that Google has not just refused.</summary>
    internal async Task<bool> HasKeyAsync(CancellationToken ct) => await KeyCreatedAtAsync(ct) is not null;

    /// <inheritdoc cref="SpeechLedger.Read"/>
    internal SpeechBudget Budget() => ledger.Read();

    /// <inheritdoc cref="SpeechStore.Prune"/>
    internal void Prune() => store.Prune();

    private SpeechResult Store(SpeechRequest request, string model, SpeechAudio audio, DateTime keepUntilUtc)
    {
        try { return new(SpeechOutcome.Spoken, store.Write(request, model, audio, keepUntilUtc)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Another try would pay for the same sound again and meet the same disk.
            logger.LogError(exception, "speech-store-failed");
            return new(SpeechOutcome.Failed);
        }
    }

    private void Charge(string model, SpeechRequest request, double seconds)
    {
        var usd = SpeechPrices.Usd(model, request, seconds, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime));
        try { ledger.Add(usd); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The sound is paid for and the amount counts in memory; the next write stores the sum.
            logger.LogError(exception, "speech-budget-write-failed usd={Usd}", usd);
        }
    }

    private async Task<(string Value, DateTime CreatedAt)?> KeyAsync(CancellationToken ct)
    {
        if (await KeyCreatedAtAsync(ct) is not { } createdAt) return null;
        try
        {
            var key = await secrets.GetForPlatformAsync(new SecretReference(SecretScope.Workspace, SecretAccessPolicy.GeminiApiKeyName), Purpose, ct);
            return (key.Value, createdAt);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("speech-key-unreadable error={Error}", exception.GetType().Name);
            return null;
        }
    }

    private async Task<DateTime?> KeyCreatedAtAsync(CancellationToken ct)
    {
        try
        {
            var created = (await secrets.ListAsync(SecretScope.Workspace, ct)).Records.FirstOrDefault(record => record.Name == SecretAccessPolicy.GeminiApiKeyName)
                ?.Versions.Where(version => version.Active).MaxBy(version => version.Version)?.CreatedAt;
            return _refused is { } refused && refused.KeyCreatedAt == created && clock.GetUtcNow() - refused.At < RefusedKeyPause
                ? null : created;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("speech-key-unreadable error={Error}", exception.GetType().Name);
            return null;
        }
    }
}
