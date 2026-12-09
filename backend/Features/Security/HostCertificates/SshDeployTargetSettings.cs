using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Security;

/// <summary>Installation-owned settings. The repository and issuing runner cannot select a login or trust key.</summary>
internal sealed record SshDeployTargetSettings(string Login, string Address, int Port, bool TrustHostCertificate,
    string HostPublicKey)
{
    internal static string Mode(IConfiguration configuration, string hostId)
        => Target(configuration, hostId)["CredentialMode"] switch
        {
            null or SshDeployCredentials.StoredKey => SshDeployCredentials.StoredKey,
            SshDeployCredentials.Certificate => SshDeployCredentials.Certificate,
            _ => "invalid",
        };

    internal static SshDeployTargetSettings? Read(IConfiguration configuration, string hostId)
    {
        if (Mode(configuration, hostId) != SshDeployCredentials.Certificate) return null;
        var target = Target(configuration, hostId);
        var login = target["Login"];
        var address = target["Address"] ?? hostId;
        var port = 22;
        var trust = target["HostTrust"] ?? "certificate";
        var publicKey = HostCertificateAuthority.NormalizeEd25519Key(target["HostPublicKey"]);
        if (login is null or "root" or "agent-operations" || !Regex.IsMatch(login, @"\A[a-z_][a-z0-9_-]{0,31}\z")
            || configuration.GetSection("DeploySsh:Targets").GetChildren().Any(other =>
                !other.Key.Equals(hostId, StringComparison.OrdinalIgnoreCase)
                && other["CredentialMode"] == SshDeployCredentials.Certificate && other["Login"] == login)
            || Uri.CheckHostName(address) == UriHostNameType.Unknown
            || !address.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':')
            || target["Port"] is { } text && (!int.TryParse(text, out port) || port is < 1 or > 65535)
            || trust is not ("certificate" or "known-hosts") || publicKey is null)
            return null;
        return new(login, address, port, trust == "certificate", publicKey);
    }

    private static IConfigurationSection Target(IConfiguration configuration, string hostId)
        => configuration.GetSection("DeploySsh:Targets").GetSection(hostId);
}
