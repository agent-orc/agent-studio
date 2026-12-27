using System.Globalization;
using System.Text;
using AgentStudio.Host;

namespace AgentStudio.Diagnostics;

/// <summary>
/// Routes the report marks as used even without counts (AGT-4739).
/// <see cref="StudioOpRoutes"/> are the routes <c>tools/studio-op</c> calls by
/// name, as <c>docs/operations/route-usage.md</c> (Routes named by studio-op)
/// lists them, a superset of the routes its command tables in
/// <c>docs/operations/setup/studio-op.md</c> name; operators call some of them only rarely.
/// <see cref="V1AliasShapes"/> are one versioned request per shape
/// <see cref="StudioV1LegacyRouteAlias"/> rewrites; the report resolves each
/// through the alias itself, so the marked legacy templates follow the alias.
/// Ids in the sample paths are placeholders in the shape the route constraint accepts.
/// </summary>
public static class RouteUsageMarks
{
    public static readonly IReadOnlyList<(string Method, string Path)> StudioOpRoutes =
    [
        ("POST", "/api/auth/operator-sign-in"),
        ("POST", "/api/auth/operator-sign-in/poll"),
        ("GET", "/api/auth/operator-session/status"),
        ("POST", "/api/auth/operator-session/renew"),
        ("GET", "/api/operator/access"),
        ("POST", "/api/auth/operator-session/batches"),
        ("GET", "/api/auth/operator-session/batches/b1"),
        ("GET", "/api/operator/decisions"),
        ("GET", "/api/operator/decisions/stream"),
        ("GET", "/api/watch-paths"),
        ("POST", "/api/operator/watcher/lease"),
        ("POST", "/api/operator/watcher/lease/l1/heartbeat"),
        ("DELETE", "/api/operator/watcher/lease/l1"),
        ("GET", "/api/operator/batch-triage"),
        ("POST", "/api/projects/p1/batch-gate/members/AGT-1/eject"),
        ("GET", "/api/projects/p1/batch-gate/state"),
        ("GET", "/api/tasks/grouped"),
        ("GET", "/api/tasks/archive"),
        ("POST", "/api/tasks"),
        ("GET", "/api/tasks/AGT-1"),
        ("GET", "/api/tasks/AGT-1/review-projection"),
        ("POST", "/api/tasks/AGT-1/attention"),
        ("POST", "/api/tasks/AGT-1/continue"),
        ("POST", "/api/tasks/AGT-1/move"),
        ("PUT", "/api/tasks/AGT-1/title"),
        ("PUT", "/api/tasks/AGT-1/references"),
        ("GET", "/api/tasks/ready-queue"),
        ("POST", "/api/tasks/reorder"),
        ("GET", "/api/attempts/tasks/AGT-1"),
        ("POST", "/api/tasks/AGT-1/stop"),
        ("POST", "/api/tasks/AGT-1/park"),
        ("POST", "/api/tasks/AGT-1/unpark"),
        ("PUT", "/api/tasks/AGT-1/files/prompt.md"),
        ("PUT", "/api/tasks/AGT-1/summary"),
        ("PUT", "/api/tasks/AGT-1/short-version"),
        ("PUT", "/api/tasks/AGT-1/route"),
        ("PUT", "/api/tasks/AGT-1/exclusive"),
        ("PUT", "/api/tasks/AGT-1/improvement"),
        ("DELETE", "/api/tasks/AGT-1/improvement"),
        ("POST", "/api/tasks/AGT-1/prompt/append"),
        ("PUT", "/api/tasks/AGT-1/cli-type"),
        ("PUT", "/api/tasks/AGT-1/model"),
        ("DELETE", "/api/tasks/AGT-1"),
        ("DELETE", "/api/tasks/AGT-1/dispatch-rejection"),
        ("GET", "/api/operator/log"),
        ("POST", "/api/operator/log"),
        ("GET", "/api/operator/capacity"),
        ("GET", "/api/operator/coding-capacity"),
        ("GET", "/api/operator/claim-decisions"),
        ("GET", "/api/operator/backups"),
        ("GET", "/api/security/posture"),
        ("GET", "/api/model-selection/policy"),
        ("GET", "/api/model-selection/drill"),
        ("DELETE", "/api/model-selection/policy/provider-preference"),
        ("POST", "/api/projects/p1/step-routes"),
        ("GET", "/api/projects/p1/step-routes"),
        ("POST", "/api/projects/p1/step-routes/sr-1/undo"),
        ("POST", "/api/projects/p1/operator-admission/route-change/requests"),
        ("GET", "/api/projects/p1/operator-admission/route-change/requests/00000000-0000-0000-0000-000000000001"),
        ("POST", "/api/projects/p1/operator-admission/route-change/requests/00000000-0000-0000-0000-000000000001/apply"),
        ("POST", "/api/projects/p1/operator-admission/route-change/requests/00000000-0000-0000-0000-000000000001/extend"),
        ("POST", "/api/projects/p1/operator-admission/route-change/requests/00000000-0000-0000-0000-000000000001/undo"),
        ("GET", "/api/operator/preflight/restart"),
        ("GET", "/api/operator/preflight/deploy"),
        ("POST", "/api/projects/p1/develop-check/lift-environment-stop"),
        ("POST", "/api/projects/p1/develop-check/fresh-run"),
        ("POST", "/api/operator/deploy/plan"),
        ("POST", "/api/operator/deploy/integration-switch-window"),
        ("GET", "/api/clients"),
        ("GET", "/api/operator/hosts"),
        ("GET", "/api/operator/runtime-compatibility/readers"),
        ("POST", "/api/clients/c1/drain"),
        ("GET", "/api/clients/c1/drain-status"),
        ("POST", "/api/clients/c1/resume"),
        ("PUT", "/api/clients/c1/runner-capacity"),
        ("POST", "/api/clients/c1/capabilities/reprobe"),
        ("GET", "/api/magazine/workspace:w1/s1"),
        ("PUT", "/api/magazine/workspace:w1/s1"),
        // AGT-4761: studio-op doc.
        ("GET", "/api/dossiers/kinds"),
        ("GET", "/api/workbenches"),
        ("GET", "/api/projects/p1/dossiers/d1"),
        ("DELETE", "/api/projects/p1/dossiers/d1"),
        ("POST", "/api/projects/p1/dossiers"),
        ("PUT", "/api/projects/p1/dossiers/d1/page"),
        ("PUT", "/api/projects/p1/dossiers/d1/fields"),
        ("POST", "/api/projects/p1/dossiers/d1/move"),
        ("POST", "/api/projects/p1/dossiers/d1/decisions"),
        ("GET", "/api/projects/p1/goals"),
        ("POST", "/api/projects/p1/goals"),
        ("GET", "/api/projects/p1/goals/AGT-G1"),
        ("PUT", "/api/projects/p1/goals/AGT-G1"),
        ("POST", "/api/projects/p1/goals/AGT-G1/move"),
        ("POST", "/api/projects/p1/goals/AGT-G1/continue-as-guardrail"),
        ("PUT", "/api/projects/p1/goals/AGT-G1/governance"),
        ("POST", "/api/projects/p1/goals/AGT-G1/journal"),
        ("POST", "/api/projects/p1/goals/AGT-G1/milestones"),
        ("PUT", "/api/projects/p1/goals/AGT-G1/milestones/M1"),
        ("POST", "/api/projects/p1/goals/AGT-G1/milestones/M1/criteria/C1"),
        ("POST", "/api/projects/p1/goals/AGT-G1/milestones/M1/move"),
        ("POST", "/api/projects/p1/goals/AGT-G1/milestones/M1/reach"),
        ("POST", "/api/projects/p1/goals/AGT-G1/milestones/M1/miss"),
        ("GET", "/api/projects/p1/workbenches"),
        ("PUT", "/api/projects/p1/workbenches/w1/goals"),
    ];

