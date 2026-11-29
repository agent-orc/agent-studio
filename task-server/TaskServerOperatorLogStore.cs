using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

public sealed record TaskServerOperatorLogWrite(string Project, string Kind, string Text,
    IReadOnlyList<string>? CardKeys, IReadOnlyList<string>? AuditIds);
public sealed record TaskServerOperatorLogEntry(long Cursor, string Actor, DateTime TimeUtc, string Project,
    string Kind, string Text, IReadOnlyList<string> CardKeys, IReadOnlyList<string> AuditIds);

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
                (write.AuditIds ?? []).Select(Redact).Take(50).ToArray());
            File.AppendAllText(OperatorLogPath, JsonSerializer.Serialize(entry) + "\n");
            return entry;
        }
    }

    public IReadOnlyList<TaskServerOperatorLogEntry> ReadOperatorLog(string? project, long after,
        string? canonicalProject = null, IReadOnlySet<string>? caseProjects = null)
    {
        lock (_operatorLogGate)
        {
            if (!File.Exists(OperatorLogPath)) return [];
            return File.ReadLines(OperatorLogPath)
                .Select(line => JsonSerializer.Deserialize<TaskServerOperatorLogEntry>(line))
                .Where(entry => entry is not null && entry.Cursor > after
                    && (project is null || entry.Project == "*"
                        || string.Equals(entry.Project, project, StringComparison.OrdinalIgnoreCase)
                        || entry.Actor == OperatorCaseJournal.ProjectionActor && entry.Project == canonicalProject))
                .OfType<TaskServerOperatorLogEntry>()
                .Where(entry => entry.Actor != OperatorCaseJournal.ProjectionActor
                    || caseProjects is null || caseProjects.Contains(entry.Project))
                .Take(1000).ToArray();
        }
    }
}
