using AgentStudio.Registry;

namespace AgentStudio.Security;

/// <summary>
/// Whose rights a read model applies: the caller of a request, or a person a background
/// service reads for (AGT-5446). A read model that takes a viewer gives both the same answer.
/// <see cref="Access"/> is null in the local profile, where a request without a person reads everything.
/// </summary>
internal sealed record AccessViewer(HumanPrincipal? Human, RequestAccess? Access, bool IsServiceAccount)
{
    /// <summary>The principal the access middleware put on the request.</summary>
    public static implicit operator AccessViewer(HttpContext context) => new(
        context.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal,
        context.Items[AccessSecurityMiddleware.RequestAccessItem] as RequestAccess,
        context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal);

    /// <summary>
    /// The viewer the access middleware would build for this person on
    /// <c>GET <paramref name="path"/></c>, a route whose handler checks each project. Null when
    /// the person's current role bindings refuse that request.
    /// </summary>
    public static AccessViewer? ForPerson(AccessSecurityStore security, ProjectRegistry projects,
        HumanPrincipal person, string permission, string path)
    {
        var (subject, bindings) = security.PrincipalBindings(IamPrincipalKind.User, person.User.Id);
        bool SameProject(string bound, string requested) => ProjectAccessAuthorization.SameProject(bound, requested, projects);
        var target = new PermissionTarget(ProjectRouteScope.DeferredToHandler, []);
        if (!PermissionEvaluator.Evaluate(permission, subject, bindings, target, SameProject).Allowed) return null;
        var projected = PermissionEvaluator.Project(permission, subject, bindings, target, SameProject);
        if (projected.Role == IamRoles.Contributor
            && !ContributorAccessPolicy.Allows(HttpMethods.Get, path, null, canApproveProduction: false)) return null;
        return new(person with { User = AccessSecurityMiddleware.ProjectedUser(person.User, projected, subject, bindings) },
            new RequestAccess(subject, bindings, permission, SameProject, projected.Role), IsServiceAccount: false);
    }
}
