using AgentStudio.Telemetry;

namespace AgentStudio.Security;

internal sealed record TelemetryCollectorCredential(string Cluster, string SecretHash);
internal sealed record TelemetryNamespaceMapping(string Cluster, string Namespace, string Project, string Environment);

public sealed partial class AccessSecurityStore
{
    private const string CollectorPrefix = "otc";

    internal static bool IsTelemetryCollectorBearer(string? bearer)
        => bearer?.StartsWith(CollectorPrefix + ".", StringComparison.Ordinal) == true;

    internal string RotateTelemetryCollector(string cluster)
    {
        var secret = Issued($"{CollectorPrefix}.{cluster}.{PasswordSecretHasher.RandomToken()}");
        var credential = new TelemetryCollectorCredential(cluster, PasswordSecretHasher.HashSecret(secret));
        lock (_gate)
        {
            var state = Copy(StateLocked());
            SaveLocked(state with { TelemetryCollectors = [.. state.TelemetryCollectors.Where(item => item.Cluster != cluster), credential] });
        }
        return secret;
    }

    internal bool RevokeTelemetryCollector(string cluster)
    {
        lock (_gate)
        {
            var state = Copy(StateLocked());
            var active = state.TelemetryCollectors.Where(item => item.Cluster != cluster).ToList();
            if (active.Count == state.TelemetryCollectors.Count) return false;
            SaveLocked(state with { TelemetryCollectors = active });
            return true;
        }
    }

    internal string? AuthenticateTelemetryCollector(string? bearer)
    {
        if (!TryTokenParts(bearer, CollectorPrefix, out var cluster)) return null;
        lock (_gate)
        {
            var credential = StateLocked().TelemetryCollectors.FirstOrDefault(item => item.Cluster == cluster);
            return credential is not null && PasswordSecretHasher.VerifySecret(bearer!, credential.SecretHash)
                ? credential.Cluster : null;
        }
    }

    internal (string[] Active, TelemetryNamespaceMapping[] Mappings) TelemetryCollectorConfiguration()
    {
        lock (_gate)
        {
            var state = Copy(StateLocked());
            return (state.TelemetryCollectors.Select(item => item.Cluster).ToArray(),
                state.TelemetryNamespaceMappings.Select(mapping => mapping with
                {
                    Project = _secretProjectKeys.DisplayName(mapping.Project)
                }).ToArray());
        }
    }

    internal IReadOnlyDictionary<string, TelemetryEnvironmentKey> TelemetryMappings(string cluster, IReadOnlySet<string?> namespaces)
    {
        lock (_gate)
            return StateLocked().TelemetryNamespaceMappings.Where(item => item.Cluster == cluster && namespaces.Contains(item.Namespace))
                .ToDictionary(item => item.Namespace,
                    item => new TelemetryEnvironmentKey(_secretProjectKeys.DisplayName(item.Project), item.Environment),
                    StringComparer.Ordinal);
    }

    internal void SetTelemetryMapping(string cluster, string @namespace, TelemetryEnvironmentKey? target)
    {
        lock (_gate)
        {
            var state = Copy(StateLocked());
            var mappings = state.TelemetryNamespaceMappings.Where(item => item.Cluster != cluster || item.Namespace != @namespace).ToList();
            if (target is not null)
                mappings.Add(new(cluster, @namespace, _secretProjectKeys.Canonical(target.Project), target.Environment));
            SaveLocked(state with { TelemetryNamespaceMappings = mappings });
        }
    }
}
