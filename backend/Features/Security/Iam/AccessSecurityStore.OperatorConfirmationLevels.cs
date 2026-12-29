namespace AgentStudio.Security;

/// <summary>
/// The Owner's confirmation levels (Owner decision 06.12.2026, AGT-4747):
/// installation data, not code. Reading them needs <c>access.read</c>;
/// changing one needs an active Owner's Studio session and a fresh step-up,
/// so changing a level is itself <c>second-factor</c>. Every change goes to
/// the IAM audit with the level before and after.
/// </summary>
public sealed partial class AccessSecurityStore
{
    private const int MaxLevelNoteLength = 500;

    /// <summary>The level an operation of an operator token or operator session waits at now.</summary>
    public string OperatorConfirmationLevel(string operationId)
    {
        lock (_gate) return ConfirmationLevelLocked(StateLocked(), operationId);
    }

    private static string ConfirmationLevelLocked(SecurityState state, string operationId)
        => ConfirmingDevicePolicy.ProtectsOperation(operationId) && state.Users.Any(user =>
                ProtectionEnabled(state, user) && ActiveOwnerIds(state.Users, state.RoleBindings, state.Groups).Contains(user.Id))
            ? OperatorConfirmationLevels.SecondFactor
            : OperatorConfirmationLevels.Effective(operationId,
            state.OperatorConfirmationLevels.FirstOrDefault(setting => setting.Operation == operationId)?.Level);

    /// <summary>Every level-gated operation of the catalogue with its level, default, floor and last change.</summary>
    public IReadOnlyList<OperatorConfirmationLevelView> ListOperatorConfirmationLevels()
    {
        lock (_gate) return ConfirmationLevelViewsLocked(StateLocked());
    }

    private static List<OperatorConfirmationLevelView> ConfirmationLevelViewsLocked(SecurityState state)
        => OperatorOperationCatalog.Operations.Where(operation => OperatorConfirmationLevels.Applies(operation.Id))
            .Select(operation => ConfirmationLevelViewLocked(state, operation)).ToList();

    private static OperatorConfirmationLevelView ConfirmationLevelViewLocked(SecurityState state, OperatorOperation operation)
    {
        var setting = state.OperatorConfirmationLevels.FirstOrDefault(candidate => candidate.Operation == operation.Id);
        return new OperatorConfirmationLevelView(operation.Id, operation.Title, operation.Tier,
            ConfirmationLevelLocked(state, operation.Id), OperatorConfirmationLevels.Default(operation.Id),
            !OperatorConfirmationLevels.IsFixed(operation.Id), OperatorConfirmationLevels.Floor(operation.Id),
            OperatorHardRefusals.Operations.Contains(operation.Id), setting?.ChangedAt, setting?.ChangedBy);
    }

    /// <summary>
    /// Sets the level of one operation. Only an active Owner's Studio session
    /// with a fresh step-up changes it; a fixed operation, an unknown level or
    /// a level below the operation's floor is refused before the step-up is
    /// spent. A request already waiting keeps its level or takes the new one,
    /// whichever is stricter, when the Owner decides it.
    /// </summary>
    public OperatorConfirmationLevelView SetOperatorConfirmationLevel(
        string operationId, SetOperatorConfirmationLevelRequest request, HumanPrincipal owner)
        => SetOperatorConfirmationLevels(new SetOperatorConfirmationLevelsRequest(
            [new OperatorConfirmationLevelChange(operationId, request.Level)], request.Note), owner, single: true)[0];

    /// <summary>
    /// Saves several levels at once (AGT-4748): the Owner's levels page asks
    /// for one second factor per save, not per row. Every change is checked
    /// before the step-up is spent; one refused change refuses the whole save,
    /// so nothing is half saved. Each change goes to the IAM audit on its own.
    /// </summary>
    public IReadOnlyList<OperatorConfirmationLevelView> SetOperatorConfirmationLevels(
        SetOperatorConfirmationLevelsRequest request, HumanPrincipal owner)
        => SetOperatorConfirmationLevels(request, owner, single: false);

