using System.Net;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Tasks;
using AgentStudio.Tokens;

namespace AgentStudio.TeamMembers;

internal sealed class InstallationAssignmentRunner(InstallationAssignments assignments,
    InstallationAssignmentModel model, InstallationAssignmentFacts facts, ITokenPricing pricing,
    ProjectRegistry projects, ExternalCompletionService completion, TimeProvider clock,
    ILogger<InstallationAssignmentRunner> logger) : BackgroundService
{
    internal const string ResultSource = "installation-assignment-runner";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private const int MinimumOutput = 16;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var recovered = false;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (!recovered)
                {
                    assignments.RecoverExecutions();
                    recovered = true;
                }
                if (model.Configured && assignments.ClaimExecution() is { } claim)
                    await RunAsync(claim, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Installation assignment runner iteration failed ({ErrorType}).", ex.GetType().Name);
                // Only this consumer holds claims. A failed durable write leaves recovery to the next tick.
                recovered = false;
            }
        }
    }

    internal async Task RunAsync(AssignmentClaim claim, CancellationToken shutdown)
    {
        using var step = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var watch = WatchAuthorityAsync(claim, step);
        try
        {
            if (!assignments.CheckExecution(claim)) return;
            var report = claim.Execution.PendingReport;
            if (report is null)
            {
                var input = facts.Prompt(claim);
                step.Token.ThrowIfCancellationRequested();
                if (!assignments.CheckExecution(claim)) return;

                var at = clock.GetUtcNow().UtcDateTime;
                var inputTokens = await model.CountAsync(claim, input, step.Token);
                if (inputTokens <= 0) throw new InvalidDataException("Assignment input usage is invalid.");
                var estimate = pricing.EstimateRequest(claim.Model, inputTokens, 0, 0, 0, inputTokens, at);
                if (!estimate.ModelKnown || estimate.PriceBasis is not { Currency: "USD" } basis)
                    throw new InvalidOperationException("The assignment model is unpriced.");

                var charged = claim.Execution.Spent.Add(claim.Execution.Unreconciled);
                int OutputAllowance(AssignmentUsage usage) =>
                    MonolithTransitionAdapter.AssignmentOutputLimit(claim.TokenLimit - usage.Tokens,
                        claim.UsdLimit - usage.Usd, inputTokens, estimate.InputUsd, basis.OutputPerMillion,
                        InstallationResearchCards.MaximumAssignmentOutput);
                var output = OutputAllowance(charged);
                if (output < MinimumOutput)
                {
                    assignments.FinishExecution(claim, "budget-exhausted", "budget-exhausted");
                    return;
                }

                var maximum = new AssignmentUsage(inputTokens + output,
                    estimate.InputUsd + output * basis.OutputPerMillion / 1_000_000);
                step.Token.ThrowIfCancellationRequested();
                if (!assignments.ReserveExecutionCall(claim, maximum)) return;

                var reply = await model.GenerateAsync(claim, input, output, step.Token);
                if (reply.Input < 0 || reply.Output < 0 || reply.CachedInput < 0 || reply.CachedInput > reply.Input)
                    throw new InvalidDataException("Assignment usage is invalid.");
                var actual = pricing.EstimateRequest(reply.Model, reply.Input - reply.CachedInput, reply.Output,
                    reply.CachedInput, 0, reply.Input, at);
                if (!actual.ModelKnown)
                    throw new InvalidDataException("Assignment usage is unpriced.");
                var withinLimit = actual.ModelId == estimate.ModelId && reply.Input <= inputTokens
                    && reply.Output <= output && actual.Total <= maximum.Usd;
                var spent = new AssignmentUsage(checked(reply.Input + reply.Output), actual.Total);
                if (withinLimit && reply.Completed && !string.IsNullOrWhiteSpace(reply.Text))
                    report = BuildReport(claim, reply.Text, claim.Execution.Spent.Add(spent));
                assignments.RecordExecutionCall(claim, maximum, spent, report);
                step.Token.ThrowIfCancellationRequested();
                if (!assignments.CheckExecution(claim)) return;
                if (report is null)
                {
                    if (!withinLimit || reply.OutputLimitReached && OutputAllowance(charged.Add(spent)) < MinimumOutput)
                        assignments.FinishExecution(claim, "budget-exhausted", "budget-exhausted");
                    else
                        assignments.FinishExecution(claim, "interrupted", "execution-interrupted");
                    return;
                }
            }

            step.Token.ThrowIfCancellationRequested();
            if (!assignments.CheckExecution(claim)) return;
            var project = projects.FindById(claim.Project);
            if (project is null) return;
            var outcome = await completion.PublishAssignmentAsync(claim.Card, project.StorageLocation, report,
                () => assignments.CheckExecution(claim), () => assignments.TryGuardPublication(claim), step.Token);
            if (outcome.Status != ExternalCompletionStatus.Success)
                throw new IOException("Assignment evidence could not be published.");
            assignments.FinishExecution(claim, "published");
        }
        catch (OperationCanceledException) when (step.IsCancellationRequested)
        {
            logger.LogDebug("Installation assignment {Occurrence} provider work stopped.", claim.Key);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Installation assignment {Occurrence} interrupted ({ErrorType}).", claim.Key, ex.GetType().Name);
        }
        finally
        {
            await step.CancelAsync();
            await watch;
            var authorised = assignments.CheckExecution(claim);
            assignments.FinishExecution(claim, authorised ? "interrupted" : "cancelled",
                authorised ? "execution-interrupted" : "team-member-authority-unavailable");
        }
    }

    private async Task WatchAuthorityAsync(AssignmentClaim claim, CancellationTokenSource step)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval, clock);
            while (await timer.WaitForNextTickAsync(step.Token))
            {
                if (assignments.CheckExecution(claim)) continue;
                await step.CancelAsync();
                return;
            }
        }
        catch (OperationCanceledException) when (step.IsCancellationRequested)
        {
            logger.LogTrace("Installation assignment {Occurrence} authority watch stopped.", claim.Key);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not check installation assignment authority ({ErrorType}).", ex.GetType().Name);
            await step.CancelAsync();
        }
    }

    private static string BuildReport(AssignmentClaim claim, string text, AssignmentUsage spent)
    {
        var body = WebUtility.HtmlEncode(CredentialRedactor.Redact(text));
        var charge = FormattableString.Invariant(
            $"Measured usage: {spent.Tokens} tokens, USD {spent.Usd}. Unreconciled usage bound: {claim.Execution.Unreconciled.Tokens} tokens, USD {claim.Execution.Unreconciled.Usd}.");
        return $"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><title>Assignment research</title></head>
            <body><h1>Assignment research</h1><p>{WebUtility.HtmlEncode(charge)}</p><pre>{body}</pre></body></html>
            """;
    }
}
