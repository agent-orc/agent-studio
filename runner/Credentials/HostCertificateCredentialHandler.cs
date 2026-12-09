using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AgentStudio.CliHosting.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal sealed class HostCertificateCredentialHandler : HttpMessageHandler
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);
    private readonly RunnerOptions _options;
    private readonly Uri _origin;
    private readonly string _path;
    private readonly TimeProvider _clock;
    private readonly Func<X509Certificate2?, HttpMessageHandler> _transport;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Generation? _current;
    private DateTimeOffset _retryAt;
    private bool _disposed;

    internal HostCertificateCredentialHandler(RunnerOptions options, TimeProvider clock,
        Func<X509Certificate2?, HttpMessageHandler> transport)
    {
        _options = options;
        _origin = new Uri(options.ServerUrl);
        _path = Path.GetFullPath(options.HostCertificateFile!);
        _clock = clock;
        _transport = transport;

        if (_origin.Scheme != Uri.UriSchemeHttps || !Path.IsPathFullyQualified(options.HostCertificateFile!)
            || _path != ProtectedLocalFile.CanonicalPath(_path)
            || new[] { options.WorkDir, options.ReviewWorkDir, options.StateDir }.Any(directory =>
                !string.IsNullOrWhiteSpace(directory)
                && ProtectedLocalFile.IsInside(_path, ProtectedLocalFile.CanonicalPath(Path.GetFullPath(directory)))))
            throw new ArgumentException("Host certificate mode requires HTTPS and an absolute canonical certificate path outside runner workspaces.");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } target || !SameOrigin(_origin, target))
            throw new HttpRequestException("Host certificates are restricted to the configured HTTPS server origin.");

        Generation generation;
        await _gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            generation = await GetGenerationAsync(ct);
            generation.AddReference();
        }
        finally { _gate.Release(); }

        try
        {
            request.Headers.Authorization = null;
            request.Headers.Remove("X-Principal-Consumer-Proof");
            return await generation.Transport.SendAsync(request, ct);
        }
        finally { generation.Release(); }
    }

    private async Task<Generation> GetGenerationAsync(CancellationToken ct)
    {
        if (_current is null)
        {
            if (!File.Exists(_path))
            {
                await IssueAsync(previous: null, ct);
            }
            else
            {
                _current = ReadStoredGeneration();
            }
        }

        var current = _current!;
        var now = _clock.GetUtcNow();
        if (now >= current.ExpiresAt)
            throw new HttpRequestException("The host certificate expired. Re-enrol the host or reissue with a current bearer credential.");
        if (now < current.RenewAt || now < _retryAt) return current;

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), _clock);
        using var renewal = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            await IssueAsync(current, renewal.Token);
            _retryAt = default;
        }
        catch (Exception exception) when (!ct.IsCancellationRequested && exception is HttpRequestException
            or IOException or UnauthorizedAccessException or CryptographicException or JsonException or OperationCanceledException)
        {
            // The currently installed generation is still usable. The next request
            // after this delay retries renewal with the same certificate.
            _retryAt = _clock.GetUtcNow() + RetryInterval;
        }
        if (_clock.GetUtcNow() >= _current!.ExpiresAt)
            throw new HttpRequestException("The host certificate expired during renewal.");
        return _current;
    }

    private async Task IssueAsync(Generation? previous, CancellationToken ct)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest(new X500DistinguishedName(new byte[] { 0x30, 0x00 }),
            key, HashAlgorithmName.SHA256);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_origin, HostCertificateProtocol.Path))
        {
            Content = JsonContent.Create(new HostSvidRequest(csr.CreateSigningRequestPem())),
        };
        request.Headers.Add(TaskServerProtocol.HeaderName, RunnerOptions.ProtocolVersion.ToString());
        using var bootstrap = previous is null ? new HttpMessageInvoker(_transport(null)) : null;
        if (bootstrap is not null)
        {
            var bearer = _options.AuthTokenFile is { Length: > 0 } file
                ? RunnerOptions.ReadAuthTokenFile(file) : _options.AuthToken;
            if (string.IsNullOrWhiteSpace(bearer))
                throw new HttpRequestException("An enrolled bearer credential is required for the initial host certificate.");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        using var response = await (previous?.Transport ?? bootstrap!).SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Host certificate issuance returned HTTP {(int)response.StatusCode}.",
                null, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<HostSvidResponse>(cancellationToken: ct)
            ?? throw new HttpRequestException("Host certificate issuance returned an empty response.");

        using var leaf = X509Certificate2.CreateFromPem(result.Certificate);
        var next = CreateGeneration(leaf.CopyWithPrivateKey(key));
        try
        {
            if (_clock.GetUtcNow() >= next.ExpiresAt || previous is not null && next.ExpiresAt <= previous.ExpiresAt)
                throw new CryptographicException("The issuer did not return a fresh host certificate.");
            try
            {
                ProtectedLocalFile.WriteAtomically(_path,
                    leaf.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem(),
                    overwrite: previous is not null);
            }
            catch (IOException) when (previous is null && File.Exists(_path))
            {
                var existing = ReadStoredGeneration();
                next.Release();
                next = existing;
            }
        }
        catch
        {
            next.Release();
            throw;
        }

        _current = next;
        previous?.Release();
    }

    private Generation ReadStoredGeneration()
    {
        ProtectedLocalFile.RejectForeignAccess(_path);
        return CreateGeneration(X509Certificate2.CreateFromPemFile(_path));
    }

    private Generation CreateGeneration(X509Certificate2 certificate)
    {
        try
        {
            var start = new DateTimeOffset(certificate.NotBefore.ToUniversalTime());
            var end = new DateTimeOffset(certificate.NotAfter.ToUniversalTime());
            if (!certificate.HasPrivateKey || end <= start || end - start > HostCertificateProtocol.Lifetime)
                throw new CryptographicException("The host certificate file has an invalid key or lifetime.");
            return new Generation(certificate, new HttpMessageInvoker(_transport(certificate)), start, end);
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
    }

    internal static bool SameOrigin(Uri expected, Uri target)
        => expected.Scheme == target.Scheme && expected.IdnHost == target.IdnHost && expected.Port == target.Port
            && target.UserInfo.Length == 0;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _gate.Wait();
            try
            {
                if (!_disposed)
                {
                    _disposed = true;
                    _current?.Release();
                    _current = null;
                }
            }
            finally { _gate.Release(); }
        }
        base.Dispose(disposing);
    }

    private sealed class Generation(X509Certificate2 certificate, HttpMessageInvoker transport,
        DateTimeOffset start, DateTimeOffset end)
    {
        private int _references = 1;
        public HttpMessageInvoker Transport { get; } = transport;
        public DateTimeOffset RenewAt => start + (end - start) / 2;
        public DateTimeOffset ExpiresAt => end;

        public void AddReference() => Interlocked.Increment(ref _references);

        public void Release()
        {
            if (Interlocked.Decrement(ref _references) != 0) return;
            Transport.Dispose();
            certificate.Dispose();
        }
    }
}
