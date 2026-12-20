using System.CodeDom.Compiler;
using System.Reflection;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

[Trait("Category", "Guard")]
public sealed class RequestDelegateGeneratorCoverageTests
{
    private const string GeneratorTool = "Microsoft.AspNetCore.Http.RequestDelegateGenerator";

    [Fact]
    public void Every_minimal_api_route_is_built_by_the_generator()
    {
        using var data = new TempDirectory();
        using var factory = new StudioTestApiFactory(data.Path);
        var routes = factory.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<MethodInfo>() is not null)
            .ToList();

        var runtimeCompiled = routes
            .Where(endpoint => !endpoint.Metadata.GetOrderedMetadata<GeneratedCodeAttribute>()
                .Any(attribute => attribute.Tool?.StartsWith(GeneratorTool, StringComparison.Ordinal) == true))
            .Select(endpoint => endpoint.DisplayName ?? endpoint.RoutePattern.RawText)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.NotEmpty(routes);
        Assert.True(runtimeCompiled.Count == 0,
            "Routes the request delegate generator did not intercept (use a lambda or method group handler):\n  "
            + string.Join("\n  ", runtimeCompiled));
    }
}
