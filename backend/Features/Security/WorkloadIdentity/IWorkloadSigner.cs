namespace AgentStudio.Security;

public sealed record WorkloadPublicKey(string Kid, string Alg, string N, string E)
{
    public string Kty => "RSA";
    public string Use => "sig";
}

public sealed record WorkloadSignature(string Token, string KeyId);

/// <summary>Owns signing and published key custody. Implementations keep private material behind this boundary.</summary>
public interface IWorkloadSigner
{
    string InstallationId { get; }
    IReadOnlyList<WorkloadPublicKey> GetPublicKeys();
    WorkloadSignature Sign(byte[] payload, DateTimeOffset expiresAt);
}
