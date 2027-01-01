using System.Net;
using AgentStudio.Benchmarks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsOccurrenceTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Benchmark_screenshot_route_serves_only_screenshots_the_run_lists()
    {
        await using var factory = BuildFactory();
        var store = factory.Services.GetRequiredService<BenchRunStore>();
        var id = Guid.NewGuid();
        var phase = new BenchPhase("P1", "G1", "v1", "passed", Checks: [], Screenshots: [], Tokens: []);
        var run = new BenchRun(id, new("https://github.com/example/kit", "main", "v1", new string('0', 64)), "", "static-web",
            new("pilot", "shipped-software-product", new Dictionary<string, BenchMemberSettings>()), 100, 1,
            $"bench-{id:N}", BenchRunStates.Running, _clock.GetUtcNow(), Phases: [phase]);
        store.Write(run);
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
        var listed = store.WriteScreenshot(id, phase, 1400, png);
        store.WriteScreenshot(id, phase, 390, [0x89, 0x50, 0x4E, 0x47]);
        store.Write(run with { Phases = [phase with { Screenshots = [listed] }] });
        File.WriteAllText(Path.Combine(store.RunDirectory(id), "kit.json"), "{}");
        using var owner = await OwnerClientAsync(factory);

        using var ok = await owner.GetAsync($"/api/bench/runs/{id}/screenshots/{listed.Path}");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("image/png", ok.Content.Headers.ContentType?.MediaType);
        Assert.Equal(png, await ok.Content.ReadAsByteArrayAsync());

        foreach (var path in new[] { "P1/round-0-390.png", "P1/kit.json", "P1/..%2Fkit.json", "P2/round-0-1400.png" })
        {
            using var refused = await owner.GetAsync($"/api/bench/runs/{id}/screenshots/{path}");
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }
        using var unknown = await owner.GetAsync($"/api/bench/runs/{Guid.NewGuid()}/screenshots/{listed.Path}");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var anonymous = factory.CreateClient();
        using var denied = await anonymous.GetAsync($"/api/bench/runs/{id}/screenshots/{listed.Path}");
        Assert.NotEqual(HttpStatusCode.OK, denied.StatusCode);
    }
}
