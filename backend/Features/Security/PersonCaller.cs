namespace AgentStudio.Security;

/// <summary>Tells a person from a machine that may hold the same permission.</summary>
internal static class PersonCaller
{
    /// <summary>
    /// True for a signed-in person. A service account, an API token and a Runner are none. In the local
    /// profile nobody signs in and the workstation's user is the person.
    /// </summary>
    internal static bool Is(HttpContext context, IConfiguration config) =>
        context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is null
        && context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is null
        && context.Items[AccessSecurityMiddleware.RequestAccessItem] is not RequestAccess { Subject.Kind: not IamPrincipalKind.User }
        && (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal || SecurityProfiles.IsLocal(config));
}
