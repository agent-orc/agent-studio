using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5262: the card's skill receipts, ordered by attempt and revision.</summary>
public sealed class TaskSkillReceiptReaderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "skill-receipts-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Nine = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private static RunSkillReceipt Receipt(string attemptId, int revision) =>
        new("selection", "AGT-1", attemptId, "coding", "developer", "rev", null, null, null, revision,
            [new RunSkillCandidate("studio/angular", "1.0.0", null, 900, "included")]);

    [Fact]
    public void Order_NumbersAttemptsByTheirEarliestReceipt_AndRevisionsWithinEach()
    {
        var ordered = TaskSkillReceiptReader.Order([
            ("b-r2", Nine.AddMinutes(5), Receipt("b", 2)),
            ("a-r1", Nine.AddMinutes(1), Receipt("a", 1)),
            // A copied r2 can be older on disk than its r1; the attempt still ranks by its earliest file.
            ("b-r1", Nine.AddMinutes(30), Receipt("b", 1)),
            ("a-r2", Nine.AddMinutes(2), Receipt("a", 2)),
        ]);

        Assert.Equal(["a-r1:1", "a-r2:1", "b-r1:2", "b-r2:2"], ordered.Select(entry => $"{entry.File}:{entry.Attempt}"));
    }

    [Fact]
    public void Order_BreaksAnEqualWriteTimeByAttemptId()
    {
        var ordered = TaskSkillReceiptReader.Order([("z", Nine, Receipt("z", 1)), ("m", Nine, Receipt("m", 1))]);

        Assert.Equal(["m:1", "z:2"], ordered.Select(entry => $"{entry.File}:{entry.Attempt}"));
    }

    [Fact]
    public void Read_WithoutResults_ReturnsNoReceipts()
    {
        var data = TaskSkillReceiptReader.Read(_folder);

        Assert.Empty(data.Receipts);
        Assert.Empty(data.Unreadable);
    }

    [Fact]
    public void Read_ReturnsTheReceiptOfEveryExtension()
    {
        var selection = new RunSkillSelection(Receipt("attempt", 1), []);
        for (var revision = 1; revision <= 4; revision++)
        {
            selection.WriteReceipt(Path.Combine(_folder, "results"));
            selection = selection with { Receipt = selection.Revise([]) };
        }

        Assert.Equal([1, 2, 3, 4], TaskSkillReceiptReader.Read(_folder).Receipts.Select(entry => entry.Receipt.Revision));
    }

    [Fact]
    public void Read_NamesUnparsableReceipts_AndIgnoresOtherFiles()
    {
        var results = Path.Combine(_folder, "results");
        new RunSkillSelection(Receipt("attempt", 1), []).WriteReceipt(results);
        var empty = "skill-selection-" + new string('e', 24) + "-r1.json";
        var broken = "skill-selection-" + new string('f', 24) + "-r2.json";
        File.WriteAllText(Path.Combine(results, empty), "null");
        File.WriteAllText(Path.Combine(results, broken), "{ not json");
        File.WriteAllText(Path.Combine(results, "skill-selection-" + new string('a', 24) + "-r1.json.1234.tmp"), "{");
        File.WriteAllText(Path.Combine(results, "skill-selection-notes.json"), "{");

        var data = TaskSkillReceiptReader.Read(_folder);

        var single = Assert.Single(data.Receipts);
        Assert.Equal(("attempt", 1, 1), (single.Receipt.AttemptId, single.Attempt, single.Receipt.Revision));
        Assert.Equal([empty, broken], data.Unreadable);
    }
}
