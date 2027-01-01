using AgentStudio.DecisionRecords;
using AgentStudio.Operator;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgentStudio.TeamMembers;

/// <summary>Maps a bounded source summary to one area the role is allowed to inspect.</summary>
public static class TeamMemberGroundsPolicy
{
    internal const int DecisionGroundsPercent = 10;
    private const int RecentDecisionCount = 10;
    /// <summary>A long comment beside a chosen option must not push the option out of the small share.</summary>
    private const int ChosenOptionReasonLimit = 200;

    internal static (IReadOnlyList<TeamMemberGroundDecisionV1>? Decisions, int Bytes) DecisionGrounds(
        IEnumerable<TeamMemberDecisionV1> decisions, int groundsBudget, JsonSerializerOptions json,
        List<string>? omitted = null, int? byteLimit = null, int recentCount = RecentDecisionCount)
    {
        var rows = decisions.ToArray();
        var ordered = rows.Where(row => TeamMemberItemStates.IsDecidable(row.State))
            .OrderByDescending(row => row.CreatedAtUtc)
            .Concat(rows.Where(row => row.OwnerDecision is not null)
                .OrderByDescending(row => row.OwnerDecision!.AtUtc).Take(recentCount));
        var omittedBefore = omitted?.Count ?? 0;
        var selected = new List<TeamMemberGroundDecisionV1>();
        // Include the property name, colon, separator and array brackets in the share.
        var budget = byteLimit ?? (long)groundsBudget * DecisionGroundsPercent / 100;
        var bytes = "\"decisions\":[],"u8.Length;
        foreach (var row in ordered)
        {
            var entry = new TeamMemberGroundDecisionV1(row.Id, row.Kind, row.Title,
                row.OwnerDecision?.Outcome ?? row.State, GroundReason(row.OwnerDecision)) { ChosenOption = row.OwnerDecision?.ChosenOption };
            var cost = JsonSerializer.SerializeToUtf8Bytes(entry, json).Length + (selected.Count == 0 ? 0 : 1);
            if (bytes + cost > budget || omitted?.Count > omittedBefore)
            {
                if (omitted is null) break;
                omitted.Add(row.Id);
                continue;
            }
            selected.Add(entry);
            bytes += cost;
        }
        return selected.Count == 0 ? (null, 0) : (selected, bytes);
    }

    private static string? GroundReason(TeamMemberDecisionOutcomeV1? decision)
        => decision?.ChosenOption is null ? decision?.Reason : DecisionShortText.Cut(decision.Reason, ChosenOptionReasonLimit);

    internal static (IReadOnlyList<TeamMemberGroundNoteV1>? Notes, int Bytes) NoteGrounds(
        IEnumerable<TeamMemberNoteView> notes, IReadOnlyList<string> areas, DateOnly today,
        int groundsBudget, JsonSerializerOptions json, List<string>? omitted = null, string? noteProject = null, int? byteLimit = null, bool useBareIds = false)
    {
        var omittedBefore = omitted?.Count ?? 0;
        var selected = new List<TeamMemberGroundNoteV1>();
        var budget = byteLimit ?? (long)groundsBudget / 5;
        var bytes = "\"notes\":[],"u8.Length;
        foreach (var row in notes.Where(row => !row.Note.IsExpired(today) &&
                     TeamMemberNotesService.MatchesAreas(row.Note, areas))
                     .OrderByDescending(row => row.LastUsedAtUtc).ThenByDescending(row => row.Note.Created)
                     .ThenBy(row => row.Note.Id, StringComparer.Ordinal))
        {
            var entry = new TeamMemberGroundNoteV1(row.Note, row.Revision);
            var cost = JsonSerializer.SerializeToUtf8Bytes(entry, json).Length + (selected.Count == 0 ? 0 : 1);
            if (bytes + cost > budget || omitted?.Count > omittedBefore)
            {
                if (omitted is null) break;
                omitted.Add(useBareIds ? row.Note.Id : $"note:{noteProject}:{row.Note.Id}");
                continue;
            }
            selected.Add(entry);
            bytes += cost;
        }
        return selected.Count == 0 ? (null, 0) : (selected, bytes);
    }

