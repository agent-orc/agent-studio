using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.TeamMembers;

public sealed partial class InstallationAssignments
{
    // One hosted consumer owns these claims. Recovery runs before it can claim again.
    internal void RecoverExecutions() => ledger.AssignmentLedger(state =>
    {
        var next = state;
        foreach (var row in state.Assignments)
        {
            var updated = row;
            foreach (var item in row.Occurrences.Where(item => item.Execution?.State == "running"))
                updated = updated.Update(EndExecution(item, item.Execution!, "interrupted", "execution-interrupted"));
            if (updated != row) next = next.Put(updated);
        }
        return (next, true);
    });

    internal AssignmentClaim? ClaimExecution()
    {
        var candidates = ledger.AssignmentLedger(state => (state, state.Assignments.Where(row => row.State == "active")
            .SelectMany(row => row.Occurrences.Where(item => item.State == "awaiting-evidence" &&
                (item.Execution is null || item.Execution.State == "queued") && item.Reservation?.Card is not null)
                .Select(item => (row.Id, item.Key, Revision: row.Revisions[item.Revision - 1], Item: item)))
            .OrderBy(candidate => candidate.Item.DueAtUtc).ToArray()));
        foreach (var (id, key, revision, item) in candidates)
        {
            var claim = WithExecutionAuthority(id, item, revision, (state, row, active, project, card) =>
            {
                var current = row.Occurrences.Single(candidate => candidate.Key == key);
                if (row.State != "active" || current != item || card.State != TaskStates.Backlog &&
                    !(item.Execution?.PendingReport is not null && card.ExternalCompletion?.Source == InstallationAssignmentRunner.ResultSource))
                    return (state, null);
                var execution = (item.Execution ?? new("queued", new(), new())) with { State = "running" };
                return (state.Put(row.Update(item with { Execution = execution, Reason = "execution-running" })),
                    new AssignmentClaim(id, key, item.Revision, project.Id, card.Id, revision.Preview.Draft.Scope,
                        revision.Preview.Draft.Deliverable, revision.Preview.Draft.FinishCondition,
                        InstallationMeasurements.StandardModel, InstallationMeasurements.StandardEffort,
                        item.Reservation!.ReservedTokens, item.Reservation.ReservedUsd, active.Scope.Projects, execution));
            });
            if (claim is not null) return claim;
        }
        return null;
    }

    internal bool CheckExecution(AssignmentClaim claim) =>
        WithClaimAuthority(claim, (state, _, item, card) => (state, item.State == "awaiting-evidence" && item.Execution?.State == "running" &&
            (card.State == TaskStates.Backlog || item.Execution.PendingReport is not null &&
                card.ExternalCompletion?.Source == InstallationAssignmentRunner.ResultSource)));

    internal IDisposable? TryGuardPublication(AssignmentClaim claim) =>
        installation.TryGuardAssignmentPublication(() => ledger.TryGuardAssignmentPublication(() =>
            security.TryGuardAssignmentPublication(() => CheckExecution(claim))));

    internal bool ReserveExecutionCall(AssignmentClaim claim, AssignmentUsage maximum) =>
        WithClaimAuthority(claim, (state, row, item, card) =>
        {
            if (item.Execution is not { State: "running" } run || card.State != TaskStates.Backlog) return (state, false);
            var total = run.Spent.Add(run.Unreconciled).Add(maximum);
            if (total.Tokens > claim.TokenLimit || total.Usd > claim.UsdLimit) return (state, false);
            return (state.Put(row.Update(item with
            {
                Execution = run with
                {
                    Unreconciled = run.Unreconciled.Add(maximum),
                    LastChargeAtUtc = clock.GetUtcNow().UtcDateTime,
                },
            })), true);
        });

    // The bill can arrive after authority is withdrawn. Record it without authorizing any more work.
    internal void RecordExecutionCall(AssignmentClaim claim, AssignmentUsage maximum, AssignmentUsage spent, string? report)
        => UpdateExecution(claim, (item, run) => item with
        {
            Execution = run with
            {
                Spent = run.Spent.Add(spent),
                LastChargeAtUtc = clock.GetUtcNow().UtcDateTime,
                Unreconciled = new(run.Unreconciled.Tokens - maximum.Tokens, run.Unreconciled.Usd - maximum.Usd),
                PendingReport = run.State == "running" ? report : null,
            },
        }, includeCancelled: true);

    internal void FinishExecution(AssignmentClaim claim, string status, string? reason = null)
        => UpdateExecution(claim, (item, run) => EndExecution(item, run, status, reason));

    private void UpdateExecution(AssignmentClaim claim, Func<AssignmentOccurrence, AssignmentExecution, AssignmentOccurrence> update,
        bool includeCancelled = false)
        => ledger.AssignmentLedger(state =>
        {
            var row = state.Find(claim.AssignmentId);
            var item = row.Occurrences.Single(candidate => candidate.Key == claim.Key);
            if (item.Execution is not { } run || (run.State != "running" && !(includeCancelled && run.State == "cancelled")))
                return (state, false);
            return (state.Put(row.Update(update(item, run))), true);
        });

    private T WithClaimAuthority<T>(AssignmentClaim claim,
        Func<AssignmentLedgerState, InstallationAssignment, AssignmentOccurrence, TaskInfo, (AssignmentLedgerState, T)> use)
    {
        var (item, revision) = ledger.AssignmentLedger(state =>
        {
            var row = state.Find(claim.AssignmentId);
            return (state, (row.Occurrences.Single(item => item.Key == claim.Key), row.Revisions[claim.Revision - 1]));
        });
        return WithExecutionAuthority(claim.AssignmentId, item, revision, (state, row, _, _, card) =>
            use(state, row, row.Occurrences.Single(candidate => candidate.Key == claim.Key), card));
    }

    private T WithExecutionAuthority<T>(string id, AssignmentOccurrence item, AssignmentRevision revision,
        Func<AssignmentLedgerState, InstallationAssignment, TeamMemberActivationV1, ProjectRecord, TaskInfo,
            (AssignmentLedgerState, T)> use)
    {
        if (item.ActivationRevision is not { } activation || item.Principal is not { } principal
            || item.Reservation is not { Project: { } projectId, Card: { } cardId })
            return default!;
        var draft = revision.Preview.Draft;
        return installation.WithActiveDuty(draft.TeamMember, activation, principal, active => ledger.AssignmentLedger(state =>
        {
            var row = state.Find(id);
            if (row.State is not ("active" or "paused") || !active.Scope.Areas.Contains(draft.Scope)
                || !security.CanDraftInstallationAssignment(revision.Requester, principal, projectId)
                || projects.FindById(projectId) is not { Archived: false } project
                || research.FindReservedCard(item.Reservation, project) is not { } card
                || card.Id != cardId || !Matches(card, item.Key, revision))
                return (state, default(T)!);
            return use(state, row, active, project, card);
        }));
    }

    private static AssignmentOccurrence EndExecution(AssignmentOccurrence item, AssignmentExecution run,
        string status, string? reason) => item with
    {
        State = item.State == "accepted" ? item.State : status == "interrupted" ? "held" : "awaiting-evidence",
        Reason = reason,
        Execution = run with { State = status, PendingReport = status == "interrupted" ? run.PendingReport : null },
    };
}
