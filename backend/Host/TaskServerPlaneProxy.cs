using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Host;

/// <summary>
/// Transitional same-origin proxy for the versioned Task Server plane. When a
/// standalone base URL is configured, OrchestratorApi does not map any local
/// /api/v1 owner endpoints.
/// </summary>
public static class TaskServerPlaneProxy
{
    public const string ClientName = "standalone-task-server";
    internal const string ModelCallLedgerClientName = "model-call-ledger";
    internal const string ModelRoutingVerificationClientName = "task-server-model-routing-verification";
    private const string ModelCallLedgerUrlKey = "InstallationPersonas:ModelCallLedgerUrl";

    // ForwardAsync always chooses explicitly. Requests made by backend services
    // with this named client have no option and retain their own edge identity.
    private static readonly HttpRequestOptionsKey<bool> UseEdgeCredential = new("TaskServerPlaneProxy.UseEdgeCredential");

    private static readonly HashSet<string> HopByHopHeaders = new(
        [
            "Connection",
            "Keep-Alive",
            "Proxy-Authenticate",
            "Proxy-Authorization",
            "TE",
            "Trailer",
            "Transfer-Encoding",
            "Upgrade",
        ],
        StringComparer.OrdinalIgnoreCase);

    public static bool IsConfigured(IConfiguration configuration)
        => TryGetBaseUri(configuration, out _);

    public static void AddTaskServerPlaneProxy(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        if (!TryGetBaseUri(configuration, out var baseUri))
        {
            services.AddHttpClient(ClientName);
        }
        else
        {
            AddClient(ClientName, _ => baseUri);
        }

        AddClient(ModelCallLedgerClientName, serviceProvider =>
            TryGetHttpUri(ServiceConfiguration(serviceProvider), ModelCallLedgerUrlKey, out var ledgerUri) ? ledgerUri : null);
        AddClient(ModelRoutingVerificationClientName, serviceProvider =>
                TryGetBaseUri(ServiceConfiguration(serviceProvider), out var routingPeer) ? routingPeer : null,
                TimeSpan.FromSeconds(2))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

        IConfiguration ServiceConfiguration(IServiceProvider serviceProvider) =>
            serviceProvider.GetService<IConfiguration>() ?? configuration;

        IHttpClientBuilder AddClient(string name, Func<IServiceProvider, Uri?> address, TimeSpan? timeout = null)
            => services.AddHttpClient(name, (serviceProvider, client) =>
            {
                client.BaseAddress = address(serviceProvider);
                client.Timeout = timeout ?? TimeSpan.FromSeconds(100);
                client.DefaultRequestHeaders.Add(
                    TaskServerProtocol.HeaderName,
                    TaskServerProtocol.Current.ToString());
                client.DefaultRequestHeaders.Add(
                    TaskServerProtocol.ClientVersionHeaderName,
                    typeof(TaskServerPlaneProxy).Assembly.GetName().Version?.ToString(3)
                    ?? "unknown");
            }).AddHttpMessageHandler(serviceProvider => new ReloadingProxyCredentialHandler(ServiceConfiguration(serviceProvider)));
    }

    internal static string? ModelCallLedgerClient(IConfiguration configuration) =>
        IsConfigured(configuration) ? ClientName
            : TryGetHttpUri(configuration, ModelCallLedgerUrlKey, out _) ? ModelCallLedgerClientName : null;

    internal static void MapModelCallLedgerProxy(this WebApplication app)
    {
        if (ModelCallLedgerClient(app.Configuration) is not { } clientName) return;
        app.MapGet("/api/v1/projects/{project}/model-calls/{segment}",
                (HttpContext context) => ForwardAsync(context, clientName))
            .WithMetadata(TaskServerPlaneProxyEndpoint.Instance)
            .RequirePermission(IamPermissions.ProjectRead);
    }

    public static bool MapTaskServerPlaneProxy(this WebApplication app)
    {
        if (!IsConfigured(app.Configuration)) return false;

        app.MapModelCallLedgerProxy();

        if (SecurityProfiles.IsPublicDemo(app.Configuration))
        {
            app.MapMethods(
                "/api/v1/{**path}",
                ["GET", "HEAD", "OPTIONS"],
                ForwardAsync)
                .WithMetadata(TaskServerPlaneProxyEndpoint.Instance)
                .RequirePermissions(IamPermissions.WorkspaceRead, IamPermissions.WorkspaceOperate);
            var unsafeProxy = app.MapMethods(
                "/api/v1/{**path}",
                ["POST", "PUT", "PATCH", "DELETE"],
                ForwardAsync)
                .WithMetadata(TaskServerPlaneProxyEndpoint.Instance)
                .RequirePermissions(IamPermissions.WorkspaceRead, IamPermissions.WorkspaceOperate);
            unsafeProxy.Add(endpoint =>
            {
                endpoint.Metadata.Add(new ExecutionRouteMetadata(ExecutionAdmissionPath.PostStep));
                endpoint.Metadata.Add(new PublicDemoExecutionExpectationMetadata(
                    ExecutionAdmissionPath.PostStep,
                    ExecutionAdmissionPolicy.ExecutionDisabledCode));
            });
            return true;
        }

        app.MapMethods(
            "/api/v1/{**path}",
            ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"],
            ForwardAsync)
            .WithMetadata(TaskServerPlaneProxyEndpoint.Instance)
            .RequirePermissions(IamPermissions.WorkspaceRead, IamPermissions.WorkspaceOperate);
        return true;
    }

