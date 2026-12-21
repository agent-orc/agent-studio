using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Naming baseline (AGT-5002, Dossier naming-glossary slice <c>baseline</c>):
/// the verb, path and authorization of every route that the endpoint classes
/// below register are recorded in <c>Fixtures/naming-baseline/backend-routes.json</c>.
/// A later rename card may move or rename these classes, but the recorded
/// pairs must stay exactly as they are. Run with
/// <c>NAMING_BASELINE_CAPTURE=1</c> to rewrite the fixture after a deliberate
/// contract change, and update docs/naming-glossary/contract-baseline.md with it.
/// </summary>
[Trait("Category", "Guard")]
public sealed class NamingContractRouteBaselineTests : IDisposable
{
    internal static readonly string[] Owners =
    [
        "ProjectDocsEndpoints",
        "DossierAuthoringEndpoints",
        "OrchestratorSessionEndpoints",
        "RunnerEndpoints",
        "WorkspaceQuotaEndpoints",
        "CliEndpoints",
    ];

    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "naming-baseline-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Registered_routes_match_the_recorded_verb_path_and_authorization_pairs()
    {
        using var factory = Factory();
        var actual = Inventory(factory.Services);

        if (Environment.GetEnvironmentVariable("NAMING_BASELINE_CAPTURE") == "1")
        {
            File.WriteAllText(SourceFixture(), JsonSerializer.Serialize(actual, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
            return;
        }

        var recorded = JsonSerializer.Deserialize<SortedDictionary<string, string[]>>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "naming-baseline", "backend-routes.json")))!;
        Assert.Equal(Owners.Order(StringComparer.Ordinal), recorded.Keys);
        foreach (var owner in Owners)
        {
            var missing = recorded[owner].Except(actual[owner]).ToList();
            var added = actual[owner].Except(recorded[owner]).ToList();
            Assert.True(missing.Count == 0 && added.Count == 0,
                $"{owner} no longer matches the naming baseline.\n  recorded only:\n    "
                + string.Join("\n    ", missing) + "\n  registered only:\n    " + string.Join("\n    ", added));
        }
    }

    [Fact]
    public void Every_baseline_owner_registers_routes_and_the_jobs_hub_keeps_its_path()
    {
        using var factory = Factory();
        var inventory = Inventory(factory.Services);
        Assert.All(Owners, owner => Assert.NotEmpty(inventory[owner]));
        Assert.Contains(Routes(factory.Services), route => route.RoutePattern.RawText == "/hubs/jobs");
    }

    internal static SortedDictionary<string, string[]> Inventory(IServiceProvider services)
    {
        var byOwner = Owners.ToDictionary(owner => owner, _ => new SortedSet<string>(StringComparer.Ordinal));
        foreach (var endpoint in Routes(services))
        {
            if (endpoint.Metadata.GetMetadata<MethodInfo>()?.DeclaringType is not { } declaring) continue;
            if (!byOwner.TryGetValue(Outermost(declaring).Name, out var lines)) continue;
            var role = endpoint.Metadata.GetMetadata<StudioRoleRequirement>()?.MinimumRole;
            foreach (var method in RoutePermissionCatalog.Methods(endpoint))
            {
                var permission = RoutePermissionCatalog.Resolve(endpoint, method)?.Permission ?? "(none)";
                lines.Add($"{method} {endpoint.RoutePattern.RawText} -> {permission}{(role is null ? "" : $" role>={role}")}");
            }
        }
        return new SortedDictionary<string, string[]>(
            byOwner.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray()), StringComparer.Ordinal);
    }

    private static Type Outermost(Type type)
    {
        while (type.DeclaringType is { } parent) type = parent;
        return type;
    }

    private static IReadOnlyList<RouteEndpoint> Routes(IServiceProvider services)
        => services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Distinct()
            .ToList();

    private static string SourceFixture([CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "Fixtures", "naming-baseline", "backend-routes.json");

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
