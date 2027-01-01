namespace AgentStudio.Security;

public sealed partial class AccessSecurityStore
{
    private const string UsageReaderTokenPrefix = "usr";

    public (UsageReaderToken Token, string Secret) CreateUsageReaderToken(string project, string? name, DateTime? expiresAt,
        string? createdBy) => CreateUsageReaderToken(project, name, expiresAt, createdBy, Guid.NewGuid());

    internal (UsageReaderToken Token, string Secret) CreateUsageReaderToken(string project, string? name, DateTime? expiresAt,
        string? createdBy, Guid tokenId)
    {
        var label = string.IsNullOrWhiteSpace(name) ? "usage-reader" : name.Trim();
        if (label.Length > 80) throw new SecurityOperationException(400, "invalid-name", "Token name must be at most 80 characters.");
        var now = Now;
        if (expiresAt is { } expiry && expiry.ToUniversalTime() <= now)
            throw new SecurityOperationException(400, "invalid-expiry", "Token expiry must be in the future.");
        var id = tokenId.ToString("N");
        var secret = Issued($"{UsageReaderTokenPrefix}.{id}.{PasswordSecretHasher.RandomToken()}");
        var token = new UsageReaderToken
        {
            Id = id, Name = label, Project = project, SecretHash = PasswordSecretHasher.HashSecret(secret), CreatedAt = now,
            CreatedBy = createdBy, ExpiresAt = expiresAt?.ToUniversalTime(),
        };
        lock (_gate)
        {
            var state = Copy(StateLocked());
            if (state.UsageReaderTokens.Any(item => item.Id == id))
                throw new SecurityOperationException(409, "usage-reader-already-issued", "This usage reader token has already been issued.");
            state.UsageReaderTokens.Add(token);
            SaveLocked(state);
        }
        return (token, secret);
    }

    public IReadOnlyList<UsageReaderToken> ListUsageReaderTokens()
    {
        lock (_gate) return StateLocked().UsageReaderTokens.OrderBy(item => item.CreatedAt).ToList();
    }

    public bool RevokeUsageReaderToken(string tokenId)
    {
        lock (_gate)
        {
            var state = Copy(StateLocked());
            var token = state.UsageReaderTokens.FirstOrDefault(item => item.Id == tokenId);
            if (token is null) return false;
            if (token.RevokedAt is null)
            {
                state.UsageReaderTokens[state.UsageReaderTokens.IndexOf(token)] = token with { RevokedAt = Now };
                SaveLocked(state);
            }
            return true;
        }
    }

    internal static bool IsUsageReaderBearer(string? bearer)
        => bearer?.StartsWith(UsageReaderTokenPrefix + ".", StringComparison.Ordinal) == true;

    internal UsageReaderToken? AuthenticateUsageReader(string? bearer)
    {
        if (!TryTokenParts(bearer, UsageReaderTokenPrefix, out var id)) return null;
        lock (_gate)
        {
            var token = StateLocked().UsageReaderTokens.FirstOrDefault(item => item.Id == id);
            return token is not null && token.RevokedAt is null && !(token.ExpiresAt <= Now)
                && PasswordSecretHasher.VerifySecret(bearer!, token.SecretHash) ? token : null;
        }
    }
}
