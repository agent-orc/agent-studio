using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Runs the blocking command on behalf of one coding attempt without exposing runner credentials.</summary>
internal sealed class AuthorCheckCommandHost : IAsyncDisposable
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Command(Guid RequestId, string Name, string[] Additions, bool Reconnect,
        AuthorCheckTestClass? TestClass, int? TimeoutSeconds, string? Mode, string? CacheBand, Guid? RetryRequestId,
        bool ReplacesLocal = false, bool Capabilities = false, string? HelperSha256 = null);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly DirectoryInfo _directory;
    private readonly Socket _listener;
    private readonly CancellationTokenSource _stop;
    private readonly SemaphoreSlim _captures = new(1);
    private readonly Task _loop;

    public string SocketPath { get; }

    internal AuthorCheckCommandHost(TaskServerClient client, AuthorCheckParent parent, string worktree, CancellationToken ct)
    {
        _directory = Directory.CreateTempSubdirectory("studio-check-");
        SocketPath = Path.Combine(_directory.FullName, "command.sock");
        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            _listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
            _listener.Listen(8);
        }
        catch
        {
            _listener.Dispose();
            _directory.Delete(recursive: true);
            throw;
        }
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = ServeAsync(client, parent, worktree);
    }

    public static AuthorCheckCommandHost? Start(
        TaskServerClient client, RunOutboxAuthority? authority, string? projectId, string worktree, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || authority is null
            || (Environment.GetEnvironmentVariable("RUNNER_AUTHOR_CHECK_ATTEMPT") != authority.RunId
                && (projectId is null || Environment.GetEnvironmentVariable("RUNNER_AUTHOR_CHECK_PROJECT") != projectId)))
            return null;
        return new(client, new(authority.RunId, authority.RunnerId, authority.InstanceId, authority.LeaseId, authority.Fence),
            worktree, ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Dispose();
        try { await _loop; }
        finally
        {
            _directory.Delete(recursive: true);
            _captures.Dispose();
            _stop.Dispose();
        }
    }

    private async Task ServeAsync(TaskServerClient client, AuthorCheckParent parent, string worktree)
    {
        var handlers = new List<Task>();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                handlers.RemoveAll(task => task.IsCompleted);
                if (handlers.Count >= 8)
                    await Task.WhenAny(handlers).WaitAsync(_stop.Token);
                else
                    handlers.Add(HandleAsync(await _listener.AcceptAsync(_stop.Token), client, parent, worktree));
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
        finally { await Task.WhenAll(handlers); }
    }

    private async Task HandleAsync(Socket socket, TaskServerClient client, AuthorCheckParent parent, string worktree)
    {
        using var stream = new NetworkStream(socket, ownsSocket: true);
        try
        {
            using var inputTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            inputTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            var command = await ReadCommandAsync(stream, inputTimeout.Token);
            var negotiated = command is { Capabilities: true };
            if (negotiated)
            {
                await JsonSerializer.SerializeAsync(stream, new { capability = PortableScriptCapabilities.NamedAuthorCheck },
                    Json, inputTimeout.Token);
                await stream.WriteAsync("\n"u8.ToArray(), inputTimeout.Token);
                command = await ReadCommandAsync(stream, inputTimeout.Token);
            }
            if (command is null || command.Capabilities || command.Additions is null
                || command.RequestId == Guid.Empty || command.Additions.Length > 64
                || command.Additions.Any(path => string.IsNullOrWhiteSpace(path) || path.Length > 1024)
                || (command.ReplacesLocal && (command.Reconnect || command.Mode == "local"))
                || (command.Reconnect && (command.Additions.Length > 0 || command.TestClass is not null
                    || command.TimeoutSeconds is not null)))
                throw new InvalidDataException("The author-check request or explicit file selection is invalid.");
            // Legacy clients send the selection in the first frame and have no helper digest.
            if (negotiated ? !AuthorCheckProtocol.IsHex(command.HelperSha256, 64) : command.HelperSha256 is not null)
                throw new InvalidDataException("named-author-check-v1 is required for this request.");
            if (AuthorCheckProtocol.SelectionError(command.Name, command.TestClass, command.TimeoutSeconds) is { } error)
                throw new InvalidDataException(error);

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            wait.CancelAfter(TimeSpan.FromMinutes(35));
            var ct = wait.Token;
            var watch = Stopwatch.StartNew();
            AuthorCheckProfile? routedProfile = null;
            if (command.Mode is not null)
            {
                if (command.Mode is not ("auto" or "local") || command.Reconnect || command.TestClass is not null
                    || command.Additions.Length != 0 || command.TimeoutSeconds is not null
                    || (command.RetryRequestId is not null && command.Mode != "local"))
                    throw new InvalidDataException("Measured routing accepts a complete named build or test only.");
                var route = await RouteAsync(client, parent, command, worktree, ct);
                routedProfile = route.Profile;
                if (routedProfile is null)
                {
                    if (command.RetryRequestId is not null && route.LocalPlan is null)
                        await JsonSerializer.SerializeAsync(stream, new { error = "The original check has no confirmed, contained infrastructure outcome for this plan." }, Json, _stop.Token);
                    else
                        await JsonSerializer.SerializeAsync(stream, new { local = route.Reason, plan = route.LocalPlan }, Json, _stop.Token);
                    return;
                }
            }
            var (receipt, captureMs, uploadMs) = await SubmitOrReconnectAsync(client, parent, command, worktree, routedProfile, ct);
            var submission = receipt.SubmissionDisposition;
            while (receipt.Status is "queued" or "running")
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                try { receipt = await client.AuthorCheckReceiptAsync(parent, receipt.CheckId, ct); }
                catch (HttpRequestException) when (!ct.IsCancellationRequested) { }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
            }
            await JsonSerializer.SerializeAsync(stream, new { receipt = receipt with { SubmissionDisposition = null }, submission, timing = new { EndToEndMs = watch.ElapsedMilliseconds, CaptureMs = captureMs, UploadRequestMs = uploadMs } }, Json, _stop.Token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException or JsonException or OperationCanceledException
                                   or TaskServerException or HttpRequestException or InvalidOperationException
                                   or System.ComponentModel.Win32Exception)
        {
            if (_stop.IsCancellationRequested) return;
            var message = ex is InvalidDataException ? ex.Message
                : ex is JsonException ? "The author-check request contains invalid or unsupported fields."
                : ex is TaskServerException { StatusCode: 400 } rejected ? rejected.Message
                : ex is TaskServerException server ? server.ErrorCode ?? "server-request-failed" : "command-host-unavailable";
            try { await JsonSerializer.SerializeAsync(stream, new { error = message }, Json, _stop.Token); }
            catch (Exception failure) when (failure is IOException or SocketException or OperationCanceledException) { }
        }
    }

    private static bool RequiresNamedChecks(Command command)
        => command.Name != AuthorCheckProtocol.Name || command.TestClass is not null || command.TimeoutSeconds is not null;

    private static async Task<Command?> ReadCommandAsync(Stream stream, CancellationToken ct)
    {
        var size = new byte[4];
        await stream.ReadExactlyAsync(size, ct);
        var count = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(size);
        if (count is < 1 or > 16 * 1024) throw new InvalidDataException("Invalid author-check frame size.");
        var payload = new byte[count];
        await stream.ReadExactlyAsync(payload, ct);
        return JsonSerializer.Deserialize<Command>(payload, Json);
    }

    private static async Task<AuthorCheckRoute> RouteAsync(TaskServerClient client, AuthorCheckParent parent,
        Command command, string worktree, CancellationToken ct)
    {
        try
        {
            await using var file = File.OpenRead(Path.Combine(worktree, ".agent-studio", "project.yml"));
            if (file.Length > 256 * 1024) return new("plan-unavailable");
            var bytes = new byte[file.Length];
            await file.ReadExactlyAsync(bytes, ct);
            if (file.ReadByte() != -1) return new("plan-unavailable");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            return await client.RouteAuthorCheckAsync(new(parent, command.Name, command.RequestId,
                Convert.ToHexStringLower(SHA256.HashData(bytes)), command.CacheBand, command.Mode == "local",
                command.RetryRequestId), deadline.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or UnauthorizedAccessException
            or HttpRequestException or TaskServerException or OperationCanceledException or JsonException)
        {
            // This endpoint cannot submit a check. Local selection is safe before upload starts.
            return new("route-unavailable");
        }
    }

    private async Task<(AuthorCheckReceipt Receipt, long? CaptureMs, long? UploadMs)> SubmitOrReconnectAsync(
        TaskServerClient client, AuthorCheckParent parent, Command command, string worktree, AuthorCheckProfile? routedProfile, CancellationToken ct)
    {
        var requestKey = command.RequestId.ToString("N");
        await _captures.WaitAsync(ct);
        try
        {
            if (command.Reconnect)
                return (await client.AuthorCheckReceiptAsync(parent, requestKey, ct), null, null);
            var profile = routedProfile ?? await client.AuthorCheckProfileAsync(parent, ct);
            var supportsEvidence = profile.CommandCapability == PortableScriptCapabilities.NamedAuthorCheck;
            if (!supportsEvidence && RequiresNamedChecks(command))
                throw new InvalidDataException("The Task Server lacks named-author-check-v1.");
            AuthorCheckSelection? selection = null;
            if (profile.PlanRevision is { } revision)
            {
                var limit = Math.Min(profile.TimeoutSeconds, AuthorCheckProtocol.DefaultExecutionSeconds);
                if (command.TimeoutSeconds > limit)
                    throw new InvalidDataException($"Execution timeout exceeds the approved plan limit of {limit} seconds.");
                selection = new(AuthorCheckProtocol.PlanDigest(revision, command.Name),
                    AuthorCheckProtocol.ProfileDigest(profile), command.TestClass, command.TimeoutSeconds);
            }
            else if (RequiresNamedChecks(command))
                throw new InvalidDataException("Named checks and execution overrides require an approved project definition.");
            var capture = Directory.CreateDirectory(Path.Combine(_directory.FullName, command.RequestId.ToString("N")));
            try
            {
                var watch = Stopwatch.StartNew();
                var snapshot = await AuthorCheckGit.CaptureAsync(worktree, capture.FullName, profile.Base, command.Additions, ct);
                var evidence = supportsEvidence ? new AuthorCheckCommandEvidence(
                    RunnerReleaseIdentity.CurrentBinary, command.HelperSha256) : null;
                var submission = new AuthorCheckSubmission(parent, command.RequestId, command.Name, snapshot, selection,
                    ReplacesLocal: command.ReplacesLocal, CommandEvidence: evidence);
                var bundle = Path.Combine(capture.FullName, "source.bundle");
                var captureMs = watch.ElapsedMilliseconds;
                watch.Restart();
                try { return (await client.SubmitAuthorCheckAsync(submission, bundle, ct), captureMs, watch.ElapsedMilliseconds); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is (HttpRequestException or TaskCanceledException))
                {
                    // The first upload may already have committed. Replay the same immutable submission.
                    return (await client.SubmitAuthorCheckAsync(submission, bundle, ct), captureMs, watch.ElapsedMilliseconds);
                }
            }
            finally { capture.Delete(recursive: true); }
        }
        finally { _captures.Release(); }
    }
}
