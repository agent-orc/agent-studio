using System.Globalization;
using System.Text.RegularExpressions;
using GateFailureClasses = AgentStudio.Gates.GateFailureClasses;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Isolated verification of the two Steering frontend pilot proposals (AGT-4718) in
/// docs/global-personas/frontend-pilot. Neither proposal is live: the cap is applied to a copy of
/// the project declaration, and the guarded build script runs in a temporary tree against fault
/// injecting Angular CLI stand-ins.
/// </summary>
public sealed class SteeringFrontendPilotTests : IDisposable
{
    private const long GiB = GateHostMemory.GiB;
    private const string Marker = "esbuild-service-death:";
    private const string BuildCommand = "node frontend/scripts/build-studio.mjs";
    private readonly string _root = Directory.CreateTempSubdirectory("steering-frontend-pilot-").FullName;
    private readonly string _repository = RepositoryRoot.Find();

    [Fact]
    [Trait("Category", "Guard")]
    public async Task Proposed_cap_serializes_frontend_builds_across_workers_and_keeps_capacity_admission()
    {
        if (!OperatingSystem.IsLinux()) return;
        var live = VerifyCommandPlanner.Plan(_repository, profile: null);
        var proposed = Directory.CreateDirectory(Path.Combine(_root, "proposed")).FullName;
        WriteProposedDeclaration(proposed);

        // The dry run resolves the same declaration the gate admits; only frontend-build changes.
        var dryRun = BuildProfileDryRunPlanner.Resolve(proposed, null, hostMemory: Memory("dry-run"));
        Assert.Empty(dryRun.Verification.StageIssues);
        Assert.Empty(dryRun.CapacityIssues);
        var step = Assert.Single(dryRun.Steps, step => step.Stage?.Id == "frontend-build");
        Assert.Equal(new ProjectStageResources(16 * GiB, MaxPerHost: 1), step.Stage!.Resources);
        Assert.Equal("8GiB", step.Environment!["GOMEMLIMIT"]);
        var plan = dryRun.Verification;
        Assert.Equal(
            live.Commands.Select(command => Describe(command.Stage!.Id == "frontend-build" ? command.Stage with
            {
                Resources = command.Stage.Resources! with { MaxPerHost = 1 },
            } : command.Stage)),
            plan.Commands.Select(command => Describe(command.Stage)));

        // Each admission uses its own GateHostMemory, as a separate gate worker on the same host does.
        // Today two workers build the frontend at the same time.
        var frontend = plan.Commands.Single(command => command.Stage?.Id == "frontend-build");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var liveFrontend = live.Commands.Single(command => command.Stage?.Id == "frontend-build");
        using (await Acquire(live, liveFrontend, deadline.Token))
        using (await Acquire(live, liveFrontend, deadline.Token))
        {
        }

        // With the cap the second build waits while other stages still use the host.
        var backend = plan.Commands.First(command => command.Command.StartsWith("dotnet test backend.Tests/", StringComparison.Ordinal));
        var runner = plan.Commands.Single(command => command.Stage?.Id == "runner-tests");
        var first = await Acquire(plan, frontend, deadline.Token);
        var second = Acquire(plan, frontend, deadline.Token);
        await AssertWaiting(second);
        var tests = await Acquire(plan, backend, deadline.Token);
        Assert.Equal(16 * GiB, tests.ReservedBytes);

        // The cap adds to capacity admission: a third 16 GiB stage still waits for memory.
        var third = Acquire(plan, runner, deadline.Token);
        await AssertWaiting(third);
        tests.Dispose();
        using (await third)
        {
        }
        await AssertWaiting(second);
        first.Dispose();
        using var admitted = await second;
        Assert.Equal(16 * GiB, admitted.ReservedBytes);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public async Task Service_death_stops_the_proposed_build_where_the_current_script_waits_for_the_run_budget()
    {
        if (!OperatingSystem.IsLinux()) return;
        var budget = TimeSpan.FromSeconds(20);
        var current = Run(Tree("current", File.ReadAllText(Path.Combine(_repository, "frontend", "scripts", "build-studio.mjs")),
            ServiceDeathCli), budget);
        var proposed = Run(Tree("proposed", ProposedScript(), ServiceDeathCli), budget);
        await Task.WhenAll(current, proposed);

        var waited = Assert.Single((await current).Processes);
        Assert.True(waited.TimedOut);
        Assert.Equal("gate-run", waited.ViolatedBudget?.Name);
        Assert.DoesNotContain(Marker, waited.StandardError);
        Assert.Equal(GateEnvironmentKinds.RunBudget, Triage("current", await current).Kind);

        var result = await proposed;
        var stopped = Assert.Single(result.Processes);
        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
        Assert.Equal(70, stopped.ExitCode);
        Assert.False(stopped.TimedOut);
        Assert.Null(stopped.ViolatedBudget);
        Assert.Equal(GateStageOutcome.Failed, stopped.Stage?.Outcome);
        Assert.True(stopped.CompletedAtUtc - stopped.StartedAtUtc < TimeSpan.FromSeconds(15));
        Assert.Contains("✘ [ERROR] The service was stopped: signal: killed", stopped.StandardError);
        Assert.Contains(Marker + " ✘ [ERROR] The service was stopped: signal: killed;", stopped.StandardError);
        Assert.Contains("Angular kept waiting", stopped.StandardOutput);
        Assert.False(File.Exists(Path.Combine(_root, "proposed", "descendant-survived")));

        // A stopped esbuild service names no compiler diagnostic.
        var triage = Triage("proposed", result);
        Assert.Equal(GateFailureClasses.Undecidable, triage.Class);
        Assert.Empty(triage.FailingItems);
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("compiler-failure")]
    [InlineData("success")]
    [InlineData("cgroup-oom")]
    [InlineData("cgroup-oom-with-service-death")]
    public async Task The_proposed_build_keeps_compiler_failures_success_and_cgroup_oom_evidence(string scenario)
    {
        if (!OperatingSystem.IsLinux()) return;
        var events = Path.Combine(_root, "memory.events");
        File.WriteAllText(events, "oom 5\noom_kill 4\n");
        var cli = scenario switch
        {
            "compiler-failure" => """
                console.log('Building...');
                console.error("✘ [ERROR] TS2322: Type 'string' is not assignable to type 'number'. [plugin angular-compiler]");
                process.exit(1);
                """,
            "success" => "console.log('Application bundle generation complete.');",
            _ => $$"""
                const fs = require('node:fs');
                fs.writeFileSync({{Js(events)}}, 'oom 6\noom_kill 5\n');
                {{(scenario == "cgroup-oom" ? "" : "console.error('✘ [ERROR] The service was stopped: signal: killed');")}}
                setInterval(() => {}, 1000);
                """,
        };
        var result = await Run(Tree(scenario, ProposedScript(), cli), TimeSpan.FromSeconds(30), events);
        var process = Assert.Single(result.Processes);
        Assert.DoesNotContain(Marker, process.StandardError);
        Assert.False(process.TimedOut);
        switch (scenario)
        {
            case "compiler-failure":
                Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
                Assert.Equal(1, process.ExitCode);
                Assert.Equal(GateStageOutcome.Failed, process.Stage?.Outcome);
                Assert.Contains("TS2322: Type 'string' is not assignable", process.StandardError);
                var triage = Triage(scenario, result);
                Assert.Equal(GateFailureClasses.Product, triage.Class);
                Assert.Equal(["TS2322: Type 'string' is not assignable to type 'number'. [plugin angular-compiler]"],
                    triage.FailingItems);
                break;
            case "success":
                Assert.Equal(BuildTestGateVerdict.Ok, result.Verdict);
                Assert.Equal(0, process.ExitCode);
                Assert.Equal(GateStageOutcome.Passed, process.Stage?.Outcome);
                Assert.Contains("Application bundle generation complete.", process.StandardOutput);
                break;
            default:
                // The gate attributes a cgroup OOM kill to the environment before the guard's grace ends.
                Assert.Equal(BuildTestGateFailureKind.Environment, result.FailureKind);
                Assert.True(process.OomKilled);
                Assert.Equal(GateStageOutcome.OomKilled, process.Stage?.Outcome);
                Assert.Equal(GateEnvironmentKinds.OomKilled, Triage(scenario, result).Kind);
                break;
        }
    }

    // Fault injection with the real esbuild service: the test kills it with SIGKILL during a build,
    // as the kernel did on kori-gate, and the stand-in waits like Angular did afterwards.
    [SkippableFact]
    [Trait("Category", "MachineBound")]
    public async Task A_killed_real_esbuild_service_ends_the_proposed_build_with_its_own_error()
    {
        if (!OperatingSystem.IsLinux()) return;
        var esbuild = Path.Combine(_repository, "frontend", "node_modules", "esbuild", "lib", "main.js");
        Skip.IfNot(File.Exists(esbuild),
            "Missing requirement: the frontend dependencies. Install them with bash scripts/npm-frontend.sh ci");
        var cli = $$"""
            const esbuild = require({{Js(esbuild)}});
            const fs = require('node:fs');
            const children = () => fs.readdirSync('/proc').filter((pid) => /^\d+$/.test(pid)).filter((pid) => {
              try { return fs.readFileSync(`/proc/${pid}/stat`, 'utf8').split(') ')[1].split(' ')[1] === String(process.pid); }
              catch { return false; }
            });
            (async () => {
              let started;
              const running = new Promise((resolve) => { started = resolve; });
              const context = await esbuild.context({
                stdin: { contents: 'export const answer: number = 42;', loader: 'ts' }, write: false,
                plugins: [{ name: 'hold', setup(build) { build.onStart(() => { started(); return new Promise(() => {}); }); } }],
              });
              const build = context.rebuild();
              await running;
              const service = children().find((pid) => fs.readFileSync(`/proc/${pid}/comm`, 'utf8').trim() === 'esbuild');
              console.log(`Killing esbuild service ${service}`);
              process.kill(Number(service), 'SIGKILL');
              build.catch((error) => console.error(`✘ [ERROR] ${error.message.split('\n').find((line) => line.includes('service')) ?? error.message}`));
              setInterval(() => console.log('Angular kept waiting'), 1000);
            })();
            """;
        var result = await Run(Tree("real-esbuild", ProposedScript(), cli), TimeSpan.FromSeconds(60));
        var process = Assert.Single(result.Processes);
        Assert.Equal(70, process.ExitCode);
        Assert.False(process.TimedOut);
        Assert.Equal(GateStageOutcome.Failed, process.Stage?.Outcome);
        Assert.Matches("Killing esbuild service [0-9]+", process.StandardOutput);
        Assert.Contains(Marker, process.StandardError);
        Assert.Contains("The service was stopped", process.StandardError);
    }

    private const string ServiceDeathCli = """
        const fs = require('node:fs');
        const { spawn } = require('node:child_process');
        spawn('sh', ['-c', 'sleep 8; touch ../descendant-survived'], { stdio: 'ignore' });
        console.log('Building...');
        console.error('\x1b[31m✘ [ERROR]\x1b[0m The service was stopped: signal: killed');
        setInterval(() => console.log('Angular kept waiting'), 1000);
        """;

    private string ProposedScript()
        => File.ReadAllText(Path.Combine(_repository, "docs", "global-personas", "frontend-pilot", "build-studio.mjs"));

    // The cap card adds exactly one line to the frontend-build stage of the live declaration.
    private void WriteProposedDeclaration(string repository)
    {
        var studio = Directory.CreateDirectory(Path.Combine(repository, ".agent-studio")).FullName;
        var lines = File.ReadAllLines(Path.Combine(_repository, ".agent-studio", "project.yml")).ToList();
        var stage = lines.IndexOf("  - id: frontend-build");
        var end = lines.FindIndex(stage + 1, line => !line.StartsWith("    ", StringComparison.Ordinal)) is var next and >= 0
            ? next : lines.Count;
        var memory = lines.FindIndex(stage + 1, end - stage - 1, line => line.StartsWith("    memory: ", StringComparison.Ordinal));
        Assert.True(stage >= 0 && memory > stage, "The frontend-build stage has no memory line; refresh the cap brief.");
        lines.Insert(memory + 1, "    maxPerHost: 1");
        File.WriteAllLines(Path.Combine(studio, "project.yml"), lines);
        // The reader checks that the prepare script, tool manifests and release sources exist.
        var referenced = lines.Select(line => Regex.Match(line, @"^\s+(?:-\s+)?(?:prepare|node|dotnetSdk|source): (\S+)$"))
            .Where(match => match.Success).Select(match => match.Groups[1].Value);
        foreach (var file in referenced)
        {
            var target = Path.Combine(repository, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(_repository, file), target);
        }
    }

    private string Tree(string name, string script, string cli)
    {
        var tree = Path.Combine(_root, name);
        var scripts = Directory.CreateDirectory(Path.Combine(tree, "frontend", "scripts")).FullName;
        var bin = Directory.CreateDirectory(Path.Combine(tree, "frontend", "node_modules", "@angular", "cli", "bin")).FullName;
        File.WriteAllText(Path.Combine(scripts, "build-studio.mjs"), script);
        File.WriteAllText(Path.Combine(bin, "ng.js"), cli);
        return tree;
    }

    private Task<BuildTestGateResult> Run(string tree, TimeSpan budget, string? events = null)
    {
        var runner = new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, Path.Combine(tree, "cache"))
        {
            HostMemory = Memory(Path.GetFileName(tree), events),
        };
        return runner.RunAsync(new BuildTestGateRequest(tree, null, "test", RequireExactSubject: false), null,
            new BuildProfile
            {
                BuildCmds = [BuildCommand],
                Stages = [new("frontend-build", ProjectStageKind.Build, BuildCommand, new ProjectStageResources(GiB))],
            }, PostStepMode.Fail, budget, CancellationToken.None);
    }

