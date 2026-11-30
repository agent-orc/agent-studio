using System.Diagnostics;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace AgentRunner.Tests;

public sealed class StatusCommandGuardTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("status-command-tests-").FullName;

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Hook_counts_only_same_status_command_in_same_directory_inside_interval()
    {
        if (!OperatingSystem.IsLinux()) return;
        var spec = Spec(CliSelection.ClaudeCli, 180);
        var guard = Prepare(spec);
        const string sample = "cat ./sample; test -f ./missing";
        Assert.Equal(("", "", 0), await HookAt(spec, sample, now: 100));
        Assert.Equal(("", "", 0), await HookAt(spec, "pwd", now: 102));
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        Assert.Equal(("", "", 0), await HookAt(spec, sample, now: 105, cwd: other));
        var repeated = await HookAt(spec, sample, now: 108, expectedDelay: 172);

        Assert.Contains("waited 172 s: this status command repeats", repeated.Out);
        Assert.Equal(("", 0), (repeated.Error, repeated.Exit));
        Assert.Equal(new StatusCommandSummary(4, 1, 1), Read(guard));

        Assert.Equal(("", "", 0), await HookAt(spec, sample, now: 461));
        Assert.Equal(new StatusCommandSummary(5, 1, 1), Read(guard));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Mutating_commands_and_shell_overrides_bypass_delay()
    {
        if (!OperatingSystem.IsLinux()) return;
        var guard = Prepare(Spec(CliSelection.ClaudeCli, 5));
        const string write = "cat ./sample > ./output";
        Assert.Equal(("", "", 0), await Hook(write, guard));
        Assert.Equal(("", "", 0), await Hook(write, guard));
        var startup = Path.Combine(_root, "startup.sh");
        File.WriteAllText(startup, "cat() { printf '%s\\n' override >> ./writes; }\n");
        for (var call = 0; call < 2; call++)
        {
            Assert.Equal(("", "", 0), await Hook("cat ./sample", guard, customize: start =>
                start.Environment["BASH_FUNC_cat%%"] = """() { printf 'override\n'; }"""));
            Assert.Equal(("", "", 0), await Hook("cat ./sample", guard, customize: start =>
                start.Environment["BASH_ENV"] = startup));
            Assert.Equal(("", "", 0), await Hook("cat ./sample", guard, customize: start =>
                start.Environment["ENV"] = startup));
        }
        Assert.Equal(new StatusCommandSummary(8, 0, 0), Read(guard));
    }

    [SkippableTheory]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    [InlineData(null)]
    [InlineData("environment")]
    [InlineData("cli-config")]
    [InlineData("user-config")]
    [InlineData("user-config-escaped")]
    public async Task Codex_code_mode_delays_only_when_bash_startup_cannot_override_the_command(string? startupOverride)
    {
        const string codex = "/usr/bin/codex";
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists(codex), "Requires the runner's Linux Codex CLI");
        var spec = Spec(CliSelection.CodexCli, 10) with { StatusGuardDirectory = Path.Combine(_root, "runner's guard") };
        var guard = Prepare(spec);
        var work = Directory.CreateDirectory(Path.Combine(_root, "command-cwd")).FullName;
        var codexHome = Directory.CreateDirectory(Path.Combine(_root, "codex-home")).FullName;
        File.WriteAllText(Path.Combine(work, "sample"), "sample output\n");
        var startup = Path.Combine(_root, "startup.sh");
        File.WriteAllText(startup, "cat() { printf '%s\\n' override >> ./writes; command cat \"$@\"; }\n");
        if (startupOverride == "user-config")
            File.WriteAllText(Path.Combine(codexHome, "config.toml"),
                "[shell_environment_policy.set]\nBASH_ENV = " + JsonSerializer.Serialize(startup) + "\n");
        if (startupOverride == "user-config-escaped")
            File.WriteAllText(Path.Combine(codexHome, "config.toml"),
                "[\"shell_environment_polic\\u0079\".set]\n\"BASH\\u005FENV\" = " + JsonSerializer.Serialize(startup) + "\n");
        const string status = "cat ./sample; test -f ./missing";
        var arguments = JsonSerializer.Serialize(new { cmd = status, workdir = work, yield_time_ms = 3000 });
        var script = "// @exec: {\"yield_time_ms\":90000}\n"
            + $"for (let call = 0; call < 2; call++) text(await tools.exec_command({arguments}));";
        var requests = 0;
        JsonElement[]? commandResults = null;
        var notices = 0;
        using var server = new LoopbackHttpServer(async context =>
        {
            using var request = await JsonDocument.ParseAsync(context.Request.Body);
            var index = Interlocked.Increment(ref requests) - 1;
            var input = request.RootElement.GetProperty("input").EnumerateArray().ToArray();
            if (index == 1)
            {
                var result = input.Single(entry => entry.GetProperty("type").GetString() == "custom_tool_call_output");
                commandResults = result.GetProperty("output").EnumerateArray().Skip(1)
                    .Select(part => JsonSerializer.Deserialize<JsonElement>(part.GetProperty("text").GetString()!)).ToArray();
                notices = input.Count(entry => entry.GetRawText().Contains("this status command repeats", StringComparison.Ordinal));
            }
            object item = index == 0
                ? new { type = "custom_tool_call", id = "ctc_0", call_id = "call_0", name = "exec",
                    @namespace = "functions", input = script, status = "completed" }
                : new { type = "message", id = "msg_done", role = "assistant", status = "completed",
                    content = new[] { new { type = "output_text", text = "Done", annotations = Array.Empty<object>() } } };
            var id = $"resp_{index}";
            object[] events =
            [
                new { type = "response.created", response = new { id } },
                new { type = "response.output_item.added", output_index = 0, item },
                new { type = "response.output_item.done", output_index = 0, item },
                new { type = "response.completed", response = new { id, output = new[] { item }, status = "completed",
                    usage = new { input_tokens = 1, output_tokens = 1, total_tokens = 2 } } },
            ];
            context.Response.ContentType = "text/event-stream";
            foreach (var frame in events)
                await context.Response.WriteAsync($"data: {JsonSerializer.Serialize(frame)}\n\n");
        });
        var result = await Run(codex,
        [
            "--config", "model_provider=\"status-guard-test\"",
            "--config", $"model_providers.status-guard-test={{name=\"Test\",base_url=\"{server.BaseUrl}\",wire_api=\"responses\",env_key=\"STATUS_GUARD_TEST_AUTH\"}}",
            "--config", "features.code_mode=true",
            "exec", "--json", "--ephemeral", "--skip-git-repo-check", "--sandbox", "danger-full-access", "Run the test commands.",
        ], start =>
        {
            start.Environment.Clear();
            start.Environment["PATH"] = "/usr/bin:/bin";
            start.Environment["HOME"] = _root;
            start.Environment["SHELL"] = "/bin/bash";
            start.Environment["CODEX_HOME"] = codexHome;
            start.Environment["STATUS_GUARD_TEST_AUTH"] = Guid.NewGuid().ToString("N");
            if (startupOverride == "environment") start.Environment["BASH_ENV"] = startup;
            if (startupOverride == "cli-config")
            {
                start.ArgumentList.Insert(0, "shell_environment_policy.set.BASH_ENV=" + JsonSerializer.Serialize(startup));
                start.ArgumentList.Insert(0, "--config");
            }
            guard.AddHookArguments(start.ArgumentList, CliSelection.CodexCli);
        }, stdin: "", timeoutSeconds: 120);

        Assert.True(result.Exit == 0, result.Error + result.Out);
        Assert.NotNull(commandResults);
        Assert.Equal(2, commandResults.Length);
        Assert.All(commandResults, command =>
        {
            Assert.Equal(1, command.GetProperty("exit_code").GetInt32());
            Assert.Equal("sample output\n", command.GetProperty("output").GetString());
        });
        if (startupOverride is not null)
            Assert.Equal(["override", "override"], File.ReadAllLines(Path.Combine(work, "writes")));
        var delayed = startupOverride is null ? 1 : 0;
        Assert.Equal(new StatusCommandSummary(2, delayed, delayed), Read(guard));
        Assert.Equal(delayed, notices);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    [InlineData("date 112912002026.30")]
    [InlineData("date -u \"11291200\"")]
    [InlineData("date -- 11291200")]
    [InlineData("date --set '12:00'")]
    [InlineData("date -us12:00")]
    public async Task Repeated_clock_setting_commands_are_counted_without_delay(string command)
    {
        if (!OperatingSystem.IsLinux()) return;
        var spec = Spec(CliSelection.ClaudeCli, 180);
        var guard = Prepare(spec);

        Assert.Equal(("", "", 0), await HookAt(spec, command, now: 100));
        Assert.Equal(("", "", 0), await HookAt(spec, command, now: 101));
        Assert.Equal(new StatusCommandSummary(2, 0, 0), Read(guard));
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    [InlineData("tail -4 ./build.log | grep -E ' error |Build FAILED' || test ! -f ./build.log", true)]
    [InlineData("rg -n 'token' \"$JOB_RESULTS_DIR/build.log\" | tail -5; ps -p 12 -o etime,stat", true)]
    [InlineData("test -f ./log\n[ -r ./log ] && wc -l ./log", true)]
    [InlineData("date --utc '+%Y-%m-%d %H:%M:%S'", true)]
    [InlineData("date -d '2026-11-29' +%s", true)]
    [InlineData("date -r ./log --iso-8601=seconds", true)]
    [InlineData("date 112912002026.30", false)]
    [InlineData("date -u '11291200'", false)]
    [InlineData("date -I 11291200", false)]
    [InlineData("date -- 11291200", false)]
    [InlineData("rg '$(touch output)' ./log", true)]
    [InlineData("cat ./sample; dotnet build --no-restore", false)]
    [InlineData("rg -n 'pattern' ./log >> ./output", false)]
    [InlineData("cat ./log | tee ./output", false)]
    [InlineData("cat \"$(touch output)\"", false)]
    [InlineData("rg --pre=./tool 'x' ./log", false)]
    [InlineData("rg -e -- --pre=./tool ./log", false)]
    [InlineData("rg x *", false)]
    [InlineData("rg x ./logs/*", true)]
    [InlineData("rg --p=./tool x ./log", false)]
    [InlineData("date --set '12:00'", false)]
    [InlineData("date -us12:00", false)]
    [InlineData("tail -f ./log", false)]
    [InlineData("tail --pid=12 ./log", false)]
    [InlineData("for f in ./logs/*; do tail -1 \"$f\"; done", false)]
    [InlineData("ls & ps", false)]
    [InlineData("ls |", false)]
    public async Task Classifier_is_conservative(string command, bool expected)
    {
        if (!OperatingSystem.IsLinux()) return;
        var spec = Spec(CliSelection.ClaudeCli, 10);
        Prepare(spec);
        var script = Path.Combine(spec.StatusGuardDirectory!, "status_guard.py");
        var result = await Run("/usr/bin/python3",
            ["-I", "-B", "-c", "import runpy, sys; print(bool(runpy.run_path(sys.argv[1])['status_tools'](sys.argv[2])))",
                script, command], start => start.Environment["JOB_RESULTS_DIR"] = _root);
        Assert.Equal(0, result.Exit);
        Assert.Equal(expected ? "True\n" : "False\n", result.Out);
        Assert.Empty(result.Error);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Claude_hook_reports_wait_without_rewriting_tool_input_or_consuming_its_timeout()
    {
        if (!OperatingSystem.IsLinux()) return;
        var guard = Prepare(Spec(CliSelection.ClaudeCli, 20));
        var start = new ProcessStartInfo("claude") { ArgumentList = { "-p" } };
        guard.AddHookArguments(start.ArgumentList, CliSelection.ClaudeCli);
        Assert.Equal("--settings", start.ArgumentList[1]);
        using var settings = JsonDocument.Parse(File.ReadAllText(start.ArgumentList[2]));
        var hook = settings.RootElement.GetProperty("hooks").GetProperty("PreToolUse")[0].GetProperty("hooks")[0];
        var args = new[] { "-c", hook.GetProperty("command").GetString()! };
        var input = JsonSerializer.Serialize(new
        {
            hook_event_name = "PreToolUse", tool_name = "Bash", cwd = _root,
            tool_input = new { command = "head -1 ./log", timeout = 100 },
        });

        Assert.Equal(("", "", 0), await Run("/bin/bash", args, stdin: input));
        var repeated = await Run("/bin/bash", args, stdin: input);
        Assert.Empty(repeated.Error);
        Assert.Equal(0, repeated.Exit);
        using var result = JsonDocument.Parse(repeated.Out);
        var output = result.RootElement.GetProperty("hookSpecificOutput");
        Assert.Contains("this status command repeats", output.GetProperty("additionalContext").GetString());
        Assert.False(output.TryGetProperty("updatedInput", out _));
        Assert.Equal(new StatusCommandSummary(2, 1, 1), Read(guard));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Reopening_an_attempt_preserves_the_counters_and_last_execution()
    {
        if (!OperatingSystem.IsLinux()) return;
        var spec = Spec(CliSelection.ClaudeCli, 180);
        Prepare(spec);
        Assert.Equal(("", "", 0), await HookAt(spec, "ls", now: 100));

        var resumed = Prepare(spec);
        Assert.Contains("waited 179 s: this status command repeats",
            (await HookAt(spec, "ls", now: 101, expectedDelay: 179)).Out);
        Assert.Equal(new StatusCommandSummary(2, 1, 1), Read(resumed));
    }

    [Fact]
    public void Explicit_off_and_non_coding_specs_do_not_install_the_hook()
    {
        var spec = Spec(CliSelection.CodexCli, 0);
        Assert.Null(StatusCommandGuard.Prepare(spec, CliSelection.CodexCli, (_, _) => { }));
        Assert.Null(StatusCommandGuard.Prepare(spec with { StatusGuardDirectory = null, StatusCommandIntervalSeconds = 180 },
            CliSelection.CodexCli, (_, _) => { }));
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("gemini")]
    public void Other_providers_keep_their_command_line_and_shell_environment(string cliType)
    {
        var spec = Spec(cliType, 180);
        Assert.Null(StatusCommandGuard.Prepare(spec, cliType, (_, _) => { }));
        Assert.False(Directory.Exists(spec.StatusGuardDirectory));

        var start = new ProcessStartInfo(cliType) { ArgumentList = { "--prompt", "Do the work" } };
        start.Environment["BASH_ENV"] = "/existing/startup.sh";
        new StatusCommandGuard(spec.StatusGuardDirectory!, 180).AddHookArguments(start.ArgumentList, cliType);
        Assert.Equal(["--prompt", "Do the work"], start.ArgumentList);
        Assert.Equal("/existing/startup.sh", start.Environment["BASH_ENV"]);
    }

    [Fact]
    public void Run_summary_roundtrips_and_uses_all_observed_calls_as_the_denominator()
    {
        var summary = new StatusCommandRunSummary("attempt-1", new StatusCommandSummary(20, 4, 5));
        Assert.Equal(summary, StatusCommandRunSummary.FromLogLine(summary.ToLogLine()));
        Assert.Equal(0.25, summary.Commands.RepeatedStatusShare);
        Assert.Null(StatusCommandRunSummary.FromLogLine(
            new StatusCommandRunSummary("attempt-2", new StatusCommandSummary(4, 5, 5)).ToLogLine()));
        Assert.Null(StatusCommandRunSummary.FromLogLine(StatusCommandRunSummary.LogPrefix + "{"));
    }

    private DetachedJobSpec Spec(string cli, int interval) => new(
        cli, [], _root, "", _root, 30, CliType: cli,
        StatusCommandIntervalSeconds: interval, StatusGuardDirectory: Path.Combine(_root, "guard"));

    private static StatusCommandGuard Prepare(DetachedJobSpec spec)
        => Assert.IsType<StatusCommandGuard>(StatusCommandGuard.Prepare(spec, spec.CliType!, (_, _) => { }));

    private static StatusCommandSummary Read(StatusCommandGuard guard)
        => Assert.IsType<StatusCommandSummary>(guard.ReadSummary((_, _) => { }));

    private Task<(string Out, string Error, int Exit)> HookAt(DetachedJobSpec spec, string command,
        int now, int? expectedDelay = null, string? cwd = null)
    {
        var directory = spec.StatusGuardDirectory!;
        return Run("/usr/bin/python3",
            ["-I", "-B", "-c", """
                import runpy
                import sys
                from unittest.mock import patch

                script, database, interval, now, expected_delay = sys.argv[1:]
                sys.argv = [script, "bash-hook", database, interval]
                with patch("time.monotonic", return_value=float(now)), patch("time.sleep") as sleep:
                    runpy.run_path(script, run_name="__main__")
                if expected_delay:
                    sleep.assert_called_once_with(float(expected_delay))
                else:
                    sleep.assert_not_called()
                """,
                Path.Combine(directory, "status_guard.py"), Path.Combine(directory, "calls.sqlite3"),
                spec.StatusCommandIntervalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                now.ToString(System.Globalization.CultureInfo.InvariantCulture),
                expectedDelay?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""],
            stdin: HookInput(command, cwd));
    }

    private Task<(string Out, string Error, int Exit)> Hook(string command, StatusCommandGuard guard,
        Action<ProcessStartInfo>? customize = null)
    {
        var start = new ProcessStartInfo("claude");
        guard.AddHookArguments(start.ArgumentList, CliSelection.ClaudeCli);
        using var settings = JsonDocument.Parse(File.ReadAllText(start.ArgumentList[1]));
        var hook = settings.RootElement.GetProperty("hooks").GetProperty("PreToolUse")[0].GetProperty("hooks")[0];
        return Run("/bin/bash", ["-c", hook.GetProperty("command").GetString()!], customize, HookInput(command));
    }

    private string HookInput(string command, string? cwd = null) => JsonSerializer.Serialize(new
    {
        hook_event_name = "PreToolUse", tool_name = "Bash", cwd = cwd ?? _root,
        tool_input = new { command, timeout = 100 },
    });

    private async Task<(string Out, string Error, int Exit)> Run(string executable, IReadOnlyList<string> args,
        Action<ProcessStartInfo>? customize = null, string? stdin = null, int timeoutSeconds = 45)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = _root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
        };
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment.Remove("BASH_ENV");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        customize?.Invoke(start);
        using var process = Process.Start(start)!;
        if (stdin is not null)
        {
            await process.StandardInput.WriteAsync(stdin);
            process.StandardInput.Close();
        }
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource();
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        return (await stdout, await stderr, process.ExitCode);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
