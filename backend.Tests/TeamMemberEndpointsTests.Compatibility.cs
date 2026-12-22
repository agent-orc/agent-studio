using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Registry;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Legacy_routes_reach_the_same_handlers_and_are_deprecated()
    {
        using var factory = BuildFactory();
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://studio.test"),
            AllowAutoRedirect = false,
        });
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.PathSegments.Any(segment =>
                segment.Parts.Any(part => part is Microsoft.AspNetCore.Routing.Patterns.RoutePatternLiteralPart
                    { Content: "team-members" })))
            .ToArray();
        Assert.NotEmpty(endpoints);

        foreach (var endpoint in endpoints)
        {
            var path = string.Join('/', endpoint.RoutePattern.PathSegments.Select(segment =>
                string.Concat(segment.Parts.Select(part =>
                    part is Microsoft.AspNetCore.Routing.Patterns.RoutePatternLiteralPart literal
                        ? literal.Content : "example"))));
            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods)
            {
                using var canonical = await anonymous.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/" + path));
                using var legacy = await anonymous.SendAsync(new HttpRequestMessage(new HttpMethod(method),
                    "/" + path.Replace("team-members", "personas", StringComparison.Ordinal)));
                Assert.Equal(canonical.StatusCode, legacy.StatusCode);
                Assert.False(canonical.Headers.Contains("Deprecation"));
                Assert.True(legacy.Headers.TryGetValues("Deprecation", out var warnings),
                    $"Missing Deprecation for {method} {path}, status {(int)legacy.StatusCode}");
                Assert.Single(warnings);
            }
        }

        using var owner = await OwnerClientAsync(factory);
        var workspace = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        using var modernResponse = await owner.GetAsync($"/api/workspaces/{workspace}/team-members");
        using var legacyResponse = await owner.GetAsync($"/api/workspaces/{workspace}/personas");
        Assert.Equal(HttpStatusCode.OK, modernResponse.StatusCode);
        Assert.Equal(modernResponse.StatusCode, legacyResponse.StatusCode);
        Assert.Single(legacyResponse.Headers.GetValues("Deprecation"));
        var modern = await modernResponse.Content.ReadFromJsonAsync<JsonElement>();
        var legacyList = await legacyResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(
            modern.GetProperty("teamMembers").EnumerateArray().Select(entry => entry.GetProperty("id").GetString()),
            legacyList.GetProperty("personas").EnumerateArray().Select(entry => entry.GetProperty("id").GetString()));
    }
}
