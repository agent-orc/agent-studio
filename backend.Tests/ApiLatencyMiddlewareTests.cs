using System.Diagnostics;
using AgentStudio.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

public sealed class ApiLatencyMiddlewareTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("application/json", 200, "GET", false, false)]
    [InlineData("text/event-stream; charset=utf-8", 200, "GET", false, true)]
    [InlineData(null, 101, "GET", false, true)]
    [InlineData(null, 200, "GET", true, true)]
    [InlineData(null, 200, "CONNECT", true, true)]
    [InlineData("application/json", 200, "POST", true, false)]
    [InlineData("application/json", 403, "GET", true, false)]
    public async Task Records_pipeline_time_for_finite_responses(
        string? contentType, int status, string method, bool isHub, bool excluded)
    {
        var clock = new FakeTimeProvider(ApiLatencyStoreTests.Start);
        var store = new ApiLatencyStore(clock, new());
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = "/api/test/private-id";
        var middleware = new ApiLatencyMiddleware(async ctx =>
        {
            ctx.SetEndpoint(Endpoint(isHub));
            await Task.Yield();
            clock.Advance(TimeSpan.FromMilliseconds(23.125));
            ctx.Response.ContentType = contentType;
            ctx.Response.StatusCode = status;
        }, store, clock, NullLogger<ApiLatencyMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        var rows = store.Read(clock.GetUtcNow()).LastHour;
        if (excluded)
            Assert.Empty(rows);
        else
        {
            var row = Assert.Single(rows);
            Assert.Equal((method, "/api/test/{id}", 23.125, 1L), (row.Method, row.Route, row.MaxMs, row.Count));
        }
    }

    [Fact]
    public async Task Error_handler_and_unmatched_requests_are_counted()
    {
        var clock = new FakeTimeProvider(ApiLatencyStoreTests.Start);
        var store = new ApiLatencyStore(clock, new());
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        var middleware = new ApiLatencyMiddleware(ctx =>
        {
            ctx.Features.Set<IExceptionHandlerFeature>(new ExceptionHandlerFeature { Endpoint = Endpoint(false) });
            ctx.Response.StatusCode = 500;
            return Task.CompletedTask;
        }, store, clock, NullLogger<ApiLatencyMiddleware>.Instance);
        await middleware.InvokeAsync(context);

        var expected = new InvalidOperationException("Request failed");
        var unmatched = new ApiLatencyMiddleware(_ => throw expected, store, clock, NullLogger<ApiLatencyMiddleware>.Instance);
        Assert.Same(expected, await Assert.ThrowsAsync<InvalidOperationException>(
            () => unmatched.InvokeAsync(new DefaultHttpContext())));

        var rows = store.Read(clock.GetUtcNow()).LastHour;
        Assert.Contains(rows, row => row.Route == "/api/test/{id}" && row.Count == 1);
        Assert.Contains(rows, row => row.Route == "unmatched" && row.Count == 1);
    }

    [Fact]
    public void Middleware_adds_less_than_fifty_microseconds_to_the_median_request()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        var endpoint = Endpoint(false);
        RequestDelegate baseline = ctx =>
        {
            ctx.SetEndpoint(endpoint);
            ctx.Response.StatusCode = 204;
            return Task.CompletedTask;
        };
        var clock = new BenchmarkClock();
        var store = new ApiLatencyStore(clock, new());
        var middleware = new ApiLatencyMiddleware(baseline, store, clock, NullLogger<ApiLatencyMiddleware>.Instance);

        Measure(baseline, 5000);
        Measure(middleware.InvokeAsync, 5000);
        var without = Measure(baseline, 40_000);
        var with = Measure(middleware.InvokeAsync, 40_000);
        var overhead = with - without;
        output.WriteLine($"Median request: {without:F6} ms without, {with:F6} ms with, {overhead:F6} ms added.");
        Assert.True(overhead < 0.05, $"Median overhead was {overhead:F6} ms.");
        Assert.Equal(45_000, store.Read(clock.GetUtcNow()).LastHour.Sum(row => row.Count));

        double Measure(RequestDelegate request, int iterations)
        {
            var times = new long[iterations];
            for (var i = 0; i < iterations; i++)
            {
                context.SetEndpoint(null);
                var start = Stopwatch.GetTimestamp();
                request(context).GetAwaiter().GetResult();
                times[i] = Stopwatch.GetTimestamp() - start;
            }
            Array.Sort(times);
            return times[iterations / 2] * 1000.0 / Stopwatch.Frequency;
        }
    }

    // Use real monotonic timestamps without making the fixture depend on today's date.
    private sealed class BenchmarkClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ApiLatencyStoreTests.Start;
    }

    private static RouteEndpoint Endpoint(bool isHub)
        => new(_ => Task.CompletedTask, RoutePatternFactory.Parse("/api/test/{id}"), 0,
            isHub ? new EndpointMetadataCollection(new HubMetadata(typeof(Hub))) : EndpointMetadataCollection.Empty,
            "Latency test");
}
