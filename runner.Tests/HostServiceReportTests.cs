using System.Net;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>AGT-5350: the Studio host names its units and containers that do not run.</summary>
public sealed class HostServiceReportTests
{
    // clock-independent: the fake clock starts just after the restart of 22 December 2026.
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 12, 18, 0, TimeSpan.Zero);

    private static Task<ProcessResult> Run(string file, IReadOnlyList<string> arguments, CancellationToken _)
        => Task.FromResult((file, arguments[^1]) switch
        {
            ("systemctl", "--property=ExecMainStatus") when arguments[1] == "agent-studio-website.service"
                => new ProcessResult(0, "ActiveState=failed\nSubState=failed\nResult=exit-code\nExecMainStatus=1\n", ""),
            ("systemctl", "--property=ExecMainStatus") when arguments[1] == "agent-runner.service"
                => new ProcessResult(0, "ActiveState=inactive\nSubState=dead\nResult=success\nExecMainStatus=4\n", ""),
            ("systemctl", _) => new ProcessResult(0, "ActiveState=active\nSubState=running\nResult=success\nExecMainStatus=0\n", ""),
            ("docker", "agent-studio-api") => new ProcessResult(0, "running|0|healthy\n", ""),
            ("docker", "agent-studio-web") => new ProcessResult(0, "exited|137|\n", ""),
            ("docker", _) => new ProcessResult(1, "", "Error: No such object: agent-studio-edge\n"),
            _ => throw new InvalidOperationException(file),
        });

    private static readonly HostServiceReportCommand.Settings Settings = new(
        ["agent-studio-website.service", "agent-runner.service", "agent-runner-review.service"],
        ["agent-studio-api", "agent-studio-web", "agent-studio-edge"],
        "runner-01", TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(30));

    [Fact]
    public async Task Report_names_every_stopped_unit_and_container_with_its_reason()
    {
        var report = await HostServiceReportCommand.CollectAsync(Settings, Run, new FakeTimeProvider(Start), CancellationToken.None);

        Assert.Equal("runner-01", report.Host);
        Assert.Equal(6, report.Services.Count);
        var stopped = report.Services.Where(service => !service.Running).ToDictionary(service => service.Name);
        Assert.Equal(["agent-studio-website.service", "agent-runner.service", "agent-studio-web", "agent-studio-edge"], stopped.Keys.ToArray());
        Assert.Equal("failed", stopped["agent-studio-website.service"].State);
        Assert.Equal("result exit-code, exit code 1", stopped["agent-studio-website.service"].Detail);
        Assert.Equal("exit code 4", stopped["agent-runner.service"].Detail);
        Assert.Equal("exit code 137", stopped["agent-studio-web"].Detail);
        Assert.Equal("missing", stopped["agent-studio-edge"].State);
        Assert.Equal(HostServiceKinds.Container, stopped["agent-studio-edge"].Kind);
    }

    [Fact]
    public async Task Report_waits_for_a_Studio_that_is_still_starting()
    {
        var clock = new FakeTimeProvider(Start);
        var posts = new List<JsonElement>();
        var answers = new Queue<HttpStatusCode>([HttpStatusCode.ServiceUnavailable, HttpStatusCode.NoContent]);
        using var studio = new HttpClient(new Responder(async request =>
        {
            posts.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone());
            Assert.Equal(HostRecoveryRoutes.HostServices("runner-01"), request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(answers.Dequeue());
        })) { BaseAddress = new Uri("https://studio.example") };

        var run = HostServiceReportCommand.ReportAsync(Settings with { RetryWindow = TimeSpan.FromMinutes(30) }, "runner-01",
            studio, Run, clock, _ => { }, CancellationToken.None);
        // The fake clock moves one second per turn until the retry delay has passed.
        for (var turn = 0; turn < 100_000 && !run.IsCompleted; turn++)
        {
            if (posts.Count == 1) clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        Assert.Equal(0, await run);
        Assert.Equal(2, posts.Count);
    }

    private sealed class Responder(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request);
    }
}
