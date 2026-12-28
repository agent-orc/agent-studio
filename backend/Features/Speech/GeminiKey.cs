using AgentStudio.Diagnostics;
using AgentStudio.Secrets;

namespace AgentStudio.Speech;

/// <summary>
/// The one Gemini key of the workspace. Every speech function reads it here;
/// the Owner stores it through the workspace secret routes under
/// <see cref="SecretAccessPolicy.GeminiApiKeyName"/>.
/// </summary>
public sealed class GeminiKey(ISecretProvider secrets)
{
    private static readonly SecretReference Reference = new(SecretScope.Workspace, SecretAccessPolicy.GeminiApiKeyName);

    /// <summary>The key for one audited purpose; null when none is stored or it is revoked.</summary>
    public async Task<string?> ReadAsync(string purpose, CancellationToken ct)
    {
        try { return (await secrets.GetForPlatformAsync(Reference, purpose, ct)).Value; }
        catch (Exception exception) when (exception is SecretNotFoundException or SecretRevokedException)
        {
            SilentCatch.Note(exception, "GeminiKey: no active key stored");
            return null;
        }
    }
}
