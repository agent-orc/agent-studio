namespace AgentStudio.Tasks;

/// <summary>
/// AGT-4727: applies the engine's <c>brief-check-routing</c> receipt. A card
/// that left Ready, was released, or whose brief changed after the verdict is
/// settled without an effect; otherwise it returns to Preparation through the
/// same move as the in-process decision.
/// </summary>
public sealed class BriefCheckRoutingEffect(
    TaskScannerService scanner,
    TaskStateMachine states,
    ILogger<BriefCheckRoutingEffect> logger) : IAiOperatorEffect
{
    public string Decider => AiOperatorDeciders.BriefCheckRouting;

    public static string SubjectKey(string taskId, BriefCheckOperatorFacts facts)
        => AiOperatorDecisionGateway.FactsSubjectKey("brief-check", taskId, facts);

    public Task ApplyAsync(AiOperatorApplication application, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (application.Decision.Effect != AiOperatorEffects.ReturnToPreparation) return Task.CompletedTask;
        var facts = application.Payload.BriefCheckRouting
            ?? throw new InvalidDataException("The brief-check-routing occurrence has no facts.");
        var entry = scanner.GetWatchPaths().FirstOrDefault(item =>
            string.Equals(item.Name, application.ProjectId, StringComparison.Ordinal));
        var card = entry is null ? null : scanner.FindJob(application.TaskId, entry.Path);
        if (card is null || card.State != application.ExpectedSourceState) return Task.CompletedTask;
        BriefCheckService.ReturnToPreparation(states, card, facts, logger);
        return Task.CompletedTask;
    }
}
