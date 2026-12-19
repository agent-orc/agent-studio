using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentRunner.RunTargets;
using AgentStudio.Shared;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

public sealed class RunTargetPreviewZoneTests : IDisposable
{
    private const string Address = "https://agt-5172-demo.agent-orchestrator.dev";
    private readonly TempWorkspace _workspace = new("run-target-preview");
    private readonly FakeRunTargetDocker _docker = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 19, 8, 0, 0, TimeSpan.Zero));
    private readonly RunTargetStateStore _store;
    private readonly RunTargetReconciler _reconciler;
    private readonly RunTargetPreviewZone _zone;
    private readonly List<string> _log = [];
    private readonly List<(string Executable, string[] Arguments)> _commands = [];
    private bool _browserAvailable = true;
    private bool _healthy = true;
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAABXgAAAPoAQAAAABMxqvjAAAAwUlEQVR42u3BgQAAAADDoPlTX+EAVQEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAwG+vngABPM6VXAAAAABJRU5ErkJggg==";

    public RunTargetPreviewZoneTests()
    {
        _store = new RunTargetStateStore(_workspace.Directory("state"));
        var settings = new RunTargetReconcilerSettings(RunTargetOptions.DefaultEdgeImage,
            new RunTargetEdgeSettings(null, true, []), _workspace.Directory("certs"), HealthAttempts: 2);
        _reconciler = new RunTargetReconciler(_docker, new FakeRunTargetSecrets([]),
            new RunTargetSecretFiles(_workspace.Directory("secrets"), _ => true), _store, settings,
            _clock, (_, _) => Task.CompletedTask, _log.Add);
        _zone = new RunTargetPreviewZone(_docker, _store, _reconciler, settings,
            new RunTargetPreviewBuilder(RunTargetPreviewBuilder.DefaultBuildImage, settings.EdgeImage, ExecuteAsync),
            "agent-orchestrator.dev", "cloudflare", (_, _) => Task.CompletedTask, _log.Add);
        _docker.ProbeOverride = url =>
        {
            var domain = new Uri(url).Host;
            var route = Assert.Single(_store.Load().Previews, item => item.Value.Domain == domain);
            Assert.Contains(domain + " {", File.ReadAllText(_store.CaddyfilePath));
            Assert.Contains("reverse_proxy " + RunTargetPreviewZone.ComposeProject(route.Key) + ":" + route.Value.Port,
                File.ReadAllText(_store.CaddyfilePath));
            Assert.Equal(RunTargetContainerState.Running, _docker.Containers[RunTargetPreviewZone.ComposeProject(route.Key)].State);
            Assert.True(_docker.Calls.LastIndexOf("reload") > _docker.Calls.LastIndexOf("up " + RunTargetPreviewZone.ComposeProject(route.Key)));
            return _healthy;
        };
    }

    [Theory]
    [InlineData("static", true)]
    [InlineData("container", true)]
    [InlineData("static", false)]
    public async Task Daemon_claims_builds_routes_checks_and_reports_preview(string template, bool browser)
    {
        _browserAvailable = browser;
        var job = await JobAsync(template);
        using var handler = new PreviewQueue(job, _clock.GetUtcNow().UtcDateTime);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://studio.example/") };
        var daemon = new RunTargetDaemon(new RunTargetClient(http, "preview-host"), _reconciler,
            TimeSpan.FromSeconds(15), (_, _) => Task.CompletedTask, _log.Add,
            ct => DeployHostCommand.PollAsync(http, "preview-host", "unused", "unused", ct,
                previewZone: _zone, previewOnly: true), _zone.RecoverAsync);
        await daemon.CycleAsync(CancellationToken.None);

        var report = Assert.Single(handler.Reports);
        Assert.True(report.GetProperty("healthy").GetBoolean());
        Assert.Equal(browser ? "health-ok" : "screenshot-unavailable", report.GetProperty("evidence").GetString());
        var png = report.GetProperty("screenshotBase64").GetString();
        if (browser) Assert.Equal(1400, ImageHeaderReader.Read(Convert.FromBase64String(png!))!.Width);
        else Assert.Null(png);
        var preview = Assert.Single(_store.Load().Previews);
        Assert.True(preview.Value.Ready);
        Assert.Equal(template == "static" ? 80 : 8080, preview.Value.Port);
        Assert.Contains("tls /certs/origin.pem /certs/origin.key", File.ReadAllText(_store.CaddyfilePath));
        var compose = Assert.Single(_docker.Ups, item => item.Project == RunTargetPreviewZone.ComposeProject(preview.Key));
        Assert.Contains("cpus: 1.0", compose.ComposeText);
        Assert.Contains("mem_limit: \"512m\"", compose.ComposeText);
        Assert.Contains("pids_limit: 256", compose.ComposeText);
        Assert.Contains("restart: \"unless-stopped\"", compose.ComposeText);
        Assert.DoesNotContain("ports:", compose.ComposeText);
        Assert.DoesNotContain("secrets:", compose.ComposeText);
        Assert.Contains(RunTargetNames.AppNetwork(preview.Key), compose.ComposeText);
        var build = Assert.Single(_commands, item => item.Executable == "docker" && item.Arguments[0] == "build");
        Assert.EndsWith(template == "static" ? "dist" : "source", build.Arguments[^1]);
        Assert.Contains(_commands, item => item.Executable == "playwright" && item.Arguments.Contains("1400,1000"));
        Assert.Contains(_docker.Calls, call => call == "probe " + Address);

        // The next ordinary desired-state pass must keep the preview route, and a recreated edge reattaches it.
        _docker.Containers.Remove(RunTargetNames.EdgeContainer);
        await _reconciler.ReconcileAsync(new("preview-host", _clock.GetUtcNow().UtcDateTime, []), CancellationToken.None);
        Assert.Contains(new Uri(Address).Host, File.ReadAllText(_store.CaddyfilePath));
        Assert.Contains($"connect {RunTargetNames.AppNetwork(preview.Key)} {RunTargetNames.EdgeContainer}", _docker.Calls);
        await daemon.CycleAsync(CancellationToken.None); // The next claim removes the preview.
        Assert.True(handler.Reports[1].GetProperty("healthy").GetBoolean());
        AssertRemoved(preview.Key);
    }

    [Fact]
    public async Task Multiple_previews_have_independent_routes_and_networks()
    {
        var first = await JobAsync("container");
        var second = first with { CardKey = "agt-5173", Address = "https://agt-5173-demo.agent-orchestrator.dev" };
        Assert.True((await _zone.DeployAsync(first, CancellationToken.None)).Healthy);
        Assert.True((await _zone.DeployAsync(second, CancellationToken.None)).Healthy);
        var states = _store.Load().Previews;
        Assert.Equal(2, states.Count);
        Assert.All(states, item => Assert.Contains(item.Value.Domain, File.ReadAllText(_store.CaddyfilePath)));
        var firstKey = Assert.Single(states, item => item.Value.Domain == new Uri(first.Address).Host).Key;
        await _zone.RemoveAsync(first, CancellationToken.None);
        Assert.DoesNotContain(new Uri(first.Address).Host, File.ReadAllText(_store.CaddyfilePath));
        var remaining = Assert.Single(_store.Load().Previews);
        Assert.Equal(new Uri(second.Address).Host, remaining.Value.Domain);
        Assert.Contains(remaining.Value.Domain, File.ReadAllText(_store.CaddyfilePath));
        Assert.DoesNotContain(RunTargetPreviewZone.ComposeProject(firstKey), _docker.Containers.Keys);
        Assert.Contains(RunTargetPreviewZone.ComposeProject(remaining.Key), _docker.Containers.Keys);
    }

    [Fact]
    public async Task Unhealthy_preview_is_removed_without_capturing()
    {
        _healthy = false;
        using var handler = new PreviewQueue(await JobAsync("static"), _clock.GetUtcNow().UtcDateTime);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://studio.example/") };
        Assert.Equal(1, await DeployHostCommand.PollAsync(http, "preview-host", "unused", "unused",
            CancellationToken.None, previewZone: _zone, previewOnly: true));
        var report = Assert.Single(handler.Reports);
        Assert.False(report.GetProperty("healthy").GetBoolean());
        Assert.Equal("health-http-failed", report.GetProperty("evidence").GetString());
        Assert.Null(report.GetProperty("screenshotBase64").GetString());
        Assert.DoesNotContain(_commands, item => item.Executable == "playwright");
        var project = Assert.Single(_docker.Ups, item => item.Project != RunTargetNames.EdgeContainer).Project;
        AssertRemoved(project[..^4]);
    }

    [Fact]
    public async Task Failed_removal_keeps_durable_cleanup_until_Docker_confirms()
    {
        var job = await JobAsync("container");
        Assert.True((await _zone.DeployAsync(job, CancellationToken.None)).Healthy);
        var key = Assert.Single(_store.Load().Previews).Key;
        _docker.NetworkRemoveFails = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _zone.RemoveAsync(job, CancellationToken.None));
        Assert.False(Assert.Single(_store.Load().Previews).Value.Ready);
        Assert.DoesNotContain(new Uri(Address).Host, File.ReadAllText(_store.CaddyfilePath));
        Assert.True(Directory.Exists(Path.Combine(_store.PreviewsDirectory, key)));
        _docker.NetworkRemoveFails = false;
        await _zone.RecoverAsync(CancellationToken.None);
        AssertRemoved(key);
        await _zone.RemoveAsync(job, CancellationToken.None);
    }

    [Fact]
    public async Task Failed_edge_reload_keeps_cleanup_intent_until_a_confirmed_reload()
    {
        _docker.ReloadFails = true;
        var job = await JobAsync("static");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _zone.DeployAsync(job, CancellationToken.None));
        var pending = Assert.Single(_store.Load().Previews);
        Assert.True(pending.Value.NeedsRouteRemoval);
        Assert.False(pending.Value.Ready);
        Assert.DoesNotContain(_docker.Calls, call => call == "down " + RunTargetPreviewZone.ComposeProject(pending.Key));
        _docker.ReloadFails = false;
        await _zone.RecoverAsync(CancellationToken.None);
        AssertRemoved(pending.Key);
    }

    [Fact]
    public async Task Secret_references_are_refused_before_any_host_mutation()
    {
        var job = (await JobAsync("static")) with { SecretRefs = ["DATABASE_URL"] };
        await Assert.ThrowsAsync<InvalidDataException>(() => _zone.DeployAsync(job, CancellationToken.None));
        using var handler = new PreviewQueue(job, _clock.GetUtcNow().UtcDateTime);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://studio.example/") };
        Assert.Equal(1, await DeployHostCommand.PollAsync(http, "preview-host", "unused", "unused",
            CancellationToken.None, previewZone: _zone, previewOnly: true));
        Assert.False(Assert.Single(handler.Reports).GetProperty("healthy").GetBoolean());
        Assert.Empty(_commands);
        Assert.Empty(_docker.Calls);
        Assert.Empty(_store.Load().Previews);
    }

    [Fact]
    public async Task Ref_pointing_to_another_commit_cannot_build()
    {
        var job = (await JobAsync("container")) with { SourceCommit = new string('a', 40) };
        await Assert.ThrowsAsync<InvalidDataException>(() => _zone.DeployAsync(job, CancellationToken.None));
        Assert.DoesNotContain(_commands, item => item.Executable == "docker");
        Assert.Empty(_store.Load().Previews);
    }

    private void AssertRemoved(string key)
    {
        Assert.Empty(_store.Load().Previews);
        Assert.DoesNotContain(new Uri(Address).Host, File.ReadAllText(_store.CaddyfilePath));
        Assert.DoesNotContain(RunTargetPreviewZone.ComposeProject(key), _docker.Containers.Keys);
        Assert.Contains("down " + RunTargetPreviewZone.ComposeProject(key), _docker.Calls);
        Assert.Contains("network-rm " + RunTargetNames.AppNetwork(key), _docker.Calls);
        Assert.Contains("image-rm " + RunTargetPreviewBuilder.Image(key), _docker.Calls);
        Assert.False(Directory.Exists(Path.Combine(_store.PreviewsDirectory, key)));
    }

    private async Task<PreviewRunZoneJob> JobAsync(string template)
    {
        var repo = _workspace.Directory("source-repo");
        async Task<string> Git(params string[] args)
        {
            var result = await ProcessRunner.RunAsync("git", args, repo);
            Assert.True(result.Success, result.StdErr);
            return result.StdOut.Trim();
        }
        await Git("init", "-b", "main");
        await Git("config", "user.name", "Preview test");
        await Git("config", "user.email", "preview@example.test");
        File.WriteAllText(Path.Combine(repo, "index.html"), "reviewed commit");
        File.WriteAllText(Path.Combine(repo, "Dockerfile"), "FROM scratch\n");
        await Git("add", ".");
        await Git("commit", "-m", "Reviewed delivery");
        var commit = await Git("rev-parse", "HEAD");
        await Git("branch", "reviewed");
        File.WriteAllText(Path.Combine(repo, "index.html"), "new unreviewed content");
        await Git("commit", "-am", "New delivery");
        return new("demo", "agt-5172", commit, repo, "refs/heads/reviewed", Address, template, "unused",
            "dist", "Dockerfile", ["mkdir -p dist && cp index.html dist/"], [], 8080);
    }

    private async Task<ProcessResult> ExecuteAsync(string executable, IReadOnlyList<string> args, string? directory, CancellationToken ct)
    {
        _commands.Add((executable, args.ToArray()));
        if (executable == "git") return await ProcessRunner.RunAsync(executable, args, directory, ct: ct);
        if (executable == "id") return new(0, "1000", "");
        if (executable == "docker" && args[0] == "run")
        {
            var mount = Assert.Single(args, item => item.StartsWith("type=bind,source=", StringComparison.Ordinal));
            var source = mount["type=bind,source=".Length..^",target=/src".Length];
            Assert.Equal("reviewed commit", File.ReadAllText(Path.Combine(source, "index.html")));
            Assert.Equal("mkdir -p dist && cp index.html dist/", args[^1]);
            Directory.CreateDirectory(Path.Combine(source, "dist"));
            File.Copy(Path.Combine(source, "index.html"), Path.Combine(source, "dist", "index.html"));
        }
        if (executable == "playwright")
        {
            if (!_browserAvailable) throw new System.ComponentModel.Win32Exception("No browser");
            File.WriteAllBytes(args[^1], Convert.FromBase64String(Png));
        }
        return new(0, "", "");
    }

    private sealed class PreviewQueue(PreviewRunZoneJob job, DateTime now) : HttpMessageHandler
    {
        private int _claims;
        public List<JsonElement> Reports { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/desired-state", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new RunTargetDesiredState("preview-host", now, [])) };
            if (path.EndsWith("/claim", StringComparison.Ordinal))
            {
                var claim = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                Assert.True(claim.GetProperty("previewOnly").GetBoolean());
                var kind = ++_claims == 1 ? "preview" : "preview-remove";
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
                {
                    id = kind, job.Project, environmentId = "preview-agt-5172", hostId = "preview-host",
                    artifact = "source:" + job.SourceCommit, job.Template, job.Destination, job.SecretRefs,
                    job.ContainerPort, status = "claimed", leaseToken = "lease", kind, job.CardKey,
                    job.SourceCommit, job.SourceRepository, job.SourceRef, job.Address, job.ArtifactPath,
                    job.Dockerfile, job.BuildCommands,
                }) };
            }
            if (path.EndsWith("/report", StringComparison.Ordinal)) Reports.Add(await request.Content!.ReadFromJsonAsync<JsonElement>(ct));
            return new(HttpStatusCode.OK);
        }
    }

    public void Dispose() => _workspace.Dispose();
}
