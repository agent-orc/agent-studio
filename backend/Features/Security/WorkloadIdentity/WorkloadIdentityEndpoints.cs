using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Registry;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Security;

internal static class WorkloadIdentityEndpoints
{
    internal const string IssuePath = ModelProviderAuthentication.IssueRoute;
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
            WorkloadFederationTarget.Read(sp.GetRequiredService<IConfiguration>()));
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
        services.AddSingleton<HostedAppIdentity>();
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
        app.MapPost(ModelProviderAuthentication.Route + "/{provider}", ProviderAuthAsync)
            .RequirePermission(IamPermissions.RunnerService)
            .WithMetadata(new OwnAccessBoundary());
        app.MapPost(ProbePath, ProbeAsync)
            .RequirePermission(IamPermissions.RunnerService)
            .WithMetadata(new OwnAccessBoundary());
        app.MapPost(HostedAppIdentityProtocol.IssuePath, IssueApp)
            .RequirePermission(IamPermissions.RunnerService)
            .WithMetadata(new OwnAccessBoundary());
        app.MapPost(HostedAppIdentityProtocol.ResolvePath, ResolveAppAsync)
            .RequirePermission(IamPermissions.Anonymous)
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
                    var subject = issuer.Subject(target.FederatesAttempts ? WorkloadIdentityBinding.RunPrefix(project.Id)
                        : WorkloadIdentityBinding.DeployPath(project.Id, target.Environment));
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
                        probeConfigured = !target.FederatesAttempts && exchange.IsConfigured(target),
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
        WorkloadIdentityIssuer issuer, IConfiguration configuration, ProjectRegistry projects,
        IReadOnlyDictionary<string, WorkloadFederationTarget> targets, CancellationToken ct)
    {
        var (runner, request, refusal) = await ReadRequestAsync(context, security, issuer, configuration, ct);
        if (refusal is not null) return refusal;
        var target = request!.Target is { } id ? targets.GetValueOrDefault(id) : null;
        var requiresDeployBinding = target?.CredentialMode == FederatedDeployCredentials.Federated;
        var issuance = issuer.Issue(runner!, request, facts =>
            (target is not { FederatesAttempts: true }
                || IsProviderAttempt(facts) && facts.Project == target.ProjectId(projects))
            && (facts.FederationTarget is { } bound
                ? bound.Id == request.Target && bound.Audience == request.Audience
                : !requiresDeployBinding));
        return issuance.Signature is { } signed
            ? Results.Ok(new { token = signed.Token, issuance.ExpiresAt, signed.KeyId })
            : issuance.RefusalResponse();
    }

    private static async Task<IResult> ProviderAuthAsync(HttpContext context, string provider,
        AccessSecurityStore security, WorkloadIdentityIssuer issuer, WorkloadIdentityBinding binding,
        WorkloadIdentityOptions options, ProjectRegistry projects,
        IReadOnlyDictionary<string, WorkloadFederationTarget> targets, IConfiguration configuration, CancellationToken ct)
    {
        var (runner, request, refusal) = await ReadRequestAsync(context, security, issuer, configuration, ct);
        if (refusal is not null) return refusal;
        var kind = provider switch
        {
            ModelProviderAuthentication.Anthropic => WorkloadFederationKind.Anthropic,
            ModelProviderAuthentication.OpenAI => WorkloadFederationKind.OpenAI,
            _ => (WorkloadFederationKind?)null
        };
        if (kind is null) return Results.NotFound();
        var candidates = targets.Values.Where(target => target.FederatesAttempts && target.Kind == kind).ToArray();
        if (candidates.Length == 0) return Results.Ok(new ModelProviderAuthentication(ModelProviderAuthentication.Default));
        var (facts, denied) = binding.Bind(runner!, request!.Workload);
        if (facts is null || denied is not null || !IsProviderAttempt(facts))
            return Results.Json(new { error = denied ?? "workload-invalid" }, statusCode: StatusCodes.Status403Forbidden);
        var matching = candidates.Where(target => target.ProjectId(projects) == facts.Project).Take(2).ToArray();
        if (matching.Length == 0) return Results.Ok(new ModelProviderAuthentication(ModelProviderAuthentication.Default));
        if (matching is not [var selected] || options.Issuer is null
            || options.Targets.GetValueOrDefault(selected.Id)?.Count != 1
            || !TryProviderAuth(selected, options.Targets[selected.Id].Single(), out var authentication))
            return Results.Json(new { error = "provider-federation-unconfigured" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        return Results.Ok(authentication);
    }

    private static bool IsProviderAttempt(WorkloadIdentityFacts facts)
        => facts.LeaseId is not null && facts.Path.StartsWith("/run/", StringComparison.Ordinal);

    private static bool TryProviderAuth(WorkloadFederationTarget target, string audience,
        out ModelProviderAuthentication authentication)
    {
        var lifetime = target.Get("ProviderTokenLifetimeSeconds") ?? "600";
        authentication = new(ModelProviderAuthentication.Federated, target.Id, audience,
            target.Get("IssuerId"), target.Get("OrganizationId"), target.Get("RuleId"),
            target.Get("ServiceAccountId"), target.Get("WorkspaceId"),
            int.TryParse(lifetime, out var seconds) ? seconds : 0,
            target.Get("TokenEndpoint"), target.Get("ApiBaseUrl"));
        return authentication.LifetimeSeconds is >= 60 and <= 3600 && target.Kind switch
        {
            WorkloadFederationKind.Anthropic => authentication.RuleId is not null && authentication.OrganizationId is not null,
            WorkloadFederationKind.OpenAI => authentication.IssuerId is not null && authentication.ServiceAccountId is not null
                && HttpsEndpoint(authentication.TokenEndpoint) && HttpsEndpoint(authentication.ApiBaseUrl),
            _ => false
        };
    }

    private static bool HttpsEndpoint(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    private static async Task<IResult> ProbeAsync(HttpContext context, AccessSecurityStore security,
        WorkloadIdentityIssuer issuer, IConfiguration configuration, WorkloadIdentityOptions options,
        ProjectRegistry projects, IReadOnlyDictionary<string, WorkloadFederationTarget> targets,
        WorkloadProbeExchange exchange, CancellationToken ct)
    {
        var (runner, request, refusal) = await ReadRequestAsync(context, security, issuer, configuration, ct);
        if (refusal is not null) return refusal;
        if (options.Issuer is null)
            return issuer.Refuse(runner, "issuer-disabled", StatusCodes.Status503ServiceUnavailable).RefusalResponse();
        if (request!.Target is null || !targets.TryGetValue(request.Target, out var target)
            || target.FederatesAttempts || !exchange.IsConfigured(target))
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

        return security.AuthenticateRunner(Bearer(context));
    }

    private static string? Bearer(HttpContext context)
    {
        var headers = context.Request.Headers.Authorization;
        return headers.Count == 1 && AuthenticationHeaderValue.TryParse(headers[0], out var header)
            && header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            ? header.Parameter : null;
    }

    private static IResult IssueApp(HttpContext context, HostedAppIdentityRequest request,
        AccessSecurityStore security, HostedAppIdentity identity, WorkloadIdentityIssuer issuer, IConfiguration configuration)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.IsHttps)
            return issuer.Refuse(null, "https-required", StatusCodes.Status426UpgradeRequired).RefusalResponse();
        if (SecurityProfiles.IsPublicDemo(configuration))
            return issuer.Refuse(null, "issuer-disabled", StatusCodes.Status503ServiceUnavailable).RefusalResponse();
        var host = AuthenticateRunner(context, security);
        if (host is null)
            return issuer.Refuse(null, "runner-authentication-required", StatusCodes.Status401Unauthorized).RefusalResponse();
        using var recipient = RSA.Create();
        try
        {
            if (request.PublicKey is not { Length: > 0 and <= 512 }) throw new FormatException();
            var bytes = Convert.FromBase64String(request.PublicKey);
            recipient.ImportSubjectPublicKeyInfo(bytes, out var read);
            if (read != bytes.Length || recipient.KeySize != 2048) throw new FormatException();
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException)
        {
            return issuer.Refuse(host, "app-recipient-invalid", StatusCodes.Status400BadRequest).RefusalResponse();
        }

        var issuance = identity.Issue(host, request);
        if (issuance.Signature is not { } signed) return issuance.RefusalResponse();
        try { return Results.Ok(HostedAppIdentityEnvelope.Seal(recipient, signed.Token)); }
        catch (CryptographicException)
        {
            return Results.Json(new { error = "app-recipient-invalid" }, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    internal sealed record HostedAppSecretRequest(string? Name);

    private static Task<IResult> ResolveAppAsync(HttpContext context, HostedAppSecretRequest request,
        HostedAppIdentity identity, ProjectSecretBindings bindings, ISecretProvider secrets, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.IsHttps)
            return Task.FromResult(Results.Json(new { error = "https-required" }, statusCode: StatusCodes.Status426UpgradeRequired));
        try
        {
            return identity.Authenticate(Bearer(context)) is { } app
                ? SecretEndpoints.ResolveHostedAppAsync(request.Name, app.Subject, app.Job, bindings, secrets, ct)
                : Task.FromResult(Results.Json(new { error = "app-identity-denied" }, statusCode: StatusCodes.Status401Unauthorized));
        }
        catch (Exception exception) when (WorkloadIdentityUnavailableException.IsExpected(exception))
        {
            return Task.FromResult(Results.Json(new { error = "issuer-unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable));
        }
    }

    internal static bool RequiresHttps(HttpContext context, IConfiguration configuration)
        => SecurityProfiles.IsNetworked(configuration) && !context.Request.IsHttps;
}