    internal static bool TryGetBaseUri(
        IConfiguration configuration,
        out Uri? baseUri) => TryGetHttpUri(configuration, "TaskServer:BaseUrl", out baseUri);

    private static bool TryGetHttpUri(IConfiguration configuration, string key, out Uri? baseUri)
    {
        var configured = configuration[key]?.Trim();
        if (string.IsNullOrEmpty(configured))
        {
            baseUri = null;
            return false;
        }
        if (!Uri.TryCreate(configured, UriKind.Absolute, out var parsed)
            || parsed.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException(
                $"{key} must be an absolute HTTP or HTTPS URL when set.");
        }
        baseUri = new Uri(parsed.ToString().TrimEnd('/') + "/", UriKind.Absolute);
        return true;
    }

    private static Task ForwardAsync(HttpContext context) => ForwardAsync(context, ClientName);

    internal static async Task<bool?> VerifyModelRoutingServiceAsync(HttpContext context, string bearer)
    {
        var clients = context.RequestServices.GetRequiredService<IHttpClientFactory>();
        using var client = clients.CreateClient(ModelRoutingVerificationClientName);
        if (client.BaseAddress is null) return false;
        try
        {
            using var response = await client.PostAsJsonAsync(ModelRouteAuthorityPaths.VerifyService,
                new ModelRouteServiceProof(ModelRouteAuthorityCredential.Digest(bearer)), context.RequestAborted);
            return response.StatusCode switch
            {
                HttpStatusCode.NoContent => true,
                HttpStatusCode.Forbidden => false,
                _ => null,
            };
        }
        catch (Exception error) when (!context.RequestAborted.IsCancellationRequested
            && error is HttpRequestException or OperationCanceledException or IOException
                or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task ForwardAsync(HttpContext context, string clientName)
    {
        if (context.Request.Path.Value?.TrimEnd('/').Equals(ModelRouteAuthorityPaths.VerifyService,
                StringComparison.OrdinalIgnoreCase) == true)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // Case requests must pass the project and reviewer checks on the Studio case routes.
        if (context.Request.Path.StartsWithSegments(AgentStudio.TaskServer.OperatorCaseEndpoints.TaskServerPrefix, out var casePath)
            && casePath.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) is [_, var segment, ..]
            && Uri.UnescapeDataString(segment).Equals(AgentStudio.TaskServer.OperatorCaseEndpoints.Segment, StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
        var actingRole = ActingRole(context, configuration);
        // A bearer is always forwarded as its own principal, even alongside a
        // browser cookie. Only a completed local authorization may use the edge.
        var useEdgeCredential = !context.Request.Headers.ContainsKey("Authorization")
            && (SecurityProfiles.IsNetworked(configuration)
                ? context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal
                    && context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess
                : SecurityProfiles.IsLocal(configuration) && actingRole is not null);
        var client = context.RequestServices
            .GetRequiredService<IHttpClientFactory>()
            .CreateClient(clientName);
        var target = context.Request.Path + context.Request.QueryString;
        using var request = new HttpRequestMessage(
            new HttpMethod(context.Request.Method),
            target);
        request.Options.Set(UseEdgeCredential, useEdgeCredential);

        if (context.Request.ContentLength > 0
            || context.Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            request.Content = new StreamContent(context.Request.Body);
        }

        foreach (var (name, values) in context.Request.Headers)
        {
            // Consumer metadata must belong to the same principal as the bearer.
            // The caller path keeps its own metadata; the edge supplies its own.
            if (useEdgeCredential
                && (string.Equals(name, "X-Principal-Consumer-Id", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "X-Principal-Consumer-Proof", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (context.Request.Path.StartsWithSegments("/api/v1/management/device-logins")
                && string.Equals(name, "X-Actor-Id", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!ForwardsRequestHeader(name))
            {
                continue;
            }
            if (!request.Headers.TryAddWithoutValidation(name, values.ToArray())
                && request.Content is not null)
            {
                request.Content.Headers.TryAddWithoutValidation(name, values.ToArray());
            }
        }

        request.Headers.TryAddWithoutValidation("X-Studio-Public-Origin",
            context.Request.Scheme + "://" + context.Request.Host);

        if (useEdgeCredential && actingRole is not null)
            request.Headers.TryAddWithoutValidation(CredentialViewProtocol.ActingRoleHeader, actingRole);
        if (context.Request.Path.StartsWithSegments("/api/v1/management/device-logins"))
        {
            var actor = context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
                ? human.User.Id : DefaultClientIdentity.Id;
            request.Headers.TryAddWithoutValidation("X-Actor-Id", actor);
        }

        try
        {
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                context.RequestAborted);
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var (name, values) in response.Headers)
                if (!HopByHopHeaders.Contains(name))
                    context.Response.Headers[name] = values.ToArray();
            foreach (var (name, values) in response.Content.Headers)
                if (!HopByHopHeaders.Contains(name)
                    && !string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    context.Response.Headers[name] = values.ToArray();
            await response.Content.CopyToAsync(
                context.Response.Body,
                context.RequestAborted);
        }
        catch (HttpRequestException exception)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            await context.Response.WriteAsJsonAsync(new
            {
                code = "task-server-unavailable",
                message = $"The standalone Task Server could not be reached: {exception.Message}",
            });
        }
    }

    internal static bool ForwardsRequestHeader(string name)
        => !HopByHopHeaders.Contains(name)
           && !string.Equals(name, "X-Studio-Public-Origin", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(name, CredentialViewProtocol.ActingRoleHeader, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The Studio role this edge authenticated, forwarded so the Task Server can scope
    /// credential metadata (I8). The networked profile derives it from the principal's role
    /// bindings (<see cref="RequestAccess.TaskServerRole"/>), never the legacy summary; the local
    /// profile mirrors the loopback local-default operator of the local management routes.
    /// </summary>
    internal static string? ActingRole(HttpContext context, IConfiguration configuration)
    {
        if (SecurityProfiles.IsNetworked(configuration))
            return context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess access
                ? access.TaskServerRole()
                : null;
        if (!SecurityProfiles.IsLocal(configuration)) return null;
        var remote = context.Connection.RemoteIpAddress;
        var loopback = remote is null || System.Net.IPAddress.IsLoopback(remote);
        return loopback
               && string.Equals(context.Request.Headers["X-Client-Id"].FirstOrDefault(), DefaultClientIdentity.Id, StringComparison.Ordinal)
               && string.Equals(context.Items["ClientId"]?.ToString(), DefaultClientIdentity.Id, StringComparison.Ordinal)
            ? StudioRoles.Operator
            : null;
    }

    internal static string? ReadServiceToken(IConfiguration configuration)
    {
        var direct = configuration["TaskServer:AuthToken"]?.Trim();
        var file = configuration["TaskServer:AuthTokenFile"]?.Trim();
        if (!string.IsNullOrWhiteSpace(direct) && !string.IsNullOrWhiteSpace(file))
            throw new InvalidOperationException(
                "Configure only one of TaskServer:AuthToken or TaskServer:AuthTokenFile.");
        if (!string.IsNullOrWhiteSpace(file))
        {
            var resolved = Path.GetFullPath(file);
            if (!File.Exists(resolved))
                throw new InvalidOperationException(
                    $"TaskServer:AuthTokenFile does not exist: {resolved}");
            direct = File.ReadAllText(resolved).Trim();
        }
        return string.IsNullOrWhiteSpace(direct) ? null : direct;
    }

    private sealed class ReloadingProxyCredentialHandler(IConfiguration configuration) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Passthrough must not read edge files or acquire ambient credentials,
            // consumer metadata, or rotation proof from the trusted client.
            if (request.Options.TryGetValue(UseEdgeCredential, out var useEdgeCredential) && !useEdgeCredential)
                return base.SendAsync(request, cancellationToken);

            var fileBacked = !string.IsNullOrWhiteSpace(configuration["TaskServer:AuthTokenFile"]);
            var token = ReadServiceToken(configuration);
            if (fileBacked && token is null)
                throw new InvalidOperationException("The Task Server service credential is empty.");
            if (token is not null && (fileBacked || request.Headers.Authorization is null))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var consumerId = configuration["TaskServer:ConsumerId"]?.Trim();
            if (!string.IsNullOrWhiteSpace(consumerId) && !request.Headers.Contains("X-Principal-Consumer-Id"))
                request.Headers.TryAddWithoutValidation("X-Principal-Consumer-Id", consumerId);
            if (fileBacked)
            {
                if (PrincipalConsumerProofFile.ReadForBearerFile(configuration["TaskServer:AuthTokenFile"]!) is { } proof)
                {
                    request.Headers.Remove("X-Principal-Consumer-Id");
                    request.Headers.Remove("X-Principal-Consumer-Proof");
                    request.Headers.TryAddWithoutValidation("X-Principal-Consumer-Id", proof.ConsumerId);
                    request.Headers.TryAddWithoutValidation("X-Principal-Consumer-Proof", proof.Value);
                }
            }
            return base.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary>
/// Endpoint metadata marking a route that forwards to the standalone Task
/// Server. The networked access middleware leaves bearer authentication to the
/// upstream only when routing selected an endpoint carrying this marker.
/// </summary>
public sealed class TaskServerPlaneProxyEndpoint
{
    public static readonly TaskServerPlaneProxyEndpoint Instance = new();

    private TaskServerPlaneProxyEndpoint() { }
}
