using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

/// <summary>
/// Naming baseline (AGT-5002, Dossier naming-glossary slice <c>baseline</c>):
/// the verb, path and required scope of every route that
/// <c>TaskServerEndpoints</c> registers, including the orchestrator context
/// routes, the remote runner routes and the Studio hub, are recorded in
/// <c>Fixtures/naming-baseline/task-server-routes.json</c>. Rename cards must
/// keep them. Run with <c>NAMING_BASELINE_CAPTURE=1</c> to rewrite the fixture
/// after a deliberate contract change, and update
/// docs/naming-glossary/contract-baseline.md with it.
/// </summary>
[Trait("Category", "Guard")]
public sealed class NamingContractRouteBaselineTests
{
    private const string Owner = "TaskServerEndpoints";

    [Fact]
    public void Registered_routes_match_the_recorded_verb_path_and_scope_pairs()
    {
        using var data = new TempDirectory();
        using var factory = new StudioTestApiFactory(data.Path);
        _ = factory.Server;
        var actual = Inventory(factory.Services);

        if (Environment.GetEnvironmentVariable("NAMING_BASELINE_CAPTURE") == "1")
        {
            File.WriteAllText(SourceFixture(), JsonSerializer.Serialize(
                new SortedDictionary<string, string[]>(StringComparer.Ordinal) { [Owner] = actual },
                new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
            return;
        }

        var recorded = JsonSerializer.Deserialize<SortedDictionary<string, string[]>>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "naming-baseline", "task-server-routes.json")))!;
        var expected = Assert.Single(recorded, pair => pair.Key == Owner).Value;
        var missing = expected.Except(actual).ToList();
        var added = actual.Except(expected).ToList();
        Assert.True(missing.Count == 0 && added.Count == 0,
            $"{Owner} no longer matches the naming baseline.\n  recorded only:\n    "
            + string.Join("\n    ", missing) + "\n  registered only:\n    " + string.Join("\n    ", added));
    }

    [Fact]
    public void Baseline_covers_context_runner_and_quota_routes()
    {
        using var data = new TempDirectory();
        using var factory = new StudioTestApiFactory(data.Path);
        _ = factory.Server;
        var actual = Inventory(factory.Services);
        Assert.Contains(actual, line => line.StartsWith("GET /api/v1/orchestrator-contexts", StringComparison.Ordinal));
        Assert.Contains(actual, line => line.StartsWith("PUT /api/v1/runners/{runnerId} ", StringComparison.Ordinal));
        Assert.Contains(actual, line => line.StartsWith("POST /api/v1/runners/{runnerId}/quota/claim ", StringComparison.Ordinal));
        Assert.Contains($"HUB {TaskServerHubProtocol.StudioHubPath} -> {TaskServerScopes.EventsSubscribe}", actual);
    }

    private static string[] Inventory(IServiceProvider services)
    {
        var routes = services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Distinct()
            .ToList();
        var lines = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in routes)
        {
            if (endpoint.Metadata.GetMetadata<MethodInfo>()?.DeclaringType is not { } declaring) continue;
            while (declaring.DeclaringType is { } parent) declaring = parent;
            if (declaring.Name != Owner) continue;
            // The authentication middleware enforces the last scope metadata on the endpoint.
            var scope = endpoint.Metadata.GetOrderedMetadata<TaskServerScopeMetadata>().LastOrDefault();
            var required = scope is null ? "(none)" : string.Join("|", new[] { scope.Scope }.Concat(scope.Alternatives ?? []));
            var methods = endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IHttpMethodMetadata>()?.HttpMethods
                is { Count: > 0 } verbs ? verbs : ["ANY"];
            foreach (var method in methods)
                lines.Add($"{method} {endpoint.RoutePattern.RawText} -> {required}");
        }
        // Hubs carry no handler method; the middleware requires events:subscribe for every /hubs path.
        if (routes.Any(route => route.RoutePattern.RawText == TaskServerHubProtocol.StudioHubPath))
            lines.Add($"HUB {TaskServerHubProtocol.StudioHubPath} -> {TaskServerScopes.EventsSubscribe}");
        return lines.ToArray();
    }

    private static string SourceFixture([CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "Fixtures", "naming-baseline", "task-server-routes.json");
}
