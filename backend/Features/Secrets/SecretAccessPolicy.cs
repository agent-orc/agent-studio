using System.Text.RegularExpressions;

namespace AgentStudio.Secrets;

public sealed record SecretAccessDecision(bool Allowed, string Code, string Reason)
{
    public static SecretAccessDecision Allow { get; } = new(true, "allowed", "allowed");
    public static SecretAccessDecision Deny(string code, string reason) => new(false, code, reason);
}

/// <summary>
/// Pure scope check for issuing a value to a workload. A workload reads the
/// workspace scope, its own project scope and, when it runs for an
/// environment, that environment's scope. Every workload reads only the names
/// it declares; a workload without a declaration reads none.
/// </summary>
public static partial class SecretAccessPolicy
{
    [GeneratedRegex("^[a-z][a-z0-9:._-]{0,63}$")]
    private static partial Regex PurposePattern();

    public static bool IsValidPurpose(string? purpose) => purpose is not null && PurposePattern().IsMatch(purpose);

    internal const string BenchUsageReaderPrefix = "bench-usage-reader-";

    public const string GitHubAppPrivateKeyName = "AGENT_STUDIO_GITHUB_APP_PRIVATE_KEY";
    public const string GitHubAppClientSecretName = "AGENT_STUDIO_GITHUB_APP_CLIENT_SECRET";
    public const string GitHubPublishAppPrivateKeyName = "AGENT_STUDIO_GITHUB_PUBLISH_APP_PRIVATE_KEY";
    public const string PushSigningKeyName = "AGENT_STUDIO_PUSH_SIGNING_KEY";
    public const string GitHubProvisioningTokenName = "AGENT_STUDIO_GITHUB_PROVISIONING_TOKEN";

    /// <summary>The Google Gemini key of the workspace, which every speech function uses.</summary>
    public const string GeminiApiKeyName = "gemini-api-key";

    /// <summary>
    /// Root material only the platform itself reads: the GitHub App key can mint a
    /// token for every repository. A workload never gets it, at any scope, since a
    /// deeper reference would inherit it from the workspace. The names say whose they
    /// are, so a project's own GITHUB_APP_ID or similar stays an ordinary secret.
    /// </summary>
    public static bool IsPlatformOnly(string? name)
        => name is GitHubAppPrivateKeyName or GitHubAppClientSecretName or GitHubPublishAppPrivateKeyName
            or GitHubProvisioningTokenName or PushSigningKeyName
            or "quality-studio/api-token" or "quality-studio/signing-key"
            || name?.StartsWith(BenchUsageReaderPrefix, StringComparison.OrdinalIgnoreCase) == true
                && Guid.TryParseExact(name[BenchUsageReaderPrefix.Length..], "N", out _);

    /// <summary>
    /// Workspace secrets the platform reads for itself. The Gemini key is not
    /// platform-only: its name is an ordinary one that a project may already use.
    /// </summary>
    public static bool IsPlatformReadable(string? name) => name == GeminiApiKeyName || IsPlatformOnly(name);

    public static SecretAccessDecision ForWorkload(SecretReference reference, SecretWorkload workload, string? purpose)
    {
        if (IsPlatformOnly(reference.Name))
            return SecretAccessDecision.Deny("platform-secret", "This secret belongs to the platform; no workload receives it.");
        if (!IsValidPurpose(purpose))
            return SecretAccessDecision.Deny("invalid-purpose", "A purpose is required: lowercase letters, digits, ':', '.', '_' or '-'.");
        if (string.IsNullOrWhiteSpace(workload.Project) || string.IsNullOrWhiteSpace(workload.Identity))
            return SecretAccessDecision.Deny("workload-unbound", "The workload is not bound to a project.");
        if (workload.DeclaredNames is not { } declared)
            return SecretAccessDecision.Deny("workload-undeclared", "The workload declares no secret names.");
        if (!declared.Contains(reference.Name, StringComparer.Ordinal))
            return SecretAccessDecision.Deny("reference-not-declared", $"The workload does not declare '{reference.Name}'.");
        if (workload.DeclaredReferences is { } bindings
            && (!bindings.TryGetValue(reference.Name, out var bound) || bound != reference.ToString()))
            return SecretAccessDecision.Deny("reference-not-bound", "The deploy job has no binding for this reference.");

        var scope = reference.Scope;
        if (scope.Kind == SecretScopeKind.Workspace) return SecretAccessDecision.Allow;
        if (!workload.OwnsProject(scope.Project))
            return SecretAccessDecision.Deny("project-scope-denied", "The reference belongs to another project.");
        if (scope.Kind == SecretScopeKind.Project) return SecretAccessDecision.Allow;
        if (workload.Environment is null)
            return SecretAccessDecision.Deny("environment-scope-denied", "The workload does not run for an environment.");
        return string.Equals(scope.Environment, workload.Environment, StringComparison.Ordinal)
            ? SecretAccessDecision.Allow
            : SecretAccessDecision.Deny("environment-scope-denied", "The reference belongs to another environment.");
    }
}

/// <summary>
/// Pure management rights of a human. Owners and operators write; the
/// workspace scope needs access to every project. Viewers and the Product
/// role read metadata only. Nobody reads a value back.
/// </summary>
public static class SecretManagementPolicy
{
    public static SecretAccessDecision CanWrite(string? role, bool unrestrictedProjects, SecretScope scope, bool projectMember)
    {
        if (role is not ("owner" or "operator"))
            return SecretAccessDecision.Deny("role-denied", "Owner or operator role is required to change secrets.");
        if (scope.Kind == SecretScopeKind.Workspace)
            return unrestrictedProjects
                ? SecretAccessDecision.Allow
                : SecretAccessDecision.Deny("project-scope-denied", "Workspace secrets need access to every project.");
        return projectMember
            ? SecretAccessDecision.Allow
            : SecretAccessDecision.Deny("project-scope-denied", "This account is not a member of the project.");
    }

    public static bool CanSeeMetadata(SecretScope scope, bool unrestrictedProjects, Func<string, bool> projectMember)
        => unrestrictedProjects || scope.Kind == SecretScopeKind.Workspace || projectMember(scope.Project!);
}
