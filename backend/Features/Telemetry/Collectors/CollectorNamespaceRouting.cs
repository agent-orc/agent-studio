using System.Text;
using System.Text.RegularExpressions;

namespace AgentStudio.Telemetry;

internal static partial class CollectorNamespaceRouting
{
    public const string NamespaceAttribute = "k8s.namespace.name";
    public const string MissingNamespace = "(missing or invalid)";

    [GeneratedRegex(@"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex DnsLabel();

    public static bool IsLabel(string? value) => value is { Length: > 0 and <= 63 } && DnsLabel().IsMatch(value);

    public static (List<TelemetryIngestBatch> Batches, long Unmapped) Route(string cluster,
        IReadOnlyList<MetricSample> points, IReadOnlyDictionary<string, TelemetryEnvironmentKey> destinations)
    {
        var routed = new List<TelemetryIngestBatch>();
        var unknown = new Dictionary<string, int>(StringComparer.Ordinal);
        long unmapped = 0;
        var mapped = new Dictionary<TelemetryEnvironmentKey, List<MetricSample>>();
        foreach (var point in points)
        {
            var ns = IsLabel(point.ResourceNamespace) ? point.ResourceNamespace! : MissingNamespace;
            if (destinations.TryGetValue(ns, out var environment))
            {
                if (!mapped.TryGetValue(environment, out var metrics)) mapped[environment] = metrics = [];
                metrics.Add(point);
            }
            else if (!point.DerivedFromDataPoint)
            {
                unknown[ns] = unknown.GetValueOrDefault(ns) + 1;
                unmapped++;
            }
        }
        foreach (var (environment, metrics) in mapped)
        {
            // Charge each copy of an attribute set independently across destination batches.
            var stored = metrics.Sum(point => 192L + point.Attributes.JsonBytes
                + Encoding.UTF8.GetByteCount(point.Name) + Encoding.UTF8.GetByteCount(point.Unit));
            routed.Add(new(environment, metrics, [], stored * 2, stored));
        }
        if (unknown.Count > 0)
            routed.Add(new(new("", cluster), [], [], unknown.Count * 256L, unknown.Count * 256L) { UnmappedNamespaces = unknown });
        return (routed, unmapped);
    }
}
