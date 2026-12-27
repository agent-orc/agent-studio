using AgentStudio.Review;

namespace AgentStudio.Tasks;

/// <summary>One bounded summary call at a time, independent of lane pickup and result publication.</summary>
internal sealed class CardShortVersionWorker(
    TaskScannerService scanner,
    TaskMutationService mutations,
    SummaryGenerationService summaries,
    IConfiguration configuration,
    ILogger<CardShortVersionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await scanner.WaitForFirstPublicationAsync(stoppingToken);
        await Task.Yield();
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(2));
        do
        {
            try
            {
                foreach (var card in scanner.ScanAllAutomationJobs().Where(CardShortVersion.Eligible))
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    try
                    {
                        var current = scanner.FindJobInPublication(card.Id, card.WatchPath);
                        if (current is null || current.TaskKey != card.TaskKey) continue;
                        await RefreshAsync(current, CardShortVersion.Language(configuration),
                            summaries.GenerateShortVersionAsync, mutations.PublishShortVersion, stoppingToken);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Short version unavailable for {Card}", card.TaskKey);
                    }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Cannot scan for missing short versions");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal static async Task RefreshAsync(TaskInfo card, string language,
        Func<TaskInfo, string, CancellationToken, Task<string?>> generate,
        Action<TaskInfo, string, string, string?> publish, CancellationToken ct)
    {
        if (!CardShortVersion.Eligible(card)) return;
        var input = CardShortVersion.Input(card, language);
        var hash = CardShortVersion.Digest(input);
        if (hash == card.ShortVersionHash) return;
        var text = await generate(card, input, ct);
        ct.ThrowIfCancellationRequested();
        if (CardShortVersion.Normalize(text) is { } normalized && CardShortVersion.Valid(normalized))
            publish(card, language, hash, normalized);
        else if (card.ShortVersionGenerated)
            // The old answer may now ask the reader to do the wrong thing.
            publish(card, language, hash, null);
    }
}
