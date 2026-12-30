using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>AGT-5693: an extension whose correction calls for another skill gets a further turn, up to three.</summary>
public sealed partial class RemoteTaskRunnerRestartTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record SkillRunFixture(RunnerOptions Options, RunLeaseInfoDto Lease, RunnerStateStore Store,
        PersistedRunnerSlot Slot, string Results)
    {
        public int Turns => Directory.Exists(Results) ? Directory.GetFiles(Results, "prompt-*.txt").Length : 0;
        public string Prompt(int turn) => File.ReadAllText(Path.Combine(Results, $"prompt-{turn}.txt"));

        /// <summary>The skills marked as extension in each receipt after the launch selection, by revision.</summary>
        public string[] Extensions() => Directory.GetFiles(Results, "skill-selection-*.json")
            .Select(path => JsonSerializer.Deserialize<RunSkillReceipt>(File.ReadAllText(path), Web)!)
            .OrderBy(receipt => receipt.Revision)
            .Select(receipt => $"r{receipt.Revision}: " + string.Join(", ", receipt.Candidates
                .Where(candidate => candidate.Reason == RunSkillSelection.Extension).Select(candidate => candidate.SkillId)))
            .ToArray();
    }

    /// <summary>
    /// A run whose first turn is finished and changed one .cs file. Extension turn N writes
    /// the files of <paramref name="filesByTurn"/>[N-1]; <paramref name="heldTurn"/> waits for release.
    /// </summary>
    private async Task<SkillRunFixture> FinishedFirstTurnAsync(string[] filesByTurn, int heldTurn = 0)
    {
        var origin = Path.Combine(_root, "origin.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed"));
        var work = Path.Combine(_root, "runner-work");
        var state = Path.Combine(_root, "state");
        var writes = string.Join("\n", filesByTurn.Select((files, index) =>
            $"if [ $turn = {index + 1} ]; then for file in {files}; do echo change > \"$file\"; done; fi"));
        var stub = CarStubCli.Write(state, $$"""
            turn=1
            while [ -f "$JOB_RESULTS_DIR/prompt-$turn.txt" ]; do turn=$((turn+1)); done
            cat > "$JOB_RESULTS_DIR/prompt-$turn.txt"
            {{writes}}
            if [ $turn = {{heldTurn}} ]; then
                while [ ! -f "$JOB_RESULTS_DIR/release" ]; do sleep 0.1; done
            fi
            printf '%s\n' '[[TASK_DONE]]'
            """);
        var options = Options(work, state, origin, customCli: stub);
        var lease = Lease(attemptId: "rat-extensions");
        var workspace = new GitWorkspace(options, lease.TaskKey, _ => { });
        await workspace.PrepareAsync(_deadline.Token);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "first.cs"), "// first turn");
        var store = new RunnerStateStore(state);
        var slot = store.Create(lease.TaskKey, lease, workspace.RepoPath);
        (string Id, string Glob)[] skills =
            [("studio/angular", "*.ts"), ("studio/design", "*.scss"), ("studio/docs", "*.txt"), ("studio/dotnet", "*.cs")];
        var selection = new RunSkillSelection(
            new("selection", lease.TaskKey, slot.AttemptId, "coding", "developer", "revision", null, null, null, 1,
                skills.Select(skill => new RunSkillCandidate(skill.Id, "1.0.0", skill.Id + "-digest", 9, "excluded-trigger")).ToArray()),
            skills.Select(skill => new RunSkillPackage(skill.Id, $"Text of {skill.Id}.", ["coding"], [skill.Glob])).ToArray());
        slot = store.Save(slot with
        {
            BaseSha = workspace.BaseSha,
            RunSpec = new(CliType: "claude", ContextMode: "shared", SkillSelection: selection, RunTimeoutSeconds: 50),
            Phase = "running",
        });
        await File.WriteAllTextAsync(Path.Combine(slot.WorkerDirectory, "result.json"), JsonSerializer.Serialize(
            new DetachedJobResult(0, """{"type":"system","subtype":"init","session_id":"cba0721e-3bec-4d09-8f25-71886ee2ce10"}""" + "\n[[TASK_DONE]]",
                "", false, lease.AcquiredAt), Web));
        var results = Path.Combine(work, "tasks", GitWorkspace.SafeSegment(lease.TaskKey), "results");
        return new(options, lease, store, slot, results);
    }

    [SkippableTheory]
    [InlineData("panel.ts panel.scss", 2)]
    [InlineData("", 1)]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Extension_that_changes_a_frontend_file_gets_a_second_one_with_only_the_missing_skills(
        string firstExtensionFiles, int expectedTurns)
    {
        PlatformGate.LinuxOnly("the detached CLI is a shell stub");
        using var credential = ProviderAuthEnvironment.UseCandidateClaudeToken($"fixture-{Guid.NewGuid():N}");
        var fixture = await FinishedFirstTurnAsync([firstExtensionFiles]);
        var server = new RunnerApiHandler(fixture.Lease);
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, fixture.Options.RunnerId);

        var exit = await new RemoteTaskRunner(fixture.Options, client, _ => { }, fixture.Store)
            .ReattachAsync(fixture.Slot, _deadline.Token);

        Assert.True(exit == 0, server.CompletionBodies.ToString());
        Assert.Equal(expectedTurns, fixture.Turns);
        Assert.Contains("Text of studio/dotnet.", fixture.Prompt(1));
        Assert.Equal(expectedTurns == 1
            ? ["r2: studio/dotnet"]
            : ["r2: studio/dotnet", "r3: studio/angular, studio/design, studio/dotnet"], fixture.Extensions());
        if (expectedTurns == 2)
        {
            Assert.Contains("Text of studio/angular.", fixture.Prompt(2));
            Assert.Contains("Text of studio/design.", fixture.Prompt(2));
            Assert.DoesNotContain("Text of studio/dotnet.", fixture.Prompt(2));
        }
        Assert.Single(server.Paths, path => path == "/api/runner/completion");
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Fourth_extension_is_refused_and_the_reason_names_the_missing_skill()
    {
        PlatformGate.LinuxOnly("the detached CLI is a shell stub");
        using var credential = ProviderAuthEnvironment.UseCandidateClaudeToken($"fixture-{Guid.NewGuid():N}");
        var fixture = await FinishedFirstTurnAsync(["panel.ts", "panel.scss", "notes.txt"]);
        var server = new RunnerApiHandler(fixture.Lease);
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, fixture.Options.RunnerId);

        var exit = await new RemoteTaskRunner(fixture.Options, client, _ => { }, fixture.Store)
            .ReattachAsync(fixture.Slot, _deadline.Token);

        Assert.Equal(1, exit);
        Assert.Equal(3, fixture.Turns);
        Assert.Equal(["r2: studio/dotnet", "r3: studio/angular, studio/dotnet",
            "r4: studio/angular, studio/design, studio/dotnet"], fixture.Extensions());
        using var completion = JsonDocument.Parse(server.CompletionBodies.ToString());
        Assert.Equal("Blocked", completion.RootElement.GetProperty("outcome").GetString());
        Assert.Contains("skill-extension-changed-scope (missing skills: studio/docs)", server.CompletionBodies.ToString());
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Runner_restarted_during_the_second_extension_continues_it_once()
    {
        PlatformGate.LinuxOnly("the detached CLI is a shell stub");
        using var credential = ProviderAuthEnvironment.UseCandidateClaudeToken($"fixture-{Guid.NewGuid():N}");
        var fixture = await FinishedFirstTurnAsync(["panel.ts", "panel.scss"], heldTurn: 2);
        var server = new RunnerApiHandler(fixture.Lease);
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, fixture.Options.RunnerId);
        using var daemonShutdown = new CancellationTokenSource();
        var first = new RemoteTaskRunner(fixture.Options, client, _ => { }, fixture.Store)
            .ReattachAsync(fixture.Slot, _deadline.Token, daemonShutdown.Token);
        while (fixture.Turns < 2) await Task.Delay(50, _deadline.Token);
        daemonShutdown.Cancel();
        await first.WaitAsync(_deadline.Token);
        Assert.DoesNotContain("/api/runner/completion", server.Paths);

        var replacementStore = new RunnerStateStore(fixture.Options.StateDir);
        var recovered = Assert.Single(replacementStore.LoadAll());
        Assert.EndsWith("skill-extension-2", recovered.WorkerDirectory);
        // The second extension gets only the run time that the first one left.
        var firstExtension = Path.GetDirectoryName(recovered.WorkerDirectory)!;
        Assert.Equal(50, DurableAgentProcess.TryReadSpec(firstExtension)!.TimeoutSeconds);
        Assert.InRange(DurableAgentProcess.TryReadSpec(recovered.WorkerDirectory)!.TimeoutSeconds, 1, 49);
        Assert.True(DurableAgentProcess.VerifyLive(recovered, out var proof), proof);
        await File.WriteAllTextAsync(Path.Combine(fixture.Results, "release"), "");
        var exit = await new RemoteTaskRunner(fixture.Options, client, _ => { }, replacementStore)
            .ReattachAsync(recovered, _deadline.Token);

        Assert.True(exit == 0, server.CompletionBodies.ToString());
        // The second extension ran once, and its change to a stylesheet opened the third.
        Assert.Equal(3, fixture.Turns);
        Assert.Contains("Text of studio/angular.", fixture.Prompt(2));
        Assert.Contains("Text of studio/design.", fixture.Prompt(3));
        Assert.DoesNotContain("Text of studio/angular.", fixture.Prompt(3));
        Assert.Equal(["r2: studio/dotnet", "r3: studio/angular, studio/dotnet",
            "r4: studio/angular, studio/design, studio/dotnet"], fixture.Extensions());
        Assert.Single(server.Paths, path => path == "/api/runner/completion");
    }
}