    public static readonly IReadOnlyList<(string Method, string Path)> V1AliasShapes =
    [
        ("GET", "/api/v1/studio/auth/status"),
        ("POST", "/api/v1/studio/auth/bootstrap"),
        ("POST", "/api/v1/studio/auth/login"),
        ("POST", "/api/v1/studio/auth/logout"),
        ("POST", "/api/v1/studio/auth/change-password"),
        ("POST", "/api/v1/studio/auth/invite/accept"),
        ("GET", "/api/v1/studio/auth/invite/preview"),
        ("GET", "/api/v1/studio/board"),
        ("POST", "/api/v1/studio/tasks"),
        ("GET", "/api/v1/workspaces"),
        ("POST", "/api/v1/workspaces"),
        ("GET", "/api/v1/projects"),
        ("POST", "/api/v1/projects"),
        ("GET", "/api/v1/projects/-/tasks/AGT-1"),
        ("DELETE", "/api/v1/projects/-/tasks/AGT-1"),
        ("POST", "/api/v1/projects/-/tasks/AGT-1/continue"),
        ("POST", "/api/v1/projects/-/tasks/AGT-1/move"),
        ("POST", "/api/v1/projects/-/tasks/AGT-1/move-to-top"),
        ("POST", "/api/v1/projects/-/tasks/AGT-1/preview-feedback"),
        ("POST", "/api/v1/projects/-/tasks/AGT-1/start"),
        ("POST", "/api/v1/projects/-/tasks/AGT-1/stop"),
        ("PUT", "/api/v1/projects/-/tasks/AGT-1/state"),
        ("PUT", "/api/v1/projects/-/tasks/AGT-1/magazine-deliverable"),
        ("POST", "/api/v1/projects/-/tasks/AGT-1/magazine-deliverable/preview"),
        ("GET", "/api/v1/studio/orchestrator/context/global"),
        ("GET", "/api/v1/studio/orchestrator/context/project:P1"),
        ("GET", "/api/v1/studio/orchestrator/context/task:P1/AGT-1"),
        ("POST", "/api/v1/studio/orchestrator/context/global/refresh"),
        ("POST", "/api/v1/studio/orchestrator/context/project:P1/refresh"),
        ("POST", "/api/v1/studio/orchestrator/context/task:P1/AGT-1/refresh"),
        ("GET", "/api/v1/studio/orchestrator/sessions"),
        ("POST", "/api/v1/studio/orchestrator/sessions/archive"),
        ("POST", "/api/v1/studio/orchestrator/sessions/workbench:P1/wb-1/turns"),
        ("GET", "/api/v1/studio/runner/status"),
        ("GET", "/api/v1/studio/runner/project:P1/orchestrator-chat"),
        ("POST", "/api/v1/studio/runner/project:P1/orchestrator-chat"),
        ("GET", "/api/v1/studio/runner/project:P1/orchestrator-chat/attachments/a.png"),
        ("GET", "/hubs/v1/studio"),
        ("POST", "/hubs/v1/studio/negotiate"),
    ];
}

