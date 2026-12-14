namespace AgentStudio.TaskServer.Contracts;

public static class SshDeployCredentials
{
    public const string Certificate = "certificate";
    public const string StoredKey = "stored-key";
    public const string CertificateCapability = "ssh-deploy-certificate-v1";
    public const string IssuePath = "/api/runner/workload-identity/ssh-certificate";
}

public sealed record SshDeployCertificateRequest(string? Project, string? JobId, string? LeaseToken, string? PublicKey);

public sealed record SshDeployCertificate(string Certificate, string Id, string KeyId, DateTimeOffset ExpiresAt,
    string Login, string Address, int Port, bool TrustHostCertificate, string HostTrustKey, string RevocationList);
