using System.Text.Json;

namespace AgentStudio.TaskServer;

public sealed record OperatorJournalDecision(string ReceiptId, string Attribution, string? Subject,
    string Choice, string Reason, string? DelegatedBy, string? GrantId, string? ApprovalId, string? ApprovedBy,
    string Lane, string? FollowUp, string? NextRoundId, string? Instruction, string? Timeline)
{
    public string? OccurrenceId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DecisionId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? SourceDecisionIds { get; init; }
}

public sealed record OperatorJournalArticle(string Scope, string Slug, int Revision);

public sealed record OperatorJournalTargets(IReadOnlyList<string> ReceiptIds, IReadOnlyList<long> Cursors);

public sealed record OperatorJournalArticleAttachment(string Project, OperatorJournalTargets Targets, OperatorJournalArticle Article);

public enum OperatorJournalAttachmentResult { Attached, Missing, Conflict }

/// <summary>Updates the same scoped journal in both Studio storage modes.</summary>
public static class OperatorDecisionJournal
{
    public const string AuthorityPath = "/api/v1/studio/internal/operator-log";

    public static void Project(string path, TaskServerOperatorLogEntry entry)
    {
        var id = entry.Decision!.ReceiptId;
        OperatorCaseJournal.Project(path,
            line => JsonSerializer.Deserialize<TaskServerOperatorLogEntry>(line)?.Decision?.ReceiptId == id,
            cursor => entry with { Cursor = cursor });
    }

    public static OperatorJournalAttachmentResult Attach(string path, Func<string, bool> inProject,
        OperatorJournalTargets targets, OperatorJournalArticle article)
    {
        if (!File.Exists(path)) return OperatorJournalAttachmentResult.Missing;
        var receipts = targets.ReceiptIds.ToHashSet(StringComparer.Ordinal);
        var cursors = targets.Cursors.ToHashSet();
        var replacements = new Dictionary<long, TaskServerOperatorLogEntry>();
        foreach (var line in File.ReadLines(path))
        {
            var entry = JsonSerializer.Deserialize<TaskServerOperatorLogEntry>(line);
            if (entry is not { Kind: "decided" } || !inProject(entry.Project)) continue;
            var byCursor = cursors.Remove(entry.Cursor);
            var byReceipt = entry.Decision is { } decision && receipts.Remove(decision.ReceiptId);
            if (!byCursor && !byReceipt) continue;
            if (entry.Article is { } existing && existing != article) return OperatorJournalAttachmentResult.Conflict;
            if (entry.Article is null) replacements.Add(entry.Cursor, entry with { Article = article });
        }
        if (receipts.Count > 0 || cursors.Count > 0) return OperatorJournalAttachmentResult.Missing;
        if (replacements.Count > 0)
        {
            OperatorCaseJournal.WriteAtomically(path, stream =>
            {
                using var writer = new StreamWriter(stream, leaveOpen: true) { NewLine = "\n" };
                long cursor = 0;
                foreach (var line in File.ReadLines(path))
                    writer.WriteLine(replacements.TryGetValue(++cursor, out var updated) ? JsonSerializer.Serialize(updated) : line);
            });
        }
        return OperatorJournalAttachmentResult.Attached;
    }
}
