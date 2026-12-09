extern alias Runner;

using System.Diagnostics;
using System.Formats.Tar;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Runner::AgentRunner;
using AgentStudio.Operations.Contracts;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class HostCertificateAuthorityTests
{
    [Fact]
    public void Restored_certificate_state_warns_when_host_ca_changes()
    {
        var root = Path.Combine(Path.GetTempPath(), "ca-identity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var ca = Path.Combine(root, "ca");
            var other = Path.Combine(root, "other");
            var state = Path.Combine(root, "state");
            Directory.CreateDirectory(state);
            Run("-q", "-t", "ed25519", "-N", "", "-f", ca);
            Run("-q", "-t", "ed25519", "-N", "", "-f", other);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HostCertificates:CaPrivateKeyFile"] = ca,
                ["HostCertificates:StateDirectory"] = state,
            }).Build();
            File.WriteAllText(Path.Combine(state, "ca-fingerprint"),
                HostCertificateAuthority.PublicKeyFingerprint(File.ReadAllText(ca + ".pub")) + "\n");
            Assert.Null(HostCertificateAuthority.FingerprintWarning(configuration));
            File.Copy(other + ".pub", ca + ".pub", true);
            Assert.Contains("does not match", HostCertificateAuthority.FingerprintWarning(configuration));
            File.Delete(Path.Combine(state, "ca-fingerprint"));
            File.WriteAllText(Path.Combine(state, "issued.jsonl"), "{}\n");
            Assert.Contains("no CA fingerprint", HostCertificateAuthority.FingerprintWarning(configuration));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Deploy_certificate_runs_static_deploy_and_sshd_refuses_expiry_and_krl()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("STUDIO_TEST_SSHD") is not { } sshd) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var root = Directory.CreateTempSubdirectory("studio-test-sshd-").FullName;
        try
        {
            var ca = Path.Combine(root, "ca");
            var serverKey = Path.Combine(root, "host");
            Run("-q", "-t", "ed25519", "-N", "", "-f", ca);
            Run("-q", "-t", "ed25519", "-N", "", "-f", serverKey);
            var tokenFile = Path.Combine(root, "operations-token");
            File.WriteAllText(tokenFile, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HostCertificates:CaPrivateKeyFile"] = ca,
                ["HostCertificates:StateDirectory"] = Path.Combine(root, "state"),
                ["Operations:Url"] = "https://operations.example.test",
                ["Operations:ServiceTokenFile"] = tokenFile,
            }).Build();
            // Inject the clock and anchor it to the independent OpenSSH process's clock.
            var date = await ProcessRunner.RunAsync("date", ["-u", "+%s"], ct: ct);
            Assert.Equal(0, date.ExitCode);
            var now = DateTimeOffset.FromUnixTimeSeconds(long.Parse(date.StdOut.Trim(),
                System.Globalization.CultureInfo.InvariantCulture));
            var clock = new FakeTimeProvider(now.AddMinutes(-6));
            var receiver = new RevocationReceiver();
            var authority = new HostCertificateAuthority(configuration, new ClientFactory(receiver), clock);
            const string host = "fixture-target";
            const string job = "fixture-job";
            var login = Environment.UserName;
            var hostPublicKey = HostCertificateAuthority.NormalizeEd25519Key(File.ReadAllText(serverKey + ".pub"))!;
            var hostCertificate = await authority.IssueDeployHostAsync(host, "operator-fixture", hostPublicKey, null, ct);
            var serverCertificate = Path.Combine(root, "host-cert.pub");
            var krl = Path.Combine(root, "server.krl");
            File.WriteAllText(serverCertificate, hostCertificate.Certificate);
            void InstallKrl() => File.WriteAllBytes(krl, Convert.FromBase64String(receiver.Latest!.Base64Krl));
            InstallKrl();

            var sshdConfig = Path.Combine(root, "sshd_config");
            File.WriteAllText(sshdConfig, $"""
                HostKey {serverKey}
                HostCertificate {serverCertificate}
                TrustedUserCAKeys {ca}.pub
                RevokedKeys {krl}
                AuthorizedKeysFile none
                AuthenticationMethods publickey
                PasswordAuthentication no
                KbdInteractiveAuthentication no
                UsePAM no
                Subsystem sftp internal-sftp
                """);
            var proxyOptions = new[] { "-o", $"ProxyCommand={sshd} -i -f {sshdConfig}" };
            const string declared = "/srv/ssh-deploy-fixture";
            var deployed = Path.Combine(root, "site");
            var executor = new SshDeployExecutor((file, args, stdin, token) => ProcessRunner.RunAsync(file,
                [.. proxyOptions, .. args.Select(arg => arg.Replace(declared, deployed, StringComparison.Ordinal))],
                stdin: stdin?.Replace(declared, deployed, StringComparison.Ordinal), ct: token));
            var package = Path.Combine(root, "package.tar");
            using (var tar = new TarWriter(File.Create(package)))
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "index.html")
                    { DataStream = new MemoryStream(Encoding.UTF8.GetBytes("deployed over SSH")) });
            var digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(package)));
            File.Move(package, Path.Combine(root, digest));

            HostCertificateReceipt? expired = null;
            HostCertificateReceipt? active = null;
            var trustHostCertificate = true;
            using var client = new HttpClient(new DeployIssuer(async (request, token) =>
            {
                var publicKey = HostCertificateAuthority.NormalizeEd25519Key(request.PublicKey)!;
                if (expired is null)
                {
                    expired = await authority.IssueDeployUserAsync(host, "runner-fixture", publicKey, login, job, token);
                    clock.SetUtcNow(now);
                }
                active = await authority.IssueDeployUserAsync(host, "runner-fixture", publicKey, login, job, token);
                return new(active.Certificate, active.Id, $"deploy:{job}:{active.Id}", active.ExpiresAt, login,
                    "localhost", 22, trustHostCertificate,
                    trustHostCertificate ? await authority.ReadPublicKeyAsync(token) : hostPublicKey,
                    await authority.ReadRevocationListAsync(token));
            })) { BaseAddress = new Uri("https://studio.test") };
            string identity;
            using (var session = new SshDeployCertificateSession(client, host, "fixture", job,
                Guid.NewGuid().ToString("N"), clock))
            {
                var step = new ProjectDeployStep("static-site", "site", host, null, null, null, [], [])
                    { Directory = declared };
                await executor.ExecuteAsync(host, step, "static@sha256:" + digest, root, new Dictionary<string, string>(),
                    _ => Task.CompletedTask, ct, credentials: session.OptionsAsync);
                Assert.Equal("deployed over SSH", File.ReadAllText(Path.Combine(deployed, "current", "index.html")));

                var options = await session.OptionsAsync(ct);
                identity = options[Array.IndexOf(options, "-i") + 1];
                var userCertificate = identity + "-cert.pub";
                var inspection = Run("-L", "-f", userCertificate);
                Assert.Contains($"deploy:{job}:{active!.Id}", inspection);
                Assert.Matches(@"Principals: *\r?\n +"
                    + Regex.Escape(login) + @"\r?\n +Critical Options:", inspection);
                Assert.Equal(TimeSpan.FromMinutes(5), active.ExpiresAt - active.IssuedAt);
                var connect = new[] { "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes" }
                    .Concat(proxyOptions).Concat(options).Concat([host, "true"]).ToArray();

                File.WriteAllText(userCertificate, expired!.Certificate);
                Assert.True(expired.ExpiresAt < now);
                var rejected = await ProcessRunner.RunAsync("ssh", connect, ct: ct);
                Assert.Equal(255, rejected.ExitCode);
                Assert.Contains("Permission denied (publickey)", rejected.StdErr);

                File.WriteAllText(userCertificate, active.Certificate);
                await authority.RevokeAsync(host, active.Id, ct);
                InstallKrl();
                Assert.Contains("REVOKED", Run("-Q", "-f", krl, userCertificate));
                rejected = await ProcessRunner.RunAsync("ssh", connect, ct: ct);
                Assert.Equal(255, rejected.ExitCode);
                Assert.Contains("Permission denied (publickey)", rejected.StdErr);
            }
            Assert.False(Directory.Exists(Path.GetDirectoryName(identity)));

            var baseOptions = new[] { "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes" };
            await authority.RevokeAsync(host, hostCertificate.Id, ct);
            using (var session = new SshDeployCertificateSession(client, host, "fixture", job,
                Guid.NewGuid().ToString("N"), clock))
            {
                var options = await session.OptionsAsync(ct);
                var rejected = await ProcessRunner.RunAsync("ssh", [.. baseOptions, .. proxyOptions, .. options, host, "true"], ct: ct);
                Assert.Equal(255, rejected.ExitCode);
                Assert.Contains("revoked", rejected.StdErr, StringComparison.OrdinalIgnoreCase);
            }

            trustHostCertificate = false;
            using (var fallback = new SshDeployCertificateSession(client, host, "fixture", job,
                Guid.NewGuid().ToString("N"), clock))
            {
                var options = await fallback.OptionsAsync(ct);
                var pinned = await ProcessRunner.RunAsync("ssh", [.. baseOptions, .. proxyOptions, .. options, host, "true"], ct: ct);
                Assert.Equal(0, pinned.ExitCode);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Break_glass_certificate_expires_at_the_window_end()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "window-ca-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var ca = Path.Combine(root, "ca");
            var user = Path.Combine(root, "user");
            Run("-q", "-t", "ed25519", "-N", "", "-f", ca);
            Run("-q", "-t", "ed25519", "-N", "", "-f", user);
            var tokenFile = Path.Combine(root, "token");
            File.WriteAllText(tokenFile, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HostCertificates:CaPrivateKeyFile"] = ca,
                ["HostCertificates:StateDirectory"] = Path.Combine(root, "state"),
                ["Operations:Url"] = "https://operations.example.test",
                ["Operations:ServiceTokenFile"] = tokenFile,
            }).Build();
            var now = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
            var clock = new FakeTimeProvider(now);
            var end = now.AddMinutes(2);
            var authority = new HostCertificateAuthority(configuration, new ClientFactory(new RevocationReceiver()), clock);
            var receipt = await authority.IssueAsync("sample-host", "operator-agent:sample/session:sample",
                File.ReadAllText(user + ".pub"), default, end);
            Assert.Equal(end, receipt.ExpiresAt);

            var cert = Path.Combine(root, "issued-cert.pub");
            File.WriteAllText(cert, receipt.Certificate);
            var inspection = Run("-L", "-f", cert);
            var validity = Regex.Match(inspection, @"Valid: from (\S+) to (\S+)");
            Assert.True(validity.Success, inspection);
            var actualEnd = DateTimeOffset.Parse(validity.Groups[2].Value,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeLocal);
            Assert.True(actualEnd <= end, inspection);
            Assert.True(actualEnd > now, inspection);
            Assert.True(actualEnd - DateTimeOffset.Parse(validity.Groups[1].Value,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeLocal) <= TimeSpan.FromMinutes(3), inspection);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Issued_certificate_expires_within_an_hour_and_revocation_is_published_as_a_host_krl()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "host-ca-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var ca = Path.Combine(root, "ca");
            var user = Path.Combine(root, "user");
            Run("-q", "-t", "ed25519", "-N", "", "-f", ca);
            Run("-q", "-t", "ed25519", "-N", "", "-f", user);
            var tokenFile = Path.Combine(root, "token");
            File.WriteAllText(tokenFile, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HostCertificates:CaPrivateKeyFile"] = ca,
                ["HostCertificates:StateDirectory"] = Path.Combine(root, "state"),
                ["Operations:Url"] = "http://127.0.0.1:5081",
                ["Operations:ServiceTokenFile"] = tokenFile,
            }).Build();
            var receiver = new RevocationReceiver();
            var authority = new HostCertificateAuthority(configuration, new ClientFactory(receiver),
                new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 12, 0, 0, TimeSpan.Zero)));
            var receipt = await authority.IssueAsync("host-a", "operator-agent:agent/session:session",
                File.ReadAllText(user + ".pub"), default);
            Assert.Equal(HostCertificateAuthority.PublicKeyFingerprint(File.ReadAllText(ca + ".pub")),
                File.ReadAllText(Path.Combine(root, "state", "ca-fingerprint")).Trim());
            var cert = Path.Combine(root, "issued-cert.pub");
            File.WriteAllText(cert, receipt.Certificate);
            var inspection = Run("-L", "-f", cert);
            Assert.Contains("force-command /usr/local/libexec/agent-operations-command", inspection);
            Assert.Contains("agent-operations", inspection);
            var validity = Regex.Match(inspection, @"Valid: from (\S+) to (\S+)");
            Assert.True(validity.Success, inspection);
            Assert.True(DateTime.Parse(validity.Groups[2].Value) - DateTime.Parse(validity.Groups[1].Value)
                <= TimeSpan.FromMinutes(60));
            Assert.True(receipt.ExpiresAt - receipt.IssuedAt <= TimeSpan.FromMinutes(60));
            Assert.True(receipt.Serial > 0);
            Assert.NotNull(receiver.Latest);

            await authority.RevokeAsync("host-a", receipt.Id, default);
            var krl = Path.Combine(root, "revoked.krl");
            File.WriteAllBytes(krl, Convert.FromBase64String(receiver.Latest!.Base64Krl));
            Assert.Equal(2, receiver.Latest.Version);
            Assert.Contains("REVOKED", Run("-Q", "-f", krl, cert));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string Run(params string[] args)
    {
        var start = new ProcessStartInfo("ssh-keygen") { UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0 || args[0] == "-Q", output);
        return output;
    }

    private sealed class RevocationReceiver : HttpMessageHandler
    {
        public HostRevocationList? Latest { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal("/api/operations/v1/certificates/revocations", request.RequestUri!.AbsolutePath);
            Latest = JsonSerializer.Deserialize<HostRevocationList>(await request.Content!.ReadAsStringAsync(ct), OperationsProtocol.Json);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    private sealed class ClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class DeployIssuer(Func<SshDeployCertificateRequest, CancellationToken, Task<SshDeployCertificate>> issue)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(SshDeployCredentials.IssuePath, request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadFromJsonAsync<SshDeployCertificateRequest>(ct);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(await issue(body!, ct)) };
        }
    }
}
