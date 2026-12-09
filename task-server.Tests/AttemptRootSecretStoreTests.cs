using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.AttemptCredentials;
using AgentStudio.TaskServer.RootKeys;
using Xunit;

namespace TaskServer.Tests;

public sealed class AttemptRootSecretStoreTests
{
    [Fact]
    public void Rotation_refuses_to_overlap_a_running_service_or_another_rotation()
    {
        using var temp = new TempDirectory();
        using (RootKeyRotation.Lock(temp.Path, exclusive: false))
        {
            using var secondReader = RootKeyRotation.Lock(temp.Path, exclusive: false);
            Assert.Throws<IOException>(() => RootKeyRotation.Lock(temp.Path));
        }
        using var rotation = RootKeyRotation.Lock(temp.Path);
        Assert.Throws<IOException>(() => RootKeyRotation.Lock(temp.Path, exclusive: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Key_rotation_resumes_after_each_checkpoint_and_rewraps_legacy_envelopes(bool finish)
    {
        for (var stopAt = 1; ; stopAt++)
        {
            using var temp = new TempDirectory();
            Directory.CreateDirectory(temp.Path);
            var active = GenerateKey(temp.Path, "active.key");
            var replacement = GenerateKey(temp.Path, "next.key");
            var expected = EncryptedAttemptRootSecretStore.FingerprintFile(replacement);
            var directory = EncryptedAttemptRootSecretStore.DirectoryFor(temp.Path);
            var store = new EncryptedAttemptRootSecretStore(directory, active);
            var next = new EncryptedAttemptRootSecretStore(directory, replacement);
            var values = new Dictionary<string, string>
            {
                ["legacy"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(36)),
                ["current"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(36)),
            };
            await store.WriteAsync("current", values["current"], default);
            var currentPath = Path.Combine(directory, "current.enc");
            var originalEnvelope = await File.ReadAllBytesAsync(currentPath);
            WriteLegacy(Path.Combine(directory, "legacy.enc"), active, values["legacy"]);
            async Task CheckValues(EncryptedAttemptRootSecretStore reader)
            {
                foreach (var (name, value) in values)
                    Assert.True(string.Equals(value, await reader.ReadAsync(name, default), StringComparison.Ordinal),
                        $"{name} did not survive rotation.");
            }

            var count = 0;
            void Interrupt()
            {
                if (++count == stopAt) throw new OperationCanceledException();
            }
            await CheckValues(store);
            Assert.Throws<InvalidOperationException>(() => store.PrepareRotation(active, expected));
            if (!finish)
            {
                try { store.PrepareRotation(replacement, expected, Interrupt); }
                catch (OperationCanceledException) { await CheckValues(store); }
            }
            store.PrepareRotation(replacement, expected);
            await CheckValues(store);
            var replacedAt = DateTimeOffset.UnixEpoch;
            Assert.Throws<InvalidOperationException>(() => store.FinishRotation(expected, replacedAt));
            await CheckValues(next);
            if (finish)
            {
                try { next.FinishRotation(expected, replacedAt, Interrupt); }
                catch (OperationCanceledException) { await CheckValues(next); }
            }
            next.FinishRotation(expected, replacedAt);
            await CheckValues(next);
            Assert.Equal(2, (await File.ReadAllBytesAsync(Path.Combine(directory, "legacy.enc")))[0]);
            var currentEnvelope = await File.ReadAllBytesAsync(currentPath);
            Assert.True(originalEnvelope.AsSpan(61).SequenceEqual(currentEnvelope.AsSpan(61)));
            Assert.Equal(replacedAt, next.Status().GenerationAt);
            await Assert.ThrowsAsync<AuthenticationTagMismatchException>(async () => await store.ReadAsync("current", default));
            if (count < stopAt) break;
        }
    }

    private static void WriteLegacy(string path, string keyPath, string value)
    {
        var key = EncryptedAttemptRootSecretStore.LoadKey(keyPath);
        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            var envelope = new byte[29 + bytes.Length];
            envelope[0] = 1;
            RandomNumberGenerator.Fill(envelope.AsSpan(1, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(envelope.AsSpan(1, 12), bytes, envelope.AsSpan(29), envelope.AsSpan(13, 16), "legacy"u8);
            File.WriteAllBytes(path, envelope);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal static string GenerateKey(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        var bytes = RandomNumberGenerator.GetBytes(32);
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var stream = new FileStream(path, options);
            stream.Write(Encoding.ASCII.GetBytes(Convert.ToBase64String(bytes)));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        return path;
    }

    [Fact]
    public async Task Root_secret_is_encrypted_with_external_key_and_rejects_tampering()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Path);
        var keyFile = Path.Combine(temp.Path, "wrapping-key");
        await File.WriteAllTextAsync(keyFile, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var store = new EncryptedAttemptRootSecretStore(Path.Combine(temp.Path, "roots"), keyFile);
        var secret = "private-material-" + Guid.NewGuid().ToString("N");
        await store.WriteAsync("github-app-test", secret, default);
        var path = Path.Combine(temp.Path, "roots", "github-app-test.enc");
        Assert.DoesNotContain(secret, await File.ReadAllTextAsync(path), StringComparison.Ordinal);
        Assert.Equal(secret, await store.ReadAsync("github-app-test", default));
        var envelope = await File.ReadAllBytesAsync(path);
        envelope[^1] ^= 1;
        await File.WriteAllBytesAsync(path, envelope);
        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() => store.ReadAsync("github-app-test", default));
    }

    [Fact]
    public async Task GitHub_app_request_narrows_one_repository_to_read_only_contents()
    {
        using var rsa = RSA.Create(2048);
        var root = new GitHubAppRoot(10, 20, 30, "https://github.com/example/one.git", rsa.ExportRSAPrivateKeyPem());
        var roots = new MemoryRoots(JsonSerializer.Serialize(root));
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var issuer = new GitHubAppTokenIssuer(http, roots);
        var issued = await issuer.IssueReadAsync("repository-one", root.RepositoryUrl, default);
        Assert.Equal(30, issued.RepositoryId);
        using var request = JsonDocument.Parse(handler.Body!);
        Assert.Equal(30, request.RootElement.GetProperty("repository_ids")[0].GetInt64());
        Assert.Single(request.RootElement.GetProperty("repository_ids").EnumerateArray());
        Assert.Equal("read", request.RootElement.GetProperty("permissions").GetProperty("contents").GetString());
        Assert.Single(request.RootElement.GetProperty("permissions").EnumerateObject());
        Assert.Contains("/installations/20/access_tokens", handler.Path);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GitHub_app_refuses_an_issuer_response_with_another_repository_or_write_grant(
        bool secondRepository, bool writeGrant)
    {
        using var rsa = RSA.Create(2048);
        var root = new GitHubAppRoot(10, 20, 30, "https://github.com/example/one.git", rsa.ExportRSAPrivateKeyPem());
        using var http = new HttpClient(new RecordingHandler(secondRepository, writeGrant));
        var issuer = new GitHubAppTokenIssuer(http, new MemoryRoots(JsonSerializer.Serialize(root)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            issuer.IssueReadAsync("repository-one", root.RepositoryUrl, default));
    }

    [Fact]
    public async Task Write_check_needs_the_wrapping_key_and_stores_nothing()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Path);
        var keyFile = Path.Combine(temp.Path, "wrapping-key");
        var roots = Path.Combine(temp.Path, "roots");
        var store = new EncryptedAttemptRootSecretStore(roots, keyFile);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.EnsureWritableAsync(default));

        await File.WriteAllTextAsync(keyFile, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await store.EnsureWritableAsync(default);
        Assert.Empty(Directory.EnumerateFileSystemEntries(roots));
    }

    private sealed class MemoryRoots(string content) : IAttemptRootSecretStore
    {
        public Task<string?> ReadAsync(string name, CancellationToken ct) => Task.FromResult<string?>(content);
        public Task WriteAsync(string name, string value, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteAsync(string name, CancellationToken ct) => Task.CompletedTask;
        public Task EnsureWritableAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class RecordingHandler(bool secondRepository = false, bool writeGrant = false) : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public string? Path { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Path = request.RequestUri?.AbsolutePath;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var response = new
            {
                token = "opaque-" + Guid.NewGuid().ToString("N"),
                expires_at = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc),
                permissions = new { contents = writeGrant ? "write" : "read", metadata = "read" },
                repositories = secondRepository ? new[] { new { id = 30 }, new { id = 31 } } : [new { id = 30 }],
            };
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(JsonSerializer.Serialize(response), Encoding.UTF8, "application/json"),
            };
        }
    }
}
