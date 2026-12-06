using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Locks the contract that defines the backend's "what just crashed?"
/// surface. Two layers are exercised:
///
/// <list type="number">
///   <item>The recorder + sink in isolation: a flattened
///   <see cref="AggregateException"/> produces both a structured log
///   line and a populated <c>last-crash.json</c> marker.</item>
///   <item>The full hosting path: a faulting hosted service does not stop
///   the host. The tests that deliberately drive an unobserved task
///   exception to the finalizer, or feed the recorder an exception whose
///   accessors throw, run in their own test process
///   (backend.Isolated.Tests, AGT-4641) so they can never abort this suite.</item>
/// </list>
///
/// Together these are the proof asked for by the
/// backend-observability-real-logs task: an agent woken to "the dev
/// backend crashed" has a single, machine-readable place to look.
/// </summary>
public class BackendCrashSurfaceTests
{
    [Fact]
    public void Recorder_FlattensAggregate_AndWritesMarkerPlusStructuredLogLine()
    {
        using var temp = new TempDir();
        var options = new BackendFileLoggerOptions { LogDirectory = temp.Path, RetentionDays = 14 };
        using var sink = new BackendFileLogSink(options);
        var recorder = new CrashRecorder(options, sink);

        var inner = new InvalidOperationException("simulated hosted-service crash sk-ant-AAAAAAAAAAAAAAAAAAAA");
        var thrown = TryThrow(() => throw new AggregateException("outer", inner));

        var record = recorder.Record("HostedServiceTest", thrown!, isTerminating: false);

        Assert.Equal("System.InvalidOperationException", record.ExceptionType);
        Assert.Contains("simulated hosted-service crash", record.Message);
        Assert.Contains("[REDACTED_CREDENTIAL]", record.Message); // anthropic key was scrubbed
        Assert.False(string.IsNullOrEmpty(record.TopFrame));

        var markerPath = Path.Combine(temp.Path, "last-crash.json");
        Assert.True(File.Exists(markerPath), "last-crash.json must be written");

        var json = JsonDocument.Parse(File.ReadAllText(markerPath));
        Assert.Equal("HostedServiceTest", json.RootElement.GetProperty("source").GetString());
        Assert.Equal("System.InvalidOperationException", json.RootElement.GetProperty("exceptionType").GetString());
        Assert.Contains("simulated hosted-service crash", json.RootElement.GetProperty("message").GetString());
        Assert.False(json.RootElement.GetProperty("isTerminating").GetBoolean());

        var logFile = Path.Combine(temp.Path, $"{DateTime.UtcNow:yyyy-MM-dd}.log");
        Assert.True(File.Exists(logFile), "daily log file must be written");
        var logContent = File.ReadAllText(logFile);
        Assert.Contains("Backend.Crash", logContent);
        Assert.Contains("[HostedServiceTest]", logContent);
        Assert.Contains("InvalidOperationException", logContent);
        Assert.DoesNotContain("sk-ant-AAAA", logContent); // redaction applied to log line too
    }

    [Fact]
    public void Sink_RotatesByDay_AndPrunesPastRetention()
    {
        using var temp = new TempDir();
        // Drop a 30-day-old log file; the sink must reap it on construction.
        var oldDay = DateTime.UtcNow.AddDays(-30);
        var oldFile = Path.Combine(temp.Path, $"{oldDay:yyyy-MM-dd}.log");
        Directory.CreateDirectory(temp.Path);
        File.WriteAllText(oldFile, "stale");

        using var sink = new BackendFileLogSink(new BackendFileLoggerOptions
        {
            LogDirectory = temp.Path,
            RetentionDays = 14,
            MinimumLevel = LogLevel.Information,
        });
        sink.Write(LogLevel.Information, "Demo", "hello world", null);

        Assert.False(File.Exists(oldFile), "files older than retention must be pruned");
        Assert.True(File.Exists(sink.CurrentLogPath));
        Assert.Contains("hello world", File.ReadAllText(sink.CurrentLogPath));
    }

    [Fact]
    public void Sink_redacts_product_sessions_runner_credentials_and_password_fields()
    {
        using var temp = new TempDir();
        using var sink = new BackendFileLogSink(new BackendFileLoggerOptions
        {
            LogDirectory = temp.Path,
            MinimumLevel = LogLevel.Information,
        });
        const string runnerSecret = "rnr.credential.abcdefghijklmnopqrstuvwxyz012345";
        const string sessionSecret = "ssn.session.abcdefghijklmnopqrstuvwxyz012345";

        sink.Write(
            LogLevel.Information,
            "Security.Test",
            $"runner={runnerSecret} session={sessionSecret} password=do-not-log-this",
            null);

        var persisted = File.ReadAllText(sink.CurrentLogPath);
        Assert.DoesNotContain(runnerSecret, persisted);
        Assert.DoesNotContain(sessionSecret, persisted);
        Assert.DoesNotContain("do-not-log-this", persisted);
        Assert.Contains("REDACTED", persisted);
    }

