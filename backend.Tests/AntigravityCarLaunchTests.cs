using System.ComponentModel;
using System.Diagnostics;
using CodingAgentRunner.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class AntigravityCarLaunchTests : IDisposable
{
    private const string AgyPath = "/opt/antigravity/bin/agy";
    private const string ConversationId = "1936e314-4af2-4efb-b588-e1355a32ad16";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "antigravity-car-launch", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Persisted_gemini_type_selects_the_car_agy_descriptor()
    {
        Assert.Equal(CliTypes.Agy, GenericCliExecutionService.CarCliTypeFor(CliTypes.Gemini));
        Assert.Equal(CliTypes.Agy, GenericCliExecutionService.CarCliTypeFor("GEMINI"));
        Assert.Equal(CliTypes.Claude, GenericCliExecutionService.CarCliTypeFor(CliTypes.Claude));
        Assert.Equal(CliTypes.Codex, GenericCliExecutionService.CarCliTypeFor(CliTypes.Codex));
    }

    [Theory]
    [InlineData("gemini", null, "agy")]
    [InlineData("gemini", AgyPath, AgyPath)]
    [InlineData(null, null, "agy")]
    public void Path_resolution_ignores_the_retired_setting_and_startup_warns_once_if_configured(
        string? legacyPath, string? antigravityPath, string expectedPath)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GeminiCli:Path"] = legacyPath,
                ["AntigravityCli:Path"] = antigravityPath,
            })
            .Build();
        var logger = new RecordingLogger();

        CliRegistration.WarnIfLegacyGeminiPathConfigured(configuration, logger);
        var service = GenericCliExecutionService.ForAntigravity(logger, configuration);

        Assert.Equal(expectedPath, service.GetCliPath());
        Assert.Equal(expectedPath, service.GetCliPath());
        if (legacyPath is null)
        {
            Assert.Empty(logger.Warnings);
        }
        else
        {
            var warning = Assert.Single(logger.Warnings);
            Assert.Contains("GeminiCli:Path", warning);
            Assert.Contains("AntigravityCli:Path", warning);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ConversationId)]
    public async Task Card_launch_uses_agy_print_mode(string? sessionId)
    {
        var launch = await CaptureLaunchAsync(
            prompt: "Implement the card.",
            model: "gemini-4-argon",
            sessionName: sessionId,
            resumeSession: sessionId != null);

        var expected = new List<string>
        {
            "-p=", "--input-format", "stream-json", "--output-format", "stream-json",
            "--model", "gemini-4-argon",
        };
        if (sessionId != null) expected.AddRange(["--conversation", sessionId]);
        expected.Add("--dangerously-skip-permissions");

        Assert.Equal(AgyPath, launch.Executable);
        Assert.Equal(expected, launch.Argv);
        Assert.True(launch.RedirectsStdin);
        Assert.Equal("true", launch.DisableAutoUpdate);
    }

    [Fact]
    public async Task Print_mode_captures_the_result_session_before_publishing_it()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = WriteAgyScript($$$"""
            IFS= read -r prompt || exit 11
            [ "$prompt" = '{"event":"user","message":{"content":"Implement the card."}}' ] || exit 12
            if IFS= read -r extra; then exit 13; fi
            printf '%s\n' '{"event":"init","init":{}}'
            printf '%s\n' '{"event":"step_update","step_update":{"step_type":"agent_response","text_delta":"Hello"}}'
            printf '%s\n' '{"event":"result","result":{"conversation_id":"{{{ConversationId}}}","status":"SUCCESS"}}'
            """);
        var service = NewService(path);
        service.CarOptionsCustomizer = options => options with { Spawner = new FixtureSpawner() };
        var finished = new TaskCompletionSource<CliExecution>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? publishedSession = null;
        var output = new List<string>();
        service.OnOutput += (_, line) => output.Add(line.Text);
        service.OnRunEvent += (jobKey, evt) =>
        {
            if (evt is CliRunEvent.SessionStarted)
                publishedSession = service.GetCapturedSessionId(jobKey);
        };
        service.OnFinished += (_, result) => finished.TrySetResult(result);

        var jobKey = $"agy-{Guid.NewGuid():N}";
        var (execution, error) = await service.StartAsync(jobKey, jobKey, "Implement the card.", _root);
        Assert.Null(error);
        Assert.NotNull(execution);
        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(ConversationId, publishedSession);
        Assert.Equal(ConversationId, service.GetCapturedSessionId(jobKey));
        Assert.Contains("Hello", output);
        Assert.Contains("● Result success", output);
    }

    [Theory]
    [InlineData("1.5.30", "1.5.30")]
    [InlineData("Antigravity CLI v1.5.30-rc.2", "1.5.30-rc.2")]
    [InlineData("unknown command: --version", null)]
    public async Task Availability_uses_agy_version_output(string output, string? expectedVersion)
    {
        if (OperatingSystem.IsWindows()) return;
        var path = WriteAgyScript($"""
            [ "$1" = "--version" ] || exit 11
            printf '%s\n' '{output}'
            """);

        var logger = new RecordingLogger();
        var service = NewService(path, logger);
        var availability = service.TestCliPath();
        // A concurrent fork can briefly retain the script's writable descriptor.
        for (var retry = 0; retry < 4 && logger.ExecutableBusy; retry++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50));
            logger.ExecutableBusy = false;
            availability = service.TestCliPath();
        }

        Assert.False(logger.ExecutableBusy, "The agy fixture is still busy after retrying its launch.");
        Assert.Equal((expectedVersion != null, expectedVersion, path), availability);
    }

    [Fact]
    public void Missing_executable_reports_gemini_unavailable()
    {
        var path = Path.Combine(_root, "agy");
        var service = NewService(path);
        var router = new CliRouter([service]);
        var registry = new SessionRegistry(NullLogger<SessionRegistry>.Instance, null!);

        var section = Assert.Single(registry.BuildReport(router).Sections);

        Assert.Equal("gemini", section.CliType);
        Assert.False(section.Available);
        Assert.Null(section.Version);
        Assert.Equal("agy not found", section.Error);
    }

    [Theory]
    [InlineData("/opt/antigravity/bin/agentapi")]
    [InlineData(@"C:\tools\gemini.cmd")]
    public async Task Retired_configured_executable_is_rejected_before_launch(string path)
    {
        var service = NewService(path);
        var spawner = new RecordingSpawner();
        service.CarOptionsCustomizer = options => options with { Spawner = spawner };

        var (execution, error) = await service.StartAsync("retired", "retired", "Go.", _root);

        Assert.Null(execution);
        Assert.Equal("agy not found", error);
        Assert.Null(spawner.Launch);
        Assert.False(service.TestCliPath().Available);
    }

    private GenericCliExecutionService NewService(string path, ILogger? logger = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["AntigravityCli:Path"] = path,
            })
            .Build();
        return GenericCliExecutionService.ForAntigravity(
            logger ?? NullLogger<GenericCliExecutionService>.Instance, configuration);
    }

    private string WriteAgyScript(string script)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "agy");
        File.WriteAllText(path, "#!/bin/sh\n" + script + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private async Task<RecordedLaunch> CaptureLaunchAsync(
        string prompt,
        string model,
        string? sessionName,
        bool resumeSession)
    {
        var workingDirectory = Path.Combine(_root, "worktree");
        Directory.CreateDirectory(workingDirectory);
        var service = NewService(AgyPath);
        var spawner = new RecordingSpawner();
        service.CarOptionsCustomizer = options => options with { Spawner = spawner };

        var jobKey = $"antigravity-car-{Guid.NewGuid():N}";
        var (execution, error) = await service.StartAsync(
            jobId: jobKey,
            jobKey: jobKey,
            prompt: prompt,
            workingDirectory: workingDirectory,
            sessionName: sessionName,
            resumeSession: resumeSession,
            model: model,
            thinkingLevel: null,
            jobFolderPath: Path.Combine(_root, "task"),
            permissionMode: CliPermissionModes.Yolo,
            contextMode: CliContextModes.Shared);

        // The recording spawner refuses the launch after capturing it, so the
        // host reports a start failure instead of running an external CLI.
        Assert.Null(execution);
        Assert.NotNull(error);
        return Assert.IsType<RecordedLaunch>(spawner.Launch);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }

    private sealed record RecordedLaunch(
        string Executable, IReadOnlyList<string> Argv, bool RedirectsStdin, string? DisableAutoUpdate);

    private sealed class FixtureSpawner : ICliProcessSpawner
    {
        public CliSpawn Spawn(ProcessStartInfo startInfo)
        {
            var process = Process.Start(startInfo)!;
            return new CliSpawn(process, process.StandardInput.BaseStream, process.StandardOutput, process.StandardError);
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        private const int TextFileBusy = 26;

        public List<string> Warnings { get; } = [];
        public bool ExecutableBusy { get; set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel is LogLevel.Warning or LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
            if (logLevel == LogLevel.Debug && exception is Win32Exception { NativeErrorCode: TextFileBusy })
                ExecutableBusy = true;
        }
    }

    private sealed class RecordingSpawner : ICliProcessSpawner
    {
        public RecordedLaunch? Launch { get; private set; }

        public CliSpawn Spawn(ProcessStartInfo startInfo)
        {
            var executable = startInfo.FileName;
            var argv = startInfo.ArgumentList.ToList();
            // Linux hosts wrap every CLI in `setsid --wait <cli> ...` so the
            // run owns its process group; record the CLI launch underneath.
            if (Path.GetFileName(executable) == "setsid" && argv.Count >= 2 && argv[0] == "--wait")
            {
                executable = argv[1];
                argv = argv.Skip(2).ToList();
            }
            Launch = new RecordedLaunch(
                executable, argv, startInfo.RedirectStandardInput, startInfo.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"]);
            throw new InvalidOperationException("launch recorded; no external CLI in argv tests");
        }
    }
}