/// <summary>Joins the stored counts with this host's routes and marks into the Owner's report (AGT-4739).</summary>
public sealed class RouteUsageReportBuilder(RouteUsageStore store, RouteTemplateResolver resolver, IConfiguration configuration, TimeProvider clock)
{
    public RouteUsageReport Build(bool unusedOnly)
    {
        var document = store.Snapshot();
        var standalone = TaskServerPlaneProxy.IsConfigured(configuration);
        var studioOp = Resolved(RouteUsageMarks.StudioOpRoutes);
        var alias = Resolved(RouteUsageMarks.V1AliasShapes
            .Select(shape => (shape.Method, StudioV1LegacyRouteAlias.Resolve(shape.Method, shape.Path, standalone)?.Path))
            .Where(shape => shape.Path is not null)
            .Select(shape => (shape.Method, shape.Path!)));

        var definitions = resolver.Routes();
        var rows = new Dictionary<(string Method, string Template), List<RouteUsageRecord>>();
        foreach (var definition in definitions) rows[(definition.Method, definition.Template)] = [];
        var registered = rows.Keys.ToHashSet();
        foreach (var record in document.Routes)
        {
            var key = (record.Method, record.Template);
            if (!rows.ContainsKey(key) && rows.ContainsKey(("*", record.Template))) key = ("*", record.Template);
            if (!rows.TryGetValue(key, out var list)) rows[key] = list = [];
            list.Add(record);
        }

        var result = rows
            .Select(row => Row(row.Key.Method, row.Key.Template, registered.Contains(row.Key), row.Value,
                Marked(studioOp, row.Key), Marked(alias, row.Key)))
            .OrderBy(row => row.Template, StringComparer.Ordinal)
            .ThenBy(row => row.Method, StringComparer.Ordinal)
            .ToList();
        var unused = result.Where(row => row.Unused).ToList();
        var summary = new RouteUsageSummary(result.Count, unused.Count,
            unused.Count(row => row.StudioOp), unused.Count(row => row.V1Alias),
            unused.Count(row => !row.StudioOp && !row.V1Alias));
        var earliest = document.Seed?.EarliestAt is { } seeded && seeded < document.CountingSince ? seeded : document.CountingSince;
        return new RouteUsageReport(clock.GetUtcNow().UtcDateTime, document.CountingSince, earliest,
            (int)RouteUsageStore.DailyRetention.TotalDays, document.Seed, document.DroppedRequests,
            RouteUsageCallerClasses.All, summary, unusedOnly ? unused : result);
    }

