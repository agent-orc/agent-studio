using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class DurableAgentProcessTests
{
    [Theory]
    [InlineData(null, null, null, false, false)]
    [InlineData(" AGT-12 , agt-34 ", "AGT-12", null, true, false)]
    [InlineData("AGT-12", "*", null, false, true)]
    [InlineData(null, "*", false, false, false)]
    [InlineData(null, "AGT-34", false, false, false)]
    [InlineData(null, null, true, false, true)]
    public void Coding_worker_spec_carries_tool_opt_ins(
        string? imageTasks, string? webTasks, bool? allowWebAccess, bool image, bool web)
    {
        var (options, _, _, _) = RunnerOptions.Parse([], name => name switch
        {
            "RUNNER_CODEX_IMAGE_TASKS" => imageTasks,
            "RUNNER_CODEX_WEB_TASKS" => webTasks,
            _ => null,
        });

        var spec = DurableAgentProcess.BuildSpec(options, Path.GetTempPath(), "fixture", Path.GetTempPath(),
            new RunSpecDto(CliType: "codex", AllowWebAccess: allowWebAccess), cleanContextKey: "AGT-34");

        Assert.Equal(image, spec.CodexImageEnabled);
        Assert.Equal(web, spec.CodexWebEnabled);
    }

    [Theory]
    [InlineData("codex", "coding", RunWebAccess.NoWeb, "*", RunWebAccess.NoWeb)]
    [InlineData("codex", "coding", null, "*", RunWebAccess.MayChangeFiles)]
    [InlineData("codex", "research", null, "AGT-34", RunWebAccess.ReadOnly)]
    [InlineData("claude", "research", null, "*", RunWebAccess.NoWeb)]
    [InlineData("claude", "coding", RunWebAccess.MayChangeFiles, null, RunWebAccess.MayChangeFiles)]
    public void Web_access_of_the_claim_wins_over_the_host_task_list(
        string cli, string mode, string? claimed, string? webTasks, string expected)
    {
        var (options, _, _, _) = RunnerOptions.Parse([], name => name == "RUNNER_CODEX_WEB_TASKS" ? webTasks : null);

        var spec = DurableAgentProcess.BuildSpec(options, Path.GetTempPath(), "fixture", Path.GetTempPath(),
            new RunSpecDto(CliType: cli, CardMode: mode, WebAccess: claimed), cleanContextKey: "AGT-34");

        Assert.Equal(expected, spec.WebAccess);
        Assert.Equal(expected != RunWebAccess.NoWeb, spec.CodexWebEnabled);
    }

    /// <summary>The table in cli.md that says what decides the web search of Codex must match the launch.</summary>
    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("Studio claim, current runner", true)]
    [InlineData("Task Server claim", false)]
    [InlineData("Direct start with `--task`", false)]
    public void Documentation_names_what_decides_the_web_search_of_Codex(string start, bool cardDecides)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AGENTS.md"))) root = root.Parent;
        var row = Assert.Single(File.ReadLines(Path.Combine(root!.FullName, "docs", "system", "domains", "cli.md")),
            line => line.StartsWith($"| {start} |", StringComparison.Ordinal));
        Assert.Equal(cardDecides, row.Contains("`allowWebAccess`", StringComparison.Ordinal));
        Assert.Equal(!cardDecides, row.Contains("`RUNNER_CODEX_WEB_TASKS`", StringComparison.Ordinal));

        var (options, _, _, _) = RunnerOptions.Parse([], name => name == "RUNNER_CODEX_WEB_TASKS" ? "*" : null);
        var claim = start switch
        {
            // Studio always sends the decision of the card, here "off".
            "Studio claim, current runner" => new RunSpecDto(CliType: "codex", AllowWebAccess: false),
            "Task Server claim" => new RunSpecDto(CliType: "codex", CardMode: "coding"),
            _ => null,
        };
        Assert.Equal(cardDecides ? RunWebAccess.NoWeb : RunWebAccess.MayChangeFiles,
            DurableAgentProcess.WebAccessLevel(options, claim, "codex", "AGT-34"));
    }

    [Fact]
    public async Task Detached_worker_keeps_starting_release_after_current_switch()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("detached-release-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var releases = root.CreateSubdirectory("releases");
            var old = releases.CreateSubdirectory("old-release");
            var next = releases.CreateSubdirectory("new-release");
            // Use the runner build output, including its apphost and runtime files.
            var output = new DirectoryInfo(AppContext.BaseDirectory);
            while (output is not null && !File.Exists(Path.Combine(output.FullName, "runner", "AgentRunner.csproj")))
                output = output.Parent;
            Assert.NotNull(output);
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            var hostOutput = Path.Combine(output.FullName, "runner", "bin", configuration, "net10.0");
            foreach (var file in Directory.EnumerateFiles(hostOutput))
                ExecutableScript.Copy(file, Path.Combine(old.FullName, Path.GetFileName(file)));
            var current = Path.Combine(root.FullName, "current");
            Directory.CreateSymbolicLink(current, old.FullName);
            var done = Path.Combine(root.FullName, "continue");
            var temp = WorkerAttemptTemp.Ensure(root.FullName);
            var stub = CarStubCli.Write(root.FullName,
                $"while [ ! -f '{done}' ]; do sleep 0.1; done\n"
                + $"test \"$TMPDIR\" = '{temp}' && test \"$UseSharedCompilation\" = false");
            var spec = new DetachedJobSpec(stub, [], root.FullName, "fixture", root.FullName, 50, CliType: "claude");
            var specPath = Path.Combine(root.FullName, "spec.json");
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            await File.WriteAllTextAsync(specPath, JsonSerializer.Serialize(spec, json), deadline.Token);
            var start = new ProcessStartInfo(Path.Combine(current, "agent-host"))
            {
                WorkingDirectory = root.FullName,
                UseShellExecute = false,
            };
            start.Environment.Remove("RUNNER_RELEASE_ID");
            start.Environment["CLAUDE_CODE_OAUTH_TOKEN"] = "fixture-" + Guid.NewGuid().ToString("N");
            DurableAgentProcess.ApplyWorkerEnvironment(start.Environment, "claude", temp);
            start.ArgumentList.Add("--detached-worker");
            start.ArgumentList.Add(specPath);
            using var worker = Process.Start(start)!;
            try
            {
                var identityPath = Path.Combine(root.FullName, "worker.json");
                while (!File.Exists(identityPath))
                    await Task.Delay(50, deadline.Token);
                Directory.Delete(current);
                Directory.CreateSymbolicLink(current, next.FullName);
                Assert.False(worker.HasExited);
                var identity = JsonSerializer.Deserialize<DetachedWorkerIdentity>(
                    await File.ReadAllTextAsync(identityPath, deadline.Token), json)!;
                Assert.Equal("old-release", identity.Binary!.ReleaseId);
                Assert.Equal(RunnerReleaseIdentity.CurrentBinary.ModuleVersionId, identity.Binary.ModuleVersionId);
                await File.WriteAllTextAsync(done, "", deadline.Token);
                await worker.WaitForExitAsync(deadline.Token);
                Assert.Equal(0, worker.ExitCode);
                Assert.False(Directory.Exists(temp));
                var line = WorkerCgroup.ObserveWorker(root.FullName, worker.Id).Describe();
                Assert.Contains("accounting=measured method=process-tree", line);
                Assert.DoesNotContain("memoryPeak=unknown", line);
            }
            finally
            {
                if (!worker.HasExited)
                {
                    worker.Kill(entireProcessTree: true);
                    await worker.WaitForExitAsync();
                }
            }
        }
        finally
        {
            WorkerAttemptTemp.Remove(root.FullName);
            root.Delete(recursive: true);
        }
    }

    private static readonly string[] CredentialNames =
    [
        "CLAUDE_CODE_OAUTH_TOKEN", "ANTHROPIC_API_KEY", "OPENAI_API_KEY", "CODEX_API_KEY",
        "GEMINI_API_KEY", "GOOGLE_API_KEY", "GH_TOKEN", "GITHUB_TOKEN",
        "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN", "AWS_PROFILE",
        "AZURE_CLIENT_SECRET", "GCP_ACCESS_TOKEN", "GOOGLE_APPLICATION_CREDENTIALS",
        "SSH_AUTH_SOCK", "SSH_AGENT_PID", "KUBECONFIG", "DOCKER_AUTH_CONFIG",
        "RUNNER_AUTH_TOKEN", "CONNECTOR_SESSION_SECRET", "UNRELATED_FUTURE_SECRET",
    ];

    private static Dictionary<string, string?> FixtureEnvironment()
    {
        var environment = CredentialNames.ToDictionary(name => name,
            _ => (string?)("fixture-" + Guid.NewGuid().ToString("N")), StringComparer.Ordinal);
        foreach (var name in new[] { "PATH", "HOME", "TMPDIR", "NUGET_PACKAGES",
                     "NPM_CONFIG_CACHE", "PLAYWRIGHT_BROWSERS_PATH", "DOTNET_ROOT", "XDG_CACHE_HOME" })
            environment[name] = "/fixture/" + name;
        return environment;
    }

    [Theory]
    [InlineData("claude", "CLAUDE_CODE_OAUTH_TOKEN")]
    [InlineData("codex", "CODEX_API_KEY")]
    [InlineData(null, null)]
    [InlineData("unsupported", null)]
    public void Coding_worker_keeps_only_runtime_and_selected_auth(string? cli, string? authName)
    {
        var environment = FixtureEnvironment();
        var expectedAuth = authName is null ? null : environment[authName];
        using var candidate = ProviderAuthEnvironment.UseCandidateClaudeToken(
            environment["CLAUDE_CODE_OAUTH_TOKEN"]!);
        DurableAgentProcess.ApplyWorkerEnvironment(environment, cli);
        foreach (var name in CredentialNames)
            if (name == authName) Assert.Equal(expectedAuth, environment[name]);
            else Assert.False(environment.ContainsKey(name), $"Unexpected variable: {name}");
        Assert.Equal("/fixture/PATH", environment["PATH"]);
        Assert.Equal("/fixture/HOME", environment["HOME"]);
        Assert.Equal("/fixture/NUGET_PACKAGES", environment["NUGET_PACKAGES"]);
        Assert.Equal("/fixture/NPM_CONFIG_CACHE", environment["NPM_CONFIG_CACHE"]);
        Assert.Equal("/fixture/PLAYWRIGHT_BROWSERS_PATH", environment["PLAYWRIGHT_BROWSERS_PATH"]);
        Assert.True(WorkerBuildServerHygiene.IsFenced(environment));
    }

    [Fact]
    public void Codex_limit_reaches_the_detached_worker_and_stops_before_the_agent()
    {
        const string setting = "RUNNER_CODEX_RUNS_PER_SIGN_IN";
        var environment = FixtureEnvironment();
        environment[setting] = "6";
        DurableAgentProcess.ApplyWorkerEnvironment(environment, "codex");
        Assert.Equal("6", environment[setting]);
        WorkerEdgeCredentialBoundary.ApplyCodingEnvironment(environment, "codex", unattendedCoding: true);
        Assert.False(environment.ContainsKey(setting));
        environment[setting] = "6";
        DurableAgentProcess.ApplyWorkerEnvironment(environment, "claude");
        Assert.False(environment.ContainsKey(setting));
    }

    [Fact]
    public void Claude_api_key_is_the_fallback_when_no_oauth_token_is_supplied()
    {
        var environment = FixtureEnvironment();
        environment.Remove("CLAUDE_CODE_OAUTH_TOKEN");
        var expected = environment["ANTHROPIC_API_KEY"];
        DurableAgentProcess.ApplyWorkerEnvironment(environment, "claude");
        Assert.Equal(expected, environment["ANTHROPIC_API_KEY"]);
        Assert.False(environment.ContainsKey("OPENAI_API_KEY"));
    }

    [Fact]
    public void Scoped_candidate_wins_only_for_claude_workers()
    {
        var candidate = "fixture-" + Guid.NewGuid().ToString("N");
        using var scope = ProviderAuthEnvironment.UseCandidateClaudeToken(candidate);
        var claude = FixtureEnvironment();
        DurableAgentProcess.ApplyWorkerEnvironment(claude, "claude");
        Assert.Equal(candidate, claude["CLAUDE_CODE_OAUTH_TOKEN"]);
        Assert.False(claude.ContainsKey("ANTHROPIC_API_KEY"));
        var codex = FixtureEnvironment();
        DurableAgentProcess.ApplyWorkerEnvironment(codex, "codex");
        Assert.False(codex.ContainsKey("CLAUDE_CODE_OAUTH_TOKEN"));
    }

    [Theory]
    [InlineData("claude", "CLAUDE_CONFIG_DIR", "CODEX_HOME")]
    [InlineData("codex", "CODEX_HOME", "CLAUDE_CONFIG_DIR")]
    public void Only_selected_provider_config_home_survives(string cli, string selected, string unrelated)
    {
        var environment = FixtureEnvironment();
        environment[selected] = "/fixture/selected";
        environment[unrelated] = "/fixture/unrelated";
        DurableAgentProcess.ApplyWorkerEnvironment(environment, cli);
        Assert.Equal("/fixture/selected", environment[selected]);
        Assert.False(environment.ContainsKey(unrelated));
    }

    [Theory]
    [InlineData("claude", "CLAUDE_CODE_OAUTH_TOKEN", false)]
    [InlineData("claude", "ANTHROPIC_API_KEY", false)]
    [InlineData("codex", "CODEX_API_KEY", false)]
    [InlineData("codex", "OPENAI_API_KEY", false)]
    [InlineData("claude", "CLAUDE_CODE_OAUTH_TOKEN", true)]
    [InlineData("claude", "ANTHROPIC_API_KEY", true)]
    [InlineData("codex", "CODEX_API_KEY", true)]
    [InlineData("codex", "OPENAI_API_KEY", true)]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Spawned_process_observes_the_same_auth_boundary(string cli, string selected, bool car)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var runtime = new FixtureRuntime();
        var environment = FixtureEnvironment();
        runtime.ApplyTo(environment);
        if (selected == "ANTHROPIC_API_KEY") environment.Remove("CLAUDE_CODE_OAUTH_TOKEN");
        if (selected == "OPENAI_API_KEY") environment.Remove("CODEX_API_KEY");
        var expected = environment[selected];
        var start = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment.Clear();
        foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        start.ArgumentList.Add("-c");
        // Emit names only. The expected value is a generated fixture, never host auth.
        start.ArgumentList.Add(string.Join("\n", CredentialNames.Select(name =>
                $"[ \"${{{name}+x}}\" = x ] && printf '%s\\n' '{name}'"))
            + $"\n[ \"${selected}\" = '{expected}' ] && worker-tool");
        Process process;
        if (car)
            process = new CarWorkerExecution.CodingWorkerSpawner(cli).Spawn(start).Process;
        else
        {
            DurableAgentProcess.ApplyWorkerEnvironment(start.Environment, cli);
            process = Process.Start(start)!;
        }
        using (process)
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var output = await process.StandardOutput.ReadToEndAsync(deadline.Token);
                await process.WaitForExitAsync(deadline.Token);
                Assert.Equal(0, process.ExitCode);
                Assert.Equal(selected, output.Trim());
                foreach (var cache in runtime.CachePaths)
                    Assert.Equal("cache-ok", File.ReadAllText(Path.Combine(cache, "probe")));
            }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            }
        }
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void Serialized_preparation_environment_cannot_reintroduce_credentials(string cli)
    {
        var options = new RunnerOptions
        {
            ServerUrl = "http://localhost", RunnerId = "fixture", RunnerName = "fixture",
            Hostname = "fixture", BackendName = "fixture", WorkDir = Path.GetTempPath(),
            BaseBranch = "main", CliType = cli, CodexCliBin = "codex", ClaudeCliBin = "claude",
        };
        var environment = FixtureEnvironment().ToDictionary(pair => pair.Key, pair => pair.Value!);
        var spec = DurableAgentProcess.BuildSpec(options, Path.GetTempPath(), "fixture", Path.GetTempPath(),
            environment: environment);
        Assert.NotNull(spec.Environment);
        foreach (var name in CredentialNames) Assert.False(spec.Environment.ContainsKey(name), name);
        Assert.Equal(environment["NUGET_PACKAGES"], spec.Environment["NUGET_PACKAGES"]);
    }

    [Fact]
    public void Pinned_car_windows_spawn_contract_preserves_pipes_and_tree_stop()
    {
        var method = CarWorkerExecution.CodingWorkerSpawner.WindowsSpawnMethod;
        Assert.Equal(new[]
        {
            typeof(string), typeof(IReadOnlyList<string>), typeof(string),
            typeof(IReadOnlyDictionary<string, string>), typeof(bool), typeof(Microsoft.Extensions.Logging.ILogger),
            typeof(Action<int>),
        }, method.GetParameters().Select(parameter => parameter.ParameterType).ToArray());
        foreach (var (name, type) in new[]
        {
            ("Process", typeof(Process)), ("Stdin", typeof(FileStream)),
            ("Stdout", typeof(FileStream)), ("Stderr", typeof(FileStream)), ("KillTree", typeof(Action)),
        })
            Assert.Equal(type, method.ReturnType.GetProperty(name)?.PropertyType);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void Missing_environment_auth_keeps_native_login_available_without_inventing_keys(string cli)
    {
        var environment = new Dictionary<string, string?> { ["HOME"] = "/fixture/home" };
        DurableAgentProcess.ApplyWorkerEnvironment(environment, cli);
        foreach (var name in CredentialNames) Assert.False(environment.ContainsKey(name), name);
        Assert.Equal("/fixture/home", environment["HOME"]);
    }

    private sealed class FixtureRuntime : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "worker-environment-" + Guid.NewGuid().ToString("N"));
        private readonly string[] _cacheNames = ["NUGET_PACKAGES", "NPM_CONFIG_CACHE", "PLAYWRIGHT_BROWSERS_PATH"];
        internal string[] CachePaths => _cacheNames.Select(name => Path.Combine(_root, name)).ToArray();

        internal FixtureRuntime()
        {
            Directory.CreateDirectory(Path.Combine(_root, "bin"));
            foreach (var cache in CachePaths) Directory.CreateDirectory(cache);
            var tool = Path.Combine(_root, "bin", "worker-tool");
            ExecutableScript.Write(tool, """
                #!/bin/sh
                for cache in "$NUGET_PACKAGES" "$NPM_CONFIG_CACHE" "$PLAYWRIGHT_BROWSERS_PATH"; do
                    printf 'cache-ok' > "$cache/probe" || exit 11
                done
                """);
        }

        internal void ApplyTo(IDictionary<string, string?> environment)
        {
            environment["PATH"] = Path.Combine(_root, "bin");
            environment["HOME"] = _root;
            environment["TMPDIR"] = _root;
            foreach (var name in _cacheNames) environment[name] = Path.Combine(_root, name);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Terminal_result_wins_when_worker_exits_between_discovery_checks()
    {
        var terminal = new DetachedJobResult(
            0,
            "before-restart\n[[TASK_DONE]]\n",
            "",
            false,
            DateTime.UtcNow);
        var resultReads = 0;

        var observation = DurableAgentProcess.InspectForReattach(
            () => ++resultReads == 1 ? null : terminal,
            () => (false, "process has exited"));

        Assert.False(observation.IsLive);
        Assert.Same(terminal, observation.Result);
        Assert.Equal("durable result ready", observation.Detail);
        Assert.Equal(2, resultReads);
    }

    [Fact]
    public void Output_read_continues_behind_the_last_line_and_costs_only_new_bytes()
    {
        using var output = new OutputFile();
        output.Append(string.Concat(Enumerable.Range(1, 1000).Select(number => OutputFile.Line(number))));

        Assert.Equal(1000, output.Process.ReadAfter(0).Count);
        var before = output.Process.OutputBytesRead;
        Assert.Equal(new FileInfo(output.Process.LogPath).Length, before);

        Assert.Empty(output.Process.ReadAfter(1000));
        Assert.Equal(before, output.Process.OutputBytesRead);

        var added = OutputFile.Line(1001);
        added = OutputFile.Line(1001, new string('x', 200 - added.Length));
        output.Append(added);
        Assert.Equal(1001, Assert.Single(output.Process.ReadAfter(1000)).Sequence);
        Assert.Equal(before + 200, output.Process.OutputBytesRead);
    }

    [Fact]
    public void Output_read_returns_a_half_line_only_after_its_line_break()
    {
        using var output = new OutputFile();
        output.Append(OutputFile.Line(1));
        Assert.Single(output.Process.ReadAfter(0));
        // Longer than the read buffer, and split inside a two-byte character.
        var text = new string('a', 100_000) + "\u00e9" + new string('b', 100_000);
        var bytes = Encoding.UTF8.GetBytes(OutputFile.Line(2, text));
        var split = Array.IndexOf(bytes, (byte)0xC3) + 1;
        Assert.True(split > 0);

        output.Append(bytes[..split]);
        Assert.Empty(output.Process.ReadAfter(1));
        output.Append(bytes[split..^1]);
        Assert.Empty(output.Process.ReadAfter(1));
        output.Append(bytes[^1..]);

        Assert.Equal(text, Assert.Single(output.Process.ReadAfter(1)).Text);
        Assert.Empty(output.Process.ReadAfter(1));
    }

    [Fact]
    public void Output_read_returns_a_late_line_with_a_smaller_sequence()
    {
        using var output = new OutputFile();
        output.Append(OutputFile.Line(5) + OutputFile.Line(7));
        Assert.Equal([5L, 7L], output.Process.ReadAfter(0).Select(line => line.Sequence));

        output.Append(OutputFile.Line(6));

        Assert.Equal(6, Assert.Single(output.Process.ReadAfter(7)).Sequence);
    }

    [Fact]
    public void Output_read_starts_again_when_the_file_was_replaced_by_a_shorter_one()
    {
        using var output = new OutputFile();
        output.Append(string.Concat(Enumerable.Range(1, 10).Select(number => OutputFile.Line(number))));
        Assert.Equal(10, output.Process.ReadAfter(0).Count);

        File.WriteAllText(output.Process.LogPath, OutputFile.Line(1) + OutputFile.Line(2) + OutputFile.Line(3));

        Assert.Equal(3, Assert.Single(output.Process.ReadAfter(2)).Sequence);
    }

    [Fact]
    public void First_output_read_filters_by_sequence_orders_lines_and_skips_invalid_json()
    {
        using var output = new OutputFile();
        output.Append(OutputFile.Line(1) + OutputFile.Line(4) + "{broken}\n\n" + OutputFile.Line(3));

        Assert.Equal([3L, 4L], output.Process.ReadAfter(1).Select(line => line.Sequence));
    }

    private sealed class OutputFile : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("durable-output-");

        internal OutputFile() => Process = DurableAgentProcess.Attach(new PersistedRunnerSlot(
            "AGT-1", "attempt", null!, null, null, null, null, null, null,
            _root.FullName, _root.FullName, null, null, 0, "running", DateTime.UnixEpoch));

        internal DurableAgentProcess Process { get; }

        // clock-independent: the reader never compares a line timestamp with now.
        internal static string Line(long sequence, string text = "")
            => $$"""{"sequence":{{sequence}},"timestamp":"2026-12-27T00:00:00Z","stream":"stdout","text":"{{text}}"}""" + "\n";

        internal void Append(string text) => Append(Encoding.UTF8.GetBytes(text));

        internal void Append(byte[] bytes)
        {
            using var stream = new FileStream(Process.LogPath, FileMode.Append);
            stream.Write(bytes);
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
