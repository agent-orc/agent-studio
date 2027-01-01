using AgentStudio.Operator;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using static AgentStudio.Cli.DistributionMoveStatus;

namespace AgentStudio.Cli;

/// <summary>
/// One reset-tail allowance of a distribution round for an account's weekly window. <see cref="Decision"/>
/// is the round's <see cref="QuotaDistributionPolicy"/> decision; only an allowance it allowed is written.
/// </summary>
public sealed record TailAllowanceRequest(string Project, string Provider, string SubscriptionKey, string WindowLabel,
    DateTime ResetAt, string RoundId, string DecisionRecordId, string Reason, DistributionDecision Decision);

/// <summary>A null <see cref="Reason"/> means the allowance is active.</summary>
public sealed record TailAllowanceResponse(TailAllowance? Allowance, string? Reason);

/// <summary>
/// AGT-5244, QD-D4 option B: in the last 6 hours of a weekly window the round may raise that
/// account window's cap to the policy ceiling (98 %) through the time-boxed quota cap change, ending
/// at the window's reset. While the allowance is active the coding reserve does not apply to the
/// window. The cap change is scoped to the approved reset, so the reset restores the baseline.
/// </summary>
internal sealed class ResetTailAllowanceService(CardMoveStore store, QuotaChangeAdapter adapter,
    IQuotaChangePolicyStore policy, DistributionFeed feed, TimeProvider clock, ILogger<ResetTailAllowanceService> logger)
{
    internal const string Actor = "system:quota-distribution";
    private static readonly TimeSpan Tail = TimeSpan.FromHours(6);
    private const int MaxReasonChars = 500;
    private readonly object _gate = new();

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public TailAllowanceResponse Apply(TailAllowanceRequest request, string actor)
    {
        var now = Now;
        if (request?.Decision is null || string.IsNullOrWhiteSpace(request.Project) || !CliTypes.IsValid(request.Provider)
            || string.IsNullOrWhiteSpace(request.WindowLabel) || string.IsNullOrWhiteSpace(request.RoundId)
            || string.IsNullOrWhiteSpace(request.DecisionRecordId) || string.IsNullOrWhiteSpace(request.Reason))
            return new(null, "invalid-allowance");
        if (string.IsNullOrWhiteSpace(request.SubscriptionKey)) return new(null, "account-required");
        if (feed.Project(request.Project) is not { } project) return new(null, "unknown-project");
        var provider = request.Provider.Trim().ToLowerInvariant();
        var label = request.WindowLabel.Trim();
        var reset = DateTime.SpecifyKind(request.ResetAt, DateTimeKind.Utc);

        var action = request.Decision.AllowedMoves.FirstOrDefault(move => move.Kind == "allowance"
            && string.Equals(move.Window.CliType, provider, StringComparison.OrdinalIgnoreCase)
            && move.Window.SubscriptionKey == request.SubscriptionKey
            && string.Equals(move.Window.WindowLabel, label, StringComparison.OrdinalIgnoreCase)
            && move.Window.ResetAt == reset);
        if (action is null)
            return new(null, request.Decision.RefusedCandidates.FirstOrDefault(refusal => refusal.Kind == "allowance"
                && string.Equals(refusal.Subject, provider, StringComparison.OrdinalIgnoreCase))?.Reason ?? "not-allowed");
        if (SelectionQuotaMath.InferWindowLength(label) != TimeSpan.FromDays(7)) return new(null, "not-weekly");
        if (reset <= now || reset - now > Tail) return new(null, "outside-tail");
        if (action.Ceiling is not { } ceiling || action.Until != reset) return new(null, "invalid-allowance");

        lock (_gate)
        {
            var (allowance, refusal) = store.TransactAllowances<(TailAllowance?, string?)>(rows =>
            {
                var repeated = rows.FirstOrDefault(row => row.SameWindow(provider, request.SubscriptionKey, label)
                    && row.ResetAt == reset && row.RoundId == request.RoundId
                    && row.DecisionRecordId == request.DecisionRecordId && row.Status != Failed);
                if (repeated is not null) return (null, (repeated, null));
                if (rows.Any(row => row.SameWindow(provider, request.SubscriptionKey, label) && row.Status == Active && now < row.Until))
                    return (null, (null, "allowance-active"));
                // A configured account cap would be replaced by the reset-scoped allowance and lost at the reset.
                if (policy.Get().ConfiguredCap(provider, label, request.SubscriptionKey, reset) is not null)
                    return (null, (null, "account-cap-configured"));
                var created = new TailAllowance(Guid.NewGuid().ToString("N"), project, provider, request.SubscriptionKey,
                    label, reset, ceiling, reset, request.RoundId, request.DecisionRecordId, request.Reason.Trim(), actor, now,
                    Active, Guid.NewGuid());
                return ([.. rows, created], (created, null));
            });
            if (allowance is null) return new(null, refusal);
            if (allowance.Status == Active && !allowance.Applied)
            {
                try
                {
                    var preview = adapter.Preview(new(allowance.ChangeId, QuotaChangeAdapter.Cap,
                        new(provider, request.SubscriptionKey, label, new DateTimeOffset(reset)), ceiling, null,
                        new DateTimeOffset(reset), ChangeReason(allowance), null), actor);
                    adapter.Acknowledge(preview.Plan.Id, new(preview.ApprovalDigest), actor);
                    allowance = Update(allowance, current => current with { Applied = true });
                }
                catch (OperatorAdmissionException error)
                {
                    allowance = End(allowance, Failed, error.Code);
                }
            }
            allowance = RecordEvents(allowance);
            return new(allowance, allowance.Status == Active ? null : allowance.EndReason ?? allowance.Status);
        }
    }

    /// <summary>
    /// Ends allowances whose window has reset, confirms cap changes interrupted by a restart and
    /// retries pending feed events. Returns the allowances still active.
    /// </summary>
    public IReadOnlyList<TailAllowance> Reconcile()
    {
        lock (_gate)
        {
            var active = new List<TailAllowance>();
            foreach (var row in store.ReadAllowances().Where(row => row.Status == Active || !Recorded(row)))
            {
                var allowance = row;
                try
                {
                    if (allowance.Status == Active && !allowance.Applied) allowance = Confirm(allowance);
                    if (allowance.Status == Active && Now >= allowance.Until) allowance = End(allowance, Restored, "window-reset");
                    allowance = RecordEvents(allowance);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    logger.LogError(error, "Tail allowance {AllowanceId} reconciliation failed", allowance.Id);
                }
                if (allowance.Status == Active) active.Add(allowance);
            }
            return active;
        }
    }

    /// <summary>
    /// Undoes an active allowance before the reset, for a round undo (AGT-5246): restores the cap change
    /// through the quota change adapter and ends the allowance as restored. A refused restore keeps the
    /// allowance active and returns the adapter's code; a retry reuses the same restore request.
    /// </summary>
    public (TailAllowance? Allowance, string? Refusal) Undo(string id, string actor)
    {
        lock (_gate)
        {
            var allowance = store.ReadAllowances().FirstOrDefault(row => row.Id == id);
            if (allowance is null) return (null, "allowance-not-found");
            if (allowance.Status == Active && !allowance.Applied) allowance = Confirm(allowance);
            if (allowance.Status == Active && Now >= allowance.Until) allowance = End(allowance, Restored, "window-reset");
            string? refusal = null;
            if (allowance.Status == Active)
            {
                try
                {
                    var receipt = adapter.PreviewRestore(allowance.ChangeId,
                        new(RestoreId(allowance), $"quota-distribution undo of tail allowance {allowance.Id}"), actor, early: true);
                    if (receipt.Request.Plan.Restores == allowance.ChangeId && receipt.Request.Applied is null)
                        adapter.Acknowledge(receipt.Request.Plan.Id, new(receipt.Request.ApprovalDigest), actor);
                    var original = adapter.Read(allowance.ChangeId);
                    if (original.RestoredBy is not null) allowance = End(allowance, Restored, "undone");
                    else refusal = original.RestoreRequest?.Reason ?? "quota-restore-refused";
                }
                catch (OperatorAdmissionException error)
                {
                    refusal = error.Code;
                }
            }
            return (RecordEvents(allowance), refusal);
        }
    }

    /// <summary>One restore request id per allowance, so a retried undo reuses its request.</summary>
    private static Guid RestoreId(TailAllowance allowance) =>
        new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("undo:" + allowance.Id))[..16]);

    private static string ChangeReason(TailAllowance allowance)
    {
        var reason = $"quota-distribution tail allowance {allowance.Id}: round {allowance.RoundId}, "
            + $"decision record {allowance.DecisionRecordId}: {allowance.Reason}";
        return reason.Length <= MaxReasonChars ? reason : reason[..MaxReasonChars];
    }

    /// <summary>Keeps an allowance whose cap change was acknowledged; otherwise the allowance failed.</summary>
    private TailAllowance Confirm(TailAllowance allowance)
    {
        try
        {
            return adapter.Read(allowance.ChangeId).Request.Applied is not null
                ? Update(allowance, current => current with { Applied = true })
                : End(allowance, Failed, "not-acknowledged");
        }
        catch (OperatorAdmissionException error) when (error.Status == 404)
        {
            return End(allowance, Failed, "not-written");
        }
    }

    private TailAllowance End(TailAllowance allowance, string status, string reason) =>
        Update(allowance, current => current.Status != Active ? current
            : current with { Status = status, EndReason = reason, EndedAt = Now });

    private TailAllowance Update(TailAllowance allowance, Func<TailAllowance, TailAllowance> change) =>
        store.TransactAllowances(rows =>
        {
            var current = rows.Single(row => row.Id == allowance.Id);
            var updated = change(current);
            return (updated == current ? null : rows.Select(row => row.Id == allowance.Id ? updated : row).ToArray(), updated);
        });

    private static bool Recorded(TailAllowance allowance) =>
        (allowance.ApplyRecorded || !allowance.Applied) && (allowance.EndRecorded || allowance.Status == Active);

    private TailAllowance RecordEvents(TailAllowance allowance)
    {
        var subject = $"the {allowance.Provider} {allowance.WindowLabel} window of account {allowance.SubscriptionKey}";
        var context = $"Allowance {allowance.Id}, round {allowance.RoundId}, decision record {allowance.DecisionRecordId}, "
            + $"quota change {allowance.ChangeId}. Reason: {allowance.Reason}";
        if (allowance.Applied && !allowance.ApplyRecorded
            && feed.Record(allowance.Project, OrchestratorLogTopics.DistributionAllowance, $"{allowance.Id}:apply", false,
                allowance.SetAt, $"Quota distribution raised the cap of {subject} to {allowance.Ceiling} % until its reset at "
                + $"{allowance.ResetAt:u}; the coding reserve does not apply until then.", context))
            allowance = Update(allowance, current => current with { ApplyRecorded = true });
        if (allowance.Status == Active || allowance.EndRecorded) return allowance;
        var summary = allowance.Status == Restored && allowance.EndReason == "undone"
            ? $"Quota distribution allowance for {subject} was undone; the cap is restored."
            : allowance.Status == Restored
            ? $"Quota distribution allowance for {subject} ended at the reset; the cap is restored."
            : $"Quota distribution could not raise the cap of {subject} ({allowance.EndReason}).";
        if (feed.Record(allowance.Project, OrchestratorLogTopics.DistributionAllowance, $"{allowance.Id}:{allowance.Status}",
                allowance.Status == Failed, allowance.EndedAt ?? Now, summary, context))
            allowance = Update(allowance, current => current with { EndRecorded = true });
        return allowance;
    }
}
