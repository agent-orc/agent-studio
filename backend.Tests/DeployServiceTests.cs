using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Deploy;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Secrets;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using CreateTaskRequest = AgentStudio.Shared.CreateTaskRequest;
using AgentStudio.TestSupport;
using AgentStudio.Tasks;
using AgentStudio.Registry;
using AgentStudio.Runner;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class DeployServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "deploy-bd1-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
    private static readonly DeployActor Owner = new("owner", true);
    private static readonly DeployActor Operator = new("operator", false);
    private string _repo = "";
    private string _watch = "";
    private ProjectEnvironmentService? _environments;
    private IConfiguration? _configuration;
    private TaskScannerService? _scanner;
    private GitService? _git;
    private ProjectSettingsService? _settings;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private void DeployThroughProduction(DeployService deploy, ProjectEnvironmentService environments,
        Release release, DeployActor approver)
    {
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = deploy.Deployments("demo", "production")!.First(item =>
            item.ReleaseId == release.Id && item.State == DeploymentStates.AwaitingApproval);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, approver).Kind);
        Report(deploy, environments, "prod-host", healthy: true);
    }

    private void Report(DeployService deploy, ProjectEnvironmentService environments, string host, bool healthy,
        string? evidence = null)
    {
        var job = environments.Claim(host)!;
        deploy.SyncAfterHostCall("demo");
        _clock.Advance(TimeSpan.FromMinutes(1));
        var steps = job.SshSteps.Select((step, index) =>
            new DeployStepResult($"deploy[{index}]:{step.Step}", healthy))
            .Take(healthy ? job.SshSteps.Count : 1).ToArray();
        Assert.True(environments.Report("demo", job.Id,
            new(job.LeaseToken!, healthy, evidence ?? (healthy ? "health-ok" : "deploy-step-failed"), Steps: steps)));
        deploy.SyncAfterHostCall("demo");
        _clock.Advance(TimeSpan.FromMinutes(1));
    }

    private static DeployReportRequest ReportJob(DeployJob job, bool healthy, string? evidence = null)
    {
        var steps = job.SshSteps.Select((step, index) =>
            new DeployStepResult($"deploy[{index}]:{step.Step}", healthy))
            .Take(healthy ? job.SshSteps.Count : 1).ToArray();
        return new(job.LeaseToken!, healthy, evidence ?? (healthy ? "health-ok" : "deploy-step-failed"), steps);
    }

    private DeployService WithTaskServerAttribution(ProjectEnvironmentService environments, DeployStore store,
        Func<HttpRequestMessage, HttpContent> answer)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Board:TaskServer:BaseUrl"] = "http://task-server.test/",
            [AgentStudio.Tasks.TaskArtifactsSourceSetting.SectionKey] = AgentStudio.Tasks.TaskArtifactsSourceSetting.TaskServer,
        }).Build();
        var client = new AgentStudio.Tasks.TaskServerBoardClient(new StubTaskServerClientFactory(answer), config);
        var attribution = new ReleaseCardAttributionSource(_scanner!, new AgentStudio.Tasks.TaskArtifactsSourceSettings(config), client);
        return new DeployService(environments, store, _git!, _scanner!, _clock, NullLogger<DeployService>.Instance, null, attribution);
    }

    private DeployService WithFailureCards(ProjectEnvironmentService environments, DeployStore store)
    {
        var mutations = new AgentStudio.Tasks.TaskMutationService(_scanner!,
            new AgentStudio.Clients.ClientIdentityStore(_configuration!, NullLogger<AgentStudio.Clients.ClientIdentityStore>.Instance),
            new AgentStudio.Registry.ProjectRegistry(_configuration!, NullLogger<AgentStudio.Registry.ProjectRegistry>.Instance),
            new AgentStudio.Tasks.TaskChangeNotifier(NullLogger<AgentStudio.Tasks.TaskChangeNotifier>.Instance),
            NullLogger<AgentStudio.Tasks.TaskMutationService>.Instance);
        return new DeployService(environments, store, _git!, _scanner!, _clock, NullLogger<DeployService>.Instance,
            mutations);
    }

    private sealed class StubTaskServerClientFactory(Func<HttpRequestMessage, HttpContent> answer) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
            => new(new Handler(answer)) { BaseAddress = new Uri("http://task-server.test/") };

        private sealed class Handler(Func<HttpRequestMessage, HttpContent> answer) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = answer(request) });
        }
    }

    private Release CreateRelease(DeployService deploy, string artifact, string commit)
    {
        WriteReleaseEvidence(artifact, commit);
        Assert.True(_environments!.RegisterGateArtifact("demo", artifact, commit));
        var outcome = deploy.CreateRelease("demo", artifact, commit, "release-gate");
        Assert.True(outcome.Kind == DeployOutcomeKind.Ok, outcome.Error);
        _clock.Advance(TimeSpan.FromMinutes(1));
        return outcome.Value!;
    }

    private static string Artifact(char fill) => "registry.example/app@sha256:" + new string(fill, 64);

    private void StripPersistedReleaseIds()
    {
        var path = Path.Combine(_root, "workspace", "deployments", "demo.json");
        var state = JsonNode.Parse(File.ReadAllText(path))!;
        foreach (var job in state["jobs"]!.AsArray()) job!.AsObject().Remove("releaseId");
        File.WriteAllText(path, state.ToJsonString());
    }

    private ProjectEnvironmentService RestartEnvironments()
        => new(_configuration!, _scanner!, _git!, _settings!, _clock,
            new ReleaseArtifactRegistry(_configuration!), new DeployStore(_configuration!));

    private void Card(string key, string sha, IReadOnlyList<string>? deliveryShas = null, string? title = null,
        string lane = "6-completed")
    {
        var folder = Path.Combine(_watch, lane, key.ToLowerInvariant());
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key.ToLowerInvariant(), key, title = title ?? "Card " + key, state = lane, agent = "claude",
            createdAt = _clock.GetUtcNow(),
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "fixture");
        IntegrationVerificationStore.Write(folder, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified, Sha = sha, IntegrationBranch = "develop",
            DeliveryShas = [.. deliveryShas ?? []], RecordedAtUtc = _clock.GetUtcNow(),
        });
    }

    private void WriteReleaseEvidence(string artifact, string commit, string project = "demo")
    {
        var directory = Path.Combine(_root, "release-evidence", commit);
        Directory.CreateDirectory(directory);
        var archive = Encoding.UTF8.GetBytes("gate-built-release-for-" + commit);
        File.WriteAllBytes(Path.Combine(directory, "release.tar.gz"), archive);
        var digest = Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant();
        File.WriteAllText(Path.Combine(directory, "release.sha256"), digest + "\n");
        File.WriteAllText(Path.Combine(directory, "full-gate.log"), "PROMOTION_FULL_GATE=passed\n");
        File.WriteAllText(Path.Combine(directory, "promotion-record.json"), JsonSerializer.Serialize(new
        {
            status = "promoted", gate = "passed", gateRunId = "release/test-gate", candidateSha = commit, atomicPush = true,
            releasePackage = new { status = "written", sha256 = digest },
        }));
        File.WriteAllText(Path.Combine(directory, "deploy-artifact.json"), JsonSerializer.Serialize(new
        {
            project, commit, artifact, sourceSha256 = digest,
        }));
    }

    private (DeployService Deploy, ProjectEnvironmentService Environments, DeployStore Store) Build(
        bool guidedStage = false, bool guidedProduction = false, IDeployResponsibleMembers? responsibleMembers = null,
        string projectName = "demo", bool benchmark = false)
    {
        _repo = Path.Combine(_root, "repo");
        _watch = Path.Combine(_root, "workspace", "projects", projectName);
        Directory.CreateDirectory(_watch);
        // Built once per test process and clock reading; each test starts from
        // a copy (AGT-3419).
        var now = _clock.GetUtcNow();
        GitRepositoryTemplate.CopyTo($"deploy-service:{guidedStage}:{guidedProduction}:{now:O}", _repo,
            repo => SeedRepository(repo, now, guidedStage, guidedProduction));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
            ["Deploy:ReleaseEvidenceRoot"] = Path.Combine(_root, "release-evidence"),
            ["WatchPaths:0:Name"] = projectName, ["WatchPaths:0:Path"] = _watch,
            ["WatchPaths:0:RootPath"] = _repo, ["WatchPaths:0:RepositoryPath"] = _repo,
        }).Build();
        _configuration = config;
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        (_configuration, _scanner, _git, _settings) = (config, scanner, git, settings);
        var environments = new ProjectEnvironmentService(config, scanner, git, settings, _clock);
        var store = new DeployStore(config);
        _environments = environments;
        return (new DeployService(environments, store, git, scanner, _clock, NullLogger<DeployService>.Instance, null,
                responsibleMembers: responsibleMembers, benchRuns: benchmark
                    ? new AgentStudio.Benchmarks.BenchRunStore(config, new AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter()) : null),
            environments, store);
    }

    private RunbookService Runbooks(ProjectEnvironmentService environments, DeployStore store,
        IncidentActions? actions = null, RunbookVerifier? verifier = null, IUserDisplayNames? names = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
            ["WatchPaths:0:Name"] = "demo", ["WatchPaths:0:Path"] = _watch,
            ["WatchPaths:0:RootPath"] = _repo, ["WatchPaths:0:RepositoryPath"] = _repo,
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        return new RunbookService(environments, store, git, settings, _clock,
            NullLogger<RunbookService>.Instance, actions, verifier, names);
    }

    private RunbookVerifier Verifier(ProjectEnvironmentService environments, IHealthCheckProbe probe)
        => new(environments, probe, _clock, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Runbooks:VerifyAttempts"] = "2", ["Runbooks:VerifyIntervalSeconds"] = "0" })
            .Build());

    private sealed class ScriptedProbe(params HealthSample[] samples) : IHealthCheckProbe
    {
        private readonly Queue<HealthSample> _samples = new(samples);
        public List<HealthCheckDefinition> Probed { get; } = [];

        public Task<HealthSample> ProbeAsync(HealthCheckDefinition check, CancellationToken cancellationToken)
        {
            lock (_samples)
            {
                Probed.Add(check);
                return Task.FromResult(_samples.Count > 1 ? _samples.Dequeue() : _samples.Peek());
            }
        }
    }

    private sealed class Directory_(IReadOnlyDictionary<string, string> names) : IUserDisplayNames
    {
        public string? DisplayNameOf(string userId) => names.GetValueOrDefault(userId);
    }

    private (IncidentActions Actions, TaskInfo Card, TimelineLog Timeline) OpenIncident(string environmentId)
    {
        var config = _configuration!;
        var scanner = _scanner!;
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var mutations = new TaskMutationService(scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance, timeline: timeline);
        var cardId = mutations.CreateJob(new CreateTaskRequest { Id = "health-" + environmentId,
            Title = "Health incident", PromptMarkdown = "Environment is failing.", WatchPath = _watch,
            TargetState = TaskStates.Backlog, TaskType = TaskTypes.Bug, RequiresIntegration = false });
        var card = scanner.FindJob(cardId!, _watch)!;
        var health = new HealthCheckStore(config);
        var state = health.Load("demo");
        state.Environments[environmentId] = new EnvironmentHealthState
        {
            OpenIncident = new EnvironmentIncident("incident-" + environmentId, environmentId,
                environmentId, _clock.GetUtcNow(), CardId: cardId),
        };
        health.Save("demo", state);
        return (new IncidentActions(health, scanner, timeline, _clock), card, timeline);
    }

    private DeployService Reopen()
    {
        var config = _configuration!;
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        (_configuration, _scanner, _git, _settings) = (config, scanner, git, settings);
        var environments = new ProjectEnvironmentService(config, scanner, git, settings, _clock);
        return new DeployService(environments, new DeployStore(config), git, scanner, _clock,
            NullLogger<DeployService>.Instance, null);
    }

    private static void SeedRepository(string repo, DateTimeOffset now, bool guidedStage, bool guidedProduction)
    {
        Git(repo, now, "init", "-b", "develop");
        Git(repo, now, "config", "user.email", "test@example.com");
        Git(repo, now, "config", "user.name", "Test User");
        var declarations = Path.Combine(repo, "docs", "deployments", "environments");
        Directory.CreateDirectory(declarations);
        File.WriteAllText(Path.Combine(declarations, "stage.json"), JsonSerializer.Serialize(new
        {
            id = "stage", name = "Stage", kind = "stage", targetHostId = "stage-host",
            address = "https://stage.example", template = "container", destination = "8081",
            healthUrl = "https://stage.example/health", approval = "person", secretRefs = Array.Empty<string>(),
            guidedFailure = guidedStage,
        }));
        WriteProduction(repo, host: "prod-host", destination: "8082", guidedFailure: guidedProduction);
        Commit(repo, now, "initial");
    }

    private void WriteProduction(string host, string destination, bool guidedFailure = false)
        => WriteProduction(_repo, host, destination, guidedFailure);

    private static void WriteProduction(string repo, string host, string destination, bool guidedFailure)
        => File.WriteAllText(Path.Combine(repo, "docs", "deployments", "environments", "production.json"),
            JsonSerializer.Serialize(new
            {
                id = "production", name = "Production", kind = "production", targetHostId = host,
                address = "https://example", template = "container", destination,
                healthUrl = "https://example/health", approval = "person", secretRefs = new[] { "DATABASE_URL" },
                guidedFailure, interventionTimeoutMinutes = 23,
            }));

    private void WriteTenantTargets()
    {
        foreach (var (environment, acmePort, betaPort) in new[]
                 { ("stage", "8181", "8182"), ("production", "8281", "8282") })
        {
            var path = Path.Combine(_repo, "docs", "deployments", "environments", environment + ".json");
            var declaration = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            declaration["tenantTargets"] = JsonSerializer.SerializeToNode(new
            {
                acme = new { destination = acmePort, healthUrl = $"https://acme-{environment}.example/health" },
                beta = new { destination = betaPort, healthUrl = $"https://beta-{environment}.example/health" },
            });
            File.WriteAllText(path, declaration.ToJsonString());
        }
    }

    private void WriteEnvironmentSecretRefs(string environment, IReadOnlyList<string> secretRefs)
    {
        var path = Path.Combine(_repo, "docs", "deployments", "environments", environment + ".json");
        var declaration = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        declaration["secretRefs"] = JsonSerializer.SerializeToNode(secretRefs);
        File.WriteAllText(path, declaration.ToJsonString());
    }

    private string Head() => Git("rev-parse", "HEAD").Trim();

    private void WriteProjectYml(string sections)
    {
        Directory.CreateDirectory(Path.Combine(_repo, ".agent-studio"));
        var yaml = """
            schemaVersion: 2
            stack: [node]
            toolVersions:
            commands:
              prepare: .agent-studio/prepare
              build: [npm run build]
              test: [npm test]
              lint: []
            testSuites:
            cachePaths: []
            capabilities: [git]
            environment:
            project:
              id: demo
            artifacts:
              - name: app
                type: container
                dockerfile: Dockerfile
            deploy:
              - step: container
                artifact: app
                target: stage-host
                composeFile: /srv/apps/demo/stage/compose.yml
                service: demo
                healthUrl: https://stage.example/health
                healthTimeoutSeconds: 60
                environments: [staging]
              - step: container
                artifact: app
                target: prod-host
                composeFile: /srv/apps/demo/production/compose.yml
                service: demo
                healthUrl: https://example/health
                healthTimeoutSeconds: 60
                environments: [production]
            variables:
              - name: DATABASE_URL
                secret: DATABASE_URL
                environments: [production]
            """;
        if (sections.Split('\n').Any(line => line == "variables:"))
            yaml = yaml[..yaml.LastIndexOf("\nvariables:", StringComparison.Ordinal)];
        File.WriteAllText(Path.Combine(_repo, ".agent-studio", "project.yml"), yaml + "\n" + sections);
        if (sections.StartsWith("runbooks:", StringComparison.Ordinal))
        {
            var scriptRoot = Directory.CreateDirectory(Path.Combine(_repo, "deploy", "runbooks")).FullName;
            foreach (var line in sections.Split('\n').Where(line => line.StartsWith("    steps: [", StringComparison.Ordinal)))
            {
                foreach (var step in line["    steps: [".Length..^1].Split(',', StringSplitOptions.TrimEntries))
                    File.WriteAllText(Path.Combine(scriptRoot, step + ".sh"), RunbookFixture);
            }
        }
    }

    private void WriteSshProjectYml() => WriteProjectYml(string.Empty);

    // Git for Windows writes loose objects read-only, so File.Delete alone throws there.
    private void DeleteLooseObject(string sha)
    {
        var path = Path.Combine(_repo, ".git", "objects", sha[..2], sha[2..]);
        File.SetAttributes(path, FileAttributes.Normal);
        File.Delete(path);
    }

    private string Commit(string name)
    {
        Commit(_repo, _clock.GetUtcNow(), name);
        return Head();
    }

    private static void Commit(string repo, DateTimeOffset now, string name)
    {
        File.WriteAllText(Path.Combine(repo, name), name);
        Git(repo, now, "add", ".");
        Git(repo, now, "commit", "-m", name);
    }

    private string Git(params string[] arguments) => Git(_repo, _clock.GetUtcNow(), arguments);

    private static string Git(string repo, DateTimeOffset now, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = repo,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        if (arguments.Length > 0 && arguments[0] == "commit")
        {
            var when = now.ToString("yyyy-MM-ddTHH:mm:sszzz",
                System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["GIT_AUTHOR_DATE"] = when;
            start.Environment["GIT_COMMITTER_DATE"] = when;
        }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output;
    }
}
