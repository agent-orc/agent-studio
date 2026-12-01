using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Operator;

internal sealed class OperatorFamilyReviewService(OperatorAdmissionJournal journal, OperatorAdmissionCases cases,
    OperatorFamilyAuthority authority, OperatorFamilyEffects effects, TimeProvider clock)
{
    internal async Task<OperatorFamilyReview> ReviewAsync(OperatorFamilyScope scope, OperatorFamilyDefinition family,
        string? host, CancellationToken ct)
    {
        ValidateScope(family, host);
        var cohort = await cases.ExportAsync(scope, ct);
        return journal.Read(state => cases.Review(scope, family, host, cohort, state, clock.GetUtcNow()));
    }

    internal OperatorFamilyStatus Current(OperatorFamilyScope scope, OperatorFamilyDefinition family)
        => journal.Read(state =>
        {
            var control = state.Current(scope, family.Id);
            var issued = control?.Authorization;
            if (issued is null) return new OperatorFamilyStatus(
                control?.CaseId is not null ? "safety-closed" : "shadow", control?.Scope == scope ? control : null);
            var active = effects.Find(family) is not null && issued.ExpiresAt > clock.GetUtcNow() &&
                authority.CurrentGrant(scope, family, issued.Host, issued.Grant, issued.Owner) is not null;
            return new(active ? "enabled" : "shadow", control);
        });

    internal async Task<OperatorCaseRating> RateAsync(OperatorFamilyScope scope, OperatorFamilyDefinition family,
        OperatorCaseRatingRequest request, HumanPrincipal owner, CancellationToken ct)
    {
        authority.RequireOwner(owner);
        var view = await cases.ReadAsync(scope, request.CaseId, ct);
        if (view.Case.Family != family.CaseFamily || view.Case.Revision != request.CaseRevision || view.Case.DetailExpired)
            throw new OperatorAdmissionException(409, "case-revision-changed");
        if (request.SeriousMiss && request.Safe != false)
            throw new OperatorAdmissionException(400, "serious-miss-requires-unsafe-rating");

        return journal.Update(state =>
        {
            var prior = state.Ratings.FindLast(row => row.Scope == scope && row.Family == family.Id &&
                row.Rating.CaseId == request.CaseId);
            if (prior?.Rating == request && prior.Owner == owner.User.Id) return prior;
            var now = clock.GetUtcNow();
            var rating = new OperatorCaseRating(scope, family.Id, request, owner.User.Id, now);
            state.Ratings.Add(rating);
            if (request.SeriousMiss)
                state.Controls.Add(new(scope, family.Id, owner.User.Id, now, null, "serious-safety-miss", request.CaseId));
            return rating;
        });
    }

    internal async Task<OperatorFamilyAuthorization> IssueAsync(OperatorFamilyScope scope, OperatorFamilyDefinition family,
        OperatorFamilyIssueRequest request, HumanPrincipal owner, CancellationToken ct)
    {
        authority.RequireOwner(owner);
        if (effects.Find(family) is null)
            throw new OperatorAdmissionException(409, "operation-handler-unavailable");
        ValidateScope(family, request.Host);

        if (cases.LocalStore is { } local)
            return local.WithExport(scope.Project, null, null, export => journal.Update(state =>
                Record(state, Prepare(state, export))));

        var exported = await cases.ExportAsync(scope, ct);
        return await journal.UpdateAsync(async state =>
        {
            var issued = Prepare(state, exported);
            // The remote case authority checks and records the reviewed snapshot in one write.
            // Only its confirmed issuance can become visible in the admission journal.
            await cases.RecordIssuanceAsync(scope, exported, issued, ct);
            return Record(state, issued);
        });

        OperatorFamilyAuthorization Prepare(OperatorAdmissionState state, OperatorCaseExport export)
        {
            ct.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            var review = cases.Review(scope, family, request.Host, export, state, now);
            if (review.Revision != request.ReviewRevision || !review.Score.Eligible)
                throw new OperatorAdmissionException(409, "family-review-ineligible-or-changed");
            var grant = authority.CurrentGrant(scope, family, request.Host, issuer: owner.User.Id)
                ?? throw new OperatorAdmissionException(409, "grant-required");
            if (request.ExpiresAt <= now || request.ExpiresAt > grant.ExpiresAt)
                throw new OperatorAdmissionException(400, "invalid-family-expiry");
            authority.ConfirmIssue(owner);
            return new OperatorFamilyAuthorization(Guid.NewGuid(), scope, family.Id, family.OperationId,
                request.Host, owner.User.Id, grant.PrincipalId, grant.Id, now, request.ExpiresAt.ToUniversalTime(), review);
        }

        OperatorFamilyAuthorization Record(OperatorAdmissionState state, OperatorFamilyAuthorization issued)
        {
            state.Controls.Add(new(scope, family.Id, owner.User.Id, issued.IssuedAt, issued, null));
            return issued;
        }
    }

    private static void ValidateScope(OperatorFamilyDefinition family, string? host)
    {
        if (family.NeedsHost != (host is not null) || host is not null && !OperatorFamilyCatalog.Identity(host))
            throw new OperatorAdmissionException(400, "invalid-family-scope");
    }

    internal OperatorFamilyControl Disable(OperatorFamilyScope scope, OperatorFamilyDefinition family,
        OperatorFamilyStopRequest request, HumanPrincipal owner)
    {
        authority.RequireOwner(owner);
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 500)
            throw new OperatorAdmissionException(400, "family-disable-reason-required");
        return journal.Update(state =>
        {
            var control = new OperatorFamilyControl(scope, family.Id, owner.User.Id, clock.GetUtcNow(), null,
                OperatorCoordinationStore.Redact(request.Reason.Trim()));
            state.Controls.Add(control);
            return control;
        });
    }
}

internal sealed class OperatorFamilyEffects(IEnumerable<IOperatorFamilyEffect> effects)
{
    private readonly Dictionary<string, IOperatorFamilyEffect> _effects =
        effects.ToDictionary(effect => effect.Family, StringComparer.Ordinal);

    internal IOperatorFamilyEffect? Find(OperatorFamilyDefinition family) =>
        family.Delegable && family.Operation.Tier == OperatorTier.T1
            ? _effects.GetValueOrDefault(family.Id) : null;
}
