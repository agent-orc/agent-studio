using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.TaskServer;

namespace AgentStudio.Runtime;

/// <summary>
/// What the deploy service compares between the live and a new version to find
/// changes that need the Owner (AGT-5535). backend/Dockerfile stores the answer
/// as version-facts.json in the image, so that no container has to start.
/// Reader: deploy/compose/scripts/studio-deploy.
/// </summary>
public sealed record VersionFacts(IReadOnlyDictionary<string, int> Stores, string RoleCatalogue, string? SignInSources)
{
    public const string Command = "--version-facts";

    public static VersionFacts Current { get; } = new(
        new SortedDictionary<string, int>(StringComparer.Ordinal)
        {
            [nameof(TaskServerStore)] = TaskServerStore.CurrentSchemaVersion,
            [nameof(AttemptAuthorityService)] = AttemptAuthorityService.CurrentSchemaVersion,
        },
        Digest(DescribeRoles(IamPermissions.All, IamRoles.All)),
        typeof(VersionFacts).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "StudioSignInSources")?.Value);

    public string ToJson() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);

    /// <summary>One line per permission and role with everything that decides about a right. Display texts are left out.</summary>
    internal static IReadOnlyList<string> DescribeRoles(
        IEnumerable<PermissionDefinition> permissions, IEnumerable<RoleDefinition> roles)
        =>
        [
            .. permissions.Select(permission =>
                $"permission {permission.Name} level={permission.Level}"
                + $" unbound={IamPermissions.IsUnbound(permission.Name)}"
                + $" secondFactor={IamPermissions.RequiresSecondFactor(permission.Name)}"
                + $" environmentRead={IamPermissions.IsEnvironmentBindingRead(permission.Name)}")
                .Order(StringComparer.Ordinal),
            .. roles.Select(role =>
                $"role {role.Id} rank={role.Rank} legacy={IamRoles.LegacyRole(role.Id)}"
                + $" serviceAccounts={role.ServiceAccountBindable} users={role.UserBindable}"
                + $" scopes={string.Join(',', role.BindableScopes.Order())}"
                + $" permissions={string.Join(',', role.Permissions.Order(StringComparer.Ordinal))}")
                .Order(StringComparer.Ordinal),
        ];

    internal static string Digest(IEnumerable<string> lines)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
}
