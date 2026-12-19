using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentStudio.Diagnostics;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AgentStudio.Isolated.Tests;

/// <summary>
/// The crash-surface tests that may take their test host down (AGT-4641).
/// Two drive a fire-and-forget faulted task to the GC finalizer so that
/// <c>TaskScheduler.UnobservedTaskException</c> fires; one hands the crash
/// recorder an exception whose accessors throw. On 30 November 2026 the full
/// backend.Tests run aborted after 17,748 tests with "[CrashRecorder] Record
/// failed for UnobservedTaskException: StackTrace accessor blew up". They live
/// in this assembly so <c>dotnet test</c> runs them in their own process: a
/// crash here fails this small run and never the rest of the backend suite.
/// The remaining crash-surface tests stay in backend.Tests
/// (<c>BackendCrashSurfaceTests</c>).
/// </summary>
public class BackendCrashSurfaceIsolatedTests
{
    // This test deliberately drives a fire-and-forget faulted Task
    // to the GC finalizer (GC.WaitForPendingFinalizers below) to verify crash
    // surfacing end-to-end through the wired handler. Under
    // DOTNET_ThrowUnobservedTaskExceptions=1 - which the card gate sets to
    // surface fire-and-forget bugs - that finalizer rethrow is a fatal,
    // uncatchable host death that aborts the whole test process. It therefore runs
    // in this separate assembly (AGT-4641) and additionally skips itself under
    // that flag. The product guarantee - that an unobserved
    // task exception never kills the backend - lives in ProcessGlobalTaskSafety
    // and is asserted non-fatally elsewhere; this test only adds the
    // deliberately-fatal end-to-end path and must run in isolation.
    [Xunit.SkippableFact]
    public async Task UnobservedTaskException_FromHostedService_SurfacesViaDiagnosticsEndpoint()
    {
        Skip.If(ThrowUnobservedTaskExceptionsEnabled(),
            "Deliberately drives an unobserved task exception to the finalizer, which is a fatal "
            + "host crash under ThrowUnobservedTaskExceptions. Runs only when that flag is off.");
        using var temp = new TempDir();
        var startFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The marker file is keyed on the resolved log directory at
        // process startup, so we point the WebApplicationFactory at the
        // temp dir before it boots.
        Environment.SetEnvironmentVariable("Logging__BackendFile__LogDirectory", temp.Path);
        try
        {
            await using var factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(b =>
                {
                    b.UseEnvironment("Test");
                    b.ConfigureAppConfiguration((_, cfg) =>
                    {
                        cfg.AddInMemoryCollection(new Dictionary<string, string?>
                        {
                            ["Logging:BackendFile:LogDirectory"] = temp.Path,
                            ["Logging:BackendFile:RetentionDays"] = "14",
                        });
                    });
                    b.ConfigureServices(s =>
                    {
                        s.AddHostedService(_ => new ThrowingHostedService(startFailure.Task));
                    });
                });

            using var client = factory.CreateClient();
            startFailure.SetResult();

            // Give the hosted service time to fire the throwing task and
            // for the GC to surface the UnobservedTaskException.
            CrashRecord? crash = null;
            for (var attempt = 0; attempt < 40; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                var resp = await client.GetAsync("/api/diagnostics/last-crash");
                if (resp.StatusCode == HttpStatusCode.OK)
                {
                    var body = await resp.Content.ReadAsStringAsync();
                    crash = JsonSerializer.Deserialize<CrashRecord>(body, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true,
                    });
                    if (crash != null && crash.Source == "UnobservedTaskException") break;
                }
                await Task.Delay(150);
            }

            Assert.NotNull(crash);
            Assert.Equal("UnobservedTaskException", crash!.Source);
            Assert.Contains("synthetic-hosted-service-crash", crash.Message);

            // The full stack must also have landed in a daily log file of the
            // temp log directory (named by date; read whichever the sink wrote).
            var logFiles = Directory.GetFiles(temp.Path, "*.log");
            Assert.NotEmpty(logFiles);
            Assert.Contains(logFiles, file => File.ReadAllText(file).Contains("UnobservedTaskException"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("Logging__BackendFile__LogDirectory", null);
        }
    }


    /// The crash recorder is invoked from <c>TaskScheduler.UnobservedTaskException</c>,
    /// which is raised on the finalizer thread where an escaping exception is
    /// fatal. Even a hostile exception whose own <c>Message</c>/<c>StackTrace</c>
    /// accessors throw must not turn the reporter into the thing that kills the
    /// host - <see cref="CrashRecorder.Record"/> has to return, not throw.
    /// </summary>
    [Fact]
    public void Record_NeverThrows_EvenWhenTheExceptionAccessorsThrow()
    {
        using var temp = new TempDir();
        var options = new BackendFileLoggerOptions { LogDirectory = temp.Path, RetentionDays = 14 };
        using var sink = new BackendFileLogSink(options);
        var recorder = new CrashRecorder(options, sink);

        var hostile = new AggregateException("outer", new HostileException());

        CrashRecord? record = null;
        var threw = false;
        try { record = recorder.Record("UnobservedTaskException", hostile, isTerminating: false); }
        catch { threw = true; }

        Assert.False(threw, "Record must swallow a misbehaving exception, not rethrow it onto the finalizer thread");
        Assert.NotNull(record);
        Assert.Equal("UnobservedTaskException", record!.Source);
    }

    /// <summary>An exception whose accessors blow up - the edge the reporter must survive.</summary>
    private sealed class HostileException : Exception
    {
        public override string Message => throw new InvalidOperationException("Message accessor blew up");
        public override string? StackTrace => throw new HostileMessageException();
        public override string ToString() => throw new InvalidOperationException("ToString blew up");
    }

    private sealed class HostileMessageException : Exception
    {
        public override string Message => throw new InvalidOperationException("Fallback Message accessor blew up");
    }


    /// <summary>
    /// Regression for the train-44 host abort: an unobserved task exception
    /// (the synthetic-hosted-service-crash the crash-surface path deliberately
    /// produces) was rethrown by the finalizer thread - fatal when the runtime
    /// throws unobserved task exceptions (dev/CI set
    /// DOTNET_ThrowUnobservedTaskExceptions=1) - because the per-run handler that
    /// calls SetObserved is detached when a test host stops, leaving a window
    /// with no subscriber. The permanent <see cref="ProcessGlobalTaskSafety"/>
    /// net must mark every such exception observed regardless, so the finalizer
    /// never rethrows and the process survives.
    ///
    /// Skips under DOTNET_ThrowUnobservedTaskExceptions=1: like the end-to-end
    /// test above it forces a fire-and-forget faulted Task to the finalizer, so
    /// if the safety net ever regressed this would abort its test process under
    /// that flag. It runs with the flag off (the mode that still proves the net
    /// calls SetObserved), in this separate assembly (AGT-4641).
    /// </summary>
    [Xunit.SkippableFact]
    public void UnobservedTaskException_IsMarkedObserved_ByTheProcessGlobalSafetyNet()
    {
        Skip.If(ThrowUnobservedTaskExceptionsEnabled(),
            "Forces an unobserved task exception to the finalizer; only the non-fatal (flag-off) "
            + "mode is safe to run in-process.");
        ProcessGlobalTaskSafety.EnsureUnobservedTaskExceptionsAreObserved();

        // The safety net is registered before this probe, so by the time the
        // probe runs on the finalizer thread the exception must already be
        // observed. A TaskCompletionSource captures that across threads.
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<UnobservedTaskExceptionEventArgs> probe = (_, e) =>
        {
            if (e.Observed) observed.TrySetResult(true);
        };
        TaskScheduler.UnobservedTaskException += probe;
        try
        {
            FaultAndAbandonATask();
            for (var attempt = 0; attempt < 60 && !observed.Task.IsCompleted; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                if (observed.Task.IsCompleted) break;
                Thread.Sleep(50);
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= probe;
        }

        Assert.True(
            observed.Task.IsCompletedSuccessfully && observed.Task.Result,
            "the process-global safety net must mark an unobserved task exception observed so the "
            + "finalizer never rethrows it (a fatal, uncatchable host death under "
            + "ThrowUnobservedTaskExceptions). Reaching this assertion proves the finalizer pass "
            + "did not abort the host.");
    }

    // Kept out-of-line so the faulted Task has no live stack reference and the GC
    // can finalize it, raising TaskScheduler.UnobservedTaskException.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FaultAndAbandonATask()
    {
        _ = Task.Run(() => throw new InvalidOperationException("synthetic-unobserved-safety-net-probe"));
    }

    /// <summary>
    /// True when the runtime rethrows unobserved task exceptions on the finalizer
    /// thread (env <c>DOTNET_ThrowUnobservedTaskExceptions=1</c> or the equivalent
    /// runtimeconfig switch). The two tests that deliberately drive a fire-and-forget
    /// task to the finalizer skip themselves in that mode so they can never abort
    /// the shared test host.
    /// </summary>
    private static bool ThrowUnobservedTaskExceptionsEnabled()
    {
        var env = Environment.GetEnvironmentVariable("DOTNET_ThrowUnobservedTaskExceptions");
        if (env == "1" || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase)) return true;
        return AppContext.TryGetSwitch("System.Threading.Tasks.ThrowUnobservedTaskExceptions", out var on) && on;
    }


    /// <summary>
    /// Mimics a real bug-class hosted service that fires off a Task it
    /// never awaits. The thrown exception becomes
    /// <see cref="TaskScheduler.UnobservedTaskException"/> when the GC
    /// finalises the orphaned task - which is exactly the silent-crash
    /// path this task is here to make visible.
    /// </summary>
    private sealed class ThrowingHostedService(Task startFailure) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            _ = Task.Run(async () =>
            {
                // Let the host attach its process handler before the task faults.
                await startFailure.WaitAsync(cancellationToken);
                throw new InvalidOperationException("synthetic-hosted-service-crash");
            }, cancellationToken);
            return Task.CompletedTask;
        }
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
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
}
