using AgentStudio.Security;

namespace AgentStudio.Telemetry;

public sealed record CollectorNamespaceMappingRequest(string? Project, string? Environment);
public sealed record CollectorNamespaceMappingResponse(string Cluster, string Namespace, string Project, string Environment);
public sealed record CollectorConfigurationResponse(IReadOnlyList<string> ActiveClusters,
    IReadOnlyList<CollectorNamespaceMappingResponse> Mappings, IReadOnlyList<CollectorNamespaceCountResponse> Unmapped);
public sealed record CollectorCredentialResponse(string Cluster, string Secret, string MetricsEndpoint);

internal static class CollectorTelemetryEndpoints
{
    internal const string Path = "/api/telemetry/collectors";

    public static void MapCollectorTelemetryEndpoints(this WebApplication app)
    {
        var group = app.MapGroup(Path);
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            context.Response.Headers.CacheControl = "no-store";
            var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
            if (SecurityProfiles.IsPublicDemo(configuration))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (SecurityProfiles.IsNetworked(configuration))
            {
                var store = context.RequestServices.GetRequiredService<AccessSecurityStore>();
                if (AccessSecurityEndpoints.FindHuman(context, store) is not { } principal)
                    return Results.Unauthorized();
                if (principal.User.Role != StudioRoles.Owner)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            return await next(invocation);
        });

        group.MapGet("", (AccessSecurityStore credentials, TelemetryStore store) =>
        {
            var (active, mappings) = credentials.TelemetryCollectorConfiguration();
            return Results.Ok(new CollectorConfigurationResponse(active.Order(StringComparer.Ordinal).ToArray(),
                mappings.OrderBy(item => item.Cluster, StringComparer.Ordinal).ThenBy(item => item.Namespace, StringComparer.Ordinal)
                    .Select(item => new CollectorNamespaceMappingResponse(item.Cluster, item.Namespace, item.Project, item.Environment)).ToArray(),
                store.ReadCollectorCounts()));
        });

        group.MapPost("/{cluster}/credential", (string cluster, HttpContext context, AccessSecurityStore credentials,
            TelemetryOptions options) =>
        {
            if (!CollectorNamespaceRouting.IsLabel(cluster)) return InvalidLabel("Cluster name");
            var endpoint = options.PublicOtlpEndpoint ?? TelemetryEndpoints.RequestEndpoint(context);
            return Results.Ok(new CollectorCredentialResponse(cluster, credentials.RotateTelemetryCollector(cluster),
                endpoint.TrimEnd('/') + "/v1/metrics"));
        });

        group.MapDelete("/{cluster}/credential", (string cluster, AccessSecurityStore credentials) =>
        {
            if (!CollectorNamespaceRouting.IsLabel(cluster)) return InvalidLabel("Cluster name");
            return credentials.RevokeTelemetryCollector(cluster) ? Results.NoContent() : Results.NotFound();
        });

        group.MapPut("/{cluster}/namespaces/{namespaceName}", (string cluster, string namespaceName,
            CollectorNamespaceMappingRequest request, ITelemetryEnvironmentDirectory directory, AccessSecurityStore credentials) =>
        {
            if (InvalidMappingLabel(cluster, namespaceName) is { } invalid) return invalid;
            if (string.IsNullOrWhiteSpace(request.Project) || !TelemetryStore.IsValidEnvironmentId(request.Environment))
                return Results.BadRequest(new { message = "A project and environment ID are required." });
            var project = request.Project.Trim();
            if (directory.Environments(project)?.Contains(request.Environment!, StringComparer.Ordinal) != true)
                return Results.NotFound(new { message = "The project or environment is not declared." });
            credentials.SetTelemetryMapping(cluster, namespaceName, new(project, request.Environment!));
            return Results.NoContent();
        });

        group.MapDelete("/{cluster}/namespaces/{namespaceName}", (string cluster, string namespaceName,
            AccessSecurityStore credentials) =>
        {
            if (InvalidMappingLabel(cluster, namespaceName) is { } invalid) return invalid;
            credentials.SetTelemetryMapping(cluster, namespaceName, null);
            return Results.NoContent();
        });
    }

    private static IResult? InvalidMappingLabel(string cluster, string namespaceName)
        => !CollectorNamespaceRouting.IsLabel(cluster) ? InvalidLabel("Cluster name")
            : !CollectorNamespaceRouting.IsLabel(namespaceName) ? InvalidLabel("Namespace")
            : null;

    private static IResult InvalidLabel(string field)
        => Results.BadRequest(new { message = $"{field} must have 1 to 63 lowercase letters, digits or hyphens, and start and end with a letter or digit." });
}
