using AgentStudio.Review;

namespace AgentStudio.Tasks;

/// <summary>
/// One bounded summary call at a time, independent of lane pickup and result publication. Writes the
/// short version and the short brief (AGT-5865) of open cards, and the short brief of a finished card
/// when a person opens it.
/// </summary>
internal sealed class CardShortVersionWorker(
    TaskScannerService scanner,
    TaskMutationService mutations,
    SummaryGenerationService summaries,
    ShortBriefRequests requests,
    IConfiguration configuration,
    TimeProvider time,
    ILogger<CardShortVersionWorker> logger) : BackgroundService
{
    internal static readonly TimeSpan NormalPause = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(60);

    private TimeSpan _pause = NormalPause;
    private string? _failedCard;
    private (string Card, string? Error) _lastFailure = ("", null);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await scanner.WaitForFirstPublicationAsync(stoppingToken);
        requests.Served = true;
        await Task.Yield();
        while (true)
        {
            await ReportPauseAsync(RunRoundAsync, stoppingToken);
            await WaitForNextRoundAsync(stoppingToken);
        }
    }

    private async Task ReportPauseAsync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        var previous = _pause;
        try
        {
            await work(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Cannot scan for missing short versions");
        }
        if (previous == NormalPause && _pause > NormalPause)
            logger.LogWarning("Short text call failed for {Card}: {Error}. The next round starts in {Minutes} minutes, and each further failure doubles the pause up to {Limit} minutes",
                _lastFailure.Card, _lastFailure.Error, _pause.TotalMinutes, LongestPause.TotalMinutes);
        else if (previous > NormalPause && _pause == NormalPause)
            logger.LogInformation("Short text calls succeed again. Rounds start every {Minutes} minutes", _pause.TotalMinutes);
    }

    /// <summary>
    /// Waits for the pause. A person who opens a finished card does not wait for the next round,
    /// unless calls fail at present: then the longer pause holds for that card too.
    /// </summary>
    private async Task WaitForNextRoundAsync(CancellationToken ct)
    {
        while (true)
        {
            var pause = _pause;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var elapsed = Task.Delay(pause, time, stop.Token);
            while (pause == _pause)
            {
                if (await Task.WhenAny(elapsed, requests.WaitAsync(stop.Token)) == elapsed)
                {
                    stop.Cancel();
                    await elapsed;
                    return;
                }
                ct.ThrowIfCancellationRequested();
                if (_pause == NormalPause) await ReportPauseAsync(ServeRequestsAsync, ct);
            }
            stop.Cancel();
        }
    }

    /// <summary>Refreshes cards until a call fails or is deferred; the remaining cards wait for the next round.</summary>
    private async Task RunRoundAsync(CancellationToken ct)
    {
        var language = CardShortVersion.Language(configuration);
        var cards = scanner.ScanAllAutomationJobs().Where(IsOpen).ToList();
        // Start behind the card that failed last, so one bad card cannot hold back the others.
        var start = cards.FindIndex(card => card.TaskKey == _failedCard) + 1;
        foreach (var card in cards.Skip(start).Concat(cards.Take(start)))
        {
            ct.ThrowIfCancellationRequested();
            if (!await ServeAsync(ct)) return;
            // First, because it gives up on a brief after a few refusals and a short version does not.
            if (!await RefreshShortBriefAsync(card, language, ct)) return;
            // Captured before publication: a write that fails must not hide the outcome of the call.
            ShortVersionAnswer? answer = null;
            try
            {
                var current = scanner.FindJobInPublication(card.Id, card.WatchPath);
                if (current is null || current.TaskKey != card.TaskKey) continue;
                await RefreshAsync(current, language,
                    async (info, input, token) => answer = await summaries.GenerateShortVersionAsync(info, input, token),
                    mutations.PublishShortVersion, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Short version unavailable for {Card}", card.TaskKey);
            }
            if (answer is not null && !Settle(card, answer.Outcome, answer.Error)) return;
        }
        await ServeAsync(ct);
    }

    private Task ServeRequestsAsync(CancellationToken ct) => ServeAsync(ct);

    /// <summary>Writes the short briefs people wait for. False when a call failed or was deferred.</summary>
    private async Task<bool> ServeAsync(CancellationToken ct)
    {
        foreach (var card in requests.Waiting)
            if (!await RefreshShortBriefAsync(card, CardShortVersion.Language(configuration), ct)) return false;
        return true;
    }

    private static bool IsOpen(TaskInfo card) =>
        !card.Fixture && !ShortBriefPolicy.IsFinished(card.State);

    /// <summary>Writes the short brief of one card when it has none for its present brief. False ends the round.</summary>
    private async Task<bool> RefreshShortBriefAsync(TaskInfo card, string language, CancellationToken ct)
    {
        ShortBriefAnswer? answer = null;
        try
        {
            var current = scanner.FindJobInPublication(card.Id, card.WatchPath);
            if (current is null || current.TaskKey != card.TaskKey || ShortBrief.ReadBrief(current) is not { } brief) return true;
            var hash = ShortBrief.Hash(brief);
            if (!ShortBriefPolicy.NeedsWriting(ShortBrief.Read(current.FolderPath), hash, language,
                    ShortBriefPolicy.IsFinished(current.State), requests.GaveUp(current, hash))) return true;

            var known = ShortBrief.CardKey.Matches(brief).Select(match => match.Value).Distinct()
                .Where(key => scanner.FindJobInPublication(key, null) is not null).ToHashSet(StringComparer.Ordinal);
            // Briefs are written in English. Readers of another language need the model.
            var written = language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? ShortBriefReader.Read(brief, known) : null;
            var source = written is null ? "model" : "brief";
            if (written is null)
            {
                answer = await summaries.GenerateShortBriefAsync(current, brief, language, known,
                    requests.LastRefusal(current, hash), ct);
                ct.ThrowIfCancellationRequested();
                if (answer.Refused) requests.CountTry(current, hash, answer.Error ?? "");
                written = answer.Brief;
            }
            if (written is not null)
            {
                var stored = false;
                try
                {
                    stored = mutations.PublishShortBrief(current, written with
                    { BriefHash = hash, Language = language, Source = source, WrittenAt = time.GetUtcNow().UtcDateTime });
                }
                catch (Exception ex) when (answer is not null && !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Cannot store the short brief of {Card}", card.TaskKey);
                    answer = answer with
                    { Outcome = ShortVersionOutcome.Failed, Error = $"{ShortBrief.FileName} could not be written: {ex.Message}" };
                }
                // The call is paid. Without a stored result it counts as a try, or calls never end.
                if (!stored && answer is not null) requests.CountTry(current, hash, null);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Short brief unavailable for {Card}", card.TaskKey);
        }
        finally
        {
            // A deferred call did not start. The person's request stays for the next round.
            if (answer?.Outcome != ShortVersionOutcome.Deferred) requests.Remove(card);
        }
        return answer is null || Settle(card, answer.Outcome, answer.Error);
    }

    /// <summary>Sets the pause after a call. False ends the round.</summary>
    private bool Settle(TaskInfo card, ShortVersionOutcome outcome, string? error)
    {
        _pause = PauseAfter(_pause, outcome);
        if (outcome == ShortVersionOutcome.Failed)
        {
            _lastFailure = (card.TaskKey, error);
            if (IsOpen(card)) _failedCard = card.TaskKey;
        }
        return outcome == ShortVersionOutcome.Generated;
    }

    internal static TimeSpan PauseAfter(TimeSpan pause, ShortVersionOutcome outcome) => outcome switch
    {
        ShortVersionOutcome.Generated => NormalPause,
        ShortVersionOutcome.Failed => pause * 2 < LongestPause ? pause * 2 : LongestPause,
        _ => pause,
    };

    internal static async Task RefreshAsync(TaskInfo card, string language,
        Func<TaskInfo, string, CancellationToken, Task<ShortVersionAnswer>> generate,
        Action<TaskInfo, string, string, string?> publish, CancellationToken ct)
    {
        if (!CardShortVersion.Eligible(card)) return;
        var input = CardShortVersion.Input(card, language);
        var hash = CardShortVersion.Digest(input);
        if (hash == card.ShortVersionHash) return;
        var answer = await generate(card, input, ct);
        ct.ThrowIfCancellationRequested();
        // A refused reply says nothing about the card, so an earlier text stays. The old hash stays
        // with it, and a later round tries again.
        if (answer.Refused) return;
        // An unavailable model only needs a write to clear stale text.
        if (answer.Text is not null || card.ShortVersion is not null)
            publish(card, language, hash, answer.Text);
    }
}
