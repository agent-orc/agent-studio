using System.Net.Http.Headers;
using System.Text.Json;
using AgentStudio.Registry;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Security;

internal static class WorkloadIdentityEndpoints
{
    internal const string IssuePath = "/api/runner/workload-identity/token";
    internal const string ProbePath = "/api/runner/workload-identity/probe";

    // AccessSecurityMiddleware delegates these selected routes to their own
    // service authentication and audit boundary.
    private sealed class OwnAccessBoundary;

    internal static bool OwnsAccess(HttpContext context)
        => context.GetEndpoint()?.Metadata.GetMetadata<OwnAccessBoundary>() is not null;

    internal static IServiceCollection AddWorkloadIdentity(this IServiceCollection services)
    {
        services.AddSingleton(sp => WorkloadIdentityOptions.Read(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<IReadOnlyDictionary<string, WorkloadFederationTarget>>(sp =>
            sp.GetRequiredService<WorkloadIdentityOptions>().Issuer is null
                ? new Dictionary<string, WorkloadFederationTarget>()
                : WorkloadFederationTarget.Read(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<WorkloadIdentityOptions>();
            var publisher = options.PublicationDirectory is null ? null : new DirectoryWorkloadMetadataPublisher(options);
            return new FileWorkloadSigner(options, sp.GetRequiredService<IKeyEncryptionKeySource>(),
                sp.GetRequiredService<TimeProvider>(), publisher);
        });
        services.AddSingleton<IWorkloadSigner>(sp => sp.GetRequiredService<FileWorkloadSigner>());
        services.AddSingleton<WorkloadIdentityBinding>();
        services.AddSingleton<WorkloadIdentityIssuer>();
        services.AddSingleton<WorkloadProbeExchange>();
        services.AddHostedService<WorkloadKeyRotation>();
        services.AddHttpClient(WorkloadProbeExchange.ClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.MaxResponseContentBufferSize = 64 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ActivityHeadersPropagator = null
        }).RemoveAllLoggers();
        return services;
    }

    internal static void MapWorkloadIdentityEndpoints(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<WorkloadIdentityOptions>();
        _ = app.Services.GetRequiredService<IReadOnlyDictionary<string, WorkloadFederationTarget>>();
        app.MapPost(IssuePath, IssueAsync)
            .RequirePermission(IamPermissions.RunnerService)
            .WithMetadata(new OwnAccessBoundary());
        app.MapPost(ProbePath, ProbeAsync)
            .RequirePermission(IamPermissions.RunnerService)
            .WithMetadata(new OwnAccessBoundary());
        app.MapGet("/api/projects/{projectName}/workload-identity/targets", TrustSetup)
            .RequirePermission(IamPermissions.ProjectSettingsWrite);
        app.MapPost(SshDeployCredentials.IssuePath, SshDeployCertificateEndpoint.IssueAsync)
            .RequirePermission(IamPermissions.RunnerService)
            .WithMetadata(new OwnAccessBoundary());

        if (options.Issuer is null) return;
        var routes = app.MapGroup(options.PathPrefix)
            .RequirePermission(IamPermissions.Anonymous)
            .WithMetadata(new OwnAccessBoundary());

        routes.MapMethods(WorkloadIdentityOptions.DiscoverySuffix, [HttpMethods.Get, HttpMethods.Head],
            (HttpContext context) => Metadata(context, app.Configuration,
                () => Results.Json(WorkloadMetadata.Discovery(options.Issuer), WorkloadMetadata.DiscoveryJson)));

        routes.MapMethods(WorkloadIdentityOptions.JwksSuffix, [HttpMethods.Get, HttpMethods.Head],
            (HttpContext context, IWorkloadSigner signer) => Metadata(context, app.Configuration,
                () => Results.Json(WorkloadMetadata.Jwks(signer.GetPublicKeys()), WorkloadMetadata.JwksJson)));
    }

    private static IResult TrustSetup(HttpContext context, string projectName, ProjectRegistry projects,
        WorkloadIdentityOptions options, IReadOnlyDictionary<string, WorkloadFederationTarget> targets,
        WorkloadIdentityIssuer issuer, IWorkloadSigner signer, WorkloadProbeExchange exchange, IConfiguration configuration)
        => Metadata(context, configuration, () =>
        {
            var project = projects.FindByIdOrDisplayName(projectName);
            if (project is null) return Results.NotFound(new { error = "project-not-found" });
            if (options.Issuer is null) return Results.Ok(Array.Empty<object>());
            var rows = targets.Values.Where(target => target.ProjectId(projects) == project.Id)
                .SelectMany(target => options.Targets[target.Id].Order(StringComparer.Ordinal).Select(audience =>
                {
                    var subject = issuer.Subject(WorkloadIdentityBinding.DeployPath(project.Id, target.Environment));
                    return new
                    {
                        target.Id, kind = target.Details["Kind"], target.Environment, audience, issuer = options.Issuer, subject,
                        credentialMode = target.CredentialMode,
                        credentialLifetime = target.CredentialMode switch
                        {
                            FederatedDeployCredentials.Federated => "short-lived",
                            FederatedDeployCredentials.StoredSecret => "long-lived",
                            _ => null
                        },
                        probeConfigured = exchange.IsConfigured(target),
                        setup = WorkloadTrustSetup.Render(target, options.Issuer, subject, audience, signer.GetPublicKeys)
                    };
                })).ToArray();
            return Results.Ok(rows);
        });

    private static IResult Metadata(HttpContext context, IConfiguration configuration, Func<IResult> response)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RequiresHttps(context, configuration))
            return Results.Json(new { error = "https-required" }, statusCode: StatusCodes.Status426UpgradeRequired);
        try { return response(); }
        catch (Exception exception) when (WorkloadIdentityUnavailableException.IsExpected(exception))
        {
            return Results.Json(new { error = "issuer-unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> IssueAsync(HttpContext context, AccessSecurityStore security,
        WorkloadIdentityIssuer issuer, IConfiguration configuration,
        IReadOnlyDictionary<string, WorkloadFederationTarget> targets, CancellationToken ct)
    {
        var (runner, request, refusal) = await ReadRequestAsync(context, security, issuer, configuration, ct);
        if (refusal is not null) return refusal;
        var required = request!.Target is { } id && targets.TryGetValue(id, out var target)
            && target.CredentialMode == FederatedDeployCredentials.Federated;
        var issuance = issuer.Issue(runner!, request, facts => facts.FederationTarget is { } bound
            ? bound.Id == request.Target && bound.Audience == request.Audience
            : !required);
        return issuance.Signature is { } signed
            ? Results.Ok(new { token = signed.Token, issuance.ExpiresAt, signed.KeyId })
            : issuance.RefusalResponse();
    }

    private static async Task<IResult> ProbeAsync(HttpContext context, AccessSecurityStore security,
        WorkloadIdentityIssuer issuer, IConfiguration configuration, WorkloadIdentityOptions options,
        ProjectRegistry projects, IReadOnlyDictionary<string, WorkloadFederationTarget> targets,
        WorkloadProbeExchange exchange, CancellationToken ct)
    {
        var (runner, request, refusal) = await ReadRequestAsync(context, security, issuer, configuration, ct);
        if (refusal is not null) return refusal;
        if (options.Issuer is null)
            return issuer.Refuse(runner, "issuer-disabled", StatusCodes.Status503ServiceUnavailable).RefusalResponse();
        if (request!.Target is null || !targets.TryGetValue(request.Target, out var target) || !exchange.IsConfigured(target))
            return issuer.Refuse(runner, "probe-target-unconfigured", StatusCodes.Status400BadRequest).RefusalResponse();
        var project = target.ProjectId(projects);
        var expectedPath = WorkloadIdentityBinding.DeployPath(project, target.Environment);
        var issuance = issuer.Issue(runner!, request, facts => facts.Path == expectedPath);
        if (issuance.Signature is not { } signed) return issuance.RefusalResponse();

        var outcome = await exchange.ProbeAsync(target, issuance.Subject!, signed.Token, ct);
        return Results.Ok(outcome);
    }

    private static async Task<(RunnerPrincipal? Runner, WorkloadIdentityRequest? Request, IResult? Refusal)> ReadRequestAsync(
        HttpContext context, AccessSecurityStore security, WorkloadIdentityIssuer issuer,
        IConfiguration configuration, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RequiresHttps(context, configuration))
            return (null, null, issuer.Refuse(null, "https-required", StatusCodes.Status426UpgradeRequired).RefusalResponse());
        if (SecurityProfiles.IsPublicDemo(configuration))
            return (null, null, issuer.Refuse(null, "issuer-disabled", StatusCodes.Status503ServiceUnavailable).RefusalResponse());
        var runner = AuthenticateRunner(context, security);
        if (runner is null)
            return (null, null, issuer.Refuse(null, "runner-authentication-required", StatusCodes.Status401Unauthorized).RefusalResponse());
        if (!context.Request.HasJsonContentType())
            return (runner, null, issuer.Refuse(runner, "workload-invalid", StatusCodes.Status400BadRequest).RefusalResponse());

        WorkloadIdentityRequest? request;
        try { request = await context.Request.ReadFromJsonAsync<WorkloadIdentityRequest>(ct); }
        catch (JsonException)
        {
            return (runner, null, issuer.Refuse(runner, "workload-invalid", StatusCodes.Status400BadRequest).RefusalResponse());
        }

        return request is null
            ? (runner, null, issuer.Refuse(runner, "workload-invalid", StatusCodes.Status400BadRequest).RefusalResponse())
            : (runner, request, null);
    }

    internal static RunnerPrincipal? AuthenticateRunner(HttpContext context, AccessSecurityStore security)
    {
        if (StudioHostIdentity.PresentedAuthority(context) is { } authority)
            return StudioHostIdentity.Authenticate(context, security, authority);

        var headers = context.Request.Headers.Authorization;
        return headers.Count == 1 && AuthenticationHeaderValue.TryParse(headers[0], out var header)
            && header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            ? security.AuthenticateRunner(header.Parameter) : null;
    }

    internal static bool RequiresHttps(HttpContext context, IConfiguration configuration)
        => SecurityProfiles.IsNetworked(configuration) && !context.Request.IsHttps;
}
