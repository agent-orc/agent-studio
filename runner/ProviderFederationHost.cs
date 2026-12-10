using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using AgentRunner.RunTargets;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Win32.SafeHandles;

namespace AgentRunner;

internal sealed record FederatedProviderLaunch(string Provider, string Directory, ModelProviderAuthentication Mode);

/// <summary>Attempt-local delivery. The CLI has no Studio principal and never stores a provider access token.</summary>
internal sealed class ProviderFederationHost : IAsyncDisposable
{
    private const string MemoryRoot = "/dev/shm";
    private const string Prefix = "agent-model-";
    private const UnixFileMode PrivateDirectory =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly HttpClient ExchangeClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ActivityHeadersPropagator = null
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 64 * 1024
    };

    private readonly CancellationTokenSource _stop;
    private readonly Task _serve;
    private readonly Socket? _listener;
    private readonly CancellationToken _daemonShutdown;
    public FederatedProviderLaunch Launch { get; }
    internal static string AssertionPath(FederatedProviderLaunch launch) => Path.Combine(launch.Directory, "identity.jwt");
    internal static string SocketPath(FederatedProviderLaunch launch) => Path.Combine(launch.Directory, "token.sock");
    internal static bool IsAvailable()
        => OperatingSystem.IsLinux() && RunTargetSecretFiles.ProcMountsIsMemoryBacked(MemoryRoot);

    internal ProviderFederationHost(string provider, ModelProviderAuthentication mode, ProviderFederationClient studio,
        TimeProvider clock, CancellationToken leaseStop, CancellationToken daemonShutdown, Action<string> log,
        FederatedProviderLaunch? previous = null, HttpClient? exchangeClient = null)
    {
        if (!OperatingSystem.IsLinux() || !IsAvailable())
            throw new InvalidOperationException("Provider federation requires a Linux attempt tmpfs.");

        var root = previous?.Directory ?? Path.Combine(MemoryRoot, Prefix + Guid.NewGuid().ToString("N"));
        if (previous is not null && (previous.Provider != provider || previous.Mode != mode || !IsAttemptDirectory(root)))
            throw new InvalidOperationException("Provider federation settings changed during an active attempt.");
        Directory.CreateDirectory(root, PrivateDirectory);
        if (new DirectoryInfo(root).LinkTarget is not null || File.GetUnixFileMode(root) != PrivateDirectory)
            throw new InvalidOperationException("The provider federation directory is not private.");
        Launch = new(provider, root, mode);
        _daemonShutdown = daemonShutdown;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(leaseStop, daemonShutdown);
        try
        {
            if (provider == ModelProviderAuthentication.Anthropic)
            {
                if (previous is null) ReplaceAssertionPipe();
                _serve = ServeAssertionsAsync(studio, clock, log, _stop.Token);
            }
            else
            {
                File.Delete(SocketPath(Launch));
                File.Delete(AssertionPath(Launch));
                _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                _listener.Bind(new UnixDomainSocketEndPoint(SocketPath(Launch)));
                _listener.Listen(4);
                _serve = ServeAccessTokensAsync(studio, new(exchangeClient ?? ExchangeClient, clock), log, _stop.Token);
            }
        }
        catch
        {
            _listener?.Dispose();
            _stop.Dispose();
            if (previous is null) Directory.Delete(root, recursive: true);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { await _serve; }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // A lease stop or daemon handoff cancels every pending issuance.
        }
        finally
        {
            _listener?.Dispose();
            if (_listener is not null) File.Delete(SocketPath(Launch));
            if (!_daemonShutdown.IsCancellationRequested && Directory.Exists(Launch.Directory))
                Directory.Delete(Launch.Directory, recursive: true);
            _stop.Dispose();
        }
    }

    private async Task ServeAssertionsAsync(ProviderFederationClient studio, TimeProvider clock,
        Action<string> log, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // Nonblocking open fails with ENXIO until Claude's exchange opens the read end.
            var fd = open(AssertionPath(Launch), 0x1 | 0x800 | 0x20000 | 0x80000);
            if (fd < 0)
            {
                if (Marshal.GetLastPInvokeError() != 6)
                    throw new IOException("Could not open the Anthropic identity pipe.");
                await Task.Delay(TimeSpan.FromMilliseconds(100), clock, ct);
                continue;
            }

            using (var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true))
            {
                try
                {
                    // This open reader retains the old inode. A subsequent
                    // exchange opens a new inode and cannot consume bytes
                    // from the previous exchange or delay its EOF.
                    ReplaceAssertionPipe();
                    var identity = await studio.IssueAsync(Launch.Mode, ct);
                    var bytes = Encoding.ASCII.GetBytes(identity.Token);
                    // A single atomic pipe write is sufficient for a JWT-SVID.
                    ct.ThrowIfCancellationRequested();
                    if (bytes.Length > 4096 || write(handle, bytes, (nuint)bytes.Length) != bytes.Length)
                        throw new IOException("Could not deliver the Anthropic workload identity.");
                }
                catch (Exception ex) when (IsDeliveryFailure(ex, ct))
                {
                    log("Provider federation could not deliver an Anthropic identity.");
                }
            }
        }
    }

    private void ReplaceAssertionPipe()
    {
        var path = AssertionPath(Launch);
        var next = path + ".next-" + Guid.NewGuid().ToString("N");
        if (mkfifo(next, (uint)PrivateFile) != 0)
            throw new IOException("Could not create the Anthropic identity pipe.");
        try { File.Move(next, path, overwrite: true); }
        finally { File.Delete(next); }
    }

    private async Task ServeAccessTokensAsync(ProviderFederationClient studio, OpenAIProviderExchange exchange,
        Action<string> log, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        while (!ct.IsCancellationRequested)
        {
            using var socket = await _listener!.AcceptAsync(ct);
            using var stream = new NetworkStream(socket);
            try
            {
                var identity = await studio.IssueAsync(Launch.Mode, ct);
                var path = AssertionPath(Launch);
                string token;
                try
                {
                    await using var file = new FileStream(path, new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = PrivateFile
                    });
                    await file.WriteAsync(Encoding.ASCII.GetBytes(identity.Token), ct);
                    await file.FlushAsync(ct);
                    token = await exchange.ExchangeAsync(Launch.Mode, identity.Token, ct);
                }
                finally { File.Delete(path); }
                // A slow exchange may finish after the lease has been released.
                if (await studio.ReadModeAsync(Launch.Provider, ct) != Launch.Mode)
                    throw new InvalidOperationException("Provider federation mode changed during exchange.");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(token + "\n"), ct);
            }
            catch (Exception ex) when (IsDeliveryFailure(ex, ct))
            {
                log("Provider federation could not deliver an OpenAI API access token.");
            }
        }
    }

    private static bool IsDeliveryFailure(Exception exception, CancellationToken ct)
        => exception is IOException or SocketException or InvalidDataException or InvalidOperationException
            or HttpRequestException or System.Text.Json.JsonException
            || exception is OperationCanceledException && !ct.IsCancellationRequested;

    internal static bool IsAttemptDirectory(string? path)
        => path is not null && Path.GetFullPath(path) == path && Path.GetDirectoryName(path) == MemoryRoot
            && Path.GetFileName(path) is { } name && name.StartsWith(Prefix, StringComparison.Ordinal)
            && Guid.TryParseExact(name[Prefix.Length..], "N", out _);

    internal static async Task<int> RunHelperAsync(string path, TextWriter output, CancellationToken ct)
    {
        if (Path.GetFileName(path) != "token.sock" || !IsAttemptDirectory(Path.GetDirectoryName(path)))
            return 1;
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
            using var stream = new NetworkStream(socket);
            using var reader = new StreamReader(stream);
            var buffer = new char[8194];
            var count = await reader.ReadBlockAsync(buffer, ct);
            if (count is <= 1 or > 8193 || buffer[count - 1] != '\n'
                || buffer.Take(count - 1).Any(char.IsWhiteSpace)) return 1;
            await output.WriteAsync(buffer.AsMemory(0, count), ct);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            return 1;
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int mkfifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern nint write(SafeFileHandle fd, byte[] buffer, nuint count);
}
