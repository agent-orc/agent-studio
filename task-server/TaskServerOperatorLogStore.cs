using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

public sealed record TaskServerOperatorLogWrite(string Project, string Kind, string Text,
    IReadOnlyList<string>? CardKeys, IReadOnlyList<string>? AuditIds, string? DecisionId = null);
public sealed record TaskServerOperatorLogEntry(long Cursor, string Actor, DateTime TimeUtc, string Project,
    string Kind, string Text, IReadOnlyList<string> CardKeys, IReadOnlyList<string> AuditIds)
{
    public OperatorJournalDecision? Decision { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DecisionId { get; init; }
    public OperatorJournalArticle? Article { get; init; }
}

public sealed partial class TaskServerStore
{
    private readonly object _operatorLogGate = new();
    private static readonly Regex OperatorTokenPattern = new(
        @"(?<![A-Za-z0-9])(?:api|sat|oas|inv|rnr|enr|ssn|otl)\.[A-Za-z0-9_-]{8,}(?:\.[A-Za-z0-9_-]{8,})?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private string OperatorLogPath => Path.Combine(DataDirectory, "operator", "operator-log.jsonl");

    private OperatorCaseStore? _operatorCases;
    internal OperatorCaseStore OperatorCases
    {
        get
        {
            lock (_operatorLogGate)
                return _operatorCases ??= new(Path.Combine(DataDirectory, "operator", "cases"), _clock, ProjectOperatorCase);
        }
    }

    internal OperatorCaseStore? WritableOperatorCases
        => AuthorityReady && Mode is not (TaskServerMode.ReadOnly or TaskServerMode.Maintenance) ? OperatorCases : null;

    private void ProjectOperatorCase(OperatorCaseSummary summary, OperatorCaseReceipt receipt)
    {
        lock (_operatorLogGate)
            OperatorCaseJournal.Project(OperatorLogPath, receipt.AuditReference, cursor =>
                new TaskServerOperatorLogEntry(cursor, OperatorCaseJournal.ProjectionActor, receipt.RecordedAtUtc.UtcDateTime,
                    summary.Project, "observed", $"Operator case {receipt.AuditReference}.", [], [receipt.AuditReference]));
    }

    public async Task<TaskServerOperatorLogEntry> AppendOperatorLogAsync(
        TaskServerOperatorLogWrite write, string actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(write.Project))
            throw new ArgumentException("project is required.");
        if (write.Project != "*") _ = await RequireProjectAsync(write.Project, ct);
        var kind = write.Kind?.Trim().ToLowerInvariant();
        if (kind is not ("observed" or "decided" or "did" or "handoff")
            || string.IsNullOrWhiteSpace(write.Text) || write.Text.Length > 16_000)
            throw new ArgumentException("A valid kind and text up to 16000 characters are required.");
        lock (_operatorLogGate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(OperatorLogPath)!);
            var cursor = File.Exists(OperatorLogPath) ? File.ReadLines(OperatorLogPath).LongCount() + 1 : 1;
            string Redact(string value) => OperatorTokenPattern.Replace(value.Trim(), "[redacted]");
            var entry = new TaskServerOperatorLogEntry(cursor, actor, UtcNow, write.Project.Trim(), kind,
                Redact(write.Text), (write.CardKeys ?? []).Select(Redact).Take(50).ToArray(),
                (write.AuditIds ?? []).Select(Redact).Take(50).ToArray())
            { DecisionId = kind == "decided" ? write.DecisionId : null };
            File.AppendAllText(OperatorLogPath, JsonSerializer.Serialize(entry) + "\n");
            return entry;
        }
    }

    internal async Task<bool> ProjectOperatorDecisionAsync(TaskServerOperatorLogEntry entry, CancellationToken ct)
    {
        if (entry is not { Kind: "decided", Decision: not null } || entry.Project == "*")
            throw new ArgumentException("A scoped decision receipt is required.");
        var project = await RequireProjectAsync(entry.Project, ct);
        lock (_operatorLogGate)
            OperatorDecisionJournal.Project(OperatorLogPath, entry with { Project = project.Name });
        return true;
    }

    internal async Task<OperatorJournalAttachmentResult> AttachOperatorArticleAsync(
        OperatorJournalArticleAttachment attachment, CancellationToken ct)
    {
        var project = attachment.Project == "*" ? null : await RequireProjectAsync(attachment.Project, ct);
        string[] labels = project is null ? ["*"] : [project.ProjectId, project.Name];
        lock (_operatorLogGate)
            return OperatorDecisionJournal.Attach(OperatorLogPath,
                label => labels.Contains(label, StringComparer.OrdinalIgnoreCase), attachment.Targets, attachment.Article);
    }

    public async Task<IReadOnlyList<TaskServerOperatorLogEntry>> ReadOperatorLogAsync(string? project, long after,
        IReadOnlySet<string>? allowedProjects, bool includeCases, CancellationToken ct, string? kind = null)
    {
        await using var connection = await OpenReadyAsync(ct);
        using var lookup = Command(connection, $"SELECT {ProjectIdentityToIdSql};", ("$project", ""));
        var resolved = new Dictionary<string, string?>(StringComparer.Ordinal);
        var requestedId = project is null or "*" ? null : Resolve(project);

        lock (_operatorLogGate)
        {
            if (!File.Exists(OperatorLogPath)) return [];
            return File.ReadLines(OperatorLogPath)
                .Select(line => JsonSerializer.Deserialize<TaskServerOperatorLogEntry>(line))
                .OfType<TaskServerOperatorLogEntry>()
                .Where(entry => entry.Cursor > after && (kind is null || entry.Kind == kind) && Visible(entry))
                .Take(1000).ToArray();
        }

        bool Visible(TaskServerOperatorLogEntry entry)
        {
            var projection = entry.Actor == OperatorCaseJournal.ProjectionActor;
            if (projection && !includeCases) return false;
            if (entry.Project == "*") return allowedProjects is null;
            if (project == "*") return false;
            if (allowedProjects is null && project is null) return true;

            // Projections store the ID. Ordinary rows can carry the display name accepted at append time.
            var id = projection ? entry.Project : Resolve(entry.Project);
            if (allowedProjects is not null && (id is null || !allowedProjects.Contains(id))) return false;
            if (project is null) return true;
            return requestedId is null
                ? string.Equals(project, entry.Project, StringComparison.OrdinalIgnoreCase)
                : requestedId == id;
        }

        string? Resolve(string label)
        {
            if (!resolved.TryGetValue(label, out var id))
            {
                lookup.Parameters["$project"].Value = label.Trim();
                id = lookup.ExecuteScalar() as string;
                resolved.Add(label, id);
            }
            return id;
        }
    }
}