    private GateFailureTriage Triage(string tree, BuildTestGateResult result)
    {
        IntegrationGateReceipts.Record(Path.Combine(_root, tree), "pre-develop-build-gate", result);
        var log = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_root, tree, "post-steps"), "*.log")));
        Assert.Equal(tree == "proposed", log.Contains(Marker, StringComparison.Ordinal));
        return GateFailureTriagePolicy.Classify(log);
    }

    private Task<GateHostMemory.Lease> Acquire(VerifyPlan plan, VerifyCommand command, CancellationToken ct)
    {
        var admission = GateHostMemory.Request.Resolve(plan, command, command.Command, stageMeasurement: false);
        return Memory("host").AcquireAsync("studio", admission.Stage!.Id, plan.MeasurementRevision(admission.Stage),
            admission.Resources, ct, sharedDefault: admission.SharedDefault, invocation: admission.Invocation);
    }

    private static async Task AssertWaiting(Task<GateHostMemory.Lease> admission)
    {
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.False(admission.IsCompleted);
    }

    // A gate host shaped like kori-gate: a 48 GiB cgroup admits two 16 GiB stages, not three.
    // Workers on the same host share one lock namespace.
    private GateHostMemory Memory(string host, string? events = null)
        => GateHostMemory.ForWorker(replay: false, path => path switch
        {
            "/proc/self/cgroup" => ["0::/gate/worker"],
            "/sys/fs/cgroup/gate/memory.max" => [(48 * GiB).ToString(CultureInfo.InvariantCulture)],
            "/sys/fs/cgroup/gate/memory.current" => ["0"],
            "/sys/fs/cgroup/gate/memory.events" when events is not null => File.ReadAllLines(events),
            _ => [],
        }, Path.Combine(_root, "memory-" + host));

    private static string Describe(ProjectExecutionStage? stage)
        => stage is null ? "unbound" : $"{stage} " + string.Join(",", stage.Environment
            .OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value));

    private static string Js(string value) => System.Text.Json.JsonSerializer.Serialize(value);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
