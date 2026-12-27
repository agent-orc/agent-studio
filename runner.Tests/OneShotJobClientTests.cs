using AgentStudio.CliHosting;
using System.Net;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class OneShotJobClientTests
{
    [Theory]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("high")]
    [InlineData("xhigh")]
    [InlineData("max")]
    [Trait("Category", "MachineBound")]
    public async Task Fable52OneShot_PassesExplicitEffortToClaude(string level)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(), "fable-oneshot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var binary = CarStubCli.Write(directory, "cat >/dev/null\nprintf '%s' \"$CLAUDE_CODE_EFFORT_LEVEL\"");
            using var http = new HttpClient(new SequenceHandler(EmptyClaim)) { BaseAddress = new Uri("http://task-server/") };
            using var client = new TaskServerClient(http, "runner-a", runnerInstanceId: "instance-a");
            var admission = new OneShotJobAdmission(new RunnerOptions
            {
                ServerUrl = "http://localhost/", RunnerId = "test-runner", RunnerName = "test-runner",
                Hostname = "localhost", BackendName = "test", WorkDir = directory,
                BaseBranch = "develop", ClaudeCliBin = binary,
            }, client, _ => { });
            var request = new OneShotJobRequest("claude", "claude-fable-5-2", "hello", level, 10, 65_536);
            var result = await admission.RunBoundedTurnAsync(request, directory, default);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(level, result.StdOut);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task BoundedClaudeTurnPassesInferenceLimitAndRetainsTruncatedUsage()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(), "bounded-claude-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var binary = CarStubCli.Write(directory, """
                cat >/dev/null
                [ "$CLAUDE_CODE_MAX_OUTPUT_TOKENS" = 512 ] || exit 2
                case " $* " in *" --max-turns 1 "*) ;; *) exit 3 ;; esac
                printf '%s\n' '{"type":"result","result":"partial","stop_reason":"max_tokens","usage":{"output_tokens":512,"output_tokens_details":{"thinking_tokens":400}}}'
                """);
            var admission = new OneShotJobAdmission(new RunnerOptions
            {
                ServerUrl = "http://localhost/", RunnerId = "test-runner", RunnerName = "test-runner",
                Hostname = "localhost", BackendName = "test", WorkDir = directory,
                BaseBranch = "develop", ClaudeCliBin = binary,
            }, null!, _ => { });
            var request = new OneShotJobRequest("claude", "claude-haiku-4-5", "hello", "low", 10, 65_536,
                ClaudeMaxOutputTokens: 512);

            var process = await admission.RunBoundedTurnAsync(request, directory, CancellationToken.None);
            var parsed = RemoteProjectChatRunner.ParseClaude(process, request.Model, boundedOutput: true);

            Assert.Equal(0, process.ExitCode);
            Assert.False(parsed.Success);
            Assert.Equal(OneShotJobErrors.OutputTokenLimit, parsed.ErrorMessage);
            Assert.Equal(512, parsed.TokenUsage?.OutputTokens);
            Assert.Equal(400, parsed.TokenUsage?.ReasoningTokens);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Response_frames_survive_failed_turn_and_outbox_replays_until_commit()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("one-shot-outbox-");
        try
        {
            var binary = CarStubCli.Write(directory.FullName, """
                cat >/dev/null
                printf '%s\n' '{"type":"assistant","message":{"id":"msg_fixtureA","model":"claude-sonnet-4-5","usage":{"input_tokens":10,"output_tokens":2,"cache_read_input_tokens":0,"cache_creation_input_tokens":0,"service_tier":"standard"}}}'
                printf '%s\n' '{"type":"assistant","message":{"id":"msg_fixtureA","model":"claude-sonnet-4-5","usage":{"input_tokens":10,"output_tokens":5,"cache_read_input_tokens":0,"cache_creation_input_tokens":0,"service_tier":"standard"}}}'
                printf '%s\n' '{"type":"assistant","message":{"id":"msg_fixtureB","model":"claude-sonnet-4-5","usage":{"input_tokens":3,"output_tokens":4}}}'
                exit 1
                """);
            var capture = new ModelUsageCapture("claude");
            var admission = new OneShotJobAdmission(PollOptions(binary), null!, _ => { });
            var request = new OneShotJobRequest("claude", "claude-sonnet-4-5", "hello", "low", 10, 4096);
            var checkpoints = new List<int>();
            var result = await admission.RunBoundedTurnAsync(request, directory.FullName, default,
                observeStdout: line =>
                {
                    if (capture.ReadLine(line)) checkpoints.Add(capture.Snapshot().Responses.Count);
                });
            Assert.Equal(new[] { 1, 1, 2 }, checkpoints);
            Assert.Equal(1, result.ExitCode);
            var (turn, responses) = capture.Snapshot();
            Assert.Null(turn);
            Assert.Equal(2, responses.Count);
            Assert.Equal(5, responses[0].Output);
            Assert.Equal("standard", responses[0].ServiceTier);
            Assert.Null(responses[1].CachedInput);

            var sends = 0;
            using var http = new HttpClient(new SequenceHandler(() => ++sends == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"disposition":"replayed"}""", Encoding.UTF8, "application/json"),
                }, "/api/v1/one-shot-jobs/usage")) { BaseAddress = new Uri("http://task-server/") };
            using var client = new TaskServerClient(http, "runner-a", runnerInstanceId: "instance-b");
            var delivery = new OneShotLedgerDelivery("runner-a", "instance-a", "osj_" + Guid.NewGuid().ToString("N"),
                Guid.NewGuid().ToString("N"), new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                "failed", true, null, responses);
            var outbox = new OneShotUsageOutbox(directory.FullName, "runner-a", _ => { });
            outbox.Save(delivery);
            await Assert.ThrowsAsync<TaskServerException>(() => outbox.FlushAsync(client, default));

            var reopened = new OneShotUsageOutbox(directory.FullName, "runner-a", _ => { });
            await reopened.FlushAsync(client, default);
            await reopened.FlushAsync(client, default);
            Assert.Equal(2, sends);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static RunnerOptions PollOptions(string? claude = null) => new()
    {
        ServerUrl = "http://task-server/", RunnerId = "runner-a", RunnerName = "runner-a",
        Hostname = "localhost", BackendName = "test", WorkDir = Path.GetTempPath(),
        BaseBranch = "develop", ClaudeCliBin = claude ?? "claude",
    };

    private static HttpResponseMessage EmptyClaim() => new(HttpStatusCode.OK)
    { Content = new StringContent("null", Encoding.UTF8, "application/json") };

    [Theory]
    [InlineData("combined")]
    [InlineData("task-server")]
    public async Task Idle_claim_from_either_route_is_null_and_silent(string route)
    {
        using var http = new HttpClient(new SequenceHandler(() => new HttpResponseMessage(HttpStatusCode.NoContent)))
        { BaseAddress = new Uri($"http://{route}/") };
        using var client = new TaskServerClient(http, "runner-a", runnerInstanceId: "instance-a");
        Assert.Null(await client.ClaimOneShotJobAsync("runner-a", default));

        using var stop = new CancellationTokenSource();
        var logs = new List<string>();
        var polls = 0;
        var admission = new OneShotJobAdmission(PollOptions(), client, logs.Add, (interval, _) =>
        {
            Assert.Equal(TimeSpan.FromSeconds(3), interval);
            if (++polls == 3) stop.Cancel();
            return Task.CompletedTask;
        });
        await admission.PollAsync(stop.Token);
        Assert.Empty(logs);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad-json")]
    public async Task Malformed_claim_body_raises_and_is_logged_once_with_route_backoff(string body)
    {
        using var http = new HttpClient(new SequenceHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") }))
        { BaseAddress = new Uri("http://task-server/") };
        using var client = new TaskServerClient(http, "runner-a", runnerInstanceId: "instance-a");
        await Assert.ThrowsAsync<JsonException>(() => client.ClaimOneShotJobAsync("runner-a", default));

        using var stop = new CancellationTokenSource();
        var logs = new List<string>();
        var delays = new List<TimeSpan>();
        var route = new OneShotClaimRouteObservation();
        var admission = new OneShotJobAdmission(PollOptions(), client, logs.Add, (interval, _) =>
        {
            delays.Add(interval);
            if (delays.Count == 2) stop.Cancel();
            return Task.CompletedTask;
        }, route);
        await admission.PollAsync(stop.Token);

        Assert.Equal([TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5)], delays);
        Assert.Single(logs);
        Assert.Contains("condition=malformed-claim-response backoff=300s", logs[0]);
        Assert.Equal(200, route.Current?.StatusCode);
    }

    [Fact]
    public async Task Missing_claim_route_logs_once_and_retries_after_five_minutes()
    {
        var attempts = 0;
        using var http = new HttpClient(new SequenceHandler(() =>
            ++attempts < 3 ? new HttpResponseMessage(HttpStatusCode.NotFound) : EmptyClaim()))
        { BaseAddress = new Uri("http://task-server/") };
        using var client = new TaskServerClient(http, "runner-a", runnerInstanceId: "instance-a");
        using var stop = new CancellationTokenSource();
        var delays = new List<TimeSpan>();
        var logs = new List<string>();
        var admission = new OneShotJobAdmission(PollOptions(),
            client, logs.Add, (interval, _) =>
            {
                delays.Add(interval);
                if (delays.Count == 3) stop.Cancel();
                return Task.CompletedTask;
            });

        await admission.PollAsync(stop.Token);

        Assert.Equal(3, attempts);
        Assert.Equal([TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(3)], delays);
        Assert.Single(logs, line => line.StartsWith("one-shot-job-poll-failed", StringComparison.Ordinal));
        Assert.Single(logs, line => line == "one-shot-job-poll-restored");
    }

    [Fact]
    public async Task Missing_claim_route_is_recorded_with_first_and_last_seen_and_backoff()
    {
        // clock-independent: the poll reads this injected clock, never the wall clock.
        var start = new DateTime(2026, 11, 10, 6, 0, 0, DateTimeKind.Utc);
        var now = start;
        var route = new OneShotClaimRouteObservation();
        using var http = new HttpClient(new SequenceHandler(() => new HttpResponseMessage(HttpStatusCode.NotFound)))
        { BaseAddress = new Uri("http://task-server/") };
        using var client = new TaskServerClient(http, "runner-a", runnerInstanceId: "instance-a");
        using var stop = new CancellationTokenSource();
        var seen = new List<OneShotClaimRouteConditionDto?>();
        var admission = new OneShotJobAdmission(PollOptions(), client, _ => { }, (interval, _) =>
        {
            seen.Add(route.Current);
            now += interval;
            if (seen.Count == 2) stop.Cancel();
            return Task.CompletedTask;
        }, route, () => now);

        await admission.PollAsync(stop.Token);

        var condition = Assert.IsType<OneShotClaimRouteConditionDto>(route.Current);
        Assert.Equal(OneShotClaimRouteObservation.ClaimRouteMissing, condition.Condition);
        Assert.Equal(404, condition.StatusCode);
        Assert.Equal(300, condition.BackoffSeconds);
        Assert.Equal(start, condition.FirstSeenAt);
        Assert.Equal(start.AddMinutes(5), condition.LastSeenAt);
        Assert.Equal(start, seen[0]!.LastSeenAt);
    }

    [Fact]
    public async Task Recorded_condition_clears_when_the_claim_route_answers_again()
    {
        var attempts = 0;
        var route = new OneShotClaimRouteObservation();
        using var http = new HttpClient(new SequenceHandler(() =>
            ++attempts == 1 ? new HttpResponseMessage(HttpStatusCode.NotFound) : EmptyClaim()))
        { BaseAddress = new Uri("http://task-server/") };
        using var client = new TaskServerClient(http, "runner-a", runnerInstanceId: "instance-a");
        using var stop = new CancellationTokenSource();
        var seen = new List<OneShotClaimRouteConditionDto?>();
        var admission = new OneShotJobAdmission(PollOptions(), client, _ => { }, (_, _) =>
        {
            seen.Add(route.Current);
            if (seen.Count == 2) stop.Cancel();
            return Task.CompletedTask;
        }, route);

        await admission.PollAsync(stop.Token);

        Assert.NotNull(seen[0]);
        Assert.Null(seen[1]);
        Assert.Null(route.Current);
    }

    [Fact]
    public void Standalone_task_server_refusal_is_its_own_condition_and_other_failures_are_none()
    {
        Assert.Equal(OneShotClaimRouteObservation.StandaloneTaskServerRequired, OneShotClaimRouteObservation.Classify(
            new TaskServerException(409, "Networked one-shot execution requires the standalone Task Server.")));
        Assert.Equal(OneShotClaimRouteObservation.ClaimRouteMissing,
            OneShotClaimRouteObservation.Classify(new TaskServerException(404, "not found")));
        Assert.Null(OneShotClaimRouteObservation.Classify(new TaskServerException(401, "client-unknown")));
        Assert.Null(OneShotClaimRouteObservation.Classify(new HttpRequestException("refused")));
    }

    [Fact]
    public void Recorded_condition_travels_with_the_host_telemetry_report()
    {
        // clock-independent: these fixed instants are only serialized and compared to themselves.
        var at = new DateTime(2026, 11, 10, 6, 0, 0, DateTimeKind.Utc);
        var route = new OneShotClaimRouteObservation();
        Assert.True(route.Observe(OneShotClaimRouteObservation.ClaimRouteMissing, 404, "not found",
            TimeSpan.FromMinutes(5), at));
        Assert.False(route.Observe(OneShotClaimRouteObservation.ClaimRouteMissing, 404, "not found",
            TimeSpan.FromMinutes(5), at.AddMinutes(5)));
        var sample = new HostTelemetrySample(at, 10, 0.5, null, null, null, null, null, null, null, null, 4, 0);

        var json = JsonSerializer.Serialize(RunnerCapabilityProbe.Telemetry(sample, oneShotClaimRoute: route.Current));
        var read = JsonSerializer.Deserialize<HostTelemetrySnapshotDto>(json);

        Assert.Equal(new OneShotClaimRouteConditionDto(OneShotClaimRouteObservation.ClaimRouteMissing,
            at, at.AddMinutes(5), 300, 404, "not found"), read?.OneShotClaimRoute);
        Assert.True(route.Clear());
        Assert.Null(RunnerCapabilityProbe.Telemetry(sample, oneShotClaimRoute: route.Current)?.OneShotClaimRoute);
    }

    [Fact]
    public async Task Provider_turn_does_not_inherit_runner_edge_credentials()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string variable = "CONNECTOR_AGT3505_TEST";
        var previous = Environment.GetEnvironmentVariable(variable);
        var directory = Path.Combine(Path.GetTempPath(), "one-shot-env-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Environment.SetEnvironmentVariable(variable, "runtime-test-" + Guid.NewGuid().ToString("N"));
            var cli = Path.Combine(directory, "fake-cli.sh");
            await File.WriteAllTextAsync(cli,
                "#!/bin/sh\ncat >/dev/null\nif [ -n \"$CONNECTOR_AGT3505_TEST\" ]; then echo leaked; else echo clean; fi\n");
            File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var runner = new OneShotJobAdmission(new RunnerOptions
            {
                ServerUrl = "http://localhost/", RunnerId = "test-runner", RunnerName = "test-runner",
                Hostname = "localhost", BackendName = "test", WorkDir = directory,
                BaseBranch = "develop", CodexCliBin = cli,
            }, null!, _ => { });
            var request = new OneShotJobRequest("codex", "test-model", "describe", null, 10, 65_536);

            var result = await runner.RunBoundedTurnAsync(request, directory, CancellationToken.None);

            Assert.Equal("clean", result.StdOut.Trim());
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Non_image_turn_stops_when_raw_output_exceeds_the_cap()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Path.Combine(Path.GetTempPath(), "one-shot-text-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var cli = Path.Combine(directory, "fake-cli.sh");
            await File.WriteAllTextAsync(cli, "#!/bin/sh\ncat ./payload\nsleep 20\n");
            File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await File.WriteAllTextAsync(Path.Combine(directory, "payload"), new string('x', 12_000));
            var runner = new OneShotJobAdmission(new RunnerOptions
            {
                ServerUrl = "http://localhost/", RunnerId = "test-runner", RunnerName = "test-runner",
                Hostname = "localhost", BackendName = "test", WorkDir = directory,
                BaseBranch = "develop", CodexCliBin = cli,
            }, null!, _ => { });
            var request = new OneShotJobRequest("codex", "test-model", "describe", null,
                20, 1_024);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var elapsed = Stopwatch.StartNew();

            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                runner.RunBoundedTurnAsync(request, directory, deadline.Token));

            Assert.Contains("byte cap", error.Message);
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(8), $"Exceeded cap after {elapsed}.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Large_input_does_not_block_detection_of_oversize_output()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Path.Combine(Path.GetTempPath(), "one-shot-large-input-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var cli = Path.Combine(directory, "fake-cli.sh");
            await File.WriteAllTextAsync(cli, "#!/bin/sh\ncat ./payload\nsleep 20\n");
            File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await File.WriteAllTextAsync(Path.Combine(directory, "payload"), new string('x', 12_000));
            var runner = new OneShotJobAdmission(new RunnerOptions
            {
                ServerUrl = "http://localhost/", RunnerId = "test-runner", RunnerName = "test-runner",
                Hostname = "localhost", BackendName = "test", WorkDir = directory,
                BaseBranch = "develop", CodexCliBin = cli,
            }, null!, _ => { });
            var request = new OneShotJobRequest("codex", "test-model", new string('p', 220_000), null,
                20, 1_024);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var elapsed = Stopwatch.StartNew();

            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                runner.RunBoundedTurnAsync(request, directory, deadline.Token));

            Assert.Contains("byte cap", error.Message);
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5), $"Exceeded cap after {elapsed.Elapsed}.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void Text_turn_counts_utf8_bytes_newlines_and_both_streams()
    {
        var newlineBytes = Encoding.UTF8.GetByteCount(Environment.NewLine);
        var multibyte = new BoundedTurnOutput(4 + newlineBytes * 2 - 1);
        Assert.True(multibyte.TryAppend("stdout", "é"));
        Assert.False(multibyte.TryAppend("stdout", "é"));
        Assert.Equal("é" + Environment.NewLine, multibyte.Stdout);

        var output = new BoundedTurnOutput(4 + newlineBytes * 2);

        Assert.True(output.TryAppend("stdout", "éé"));
        Assert.False(output.TryAppend("stderr", "x"));
        Assert.True(output.Exceeded);
        Assert.Equal("éé" + Environment.NewLine, output.Stdout);
        Assert.Empty(output.Stderr);

        var combined = new BoundedTurnOutput(2 + newlineBytes * 2);
        Assert.True(combined.TryAppend("stdout", "a"));
        Assert.True(combined.TryAppend("stderr", "b"));
        Assert.False(combined.TryAppend("stdout", ""));
        Assert.Equal("a" + Environment.NewLine, combined.Stdout);
        Assert.Equal("b" + Environment.NewLine, combined.Stderr);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Image_turn_rejects_oversize_output_before_the_deadline()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Path.Combine(Path.GetTempPath(), "one-shot-image-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var cli = Path.Combine(directory, "fake-cli.sh");
            await File.WriteAllTextAsync(cli, "#!/bin/sh\ncat ./payload\nsleep 20\n");
            File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await File.WriteAllTextAsync(Path.Combine(directory, "payload"), new string('x', 270_000));
            var runner = new OneShotJobAdmission(new RunnerOptions
            {
                ServerUrl = "http://localhost/", RunnerId = "test-runner", RunnerName = "test-runner",
                Hostname = "localhost", BackendName = "test", WorkDir = directory,
                BaseBranch = "develop", CodexCliBin = cli,
            }, null!, _ => { });
            var request = new OneShotJobRequest("codex", "test-model", "describe", null,
                20, 65_536, [new(Convert.ToBase64String(new byte[] { 1, 2, 3 }), "image/png")]);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var elapsed = Stopwatch.StartNew();

            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                runner.RunBoundedTurnAsync(request, directory, deadline.Token));

            Assert.Contains("byte cap", error.Message);
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5), $"Exceeded cap after {elapsed.Elapsed}.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Text_turn_rejects_raw_output_even_when_it_has_no_reply()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Path.Combine(Path.GetTempPath(), "one-shot-text-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var cli = Path.Combine(directory, "fake-cli.sh");
            await File.WriteAllTextAsync(cli, "#!/bin/sh\ncat ./payload\nsleep 20\n");
            File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await File.WriteAllTextAsync(Path.Combine(directory, "payload"), new string('x', 1000));
            var runner = new OneShotJobAdmission(new RunnerOptions
            {
                ServerUrl = "http://localhost/", RunnerId = "test-runner", RunnerName = "test-runner",
                Hostname = "localhost", BackendName = "test", WorkDir = directory,
                BaseBranch = "develop", CodexCliBin = cli,
            }, null!, _ => { });
            // The child emits over-cap output without reading stdin. The prompt
            // fills the input pipe unless output is drained concurrently.
            var request = new OneShotJobRequest("codex", "test-model", new string('p', 200_000), null, 20, 100);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var elapsed = Stopwatch.StartNew();

            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                runner.RunBoundedTurnAsync(request, directory, deadline.Token));

            Assert.Contains("raw output exceeds the byte cap", error.Message);
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5), $"Exceeded cap after {elapsed}.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Runner_claims_a_bounded_job_and_completes_with_its_claim_token()
    {
        var handler = new Handler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server/") };
        using var client = new TaskServerClient(http, "runner-a", usesDurableTaskServer: true,
            runnerInstanceId: "instance-a");

        var work = await client.ClaimOneShotJobAsync("runner-a", default);
        Assert.NotNull(work);
        Assert.Equal("hello", work.Request.Prompt);
        Assert.Contains("instance-a", handler.ClaimBody);
        Assert.True(await client.CompleteOneShotJobAsync(new OneShotJobCompletion(
            "runner-a", "instance-a", work.JobId, work.ClaimToken, true, "done", null,
            new(1, 2, 0, 0, "gpt-6-sol")), default));
        Assert.Contains("claim-1", handler.CompletionBody);
        Assert.Contains("instance-a", handler.CompletionBody);
    }

    [Theory]
    [InlineData("codex", ProviderProcessAdmission.CodexBusy, 1)]
    [InlineData("claude", ProviderProcessAdmission.ClaudeBusy, ProviderProcessAdmission.ClaudeHeavyLimit)]
    public async Task Heavy_claim_waits_past_run_timeout_then_completes(string cli, string reason, int slots)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("one-shot-capacity-");
        var pool = ProviderProcessAdmission.ForHost(directory.FullName);
        var held = new List<ProviderProcessLease>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            Directory.CreateDirectory(pool.EntryOne);
            File.WriteAllText(Path.Combine(pool.EntryOne, "auth.json"), "{}");
            for (var index = 0; index < slots; index++)
                held.Add(await pool.AcquireAsync(cli, true, null, stop.Token));
            var binary = CarStubCli.Write(directory.FullName, cli == "codex"
                ? """
                  cat >/dev/null
                  printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"I will answer now."}}'
                  printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"ok"}}'
                  """
                : """
                  cat >/dev/null
                  printf '%s\n' '{"type":"result","result":"ok"}'
                  """);
            var work = new OneShotJobWork(Guid.NewGuid().ToString("N"), "claim-1",
                new(cli, "test-model", "hello", null, 2, 4096, Heavy: true));
            var handler = new CapacityHandler(work, held[0], stop);
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server/") };
            using var client = new TaskServerClient(http, "runner-a", runnerInstanceId: "instance-a");
            var logs = new List<string>();
            var admission = new OneShotJobAdmission(new RunnerOptions
            {
                ServerUrl = "http://task-server/", RunnerId = "runner-a", RunnerName = "runner-a",
                Hostname = "localhost", BackendName = "test", WorkDir = directory.FullName,
                BaseBranch = "develop", CodexCliBin = binary, ClaudeCliBin = binary, StateDir = directory.FullName,
            }, client, logs.Add, processAdmission: pool);

            await admission.PollAsync(stop.Token);

            Assert.Equal(new string?[] { reason, reason, null }, handler.Reasons);
            Assert.Contains(logs, line => line.Contains(reason));
            Assert.True(handler.Completion?.Success, handler.Completion?.Error);
            Assert.Equal("ok", handler.Completion?.Text);
        }
        finally
        {
            foreach (var lease in held) lease.Dispose();
            directory.Delete(recursive: true);
        }
    }

    private sealed class CapacityHandler(OneShotJobWork work, ProviderProcessLease held,
        CancellationTokenSource stop) : HttpMessageHandler
    {
        public List<string?> Reasons { get; } = [];
        public OneShotJobCompletion? Completion { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            string response;
            switch (path)
            {
                case "/api/v1/one-shot-jobs/claim":
                    response = JsonSerializer.Serialize(work, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    break;
                case "/api/v1/one-shot-jobs/capacity":
                    var update = JsonSerializer.Deserialize<OneShotJobCapacityUpdate>(
                        await request.Content!.ReadAsStringAsync(ct), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                    Assert.Equal(work.ClaimToken, update.ClaimToken);
                    Reasons.Add(update.Reason);
                    if (Reasons.Count == 2 && update.Reason is not null)
                        held.Dispose();
                    response = "true";
                    break;
                case "/api/v1/one-shot-jobs/complete":
                    Completion = JsonSerializer.Deserialize<OneShotJobCompletion>(
                        await request.Content!.ReadAsStringAsync(ct), new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    stop.Cancel();
                    response = "true";
                    break;
                default:
                    throw new InvalidOperationException(path);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        public string ClaimBody { get; private set; } = string.Empty;
        public string CompletionBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath;
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            string result;
            if (path == "/api/v1/one-shot-jobs/claim")
            {
                ClaimBody = body;
                result = """{"jobId":"job-1","claimToken":"claim-1","request":{"cli":"codex","model":"gpt-6-sol","prompt":"hello","thinkingLevel":"medium","timeoutSeconds":30,"maxOutputBytes":100}}""";
            }
            else
            {
                Assert.Equal("/api/v1/one-shot-jobs/complete", path);
                CompletionBody = body;
                result = "true";
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(result, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class SequenceHandler(Func<HttpResponseMessage> next,
        string path = "/api/v1/one-shot-jobs/claim") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Assert.Equal(path, request.RequestUri?.AbsolutePath);
            return Task.FromResult(next());
        }
    }
}
