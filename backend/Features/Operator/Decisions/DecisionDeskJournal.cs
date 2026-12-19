using System.Text.Json;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer;

namespace AgentStudio.Operator;

internal sealed class DecisionDeskJournal(DecisionDeskReceiptStore receipts, OperatorCoordinationStore log,
    ProjectRegistry projects, ILogger<DecisionDeskJournal> logger)
{
    // Callers hold the receipt gate. Checkpoint only after the journal has
    // accepted the receipt ID, so a failed checkpoint can safely be retried.
    internal async Task<DecisionDeskReceipt> ProjectAsync(DecisionDeskReceipt receipt, CancellationToken ct)
    {
        if (receipt is not { Status: "applied", JournalProjected: false, Effect: { } effect }) return receipt;

        var intent = receipt.Intent;
        string? Redact(string? value) => value is null ? null : OperatorCoordinationStore.Redact(value);
        var attribution = receipt.DelegatedBy is not null ? "delegated"
            : TimelineActors.IsHuman(receipt.Actor) ? "direct" : "unknown";
        var entry = new TaskServerOperatorLogEntry(0, Redact(receipt.Actor)!,
            (receipt.ResolvedAtUtc ?? receipt.RecordedAtUtc).UtcDateTime, intent.Project, "decided",
            OperatorCoordinationStore.Redact($"{intent.SubjectKey}: {intent.Action}. {intent.Reason}"),
            [Redact(intent.SubjectKey)!], receipt.AuditSequence is { } sequence ? [$"operator:{sequence}"] : [])
        {
            DecisionId = receipt.DecisionId,
            Decision = new OperatorJournalDecision(receipt.Id, attribution, Redact(receipt.Subject), intent.Action,
                Redact(intent.Reason)!, Redact(receipt.DelegatedBy), Redact(receipt.GrantId), Redact(receipt.ApprovalId),
                Redact(receipt.ApprovedBy), effect.Lane, effect.FollowUp, effect.NextRoundId,
                Redact(intent.Instruction), receipt.Timeline)
            {
                OccurrenceId = Redact(intent.OccurrenceId),
                DecisionId = receipt.DecisionId,
                SourceDecisionIds = receipt.DecisionId is null ? null : receipt.SourceDecisionIds,
            },
        };

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await log.ProjectDecisionAsync(entry, projects.FindById(intent.Project)?.DisplayName, timeout.Token);
            var projected = receipt with { JournalProjected = true };
            receipts.Save(projected);
            return projected;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or HttpRequestException
            or JsonException or OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not project decision receipt {ReceiptId}", receipt.Id);
            return receipt;
        }
    }

    internal async Task RecoverAsync(HttpContext context, string? project, CancellationToken ct)
    {
        if (project == "*" || !await receipts.Gate.WaitAsync(0, ct)) return;
        try
        {
            foreach (var id in receipts.ReceiptIds())
            {
                ct.ThrowIfCancellationRequested();
                DecisionDeskReceipt? receipt;
                try { receipt = receipts.Read(id); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
                {
                    logger.LogWarning(exception, "Could not read decision receipt {ReceiptId}", id);
                    continue;
                }
                if (receipt is not { Status: "applied", JournalProjected: false }
                    || project is not null && receipt.Intent.Project != project
                    || !ProjectAccessAuthorization.AllowsTasks(context, [receipt.Intent.Project], IamPermissions.ProjectRead, projects))
                    continue;

                // Stop after a failed write and retry on the next journal read.
                if (!(await ProjectAsync(receipt, ct)).JournalProjected) break;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not enumerate decision receipts for journal recovery");
        }
        finally { receipts.Gate.Release(); }
    }
}
