using AgentStudio.Deploy;

namespace AgentStudio.Operator;

/// <summary>
/// AGT-5469: releases a finished card that open cards wait for once its current
/// delivery runs in production with a green full check, in projects whose Owner
/// switched the setting on. It runs in the sweep of
/// <see cref="OperatorDecisionPublisher"/>, collects the facts and submits them
/// to the AI Operator decider <c>green-deploy-release</c>. The reason why a card
/// is held stays available for its Needs-you item until the next pass.
/// </summary>
public sealed class GreenDeployReleases(TaskScannerService scanner, ProjectSettingsService settings,
    TaskMutationService mutations, TimelineLog timeline, ProductionReleaseEvidence evidence,
    AiOperatorDecisionGateway decisions, ILogger<GreenDeployReleases> logger)
{
    private readonly SemaphoreSlim _pass = new(1, 1);
    private volatile IReadOnlyDictionary<string, string> _holds = new Dictionary<string, string>();

    /// <summary>One sentence from the latest pass, or null when the setting is off or the card is not held.</summary>
    public string? HoldReason(TaskInfo card)
        => settings.Get(card.ProjectName).ReleaseAfterGreenDeploy ? _holds.GetValueOrDefault(card.TaskKey) : null;

    public async Task RunAsync(CancellationToken ct)
    {
        if (scanner.TryGetPublishedBoard() is not { } board) return;
        await _pass.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var holds = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var card in Candidates(board))
            {
                try
                {
                    if (await DecideAsync(card, ct).ConfigureAwait(false) is { } reason) holds[card.TaskKey] = reason;
                }
                catch (Exception exception) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "green-deploy-release-failed project={Project} job={JobId}", card.ProjectName, card.Id);
                    holds[card.TaskKey] = "The release could not be evaluated; the server log names the error.";
                }
            }
            _holds = holds;
        }
        finally
        {
            _pass.Release();
        }
    }

    /// <summary>
    /// Finished, unreleased cards that an open card waits for through a release
    /// gate. A waiting card that also waits for other work counts here, although
    /// it raises no Needs-you item yet.
    /// </summary>
    internal IReadOnlyList<TaskInfo> Candidates(TaskIndexPublication board)
        => PendingReleases.Candidates(board.Live)
            .SelectMany(card => card.References.DependsOn.Where(edge => edge.ReleaseGate))
            .Select(edge => board.AutomationReferences.Resolve(edge.Key))
            .OfType<TaskInfo>()
            .Where(card => !card.Released && !card.Fixture && WaitsOnEvaluator.IsFulfilledState(card.State)
                && settings.Get(card.ProjectName).ReleaseAfterGreenDeploy)
            .DistinctBy(card => card.TaskKey, StringComparer.Ordinal)
            .ToArray();

    /// <summary>Applies an engine receipt. Facts that changed since the submission settle it without an effect.</summary>
    internal async Task ApplyAsync(string project, string taskId, AiOperatorDecisionPayload payload, CancellationToken ct)
    {
        var entry = scanner.GetWatchPaths().FirstOrDefault(item => string.Equals(item.Name, project, StringComparison.Ordinal));
        if (entry is null || scanner.FindJob(taskId, entry.Path) is not { Released: false } card
            || !WaitsOnEvaluator.IsFulfilledState(card.State)) return;
        await _pass.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (facts, lastDecision) = await FactsAsync(card, ct).ConfigureAwait(false);
            if (SubjectKey(card, facts) != payload.SubjectKey) return;
            if (!Release(card, facts, decisions.Preview(payload).Detail, lastDecision))
                throw new IOException($"The release of {card.Id} was not written.");
        }
        finally
        {
            _pass.Release();
        }
    }

    /// <summary>Returns why the card is held, or null once it is released.</summary>
    private async Task<string?> DecideAsync(TaskInfo card, CancellationToken ct)
    {
        var (facts, lastDecision) = await FactsAsync(card, ct).ConfigureAwait(false);
        var payload = new AiOperatorDecisionPayload(AiOperatorDeciders.GreenDeployRelease, SubjectKey(card, facts),
            GreenDeployRelease: facts);
        // A held card changes nothing, so only a release is submitted (as the stall interventions do).
        var preview = decisions.Preview(payload);
        if (preview.Disposition != AiOperatorDisposition.Act) return preview.Detail;
        var submission = decisions.Submit(new AiOperatorDecisionRequest(card.ProjectName, card.Id, card.State, payload, Period: null));
        if (submission.WaitsForEngine) return "Every condition is met; the release waits for the Orchestrator Engine.";
        return Release(card, facts, submission.MonolithDecision!.Detail, lastDecision) ? null
            : "Every condition is met, but the release was not written; the next pass tries again.";
    }

    private async Task<(GreenDeployReleaseFacts Facts, DateTime? LastDecision)> FactsAsync(TaskInfo card, CancellationToken ct)
    {
        var delivery = CurrentDelivery.Read(card.FolderPath);
        var last = ReleaseDecision.Last(timeline, card.FolderPath);
        IReadOnlyList<ProductionReleaseFacts>? production = null;
        try
        {
            production = (await evidence.ReadAsync(card.ProjectName, ct).ConfigureAwait(false))
                .Select(row => new ProductionReleaseFacts(row.Environment, row.Commit, row.Deploy,
                    delivery is null ? DeliveryContainment.Unreadable : evidence.Contains(card.ProjectName, delivery, row.Commit),
                    row.Checks))
                .ToArray();
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(exception, "production-evidence-unreadable project={Project}", card.ProjectName);
        }
        return (new(settings.Get(card.ProjectName).ReleaseAfterGreenDeploy, delivery?.Sha,
            delivery is null ? EarlierRelease.None : last?.About(delivery.Sha) ?? EarlierRelease.None, production), last?.At);
    }

    private bool Release(TaskInfo card, GreenDeployReleaseFacts facts, string reason, DateTime? lastDecision)
        => mutations.SetJobReleased(card.Id, released: true, card.WatchPath, TimelineActors.GreenDeployPolicy,
            new PolicyRelease(facts.Delivery!, string.Join(", ", facts.Production!.Select(row => row.Commit).Distinct()),
                string.Join(", ", facts.Production!.Select(row => row.DecidingCheck!.Name).Distinct()), reason, lastDecision));

    private static string SubjectKey(TaskInfo card, GreenDeployReleaseFacts facts)
        => AiOperatorDecisionGateway.FactsSubjectKey("green-deploy-release", card.Id, facts);
}

/// <summary>Applies the engine's <c>green-deploy-release</c> receipt through the same write as the in-process decision.</summary>
public sealed class GreenDeployReleaseEffect(GreenDeployReleases releases) : IAiOperatorEffect
{
    public string Decider => AiOperatorDeciders.GreenDeployRelease;

    public Task ApplyAsync(AiOperatorApplication application, CancellationToken ct)
        => application.Decision.Effect == AiOperatorEffects.ReleaseFinishedCard
            ? releases.ApplyAsync(application.ProjectId, application.TaskId, application.Payload, ct)
            : Task.CompletedTask;
}
