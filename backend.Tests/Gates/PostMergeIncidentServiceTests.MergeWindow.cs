extern alias Runner;

using System.Net;
using System.Net.Http.Json;
using AgentStudio.TaskServer.Contracts;
using Runner::AgentRunner;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class PostMergeIncidentServiceTests
{
    [Theory]
    [InlineData(true, "AGT-4857", "frontend-unit",
        "|frontend| src/workbench-overview.component.spec.ts > WorkbenchOverviewComponent > lists a draft in the Draft column")]
    [InlineData(false, "AGT-4844", "backend-project-definition",
        "AgentStudio.Tests.GateHostMemoryTests.Declared_Studio_stages_match_pre_migration_admission")]
    public async Task A_fast_merge_window_reports_the_failing_test_and_integrated_card(
        bool frontend, string card, string suite, string test)
    {
        if (OperatingSystem.IsWindows()) return;
        var (project, clock, _, _, _, store, service) = Setup();
        var seed = Directory.CreateDirectory(Path.Combine(_root, "seed")).FullName;
        var checkout = Path.Combine(_root, "checkout");
        const string spec = "frontend/src/workbench-overview.component.spec.ts";
        const string manifest = ".agent-studio/project.yml";
        const string frontendCommand = "bash scripts/npm-frontend.sh run test:ci";
        const string backendCommand = "bash scripts/backend.sh dotnet test backend.Tests/Backend.Tests.csproj --no-build";
        const string definitionCheck = backendCommand + " --filter FullyQualifiedName~GateHostMemoryTests";

        void Write(string relative, string content)
        {
            var path = Path.Combine(seed, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        await Git(seed, "init", "-q", "-b", "develop");
        await Git(seed, "config", "user.name", "Merge window fixture");
        await Git(seed, "config", "user.email", "test@example.invalid");
        var definition = $$"""
            schemaVersion: 1
            stack: [custom]
            commands:
              prepare: .agent-studio/prepare
              build: [bash scripts/npm-frontend.sh run build]
              lint: ["false"]
              test: [{{frontendCommand}}, {{backendCommand}}]
            testSuites:
              - id: frontend-unit
                category: routine
                expectedDurationSeconds: 1
                command: {{frontendCommand}}
              - id: backend-routine
                category: routine
                expectedDurationSeconds: 1
                command: {{backendCommand}}
              - id: backend-project-definition
                category: merge-window
                expectedDurationSeconds: 1
                command: {{definitionCheck}}
            stages:
              - id: frontend-lint
                kind: lint
                command: "false"
                memory: 1 GiB
            """;
        Write(manifest, definition);
        Write(".agent-studio/merge-window-checks.json", """
            {
              "schemaVersion": 1,
              "checks": [
                {"paths":[".agent-studio/project.yml"],"suites":["backend-project-definition"]},
                {"paths":["frontend/"],"suites":["frontend-unit"]}
              ]
            }
            """);
        Write(".agent-studio/prepare", "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(Path.Combine(seed, ".agent-studio/prepare"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Write("scripts/npm-frontend.sh", $$"""
            if [ "$2" = build ]; then exit 0; fi
            if grep -q '^real product-state client' {{spec}} && ! grep -q '^flush product-state' {{spec}}; then
                printf '%s\n' ' FAIL  {{test}}' 'Error: Expected no open requests, found 1: GET /api/product-state'
                exit 1
            fi
            """);
        Write("scripts/backend.sh", $$"""
            if [ "$2" = build ]; then exit 0; fi
            if grep -q 'memory: 2 GiB' {{manifest}}; then
                printf '%s\n' '  Failed {{test}} [1 ms]' '  Error Message: Expected 1 GiB, actual 2 GiB'
                exit 1
            fi
            """);
        // The two deliveries make disjoint edits to the same test. Each passes the fixture check on its own base.
        var between = string.Concat(Enumerable.Repeat("\n// unchanged test setup", 8));
        Write(spec, "silent product-state stub" + between + "\nflush product-state\n");
        await Commit("Base");
        var green = await Git(seed, "rev-parse", "HEAD");
        if (frontend)
        {
            await Git(seed, "checkout", "-qb", "first");
            Write(spec, "real product-state client" + between + "\nflush product-state\n");
            await Commit("Use the real client");
            Assert.True((await ProcessRunner.RunAsync("bash", ["scripts/npm-frontend.sh", "run", "test:ci"], seed)).Success);
            await Git(seed, "checkout", "-q", "develop");
            await Git(seed, "merge", "--no-ff", "-qm", "Integrate AGT-4767", "first");
            await Git(seed, "checkout", "-qb", "delivery", green);
            Write(spec, "silent product-state stub" + between + "\nverify open requests\n");
            await Commit("Remove the flush");
            Assert.True((await ProcessRunner.RunAsync("bash", ["scripts/npm-frontend.sh", "run", "test:ci"], seed)).Success);
        }
        else
        {
            await Git(seed, "checkout", "-qb", "delivery");
            Write(manifest, definition.Replace("memory: 1 GiB", "memory: 2 GiB", StringComparison.Ordinal));
            await Commit("Raise the frontend lint reservation");
        }
        await Git(seed, "checkout", "-q", "develop");
        await Git(seed, "merge", "--no-ff", "-qm", "Integrate " + card, "delivery");
        var tip = await Git(seed, "rev-parse", "HEAD");
        await Git(_root, "clone", "-q", seed, checkout);
        using var http = new HttpClient(new MergeWindowTransport(async request =>
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(PostMergeProjectState.Empty(project.Id) with
                    { LastGreenSha = green, LastWindowTipSha = green, WindowSuites = PostMergeWindowSuiteModes.Affected }),
                };
            if (request.RequestUri!.AbsolutePath.EndsWith("/runs", StringComparison.Ordinal))
            {
                var receipt = (await request.Content!.ReadFromJsonAsync<PostMergeRunRecord>())!;
                Assert.NotNull(store.Record(project.Id, receipt));
                if (receipt.Status == "red") service.Apply(project, receipt);
            }
            return new(HttpStatusCode.NoContent);
        })) { BaseAddress = new Uri("http://test/") };
        var options = new PostMergeRunOptions(project.Id, checkout, "http://test/",
            "develop", "origin", "unused", "window", 1, TimeSpan.Zero, 8, [], false);
        using var output = new StringWriter();
        var exit = await new PostMergeRunCommand(options, output, clock, http, () => new(0, 0)).ExecuteAsync(default);
        Assert.True(exit == 1, output.ToString());
        var state = store.Read(project.Id);
        var run = Assert.Single(state.Runs);
        Assert.Equal(tip, run.TipSha);
        var failed = Assert.Single(run.Verdicts, verdict => verdict.ExitCode != 0);
        Assert.True(suite == failed.SuiteId, output.ToString() + "\n" + failed.OutputTail);
        Assert.Equal(card, run.Failure?.AttributedTaskId);
        var incident = Assert.Single(state.Incidents!);
        Assert.Equal(card, incident.OriginalTaskId);
        Assert.Equal(test, incident.TestId);
        Assert.Equal([test], incident.FailingTests);

        async Task Commit(string message)
        {
            await Git(seed, "add", ".");
            await Git(seed, "commit", "-qm", message);
        }
    }

    private static async Task<string> Git(string directory, params string[] arguments)
    {
        var result = await ProcessRunner.RunAsync("git", arguments, directory);
        Assert.True(result.Success, result.StdErr);
        return result.StdOut.Trim();
    }

    private sealed class MergeWindowTransport(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request);
    }
}
