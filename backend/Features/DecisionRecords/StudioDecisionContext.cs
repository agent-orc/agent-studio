using AgentStudio.Magazine;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Security;

namespace AgentStudio.DecisionRecords;

internal static class StudioDecisionContext
{
    internal static HumanPrincipal? Owner(HttpContext context, AccessSecurityStore security)
    {
        if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not null
            || context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess { Subject.Kind: not IamPrincipalKind.User }
            || context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal human)
            return null;
        try
        {
            security.RequireTeamMemberOwner(human);
            return human;
        }
        catch (SecurityOperationException ex) when (ex.Status == StatusCodes.Status403Forbidden)
        {
            return null;
        }
    }

    /// <summary>
    /// The actor of a Studio save (AGT-4976): a service account or API token is an operator,
    /// a signed-in human the Owner, and a local profile without a principal its Owner.
    /// </summary>
    internal static StudioChangeActor ChangeActor(HttpContext context, string? reason = null) =>
        context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal account
            ? new(StudioChangeActorKinds.Operator, account.ActorId, reason)
            : context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
                ? new(StudioChangeActorKinds.Owner, "human:" + human.User.Id, reason)
                : new(StudioChangeActorKinds.Owner, "human:local", reason);

    internal static string MemberKey(string identity)
    {
        // Manager receipts store the actor with its session, while recommendation
        // and brief-check steps store the instance ID directly.
        if (TimelineActors.IsTeamMember(identity))
            return identity[(identity.IndexOf(':') + 1)..].Split('/', 2)[0];
        return identity;
    }

    internal static object Read(StudioDecisionRecord record, HttpContext context, AccessSecurityStore security,
        ProjectRegistry projects, WorkspaceRegistry workspaces, MagazineStore magazine)
    {
        var articles = magazine.Scopes()
            .Where(scope => MagazineAccess.Resolve(context, scope.ToString(), IamPermissions.MagazineRead, projects, workspaces).Scope is not null)
            .SelectMany(scope => magazine.List(scope, includeArchived: true))
            .Where(article => article.Sources.Any(source => source.Kind == "decision"
                && source.Ref.Equals(record.Id, StringComparison.OrdinalIgnoreCase)))
            .Select(article => new { article.Scope, article.Slug, article.Title }).ToArray();
        return new
        {
            CanOverride = Owner(context, security) is not null,
            Workspace = record.Timeline[0].TeamChange?.WorkspaceId ?? record.Timeline[0].TeamHireApproval?.WorkspaceId
                ?? (record.Project is { } project ? projects.FindById(project)?.WorkspaceId : null),
            Articles = articles,
        };
    }
}
