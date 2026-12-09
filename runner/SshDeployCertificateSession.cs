using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>One ephemeral key per claimed SSH job. Refresh the certificate before opening a late connection.</summary>
internal sealed class SshDeployCertificateSession(HttpClient client, string hostId, string project, string jobId,
    string leaseToken, TimeProvider clock) : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("studio-deploy-ssh-");
    private SshDeployCertificate? current;
    private string? publicKey;

    internal async Task<string[]> OptionsAsync(CancellationToken ct)
    {
        var identity = Path.Combine(directory.FullName, "identity");
        var certificate = Path.Combine(directory.FullName, "identity-cert.pub");
        var knownHosts = Path.Combine(directory.FullName, "known_hosts");
        var revoked = Path.Combine(directory.FullName, "revoked.krl");
        if (publicKey is null)
        {
            var result = await ProcessRunner.RunAsync("ssh-keygen", ["-q", "-t", "ed25519", "-N", "", "-C", "", "-f", identity],
                ct: ct);
            if (result.ExitCode != 0) throw new InvalidOperationException("SSH deploy key generation failed.");
            publicKey = await File.ReadAllTextAsync(identity + ".pub", ct);
        }

        if (current is null || current.ExpiresAt <= clock.GetUtcNow().AddSeconds(30))
        {
            using var response = await client.PostAsJsonAsync(SshDeployCredentials.IssuePath,
                new SshDeployCertificateRequest(project, jobId, leaseToken, publicKey), ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"SSH deploy certificate request failed ({(int)response.StatusCode}).");
            SshDeployCertificate? issued;
            try { issued = await response.Content.ReadFromJsonAsync<SshDeployCertificate>(cancellationToken: ct); }
            catch (JsonException) { throw new InvalidDataException("Studio returned invalid SSH deploy certificate data."); }
            if (issued is null || issued.ExpiresAt <= clock.GetUtcNow() || issued.Port is < 1 or > 65535
                || string.IsNullOrEmpty(issued.Login) || string.IsNullOrEmpty(issued.Address)
                || !PublicLine(issued.Certificate, "ssh-ed25519-cert-v01@openssh.com ")
                || !PublicLine(issued.HostTrustKey, "ssh-ed25519 "))
                throw new InvalidDataException("Studio returned invalid SSH deploy certificate data.");
            if (string.IsNullOrEmpty(issued.RevocationList))
                throw new InvalidDataException("Studio returned no SSH key revocation list.");
            byte[] revocations;
            try { revocations = Convert.FromBase64String(issued.RevocationList); }
            catch (FormatException) { throw new InvalidDataException("Studio returned an invalid SSH key revocation list."); }
            if (!revocations.AsSpan().StartsWith("SSHKRL\n\0"u8))
                throw new InvalidDataException("Studio returned an invalid SSH key revocation list.");
            await File.WriteAllTextAsync(certificate, issued.Certificate.Trim() + "\n", ct);
            var marker = issued.TrustHostCertificate ? "@cert-authority " : "";
            await File.WriteAllTextAsync(knownHosts, marker + hostId + " " + issued.HostTrustKey.Trim() + "\n", ct);
            await File.WriteAllBytesAsync(revoked, revocations, ct);
            current = issued;
        }

        // Ignore system and user config, including default identities, agents and multiplexed sessions.
        return ["-F", "none", "-i", identity, "-o", FileOption("CertificateFile", certificate),
            "-o", "IdentitiesOnly=yes", "-o", "IdentityAgent=none", "-o", "PreferredAuthentications=publickey",
            "-o", "GlobalKnownHostsFile=none", "-o", FileOption("UserKnownHostsFile", knownHosts),
            "-o", FileOption("RevokedHostKeys", revoked), "-o", "HostKeyAlias=" + hostId, "-o", "CheckHostIP=no",
            "-o", "HostKeyAlgorithms=" + (current.TrustHostCertificate ? "ssh-ed25519-cert-v01@openssh.com" : "ssh-ed25519"),
            "-o", "HostName=" + current.Address, "-o", "Port=" + current.Port, "-o", "User=" + current.Login];
    }

    private static bool PublicLine(string? value, string prefix) => value is not null
        && value.StartsWith(prefix, StringComparison.Ordinal) && !value.TrimEnd().Any(char.IsControl);

    private static string FileOption(string name, string path)
        => name + "=\"" + path.Replace("\\", "/", StringComparison.Ordinal)
            .Replace("%", "%%", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    public void Dispose() => directory.Delete(recursive: true);
}