    public static string Csv(RouteUsageReport report)
    {
        var text = new StringBuilder();
        var header = new List<string> { "method", "template", "registered", "studio_op", "v1_alias", "unused", "total", "via_alias", "last_seen_at" };
        header.AddRange(RouteUsageCallerClasses.All);
        header.AddRange(RouteUsageCallerClasses.All.Select(name => name + "_last_seen_at"));
        text.AppendJoin(',', header).Append('\n');
        foreach (var row in report.Routes)
        {
            var cells = new List<string>
            {
                row.Method, row.Template, Flag(row.Registered), Flag(row.StudioOp), Flag(row.V1Alias), Flag(row.Unused),
                row.Total.ToString(CultureInfo.InvariantCulture), row.ViaAlias.ToString(CultureInfo.InvariantCulture), Time(row.LastSeenAt),
            };
            cells.AddRange(RouteUsageCallerClasses.All.Select(name => row.Classes[name].Count.ToString(CultureInfo.InvariantCulture)));
            cells.AddRange(RouteUsageCallerClasses.All.Select(name => Time(row.Classes[name].LastSeenAt)));
            text.AppendJoin(',', cells.Select(Escape)).Append('\n');
        }
        return text.ToString();
    }

    private HashSet<(string Method, string Template)> Resolved(IEnumerable<(string Method, string Path)> requests)
        => requests
            .Select(request => (request.Method, Template: resolver.Resolve(request.Method, request.Path)))
            .Where(request => request.Template is not null)
            .Select(request => (request.Method, request.Template!))
            .ToHashSet();

    private static bool Marked(HashSet<(string Method, string Template)> marks, (string Method, string Template) key)
        => key.Method == "*" ? marks.Any(mark => mark.Template == key.Template) : marks.Contains(key);

    private static RouteUsageRow Row(string method, string template, bool registered, List<RouteUsageRecord> records,
        bool studioOp, bool aliasMark)
    {
        var classes = RouteUsageCallerClasses.All.ToDictionary(name => name, name =>
        {
            var matching = records.Where(record => record.CallerClass == name).ToList();
            var statuses = new SortedDictionary<string, long>(StringComparer.Ordinal);
            foreach (var (status, count) in matching.SelectMany(record => record.Counts.Statuses))
                statuses[status] = statuses.GetValueOrDefault(status) + count;
            return new RouteUsageClassView(matching.Sum(record => record.Counts.Total), statuses,
                matching.Count == 0 ? null : matching.Max(record => record.Counts.LastSeenAt));
        });
        var total = records.Sum(record => record.Counts.Total);
        var viaAlias = records.Sum(record => record.Counts.ViaAlias);
        return new RouteUsageRow(method, template, registered, total, classes,
            records.Count == 0 ? null : records.Max(record => record.Counts.LastSeenAt), viaAlias,
            studioOp, aliasMark || viaAlias > 0, total == 0);
    }

    private static string Flag(bool value) => value ? "true" : "false";

    private static string Time(DateTime? value)
        => value?.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) ?? "";

    private static string Escape(string cell)
        => cell.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + cell.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : cell;
}