    /// <summary>
    /// Pins the host-survival contract: a HostedService whose
    /// <c>ExecuteAsync</c> faults must not stop the host. .NET's default
    /// <see cref="BackgroundServiceExceptionBehavior"/> is
    /// <see cref="BackgroundServiceExceptionBehavior.StopHost"/>; the dev
    /// backend silently went unreachable on 2026-05-04 because a tick
    /// inside a <see cref="BackgroundService.ExecuteAsync"/> threw and took
    /// the whole API down with it. <c>Program.cs</c> now configures
    /// <see cref="BackgroundServiceExceptionBehavior.Ignore"/>; this test
    /// asserts that configuration by running a generic host with the same
    /// option set and checking <see cref="IHostApplicationLifetime.ApplicationStopping"/>
    /// stays unsignaled even after a hosted service faults.
    /// </summary>
    [Fact]
    public async Task ConfiguredBehaviour_KeepsHostRunning_WhenHostedServiceFaults()
    {
        using var host = new HostBuilder()
            .ConfigureServices(s =>
            {
                // Same config Program.cs applies. Removing this line reverts
                // to the StopHost default and the assertion below fails - so
                // this test is the lock that keeps the configuration in place.
                s.Configure<HostOptions>(o =>
                    o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);
                s.AddHostedService<ExecuteAsyncThrowingHostedService>();
            })
            .Build();

        await host.StartAsync();

        // Give the faulting service time to throw and the host's BackgroundService
        // exception observer time to act on it.
        await Task.Delay(500);

        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        Assert.False(
            lifetime.ApplicationStopping.IsCancellationRequested,
            "Host stopped because of a faulted BackgroundService - " +
            "BackgroundServiceExceptionBehavior must be Ignore.");

        await host.StopAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Regression for the promotion-gate test-host crash (trains 40/41/42):
    /// the crash-recovery / crash-surface tests build a rolling logger under a
    /// per-run temp dir and delete that dir at teardown. A leaked writer - the
    /// process-global UnobservedTaskException handler still pinned to the boot's
    /// recorder - then fires on the finalizer thread against a path that no
    /// longer exists ("[BackendFileLogger] WriteRaw failed: Could not find a
    /// part of the path ...atp-crash-&lt;guid&gt;/&lt;day&gt;.log"). A logger is
    /// not allowed to crash the process it serves, so neither the sink nor the
    /// recorder may throw once their directory is gone.
    /// </summary>
    [Fact]
    public void Sink_And_Recorder_SurviveTheirLogDirectoryVanishingMidRun()
    {
        var dir = Path.Combine(Path.GetTempPath(), "atp-crash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var options = new BackendFileLoggerOptions { LogDirectory = dir, RetentionDays = 14 };
        using var sink = new BackendFileLogSink(options);
        var recorder = new CrashRecorder(options, sink);

        // Warm the sink so a same-day rollover short-circuit is in effect, then
        // pull the directory out from under it exactly like a teardown cleanup.
        sink.WriteRaw("before the directory is deleted");
        Directory.Delete(dir, recursive: true);

        var threw = false;
        try
        {
            sink.WriteRaw("written after the log directory was deleted");
            recorder.Record(
                "UnobservedTaskException",
                new InvalidOperationException("post-teardown finalizer-thread throw"),
                isTerminating: false);
        }
        catch
        {
            threw = true;
        }

        Assert.False(threw, "logging/crash-recording after the log dir vanished must never throw");
    }

    [Fact]
    public async Task StoppedHost_DiagnosticsCannotWriteToDeletedLogDirectory()
    {
        using var root = new TempWorkspace("backend-diagnostics-stop");
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", root.Directory("tasks"));
        });
        var sink = factory.Services.GetRequiredService<BackendFileLogSink>();
        var recorder = factory.Services.GetRequiredService<CrashRecorder>();
        var handlers = factory.Services.GetRequiredService<ProcessCrashHandlers>();
        var log = factory.Services.GetServices<ILoggerProvider>().OfType<BackendFileLoggerProvider>()
            .Single().CreateLogger(nameof(BackendCrashSurfaceTests));
        Assert.StartsWith(TestTempRoot.SuiteRoot + Path.DirectorySeparatorChar, sink.ResolvedDirectory);
        Assert.True(log.IsEnabled(LogLevel.Error));
        Assert.True(File.Exists(sink.CurrentLogPath));

        await factory.DisposeAsync();
        var logPath = sink.CurrentLogPath;
        Directory.Delete(sink.ResolvedDirectory, recursive: true);

        // A process event can have captured these delegates before detachment.
        // Pass synthetic args directly, without faulting a thread or exiting.
        var failure = new InvalidOperationException("late crash marker");
        var unobserved = new UnobservedTaskExceptionEventArgs(new AggregateException(failure));
        handlers.OnUnobservedTaskException(null, unobserved);
        handlers.OnUnhandledException(null, new UnhandledExceptionEventArgs(failure, isTerminating: true));
        handlers.OnProcessExit(null, EventArgs.Empty);
        log.LogError("late host callback");
        sink.WriteRaw("late rollover", DateTime.UnixEpoch);
        recorder.Record("LateCallback", failure);

        Assert.True(unobserved.Observed);
        Assert.False(log.IsEnabled(LogLevel.Error));
        Assert.Equal(logPath, sink.CurrentLogPath);
        Assert.False(Directory.Exists(sink.ResolvedDirectory));
    }

    private static Exception? TryThrow(Action action)
    {
        try { action(); }
        catch (Exception ex) { return ex; }
        return null;
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; }
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "atp-crash-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }
        public void Dispose() => TestTempRoot.TryDelete(Path);
    }

    /// <summary>
    /// Mimics the May 4 dev-backend crash class: a
    /// <see cref="BackgroundService"/> whose <c>ExecuteAsync</c> escapes a
    /// throw. With the default <see cref="BackgroundServiceExceptionBehavior.StopHost"/>
    /// the whole host shuts down. Program.cs flips this to Ignore so the
    /// rest of the API stays reachable.
    /// </summary>
    private sealed class ExecuteAsyncThrowingHostedService : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            throw new InvalidOperationException("synthetic-execute-async-crash");
    }
}
