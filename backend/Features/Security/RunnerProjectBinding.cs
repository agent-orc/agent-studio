using AgentStudio.Registry;

namespace AgentStudio.Security;

/// <summary>
/// SM-9: the projects a runner credential may claim, read and review. A request
/// without a runner credential is decided by the rest of the access model.
/// </summary>
public static class RunnerProjectBinding
{
    public const string AllProjects = "*";

    public static RunnerPrincipal? Runner(HttpContext context)
        => context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] as RunnerPrincipal;

    public static bool Allows(RunnerPrincipal? runner, string? project, ProjectRegistry? registry = null)
        => runner is null || Allows(runner.Projects, project, registry);

    /// <summary>
    /// The same decision for an enrolled runner that sends no request right now.
    /// An identity from before project binding keeps all projects.
    /// </summary>
    public static bool Allows(RunnerServiceIdentity runner, string? project, ProjectRegistry? registry)
        => Allows(runner.Projects ?? [AllProjects], project, registry);

    public static bool Allows(HttpContext context, string? project, ProjectRegistry? registry = null)
        => Allows(Runner(context), project, registry);

    private static bool Allows(IReadOnlyList<string> bindings, string? project, ProjectRegistry? registry)
        => project is not null && bindings.Any(bound =>
            bound == AllProjects || ProjectAccessAuthorization.SameProject(bound, project, registry));
}
