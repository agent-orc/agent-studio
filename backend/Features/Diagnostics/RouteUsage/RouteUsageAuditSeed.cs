using System.Globalization;
using AgentStudio.Security;

namespace AgentStudio.Diagnostics;

/// <summary>
/// The one-time import of the control-plane audit log into the route counter
/// (AGT-4739). The log records every API-token, service-account and operator
/// session call as <c>METHOD /path</c> with its status since 04.11.2026; this
/// maps each such entry before the counter started to its route template, so
/// the first report covers token callers from then on. Entries the host can no
/// longer route are only counted, never stored with their path.
/// </summary>
public static class RouteUsageAuditSeed
{
    public static (RouteUsageSeedInfo Info, IReadOnlyList<RouteUsageSeedCall> Calls) Read(
        string auditFile, RouteTemplateResolver resolver, DateTime before, DateTime now)
    {
        var calls = new List<RouteUsageSeedCall>();
        long entries = 0, unmatched = 0;
        DateTime? earliest = null;
        if (File.Exists(auditFile))
        {
            using var stream = new FileStream(auditFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (ControlPlaneAuditLog.Parse(line) is not { } entry || entry.At >= before) continue;
                if (CallerClass(entry.Stream) is not { } callerClass) continue;
                if (!TrySplit(entry.Operation, out var method, out var path)) continue;
                entries++;
                if (earliest is null || entry.At < earliest) earliest = entry.At;
                var template = resolver.Resolve(method, path);
                if (template is null)
                {
                    unmatched++;
                    continue;
                }
                var status = int.TryParse(entry.Outcome, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) ? code : 0;
                calls.Add(new RouteUsageSeedCall(method, template, callerClass, status, entry.At));
            }
        }
        return (new RouteUsageSeedInfo(now, before, entries, calls.Count, unmatched, earliest), calls);
    }

    /// <summary>The caller class of an audit stream that records HTTP calls; null for every other stream.</summary>
    internal static string? CallerClass(string stream) => stream switch
    {
        ControlPlaneAuditStreams.OperatorAgent => RouteUsageCallerClasses.OperatorTool,
        ControlPlaneAuditStreams.ApiToken or ControlPlaneAuditStreams.ServiceAccount => RouteUsageCallerClasses.Token,
        _ => null,
    };

    private static bool TrySplit(string operation, out string method, out string path)
    {
        method = path = "";
        var space = operation.IndexOf(' ', StringComparison.Ordinal);
        if (space <= 0 || space == operation.Length - 1 || operation[space + 1] != '/') return false;
        method = operation[..space].ToUpperInvariant();
        path = operation[(space + 1)..];
        var query = path.IndexOf('?', StringComparison.Ordinal);
        if (query >= 0) path = path[..query];
        return method.All(char.IsAsciiLetterUpper);
    }
}
