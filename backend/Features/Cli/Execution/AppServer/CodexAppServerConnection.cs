using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using AgentStudio.Diagnostics;

namespace AgentStudio.Cli;

internal sealed class CodexAppServerConnection : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private readonly Process _process;
    private readonly SemaphoreSlim _writer = new(1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _requests = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ILogger _logger;
    private int _nextId;
    private int _aborting;

    internal CodexAppServerConnection(IConfiguration config, string workingDirectory, string codexHome, ILogger logger)
    {
        _logger = logger;
        _process = HostCliSpawnGuard.StartCodexAppServer(config, workingDirectory, codexHome);
        ProcessId = _process.Id;
        _ = _process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        _ = ReadAsync();
    }

    internal int ProcessId { get; }
    internal Task Closed => _closed.Task;
    internal Action<string, JsonElement>? Notification { get; set; }

    internal async Task InitializeAsync(CancellationToken ct)
    {
        await RequestAsync("initialize", new { clientInfo = new { name = "agent-studio-chat", version = "1" } }, ct);
        await SendAsync(new { method = "initialized" }, ct);
    }

    internal async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RequestTimeout);
        var id = Interlocked.Increment(ref _nextId);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _requests[id] = response;
        try
        {
            if (Closed.IsCompleted) throw new IOException("Codex app-server disconnected.");
            await SendAsync(new { id, method, @params = parameters }, deadline.Token);
            var message = await response.Task.WaitAsync(deadline.Token);
            if (message.TryGetProperty("error", out var error))
                throw new CodexAppServerRequestException(method, error.GetProperty("message").GetString());
            return message.GetProperty("result");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Codex app-server did not answer {method}.");
        }
        finally { _requests.TryRemove(id, out _); }
    }

    private async Task SendAsync<T>(T message, CancellationToken ct)
    {
        var line = JsonSerializer.Serialize(message);
        await _writer.WaitAsync(ct);
        try
        {
            await _process.StandardInput.WriteLineAsync(line.AsMemory(), ct);
            await _process.StandardInput.FlushAsync(ct);
        }
        finally { _writer.Release(); }
    }

    private async Task ReadAsync()
    {
        try
        {
            var stdout = _process.StandardOutput;
            while (await stdout.ReadLineAsync() is { } line)
            {
                using var document = JsonDocument.Parse(line);
                var frame = document.RootElement;
                if (frame.TryGetProperty("method", out var method))
                {
                    if (frame.TryGetProperty("id", out var serverId))
                    {
                        using var deadline = new CancellationTokenSource(RequestTimeout);
                        await SendAsync(Decline(method.GetString(), serverId), deadline.Token);
                    }
                    else if (frame.TryGetProperty("params", out var parameters))
                        Notification?.Invoke(method.GetString()!, parameters);
                }
                else if (frame.TryGetProperty("id", out var id) && id.TryGetInt32(out var number)
                         && _requests.TryGetValue(number, out var request))
                    request.TrySetResult(frame.Clone());
            }
        }
        catch (Exception ex)
        {
            if (!Closed.IsCompleted)
                _logger.LogWarning(ex, "Codex app-server protocol disconnected");
        }
        finally { Abort(); }
    }

    private static object Decline(string? method, JsonElement id) => method switch
    {
        "item/commandExecution/requestApproval" or "item/fileChange/requestApproval"
            => new { id, result = new { decision = "decline" } },
        "execCommandApproval" or "applyPatchApproval"
            => new { id, result = new { decision = new { denied = new { rejection = "Studio chat declines approvals." } } } },
        "item/permissions/requestApproval"
            => new { id, result = new { permissions = new Dictionary<string, object>(), scope = "turn" } },
        "mcpServer/elicitation/request" => new { id, result = new { action = "decline" } },
        _ => new { id, error = new { code = -32601, message = "Studio chat declines server requests." } },
    };

    internal void Abort()
    {
        if (Interlocked.Exchange(ref _aborting, 1) != 0) return;
        try
        {
            if (!_process.HasExited)
            {
                CliKillAudit.Trace(_process, "Codex app-server disconnect (entireProcessTree)");
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(250);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(ex, "Codex app-server process tree could not be stopped");
        }
        finally
        {
            _closed.TrySetResult();
            foreach (var request in _requests.Values)
                request.TrySetException(new IOException("Codex app-server disconnected."));
        }
    }

    public void Dispose()
    {
        Abort();
        if (Closed.IsCompleted) _process.Dispose();
        else _ = Closed.ContinueWith(_ => _process.Dispose(), TaskScheduler.Default);
    }
}

internal sealed class CodexAppServerRequestException(string method, string? detail)
    : IOException($"Codex app-server {method}: {detail}")
{
    internal string? Detail => detail;
}
