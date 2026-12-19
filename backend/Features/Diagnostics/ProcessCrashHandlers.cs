using System.Text.Json;

namespace AgentStudio.Diagnostics;

/// <summary>Connects one backend host's diagnostics to the CLR's process events.</summary>
internal sealed class ProcessCrashHandlers(CrashRecorder recorder, BackendFileLogSink sink) : IDisposable
{
    internal void Attach(bool observeProcessExit) => sink.WhileActive(() =>
    {
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        if (observeProcessExit) AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    });

    public void Dispose()
    {
        // The CLR may already have copied a delegate before we detach it.
        sink.Dispose();
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
    }

    internal void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs args)
    {
        try
        {
            WriteDiagnostics("UnobservedTaskException", () =>
            {
                recorder.Record("UnobservedTaskException", args.Exception);
                DiagnosticsConsole.Error($"[UnobservedTaskException] {args.Exception}");
            });
        }
        finally
        {
            args.SetObserved();
        }
    }

    internal void OnUnhandledException(object? sender, UnhandledExceptionEventArgs args) =>
        WriteDiagnostics("UnhandledException", () =>
        {
            if (args.ExceptionObject is Exception exception)
                recorder.Record("UnhandledException", exception, args.IsTerminating);
            DiagnosticsConsole.Error($"[UnhandledException] terminating={args.IsTerminating} {args.ExceptionObject}");
        });

    internal void OnProcessExit(object? sender, EventArgs args) => WriteDiagnostics("ProcessExit", () =>
    {
        // Only normal CLR teardown reaches ProcessExit. Write the marker for
        // startup forensics and leave a corresponding line in the daily log.
        try
        {
            Directory.CreateDirectory(sink.ResolvedDirectory);
            File.WriteAllText(recorder.ShutdownMarkerPath, JsonSerializer.Serialize(new
            {
                capturedAt = DateTime.UtcNow.ToString("O"),
                pid = Environment.ProcessId,
                reason = "ProcessExit",
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { DiagnosticsConsole.Error("[ProcessExit] shutdown-marker write failed", ex); }

        sink.WriteRaw($"{DateTime.UtcNow:O} INFO  Program ProcessExit fired (pid={Environment.ProcessId})");
    });

    private void WriteDiagnostics(string source, Action write) => sink.WhileActive(() =>
    {
        // An exception escaping a finalizer or process-exit callback is fatal.
        try { write(); }
        catch (Exception ex) { DiagnosticsConsole.Error($"[{source}] handler failed", ex); }
    });
}
