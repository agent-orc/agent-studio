using AgentStudio.Review;

namespace AgentStudio.Tasks;

/// <summary>One bounded summary call at a time, independent of lane pickup and result publication.</summary>
internal sealed class CardShortVersionWorker(
    TaskScannerService scanner,
    TaskMutationService mutations,
    SummaryGenerationService summaries,
    IConfiguration configuration,
    TimeProvider time,
    ILogger<CardShortVersionWorker> logger) : BackgroundService
{
    internal static readonly TimeSpan NormalPause = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(60);

    private TimeSpan _pause = NormalPause;
    private string? _failedCard;
    private string? _lastError;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await scanner.WaitForFirstPublicationAsync(stoppingToken);
        await Task.Yield();
        while (true)
        {
            var previous = _pause;
            try
            {
                await RunRoundAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Cannot scan for missing short versions");
            }
            if (previous == NormalPause && _pause > NormalPause)
                logger.LogWarning("Short version call failed for {Card}: {Error}. The next round starts in {Minutes} minutes, and each further failure doubles the pause up to {Limit} minutes",
                    _failedCard, _lastError, _pause.TotalMinutes, LongestPause.TotalMinutes);
            else if (previous > NormalPause && _pause == NormalPause)
                logger.LogInformation("Short version calls succeed again. Rounds start every {Minutes} minutes", _pause.TotalMinutes);
            await Task.Delay(_pause, time, stoppingToken);
        }
    }

    /// <summary>Refreshes cards until a call fails or is deferred; the remaining cards wait for the next round.</summary>
    private async Task RunRoundAsync(CancellationToken ct)
    {
        var cards = scanner.ScanAllAutomationJobs().Where(CardShortVersion.Eligible).ToList();
        // Start behind the card that failed last, so one bad card cannot hold back the others.
        var start = cards.FindIndex(card => card.TaskKey == _failedCard) + 1;
        foreach (var card in cards.Skip(start).Concat(cards.Take(start)))
        {
            ct.ThrowIfCancellationRequested();
            // Captured before publication: a write that fails must not hide the outcome of the call.
            ShortVersionAnswer? answer = null;
            try
            {
                var current = scanner.FindJobInPublication(card.Id, card.WatchPath);
                if (current is null || current.TaskKey != card.TaskKey) continue;
                await RefreshAsync(current, CardShortVersion.Language(configuration),
                    async (info, input, token) => answer = await summaries.GenerateShortVersionAsync(info, input, token),
                    mutations.PublishShortVersion, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Short version unavailable for {Card}", card.TaskKey);
            }
            if (answer is null) continue;
            _pause = PauseAfter(_pause, answer.Outcome);
            if (answer.Outcome == ShortVersionOutcome.Failed) (_failedCard, _lastError) = (card.TaskKey, answer.Error);
            if (answer.Outcome != ShortVersionOutcome.Generated) return;
        }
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
