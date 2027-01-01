namespace AgentStudio.Security;

/// <summary>
/// Decides whether a change of access gives anything its holder does not have
/// yet, with plain inputs: no state, clock or services. A change that widens
/// access needs a second factor; one that only takes access away never does,
/// so an emergency does not wait for a code. Names that cannot be matched
/// count as new.
/// </summary>
internal static class AccessWideningPolicy
{
    /// <summary>True when <paramref name="after"/> grants a permission somewhere that <paramref name="before"/> does not grant there.</summary>
    internal static bool Bindings(IamSubject subject, IReadOnlyList<RoleBinding> before, IReadOnlyList<RoleBinding> after)
        => after.Where(binding => !before.Contains(binding))
            .Any(binding => IamRoles.Find(binding.Role)?.Permissions.Any(permission =>
                PermissionEvaluator.Evaluate(permission, subject, [binding], TargetOf(binding.Scope)).Allowed
                && !PermissionEvaluator.Evaluate(permission, subject, before, TargetOf(binding.Scope)).Allowed) == true);

    /// <summary>A user's change: enabling a disabled account returns all of its access.</summary>
    internal static bool User(IamSubject subject, bool wasDisabled, bool disabled,
        IReadOnlyList<RoleBinding> before, IReadOnlyList<RoleBinding>? after)
        => (wasDisabled && !disabled) || (after is not null && Bindings(subject, before, after));

    /// <summary>New members receive every role the group carries.</summary>
    internal static bool GroupMembers(StudioGroup before, StudioGroup after, IReadOnlyList<RoleBinding> bindings)
        => after.Members.Except(before.Members, StringComparer.Ordinal).Any()
           && bindings.Any(binding => binding.PrincipalKind == IamPrincipalKind.Group && binding.PrincipalId == before.Id);

    /// <param name="before">Null for a runner from before project binding, which holds every project.</param>
    internal static bool RunnerProjects(IReadOnlyList<string>? before, IReadOnlyList<string> after)
        => before is not null && !before.Contains(RunnerProjectBinding.AllProjects, StringComparer.Ordinal)
           && after.Except(before, StringComparer.OrdinalIgnoreCase).Any();

    private static PermissionTarget TargetOf(IamScope scope)
        => scope.Kind == IamScopeKind.Workspace ? PermissionTarget.WorkspaceWide : PermissionTarget.ForProject(scope.Project, scope.Environment);
}
