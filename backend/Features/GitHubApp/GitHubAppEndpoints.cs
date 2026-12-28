using AgentStudio.Secrets;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentStudio.GitHubApp;

/// <summary>
/// The monolith's GitHub App routes. With a standalone Task Server the same paths
/// are proxied there, so the settings page calls one surface in every profile.
/// </summary>
public static class GitHubAppEndpoints
{
    private const string LocalOperator = "local-operator";

    public static void MapGitHubAppEndpoints(this WebApplication app)
    {
        // The public demo has no repositories to reach and no owner to connect them.
        if (SecurityProfiles.IsPublicDemo(app.Configuration)) return;
        var group = app.MapGroup("/api/v1/management/github-app").RequireStudioRole(StudioRoles.Owner);

        group.MapGet("", (bool? refresh, HttpContext context, GitHubAppBroker broker, CancellationToken ct)
            => Run(context, async () => Results.Ok(await broker.StatusAsync(refresh == true, ct))));

        // AGT-5514: the repositories a new project can choose. Owner only, like registering one.
        group.MapGet("/repositories", (HttpContext context, GitHubAppBroker broker, CancellationToken ct)
            => Run(context, async () => Results.Ok(await broker.ListReachableRepositoriesAsync(ct))));

        group.MapPost("/registration", (StartGitHubAppRegistrationRequest request, HttpContext context, GitHubAppBroker broker,
            CancellationToken ct) => Run(context, async () => Results.Ok(await broker.StartRegistrationAsync(request, ct))));

        group.MapPost("/flow", (AdvanceGitHubAppFlowRequest request, HttpContext context, GitHubAppBroker broker,
            CancellationToken ct) => Run(context, async () => Results.Ok(await broker.AdvanceAsync(request, Actor(context), ct))));

        group.MapPost("/installation", (StartGitHubAppStepRequest request, HttpContext context, GitHubAppBroker broker,
            CancellationToken ct) => Run(context, async () => Results.Ok(await broker.StartInstallationAsync(request, ct))));

        group.MapPost("/authorization", (StartGitHubAppStepRequest request, HttpContext context, GitHubAppBroker broker,
            CancellationToken ct) => Run(context, async () => Results.Ok(await broker.StartAuthorizationAsync(request, ct))));

        group.MapPut("/credentials", (ConnectExistingGitHubAppRequest request, HttpContext context, GitHubAppBroker broker,
            CancellationToken ct) => Run(context, async () => Results.Ok(await broker.ConnectExistingAsync(request, Actor(context), ct))));

        group.MapDelete("", (HttpContext context, GitHubAppBroker broker, CancellationToken ct) => Run(context, async () =>
        {
            await broker.DisconnectAsync(Actor(context), ct);
            return Results.NoContent();
        }));

        app.MapPost("/api/v1/runners/{runnerId}/repository-credentials", (string runnerId, RepositoryCredentialsRequest request,
            HttpContext context, GitHubAppBroker broker, GitHubAppHostKeys hostKeys, AccessSecurityStore security,
            IConfiguration configuration, AgentStudio.Registry.ProjectRegistry projects, IGitHubAppVault vault, CancellationToken ct) => Run(context, async () =>
        {
            var access = RepositoryAccess.Normalize(request.Access);
            if (access is null)
                return Error(StatusCodes.Status400BadRequest, "invalid-access", "Access must be 'read' or 'write'.");
            // Fail closed in every profile, as for secret values: the local API has
            // no sign-in, so only a host key or a service credential gets a token.
            RunnerPrincipal? runner = null;
            string? granted;
            if (SecurityProfiles.IsLocal(configuration))
            {
                granted = hostKeys.Granted(runnerId, ReadBearer(context));
                if (granted is null)
                    return Results.Json(new
                    {
                        error = RepositoryCredentialErrors.HostKeyRequired,
                        message = "A repository host key is required.",
                        appConnected = await vault.LoadConnectionAsync(ct) is not null,
                    }, statusCode: StatusCodes.Status401Unauthorized);
            }
            else
            {
                runner = BoundRunner(context, security);
                if (runner is null || !string.Equals(runner.RunnerId, runnerId, StringComparison.Ordinal))
                    return Error(StatusCodes.Status401Unauthorized, "runner-authentication-required", "This runner's service credential is required.");
                granted = RunnerScopes.RepositoryAccess(runner.Scopes);
                if (granted is null)
                    return Error(StatusCodes.Status403Forbidden, RepositoryCredentialErrors.NoAccess, "This runner's credential has no repository access.");
            }
            if (access == RepositoryAccess.Write && granted != RepositoryAccess.Write)
                return Error(StatusCodes.Status403Forbidden,
                    runner is null ? RepositoryCredentialErrors.HostKeyWriteDenied : RepositoryCredentialErrors.WriteDenied,
                    "This host may only read repositories.");
            // SM-9: a runner credential receives tokens only for the repositories of its bound projects.
            var credentials = await broker.IssueAllAsync(access, runnerId, ct,
                admits: runner is null ? null : repository => RunnerProjectBinding.Allows(runner, repository.Project, projects));
            return credentials.Count == 0
                ? Results.NoContent()
                : Results.Ok(new RepositoryCredentialsResponse(credentials, GitHubAppBroker.HostRefreshSeconds));
        }));
    }

    private static RunnerPrincipal? BoundRunner(HttpContext context, AccessSecurityStore security)
        => context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] as RunnerPrincipal
           ?? security.AuthenticateRunner(ReadBearer(context));

    private static string? ReadBearer(HttpContext context)
        => context.Request.Headers.Authorization.FirstOrDefault() is { } header
           && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header[7..].Trim()
            : null;

    private static string Actor(HttpContext context)
        => AccessSecurityMiddleware.ActorId(context, LocalOperator);

    private static async Task<IResult> Run(HttpContext context, Func<Task<IResult>> operation)
    {
        // Every answer here can hold tokens or describes who may get one.
        context.Response.Headers.CacheControl = "no-store";
        try { return await operation(); }
        catch (GitHubAppException exception) { return Error(exception.StatusCode, exception.Code, exception.Message); }
        catch (HttpRequestException) { return Error(StatusCodes.Status502BadGateway, "github-unreachable", "GitHub could not be reached."); }
        catch (TaskCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Error(StatusCodes.Status504GatewayTimeout, "github-timeout", "GitHub did not answer in time.");
        }
        catch (SecretAccessDeniedException exception) { return Error(StatusCodes.Status403Forbidden, exception.Code, exception.Message); }
        catch (SecretKeyUnavailableException exception) { return Error(StatusCodes.Status503ServiceUnavailable, "secret-key-unavailable", exception.Message); }
        catch (SecretBackendException exception) { return Error(StatusCodes.Status503ServiceUnavailable, exception.Code, exception.Message); }
    }

    private static IResult Error(int status, string code, string message)
        => Results.Json(new { error = code, message }, statusCode: status);
}