    internal static IReadOnlyList<StudioDecisionSource> DecisionSources(TeamMemberGroundsV1 grounds, JsonSerializerOptions? json = null) =>
    [
        .. grounds.Sources.Select(source => StudioDecisionSource.CaptureContext(
            SourceKind(source), source.Ref, source,
            project: source.Project, key: source.DocumentPath, json: json)),
        .. (grounds.Decisions ?? []).Select(row => StudioDecisionSource.CaptureContext("decision", row.Id, row, json: json)),
        .. (grounds.Notes ?? []).Select(row => StudioDecisionSource.CaptureContext(
            "note", $"note:{grounds.NoteProject}:{row.Note.Id}", row, row.Revision, project: grounds.NoteProject,
            key: TeamMemberNoteView.Key(TeamMemberActivationStore.InstanceKey(grounds.WorkspaceId, grounds.TeamMemberId), row.Note.Id),
            json: json)),
        .. (grounds.Goals ?? []).Select(row => StudioDecisionSource.CaptureContext("goal", row.Key, row, project: row.Project, json: json)),
        .. (grounds.UnreadEvents ?? []).Select(row => StudioDecisionSource.CaptureContext("event", row.Ref, row, json: json)),
        .. grounds.ManagerItems.Select(row => StudioDecisionSource.CaptureContext("team-member-item", row.Id, row, json: json)),
        .. grounds.TriggerRefs.Select(reference => StudioDecisionSource.CaptureContext("trigger", reference, reference, json: json)),
    ];

