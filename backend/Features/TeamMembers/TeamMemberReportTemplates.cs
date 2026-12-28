namespace AgentStudio.TeamMembers;

/// <summary>Fixed report obligations for the starter roles. Anchors name the facts a report must cover, not model scores.</summary>
public sealed record TeamMemberReportTemplateV1(string Id, IReadOnlyList<string> Anchors,
    IReadOnlyList<string> SourceKinds);

public static class TeamMemberReportTemplates
{
    private static readonly IReadOnlyDictionary<string, TeamMemberReportTemplateV1> Templates =
        new Dictionary<string, TeamMemberReportTemplateV1>(StringComparer.Ordinal)
        {
            ["people-v1"] = new("people-v1", ["team-coverage", "reporting-gaps"], ["coverage-gap"]),
            [DepartmentReport.Template] = new(DepartmentReport.Template, [], []),
            ["deployment-hosting-v1"] = new("deployment-hosting-v1",
                ["deploy-duration", "rollbacks", "health-sample", "preview-health"],
                ["deploy-record", "environment-health", "preview-health"]),
            [PlatformRole.ReportTemplate] = new(PlatformRole.ReportTemplate,
                ["k3s", "flux", "os-updates", "cluster-certificates", "capacity", "etcd-snapshots", "unowned-workloads"],
                ["owner-brief", "watcher-case", "card", "platform-owner-approval"]),
            ["release-manager-v1"] = new("release-manager-v1",
                ["knowledge-gaps", "verification", "rollbacks"],
                ["deploy-knowledge"]),
            ["guardian-v1"] = new("guardian-v1", ["false-blames", "unusable-minutes", "escapes", "isolation-minutes", "repair-cost", "held-wait", "shadow-disagreements"], ["incident-log", "post-merge-receipt", "integration-refusal", "repair-receipt"]),
            ["steering-v1"] = new("steering-v1", ["build-gates", "coverage"], SteeringPolicy.Role.Value.Evidence),
            ["dispatcher-v1"] = new("dispatcher-v1", ["cards", "conflicts", "attribution", "holds", "chains", "recuts", "forecast-accuracy", "parallelism", "own-cost"], ["dispatch-decision", "dispatch-wave", "dispatch-conflict"]),
            ["security-v1"] = new("security-v1", ["code", "dependencies", "permissions", "prompts"], ["watcher-case", "card", "dossier"]),
            ["reliability-v1"] = new("reliability-v1", ["runs", "batches", "latency", "hosts"], ["watcher-case", "card"]),
            ["quality-v1"] = new("quality-v1", ["review", "tests", "evidence"], ["watcher-case", "card"]),
            ["design-v1"] = new("design-v1", ["hard-rules", "themes", "consistency"], ["watcher-case", "card"]),
            ["product-v1"] = new("product-v1", ["decisions", "roadmap", "backlog"], ["dossier", "card"]),
            ["cost-v1"] = new("cost-v1", ["quota", "cost-per-card", "team-members"], ["workspace-quota", "card-cost", "team-member-budget"]),
            ["docs-v1"] = new("docs-v1", ["drift", "links", "index"], ["dossier", "card"]),
            ["deck-v1"] = new("deck-v1", ["claims", "numbers", "coverage"], ["magazine-issue"]),
            ["chronicler-v1"] = new("chronicler-v1", ["milestones", "confirmations"], ["milestone", "decision-record"]),
            ["improvement-v1"] = new("improvement-v1", ["delivery-integrity", "review-quality", "capacity-economics", "credentials-operations"], ["watcher-case", "dossier", "card", "missed-fault-reasons"]),
            // AGT-5247: the Quota steward reports its rounds, the choices it made and the rounds that fell back to the rules.
            [QuotaStewardRole.ReportTemplate] = new(QuotaStewardRole.ReportTemplate, ["windows", "member-choices", "fallbacks"],
                [QuotaStewardRole.SourceKind]),
            [FleetOperatorPolicy.ReportTemplate] = new(FleetOperatorPolicy.ReportTemplate,
                ["unresolved-cases", "evidence-gaps", "owner-requests"], ["operator-case"]),
        };

    /// <summary>The template id in plain words: <c>fleet-operator-v1</c> is the "Fleet operator report".</summary>
    internal static string Title(string id)
    {
        var words = System.Text.RegularExpressions.Regex.Replace(id, "-v[0-9]+$", "").Replace('-', ' ');
        return words.Length == 0 ? "Report" : char.ToUpperInvariant(words[0]) + words[1..] + " report";
    }

    public static TeamMemberReportTemplateV1? Find(string id) => Templates.GetValueOrDefault(id);
}
