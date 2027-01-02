using AgentStudio.TaskServer.Contracts;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;

namespace AgentStudio.Security;

/// <summary>
/// The named permission a route requires. <see cref="Environment"/> names a
/// fixed canonical environment key (<see cref="IamEnvironments"/>);
/// <see cref="EnvironmentRouteValue"/> names the route value that carries an
/// environment id, which resolves to the key of its declaration.
/// <see cref="EnvironmentBodyField"/> names a JSON request field carrying an
/// environment id when the route does not contain it.
/// </summary>
public sealed record RequiredPermissionMetadata(
    string Permission,
    string? Environment = null,
    string? EnvironmentRouteValue = null,
    bool ProjectBindingsSuffice = false,
    string? EnvironmentBodyField = null,
    bool OperatorTokenReport = false);

/// <summary>
/// One route's permission split by method: <see cref="Read"/> for GET, HEAD,
/// and OPTIONS, <see cref="Write"/> for every other method.
/// </summary>
public sealed record MethodPermissionMetadata(string Read, string Write);

public static class RoutePermissionEndpointExtensions
{
    /// <summary>Declares the route's permission explicitly; it wins over <see cref="RoutePermissionCatalog"/>.</summary>
    public static TBuilder RequirePermission<TBuilder>(
        this TBuilder builder, string permission, string? environment = null, string? environmentRouteValue = null)
        where TBuilder : IEndpointConventionBuilder
    {
        if (!IamPermissions.IsKnown(permission))
            throw new ArgumentException($"Unknown permission '{permission}'.", nameof(permission));
        return builder.WithMetadata(new RequiredPermissionMetadata(permission, environment, environmentRouteValue));
    }

    /// <summary>Declares a read and a write permission for a route that serves both.</summary>
    public static TBuilder RequirePermissions<TBuilder>(this TBuilder builder, string read, string write)
        where TBuilder : IEndpointConventionBuilder
    {
        if (!IamPermissions.IsKnown(read)) throw new ArgumentException($"Unknown permission '{read}'.", nameof(read));
        if (!IamPermissions.IsKnown(write)) throw new ArgumentException($"Unknown permission '{write}'.", nameof(write));
        return builder.WithMetadata(new MethodPermissionMetadata(read, write));
    }
}

/// <summary>
/// Route permission declarations for every mapped route. A route either
/// carries <see cref="RequiredPermissionMetadata"/> itself or matches one rule
/// of this table by HTTP method and route pattern; the first matching rule
/// wins. Read rules may cover an area, while write rules name their routes or
/// a narrow family, so a new mutation needs a deliberate declaration. The
/// route inventory test fails for any route that resolves to nothing.
/// <para>
/// Pattern syntax: a literal segment, <c>{}</c> for a route parameter
/// segment (literal prefixes such as <c>task:{}</c> stay), <c>*</c> for any
/// one segment, and a trailing <c>**</c> for any rest, empty included.
/// Methods: <c>R</c> reads (GET, HEAD, OPTIONS), <c>W</c> writes, <c>*</c>
/// any, or one HTTP method.
/// </para>
/// </summary>
public static class RoutePermissionCatalog
{
    internal const string ModelSelectionPlanPath = AgentStudio.TaskServer.Contracts.ModelRouteAuthorityPaths.Plan;
    internal const string ModelSelectionExecutionsPath = AgentStudio.TaskServer.Contracts.ModelRouteAuthorityPaths.Executions;
    internal const string ModelSelectionEventsPath = "/api/model-selection/events";

    private sealed record Rule(string Methods, string[] Segments, RequiredPermissionMetadata Permission);

    private static readonly IReadOnlyList<Rule> Rules = Build();
    private static readonly HashSet<string> CachedMethods = new(StringComparer.Ordinal)
        { "GET", "HEAD", "OPTIONS", "POST", "PUT", "PATCH", "DELETE" };
    // Endpoints can retain their request delegates and the application service
    // provider. A static dictionary with Endpoint keys retains every disposed
    // test host for the lifetime of the process.
    private sealed record CachedResolution(RequiredPermissionMetadata? Permission);
    private static readonly ConditionalWeakTable<Endpoint, ConcurrentDictionary<string, CachedResolution>> Cache = new();

    /// <summary>
    /// The endpoint's declared permission for a method. Only the standard
    /// methods are cached, so arbitrary method tokens cannot grow the cache.
    /// </summary>
    public static RequiredPermissionMetadata? Resolve(Endpoint endpoint, string method)
    {
        var normalized = method.ToUpperInvariant();
        return CachedMethods.Contains(normalized)
            ? Cache.GetValue(endpoint, static _ => new ConcurrentDictionary<string, CachedResolution>(StringComparer.Ordinal))
                .GetOrAdd(normalized, key => new CachedResolution(ResolveUncached(endpoint, key))).Permission
            : ResolveUncached(endpoint, normalized);
    }

    /// <summary>
    /// True for the endpoint routing selects when a path matches but its
    /// method does not. It executes no handler and answers 405 itself.
    /// </summary>
    public static bool IsMethodRejection(Endpoint endpoint)
        => endpoint is not RouteEndpoint
           && string.Equals(endpoint.DisplayName, "405 HTTP Method Not Supported", StringComparison.Ordinal);

    private static RequiredPermissionMetadata? ResolveUncached(Endpoint endpoint, string method)
        => endpoint.Metadata.GetMetadata<RequiredPermissionMetadata>()
           ?? (endpoint.Metadata.GetMetadata<MethodPermissionMetadata>() is { } split
               ? new RequiredPermissionMetadata(MethodMatches("R", method) ? split.Read : split.Write)
               : null)
           ?? (endpoint is RouteEndpoint route ? Resolve(method, route.RoutePattern) : null);

    public static RequiredPermissionMetadata? Resolve(string method, RoutePattern pattern)
        => Resolve(method, Normalize(pattern));

    /// <summary>Resolves a normalized pattern such as <c>/api/tasks/{}/move</c>.</summary>
    public static RequiredPermissionMetadata? Resolve(string method, string normalizedPattern)
    {
        var segments = Split(normalizedPattern);
        return Rules.FirstOrDefault(rule => MethodMatches(rule.Methods, method) && SegmentsMatch(rule.Segments, segments))
            ?.Permission;
    }

