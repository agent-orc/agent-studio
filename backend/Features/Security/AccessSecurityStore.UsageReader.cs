namespace AgentStudio.Security;

public sealed partial class AccessSecurityStore
{
    private const string UsageReaderPrefix = "usr";

    internal static bool IsUsageReaderBearer(string? bearer)
        => bearer?.StartsWith(UsageReaderPrefix + ".", StringComparison.OrdinalIgnoreCase) == true;

    public (UsageReaderToken Token, string Secret) CreateUsageReaderToken(
        string projectId, string projectName, string? name, DateTime? expiresAt, string? createdBy)
    {
        var label = name?.Trim();
        if (string.IsNullOrEmpty(label) || label.Length > 80)
            throw new SecurityOperationException(400, "invalid-name", "Token name must have 1 to 80 characters.");
        var now = Now;
        if (expiresAt?.ToUniversalTime() <= now)
            throw new SecurityOperationException(400, "invalid-expiry", "Token expiry must be in the future.");
        var id = Guid.NewGuid().ToString("N");
        var secret = Issued($"{UsageReaderPrefix}.{id}.{PasswordSecretHasher.RandomToken()}");
        var token = new UsageReaderToken
        {
            Id = id, Name = label, ProjectId = projectId, ProjectName = projectName,
            SecretHash = PasswordSecretHasher.HashSecret(secret), CreatedAt = now,
            ExpiresAt = expiresAt?.ToUniversalTime(), CreatedBy = createdBy,
        };
        lock (_gate)
        {
            var next = Copy(StateLocked());
            next.UsageReaderTokens.Add(token);
            SaveLocked(next);
        }
        return (token, secret);
    }

    public IReadOnlyList<UsageReaderToken> ListUsageReaderTokens()
    {
        lock (_gate) return StateLocked().UsageReaderTokens.ToArray();
    }

    public bool RevokeUsageReaderToken(string id)
    {
        lock (_gate)
        {
            var next = Copy(StateLocked());
            var index = next.UsageReaderTokens.FindIndex(token => token.Id == id);
            if (index < 0) return false;
            if (next.UsageReaderTokens[index].RevokedAt is null)
            {
                next.UsageReaderTokens[index] = next.UsageReaderTokens[index] with { RevokedAt = Now };
                SaveLocked(next);
            }
            return true;
        }
    }

    public UsageReaderToken? AuthenticateUsageReader(string? bearer)
    {
        if (!TryTokenParts(bearer, UsageReaderPrefix, out var id)) return null;
        lock (_gate)
        {
            var token = StateLocked().UsageReaderTokens.FirstOrDefault(item => item.Id == id);
            return token is not null && token.RevokedAt is null && !(token.ExpiresAt <= Now)
                && PasswordSecretHasher.VerifySecret(bearer!, token.SecretHash) ? token : null;
        }
    }
}
