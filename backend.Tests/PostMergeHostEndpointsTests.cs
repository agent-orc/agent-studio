using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgentStudio.Integration;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Clients;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class PostMergeHostEndpointsTests : IDisposable
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 22, 3, 0, 0, TimeSpan.Zero));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "post-merge-endpoints-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task OnlyAnEligibleCodingHostCanWriteAndTheNextHostTakesOverAfterRelease()
    {
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root, ["Security:Profile"] = "networked", ["AllowedHosts"] = "studio.test",
            }));
            builder.ConfigureServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.Replace(ServiceDescriptor.Singleton(new PostMergeRunStore(Path.Combine(_root, "post-merge"))));
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
            });
        });
        var options = new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false };
        using var startup = factory.CreateClient(options);
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
        var projects = factory.Services.GetRequiredService<WorkspaceRegistry>();
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var administrator = security.Bootstrap(new("first.owner", "correct horse battery staple!", null)).User;
        foreach (var name in new[] { "one", "two" })
        {
            var path = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
            var project = registry.EnsureProjectForStorage(path, name, DefaultWorkspace.Id, _clock);
            registry.Update(project.Id, new UpdateProjectRequest { RepositoryUrl = $"https://example.invalid/{name}.git" },
                projects, actor: administrator);
            settings.SetIntegrationBranch(name, "develop");
            settings.SetTestingStrategy(name, TestingStrategies.Fast);
        }

        var one = registry.FindByIdOrDisplayName("one")!;
        var hosts = factory.Services.GetRequiredService<V1ReviewExecutorRegistry>();
        using var first = Host("host-first", ["*"]);
        using var second = Host("host-second", [one.Id]);
        using var excluded = Host("host-excluded", ["*"], enabled: false);
        const string route = "/api/runner/post-merge/projects";
        var claimRoute = $"{route}/one/claim";
        var runsRoute = $"{route}/one/runs";
        Assert.Equal("one", Assert.Single((await second.GetFromJsonAsync<PostMergeProjectTarget[]>(route))!).Project);
        Assert.Empty((await excluded.GetFromJsonAsync<PostMergeProjectTarget[]>(route))!);

        var now = _clock.GetUtcNow();
        var tip = new string('a', 40);
        var request = new PostMergeClaimRequest("https://example.invalid/one.git", "develop", tip, 0, 0.1);
        using (var outOfScope = await second.PostAsJsonAsync($"{route}/two/claim", request))
            Assert.Equal(HttpStatusCode.NotFound, outOfScope.StatusCode);
        using (var noAccess = await first.PostAsJsonAsync(claimRoute, request with { ReadTip = "" }))
            Assert.Equal(HttpStatusCode.NoContent, noAccess.StatusCode);
        using (var busy = await second.PostAsJsonAsync(claimRoute, request with { OccupiedSlots = 1 }))
            Assert.Equal(HttpStatusCode.NoContent, busy.StatusCode);
        using (var disabled = await excluded.PostAsJsonAsync(claimRoute, request))
            Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        // AGT-4760: a host that cannot build the reference envelope gets no execution grant.
        // AGT-4738: a refusal reason after the envelope does not hide the measured kind.
        using (var withoutEnvelope = Host("host-without-envelope", ["*"],
                   envelope: PostMergeEnvironmentFaultPolicy.UnavailableEnvelope
                       + PostMergeEnvironmentFaultPolicy.CapabilityDetailSeparator + "one claim (409): Window grant expired."))
        using (var refused = await withoutEnvelope.PostAsJsonAsync(claimRoute, request))
            Assert.Equal(HttpStatusCode.NoContent, refused.StatusCode);

        // Either host may win the race. Only the winner receives a grant.
        var offers = await Task.WhenAll(first.PostAsJsonAsync(claimRoute, request), second.PostAsJsonAsync(claimRoute, request));
        using var firstOffer = offers[0];
        using var secondOffer = offers[1];
        Assert.Equal(1, offers.Count(response => response.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, offers.Count(response => response.StatusCode == HttpStatusCode.NoContent));
        var firstWon = firstOffer.StatusCode == HttpStatusCode.OK;
        var owner = firstWon ? first : second;
        var peer = firstWon ? second : first;
        var grant = await offers.Single(response => response.StatusCode == HttpStatusCode.OK).Content.ReadFromJsonAsync<PostMergeGrant>();
        owner.DefaultRequestHeaders.Add(PostMergeClaimProtocol.GrantHeader, grant!.Id);
        var observation = new PostMergeWindowObservation(tip, now.AddMinutes(-30), now, 30, null);
        using (var observed = await owner.PostAsJsonAsync($"{route}/one/window", observation))
            Assert.Equal(HttpStatusCode.NoContent, observed.StatusCode);
        using (var refused = await peer.PostAsJsonAsync($"{route}/one/close-window", new PostMergeWindowClosure(tip, now, "stale")))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var running = new PostMergeRunRecord("first-window", "one", "window", tip, null, null, null, 1,
            ["test"], [], "running", now, null) { ExecutionHost = "client-supplied" };
        using (var started = await owner.PostAsJsonAsync(runsRoute, running)) started.EnsureSuccessStatusCode();
        using (var refused = await peer.PostAsJsonAsync(claimRoute, request))
            Assert.Equal(HttpStatusCode.NoContent, refused.StatusCode);
        using (var refused = await owner.PostAsJsonAsync(claimRoute, request with { PlacementOnly = true }))
            Assert.Equal(HttpStatusCode.NoContent, refused.StatusCode);
        var terminal = running with { Status = "green", FinishedAtUtc = now, Verdicts = [new("test", 0, false)] };
        using (var posted = await owner.PostAsJsonAsync(runsRoute, terminal)) posted.EnsureSuccessStatusCode();
        using (var replay = await owner.PostAsJsonAsync(runsRoute, terminal)) replay.EnsureSuccessStatusCode();
        using (var released = await owner.PostAsync($"{route}/one/grant?release=true", null))
            Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);

        using var next = await peer.PostAsJsonAsync(claimRoute, request with { ReadTip = new string('b', 40) });
        next.EnsureSuccessStatusCode();
        var nextGrant = await next.Content.ReadFromJsonAsync<PostMergeGrant>();
        Assert.NotEqual(grant.Id, nextGrant!.Id);
        using (var late = await owner.PostAsJsonAsync($"{route}/one/window", observation))
            Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        var store = factory.Services.GetRequiredService<PostMergeRunStore>();
        Assert.Equal(firstWon ? "host-first" : "host-second", Assert.Single(store.Read(one.Id).Runs).ExecutionHost);

        using (var staleRenewal = await owner.PostAsync($"{route}/one/grant", null))
        {
            Assert.Equal(HttpStatusCode.Conflict, staleRenewal.StatusCode);
            Assert.Equal("Window grant belongs to another runner instance.",
                Assert.Single(staleRenewal.Headers.GetValues(PostMergeClaimProtocol.RefusalHeader)));
        }

        peer.DefaultRequestHeaders.Add(PostMergeClaimProtocol.GrantHeader, nextGrant.Id);
        using (var released = await peer.PostAsync($"{route}/one/grant?release=true", null))
            Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);
        var dueTip = new string('b', 40);
        var due = observation with { TipSha = dueTip };
        using (var observationOffer = await peer.PostAsJsonAsync(claimRoute,
                   request with { ReadTip = dueTip, PlacementOnly = true }))
        {
            observationOffer.EnsureSuccessStatusCode();
            var observationGrant = (await observationOffer.Content.ReadFromJsonAsync<PostMergeGrant>())!;
            Assert.True(observationGrant.PlacementOnly);
            peer.DefaultRequestHeaders.Remove(PostMergeClaimProtocol.GrantHeader);
            peer.DefaultRequestHeaders.Add(PostMergeClaimProtocol.GrantHeader, observationGrant.Id);
            using var observed = await peer.PostAsJsonAsync($"{route}/one/window", due);
            Assert.Equal(HttpStatusCode.NoContent, observed.StatusCode);
            using var placedWithoutGate = await peer.PostAsJsonAsync($"{route}/one/placement", due);
            placedWithoutGate.EnsureSuccessStatusCode();
            Assert.Equal("run", (await placedWithoutGate.Content.ReadFromJsonAsync<PostMergePlacement>())!.Executor);
            using var released = await peer.PostAsync($"{route}/one/grant?release=true", null);
            Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);
        }
        hosts.Register("gate", new RegisterRunnerRequest("gate", "idle-gate", "gate-instance", "1", TaskServerProtocol.Current,
            [GateCapabilities.Executor, GateCapabilities.PostMerge, GateCapabilities.GitMaterialization,
             CapabilityProtocol.GitFetch, CapabilityProtocol.RepositoryAccess]));
        using var busyOffer = await peer.PostAsJsonAsync(claimRoute, request with { ReadTip = dueTip, OccupiedSlots = 1 });
        Assert.Equal(HttpStatusCode.OK, busyOffer.StatusCode);
        var placementGrant = (await busyOffer.Content.ReadFromJsonAsync<PostMergeGrant>())!;
        Assert.True(placementGrant.PlacementOnly);
        peer.DefaultRequestHeaders.Remove(PostMergeClaimProtocol.GrantHeader);
        peer.DefaultRequestHeaders.Add(PostMergeClaimProtocol.GrantHeader, placementGrant.Id);
        using (var renewed = await peer.PostAsync($"{route}/one/grant", null))
        {
            renewed.EnsureSuccessStatusCode();
            Assert.Equal(placementGrant, await renewed.Content.ReadFromJsonAsync<PostMergeGrant>());
        }
        using (var observed = await peer.PostAsJsonAsync($"{route}/one/window", due))
            Assert.Equal(HttpStatusCode.NoContent, observed.StatusCode);
        using (var refused = await peer.PostAsJsonAsync(runsRoute, running with { Id = "busy-window", TipSha = dueTip }))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        using (var refused = await peer.PostAsJsonAsync($"{route}/one/close-window", new PostMergeWindowClosure(dueTip, now, "busy")))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        using var placed = await peer.PostAsJsonAsync($"{route}/one/placement", due);
        placed.EnsureSuccessStatusCode();
        var placement = await placed.Content.ReadFromJsonAsync<PostMergePlacement>();
        Assert.Equal("gate", placement!.Executor);
        var gateClaim = factory.Services.GetRequiredService<MonolithGateStore>().Claim(new("gate", "gate-instance"));
        Assert.Equal("claimed", gateClaim.Status);
        Assert.Equal(placement.SubjectId, gateClaim.Subject!.SubjectId);
        Assert.Equal(dueTip, gateClaim.Subject.ExpectedSha);

        HttpClient Host(string machine, string[] bindings, bool enabled = true, string envelope = "worker")
        {
            var enrollment = security.EnrollRunner(security.CreateEnrollment(
                new RunnerEnrollmentRequest(machine, null, null, null, bindings)).Code);
            var id = enrollment.Runner.Id;
            const string instance = "instance-1";
            hosts.Register(id, new RegisterRunnerRequest(machine, machine, instance, "1", TaskServerProtocol.Current,
                [ReviewCapabilities.CodingExecutor], BootstrapMaxParallelism: 1));
            hosts.AdvertiseCapabilities(id, new CapabilityAdvertisementRequest(id, instance,
                CapabilityProtocol.CurrentSchemaVersion, _clock.GetUtcNow().UtcDateTime, 120, 1,
                [new(CapabilityProtocol.CodingExecutor, "executor", Identity: "coding"),
                 new(CapabilityProtocol.CodingPostMerge, "executor", enabled ? "ready" : "disabled",
                     Detail: PostMergeEnvironmentFaultPolicy.CapabilityDetailPrefix + envelope)]));
            var client = factory.CreateClient(options);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", enrollment.Secret);
            client.DefaultRequestHeaders.Add(PostMergeClaimProtocol.InstanceHeader, instance);
            return client;
        }
    }

    [Fact]
    public async Task DiscoveryUsesRegisteredBranchesExcludesStrictAndExposesStarvedWindow()
    {
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root, ["Security:Profile"] = "local", ["AllowedHosts"] = "*",
                ["WatchPaths:0:Name"] = "one", ["WatchPaths:0:Path"] = Path.Combine(_root, "one"),
            }));
            builder.ConfigureServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.Replace(ServiceDescriptor.Singleton(new PostMergeRunStore(Path.Combine(_root, "post-merge"))));
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
            });
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
        var registered = new List<ProjectRecord>();
        // AGT-3965: fast and balanced integrate first and need T3 runs; strict does not.
        foreach (var (name, branch, strategy) in new[] { ("one", "develop", TestingStrategies.Fast),
                     ("two", "trunk", TestingStrategies.Balanced), ("strict", "main", TestingStrategies.Strict) })
        {
            var path = Path.Combine(_root, name);
            Directory.CreateDirectory(path);
            var project = registry.EnsureProjectForStorage(path, name, DefaultWorkspace.Id, _clock);
            registry.Update(project.Id, new UpdateProjectRequest { RepositoryUrl = $"https://example.invalid/{name}.git" },
                factory.Services.GetRequiredService<WorkspaceRegistry>());
            settings.SetIntegrationBranch(name, branch);
            settings.SetTestingStrategy(name, strategy);
            registered.Add(project);
        }
        var targets = await client.GetFromJsonAsync<PostMergeProjectTarget[]>("/api/runner/post-merge/projects");
        Assert.Equal(["one", "two"], targets!.Select(target => target.Project).Order().ToArray());
        Assert.Equal("trunk", targets.Single(target => target.Project == "two").Branch);
        Assert.Equal("https://example.invalid/one.git", targets.Single(target => target.Project == "one").RepositoryUrl);
        // AGT-5585: three open quick changes are 94 percent sure by the estimate, below the goal of 95.
        async Task<PostMergeProjectState> StateOfOne() => (await client.GetFromJsonAsync<PostMergeProjectState>("/api/runner/post-merge/projects/one"))!;
        var last = targets[^1].Project;
        var quick = factory.Services.GetRequiredService<AgentStudio.Deploy.DeployStore>();
        foreach (var name in new[] { last, "one" })
        {
            for (var i = 1; i <= 3; i++)
            {
                quick.SaveQuickChange(new(name, "OPEN-" + i, "beta", null, null, null, "live", null, [new("live", _clock.GetUtcNow().UtcDateTime)]));
                targets = await client.GetFromJsonAsync<PostMergeProjectTarget[]>("/api/runner/post-merge/projects");
                if (name == last) Assert.Equal(i == 3, targets![0].Project == last);
            }
        }
        Assert.Equal((1, PostMergeWindowSuiteModes.Routine), ((await StateOfOne()).WindowMaxMerges, (await StateOfOne()).WindowSuites));
        quick.SaveQuickChange(new("one", "OPEN-1", "beta", null, null, null, "tested", null, [new("tested", _clock.GetUtcNow().UtcDateTime)]));
        Assert.NotEqual(1, (await StateOfOne()).WindowMaxMerges);
        Assert.Equal(PostMergeWindowSuiteModes.Affected, (await StateOfOne()).WindowSuites);
        var now = _clock.GetUtcNow();
        var observation = new PostMergeWindowObservation(new string('a', 40), now.AddMinutes(-31), now, 30, "1 occupied slots");
        using var response = await client.PostAsJsonAsync("/api/runner/post-merge/projects/one/window", observation);
        response.EnsureSuccessStatusCode();
        var store = factory.Services.GetRequiredService<PostMergeRunStore>();
        var one = registered.Single(project => project.DisplayName == "one");
        var coverage = factory.Services.GetRequiredService<PostMergeCoverageService>();
        foreach (var (id, at, names) in new[]
                 { ("expired", now.AddDays(-15), new[] { "Runner.Old" }),
                   ("first", now.AddDays(-2), new[] { "Runner.Frequent", "Runner.Rare" }),
                   ("second", now.AddDays(-1), new[] { "Runner.Frequent" }) })
        {
            var run = new PostMergeRunRecord(id, "one", "nightly", observation.TipSha, null,
                null, null, 0, ["dotnet test"], [], "running", at, null,
                StartLoadPerCore: 0.4, StartOccupiedSlots: 6);
            Assert.NotNull(store.Record(one.Id, run));
            Assert.NotNull(store.Record(one.Id, run with { Status = "green", FinishedAtUtc = at,
                Verdicts = [new("dotnet test", 0, false, FlakyTests: names, Retried: true)] }));
            if (id == "first") Assert.True(coverage.Evaluate(one).NightlyOverdue);
        }
        async Task<bool> NightlyTakesPriority()
        {
            var targets = await client.GetFromJsonAsync<PostMergeProjectTarget[]>("/api/runner/post-merge/projects");
            return targets!.Single(target => target.Project == "one").NightlyPriority;
        }
        // The second result supersedes the overdue snapshot while the window waits.
        Assert.False(await NightlyTakesPriority());

        async Task<System.Text.Json.JsonElement> TestingCoverage()
        {
            coverage.Evaluate(one);
            var view = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/projects/one/testing");
            return view.GetProperty("postMergeCoverage");
        }
        var measured = await TestingCoverage();
        Assert.Equal(now.AddDays(-1), measured.GetProperty("lastNightlyResultAtUtc").GetDateTimeOffset());
        Assert.False(measured.GetProperty("nightlyOverdue").GetBoolean());

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await NightlyTakesPriority());
        Assert.True((await TestingCoverage()).GetProperty("nightlyOverdue").GetBoolean());

        // Admission clears the pending observation, so restore it before checking its projection.
        store.ObserveWindow(one.Id, observation);
        var receiptState = await client.GetFromJsonAsync<PostMergeProjectState>("/api/runner/post-merge/projects/one");
        Assert.Equal(1, receiptState!.Runs[^1].FlakyCount);
        Assert.Equal(6, receiptState.Runs[^1].StartOccupiedSlots);
        Assert.Equal(0.4, receiptState.Runs[^1].StartLoadPerCore);
        var history = await client.GetFromJsonAsync<PostMergeRunSummary[]>("/api/projects/one/post-merge-runs");
        Assert.Equal("second", history![0].Id);
        Assert.Null(history[0].ExecutionHost);
        var states = await client.GetFromJsonAsync<DevelopStateSummary[]>("/api/develop-states");
        var pending = states!.Single(state => state.Project == "one").PendingWindow;
        var summary = states.Single(state => state.Project == "one");
        Assert.Equal(1, summary.FlakyCount);
        Assert.Equal(["Runner.Frequent", "Runner.Rare"], summary.MostFlakyTests14Days!.Select(test => test.Test));
        Assert.Equal([2, 1], summary.MostFlakyTests14Days.Select(test => test.Runs));
        Assert.NotNull(pending);
        Assert.True(pending.Starved);
        Assert.Equal(observation.TipSha, pending.TipSha);
        Assert.Null(states.Single(state => state.Project == "strict").PendingWindow);
    }

    [Fact]
    public async Task DevelopStatesNameTheLatestRedRunOnlyWhileTheLineIsStopped()
    {
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root, ["Security:Profile"] = "local", ["AllowedHosts"] = "*",
            }));
            builder.ConfigureServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton(new PostMergeRunStore(Path.Combine(_root, "post-merge"))));
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
            });
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var store = factory.Services.GetRequiredService<PostMergeRunStore>();
        var now = _clock.GetUtcNow();
        Seed("stopped", "Prepare failed", ("older", "red", [1]), ("latest", "red", [0, 1, 137]), ("after", "inconclusive", [1]));
        Seed("many", "Prepare failed", ("five", "red", [1, 1, 0, 1, 1, 1]));
        Seed("sorting", null, ("red", "red", [1]));

        var states = await client.GetFromJsonAsync<System.Text.Json.JsonElement[]>("/api/develop-states");

        var stopped = LastRed("stopped");
        Assert.Equal("latest", stopped.GetProperty("runId").GetString());
        Assert.Equal(new string('b', 40), stopped.GetProperty("tipSha").GetString());
        Assert.Equal(now.AddMinutes(-15), stopped.GetProperty("finishedAtUtc").GetDateTimeOffset());
        Assert.Equal(["command 1", "command 2"], Commands(stopped));
        Assert.Equal(2, stopped.GetProperty("failedCommandCount").GetInt32());
        var many = LastRed("many");
        Assert.Equal(["command 0", "command 1", "command 3"], Commands(many));
        Assert.Equal(5, many.GetProperty("failedCommandCount").GetInt32());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, LastRed("sorting").ValueKind);

        System.Text.Json.JsonElement LastRed(string name)
            => states!.Single(state => state.GetProperty("project").GetString() == name).GetProperty("lastRed");

        static string?[] Commands(System.Text.Json.JsonElement run)
            => run.GetProperty("failedCommands").EnumerateArray().Select(command => command.GetString()).ToArray();

        void Seed(string name, string? lineStop, params (string Id, string Status, int[] ExitCodes)[] receipts)
        {
            var path = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
            var project = registry.EnsureProjectForStorage(path, name, DefaultWorkspace.Id, _clock);
            for (var index = 0; index < receipts.Length; index++)
            {
                var (id, status, exitCodes) = receipts[index];
                var commands = exitCodes.Select((_, command) => $"command {command}").ToArray();
                var started = now.AddMinutes(-30 + index * 10);
                var run = new PostMergeRunRecord(id, name, "window", new string((char)('a' + index), 40), null,
                    null, null, 0, commands, [], "running", started, null);
                Assert.NotNull(store.Record(project.Id, run));
                Assert.NotNull(store.Record(project.Id, run with { Status = status, FinishedAtUtc = started.AddMinutes(5),
                    Verdicts = exitCodes.Select((exit, command) => new PostMergeCommandVerdict(commands[command], exit, false)).ToArray() }));
            }
            store.SetDevelopDisposition(project.Id, "red", lineStop);
        }
    }

    [Fact]
    public async Task Rt3ReceiptFieldsRoundTripAndOlderReceiptsStayValid()
    {
        // RT-3 (AGT-3988): per-test verdicts, focused-run durations, attribution
        // evidence and the envelope fingerprint pass the run route unchanged.
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root, ["Security:Profile"] = "local", ["AllowedHosts"] = "*",
            }));
            builder.ConfigureServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton(new PostMergeRunStore(Path.Combine(_root, "post-merge"))));
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
            });
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var path = Path.Combine(_root, "one");
        Directory.CreateDirectory(path);
        registry.EnsureProjectForStorage(path, "one", DefaultWorkspace.Id, _clock);
        factory.Services.GetRequiredService<ProjectSettingsService>().SetTestingStrategy("one", TestingStrategies.Fast);
        var now = _clock.GetUtcNow();
        var tip = new string('a', 40);
        var green = new string('c', 40);
        var point = new string('d', 40);
        var envelope = new PostMergeEnvelopeFingerprint("0123456789abcdef", "fedcba9876543210", "worker",
            "300000 100000", 3, "10.0.100", "runner-routine=1", 0.4, 1.25);
        var running = new PostMergeRunRecord("rt3", "one", "window", tip, green, now, now, 2,
            ["dotnet test runner.Tests/AgentRunner.Tests.csproj --no-build"], [], "running", now, null,
            StartLoadPerCore: 0.4, StartOccupiedSlots: 0) { Envelope = envelope with { PeakLoadPerCore = null } };
        (await client.PostAsJsonAsync("/api/runner/post-merge/projects/one/runs", running)).EnsureSuccessStatusCode();
        var test = new PostMergeTestVerdict("Runner.Tests.FeatureTests.Works", "runner-routine", "routine",
            [new(PostMergeRunPhases.Initial, PostMergeTestResults.Fail, null, tip),
             new(PostMergeRunPhases.Repeat, PostMergeTestResults.Fail, 812, tip),
             new(PostMergeRunPhases.Control, PostMergeTestResults.Pass, 790, green),
             new(PostMergeRunPhases.Bisect, PostMergeTestResults.Fail, 801, point)],
            PostMergeClassificationHints.Regression)
        {
            TestFile = "runner.Tests/FeatureTests.cs", CoveringFolders = ["runner/Services"], CoveringFallback = false,
        };
        var failure = new PostMergeFailureEvidence("fingerprint", [test.Test], "Failed Runner.Tests.FeatureTests.Works",
            ["runner/Feature.cs"], [point], point, true, false)
        {
            Attribution = new(green, ["pass", "pass"], [new(point, ["fail", "fail"], "fail") { ParentResults = ["pass", "pass"] }],
                PostMergeClassificationHints.Regression) { BuildCommand = "dotnet build runner.Tests/AgentRunner.Tests.csproj --no-restore" },
        };
        var diagnosticSecret = "sk-" + "proj-" + new string('x', 80);
        var terminal = running with
        {
            Status = "red", FinishedAtUtc = now.AddMinutes(9), Failure = failure, Envelope = envelope,
            Verdicts = [new(running.Commands[0], 1, false, "Failed Runner.Tests.FeatureTests.Works",
                [test.Test], [], true) { DurationMs = 61_000,
                    FailureMessages = new Dictionary<string, string> { [test.Test] = "Expected healthy. " + diagnosticSecret } }],
            TestVerdicts = [test],
            FocusedRuns = [new(PostMergeRunPhases.Repeat, tip, 1, 1, false, 812),
                new(PostMergeRunPhases.ControlBuild, green, 0, 0, false, 14_000),
                new(PostMergeRunPhases.Control, green, 1, 0, false, 790)],
        };
        // AGT-5506: a further red suite has the bounds and the redaction of the first failure.
        var further = new PostMergeFailureEvidence("nightly", ["Runner.Tests.Process"], "Failed " + diagnosticSecret, [], [], null, false, false)
            { SuiteId = "processes" };
        terminal = terminal with { FurtherFailures = [further] };
        foreach (var bad in new[]
                 {
                     terminal with { FurtherFailures = [further with { SuiteId = " " }] },
                     terminal with { FurtherFailures = [further with { LogExcerpt = new string('x', 2001) }] },
                     terminal with { Failure = null },
                 })
        {
            using var rejected = await client.PostAsJsonAsync("/api/runner/post-merge/projects/one/runs", bad);
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        var invalid = terminal with { TestVerdicts = [test with { ClassificationHint = "guess" }] };
        using (var rejected = await client.PostAsJsonAsync("/api/runner/post-merge/projects/one/runs", invalid))
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, rejected.StatusCode);
        using (var rejected = await client.PostAsJsonAsync("/api/runner/post-merge/projects/one/runs",
                   terminal with { FocusedRuns = [new(PostMergeRunPhases.Bisect, "not-a-sha", 1, 0, false, -1)] }))
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, rejected.StatusCode);
        using (var rejected = await client.PostAsJsonAsync("/api/runner/post-merge/projects/one/runs",
                   terminal with { Verdicts = [terminal.Verdicts[0] with
                       { FailureMessages = new Dictionary<string, string> { [test.Test] = new string('x', 2001) } }] }))
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, rejected.StatusCode);
        (await client.PostAsJsonAsync("/api/runner/post-merge/projects/one/runs", terminal)).EnsureSuccessStatusCode();

        var state = await client.GetFromJsonAsync<PostMergeProjectState>("/api/runner/post-merge/projects/one");
        var stored = state!.Runs.Single(run => run.Id == "rt3");
        Assert.Equal(["Runner.Tests.Process"], stored.FailureFor("processes")!.FailingTests);
        Assert.DoesNotContain(diagnosticSecret, stored.FailureFor("processes")!.LogExcerpt);
        Assert.Equal("fingerprint", stored.FailureFor("runner-routine")!.Fingerprint);
        Assert.Equal(envelope, stored.Envelope);
        Assert.Equal(61_000, stored.Verdicts[0].DurationMs);
        Assert.StartsWith("Expected healthy.", stored.Verdicts[0].FailureMessages![test.Test]);
        Assert.DoesNotContain(diagnosticSecret, stored.Verdicts[0].FailureMessages![test.Test]);
        var verdict = Assert.Single(stored.TestVerdicts!);
        Assert.Equal(test.Attempts, verdict.Attempts);
        Assert.Equal(["pass", "pass"], Assert.Single(stored.Failure!.Attribution!.Points).ParentResults);
        Assert.Equal(["runner/Services"], verdict.CoveringFolders);
        Assert.False(verdict.CoveringFallback);
        Assert.Equal("runner.Tests/FeatureTests.cs", verdict.TestFile);
        Assert.Equal(PostMergeClassificationHints.Regression, verdict.ClassificationHint);
        Assert.Equal(terminal.FocusedRuns, stored.FocusedRuns);
        var attribution = stored.Failure!.Attribution!;
        Assert.Equal(["pass", "pass"], attribution.ControlResults);
        Assert.Equal("fail", Assert.Single(attribution.Points).Verdict);
        Assert.Equal(failure.Attribution.BuildCommand, attribution.BuildCommand);

        // A receipt without any RT-3 field, as an older runner posts it, is still accepted.
        var old = new string('b', 40);
        const string started = "2026-11-22T03:30:00+00:00";
        foreach (var json in new[]
                 {
                     $$"""{"id":"old","project":"one","kind":"window","tipSha":"{{old}}","mergeCount":1,"commands":["dotnet test"],"verdicts":[],"status":"running","startedAtUtc":"{{started}}"}""",
                     $$"""{"id":"old","project":"one","kind":"window","tipSha":"{{old}}","mergeCount":1,"commands":["dotnet test"],"verdicts":[{"command":"dotnet test","exitCode":0,"timedOut":false}],"status":"green","startedAtUtc":"{{started}}","finishedAtUtc":"2026-11-22T03:40:00+00:00"}""",
                 })
        {
            using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("/api/runner/post-merge/projects/one/runs", content);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }
        var after = await client.GetFromJsonAsync<PostMergeProjectState>("/api/runner/post-merge/projects/one");
        var legacy = after!.Runs.Single(run => run.Id == "old");
        Assert.Equal("green", legacy.Status);
        Assert.Null(legacy.TestVerdicts);
        Assert.Null(legacy.Envelope);
        Assert.Null(legacy.Verdicts[0].DurationMs);
    }

    [Theory]
    [InlineData(@"/\runner/post-merge-posix")]
    [InlineData("///post-merge-posix")]
    [InlineData(@"////\runner/post-merge-posix")]
    public async Task PosixShardReceiptAcceptsPosixRootsAndLiteralBackslashes(string runDirectory)
    {
        using var factory = CreateIsolatedFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var path = Path.Combine(_root, "one");
        Directory.CreateDirectory(path);
        var project = factory.Services.GetRequiredService<ProjectRegistry>()
            .EnsureProjectForStorage(path, "one", DefaultWorkspace.Id, _clock);
        var store = factory.Services.GetRequiredService<PostMergeRunStore>();
        const string route = "/api/runner/post-merge/projects/one/runs";
        const string command = "dotnet test tests.csproj --no-build";
        var envelope = new PostMergeEnvelopeFingerprint("a", "b", "worker", null, 2, null, "tests=auto", null, null);
        var running = new PostMergeRunRecord("posix", "one", "nightly", new string('a', 40), null,
            null, null, 1, [command], [], "running", _clock.GetUtcNow(), null)
        {
            Envelope = envelope,
            SuiteSelection = new(["tests"], [], []) { SuiteCommands = new Dictionary<string, string> { ["tests"] = command } },
        };
        using (var started = await client.PostAsJsonAsync(route, running)) started.EnsureSuccessStatusCode();

        PostMergeRunRecord Receipt(string directory, string separator = "/", string firstIndex = "0") => running with
        {
            Status = "green",
            FinishedAtUtc = _clock.GetUtcNow(),
            Envelope = envelope with { ShardPlan = "tests=2" },
            Verdicts =
            [
                new($"{command} --settings '{directory}{separator}shard-{firstIndex}.runsettings'", 0, false) { SuiteId = "tests" },
                new($"{command} --settings '{directory}{separator}shard-1.runsettings'", 0, false) { SuiteId = "tests" },
            ],
        };
        foreach (var invalid in new[]
                 {
                     Receipt(runDirectory, separator: @"\"),
                     Receipt(runDirectory, firstIndex: "00"),
                     Receipt("//host/post-merge-posix"),
                 })
        {
            using var response = await client.PostAsJsonAsync(route, invalid);
            Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
            var state = store.Read(project.Id);
            Assert.Null(state.LastGreenSha);
            Assert.Equal(running.Id, state.ActiveRun?.Id);
        }
        var valid = Receipt(runDirectory);
        using (var accepted = await client.PostAsJsonAsync(route, valid)) accepted.EnsureSuccessStatusCode();
        using (var replay = await client.PostAsJsonAsync(route, valid)) replay.EnsureSuccessStatusCode();
        var settled = store.Read(project.Id);
        Assert.Equal(running.TipSha, settled.LastGreenSha);
        Assert.Null(settled.ActiveRun);
        Assert.Equal(valid.Verdicts, Assert.Single(settled.Runs).Verdicts);
    }

    [Fact]
    public async Task TerminalCoverageConflictsLeaveTheClaimAvailableForAnExactLegacyReceipt()
    {
        using var factory = CreateIsolatedFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var path = Path.Combine(_root, "one");
        Directory.CreateDirectory(path);
        var project = factory.Services.GetRequiredService<ProjectRegistry>()
            .EnsureProjectForStorage(path, "one", DefaultWorkspace.Id, _clock);
        var store = factory.Services.GetRequiredService<PostMergeRunStore>();
        const string route = "/api/runner/post-merge/projects/one/runs";
        var running = new PostMergeRunRecord("coverage", "one", "window", new string('a', 40), null,
            null, null, 1, ["build", "test"], [], "running", _clock.GetUtcNow(), null);
        using (var started = await client.PostAsJsonAsync(route, running)) started.EnsureSuccessStatusCode();
        var terminal = running with { Status = "green", FinishedAtUtc = _clock.GetUtcNow(),
            Verdicts = [new("build", 0, false), new("test", 0, false)] };
        foreach (var bad in new[]
                 {
                     terminal with { Commands = ["build"], Verdicts = [terminal.Verdicts[0]] },
                     terminal with { Verdicts = [terminal.Verdicts[0], terminal.Verdicts[0]] },
                     terminal with { Verdicts = [terminal.Verdicts[0], new("other", 0, false)] },
                     terminal with { Verdicts = [terminal.Verdicts[0]] },
                 })
        {
            using var response = await client.PostAsJsonAsync(route, bad);
            Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
            Assert.Null(store.Read(project.Id).LastGreenSha);
            Assert.Equal(running.Id, store.Read(project.Id).ActiveRun!.Id);
        }
        foreach (var bad in new[]
                 {
                     running with { Commands = ["build", "build"] },
                     running with { Commands = [" "] },
                     terminal with { Verdicts = [new(" ", 0, false)] },
                     running with { Commands = Enumerable.Range(0, 65).Select(index => "command-" + index).ToArray() },
                 })
        {
            using var response = await client.PostAsJsonAsync(route, bad);
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        }
        var malformed = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(terminal))!;
        malformed["Verdicts"] = new System.Text.Json.Nodes.JsonArray((System.Text.Json.Nodes.JsonNode?)null);
        using (var content = new StringContent(malformed.ToJsonString(), System.Text.Encoding.UTF8, "application/json"))
        using (var response = await client.PostAsync(route, content))
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        using (var accepted = await client.PostAsJsonAsync(route, terminal)) accepted.EnsureSuccessStatusCode();
        using (var replay = await client.PostAsJsonAsync(route, terminal)) replay.EnsureSuccessStatusCode();
        Assert.Equal(terminal.TipSha, store.Read(project.Id).LastGreenSha);
        Assert.Single(store.Read(project.Id).Runs);
        using var conflict = await client.PostAsJsonAsync(route, terminal with { Reason = "changed receipt" });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, conflict.StatusCode);

        // Receipts written before command evidence validation remain replayable.
        const string testCommand = "dotnet test tests.csproj --no-build";
        var sharded = terminal with
        {
            Commands = [testCommand],
            Envelope = new PostMergeEnvelopeFingerprint("a", "b", "worker", null, 2, null, "tests=2", null, null),
            SuiteSelection = new(["tests"], [], []) { SuiteCommands = new Dictionary<string, string> { ["tests"] = testCommand } },
            Verdicts =
            [
                new(testCommand + " --settings '/tmp/post-merge-coverage/shard-00.runsettings'", 0, false) { SuiteId = "tests" },
                new(testCommand + " --settings '/tmp/post-merge-coverage/shard-1.runsettings'", 0, false) { SuiteId = "tests" },
            ],
        };
        var legacyReceipts = new[]
        {
            (terminal with { Commands = ["build", "build"],
                Verdicts = [new("build", 0, false), new("build", 0, false)] }, System.Net.HttpStatusCode.Conflict),
            (terminal with { Commands = ["build", " "] }, System.Net.HttpStatusCode.BadRequest),
            (terminal with { Verdicts = [terminal.Verdicts[0], new(" ", 0, false)] }, System.Net.HttpStatusCode.BadRequest),
            (sharded, System.Net.HttpStatusCode.Conflict),
            (sharded with { Verdicts =
                [
                    new(testCommand + " --settings '//host/post-merge-coverage/shard-0.runsettings'", 0, false) { SuiteId = "tests" },
                    new(testCommand + " --settings '//host/post-merge-coverage/shard-1.runsettings'", 0, false) { SuiteId = "tests" },
                ] }, System.Net.HttpStatusCode.Conflict),
        };
        foreach (var (legacy, rejection) in legacyReceipts)
        {
            var persisted = store.Read(project.Id) with { Runs = [legacy] };
            var statePath = Path.Combine(_root, "post-merge", project.Id + ".json");
            File.WriteAllText(statePath,
                System.Text.Json.JsonSerializer.Serialize(persisted, System.Text.Json.JsonSerializerOptions.Web));
            using (var replay = await client.PostAsJsonAsync(route, legacy)) replay.EnsureSuccessStatusCode();
            using (var changed = await client.PostAsJsonAsync(route, legacy with { Reason = "changed legacy receipt" }))
                Assert.Equal(rejection, changed.StatusCode);
            using (var fresh = await client.PostAsJsonAsync(route, legacy with { Id = "new-receipt" }))
                Assert.Equal(rejection, fresh.StatusCode);
            var stored = store.Read(project.Id);
            Assert.Null(stored.ActiveRun);
            Assert.Equal(terminal.TipSha, stored.LastGreenSha);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(legacy),
                System.Text.Json.JsonSerializer.Serialize(Assert.Single(stored.Runs)));
        }
    }

    [Fact]
    public async Task Networked_post_merge_routes_apply_project_binding_before_reading_or_writing()
    {
        using var factory = CreateIsolatedFactory(networked: true);
        var one = Register(factory.Services, "alpha");
        var two = Register(factory.Services, "beta");
        using var bound = RunnerClient(factory, "bound", [one.Id], [RunnerScopes.Claim, RunnerScopes.Completion]);
        using var all = RunnerClient(factory, "all", [RunnerProjectBinding.AllProjects], [RunnerScopes.Claim]);
        const string collection = "/api/runner/post-merge/projects";
        var allowed = $"{collection}/{one.ShortCode}";
        var foreign = $"{collection}/{two.DisplayName}";
        var store = factory.Services.GetRequiredService<PostMergeRunStore>();
        factory.Services.GetRequiredService<MonolithGateStore>();
        var now = _clock.GetUtcNow();
        var pending = new PostMergeWindowObservation(new string('b', 40), now.AddHours(-1), now, 30, "waiting");
        store.ObserveWindow(two.Id, pending);
        var stateFile = Path.Combine(store.Root, two.Id + ".json");
        var original = File.ReadAllText(stateFile);
        var closing = new PostMergeWindowClosure(pending.TipSha, now, "no test definition");
        var run = new PostMergeRunRecord("foreign", two.DisplayName, "window", pending.TipSha, null, null, null,
            1, ["test"], [], "running", now, null);

        using (var response = await bound.GetAsync(foreign))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using (var response = await bound.PostAsJsonAsync(foreign + "/placement", pending))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using (var response = await bound.PostAsJsonAsync(foreign + "/close-window", closing))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using (var response = await bound.PostAsJsonAsync(foreign + "/window", pending with { ObservedAtUtc = now.AddMinutes(1) }))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using (var response = await bound.PostAsync(foreign + "/escalation-check", null))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using (var response = await bound.PostAsJsonAsync(foreign + "/runs", run))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(original, File.ReadAllText(stateFile));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, ".gate-subjects")));

        bound.DefaultRequestHeaders.Add(PostMergeClaimProtocol.InstanceHeader, "test-instance");
        all.DefaultRequestHeaders.Add(PostMergeClaimProtocol.InstanceHeader, "test-instance");
        Assert.Equal(one.Id, Assert.Single((await bound.GetFromJsonAsync<PostMergeProjectTarget[]>(collection))!).ProjectId);
        Assert.Equal(new[] { one.Id, two.Id }.Order(),
            (await all.GetFromJsonAsync<PostMergeProjectTarget[]>(collection))!.Select(project => project.ProjectId).Order());
        bound.DefaultRequestHeaders.Remove(PostMergeClaimProtocol.InstanceHeader);
        all.DefaultRequestHeaders.Remove(PostMergeClaimProtocol.InstanceHeader);

        using (var response = await bound.GetAsync(allowed))
            response.EnsureSuccessStatusCode();
        Assert.Equal(pending.TipSha,
            (await all.GetFromJsonAsync<PostMergeProjectState>(foreign))!.PendingWindow!.TipSha);
    }

    [Fact]
    public async Task Networked_receipts_require_the_current_gate_executor()
    {
        using var factory = CreateIsolatedFactory(networked: true);
        var project = Register(factory.Services, "alpha");
        string[] scopes = [RunnerScopes.Claim, RunnerScopes.Completion];
        using var executor = RunnerClient(factory, "executor", [project.Id], scopes, out var executorId, gateExecutor: true);
        using var peer = RunnerClient(factory, "peer", [project.Id], scopes);
        using var reader = RunnerClient(factory, "reader", [project.Id], [RunnerScopes.Claim]);
        var services = factory.Services;
        var now = _clock.GetUtcNow();
        var tip = new string('a', 40);
        var placement = await services.GetRequiredService<PostMergeGateScheduler>().PlaceAsync(
            project, tip, new(project.DisplayName, "develop", "window"), CancellationToken.None);
        Assert.True(placement.Executor == "gate", placement.Reason);
        var subject = Assert.IsType<string>(placement.SubjectId);
        var route = $"/api/runner/post-merge/projects/{project.Id}/runs";
        var running = new PostMergeRunRecord(subject, project.DisplayName, "window", tip, null, null, null,
            1, ["test"], [], "running", now, null) { ExecutionHost = "executor" };
        var terminal = running with { Status = "green", FinishedAtUtc = now, Verdicts = [new("test", 0, false)] };
        var store = services.GetRequiredService<PostMergeRunStore>();
        var stateFile = Path.Combine(store.Root, project.Id + ".json");
        var queued = File.ReadAllText(stateFile);

        using (var response = await executor.PostAsJsonAsync(route, running))
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using (var response = await reader.PostAsJsonAsync(route, running))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(queued, File.ReadAllText(stateFile));

        var gate = services.GetRequiredService<MonolithGateStore>()
            .Claim(new(executorId, "test-instance"));
        Assert.Equal(subject, gate.Subject?.SubjectId);
        using (var response = await executor.PostAsJsonAsync(route, running with { TipSha = new string('b', 40) }))
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using (var response = await peer.PostAsJsonAsync(route, running))
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(queued, File.ReadAllText(stateFile));

        using (var response = await executor.PostAsJsonAsync(route, running)) response.EnsureSuccessStatusCode();
        var active = File.ReadAllText(stateFile);
        using (var response = await peer.PostAsJsonAsync(route, terminal))
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using (var response = await executor.PostAsJsonAsync(route, terminal with { Verdicts = [] }))
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(active, File.ReadAllText(stateFile));

        using (var response = await executor.PostAsJsonAsync(route, terminal)) response.EnsureSuccessStatusCode();
        using (var response = await executor.PostAsJsonAsync(route, terminal)) response.EnsureSuccessStatusCode();
        var finished = File.ReadAllText(stateFile);
        _clock.Advance(TimeSpan.FromSeconds(121));
        using (var response = await executor.PostAsJsonAsync(route, terminal))
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(finished, File.ReadAllText(stateFile));
        Assert.Equal(tip, store.Read(project.Id).LastGreenSha);
        Assert.Single(store.Read(project.Id).Runs);
    }

    [Fact]
    public async Task Container_evidence_is_validated_before_storage_and_redelivery_preserves_the_memory_failure()
    {
        using var factory = CreateIsolatedFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var project = Register(factory.Services, "container");
        var route = $"/api/runner/post-merge/projects/{project.Id}/runs";
        var store = factory.Services.GetRequiredService<PostMergeRunStore>();
        var memory = new TestMemoryEvidence(4096, null, null, 0, 0)
        {
            LowEvents = 0, MaxEvents = 5, OomEvents = 2, OomKills = 1, OomGroupKills = 0,
            PartialStallMicroseconds = 14, ContainerLifetimePeakBytes = 4096, SampledRunPeakBytes = 3840,
        };
        var envelope = new PostMergeEnvelopeFingerprint("0123456789abcdef", "fedcba9876543210", "container",
            null, 3, null, "suite=1", null, null) { Memory = memory };
        var start = new PostMergeRunRecord("container", project.DisplayName, "window", new string('a', 40),
            null, null, null, 1, ["test"], [], "running", _clock.GetUtcNow(), null)
        {
            Envelope = envelope,
        };
        using (var invalid = await client.PostAsJsonAsync(route, start with
            { Envelope = envelope with { Memory = memory with { ContainerLifetimePeakBytes = -1 } } }))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Null(store.Read(project.Id).ActiveRun);
        using (var response = await client.PostAsJsonAsync(route, start)) response.EnsureSuccessStatusCode();

        var command = new PostMergeCommandMemory(new string('f', 64), 137, false, memory);
        var terminal = start with
        {
            Status = "red", FinishedAtUtc = _clock.GetUtcNow(), Verdicts = [new("test", 137, false)],
            CommandMemory = [command], ReferenceEnvelope = envelope,
        };
        foreach (var invalid in new[]
        {
            terminal with { CommandMemory = [command with { Memory = memory with { OomKills = -1 } }] },
            terminal with { CommandMemory = [command with { Memory = memory with { SampledRunPeakBytes = -1 } }] },
            terminal with { ReferenceEnvelope = envelope with { Memory = memory with { PartialStallMicroseconds = -1 } } },
        })
        {
            using var rejected = await client.PostAsJsonAsync(route, invalid);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal(start.Id, store.Read(project.Id).ActiveRun!.Id);
            Assert.Empty(store.Read(project.Id).Runs);
        }

        for (var delivery = 0; delivery < 2; delivery++)
        {
            using var response = await client.PostAsJsonAsync(route, terminal);
            response.EnsureSuccessStatusCode();
            var state = (await response.Content.ReadFromJsonAsync<PostMergeProjectState>())!;
            var stored = Assert.Single(state.Runs);
            Assert.Equal("inconclusive", stored.Status);
            Assert.Contains("kernel OOM kill", stored.Reason);
            Assert.Equal(envelope, stored.Envelope);
            Assert.Equal(envelope, stored.ReferenceEnvelope);
            Assert.Equal(command, Assert.Single(stored.CommandMemory!));
            Assert.Null(state.ActiveRun);
            Assert.Null(state.LineStop);
        }
    }

    [Fact]
    public async Task Failed_throttled_receipt_survives_http_replay_without_stopping_develop()
    {
        using var factory = CreateIsolatedFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var project = Register(factory.Services, "pressure");
        var route = $"/api/runner/post-merge/projects/{project.Id}/runs";
        var started = new PostMergeRunRecord("pressure", project.DisplayName, "window", new string('a', 40),
            null, null, null, 1, ["test"], [], "running", _clock.GetUtcNow(), null);
        using (var response = await client.PostAsJsonAsync(route, started)) response.EnsureSuccessStatusCode();
        var sample = new TestMemoryEvidence(1000, 900, 948, 15, 20_000_000);
        var command = new PostMergeCommandMemory(new string('f', 64), 1, false, sample);
        var terminal = started with
        {
            Status = "red", FinishedAtUtc = _clock.GetUtcNow(), Verdicts = [new("test", 1, false)],
            CommandMemory = [command],
            Envelope = new("0123456789abcdef", "fedcba9876543210", "worker", null, 3, null, "suite=1", null, null)
                { Memory = sample },
        };
        using (var invalid = await client.PostAsJsonAsync(route, terminal with
            { CommandMemory = [command with { Memory = sample with { HighEvents = -1 } }] }))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        for (var delivery = 0; delivery < 2; delivery++)
        {
            using var response = await client.PostAsJsonAsync(route, terminal);
            response.EnsureSuccessStatusCode();
            var state = (await response.Content.ReadFromJsonAsync<PostMergeProjectState>())!;
            var stored = Assert.Single(state.Runs);
            Assert.Equal("inconclusive", stored.Status);
            Assert.Equal("inconclusive", state.DevelopState);
            Assert.Equal(sample, stored.Envelope!.Memory);
            Assert.Equal(command, Assert.Single(stored.CommandMemory!));
            Assert.Contains("20.000 s", state.InconclusiveReason);
            Assert.Null(state.LineStop);
            Assert.Empty(state.Incidents ?? []);
            Assert.Empty(state.Quarantines);
        }
    }

    [Fact]
    public async Task HostWithoutAnEnvelopeCannotDiscoverClaimOrRenewAndItsReceiptIsInconclusive()
    {
        using var factory = CreateIsolatedFactory(networked: true);
        var project = Register(factory.Services, "envelope");
        var hosts = factory.Services.GetRequiredService<V1ReviewExecutorRegistry>();
        using var runner = RunnerClient(factory, "coding", [project.Id],
            [RunnerScopes.Claim, RunnerScopes.Lease, RunnerScopes.Completion], out var runnerId);
        runner.DefaultRequestHeaders.Add(PostMergeClaimProtocol.InstanceHeader, "test-instance");
        const string discovery = "/api/runner/post-merge/projects";
        var route = $"{discovery}/{project.Id}";
        var target = Assert.Single((await runner.GetFromJsonAsync<PostMergeProjectTarget[]>(discovery))!);
        var tip = new string('a', 40);
        var request = new PostMergeClaimRequest(target.RepositoryUrl, target.Branch, tip, 0, 0.1);
        using var claimed = await runner.PostAsJsonAsync(route + "/claim", request);
        claimed.EnsureSuccessStatusCode();
        var grant = (await claimed.Content.ReadFromJsonAsync<PostMergeGrant>())!;
        runner.DefaultRequestHeaders.Add(PostMergeClaimProtocol.GrantHeader, grant.Id);
        var start = new PostMergeRunRecord("envelope", project.DisplayName, "window", tip, null, null, null, 1,
            ["test"], [], "running", _clock.GetUtcNow(), null);
        using (var started = await runner.PostAsJsonAsync(route + "/runs", start)) started.EnsureSuccessStatusCode();

        hosts.AdvertiseCapabilities(runnerId, new CapabilityAdvertisementRequest(runnerId, "test-instance",
            CapabilityProtocol.CurrentSchemaVersion, _clock.GetUtcNow().UtcDateTime, 180, 2,
            [new(CapabilityProtocol.CodingExecutor, "executor", Identity: "coding"),
             new(CapabilityProtocol.CodingPostMerge, "executor", "unavailable", Detail: PostMergeClaimProtocol.EnvelopeUnavailable)]));
        Assert.Empty((await runner.GetFromJsonAsync<PostMergeProjectTarget[]>(discovery))!);
        var capability = Assert.Single(Assert.Single(hosts.ListCapabilitySnapshots()).Capabilities,
            item => item.Key == CapabilityProtocol.CodingPostMerge);
        Assert.Equal(PostMergeClaimProtocol.EnvelopeUnavailable, capability.Detail);
        using (var denied = await runner.PostAsJsonAsync(route + "/claim", request with { PlacementOnly = true }))
        {
            Assert.Equal(HttpStatusCode.NoContent, denied.StatusCode);
            Assert.Equal(PostMergeClaimProtocol.EnvelopeUnavailable, Assert.Single(denied.Headers.GetValues(PostMergeClaimProtocol.RefusalHeader)));
        }
        using (var denied = await runner.PostAsync(route + "/grant", null))
        {
            Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
            Assert.Equal(PostMergeClaimProtocol.EnvelopeUnavailable, Assert.Single(denied.Headers.GetValues(PostMergeClaimProtocol.RefusalHeader)));
        }

        var red = start with { Status = "red", FinishedAtUtc = _clock.GetUtcNow(), Verdicts = [new("test", 1, false)] };
        for (var delivery = 0; delivery < 2; delivery++)
        {
            using var posted = await runner.PostAsJsonAsync(route + "/runs", red);
            posted.EnsureSuccessStatusCode();
            var state = (await posted.Content.ReadFromJsonAsync<PostMergeProjectState>())!;
            Assert.Equal("inconclusive", state.DevelopState);
            Assert.Equal("Run had no reference envelope.", state.InconclusiveReason);
            Assert.Null(state.LineStop);
            Assert.Empty(state.Incidents!);
            var measurement = Assert.Single(state.Runs);
            Assert.Equal("inconclusive", measurement.Status);
            Assert.True(measurement.HostEnvelopeUnavailable);
            Assert.Equal("red", Assert.Single(factory.Services.GetRequiredService<PostMergeRunStore>()
                .ReadReceiptEvidence(project.Id).Runs).Status);
        }
        using var released = await runner.PostAsync(route + "/grant?release=true", null);
        Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);
    }

    /// <summary>
    /// AGT-5652: a busy host may deliver the terminal result of its own active run with a
    /// placement-only grant, also before the takeover bound. Every other run write stays refused.
    /// </summary>
    [Fact]
    public async Task PlacementOnlyGrantSettlesOnlyTheActiveRunOfItsHostAndCustody()
    {
        using var factory = CreateIsolatedFactory(networked: true);
        var project = Register(factory.Services, "settle");
        var store = factory.Services.GetRequiredService<PostMergeRunStore>();
        var hostIds = new List<string>();
        using var host = Coding("busy-host");
        using var peer = Coding("other-host");
        var route = $"/api/runner/post-merge/projects/{project.Id}";
        var target = Assert.Single((await host.GetFromJsonAsync<PostMergeProjectTarget[]>("/api/runner/post-merge/projects"))!);
        var owner = Guid.NewGuid().ToString("N");
        var request = new PostMergeClaimRequest(target.RepositoryUrl, target.Branch, new string('a', 40), 0, 0.1);
        var running = new PostMergeRunRecord("interrupted", project.DisplayName, "nightly", request.ReadTip, null, null, null, 1,
            ["test"], [], "running", _clock.GetUtcNow(), null);
        await GrantAsync(host, request, placementOnly: false);
        Assert.Equal(HttpStatusCode.OK, await PostAsync(host, running, owner, 0));
        await ReleaseAsync(host);

        // Without the custody owner the claim keeps waiting for the active run.
        var busy = request with { PlacementOnly = true };
        using (var refused = await peer.PostAsJsonAsync(route + "/claim", busy with { RecoveryOwner = owner }))
            Assert.Equal(HttpStatusCode.NoContent, refused.StatusCode);
        using (var refused = await host.PostAsJsonAsync(route + "/claim", busy))
            Assert.Equal(HttpStatusCode.NoContent, refused.StatusCode);
        await GrantAsync(host, busy with { RecoveryOwner = owner }, placementOnly: true);

        var terminal = running with { Status = "inconclusive", FinishedAtUtc = _clock.GetUtcNow(), Reason = "grant renewal failed" };
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync(host, terminal, Guid.NewGuid().ToString("N"), 1));
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync(host, terminal, owner, 2));
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync(host, terminal, owner, 0));
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync(host, terminal with { Id = "another" }, owner, 1));
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync(host, terminal with { Status = "skipped" }, owner, 1));
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync(host, running, owner, 1));
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync(host, running, owner, 1, "renew"));
        Assert.Equal("interrupted", store.Read(project.Id).ActiveRun!.Id);
        Assert.Empty(store.Read(project.Id).Runs);

        Assert.Equal(HttpStatusCode.OK, await PostAsync(host, terminal, owner, 1));
        var state = store.Read(project.Id);
        Assert.Null(state.ActiveRun);
        Assert.Equal("inconclusive", Assert.Single(state.Runs).Status);
        await ReleaseAsync(host);

        // A run of another host is not this host's to settle, even with matching custody.
        await GrantAsync(peer, request, placementOnly: false);
        Assert.Equal(HttpStatusCode.OK, await PostAsync(peer, running with { Id = "foreign" }, owner, 0));
        await ReleaseAsync(peer);
        _clock.Advance(TimeSpan.FromHours(15));
        foreach (var id in hostIds) Advertise(factory, id, null);
        await GrantAsync(host, busy, placementOnly: true);
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync(host, terminal with { Id = "foreign" }, owner, 1));
        Assert.Equal("foreign", store.Read(project.Id).ActiveRun!.Id);

        HttpClient Coding(string name)
        {
            var client = RunnerClient(factory, name, [project.Id],
                [RunnerScopes.Claim, RunnerScopes.Lease, RunnerScopes.Completion], out var id);
            hostIds.Add(id);
            client.DefaultRequestHeaders.Add(PostMergeClaimProtocol.InstanceHeader, "test-instance");
            return client;
        }

        async Task GrantAsync(HttpClient client, PostMergeClaimRequest claim, bool placementOnly)
        {
            using var response = await client.PostAsJsonAsync(route + "/claim", claim);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var grant = (await response.Content.ReadFromJsonAsync<PostMergeGrant>())!;
            Assert.Equal(placementOnly, grant.PlacementOnly);
            client.DefaultRequestHeaders.Remove(PostMergeClaimProtocol.GrantHeader);
            client.DefaultRequestHeaders.Add(PostMergeClaimProtocol.GrantHeader, grant.Id);
        }

        async Task ReleaseAsync(HttpClient client)
        {
            using var released = await client.PostAsync(route + "/grant?release=true", null);
            Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);
        }

        async Task<HttpStatusCode> PostAsync(HttpClient client, PostMergeRunRecord run, string custodyOwner, long fence,
            string? operation = null)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, route + "/runs") { Content = JsonContent.Create(run) };
            message.Headers.Add("X-Post-Merge-Owner", custodyOwner);
            message.Headers.Add("X-Post-Merge-Fence", fence.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (operation is not null) message.Headers.Add("X-Post-Merge-Operation", operation);
            using var response = await client.SendAsync(message);
            return response.StatusCode;
        }
    }

    /// <summary>AGT-5583: a dedicated host's request keeps the window from other hosts for five minutes.</summary>
    [Fact]
    public async Task DedicatedHostKeepsTheWindowFromOtherHostsForFiveMinutesAfterItsLastRequest()
    {
        using var factory = CreateIsolatedFactory(networked: true);
        var project = Register(factory.Services, "dedicated");
        var store = factory.Services.GetRequiredService<PostMergeRunStore>();
        using var heavy = Coding("heavy-host", out var heavyId);
        using var normal = Coding("normal-host", out var normalId);
        var route = $"/api/runner/post-merge/projects/{project.Id}";
        var tip = new string('a', 40);
        var request = new PostMergeClaimRequest("https://example.invalid/dedicated.git",
            Assert.Single((await normal.GetFromJsonAsync<PostMergeProjectTarget[]>("/api/runner/post-merge/projects"))!).Branch, tip, 0, 0.1);
        var asking = request with { Dedicated = true, MaxLoadPerCore = 1.5, PlacementOnly = true };
        var observation = new PostMergeWindowObservation(tip, _clock.GetUtcNow().AddHours(-1), _clock.GetUtcNow(), 30, null);
        store.ObserveWindow(project.Id, observation with { AdmissionReason = "load/core 0.60, above the limit of 0.50" });
        const string wait = "window waits for dedicated host heavy-host";

        await GrantAsync(heavy, asking);
        await ReleaseAsync(heavy);
        await RefusedAsync();
        Assert.Equal(wait, store.Read(project.Id).PendingWindow!.AdmissionReason);

        // The dedicated host's own condition says more and stays; the state then names load, memory or slot.
        foreach (var reason in new[] { "load/core 1.65, above the limit of 1.50", "memory available 10%",
                     "coding slots 5/5 in use, no free coding slot",
                     "container is busy: 2 coding cards running, the check needs an empty container" })
        {
            await GrantAsync(heavy, asking);
            using (var observed = await heavy.PostAsJsonAsync(route + "/window", observation with { AdmissionReason = reason, HostId = "forged" }))
                observed.EnsureSuccessStatusCode();
            var state = (await heavy.GetFromJsonAsync<PostMergeProjectState>(route))!;
            Assert.Equal((reason, "heavy-host"), (state.PendingWindow!.AdmissionReason, state.PendingWindow.HostId));
            await ReleaseAsync(heavy);
            await RefusedAsync();
            Assert.Equal(reason, store.Read(project.Id).PendingWindow!.AdmissionReason);
        }

        // A held window counts as a request with each renewal.
        await GrantAsync(heavy, asking);
        Advance(TimeSpan.FromMinutes(2));
        using (var renewed = await heavy.PostAsync(route + "/grant", null)) renewed.EnsureSuccessStatusCode();
        await ReleaseAsync(heavy);
        Advance(TimeSpan.FromMinutes(5));
        await RefusedAsync();
        Advance(TimeSpan.FromSeconds(1));
        await GrantAsync(normal, request);
        await ReleaseAsync(normal);

        // A busy container yields with a placement-only claim on the same window.
        await GrantAsync(heavy, asking);
        await ReleaseAsync(heavy);
        await RefusedAsync();
        await GrantAsync(heavy, asking with { Dedicated = false, OccupiedSlots = 2 });
        await ReleaseAsync(heavy);
        await GrantAsync(normal, request);
        await ReleaseAsync(normal);

        // Without the option the same host no longer keeps the window.
        await GrantAsync(heavy, asking);
        await ReleaseAsync(heavy);
        await RefusedAsync();
        await GrantAsync(heavy, request);
        await ReleaseAsync(heavy);
        await GrantAsync(normal, request);

        HttpClient Coding(string name, out string id)
        {
            var client = RunnerClient(factory, name, [project.Id],
                [RunnerScopes.Claim, RunnerScopes.Lease, RunnerScopes.Completion], out id);
            client.DefaultRequestHeaders.Add(PostMergeClaimProtocol.InstanceHeader, "test-instance");
            return client;
        }

        void Advance(TimeSpan time)
        {
            _clock.Advance(time);
            foreach (var id in new[] { heavyId, normalId }) Advertise(factory, id, null);
        }

        async Task RefusedAsync()
        {
            using var refused = await normal.PostAsJsonAsync(route + "/claim", request);
            Assert.Equal(HttpStatusCode.NoContent, refused.StatusCode);
            Assert.Equal(wait, Assert.Single(refused.Headers.GetValues(PostMergeClaimProtocol.RefusalHeader)));
        }

        async Task GrantAsync(HttpClient client, PostMergeClaimRequest claim)
        {
            using var response = await client.PostAsJsonAsync(route + "/claim", claim);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var grant = (await response.Content.ReadFromJsonAsync<PostMergeGrant>())!;
            client.DefaultRequestHeaders.Remove(PostMergeClaimProtocol.GrantHeader);
            client.DefaultRequestHeaders.Add(PostMergeClaimProtocol.GrantHeader, grant.Id);
        }

        async Task ReleaseAsync(HttpClient client)
        {
            using var released = await client.PostAsync(route + "/grant?release=true", null);
            Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);
        }
    }

    /// <summary>AGT-5701: a drained dedicated host gives a waiting window free, and a resumed one can claim again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DrainedDedicatedHostLeavesTheWindowToAnotherHostUntilItIsResumed(bool drainedHostClaimsFirst)
    {
        using var factory = CreateIsolatedFactory(networked: true);
        var fixture = await DrainFixture.CreateAsync(this, factory);
        using var heavy = fixture.Heavy;
        using var normal = fixture.Normal;
        await fixture.GrantAsync(heavy, fixture.Asking);
        using (var observed = await heavy.PostAsJsonAsync(fixture.Route + "/window",
                   fixture.Observation with { AdmissionReason = "window waits for dedicated host heavy-host: run of PROJ-003 active" }))
            observed.EnsureSuccessStatusCode();
        await fixture.ReleaseAsync(heavy);
        await fixture.RefusedAsync(normal, fixture.Request, "window waits for dedicated host heavy-host");

        fixture.Drain();
        if (drainedHostClaimsFirst)
        {
            // An invalid claim is refused before it changes anything.
            await fixture.RefusedAsync(heavy, fixture.Asking with { ReadTip = "" },
                "Claim does not match the discovered target or probe requirements.");
            Assert.NotNull(fixture.Store.ReadDedicatedRequest(fixture.Project.Id));
            await fixture.RefusedAsync(heavy, fixture.Asking, "runner is drained");
            AssertLeft();
        }
        await fixture.GrantAsync(normal, fixture.Request);
        AssertLeft();
        await fixture.ReleaseAsync(normal);

        Assert.NotNull(factory.Services.GetRequiredService<ClientIdentityStore>().ResumeDrain(fixture.HeavyId));
        await fixture.GrantAsync(heavy, fixture.Asking);
        Assert.Equal(fixture.HeavyId, fixture.Store.ReadDedicatedRequest(fixture.Project.Id)!.RunnerId);

        void AssertLeft()
        {
            Assert.Null(fixture.Store.ReadDedicatedRequest(fixture.Project.Id));
            var pending = fixture.Store.Read(fixture.Project.Id).PendingWindow!;
            Assert.Equal(("window waits for an available host", (string?)null), (pending.AdmissionReason, pending.HostId));
        }
    }

    /// <summary>AGT-5701: a drain lets the running check finish: renewal, recovery and result delivery.</summary>
    [Fact]
    public async Task DrainedHostFinishesItsRunningCheckAndTakesNoFurtherWindow()
    {
        using var factory = CreateIsolatedFactory(networked: true);
        var fixture = await DrainFixture.CreateAsync(this, factory);
        using var heavy = fixture.Heavy;
        using var normal = fixture.Normal;
        var asking = fixture.Asking with { PlacementOnly = false };
        var owner = Guid.NewGuid().ToString("N");
        var running = new PostMergeRunRecord("running-check", fixture.Project.DisplayName, "window", asking.ReadTip, null, null, null, 1,
            ["test"], [], "running", _clock.GetUtcNow(), null);
        await fixture.GrantAsync(heavy, asking);
        Assert.Equal(HttpStatusCode.OK, await PostAsync(running, 0));

        fixture.Drain();
        using (var renewed = await heavy.PostAsync(fixture.Route + "/grant", null)) renewed.EnsureSuccessStatusCode();
        Assert.Null(fixture.Store.ReadDedicatedRequest(fixture.Project.Id));
        Assert.Equal(HttpStatusCode.OK, await PostAsync(running, 1, "renew"));

        // A restarted daemon has lost its grant and recovers the run as custody owner.
        await fixture.ReleaseAsync(heavy);
        await fixture.RefusedAsync(heavy, asking, "runner is drained");
        await fixture.GrantAsync(heavy, asking with { RecoveryOwner = owner });
        Assert.Null(fixture.Store.ReadDedicatedRequest(fixture.Project.Id));
        var terminal = running with { Status = "green", FinishedAtUtc = _clock.GetUtcNow(), Verdicts = [new("test", 0, false)] };
        Assert.Equal(HttpStatusCode.OK, await PostAsync(terminal, 1));
        Assert.Equal("green", Assert.Single(fixture.Store.Read(fixture.Project.Id).Runs).Status);

        // The grant is still live, but without a running check it opens no further window.
        await fixture.RefusedAsync(heavy, asking with { RecoveryOwner = owner }, "runner is drained");
        await fixture.ReleaseAsync(heavy);
        await fixture.GrantAsync(normal, fixture.Request);

        async Task<HttpStatusCode> PostAsync(PostMergeRunRecord run, long fence, string? operation = null)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, fixture.Route + "/runs") { Content = JsonContent.Create(run) };
            message.Headers.Add("X-Post-Merge-Owner", owner);
            message.Headers.Add("X-Post-Merge-Fence", fence.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (operation is not null) message.Headers.Add("X-Post-Merge-Operation", operation);
            using var response = await heavy.SendAsync(message);
            return response.StatusCode;
        }
    }

    /// <summary>AGT-5701: a drain that comes after the claim still stops the gate placement and the start.</summary>
    [Fact]
    public async Task DrainedHostCannotPlaceAWindowOnAGate()
    {
        using var factory = CreateIsolatedFactory(networked: true);
        var fixture = await DrainFixture.CreateAsync(this, factory);
        using var heavy = fixture.Heavy;
        using var normal = fixture.Normal;
        await fixture.GrantAsync(heavy, fixture.Asking);
        using (var placed = await heavy.PostAsJsonAsync(fixture.Route + "/placement", fixture.Observation))
            placed.EnsureSuccessStatusCode();

        fixture.Drain();
        using (var refused = await heavy.PostAsJsonAsync(fixture.Route + "/placement", fixture.Observation))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Equal("runner is drained", Assert.Single(refused.Headers.GetValues(PostMergeClaimProtocol.RefusalHeader)));
        }
        Assert.Null(fixture.Store.ReadDedicatedRequest(fixture.Project.Id));
        await fixture.ReleaseAsync(heavy);
        await fixture.GrantAsync(normal, fixture.Request);
        using var peer = await normal.PostAsJsonAsync(fixture.Route + "/placement", fixture.Observation);
        peer.EnsureSuccessStatusCode();
    }

    private sealed record DrainFixture(WebApplicationFactory<Program> Factory, ProjectRecord Project, PostMergeRunStore Store,
        HttpClient Heavy, string HeavyId, HttpClient Normal, PostMergeClaimRequest Request, PostMergeWindowObservation Observation)
    {
        public string Route => $"/api/runner/post-merge/projects/{Project.Id}";
        public PostMergeClaimRequest Asking => Request with { Dedicated = true, PlacementOnly = true };

        public static async Task<DrainFixture> CreateAsync(PostMergeHostEndpointsTests test, WebApplicationFactory<Program> factory)
        {
            var project = test.Register(factory.Services, "drained");
            string[] scopes = [RunnerScopes.Claim, RunnerScopes.Lease, RunnerScopes.Completion];
            var heavy = RunnerClient(factory, "heavy-host", [project.Id], scopes, out var heavyId);
            var normal = RunnerClient(factory, "normal-host", [project.Id], scopes, out _);
            foreach (var client in new[] { heavy, normal })
                client.DefaultRequestHeaders.Add(PostMergeClaimProtocol.InstanceHeader, "test-instance");
            factory.Services.GetRequiredService<ClientIdentityStore>().EnsureEnrolledRunner(heavyId, "heavy-host");
            var target = Assert.Single((await normal.GetFromJsonAsync<PostMergeProjectTarget[]>("/api/runner/post-merge/projects"))!);
            var tip = new string('a', 40);
            var now = test._clock.GetUtcNow();
            return new(factory, project, factory.Services.GetRequiredService<PostMergeRunStore>(), heavy, heavyId, normal,
                new(target.RepositoryUrl, target.Branch, tip, 0, 0.1), new(tip, now.AddHours(-1), now, 30, null));
        }

        public void Drain()
            => Assert.NotNull(Factory.Services.GetRequiredService<ClientIdentityStore>().RequestDrain(HeavyId, retireAfterDrain: false));

        public async Task RefusedAsync(HttpClient client, PostMergeClaimRequest claim, string reason)
        {
            using var refused = await client.PostAsJsonAsync(Route + "/claim", claim);
            Assert.Equal(HttpStatusCode.NoContent, refused.StatusCode);
            Assert.Equal(reason, Assert.Single(refused.Headers.GetValues(PostMergeClaimProtocol.RefusalHeader)));
        }

        public async Task GrantAsync(HttpClient client, PostMergeClaimRequest claim)
        {
            using var response = await client.PostAsJsonAsync(Route + "/claim", claim);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var grant = (await response.Content.ReadFromJsonAsync<PostMergeGrant>())!;
            client.DefaultRequestHeaders.Remove(PostMergeClaimProtocol.GrantHeader);
            client.DefaultRequestHeaders.Add(PostMergeClaimProtocol.GrantHeader, grant.Id);
        }

        public async Task ReleaseAsync(HttpClient client)
        {
            using var released = await client.PostAsync(Route + "/grant?release=true", null);
            Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);
        }
    }

    /// <summary>AGT-5583: Studio admits execution against the claiming host's own limit, also above the coding claim gate.</summary>
    [Theory]
    [InlineData(1.2, null, null, false)]
    [InlineData(1.2, 1.5, null, true)]
    [InlineData(1.6, 1.5, null, false)]
    [InlineData(1.2, 4.1, null, false)]
    [InlineData(1.8, 2.0, ClaimGateReasons.Load, true)]
    [InlineData(1.2, 1.4, ClaimGateReasons.Load, false)]
    [InlineData(1.8, 2.0, ClaimGateReasons.MemoryAvailable, false)]
    public async Task ExecutionGrantUsesTheLoadLimitOfTheClaimingHost(double load, double? limit, string? closedGate, bool granted)
    {
        using var factory = CreateIsolatedFactory(networked: true);
        var project = Register(factory.Services, "limit");
        using var runner = RunnerClient(factory, "heavy-host", [project.Id], [RunnerScopes.Claim], out var runnerId);
        runner.DefaultRequestHeaders.Add(PostMergeClaimProtocol.InstanceHeader, "test-instance");
        if (closedGate is not null)
            Advertise(factory, runnerId, new ClaimLoadGateDto("closed", load, 1.5, 300, null, 0, Reason: closedGate));
        var target = Assert.Single((await runner.GetFromJsonAsync<PostMergeProjectTarget[]>("/api/runner/post-merge/projects"))!);
        using var claimed = await runner.PostAsJsonAsync($"/api/runner/post-merge/projects/{project.Id}/claim",
            new PostMergeClaimRequest(target.RepositoryUrl, target.Branch, new string('a', 40), 0, load) { MaxLoadPerCore = limit });
        Assert.Equal(granted ? HttpStatusCode.OK : HttpStatusCode.NoContent, claimed.StatusCode);
    }

    private static void Advertise(WebApplicationFactory<Program> factory, string runnerId, ClaimLoadGateDto? gate)
    {
        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        factory.Services.GetRequiredService<V1ReviewExecutorRegistry>().AdvertiseCapabilities(runnerId,
            new CapabilityAdvertisementRequest(runnerId, "test-instance", CapabilityProtocol.CurrentSchemaVersion, now, 180, now.Ticks,
                [new(CapabilityProtocol.CodingExecutor, "executor", Identity: "coding"),
                 new(CapabilityProtocol.CodingPostMerge, "executor", "ready")],
                Telemetry: gate is null ? null : new HostTelemetrySnapshotDto(now, null, null, null, null, null, null, null,
                    null, null, null, 4, 0, ClaimLoadGate: gate)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task PlanningTickWithdrawsAStoredLineStopOnlyWhenAllItsEvidenceLackedAnEnvelope(
        bool validEvidence, bool laterUnrelatedReceipt)
    {
        using var factory = CreateIsolatedFactory();
        var project = Register(factory.Services, "stored-evidence");
        var store = factory.Services.GetRequiredService<PostMergeRunStore>();
        const string test = "Example.Tests.BaseTests.Fail";
        var now = _clock.GetUtcNow();
        var tip = new string('b', 40);
        var red = new PostMergeRunRecord("invalid", project.DisplayName, "window", tip, new string('a', 40),
            now, now, 1, ["test"], [new("test", 1, false,
                FailedTests: ["OrchestratorApi.Tests.TestEnvelopeCanaryTests.Test_process_has_the_declared_envelope", test])],
            "red", now, now)
        {
            TestVerdicts = [new(test, "base", "base", [new("initial", "fail", null, tip)], "ambiguous")],
        };
        var firstRed = validEvidence ? now.AddMinutes(-10) : now;
        PostMergeRunRecord[] runs = validEvidence
            ? [red with { Id = "valid", StartedAtUtc = firstRed, FinishedAtUtc = firstRed, Verdicts = [new("test", 1, false)] }, red]
            : [red];
        if (laterUnrelatedReceipt)
            runs = [.. runs, red with { Id = "unrelated", Status = "inconclusive", Verdicts = [], TestVerdicts = null,
                FinishedAtUtc = now.AddSeconds(1) }];
        const string stop = "Build, prepare or a base test failed twice in the reference envelope.";
        var incident = new PostMergeIncident("fingerprint", "repair", "FixForward", firstRed, null, null, [test], [])
            { TestId = test, LineStopReason = stop, LatestEvidenceRunId = red.Id };
        var stored = new PostMergeProjectState(project.Id, "red", red.WindowFromSha, tip, null, runs, [incident])
            { LineStop = stop + " " + test };
        Directory.CreateDirectory(store.Root);
        File.WriteAllText(Path.Combine(store.Root, project.Id + ".json"),
            System.Text.Json.JsonSerializer.Serialize(stored, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        Assert.NotNull(store.Read(project.Id).LineStop);

        var scheduler = factory.Services.GetRequiredService<PostMergeGateScheduler>();
        await scheduler.MaintainAsync(default);
        await scheduler.MaintainAsync(default);
        var state = store.Read(project.Id);
        if (validEvidence)
        {
            Assert.Equal(stored.LineStop, state.LineStop);
            Assert.Null(Assert.Single(state.Incidents!).ResolvedAtUtc);
        }
        else
        {
            Assert.Null(state.LineStop);
            Assert.Equal(now, Assert.Single(state.Incidents!).ResolvedAtUtc);
            Assert.Equal("inconclusive", state.DevelopState);
            Assert.Equal("Run had no reference envelope.", state.InconclusiveReason);
            Assert.Equal(red.WindowFromSha, state.LastWindowTipSha);
        }
    }

    private WebApplicationFactory<Program> CreateIsolatedFactory(bool networked = false) => new TestHostFactory().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Test");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["Security:Profile"] = networked ? "networked" : "local",
            ["AllowedHosts"] = networked ? "studio.test" : "*",
        }));
        builder.ConfigureServices(services =>
        {
            TestHostFactory.RemoveBackgroundHostedServices(services);
            services.Replace(ServiceDescriptor.Singleton(new PostMergeRunStore(Path.Combine(_root, "post-merge"))));
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
        });
    });

    private ProjectRecord Register(IServiceProvider services, string name)
    {
        var registry = services.GetRequiredService<ProjectRegistry>();
        var security = services.GetRequiredService<AccessSecurityStore>();
        var owner = security.ListUsers().SingleOrDefault()
            ?? security.Bootstrap(new("owner", "fixture password " + Guid.NewGuid().ToString("N"), null)).User;
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        var project = registry.EnsureProjectForStorage(path, name, DefaultWorkspace.Id, _clock);
        var registered = registry.Update(project.Id, new UpdateProjectRequest { RepositoryUrl = $"https://example.invalid/{name}.git" },
            services.GetRequiredService<WorkspaceRegistry>(), owner);
        services.GetRequiredService<ProjectSettingsService>().SetTestingStrategy(name, TestingStrategies.Fast);
        return registered;
    }

    private static HttpClient RunnerClient(WebApplicationFactory<Program> factory, string name, string[] projects, string[] scopes)
        => RunnerClient(factory, name, projects, scopes, out _);

    private static HttpClient RunnerClient(WebApplicationFactory<Program> factory, string name,
        string[] projects, string[] scopes, out string runnerId, bool gateExecutor = false)
    {
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var runner = security.EnrollRunner(security.CreateEnrollment(new(name, scopes, null, null, projects)).Code);
        runnerId = runner.Runner.Id;
        var hosts = factory.Services.GetRequiredService<V1ReviewExecutorRegistry>();
        var clock = factory.Services.GetRequiredService<TimeProvider>();
        string[] capabilities = gateExecutor
            ? [GateCapabilities.Executor, GateCapabilities.GitMaterialization, GateCapabilities.PostMerge,
                CapabilityProtocol.RepositoryAccess, CapabilityProtocol.GitFetch]
            : [ReviewCapabilities.CodingExecutor];
        hosts.Register(runnerId, new RegisterRunnerRequest(name, name, "test-instance", "1", TaskServerProtocol.Current,
            capabilities, BootstrapMaxParallelism: 1));
        AdvertisedCapabilityDto[] advertised = gateExecutor
            ? [new(GateCapabilities.Executor, "executor", Identity: "gate")]
            : [new(CapabilityProtocol.CodingExecutor, "executor", Identity: "coding"),
                new(CapabilityProtocol.CodingPostMerge, "executor", "ready")];
        hosts.AdvertiseCapabilities(runnerId, new CapabilityAdvertisementRequest(runnerId, "test-instance",
            CapabilityProtocol.CurrentSchemaVersion, clock.GetUtcNow().UtcDateTime, 180, 1, advertised));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", runner.Secret);
        return client;
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