    internal static TeamMemberGroundsV1 ReceiptEvidence(TeamMemberGroundsV1 grounds, JsonSerializerOptions json)
        => grounds.Notes is { } notes ? grounds with
        {
            Notes = null,
            NoteEvidenceDigest = "sha256:" + Convert.ToHexStringLower(
                SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(notes, json))),
        } : grounds;

    internal static bool AllowsProject(TeamMemberActivationV1 activation, string id, string name)
        => Covers(activation.Descriptor.Scope.Projects, id, name) && Covers(activation.Scope.Projects, id, name);

    internal static bool AllowsHost(TeamMemberActivationV1 activation, string host)
        => Covers(activation.Descriptor.Scope.Hosts, host) && Covers(activation.Scope.Hosts, host);

    internal static bool AllowsArea(TeamMemberActivationV1 activation, string area)
        => activation.Scope.Areas.Contains(area, StringComparer.Ordinal)
           && activation.Descriptor.Scope.Areas.Contains(area, StringComparer.Ordinal);

    private static bool Covers(IReadOnlyList<string>? scope, string id, string? name = null)
        => scope is not null && (scope.Contains("*", StringComparer.Ordinal)
            || scope.Contains(id, StringComparer.OrdinalIgnoreCase)
            || name is not null && scope.Contains(name, StringComparer.OrdinalIgnoreCase));

    // A repository-root clone cannot honor narrower areas or excluded paths.
    public static bool CanCloneRepository(TeamMemberActivationV1 activation)
        => activation.Descriptor.Scope.Areas.Contains("repository.root", StringComparer.Ordinal)
           && activation.Scope.Areas.Contains("repository.root", StringComparer.Ordinal)
           && activation.Scope.ExcludedPaths is not { Count: > 0 };

    public static bool PathAllowed(TeamMemberActivationV1 activation, string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        return (activation.Scope.ExcludedPaths ?? []).All(excluded =>
        {
            var prefix = excluded.Replace('\\', '/').Trim('/');
            return !normalized.Equals(prefix, StringComparison.OrdinalIgnoreCase) &&
                !normalized.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);
        });
    }

    public static IReadOnlyList<(string? Id, string? Name)> QuotaScopes(TeamMemberActivationV1 activation,
        IReadOnlyList<(string Id, string Name)> projects)
        => activation.Scope.Projects.Contains("*", StringComparer.Ordinal)
            ? [(null, null)]
            : projects.Where(project => activation.Scope.Projects.Contains(project.Id, StringComparer.OrdinalIgnoreCase)
                || activation.Scope.Projects.Contains(project.Name, StringComparer.OrdinalIgnoreCase))
                .Select(project => ((string?)project.Id, (string?)project.Name)).ToArray();

    public static bool CanReadWorkspaceIssue(TeamMemberActivationV1 activation)
        => activation.Scope.Projects.Contains("*", StringComparer.Ordinal) &&
           activation.Scope.Areas.Contains("magazine.issues", StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, (string Area, string[] Terms)[]> Rules =
        new Dictionary<string, (string, string[])[]>(StringComparer.Ordinal)
        {
            [PlatformRole.Id] = [(PlatformRole.Area,
                ["hosting cluster", "k3s", "etcd", "kured", "system-upgrade-controller", "unattended-upgrades", "web-vm"])],
            ["security-officer"] = [("security.code", ["security", "vulnerab", "exploit"]),
                ("security.dependencies", ["dependenc", "package"]), ("security.permissions", ["permission", "grant", "iam"]),
                ("security.prompts", ["prompt", "injection"])],
            ["reliability-engineer"] = [("runs.failures", ["run", "failure"]),
                ("runs.stalls", ["stall"]), ("runs.escalations", ["escalat"]),
                ("batches.gate", ["batch", "gate"]), ("api.latency", ["latency", "performance", "slow"]),
                ("hosts.load", ["host", "runner"])],
            ["quality-lead"] = [("review.rounds", ["review", "round"]), ("tests.gaps", ["test", "flaky"]),
                ("review.evidence", ["evidence", "proof"])],
            ["design-lead"] = [("frontend.visual", ["ui", "visual", "screen", "style", "theme", "design"])],
            [PerformanceEngineerRole.Id] = [(PerformanceEngineerRole.Area,
                ["speed", "performance", "slow", "fast", "latency", "page", "frontend"])],
            ["product-manager"] = [("product.roadmap", ["roadmap", "goal"]),
                ("dossiers.decisions", ["decision", "dossier", "concept"]), ("board.backlog", ["backlog", "outcome"])],
            ["documentation-editor"] = [("docs.drift", ["doc", "readme", "guide"]),
                ("docs.links", ["link"]), ("docs.index", ["index"])],
            ["improvement-scout"] = [("improvement.delivery-integrity", ["delivery", "integration", "fenc", "stale"]),
                ("improvement.review-quality", ["review", "evidence", "test"]),
                ("improvement.capacity-economics", ["capacity", "quota", "cost", "wait", "runner"]),
                ("improvement.credentials-operations", ["credential", "backup", "operation"])],
        };

    public static string? Area(TeamMemberActivationV1 activation, string summary)
    {
        var role = activation.RoleId ?? activation.Descriptor.Id;
        if (!Rules.TryGetValue(role, out var rules)) return null;
        return rules.Where(rule => activation.Scope.Areas.Contains(rule.Area, StringComparer.Ordinal)
                && activation.Descriptor.Scope.Areas.Contains(rule.Area, StringComparer.Ordinal))
            .FirstOrDefault(rule => rule.Terms.Any(term => summary.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .Area;
    }

    public static IReadOnlyList<TeamMemberGroundsSourceV1> Filter(TeamMemberActivationV1 activation,
        IEnumerable<TeamMemberGroundsSourceV1> sources)
    {
        var trimmed = activation.Settings.Scope?.ExcludedSources ?? [];
        return sources.Where(source => (source.Area is null
            ? source.Kind is "typed-fact" or "prior-outcome" or TeamMemberToolUseDigest.Source
            : activation.Scope.Areas.Contains(source.Area, StringComparer.Ordinal) &&
              activation.Descriptor.Scope.Areas.Contains(source.Area, StringComparer.Ordinal))
            && (!Trimmable(SourceKind(source)) || !trimmed.Contains(SourceKind(source), StringComparer.Ordinal))).ToArray();
    }

    /// <summary>The kind a grounds source has in the read list of a run (profile value P6).</summary>
    internal static string SourceKind(TeamMemberGroundsSourceV1 source) => source.DocumentPath is null ? source.Kind : "document";

    /// <summary>
    /// AGT-4984: a People partner trim proposal may stop evidence sources. Verified trigger facts,
    /// the member's own decisions, notes and goals, and the trigger of the run stay.
    /// </summary>
    internal static bool Trimmable(string kind) =>
        kind is not ("typed-fact" or "decision" or "note" or "goal" or "event" or "team-member-item" or "trigger" or "source");
}