    private IReadOnlyList<OperatorConfirmationLevelView> SetOperatorConfirmationLevels(
        SetOperatorConfirmationLevelsRequest request, HumanPrincipal owner, bool single)
    {
        var requested = request.Changes ?? [];
        if (requested.Count == 0 || requested.Count > OperatorOperationCatalog.Operations.Count)
            throw new SecurityOperationException(400, "invalid-confirmation-level-changes",
                "Send at least one change and at most one change per operation.");
        var changes = requested.Select(change => ValidateLevelChange(change, single)).ToList();
        var duplicate = changes.GroupBy(change => change.Operation.Id).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new SecurityOperationException(400, "duplicate-confirmation-level-change",
                $"'{duplicate.Key}' is named more than once in this save.");
        var note = request.Note?.Trim();
        if (note is { Length: > MaxLevelNoteLength })
            throw new SecurityOperationException(400, "invalid-note", $"A note has at most {MaxLevelNoteLength} characters.");
        if (string.IsNullOrEmpty(note)) note = null;
        lock (_gate)
        {
            var next = Copy(StateLocked());
            if (!ActiveOwnerIds(next.Users, next.RoleBindings, next.Groups).Contains(owner.User.Id))
                throw new SecurityOperationException(403, "owner-required", "Only an active Owner changes a confirmation level.");
            ConsumeStepUpLocked(next, owner, StepUpActions.ConfirmationLevelChange, "Verify a second factor before changing a confirmation level.",
                changes.Any(change => ConfirmingDevicePolicy.ProtectsOperation(change.Operation.Id)));
            var audits = new List<(string Operation, string Before, string Level)>();
            foreach (var (operation, level) in changes)
            {
                var before = ConfirmationLevelLocked(next, operation.Id);
                next.OperatorConfirmationLevels.RemoveAll(setting => setting.Operation == operation.Id);
                next.OperatorConfirmationLevels.Add(new OperatorConfirmationLevelSetting
                {
                    Operation = operation.Id, Level = level, ChangedAt = Now, ChangedBy = owner.User.Id, Note = note,
                });
                audits.Add((operation.Id, before, level));
            }
            SaveLocked(next);
            foreach (var (operation, before, level) in audits)
                AppendIamAudit(owner.User.Id, "operator-confirmation-level.change", "operator-operation", operation,
                    new { before, level, note }, owner.Session.Id);
            return changes.Select(change => ConfirmationLevelViewLocked(next, change.Operation)).ToList();
        }
    }

    /// <summary>One change as the save applies it; refused with the same codes the single change had.</summary>
    private static (OperatorOperation Operation, string Level) ValidateLevelChange(OperatorConfirmationLevelChange change, bool single)
    {
        var operationId = change.Operation?.Trim() ?? "";
        var operation = OperatorOperationCatalog.Find(operationId) is { } found && OperatorConfirmationLevels.Applies(found.Id)
            ? found
            // A single change names its operation in the route, so an unknown one is not found; in a save it is a bad body.
            : throw new SecurityOperationException(single ? 404 : 400, "operation-not-catalogued",
                $"'{operationId}' is not in the operator catalogue or is not asked by level.");
        var level = change.Level?.Trim().ToLowerInvariant();
        if (!OperatorConfirmationLevels.IsKnown(level))
            throw new SecurityOperationException(400, "invalid-confirmation-level",
                $"Choose {string.Join(", ", OperatorConfirmationLevels.All)}.");
        if (OperatorConfirmationLevels.IsFixed(operation.Id))
            throw new SecurityOperationException(409, "confirmation-level-fixed",
                $"The level of '{operation.Id}' is fixed at {OperatorConfirmationLevels.Default(operation.Id)}.");
        var floor = OperatorConfirmationLevels.Floor(operation.Id);
        if (OperatorConfirmationLevels.Rank(level) < OperatorConfirmationLevels.Rank(floor))
            throw new SecurityOperationException(409, "confirmation-level-below-floor",
                $"'{operation.Id}' runs only on the Owner's decision of the exact request, so its level is at least {floor}.");
        return (operation, level!);
    }

    /// <summary>
    /// The operator principal's own view (<c>GET /api/operator/access</c>):
    /// its actor, its role bindings, and the level of each operation.
    /// </summary>
    public OperatorAccessView OperatorAccess(ServiceAccountPrincipal principal)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var roles = state.RoleBindings
                .Where(binding => binding.PrincipalKind == IamPrincipalKind.ServiceAccount && binding.PrincipalId == principal.AccountId)
                .Select(binding => new OperatorAccessRole(binding.Role, binding.Scope.Kind.ToString().ToLowerInvariant(), binding.Scope.Project))
                .ToList();
            var kind = principal.Origin == ServiceAccountOrigins.ApiToken ? "api-token"
                : principal.Origin == ServiceAccountOrigins.OperatorAgent ? "operator-session" : principal.Origin ?? "service-account";
            var delegatedBy = principal.Operator?.DelegatedBy
                ?? (principal.CreatedBy is { } creator ? AgentStudio.Shared.TimelineActors.Human(creator) : null);
            return new OperatorAccessView(principal.ActorId, kind, delegatedBy, roles, ConfirmationLevelViewsLocked(state),
                OperatorConfirmationLevels.Switch);
        }
    }
}
