using Microsoft.AspNetCore.Http;
using static AgentStudio.Review.V1ReviewPlaneEndpoints;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// PUT /api/v1/runners/{runnerId}: registers a runner instance, re-adopts the attempts it
/// still holds and records a review daemon restart.
/// </summary>
internal sealed class RegisterReviewRunnerHandler(
    V1ReviewExecutorRegistry registry,
    AgentStudio.Clients.ClientIdentityStore clients,
    AttemptAuthorityService authority,
    TaskScannerService scanner,
    OrchestratorChatLog chat,
    ILoggerFactory loggerFactory,
    AgentStudio.Cli.CombinedOneShotJobs oneShotJobs)
{
    public async Task<IResult> HandleAsync(
        HttpContext context,
        string runnerId,
        Contract.RegisterRunnerRequest request,
        CancellationToken ct)
    {
        if (!RunnerMatches(context, runnerId))
            return Results.Unauthorized();
        try
        {
            var logger = loggerFactory.CreateLogger(LoggerName);
            var registration = registry.RegisterWithRestartObservation(runnerId, request);
            var registered = registration.Runner;
            await oneShotJobs.RegisterAsync(runnerId, request, ct);
            clients.RecordSeen(runnerId);
            var adoptions = authority.ReAdoptRunnerAttempts(
                runnerId,
                request.HostId,
                request.InstanceId,
                request.ActiveAttempts,
                request.AttemptLeaseTtlSeconds);
            if (registration.ReviewRestartedAt is { } restartedAt)
            {
                var reportedReviewAttemptIds = (request.ActiveAttempts ?? [])
                    .Where(item => string.Equals(
                        item.Kind,
                        Contract.RunnerAttemptKinds.Review,
                        StringComparison.Ordinal))
                    .Select(item => item.AttemptId)
                    .ToHashSet(StringComparer.Ordinal);
                var restartObservations = adoptions
                    .Concat(authority.ListReviewAttemptsOwnedByExecutorHost(
                            runnerId,
                            request.HostId)
                        .Where(review => !reportedReviewAttemptIds.Contains(review.AttemptId))
                        .Select(review => new Contract.RunnerAttemptAdoption(
                            Contract.RunnerAttemptKinds.Review,
                            review.AttemptId,
                            review.TaskKey,
                            "worker-not-reported",
                            Message: $"Persisted ReviewAttempt worker for lease instance "
                                     + $"'{review.Lease?.ClientId ?? "unknown"}' was absent from "
                                     + "replacement ActiveAttempts.")))
                    .ToArray();
                logger.LogWarning(
                    "review-daemon-restarted runner={RunnerId} instance={InstanceId} restartedAt={RestartedAt} reportedAttempts={ReportedAttempts}",
                    runnerId,
                    request.InstanceId,
                    restartedAt,
                    restartObservations.Count(item => string.Equals(
                        item.Kind,
                        Contract.RunnerAttemptKinds.Review,
                        StringComparison.Ordinal)));
                registry.RecordReviewRestartOutcome(
                    runnerId,
                    request.InstanceId,
                    restartedAt,
                    restartObservations);
                var lostReviews = restartObservations
                    .Where(ReviewRestartOutcomePolicy.IsDefinitiveLoss)
                    .Select(item => new Contract.ReviewRestartLostAttemptDto(
                        item.AttemptId, item.TaskKey, item.Status))
                    .ToArray();
                authority.RecordReviewDaemonRestart(
                    runnerId,
                    request.HostId,
                    request.InstanceId,
                    restartedAt,
                    lostReviews.Length,
                    lostReviews);
                AppendReviewRestartAdvisories(
                    runnerId,
                    request.InstanceId,
                    restartedAt,
                    restartObservations,
                    scanner,
                    chat,
                    logger);
            }
            if (authority.GetReviewDaemonRestart(runnerId, request.InstanceId) is { } durableRestart)
            {
                registry.RestoreReviewRestartOutcome(
                    runnerId,
                    request.InstanceId,
                    durableRestart.RestartedAt,
                    durableRestart.ReviewsLost);
            }
            if (request.ActiveAttempts is { Count: > 0 })
            {
                registry.RecordReAdoptedSlots(
                    runnerId,
                    request.InstanceId,
                    adoptions.Count(item => string.Equals(
                        item.Status, "adopted", StringComparison.Ordinal)));
            }
            if (adoptions.Count > 0)
            {
                logger.LogInformation(
                    "runner-attempt-re-adoption runner={RunnerId} instance={InstanceId} reported={Reported} adopted={Adopted} rejected={Rejected}",
                    runnerId,
                    request.InstanceId,
                    adoptions.Count,
                    adoptions.Count(item => string.Equals(item.Status, "adopted", StringComparison.Ordinal)),
                    adoptions.Count(item => !string.Equals(item.Status, "adopted", StringComparison.Ordinal)));
            }
            return Results.Ok(registered with { AttemptAdoptions = adoptions });
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new Contract.ApiError("invalid-request", exception.Message));
        }
        catch (InvalidOperationException exception)
        {
            return Results.Conflict(new Contract.ApiError("runner-role-conflict", exception.Message));
        }
    }

    private static void AppendReviewRestartAdvisories(
        string runnerId,
        string instanceId,
        DateTime restartedAt,
        IReadOnlyList<Contract.RunnerAttemptAdoption> adoptions,
        TaskScannerService scanner,
        OrchestratorChatLog chat,
        ILogger logger)
    {
        var reviewAdoptions = adoptions
            .Where(item => string.Equals(
                item.Kind,
                Contract.RunnerAttemptKinds.Review,
                StringComparison.Ordinal))
            .ToArray();
        foreach (var adoption in reviewAdoptions.Where(ReviewRestartOutcomePolicy.IsDefinitiveLoss))
        {
            logger.LogWarning(
                "review-attempt-lost-on-restart runner={RunnerId} instance={InstanceId} attempt={AttemptId} card={TaskKey} status={Status} cause={Cause}",
                runnerId,
                instanceId,
                adoption.AttemptId,
                adoption.TaskKey,
                adoption.Status,
                adoption.Message ?? "no server detail");
        }
        foreach (var card in reviewAdoptions.GroupBy(item => item.TaskKey, StringComparer.OrdinalIgnoreCase))
        {
            var task = FindTask(scanner, card.Key);
            if (task is null)
            {
                logger.LogWarning(
                    "review-daemon-restart-advisory-unroutable runner={RunnerId} instance={InstanceId} card={TaskKey} attempts={Attempts}",
                    runnerId,
                    instanceId,
                    card.Key,
                    string.Join(',', card.Select(item => item.AttemptId)));
                continue;
            }

            var adopted = card.Count(item => string.Equals(
                item.Status,
                "adopted",
                StringComparison.Ordinal));
            var lost = card.Count(ReviewRestartOutcomePolicy.IsDefinitiveLoss);
            var recoveryPending = card.Count() - adopted - lost;
            var attempts = string.Join(
                ", ",
                card.Select(item => $"{item.AttemptId}:{item.Status}"));
            chat.AppendSupervisor(
                task,
                "review-daemon-restart",
                $"Review daemon '{runnerId}' restarted at {restartedAt:O} as instance "
                 + $"'{instanceId}' while review work for card {card.Key} was active. "
                + $"Attempts={attempts}; adopted={adopted}, recoveryPending={recoveryPending}, lost={lost}; "
                + "cause=runner instance generation changed.");

            foreach (var adoption in card.Where(ReviewRestartOutcomePolicy.IsDefinitiveLoss))
            {
                var cause = (adoption.Message ?? "no server detail").Trim().TrimEnd('.');
                chat.AppendSupervisor(
                    task,
                    "review-lost-on-restart",
                    $"Review attempt {adoption.AttemptId} for card {adoption.TaskKey} was lost "
                    + $"during daemon restart. status={adoption.Status}; "
                    + $"cause={cause}.");
            }
        }
    }
}
