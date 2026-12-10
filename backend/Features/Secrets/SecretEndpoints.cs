using System.Diagnostics.CodeAnalysis;
using AgentStudio.Diagnostics;
using AgentStudio.Projects;
using AgentStudio.Deploy;
using AgentStudio.Registry;

namespace AgentStudio.Secrets;

/// <summary>
/// Secret routes. People manage secrets per scope and see metadata only:
/// <c>/api/secrets/workspace</c>, <c>/api/projects/{project}/secrets</c> and
/// <c>/api/projects/{project}/environments/{environment}/secrets</c>. No human
/// route returns a value. Workloads resolve through
/// <c>POST /api/runner/secrets/resolve</c> with a service credential bound to
/// a live deploy-job or run lease.
/// </summary>
public static class SecretEndpoints
{
    public const string ResolvePath = "/api/runner/secrets/resolve";
    private const string LocalOperator = "local-operator";

    public static void MapSecretEndpoints(this WebApplication app)
    {
        app.MapGet("/api/secrets", (HttpContext context, ISecretProvider secrets, ISecretStore store,
            SecretBackendSettings backends, ScopedSecretStore routed,
            IKeyEncryptionKeySource keys, AccessSecurityStore security, IConfiguration configuration, ProjectRegistry registry,
            CancellationToken ct) => Run(async () =>
        {
            var caller = Caller.From(context, security, configuration, registry);
            var listing = await secrets.ListAsync(null, ct);
            var projectKeys = Keys(context);
            var visible = listing.Records
                .Where(record => caller.CanSee(record.ParsedScope))
                .Select(record => SecretMetadataResponse.From(record, projectKeys)).ToList();
            // An item without a readable scope claim counts as workspace-level for visibility.
            var unreadable = listing.Unreadable
                .Where(item => caller.CanSee(SecretScope.TryParse(item.Scope, out var claimed) ? claimed : SecretScope.Workspace))
                .Select(UnreadableSecretResponse.From).ToList();
            return Results.Ok(new SecretOverviewResponse(store.StoreId, keys.Describe(),
                caller.CanWrite(SecretScope.Workspace).Allowed, visible, unreadable,
                backends.All().Where(item => caller.CanSee(SecretScope.Parse(item.Scope))).ToList(),
                (await routed.HealthAsync(ct)).Where(item => caller.CanSee(SecretScope.Parse(item.Scope))).ToList()));
        }));

        app.MapPost("/api/secrets/migrate-project-keys", (HttpContext context, ProjectSecretBindings bindings,
            AccessSecurityStore security, IConfiguration configuration, ProjectRegistry registry) => Run(() =>
        {
            Caller.From(context, security, configuration, registry).RequireWrite(SecretScope.Workspace, context);
            var bindingFiles = bindings.MigrateProjectKeys(context.RequestAborted);
            var telemetryTokens = security.MigrateTelemetryProjectKeys();
            return Task.FromResult<IResult>(Results.Ok(new { bindingFiles, telemetryTokens }));
        }));

        app.MapPut("/api/secrets/backends", (SecretBackendBinding binding, HttpContext context,
            SecretBackendSettings backends, SecretAuditLog audit, TimeProvider clock,
            AccessSecurityStore security, IConfiguration configuration, ProjectRegistry registry, CancellationToken ct) => Run(async () =>
        {
            var scope = SecretScope.Parse(binding.Scope);
            // Backend URLs receive installation-held credentials. Only an actor with
            // workspace-wide write rights may change them, even for a project scope.
            var actor = Caller.From(context, security, configuration, registry).RequireWrite(SecretScope.Workspace, context);
            try
            {
                await backends.SaveAsync(binding, ct);
                audit.Append(new SecretAuditEntry
                {
                    At = clock.GetUtcNow().UtcDateTime, Action = "backend-select", Actor = actor.ToString(),
                    Scope = scope.Key, Reference = "secret://" + scope.Key + "/", Outcome = "ok"
                });
                return Results.Ok(binding);
            }
            catch (Exception ex)
            {
                audit.Append(new SecretAuditEntry
                {
                    At = clock.GetUtcNow().UtcDateTime, Action = "backend-select", Actor = actor.ToString(),
                    Scope = scope.Key, Reference = "secret://" + scope.Key + "/",
                    Outcome = ex is SecretValidationException invalid ? "failed:" + invalid.Code : "failed:error"
                });
                throw;
            }
        }));

        app.MapGet("/api/secrets/audit", (string? scope, int? limit, HttpContext context, ISecretProvider secrets,
            AccessSecurityStore security, IConfiguration configuration, ProjectRegistry registry, CancellationToken ct) => Run(async () =>
        {
            var caller = Caller.From(context, security, configuration, registry);
            var filter = string.IsNullOrWhiteSpace(scope) ? null : SecretScope.Parse(scope);
            if (filter is not null && !caller.CanSee(filter))
                throw new SecretAccessDeniedException("project-scope-denied", "This account is not a member of the project.");
            var entries = (await secrets.ReadAuditAsync(filter, limit ?? 200, ct))
                .Where(entry => SecretScope.TryParse(entry.Scope, out var entryScope) && caller.CanSee(entryScope))
                .ToList();
            return Results.Ok(new SecretAuditResponse(entries));
        }));

        MapScope(app.MapGroup("/api/secrets/workspace"), _ => SecretScope.Workspace);
        MapScope(app.MapGroup("/api/projects/{project}/secrets"),
            route => SecretScope.ForProject(Route(route, "project")));
        MapScope(app.MapGroup("/api/projects/{project}/environments/{environment}/secrets"),
            route => SecretScope.ForEnvironment(Route(route, "project"), Route(route, "environment")));

        app.MapGet("/api/projects/{project}/secret-bindings/{environment}", async (
            string project, string environment, HttpContext context, ProjectSecretBindings bindings,
            AccessSecurityStore security, IConfiguration configuration, ProjectRegistry registry, CancellationToken ct) =>
            await Run(async () =>
            {
                Caller.From(context, security, configuration, registry)
                    .RequireSee(SecretScope.ForEnvironment(project, environment));
                return Results.Ok(await bindings.CheckAsync(project, environment, ct));
            }));

        app.MapPut("/api/projects/{project}/secret-bindings/{environment}/{name}", (
            string project, string environment, string name, BindProjectSecretRequest request, HttpContext context,
            ProjectSecretBindings bindings, AccessSecurityStore security, IConfiguration configuration, ProjectRegistry registry) =>
            Run(() =>
            {
                var scope = SecretScope.ForEnvironment(project, environment);
                var caller = Caller.From(context, security, configuration, registry);
                caller.RequireWrite(scope, context, name);
                var approver = DeployApprovalAuthority.Resolve(
                    DeployApprovalAuthority.SignedInUser(context, security), project);
                var approvedBy = request.Approve && approver.IsApprover ? approver.Id : null;
                return Task.FromResult<IResult>(Results.Ok(bindings.Bind(project, environment, name,
                    request.Reference ?? string.Empty, caller.Actor.ToString(), approvedBy)));
            }));

        app.MapPost(ResolvePath, (ResolveSecretRequest request, HttpContext context, AccessSecurityStore security,
            ISecretProvider secrets, ISecretWorkloadLeases leases, SecretAuditLog audit, TimeProvider clock,
            IConfiguration configuration, CancellationToken ct) => Run(async () =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (SecurityProfiles.IsPublicDemo(configuration))
                throw new SecretAccessDeniedException("public-demo-denied", "Secrets are not available in the public demo.");
            // Fail closed in every profile: only an enrolled service credential
            // may receive a value, never a browser session.
            var runner = context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] as RunnerPrincipal
                         ?? security.AuthenticateRunner(ReadBearer(context));
            if (runner is null)
                return Results.Json(new { error = "runner-authentication-required", message = "A Runner service credential is required." },
                    statusCode: StatusCodes.Status401Unauthorized);
            var reference = SecretReference.Parse(request.Reference);
            var (workload, decision) = SecretWorkloadBinding.Bind(runner, request.Workload, leases);
            if (workload is null)
            {
                // A refused lease binding never reaches the provider; audit it here.
                audit.Append(new SecretAuditEntry
                {
                    At = clock.GetUtcNow().UtcDateTime,
                    Action = SecretAuditActions.Resolve,
                    Actor = SecretActor.Workload(runner.RunnerId).ToString(),
                    Scope = reference.Scope.Key,
                    Reference = reference.Unpinned().ToString(),
                    Version = reference.Version,
                    Purpose = SecretAccessPolicy.IsValidPurpose(request.Purpose) ? request.Purpose : null,
                    Workload = request.Workload?.Kind,
                    Outcome = "denied:" + decision.Code
                });
                throw new SecretAccessDeniedException(decision.Code, decision.Reason);
            }
            var resolved = await secrets.GetForWorkloadAsync(reference, workload, request.Purpose ?? string.Empty, ct);
            return Results.Ok(new ResolveSecretResponse(resolved.Requested.ToString(), resolved.Resolved.ToString(),
                resolved.Resolved.Version!.Value, resolved.Value));
        }));
    }

    internal static Task<IResult> ResolveHostedAppAsync(string? name, string subject, DeployJob job,
        ProjectSecretBindings bindings, ISecretProvider secrets, CancellationToken ct) => Run(async () =>
    {
        var workload = SecretWorkloadBinding.ForHostedApp(subject, job, bindings);
        if (name is null || !workload.DeclaredReferences!.TryGetValue(name, out var bound))
            return Error(StatusCodes.Status403Forbidden, "reference-not-bound", "The app has no binding for this name.");
        var resolved = await secrets.GetForWorkloadAsync(SecretReference.Parse(bound), workload, "app:runtime", ct);
        return Results.Ok(new { resolved.Value });
    });

    private static void MapScope(RouteGroupBuilder group, Func<RouteValueDictionary, SecretScope> scopeOf)
    {
        group.MapGet("", (HttpContext context, ISecretProvider secrets, AccessSecurityStore security, IConfiguration configuration,
            ProjectRegistry registry, CancellationToken ct) => Run(async () =>
        {
            var scope = scopeOf(context.Request.RouteValues);
            Caller.From(context, security, configuration, registry).RequireSee(scope);
            var keys = Keys(context);
            return Results.Ok((await RecordsInAsync(secrets, StoreScopes(context, scope), ct))
                .Select(record => SecretMetadataResponse.From(record, keys)).ToList());
        }));

        group.MapGet("/{name}", (string name, HttpContext context, ISecretProvider secrets, AccessSecurityStore security,
            IConfiguration configuration, ProjectRegistry registry, CancellationToken ct) => Run(async () =>
        {
            var scope = scopeOf(context.Request.RouteValues);
            Caller.From(context, security, configuration, registry).RequireSee(scope);
            var stored = StoreScopes(context, scope);
            var record = (await RecordsInAsync(secrets, stored, ct)).FirstOrDefault(item => item.Name == name)
                ?? throw new SecretNotFoundException(new SecretReference(stored[0], SecretReference.ValidateName(name)).ToString());
            return Results.Ok(SecretMetadataResponse.From(record, Keys(context)));
        }));

        group.MapPost("", (PutSecretRequest request, HttpContext context, ISecretProvider secrets, AccessSecurityStore security,
            IConfiguration configuration, ProjectRegistry registry, CancellationToken ct) => Run(async () =>
        {
            var scope = scopeOf(context.Request.RouteValues);
            var actor = Caller.From(context, security, configuration, registry).RequireWrite(scope, context, request.Name);
            var target = await ScopeHoldingAsync(secrets, context, scope, request.Name, ct);
            var record = await secrets.PutAsync(target, request.Name ?? string.Empty, request.Value ?? string.Empty, actor, ct);
            var response = SecretMetadataResponse.From(record, Keys(context));
            return Results.Created(context.Request.Path + "/" + Uri.EscapeDataString(record.Name), response);
        }));

        group.MapPost("/{name}/rotate", (string name, RotateSecretRequest request, HttpContext context, ISecretProvider secrets,
            AccessSecurityStore security, IConfiguration configuration, ProjectRegistry registry, CancellationToken ct) => Run(async () =>
        {
            var scope = scopeOf(context.Request.RouteValues);
            var actor = Caller.From(context, security, configuration, registry).RequireWrite(scope, context);
            var target = await ScopeHoldingAsync(secrets, context, scope, name, ct);
            return Results.Ok(SecretMetadataResponse.From(
                await secrets.RotateAsync(target, name, request.Value ?? string.Empty, actor, ct), Keys(context)));
        }));

        group.MapPost("/{name}/revoke", (string name, RevokeSecretRequest? request, HttpContext context, ISecretProvider secrets,
            AccessSecurityStore security, IConfiguration configuration, ProjectRegistry registry, CancellationToken ct) => Run(async () =>
        {
            var scope = scopeOf(context.Request.RouteValues);
            var actor = Caller.From(context, security, configuration, registry).RequireWrite(scope, context, version: request?.Version);
            var target = await ScopeHoldingAsync(secrets, context, scope, name, ct);
            return Results.Ok(SecretMetadataResponse.From(
                await secrets.RevokeAsync(target, name, request?.Version, actor, ct), Keys(context)));
        }));

        group.MapDelete("/{name}", (string name, HttpContext context, ISecretProvider secrets, AccessSecurityStore security,
            IConfiguration configuration, ProjectRegistry registry, CancellationToken ct) => Run(async () =>
        {
            var scope = scopeOf(context.Request.RouteValues);
            var actor = Caller.From(context, security, configuration, registry).RequireWrite(scope, context);
            await secrets.DeleteAsync(await ScopeHoldingAsync(secrets, context, scope, name, ct), name, actor, ct);
            return Results.NoContent();
        }));
    }

    private static SecretProjectKeys Keys(HttpContext context)
        => context.RequestServices?.GetService<SecretProjectKeys>() ?? SecretProjectKeys.Identity;

    /// <summary>
    /// Where a route's secrets are stored (AGT-3987): the project id scope
    /// first, then the scope under the current display name, which holds
    /// secrets stored before references moved to the id.
    /// </summary>
    private static IReadOnlyList<SecretScope> StoreScopes(HttpContext context, SecretScope route)
    {
        var keys = Keys(context);
        return keys.Aliases(keys.Canonical(route));
    }

    private static async Task<IReadOnlyList<SecretRecord>> RecordsInAsync(ISecretProvider secrets,
        IReadOnlyList<SecretScope> scopes, CancellationToken ct)
        => scopes.Count == 1
            ? (await secrets.ListAsync(scopes[0], ct)).Records
            : (await secrets.ListAsync(null, ct)).Records.Where(record => scopes.Contains(record.ParsedScope)).ToList();

    /// <summary>
    /// The scope a named write goes to: the one that already holds the secret,
    /// else the id scope. A backend chosen for the display-name scope keeps
    /// receiving that scope's new secrets until it is chosen for the id scope.
    /// </summary>
    private static async Task<SecretScope> ScopeHoldingAsync(ISecretProvider secrets, HttpContext context,
        SecretScope route, string? name, CancellationToken ct)
    {
        var scopes = StoreScopes(context, route);
        if (scopes.Count == 1) return scopes[0];
        var records = await RecordsInAsync(secrets, scopes, ct);
        if (scopes.FirstOrDefault(scope => records.Any(record => record.ParsedScope == scope && record.Name == name)) is { } held)
            return held;
        var backends = context.RequestServices?.GetService<SecretBackendSettings>();
        if (backends is not null && backends.For(scopes[0]) is null
            && scopes.Skip(1).FirstOrDefault(scope => backends.For(scope) is not null) is { } routed)
            return routed;
        return scopes[0];
    }

    /// <summary>
    /// Audits a write on a secret route that was refused before the provider
    /// ran: by the access middleware (role, CSRF, project membership) or by the
    /// scope rights check here. The middleware does not read the body, so a
    /// refused put names its scope only; a malformed name is never echoed.
    /// Requests that are not secret writes are ignored.
    /// </summary>
    public static void AuditRefusedWrite(HttpContext context, SecretActor actor, string code, string? name = null, int? version = null)
    {
        if (!TryParseWriteRoute(context.Request.Method, context.Request.Path.Value, out var scope, out var action, out var routeName)) return;
        if (context.RequestServices?.GetService<SecretAuditLog>() is not { } audit) return;
        var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        name = routeName ?? name;
        audit.AppendRefusal(new SecretAuditEntry
        {
            At = clock.GetUtcNow().UtcDateTime,
            Action = action,
            Actor = actor.ToString(),
            Scope = scope.Key,
            Reference = SecretReference.IsValidName(name) ? new SecretReference(scope, name!).ToString() : SecretReference.Prefix + scope.Key + "/",
            Version = version,
            Outcome = "denied:" + code
        });
    }

    /// <summary>Maps a mutating secret route to its scope, action and route name (null for a put).</summary>
    internal static bool TryParseWriteRoute(string method, string? path, [NotNullWhen(true)] out SecretScope? scope,
        [NotNullWhen(true)] out string? action, out string? name)
    {
        (scope, action, name) = (null, null, null);
        var segments = (path ?? string.Empty).Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        int rest;
        if (segments is ["api", "secrets", "workspace", ..])
            (scope, rest) = (SecretScope.Workspace, 3);
        else if (segments is ["api", "projects", var project, "secrets", ..]
                 && SecretScope.TryParse(project, out var projectScope) && projectScope.Kind == SecretScopeKind.Project)
            (scope, rest) = (projectScope, 4);
        else if (segments is ["api", "projects", var owner, "environments", var environment, "secrets", ..]
                 && SecretScope.TryParse(owner + "/" + environment, out var environmentScope))
            (scope, rest) = (environmentScope, 6);
        else return false;

        action = (method.ToUpperInvariant(), segments[rest..]) switch
        {
            ("POST", []) => SecretAuditActions.Put,
            ("POST", [_, "rotate"]) => SecretAuditActions.Rotate,
            ("POST", [_, "revoke"]) => SecretAuditActions.Revoke,
            ("DELETE", [_]) => SecretAuditActions.Delete,
            _ => null
        };
        if (action is null) return false;
        name = action == SecretAuditActions.Put ? null : segments[rest];
        return true;
    }

    private static async Task<IResult> Run(Func<Task<IResult>> operation)
    {
        try { return await operation(); }
        catch (SecretNotFoundException ex) { return Error(StatusCodes.Status404NotFound, ex.Code, ex.Message); }
        catch (SecretRevokedException ex) { return Error(StatusCodes.Status409Conflict, ex.Code, ex.Message); }
        catch (SecretAccessDeniedException ex) { return Error(StatusCodes.Status403Forbidden, ex.Code, ex.Message); }
        catch (CallerUnauthenticatedException ex) { return Error(StatusCodes.Status401Unauthorized, "authentication-required", ex.Message); }
        catch (SecretValidationException ex) { return Error(StatusCodes.Status400BadRequest, ex.Code, ex.Message); }
        catch (SecretKeyUnavailableException ex) { return Error(StatusCodes.Status503ServiceUnavailable, "secret-key-unavailable", ex.Message); }
        catch (SecretBackendException ex) { return Error(StatusCodes.Status503ServiceUnavailable, ex.Code, ex.Message); }
        catch (SecretIntegrityException) { return Error(StatusCodes.Status500InternalServerError, "secret-integrity-failed", "A stored secret failed its integrity check."); }
    }

    private static IResult Error(int status, string code, string message)
        => Results.Json(new { error = code, message }, statusCode: status);

    private static string Route(RouteValueDictionary values, string key)
        => values.TryGetValue(key, out var value) && value is string text ? Uri.UnescapeDataString(text) : string.Empty;

    private static string? ReadBearer(HttpContext context)
        => context.Request.Headers.Authorization.FirstOrDefault() is { } header
           && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header[7..].Trim()
            : null;

    /// <summary>The person behind a management request and their rights.</summary>
    private sealed class Caller
    {
        private readonly StudioUser? _user;
        private readonly ProjectRegistry _registry;
        private readonly RequestAccess? _access;
        private readonly ProjectEnvironmentService? _environments;

        private Caller(SecretActor actor, StudioUser? user, ProjectRegistry registry,
            RequestAccess? access, ProjectEnvironmentService? environments)
        {
            Actor = actor;
            _user = user;
            _registry = registry;
            _access = access;
            _environments = environments;
        }

        public SecretActor Actor { get; }
        private string Role => _user?.Role ?? StudioRoles.Owner;
        private bool Unrestricted => _user is null || ProjectAccessAuthorization.HasUnrestrictedProjectAccess(_user);

        public static Caller From(HttpContext context, AccessSecurityStore security, IConfiguration configuration, ProjectRegistry registry)
        {
            if (SecurityProfiles.IsPublicDemo(configuration))
                throw new SecretAccessDeniedException("public-demo-denied", "Secrets are not available in the public demo.");
            var access = context.Items[AccessSecurityMiddleware.RequestAccessItem] as RequestAccess;
            var environments = context.RequestServices.GetService<ProjectEnvironmentService>();
            if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal account)
                return new Caller(SecretActor.ServiceAccount(account.AccountId), null, registry, access, environments);
            var human = AccessSecurityEndpoints.FindHuman(context, security, touch: false);
            if (human is not null) return new Caller(SecretActor.Human(human.User.Username), human.User, registry, access, environments);
            if (SecurityProfiles.IsLocal(configuration)) return new Caller(SecretActor.Human(LocalOperator), null, registry, null, environments);
            throw new CallerUnauthenticatedException();
        }

        /// <summary>Access rules name projects by display name; a stored id scope is checked under it.</summary>
        private SecretScope Display(SecretScope scope)
        {
            if (scope.Kind == SecretScopeKind.Workspace) return scope;
            var name = new SecretProjectKeys(_registry).DisplayName(scope.Project!);
            return SecretScope.TryParse(scope.Kind == SecretScopeKind.Project ? name : name + "/" + scope.Environment, out var shown)
                ? shown : scope;
        }

        public bool CanSee(SecretScope scope) => CanSeeDisplayed(Display(scope));

        private bool CanSeeDisplayed(SecretScope scope)
            => _access is not null
                ? _access.Allows(IamPermissions.SecretsRead, Target(scope))
                : SecretManagementPolicy.CanSeeMetadata(scope, Unrestricted, Member);

        public void RequireSee(SecretScope scope)
        {
            if (!CanSee(scope))
                throw new SecretAccessDeniedException("project-scope-denied", "This account is not a member of the project.");
        }

        public SecretAccessDecision CanWrite(SecretScope scope) => CanWriteDisplayed(Display(scope));

        private SecretAccessDecision CanWriteDisplayed(SecretScope scope)
            => _access is not null
                ? _access.Allows(IamPermissions.SecretsWrite, Target(scope))
                    ? SecretAccessDecision.Allow
                    : SecretAccessDecision.Deny("project-scope-denied", "This account cannot write secrets in this scope.")
                : SecretManagementPolicy.CanWrite(Role, Unrestricted, scope, scope.Project is not null && Member(scope.Project));

        private PermissionTarget Target(SecretScope scope) => scope.Kind == SecretScopeKind.Workspace
            ? PermissionTarget.WorkspaceWide
            : PermissionTarget.ForProject(scope.Project, EnvironmentKey(scope));

        private string? EnvironmentKey(SecretScope scope)
        {
            if (scope.Kind != SecretScopeKind.Environment || _environments is null) return null;
            try { return IamEnvironments.ForDeclaration(_environments.Declarations(scope.Project!), scope.Environment); }
            catch (Exception exception) when (exception is System.Text.Json.JsonException or IOException
                                              or UnauthorizedAccessException or KeyNotFoundException
                                              or InvalidOperationException or FormatException)
            {
                SilentCatch.Note(exception, "SecretEndpoints: environment declaration unreadable");
                return null;
            }
        }

        /// <summary>A refused write never reaches the provider, so it is audited here.</summary>
        public SecretActor RequireWrite(SecretScope scope, HttpContext context, string? name = null, int? version = null)
        {
            var decision = CanWrite(scope);
            if (decision.Allowed) return Actor;
            AuditRefusedWrite(context, Actor, decision.Code, name, version);
            throw new SecretAccessDeniedException(decision.Code, decision.Reason);
        }

        private bool Member(string project)
            => _user is null || ProjectAccessAuthorization.Allows(_user, project, _registry);
    }

    private sealed class CallerUnauthenticatedException() : Exception("A signed-in Studio session is required.");
}
