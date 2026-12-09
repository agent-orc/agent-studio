using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Secrets;

/// <summary>Installation-owned Vault settings, independent of editable scope bindings.</summary>
internal sealed class ControlPlaneSecretBackend
{
    internal static readonly string[] AppNames =
    [
        SecretAccessPolicy.GitHubAppPrivateKeyName,
        SecretAccessPolicy.GitHubAppClientSecretName,
        SecretAccessPolicy.GitHubPublishAppPrivateKeyName,
    ];

    private readonly SecretBackendBinding _binding;
    private readonly string _tokenFile;

    public ControlPlaneSecretBackend(IConfiguration configuration)
    {
        var url = configuration["Secrets:ControlPlane:VaultUrl"];
        var mount = configuration["Secrets:ControlPlane:VaultMount"];
        var tokenFile = configuration["Secrets:ControlPlane:VaultTokenFile"];
        if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps
            || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.Query.Length != 0)
            throw new InvalidOperationException("The control plane requires an HTTPS Vault endpoint without credentials, query, or fragment.");
        if (string.IsNullOrWhiteSpace(mount) || mount.Split('/').Any(segment => !SecretReference.IsValidName(segment) || segment is "." or ".."))
            throw new InvalidOperationException("The control plane requires a Vault KV v2 mount.");
        if (string.IsNullOrWhiteSpace(tokenFile) || !Path.IsPathFullyQualified(tokenFile))
            throw new InvalidOperationException("The control plane requires an absolute Vault token file path.");
        _tokenFile = tokenFile;
        _binding = new(SecretScope.Workspace.Key, "vault", endpoint.AbsoluteUri, mount, null, null, null);
    }

    public VaultKvSecretStore Open(HttpClient client, TimeProvider clock)
        => new(_binding, client, ReadCredentialAsync, clock);

    internal static async Task InitializeKeysAsync(IServiceProvider services, IConfiguration configuration)
    {
        var keys = services.GetRequiredService<IKeyEncryptionKeySource>();
        if (!SecurityProfiles.IsControlPlaneOnly(configuration)) return;
        if (!SecurityProfiles.IsNetworked(configuration))
            throw new InvalidOperationException("The control plane requires the networked security profile.");
        keys.Load(createIfMissing: false);
        await services.GetRequiredService<ScopedSecretStore>().VerifyControlPlanePlacementAsync(CancellationToken.None);
    }

    private async Task<string> ReadCredentialAsync(SecretBackendBinding _, CancellationToken ct)
    {
        string token;
        try
        {
            OwnerOnlyAccess.RejectForeignAccess(_tokenFile);
            token = (await File.ReadAllTextAsync(_tokenFile, ct)).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecretKeyUnavailableException)
        {
            throw new SecretBackendException("backend-credential-unavailable", "The control plane Vault credential file is unavailable or has unsafe permissions.");
        }
        if (token.Length == 0 || token.Any(char.IsWhiteSpace))
            throw new SecretBackendException("backend-credential-unavailable", "The control plane Vault credential file is invalid.");
        CredentialRedactor.RegisterLiteral(token);
        return token;
    }
}
