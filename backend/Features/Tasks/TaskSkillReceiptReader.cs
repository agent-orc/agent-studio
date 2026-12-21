using System.Text.Json;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>
/// The Developer skill receipts of one card (AGT-5262): every
/// <c>results/skill-selection-&lt;attempt-hash&gt;-r&lt;n&gt;.json</c> file, parsed and
/// ordered by attempt and revision. The attempt hash carries no order, so
/// attempts follow the earliest write time of their receipts.
/// </summary>
public static class TaskSkillReceiptReader
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static TaskSkillsResource Read(string folderPath)
    {
        var results = TaskPaths.ResultsDir(folderPath);
        if (!Directory.Exists(results)) return new([], []);

        var parsed = new List<(string File, DateTime WrittenUtc, RunSkillReceipt Receipt)>();
        var unreadable = new List<string>();
        foreach (var path in Directory.EnumerateFiles(results, "skill-selection-*.json", SearchOption.TopDirectoryOnly))
        {
            if (!RunSkillSelection.IsReceiptFile(path)) continue;
            var name = Path.GetFileName(path);
            try
            {
                var raw = BoundedFileRead.ReadAllTextOrNull(path, BoundedFileRead.SidecarBytes);
                var receipt = raw is null ? null : JsonSerializer.Deserialize<RunSkillReceipt>(raw, Json);
                if (receipt is null || string.IsNullOrWhiteSpace(receipt.AttemptId) || receipt.Candidates is null)
                {
                    unreadable.Add(name);
                    continue;
                }
                parsed.Add((name, File.GetLastWriteTimeUtc(path), receipt));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                unreadable.Add(name);
            }
        }

        var receipts = Order(parsed);
        unreadable.Sort(StringComparer.Ordinal);
        return new(receipts, unreadable);
    }

    /// <summary>
    /// Numbers attempts from 1 by the earliest write time of their receipts, ties
    /// by attempt id, and orders each attempt's receipts by revision. No I/O.
    /// </summary>
    internal static IReadOnlyList<TaskSkillReceipt> Order(
        IEnumerable<(string File, DateTime WrittenUtc, RunSkillReceipt Receipt)> receipts) =>
        receipts
            .GroupBy(entry => entry.Receipt.AttemptId, StringComparer.Ordinal)
            .OrderBy(group => group.Min(entry => entry.WrittenUtc))
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .SelectMany((group, index) => group
                .OrderBy(entry => entry.Receipt.Revision)
                .Select(entry => new TaskSkillReceipt(index + 1, entry.File, entry.WrittenUtc, entry.Receipt)))
            .ToArray();
}

/// <summary>The card's receipts in attempt and revision order, and the receipt files that could not be parsed.</summary>
public sealed record TaskSkillsResource(IReadOnlyList<TaskSkillReceipt> Receipts, IReadOnlyList<string> Unreadable);

/// <summary>One receipt file. <c>Attempt</c> numbers the card's attempts from 1, oldest first.</summary>
public sealed record TaskSkillReceipt(int Attempt, string File, DateTime WrittenUtc, RunSkillReceipt Receipt);
