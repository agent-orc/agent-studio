using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Route snapshot of the versioned review plane (AGT-4991, Dossier
/// backend-class-seams slice <c>v1-routes</c>). Every route that
/// <see cref="V1ReviewPlaneEndpoints.MapV1ReviewPlaneEndpoints"/> registers is
/// recorded with its verbs, pattern, authorization, execution and filter
/// metadata, and the request values its handler binds. Service parameters are
/// left out, so moving collaborators into constructor-injected handlers keeps
/// the snapshot unchanged. Run with <c>V1_REVIEW_ROUTES_CAPTURE=1</c> to
/// rewrite <c>Fixtures/v1-review-plane-routes/routes.json</c> after a
/// deliberate contract change.
/// </summary>
[Trait("Category", "Guard")]
public sealed class V1ReviewPlaneRouteSnapshotTests : IDisposable
{
    private const string CapabilitiesPattern = "/api/v1/runners/{runnerId}/capabilities";

    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "v1-review-routes-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Review_plane_routes_match_the_recorded_snapshot()
    {
        using var factory = Factory();
        var actual = Snapshot(factory.Services);

        if (Environment.GetEnvironmentVariable("V1_REVIEW_ROUTES_CAPTURE") == "1")
        {
            File.WriteAllText(SourceFixture(), JsonSerializer.Serialize(actual, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }) + "\n");
            return;
        }

        var recorded = JsonSerializer.Deserialize<SortedDictionary<string, string[]>>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "v1-review-plane-routes", "routes.json")))!;
        Assert.Equal(recorded.Keys, actual.Keys);
        foreach (var (route, lines) in recorded)
            Assert.True(lines.SequenceEqual(actual[route]),
                $"{route} no longer matches the snapshot.\n  recorded:\n    {string.Join("\n    ", lines)}"
                + $"\n  registered:\n    {string.Join("\n    ", actual[route])}");
    }

    [Fact]
    public void Capabilities_post_and_put_share_one_endpoint_and_one_handler()
    {
        using var factory = Factory();
        var endpoint = Assert.Single(Routes(factory.Services),
            route => route.RoutePattern.RawText == CapabilitiesPattern);

        Assert.Equal(["POST", "PUT"],
            endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Order(StringComparer.Ordinal));
        var handler = Assert.Single(endpoint.Metadata.GetMetadata<MethodInfo>()!.GetParameters(),
            parameter => parameter.ParameterType == typeof(ReportRunnerCapabilitiesHandler));
        Assert.NotNull(handler.GetCustomAttribute<FromServicesAttribute>());
        using var scope = factory.Services.CreateScope();
        Assert.NotSame(
            scope.ServiceProvider.GetRequiredService<ReportRunnerCapabilitiesHandler>(),
            scope.ServiceProvider.GetRequiredService<ReportRunnerCapabilitiesHandler>());
    }

    [Fact]
    public void Public_demo_execution_metadata_stays_on_the_lease_routes_only()
    {
        using var factory = Factory();
        var paths = Routes(factory.Services).ToDictionary(
            route => route.RoutePattern.RawText!,
            route => route.Metadata.GetMetadata<ExecutionRouteMetadata>()?.Path);

        Assert.Equal(ExecutionAdmissionPath.Claim, paths["/api/v1/runners/{runnerId}/review-claims"]);
        Assert.Equal(ExecutionAdmissionPath.Continue, paths["/api/v1/reviews/attempts/{attemptId}/lease/renew"]);
        Assert.Equal(ExecutionAdmissionPath.Continue, paths["/api/v1/reviews/attempts/{attemptId}/reclaim"]);
        Assert.Equal(ExecutionAdmissionPath.Review, paths["/api/v1/reviews/attempts/{attemptId}/report"]);
        Assert.Equal(ExecutionAdmissionPath.PostStep, paths["/api/v1/reviews/attempts/{attemptId}/cleanup"]);
        foreach (var support in new[]
                 {
                     "/api/v1/protocol", "/api/v1/protocol/compatibility", "/api/v1/runners/{runnerId}",
                     "/api/v1/runners/{runnerId}/checkout-read-probe", "/api/v1/runners/{runnerId}/quota/claim",
                     "/api/v1/runners/{runnerId}/quota/report", CapabilitiesPattern,
                     "/api/v1/runners/{runnerId}/capability-failures", "/api/v1/runners/{runnerId}/outbox-status",
                     "/api/v1/reviews/attempts/{attemptId}", "/api/v1/runs/{runId}/result-handoff",
                     "/api/v1/runs/{runId}/artifacts", "/api/v1/runs/{runId}/artifacts/{artifactId}/content",
                 })
            Assert.Null(paths[support]);
    }

    internal static SortedDictionary<string, string[]> Snapshot(IServiceProvider services)
    {
        var isService = services.GetRequiredService<IServiceProviderIsService>();
        var snapshot = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var endpoint in Routes(services))
        {
            var methods = RoutePermissionCatalog.Methods(endpoint).Order(StringComparer.Ordinal).ToArray();
            var lines = new List<string>
            {
                "route values: " + string.Join(", ", endpoint.RoutePattern.Parameters.Select(parameter => parameter.Name)),
                "binds: " + string.Join(", ", endpoint.Metadata.GetMetadata<MethodInfo>()!.GetParameters()
                    .Where(parameter => parameter.GetCustomAttribute<FromServicesAttribute>() is null
                                        && !isService.IsService(parameter.ParameterType))
                    .Select(parameter => $"{parameter.Name}:{parameter.ParameterType.Name}")),
                "cors preflight: " + endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.AcceptCorsPreflight,
            };
            lines.AddRange(endpoint.Metadata.OfType<IAcceptsMetadata>().Select(accepts =>
                $"accepts: {accepts.RequestType?.Name ?? "(none)"} [{string.Join(", ", accepts.ContentTypes)}] optional={accepts.IsOptional}"));
            lines.AddRange(endpoint.Metadata.OfType<IProducesResponseTypeMetadata>().Select(produces =>
                $"produces: {produces.StatusCode} {produces.Type?.Name ?? "(none)"} [{string.Join(", ", produces.ContentTypes)}]"));
            lines.AddRange(methods.Select(method =>
                $"permission {method}: {RoutePermissionCatalog.Resolve(endpoint, method)?.Permission ?? "(none)"}"));
            lines.AddRange(endpoint.Metadata.OfType<IAuthorizeData>().Select(data =>
                $"authorize: policy={data.Policy} roles={data.Roles} schemes={data.AuthenticationSchemes}"));
            if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null) lines.Add("allow anonymous");
            lines.AddRange(endpoint.Metadata
                .Where(item => item.GetType().Namespace?.StartsWith("AgentStudio", StringComparison.Ordinal) == true)
                .Select(item => "metadata: " + item)
                .Order(StringComparer.Ordinal));
            snapshot.Add($"{string.Join(",", methods)} {endpoint.RoutePattern.RawText}", lines.ToArray());
        }
        return snapshot;
    }

    private static IReadOnlyList<RouteEndpoint> Routes(IServiceProvider services)
        => services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Distinct()
            .Where(endpoint => endpoint.Metadata.GetMetadata<MethodInfo>()?.DeclaringType is { } declaring
                               && Outermost(declaring) == typeof(V1ReviewPlaneEndpoints))
            .ToList();

    private static Type Outermost(Type type)
    {
        while (type.DeclaringType is { } parent) type = parent;
        return type;
    }

    private static string SourceFixture([CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "Fixtures", "v1-review-plane-routes", "routes.json");

    private WebApplicationFactory<Program> Factory()
    {
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["Security:Profile"] = SecurityProfiles.Local,
                ["AllowedHosts"] = "*",
            }));
        });
        _ = factory.Server;
        return factory;
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspace)) Directory.Delete(_workspace, true);
    }
}