    /// <summary>The methods a route serves; a route without method metadata serves all of them.</summary>
    public static IReadOnlyList<string> Methods(Endpoint endpoint)
        => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } methods
            ? methods
            : ["GET", "POST", "PUT", "PATCH", "DELETE"];

    public static string Normalize(RoutePattern pattern)
        => "/" + string.Join('/', pattern.PathSegments.Select(segment => string.Concat(segment.Parts.Select(part => part switch
        {
            RoutePatternLiteralPart literal => literal.Content,
            RoutePatternParameterPart => "{}",
            RoutePatternSeparatorPart separator => separator.Content,
            _ => "{}",
        }))));

    private static bool MethodMatches(string rule, string method) => rule switch
    {
        "*" => true,
        "R" => HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method),
        "W" => !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method)),
        _ => string.Equals(rule, method, StringComparison.OrdinalIgnoreCase),
    };

    private static bool SegmentsMatch(string[] rule, string[] path)
    {
        for (var index = 0; index < rule.Length; index++)
        {
            if (rule[index] == "**") return true;
            if (index >= path.Length) return false;
            if (rule[index] == "*") continue;
            if (!string.Equals(rule[index], path[index], StringComparison.OrdinalIgnoreCase)) return false;
        }
        return rule.Length == path.Length;
    }

    private static string[] Split(string pattern) => pattern.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static List<Rule> Build()
    {
        var rules = new List<Rule>();
        void Add(string methods, string permission, params string[] patterns)
        {
            foreach (var pattern in patterns)
                rules.Add(new Rule(methods, Split(pattern), new RequiredPermissionMetadata(permission)));
        }
        // An unaddressed write normally needs a workspace binding. These
        // handlers check every project they touch, or touch none.
        void AddProjectChecked(string methods, string permission, params string[] patterns)
        {
            foreach (var pattern in patterns)
                rules.Add(new Rule(methods, Split(pattern), new RequiredPermissionMetadata(permission, ProjectBindingsSuffice: true)));
        }
        void Under(string methods, string permission, string prefix, params string[] suffixes)
            => Add(methods, permission, [.. suffixes.Select(suffix => prefix + "/" + suffix)]);
        void Environment(string methods, string permission, string pattern, string? environment, string? routeValue = null)
            => rules.Add(new Rule(methods, Split(pattern), new RequiredPermissionMetadata(permission, environment, routeValue)));
        void BodyEnvironment(string methods, string permission, string pattern, string field)
            => rules.Add(new Rule(methods, Split(pattern), new RequiredPermissionMetadata(permission, EnvironmentBodyField: field)));

        Add("POST", IamPermissions.MagazineRead, "/api/magazine/{}/{}/" + AgentStudio.Magazine.MagazineEndpoints.ReadStateSuffix);

        // --- Anonymous, own session, and access administration -------------
        // The move tool reads this health probe from inside the API container;
        // the endpoint itself rejects non-loopback callers before returning host facts.
        Add("GET", IamPermissions.Anonymous, "/healthz/readiness");
        Add("R", IamPermissions.Anonymous, "/.well-known/agent-studio/jwks.json");
        Add("R", IamPermissions.WorkspaceAdminister, "/api/integrations/quality-studio/connection");
        Add("W", IamPermissions.WorkspaceAdminister, "/api/integrations/quality-studio/connection", "/api/integrations/quality-studio/token",
            "/api/integrations/quality-studio/projects/{}/repository");
        AddProjectChecked("R", IamPermissions.ProjectRead, "/api/integrations/quality-studio/status",
            "/api/integrations/quality-studio/open");
        Add("*", IamPermissions.Anonymous, "/healthz/**");
        Add("R", IamPermissions.Anonymous, "/api/auth/status", "/api/auth/invite/preview", "/recovery");
        Add("POST", IamPermissions.Anonymous,
            "/api/auth/bootstrap", "/api/auth/login", "/api/auth/invite/accept", "/api/auth/runner-enroll",
            RunnerEnrollmentRequestProtocol.StartPath, RunnerEnrollmentRequestProtocol.StatusPath, RunnerEnrollmentRequestProtocol.RedeemPath,
            "/api/auth/passkeys/assertion-options", "/api/auth/operator-sign-in", "/api/auth/operator-sign-in/poll", OperatorSessionEndpoints.RenewPath);
        Add("GET", IamPermissions.Anonymous, OperatorSessionEndpoints.StatusPath);
        Add("R", IamPermissions.SelfSession, "/api/auth/session");
        Add("R", IamPermissions.SelfSession, "/api/auth/directory");
        Add("POST", IamPermissions.SelfSession, "/api/auth/logout", "/api/auth/change-password");
        Add("R", IamPermissions.SelfSession, "/api/auth/sessions", "/api/auth/confirming-devices");
        Add("W", IamPermissions.SelfSession, "/api/auth/factors/**", "/api/auth/confirming-devices", "/api/auth/confirming-devices/**");
        Add("W", IamPermissions.SelfSession, "/api/auth/sessions/**", "/api/auth/totp/**", "/api/auth/step-up");
        Add("W", IamPermissions.SelfSession, "/api/auth/passkeys/register-options", "/api/auth/passkeys/register",
            "/api/auth/passkeys/step-up-options");
        Add("R", IamPermissions.RunnerService, "/api/auth/runner");
        Add("POST", IamPermissions.RunnerService, AgentStudio.TaskServer.Contracts.RunnerCredentialRenewalProtocol.Path);
        Add("R", IamPermissions.AccessRead,
            "/api/auth/users/**", "/api/auth/runners/**", "/api/auth/runner-enrollments/**", "/api/auth/runner-enrollment-requests/**", "/api/auth/api-tokens/**",
            "/api/auth/iam/**", "/api/auth/audit/**");
        Add("W", IamPermissions.AccessManage,
            "/api/auth/users/**", "/api/auth/invitations", "/api/auth/runners/**", "/api/auth/runner-enrollments/**", "/api/auth/runner-enrollment-requests/**",
            "/api/auth/api-tokens/**", "/api/auth/iam/**", "/api/auth/audit/**");
        Add("POST", IamPermissions.AccessManage, "/api/auth/restore-notice/acknowledge");
        // First-run setup writes Git credentials and probes repositories for
        // the installation; the checklist is the Owner's.
        Add("*", IamPermissions.WorkspaceAdminister, "/api/first-run/**");

        // --- Runner and engine service routes (credential scopes decide) ----
        Add("R", IamPermissions.RunnerService, "/api/quota/admission/{}");
        // AccessSecurityMiddleware requires the dedicated Task Server bearer for planning.
        Add("GET", IamPermissions.RunnerService, ModelSelectionPlanPath);
        Add("POST", IamPermissions.RunnerService, ModelSelectionPlanPath, ModelSelectionExecutionsPath);
        Add("POST", IamPermissions.RunnerService, ModelSelectionEventsPath);
        Add("POST", IamPermissions.RunnerService, "/api/v1/runners/{}/quota/claim");
        Add("PUT", IamPermissions.RunnerService, "/api/v1/runners/{}/quota/report");
        Add("POST", IamPermissions.RunnerService, "/api/v1/runners/{}/review-package-claims");
        Add("POST", IamPermissions.RunnerService,
            "/api/v1/one-shot-jobs/claim", "/api/v1/one-shot-jobs/capacity", "/api/v1/one-shot-jobs/complete", "/api/v1/one-shot-jobs/usage");
        Add("POST", IamPermissions.WorkspaceOperate, "/api/v1/one-shot-jobs");
        Add("GET", IamPermissions.WorkspaceOperate, "/api/v1/one-shot-jobs/{}");
        Add("R", IamPermissions.RunnerService, "/api/deploy/run-targets/{}/desired-state");
        Add("POST", IamPermissions.RunnerService, "/api/deploy/run-targets/{}/observed-state");
        Add("GET", IamPermissions.RunnerService, "/api/deploy/hosts/{}/containers");
        Add("POST", IamPermissions.RunnerService, "/api/deploy/hosts/{}/observed-state");
        Add("*", IamPermissions.RunnerService,
            "/api/v1/orchestration/**", "/api/v1/runners/**", "/api/v1/gates/**", "/api/v1/runs/**",
            "/api/runner/artifacts/**", "/api/runner/lease/**", "/api/pull-gates/**", "/api/gate-artifacts/**");
        Add("R", IamPermissions.ProjectRead, "/api/v1/reviews/attempts/{}");
        Add("W", IamPermissions.RunnerService, "/api/v1/reviews/attempts/**");
        // A session reads the unfiltered history of every project; a runner sees its bound projects.
        Add("GET", IamPermissions.WorkspaceOperate, "/api/v1/failure-fingerprints");
        Add("POST", IamPermissions.RunnerService, "/api/v1/failure-fingerprints");
        // Package attempt writes are runner-host operations, like per-card review attempts.
        Add("POST", IamPermissions.RunnerService,
            "/api/v1/review-packages/attempts/{}/lease/renew",
            "/api/v1/review-packages/attempts/{}/report");
        Add("R", IamPermissions.WorkspaceRead, "/api/v1/protocol");
        Add("POST", IamPermissions.WorkspaceRead, "/api/v1/protocol/compatibility");
        Add("POST", IamPermissions.RunnerService,
            "/api/runner/claim", "/api/runner/completion", "/api/runner/events", "/api/runner/logs",
            "/api/runner/orchestrator-decisions/**", "/api/runner/team-members/claim", "/api/runner/team-members/complete",
            TeamMemberHistoryOperation.RunnerPath, TeamMemberToolUseOperation.RunnerPath,
            "/api/runner/project-chat/claim", "/api/runner/project-chat/renew",
            "/api/runner/project-chat/progress", "/api/runner/project-chat/complete", "/api/runner/model-calls/invocations", "/api/runner/replay/events",
            "/api/runner/post-merge/projects/{}/runs",
            "/api/clients/{}/runner-git-capability", "/api/deploy/jobs/**", "/api/deploy/gate-releases");
        Add("GET", IamPermissions.RunnerService, "/api/runner/post-merge/projects", "/api/runner/post-merge/projects/{}");
        Add("POST", IamPermissions.RunnerService,
            "/api/runner/post-merge/projects/{}/escalation-check",
            "/api/runner/post-merge/projects/{}/window",
            "/api/runner/post-merge/projects/{}/placement",
            "/api/runner/post-merge/projects/{}/claim",
            "/api/runner/post-merge/projects/{}/grant",
            "/api/runner/post-merge/projects/{}/close-window");
        Add("GET", IamPermissions.WorkspaceRead, "/api/develop-states");
        Under("R", IamPermissions.ProjectRead, "/api/projects/{}/test-runs",
            "checks", "checks/{}", "tests", "tests/{}/history", "findings", "checks/{}/cards");
        // AGT-5785: read-only, same role as the review report (ProjectRead).
        Under("R", IamPermissions.ProjectRead, "/api/projects/{}/impacted-tests", "cards", "cards/{}");
        Under("R", IamPermissions.ProjectRead, "/api/projects/{}/code-quality",
            "latest", "files", "coverage", "dependencies", "findings");
        Add("GET", IamPermissions.RunnerService, "/api/runner/code-quality/projects/{}/coverage");
        Add("GET", IamPermissions.RunnerService, "/api/runner/code-quality/projects/{}/next");
        Add("POST", IamPermissions.RunnerService, "/api/runner/code-quality/projects/{}/coverage");
        Add("POST", IamPermissions.RunnerService, "/api/runner/code-quality/projects/{}/measurements");
        Add("POST", IamPermissions.ProjectCardsWrite, "/api/projects/{}/test-runs/findings/{}");
        Add("GET", IamPermissions.ProjectRead, "/api/projects/{}/post-merge-runs");
        // AGT-4760: the Owner's environment-fault lift and the owner or operator run-again request.
        Add("POST", IamPermissions.ProjectRunsOperate,
            "/api/projects/{}/develop-check/lift-environment-stop", "/api/projects/{}/develop-check/fresh-run");
        Add("GET", IamPermissions.RunnerService, "/api/runner/release-candidates/{}/{}");
        Add("PUT", IamPermissions.RunnerService, "/api/runner/release-suite-verdicts");
        Add("GET", IamPermissions.RunnerService, "/api/deploy/jobs/{}/{}/artifact");
        // The proxy to a standalone Task Server declares its own split
        // (TaskServerPlaneProxy.MapTaskServerPlaneProxy).
        // The App key can reach every repository; connecting it is the Owner's.
        Add("*", IamPermissions.WorkspaceAdminister, "/api/v1/management/github-app", "/api/v1/management/github-app/**");
        Add("GET", IamPermissions.WorkspaceAdminister, "/api/v1/management/credential-inventory");
        // A device sign-in authorizes a host's provider account; a Git setup hands a host a repository credential.
        Add("*", IamPermissions.WorkspaceAdminister,
            "/api/v1/management/device-logins", "/api/v1/management/device-logins/**",
            "/api/v1/management/runner-git-setups", "/api/v1/management/runner-git-setups/**");
        Add("*", IamPermissions.WorkspaceOperate, "/api/v1/management/**");
        // Studio's browser reads installation-wide declared topology, even when
        // a project scope is requested. Runner credentials do not call it.
        Add("GET", IamPermissions.WorkspaceOperate, "/api/v1/operations/structure");
        Add("GET", IamPermissions.WorkspaceOperate, "/api/v1/operations/structure/work-placement");
        Add("GET", IamPermissions.WorkspaceOperate, "/api/v1/operations/structure/execution");
        Add("GET", IamPermissions.WorkspaceOperate, "/api/v1/operations/structure/library");
        Add("POST", IamPermissions.WorkspaceOperate, "/api/v1/operations/structure/library/refresh");

        // --- Environments and production approval --------------------------
        // Environment keys are canonical kinds (IamEnvironments): a release
        // goes to the stage environment, a promotion to production, and a
        // rollback names an environment id the middleware resolves to the
        // kind of its declaration.
        Environment("POST", IamPermissions.EnvironmentDeploy, "/api/projects/{}/environments/releases", IamEnvironments.Stage);
        Environment("POST", IamPermissions.EnvironmentDeploy, "/api/projects/{}/deploy/integration-release", IamEnvironments.Stage);
        Environment("POST", IamPermissions.EnvironmentProductionDeployApprove,
            "/api/projects/{}/environments/promotions/*", IamEnvironments.Production);
        Environment("POST", IamPermissions.EnvironmentProductionDeploy,
            "/api/projects/{}/environments/{}/rollback", null, "environmentId");
        Environment("PUT", IamPermissions.EnvironmentProductionDeployApprove, "/api/tasks/{}/release",
            IamEnvironments.Production);
        Add("POST", IamPermissions.ProjectCardsWrite, "/api/projects/{}/deploy/quick-changes",
            "/api/projects/{}/deploy/quick-changes/{}/undo");
        Add("R", IamPermissions.WorkspaceRead, "/api/deploy/matrix", "/api/deploy/cards");
        // AGT-4785: the product-state read names its project in the query and checks access to it.
        AddProjectChecked("R", IamPermissions.ProjectRead, "/api/product-state");
        Add("POST", IamPermissions.ProjectRunsOperate, "/api/projects/{}/deploy/records", "/api/projects/{}/deploy/version-summary",
            "/api/projects/{}/deploy/deployments/{}/release-checks/{}");
        const string records = AgentStudio.Deploy.DeployRecordEndpoints.Path;
        Add("GET", IamPermissions.WorkspaceOperate, records);
        foreach (var path in new[] { records, records + "/import" })
            rules.Add(new Rule("POST", Split(path), new RequiredPermissionMetadata(
                IamPermissions.WorkspaceSettingsWrite, OperatorTokenReport: true)));
        // AGT-5537: the handlers require the installation Owner. The deploy service may only ask and turn the hold on.
        const string studioVersion = AgentStudio.Deploy.StudioVersionStartEndpoints.Path;
        Add("GET", IamPermissions.WorkspaceRead, studioVersion);
        foreach (var (method, path) in new[] { ("POST", studioVersion + "/question"), ("PUT", studioVersion + "/hold"),
                     ("POST", studioVersion + "/message-content"), ("POST", studioVersion + "/messages") })
            rules.Add(new Rule(method, Split(path), new RequiredPermissionMetadata(
                IamPermissions.WorkspaceOperate, OperatorTokenReport: true)));
        Add("PUT", IamPermissions.WorkspaceAdminister, studioVersion + "/refused/{}");
        Add("DELETE", IamPermissions.WorkspaceAdminister, studioVersion + "/refused/{}");
        Add("POST", IamPermissions.WorkspaceAdminister, studioVersion + "/start");
        // Instance deploy records (AGT-3879): the report routes check their own
        // deploy reporter token; issuing or revoking one is an Owner action.
        Add("POST", IamPermissions.Anonymous, "/api/instance/deploy/runs", "/api/instance/deploy/runs/{}/finish");
        Add("PUT", IamPermissions.Anonymous, "/api/instance/deploy/runs/{}/steps/{}");
        // Quick interface changes in Master (AGT-5570): the routes check a reporter token with the scope quick.
        Add("POST", IamPermissions.Anonymous, "/api/instance/quick/claim", "/api/instance/quick/{}/report");
        Add("GET", IamPermissions.Anonymous, "/api/instance/quick/{}/site", "/api/instance/quick/{}/bundle");
        Add("*", IamPermissions.WorkspaceAdminister, "/api/instance/deploy/reporter-tokens",
            "/api/instance/deploy/reporter-tokens/{}", "/api/usage-reader-tokens", "/api/usage-reader-tokens/{}");
        Add("GET", IamPermissions.ProjectRead, "/api/projects/{}/token-usage/by-phase");
        // F4: run host reachability across projects, for the Hosts view.
        Add("GET", IamPermissions.WorkspaceOperate, "/api/deploy/run-hosts");
        Environment("POST", IamPermissions.EnvironmentProductionDeploy,
            "/api/projects/{}/environments/{}/stop", null, "environmentId");
        Environment("POST", IamPermissions.EnvironmentProductionDeploy,
            "/api/projects/{}/environments/{}/run-target-removal/confirm", null, "environmentId");
        Add("R", IamPermissions.ProjectRead,
            "/api/projects/{}/deploy/environments", "/api/projects/{}/deploy/status", "/api/projects/{}/deploy/instance",
            "/api/projects/{}/deploy/releases", "/api/projects/{}/deploy/releases/page",
            "/api/projects/{}/deploy/releases/{}",
            "/api/projects/{}/deploy/actions", "/api/projects/{}/deploy/releases/{}/actions",
            "/api/projects/{}/deploy/deployments", "/api/projects/{}/deploy/deployments/page",
            "/api/projects/{}/deploy/deployments/{}",
            "/api/projects/{}/deploy/deployments/{}/log", "/api/projects/{}/deploy/audit",
            "/api/projects/{}/deploy/release-gate", "/api/projects/{}/deploy/secret-readiness",
            "/api/projects/{}/deploy/release-pages", "/api/projects/{}/deploy/release-pages/{}",
            "/api/projects/{}/deploy/release-pages/{}/changelog", "/api/projects/{}/deploy/changelog",
            "/api/projects/{}/deploy/runbooks", "/api/projects/{}/deploy/runbooks/runs",
            "/api/projects/{}/deploy/runbooks/runs/{}", "/api/projects/{}/deploy/runbooks/runs/{}/log",
            "/api/projects/{}/deploy/release-knowledge", "/api/projects/{}/deploy/settings",
            "/api/projects/{}/deploy/quick-wishes", "/api/projects/{}/deploy/quick-changes", "/api/projects/{}/deploy/quick-changes/{}",
            "/api/projects/{}/deploy/quick-changes/missing", "/api/projects/{}/deploy/quick-changes/figure",
            "/api/projects/{}/deploy/quick-changes/{}/pictures/{}", "/api/projects/{}/deploy/beta-release");
        Add("PUT", IamPermissions.WorkspaceAdminister, "/api/projects/{}/deploy/settings", "/api/projects/{}/acceptance-rail",
            "/api/projects/{}/green-deploy-release", "/api/projects/{}/voice-conversation");
        // Release notes are product copy, written like project documentation.
        Add("PUT", IamPermissions.ProjectDocsWrite, "/api/projects/{}/deploy/releases/{}/notes/{}");
        // AGT-5140: the deploy knowledge file is project documentation in the repository.
        Add("PUT", IamPermissions.ProjectDocsWrite, "/api/projects/{}/deploy/release-knowledge");
        Environment("POST", IamPermissions.EnvironmentDeploy,
            "/api/projects/{}/deploy/environments/{}/runbooks/{}/runs", null, "environmentId");
        Environment("POST", IamPermissions.EnvironmentProductionDeployApprove,
            "/api/projects/{}/deploy/runbooks/runs/{}/approve", IamEnvironments.Production);
        Environment("POST", IamPermissions.EnvironmentProductionDeployApprove,
            "/api/projects/{}/deploy/runbooks/runs/{}/reject", IamEnvironments.Production);
        BodyEnvironment("POST", IamPermissions.EnvironmentDeploy,
            "/api/projects/{}/deploy/releases/{}/deployments", "environmentId");
        Environment("POST", IamPermissions.EnvironmentProductionDeployApprove,
            "/api/projects/{}/deploy/deployments/{}/approve", IamEnvironments.Production);
        // AGT-5572: releasing the Beta to Master is the same approval in one step.
        Environment("POST", IamPermissions.EnvironmentProductionDeployApprove,
            "/api/projects/{}/deploy/beta-release", IamEnvironments.Production);
        Environment("POST", IamPermissions.EnvironmentProductionDeployApprove,
            "/api/projects/{}/deploy/deployments/{}/reject", IamEnvironments.Production);
        Environment("POST", IamPermissions.EnvironmentProductionDeploy,
            "/api/projects/{}/deploy/deployments/{}/intervention", IamEnvironments.Production);
        Add("POST", IamPermissions.EnvironmentProductionDeploy,
            "/api/projects/{}/deploy/deployments/{}/cancel");
        Environment("POST", IamPermissions.EnvironmentProductionDeploy,
            "/api/projects/{}/deploy/environments/{}/redeploy", null, "environmentId");
        Environment("POST", IamPermissions.EnvironmentProductionDeploy,
            "/api/projects/{}/deploy/environments/{}/rollback", null, "environmentId");
        Environment("R", IamPermissions.ProjectRead,
            "/api/projects/{}/environments/{}/volumes/**", null, "environmentId");
        Environment("W", IamPermissions.EnvironmentProductionDeploy,
            "/api/projects/{}/environments/{}/volumes/**", null, "environmentId");
        // AGT-3877: the deletion route also requires a signed-in Owner in its handler.
        Environment("R", IamPermissions.ProjectRead,
            "/api/projects/{}/environments/{}/databases/**", null, "environmentId");
        Environment("W", IamPermissions.EnvironmentProductionDeploy,
            "/api/projects/{}/environments/{}/databases/**", null, "environmentId");

        // OTLP intake checks its own environment token. Studio reads require
        // project access; issuing or revoking an ingest token changes project
        // configuration and is reserved to a project administrator.
        Add("POST", IamPermissions.Anonymous,
            "/api/telemetry/otlp/v1/metrics", "/api/telemetry/otlp/v1/logs", "/api/telemetry/otlp/v1/traces");
        Add("*", IamPermissions.WorkspaceAdminister, "/api/telemetry/collectors",
            "/api/telemetry/collectors/{}/credential", "/api/telemetry/collectors/{}/namespaces/{}");
        Add("R", IamPermissions.ProjectRead, "/api/projects/{}/environments/{}/telemetry/**");
        Add("W", IamPermissions.ProjectSettingsWrite,
            "/api/projects/{}/environments/{}/telemetry/tokens",
            "/api/projects/{}/environments/{}/telemetry/tokens/{}");

        // --- Secrets: write without read; no human route returns a value ----
        // Only a Runner credential bound to a live lease resolves a value.
        Add("POST", IamPermissions.RunnerService, "/api/runner/secrets/resolve");
        Add("PUT", IamPermissions.WorkspaceAdminister, "/api/secrets/backends");
        Add("POST", IamPermissions.SecretsWrite, "/api/secrets/migrate-project-keys");
        Environment("R", IamPermissions.SecretsRead,
            "/api/projects/{}/secret-bindings/{}", null, "environment");
        Environment("PUT", IamPermissions.SecretsWrite,
            "/api/projects/{}/secret-bindings/{}/{}", null, "environment");
        Add("R", IamPermissions.SecretsRead,
            "/api/secrets", "/api/secrets/audit", "/api/secrets/workspace/**", "/api/projects/{}/secrets/**");
        Add("W", IamPermissions.SecretsWrite, "/api/secrets/workspace/**", "/api/projects/{}/secrets/**");
        Add("POST", IamPermissions.WorkspaceAdminister, "/api/workspace/gemini/test");
        Environment("R", IamPermissions.SecretsRead, "/api/projects/{}/environments/{}/secrets/**", null, "environment");
        Environment("W", IamPermissions.SecretsWrite, "/api/projects/{}/environments/{}/secrets/**", null, "environment");

        // Receipt handlers filter reads and check the receipt's project before
        // recording an intent. A scoped operator can therefore use its own
        // receipts without an installation-wide operation binding.
        Add("R", IamPermissions.ProjectRead, "/api/orchestration/decision-receipts/**");
        AddProjectChecked("POST", IamPermissions.ProjectRunsOperate,
            "/api/orchestration/decision-receipts/{}/operator-intent");

        // Operator decision stream and watcher lease (operator agent level
        // OP-2). The stream handlers filter events per readable project. The
        // lease is one per installation; holding it needs a binding that may
        // operate runs in at least one project.
        Add("R", IamPermissions.ProjectRead,
            "/api/operator/decisions", "/api/operator/decisions/stream", "/api/operator/attention", "/api/operator/attention/brief",
            "/api/operator/projects/brief", "/api/operator/servers/brief", "/api/cycle-time/run-time/daily-use",
            "/api/operator/watcher/lease",
            "/api/operator/capacity", "/api/operator/now", "/api/operator/backups", "/api/operator/push");
        // AGT-5587: one card on the phone, with the permission of the card detail; the handler checks the card's project.
        Add("R", IamPermissions.ProjectRead, "/api/operator/cards/{}/brief");
        // AGT-5446: a person who may read the attention list manages the own phones; the handler
        // refuses every principal that is not a signed-in person.
        AddProjectChecked("W", IamPermissions.ProjectRead,
            "/api/operator/push/devices/current", "/api/operator/push/devices/{}", "/api/operator/push/devices/{}/test");
        AddProjectChecked("W", IamPermissions.ProjectRunsOperate,
            "/api/operator/attention/dismiss", "/api/operator/watcher/lease", "/api/operator/watcher/lease/{}", "/api/operator/watcher/lease/{}/heartbeat");
        Add("R", IamPermissions.ProjectRead, "/api/operator/log");
        // AGT-4780: recent claim decisions per runner; the handler keeps only
        // decisions about cards of projects the caller may read.
        Add("R", IamPermissions.ProjectRead, "/api/operator/claim-decisions");
        // AGT-4781: every runner role with its load gate, threshold and model
        // acceptance. Installation-wide runner facts, like /api/clients.
        Add("R", IamPermissions.WorkspaceOperate, "/api/operator/hosts", "/api/operator/runtime-compatibility/readers");
        AddProjectChecked("POST", IamPermissions.ProjectCardsWrite, "/api/operator/log", "/api/operator/log/article");
        Under("R", IamPermissions.ProjectCardsReview, "/api/projects/{}/operator-admission/{}", "review", "state");
        Under("POST", IamPermissions.ProjectCardsWrite, "/api/projects/{}/operator-admission/{}", "preview");
        Under("POST", IamPermissions.ProjectCardsReview, "/api/projects/{}/operator-admission/{}", "rating");
        Under("POST", IamPermissions.ProjectSettingsWrite, "/api/projects/{}/operator-admission/{}", "enable", "disable");
        Under("POST", IamPermissions.ProjectRunsOperate, "/api/projects/{}/operator-recovery", "observe", "{}/withdraw");
        Under("W", IamPermissions.ProjectRunsOperate, "/api/projects/{}/operator-admission/route-change", "requests", "requests/{}/{}");
        Under("R", IamPermissions.ProjectRunsOperate, "/api/projects/{}/operator-admission/route-change", "requests/{}");
        Under("POST", IamPermissions.ProjectRunsOperate, "/api/projects/{}/operator-admission/{}", "permits/{}/apply", "permits/{}/undo");
        Under("R", IamPermissions.ProjectSettingsWrite, "/api/projects/{}/operator-admission/{}", "permits/{}/capacity-trial");
        Under("POST", IamPermissions.ProjectSettingsWrite, "/api/projects/{}/operator-admission/{}",
            "permits/{}/confirm-capacity-trial", "permits/{}/restore-capacity-trial");
        Under("R", IamPermissions.ProjectRead, "/api/projects/{}/operator-cases", "", "export", "{}");
        Under("POST", IamPermissions.ProjectCardsWrite, "/api/projects/{}/operator-cases", "", "{}/revisions", "{}/hold");
        Add("POST", IamPermissions.ProjectCardsReview, "/api/projects/{}/operator-cases/{}/reviews");
        Add("POST", IamPermissions.ProjectCardsWrite, "/api/tasks/{}/attention");

        // --- Workspace administration, settings, and operation -------------
        Add("PUT", IamPermissions.WorkspaceAdminister, "/api/workspaces/{}/usage-calendar");
        Add("PUT", IamPermissions.WorkspaceAdminister, "/api/workspaces/{}/systems/{}");
        Add("POST", IamPermissions.WorkspaceAdminister, "/api/projects/path-import");
        Add("POST", IamPermissions.WorkspaceSettingsWrite, "/api/projects");
        Add("R", IamPermissions.WorkspaceSettingsWrite, "/api/model-selection/policy/pace");
        // AGT-4746: preferring one provider for new and waiting cards is fleet operation, not an
        // installation setting; the operator sets and ends it, running cards are never re-routed.
        Add("R", IamPermissions.WorkspaceRead, "/api/model-selection/policy/provider-preference");
        // AGT-5248: everyone who reads the workspace sees the distribution mode; switching it is a setting.
        Add("R", IamPermissions.WorkspaceRead, "/api/model-selection/policy/quota-distribution");
        Add("W", IamPermissions.WorkspaceOperate, "/api/model-selection/policy/provider-preference");
        Add("POST", IamPermissions.WorkspaceOperate, "/api/quota-distribution/moves", "/api/quota-distribution/moves/{}/undo",
            "/api/quota-distribution/step-moves/{}/undo", "/api/quota-distribution/rounds/{}/undo");
        Add("R", IamPermissions.WorkspaceOperate, "/api/quota-distribution/active",
            "/api/quota-distribution/step-moves", "/api/quota-distribution/allowances", "/api/quota-distribution/rounds",
            "/api/quota-distribution/fit-outcomes");
        // AGT-5249: only the Owner answers a fit table proposal; the handler checks the Owner.
        Add("POST", IamPermissions.WorkspaceAdminister, "/api/quota-distribution/fit-proposals/{}/accept",
            "/api/quota-distribution/fit-proposals/{}/decline");
        Add("R", IamPermissions.WorkspaceSettingsWrite, "/api/cli/quota/changes/**");
        Add("POST", IamPermissions.WorkspaceSettingsWrite, "/api/cli/quota/changes/**");
        Add("W", IamPermissions.WorkspaceSettingsWrite,
            "/api/workspaces/**", "/api/watch-paths/**", "/api/tags/**", "/api/admin/**",
            "/api/cli/quota/caps", "/api/cli/quota/claude-parallel-limit", "/api/cli/quota/codex-runs-per-sign-in",
            "/api/cli/quota/fallback-preference", "/api/cli/quota/model-routes",
            "/api/cli/quota/wait-policy", "/api/cli/maintenance-model", "/api/cli/model-routing/**",
            "/api/model-selection/policy/consumers/{}",
            "/api/model-selection/policy/reserve", "/api/model-selection/policy/pace/{}/{}",
            "/api/model-selection/policy/quota-distribution",
            "/api/clients/{}/defaults", "/api/clients/{}/runner-capacity", "/api/git/branch-sweep/settings",
            "/api/orchestration/rollout/**");
        Add("POST", IamPermissions.WorkspaceRead, "/api/token-pricing/calculate", "/api/token-pricing/what-if", "/api/component-routing/resolve");
        // These reads accept host paths or authority ids rather than a project
        // address. They must not inherit project-scoped workspace.read.
        Add("R", IamPermissions.WorkspaceAdminister, "/api/filesystem-layer/**");
        Add("R", IamPermissions.WorkspaceOperate,
            "/api/attempts/tasks/{}", "/api/attempts/runs/{}", "/api/attempts/reviews/{}",
            "/api/attempts/pending-completions");
        Add("R", IamPermissions.WorkspaceOperate,
            "/api/pipeline/acceptance-rail", "/api/pipeline/integration-bounce/metrics");
        // Static CLI catalogues carry no host state. Session transcripts,
        // working memory, quota and model probes are installation-wide.
        Add("R", IamPermissions.WorkspaceRead,
            "/api/cli/types", "/api/cli/contracts", "/api/cli/model-migrations");
        Add("R", IamPermissions.WorkspaceOperate, "/api/model-selection", "/api/model-selection/effective", "/api/model-selection/drill");
        Add("R", IamPermissions.WorkspaceOperate, "/api/model-selection/active");
        Add("R", IamPermissions.WorkspaceRead, "/api/model-selection/policy");
        Add("R", IamPermissions.WorkspaceOperate, "/api/model-selection/events", "/api/model-selection/active");
        // These return configuration or cached data without reading sessions.
        Add("R", IamPermissions.WorkspaceRead,
            "/api/cli/{}/models", "/api/cli/maintenance-model", "/api/cli/{}/effective-mode",
            "/api/cli/quota", "/api/cli/quota/outlook", "/api/cli/quota/caps", "/api/cli/quota/wait-policy",
            "/api/cli/quota/claude-parallel-limit", "/api/cli/quota/codex-runs-per-sign-in", "/api/cli/quota/model-routes");
        Add("R", IamPermissions.WorkspaceOperate, "/api/cli/**");
        // These collections expose installation-wide prompts, runner identity,
        // recovery and operational records without per-project filtering.
        Add("R", IamPermissions.WorkspaceOperate,
            "/api/admin/prompts/**", "/api/admin/instructions/**", "/api/admin/config/**", "/api/admin/git-telemetry/**", "/api/clients/**",
            "/api/host/filesystems",
            "/api/watcher/**", "/api/crash-recovery/**", "/api/cause-breakers/**",
            "/api/workspace/summary", "/api/workspaces/{}/quota/**",
            "/api/workspaces/{}/projects/{}/quota", "/api/auto-review/status",
            "/api/system/execution-infrastructure", "/api/system/gate-capacity", "/api/system/gate-slots", "/api/system/readiness", "/api/system/host-recovery", "/api/agent-rules", "/api/adhoc-usage/**");
        Add("POST", IamPermissions.WorkspaceOperate, "/api/system/readiness/refresh");
        Add("PUT", IamPermissions.WorkspaceAdminister, "/api/system/gate-capacity");
        Add("W", IamPermissions.WorkspaceOperate,
            "/api/cli/quota/refresh/**", "/api/clients/**",
            "/api/crash-recovery/**", "/api/git/branch-sweep/**", "/api/git/cleanup/**", "/api/git/branch-reclaim/**",
            "/api/maintenance/**", "/api/attempts/**", "/api/cause-breakers/**", "/api/watcher/**",
            "/api/devtools/**", "/api/_internal/**", "/api/tasks/orphan-folder");
        Add("R", IamPermissions.WorkspaceRead,
            "/api/system/**", "/api/environment/**", "/api/cli/**", "/api/clients/**", "/api/watch-paths/**",
            "/api/workspaces/**", "/api/workspace/**", "/api/tags/**", "/api/search/**", "/api/usage/**",
            "/api/token-pricing/**", "/api/admin/**", "/api/agent-rules", "/api/adhoc-usage/**", "/api/diagnostics/**",
            "/api/devtools/**", "/api/orchestration/rollout/**", "/api/cause-breakers/**",
            "/api/gate-economics", "/api/gate-economics/lane-hours", "/api/develop-states", "/api/watcher/**", "/api/crash-recovery/**", "/api/git/branch-sweep/**",
            "/api/git/cleanup/**", "/api/auto-review/**", "/api/runner/status", "/api/runner/orchestrator-feed", "/api/runner/orchestrator-feed/entry",
            "/api/runner/orchestrator-chat/model-allow-list",
            "/api/runner/token-summary-aggregate/**", "/api/runner/queue-starvation", "/api/runner/auto-review-queue",
            "/api/runner/auto-review-parallelism-recommendation", "/api/runner/coding-yield-recommendation",
            "/api/runner/project-chat/**", "/api/runner/global/**", "/api/attempts/health", "/api/pipeline/**",
            "/api/parked-cards", "/api/pickup-holds", "/api/concept-docs/**");
        Add("*", IamPermissions.WorkspaceRead, "/hubs/**");

        // --- Project chat --------------------------------------------------
        Add("W", IamPermissions.ProjectChatWrite,
            "/api/runner/{}/orchestrator-chat/**", "/api/runner/project:{}/orchestrator-chat",
            "/api/runner/task:{}/{}/orchestrator-chat", "/api/runner/workbench:{}/{}/orchestrator-chat",
            "/api/runner/project:{}/orchestrator-chat/team-question",
            "/api/runner/project:{}/orchestrator-chat/turns/**", "/api/runner/task:{}/{}/orchestrator-chat/turns/**",
            "/api/runner/workbench:{}/{}/orchestrator-chat/turns/**",
            "/api/runner/project:{}/orchestrator-chat/follow-ups/**", "/api/runner/task:{}/{}/orchestrator-chat/follow-ups/**",
            "/api/runner/workbench:{}/{}/orchestrator-chat/follow-ups/**",
            "/api/runner/project:{}/orchestrator-chat/recipient", "/api/runner/task:{}/{}/orchestrator-chat/recipient",
            "/api/runner/workbench:{}/{}/orchestrator-chat/recipient",
            // CH-7: chat proposals and the /bug directive; the handler also
            // checks the permission of the board route each action runs through.
            "/api/runner/project:{}/orchestrator-chat/proposals/**", "/api/runner/task:{}/{}/orchestrator-chat/proposals/**",
            "/api/runner/workbench:{}/{}/orchestrator-chat/proposals/**",
            "/api/runner/project:{}/orchestrator-chat/actions", "/api/runner/task:{}/{}/orchestrator-chat/actions",
            "/api/runner/workbench:{}/{}/orchestrator-chat/actions",
            // AGT-5103: second opinions; the override also checks for the Owner in its handler.
            "/api/runner/project:{}/orchestrator-chat/opinions/**", "/api/runner/task:{}/{}/orchestrator-chat/opinions/**",
            "/api/runner/workbench:{}/{}/orchestrator-chat/opinions/**",
            "/api/orchestrator/**");
        // AGT-5519: reading a lookup needs the right to ask one.
        Add("*", IamPermissions.ProjectChatWrite, "/api/runner/project:{}/orchestrator-chat/lookups/**");

        // --- Cards ---------------------------------------------------------
        Add("POST", IamPermissions.ProjectRead, "/api/tasks/reference-status");
        // AGT-5865: a person who may read a finished card may ask for the short form of its brief.
        // It writes no field of the card, and a card gets one call however often it is opened.
        Add("POST", IamPermissions.ProjectRead, "/api/tasks/{}/short-brief");
        // A dry run of the completion checks; the handler checks read access to every card.
        AddProjectChecked("POST", IamPermissions.ProjectRead, "/api/tasks/acceptance-readiness");
        // Creation, reorder, and batch-move check every affected project in
        // the handler; title and prompt helpers touch no project.
        AddProjectChecked("POST", IamPermissions.ProjectCardsWrite, "/api/tasks", "/api/tasks/batch", "/api/tasks/reorder", "/api/tasks/batch-move",
            // AGT-4309: the desk batch preview checks write access to every member it reads.
            "/api/tasks/batch-move/preview",
            "/api/title/generate", "/api/prompt/enhance");
        Add("DELETE", IamPermissions.ProjectCardsWrite, "/api/tasks/{}");
        Under("W", IamPermissions.ProjectCardsWrite, "/api/tasks/{}",
            "title", "summary", "short-version", "tags", "references", "waits-on", "files/{}", "state", "dossier", "task-type", "model",
            "cli-type", "thinking-level", "route", "prompt/append", "requires-integration", "move", "move-to-top", "attachments",
            "preview-comments", "change-project", "intake", "review-priority", "decision", "decision/migrate",
            "decision/reopen", "promote-concept", "concept-dossier", "planning-closure",
            "magazine-deliverable", "magazine-deliverable/preview",
            // AGT-4782: an operator park holds a card in its lane, like a move to Backlog did.
            "park", "unpark",
            // AGT-5029: the operator mark "run alone in this project".
            "exclusive",
            // AGT-5870: whoever may accept a card may answer an objection of its review.
            "conditions/check",
            // AGT-5565: the quick mark; the handler also requires the deploy right for the target.
            "quick",
            // AGT-5422: the loss a card should reduce and its target. AGT-5598: the lesson of its check.
            "improvement", "improvement/lesson");
        Under("POST", IamPermissions.ProjectRunsOperate, "/api/tasks/{}",
            "review-observations", "review-observations/{}/later-evidence", "review-observations/{}/finding-outcomes");
        Under("W", IamPermissions.ProjectCardsWrite, "/api/projects/{}", "auto-tag/backfill", "auto-tag/backfill-jobs", "tag-maintenance/**");

        // --- Runs, pipeline, integration, and project actions --------------
        Under("W", IamPermissions.ProjectRunsOperate, "/api/tasks/{}",
            "start", "stop", "continue", "failure/continue", "review/retry", "re-evaluate", "restore-from-failed-pickup", "dispatch-rejection",
            "pipeline/**", "review-results", "integration/**", "integration-records", "commits/integration", "git/**", "code-review",
            "external-completion", "summary/**", "context-usage/refresh", "conversation/invalidate",
            "older-brief-delivery/decision", "open-in-vscode", "review-evidence/**", "preview-feedback",
            "merge", "merge/**", "content-review",
            // AGT-4727: the handlers also require owner or operator authority.
            "brief-check/run-anyway", "brief-check/skip", "brief-check/disagree");
        Under("W", IamPermissions.ProjectRunsOperate, "/api/runner/{}",
            "start", "stop", "mode", "orchestrator-log/override");
        Add("W", IamPermissions.ProjectRunsOperate,
            "/api/runner/integration-lease/**", "/api/analysis/**", "/api/drift/**", "/api/supervisor/**");
        Under("W", IamPermissions.ProjectRunsOperate, "/api/projects/{}",
            "batch-gate/close-now", "batch-gate/members/**", "queue-health/**", "operator-sweeps/**", "post-work/**",
            "pipeline-steps/**", "completed-lane/**", "delivery-claims/**", "external-verifications", "test-runs/**",
            "publish/package", "publish/website", "model-migrations/**", "security/audit", "skill-readiness/**",
            "proposals/**", "proposals", "design/**", "graph/**", "wiki/grading/**", "visual-evidence/**",
            "execution/proposal", "checkout/**", "gate-result-cache", "urls/{}/start", "urls/test", "urls/{}/process",
            // AGT-4727: one brief check model call without a card.
            "brief-check/evaluate");
        Add("POST", IamPermissions.WorkspaceOperate, "/api/projects/{}/operator-candidate-verifications");
        Add("POST", IamPermissions.ProjectRunsOperate, "/api/projects/{}/batch-gate/queue-stalls/release");
        Add("POST", IamPermissions.ProjectRunsOperate, "/api/projects/{}/cycle-time/run-time/backfill");
        Add("POST", IamPermissions.ProjectRunsOperate, "/api/projects/{}/batch-gate/infrastructure/{}/retry");
        Add("GET", IamPermissions.ProjectRead, "/api/projects/{}/pipeline-health");
        Add("POST", IamPermissions.ProjectRunsOperate, "/api/projects/{}/pipeline-health/result-pushes/{}/disposition");
        Add("GET", IamPermissions.ProjectRead, "/api/projects/{}/batch-gate/failed-tests");
        Add("GET", IamPermissions.ProjectRead, "/api/projects/{}/batch-gate/isolation-evidence");
        Add("GET", IamPermissions.ProjectRead, "/api/projects/{}/batch-gate/run-evidence");
        Add("GET", IamPermissions.ProjectRead, "/api/projects/{}/batch-gate/run-log");
        Add("GET", IamPermissions.ProjectRead, "/api/projects/{}/execution/proposal-preview");

        // --- Documents -----------------------------------------------------
        Under("W", IamPermissions.ProjectDocsWrite, "/api/projects/{}",
            "wiki/**", "workbenches/**", "security/files/**", "security/meta");

        // --- Project settings ----------------------------------------------
        // One step override at a time; the operator agent changes review step
        // models here without the rest of the project settings (OP-1).
        Add("PUT", IamPermissions.ProjectPipelineWrite, "/api/projects/{}/pipeline-step");
        // AGT-4746: the operator sets and undoes the model of several review steps at once.
        Add("POST", IamPermissions.ProjectPipelineWrite, "/api/projects/{}/step-routes", "/api/projects/{}/step-routes/{}/undo");
        // Only project settings writers may enable shadow package review.
        Add("GET", IamPermissions.WorkspaceRead, "/api/settings/standards", "/api/settings/changes");
        Add("GET", IamPermissions.ProjectRead, "/api/projects/{}/settings/effective");
        Add("POST", IamPermissions.WorkspaceRead, "/api/settings/preview");
        Add("PUT", IamPermissions.ProjectSettingsWrite, "/api/settings/standards", "/api/projects/{}/settings/own");
        Add("POST", IamPermissions.ProjectSettingsWrite, "/api/settings/changes/{}/revert");
        Add("PUT", IamPermissions.ProjectSettingsWrite, "/api/projects/{}/testing");
        Add("PUT", IamPermissions.ProjectSettingsWrite, "/api/projects/{}/review-package");
        Add("GET", IamPermissions.ProjectSettingsWrite, "/api/projects/{}/incident-webhook");
        Add("PUT", IamPermissions.ProjectSettingsWrite, "/api/projects/{}/incident-webhook");
        Add("POST", IamPermissions.ProjectSettingsWrite, "/api/projects/{}/incident-webhook/test");
        Add("W", IamPermissions.ProjectSettingsWrite, "/api/projects/{}");
        Add("PUT", IamPermissions.ProjectSettingsWrite, "/api/projects/{}/*");
        Add("DELETE", IamPermissions.ProjectSettingsWrite, "/api/projects/{}/success-measure");
        Add("PUT", IamPermissions.ProjectSettingsWrite, "/api/projects/{}/model-selection-overrides/{}");
        Under("W", IamPermissions.ProjectSettingsWrite, "/api/projects/{}",
            "areas/{}/glossary", "build-profile", "build-profile/validate", "execution/override", "test-execution",
            "publish/automation", "urls", "urls/**", "ownership-mappings/**", "pipeline-definition/**");

        // --- Project reads -------------------------------------------------
        Add("GET", IamPermissions.WorkspaceRead, "/api/projects/execution-capability");
        // AGT-5543: the members write the round for the Owner.
        Add("GET", IamPermissions.WorkspaceAdminister, "/api/projects/{}/morning-round");
        // AGT-5520: only the Owner talks to a member.
        Add("POST", IamPermissions.WorkspaceAdminister, "/api/projects/{}/morning-round/voice-session");
        // AGT-5544: only the Owner switches the round on, starts it and reads its runs.
        Add("GET", IamPermissions.WorkspaceAdminister, "/api/projects/{}/morning-round/settings",
            "/api/projects/{}/morning-round/runs", "/api/projects/{}/morning-round/skills");
        Add("PUT", IamPermissions.WorkspaceAdminister, "/api/projects/{}/morning-round/settings");
        Add("POST", IamPermissions.WorkspaceAdminister, "/api/projects/{}/morning-round/runs", "/api/projects/{}/morning-round/runs/plan");
        Add("GET", IamPermissions.WorkspaceAdminister, "/api/projects/{}/morning-round/board");
        Add("PUT", IamPermissions.WorkspaceAdminister, "/api/projects/{}/morning-round/board/{}/choice");
        Add("GET", IamPermissions.ProjectRead,
            "/api/projects/{}/review-packages",
            "/api/projects/{}/review-packages/formation",
            "/api/projects/{}/review-packages/shadow-report");
        Add("R", IamPermissions.ProjectRead,
            "/api/projects/**", "/api/tasks/**", "/api/runner/{}/**", "/api/runner/project:{}/**",
            "/api/runner/task:{}/**", "/api/runner/workbench:{}/**", "/api/runner/integration-lease/**",
            "/api/orchestrator/**", "/api/analysis/**", "/api/drift/**", "/api/bus/**", "/api/runtime/**",
            "/api/supervisor/**", "/api/git/**", "/api/audits/**",
            "/api/workbenches/**", "/api/orchestration/**");
        Add("POST", IamPermissions.ProjectRead, "/api/projects/{}/deployment/compile");
        return rules;
    }
}
