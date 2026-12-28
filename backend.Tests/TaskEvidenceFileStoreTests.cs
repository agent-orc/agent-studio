using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.TestRuns;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the dates are only report text and are compared with each other, never with "now".
/// <summary>AGT-5612: a review report or gate log is parsed once until the file changes.</summary>
public sealed class TaskEvidenceFileStoreTests : IDisposable
{
    private const string FirstReport = "remote-review-grade-first.md";
    private const string SecondReport = "remote-review-grade-second.md";
    private const string GateLog = "build-test-gate-1.log";
    private const string MergeGateLog = "pre-develop-build-gate-1.log";

    private static readonly string Commit = new('a', 40);

    private readonly string _root = AgentStudio.TestSupport.TestTempRoot.Create("evidence-files");
    private readonly ConcurrentQueue<string> _opened = new();
    private readonly TaskEvidenceFileStore _store;
    private readonly TaskInfo _card;

    public TaskEvidenceFileStoreTests()
    {
        _store = NewStore();
        _card = NewCard("card");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void SecondRead_OpensNoFileAndGivesTheSameEvidence()
    {
        var first = TaskScopedTestEvidenceReader.Read(_card, _store);
        Assert.Equal(4, first.Sources.Count);
        Assert.Equal([GateLog, MergeGateLog, FirstReport, SecondReport], TakeOpened());

        var second = TaskScopedTestEvidenceReader.Read(_card, _store);
        var attempts = TaskScopedTestEvidenceReader.ReadRemoteReviewAttempts(_card, _store);

        Assert.Empty(TakeOpened());
        AssertSame(first, second);
        Assert.Equal(["second", "first"], attempts.Select(attempt => attempt.AttemptId));
    }

    [Fact]
    public void ReadableFileWithoutAValidReport_IsAlsoParsedOnce()
    {
        File.WriteAllText(Path.Combine(_card.FolderPath, FirstReport), "no frontmatter");
        Assert.Equal(3, TaskScopedTestEvidenceReader.Read(_card, _store).Sources.Count);
        TakeOpened();

        Assert.Equal(3, TaskScopedTestEvidenceReader.Read(_card, _store).Sources.Count);
        Assert.Empty(TakeOpened());
    }

    [Fact]
    public void ChangedReport_IsReadAgainAndTheOthersAreNot()
    {
        var before = TaskScopedTestEvidenceReader.Read(_card, _store);
        TakeOpened();

        WriteReport(_card, "first", status: "blocked", hour: 1);
        var after = TaskScopedTestEvidenceReader.Read(_card, _store);

        Assert.Equal([FirstReport], TakeOpened());
        Assert.Equal("passed", before.Sources.Single(source => source.Id == "first").Result);
        Assert.Equal("failed", after.Sources.Single(source => source.Id == "first").Result);
        Assert.Equal("passed", after.Sources.Single(source => source.Id == "second").Result);
        Assert.NotEqual(before.Signature, after.Signature);
    }

    [Fact]
    public void DeletedFiles_LeaveTheEvidenceAndTheStore()
    {
        TaskScopedTestEvidenceReader.Read(_card, _store);
        Assert.Equal(4, _store.Count);
        TakeOpened();

        File.Delete(Path.Combine(_card.FolderPath, FirstReport));
        File.Delete(Path.Combine(_card.FolderPath, "post-steps", GateLog));
        var after = TaskScopedTestEvidenceReader.Read(_card, _store);

        Assert.Equal(["pre-develop-build-gate", "review-build-tests"], after.Sources.Select(source => source.Kind).Order());
        Assert.DoesNotContain(after.Sources, source => source.Id == "first");
        Assert.Empty(TakeOpened());
        Assert.Equal(2, _store.Count);

        Directory.Delete(Path.Combine(_card.FolderPath, "post-steps"), recursive: true);
        Assert.Single(TaskScopedTestEvidenceReader.Read(_card, _store).Sources);
        Assert.Equal(1, _store.Count);

        Directory.Delete(_card.FolderPath, recursive: true);
        Assert.Equal("missing", TaskScopedTestEvidenceReader.Read(_card, _store).Signature);
        Assert.Equal(0, _store.Count);
    }

    [Fact]
    public async Task EightParallelReads_GiveEqualResults()
    {
        using var start = new Barrier(8);
        var reads = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            return TaskScopedTestEvidenceReader.Read(_card, _store);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

        Assert.Equal(4, reads[0].Sources.Count);
        Assert.All(reads, read => AssertSame(reads[0], read));
        Assert.Equal(4, _store.Count);
        TakeOpened();
        AssertSame(reads[0], TaskScopedTestEvidenceReader.Read(_card, _store));
        Assert.Empty(TakeOpened());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FileThatCannotBeReadOrIsTooLarge_IsReadAgainByTheNextCall(bool tooLarge)
    {
        var fail = true;
        var store = NewStore(path => fail && Path.GetFileName(path) == FirstReport
            ? tooLarge ? null : throw new IOException("busy")
            : File.ReadAllText(path));

        Assert.Equal(3, TaskScopedTestEvidenceReader.Read(_card, store).Sources.Count);
        Assert.Equal(3, store.Count);
        TakeOpened();

        fail = false;
        Assert.Equal(4, TaskScopedTestEvidenceReader.Read(_card, store).Sources.Count);
        Assert.Equal([FirstReport], TakeOpened());
    }

    [Fact]
    public void DefaultStore_DoesNotKeepAReportOverTheSizeLimit()
    {
        File.AppendAllText(Path.Combine(_card.FolderPath, FirstReport), new string('x', BoundedFileRead.EvidenceTextBytes));
        var store = new TaskEvidenceFileStore();

        Assert.Equal(3, TaskScopedTestEvidenceReader.Read(_card, store).Sources.Count);
        Assert.Equal(3, store.Count);
    }

    [Fact]
    public void OverTheFileLimit_TheFilesUsedLeastRecentlyAreDropped()
    {
        var store = NewStore(maxFiles: 8);
        var second = NewCard("second");
        var third = NewCard("third");
        TaskScopedTestEvidenceReader.Read(_card, store);
        TaskScopedTestEvidenceReader.Read(second, store);
        TaskScopedTestEvidenceReader.Read(_card, store);
        TaskScopedTestEvidenceReader.Read(third, store);
        Assert.Equal(8, store.Count);
        TakeOpened();

        TaskScopedTestEvidenceReader.Read(_card, store);
        Assert.Empty(TakeOpened());
        TaskScopedTestEvidenceReader.Read(second, store);
        Assert.Equal(4, TakeOpened().Length);
        Assert.Equal(20_000, TaskEvidenceFileStore.DefaultMaxFiles);
    }

    [Fact]
    public void GateReadWithAnotherLabel_SharesTheParseAndKeepsItsOwnText()
    {
        var path = Path.Combine(_card.FolderPath, "post-steps", MergeGateLog);
        var direct = TaskScopedTestEvidenceReader.ReadGate(path, "pre-develop-build-gate", "Integration gate", _store)!;
        Assert.Equal([MergeGateLog], TakeOpened());
        Assert.StartsWith("Integration gate green", direct.Summary, StringComparison.Ordinal);

        var card = TaskScopedTestEvidenceReader.Read(_card, _store);

        Assert.Equal([GateLog, FirstReport, SecondReport], TakeOpened());
        Assert.StartsWith("Pre-develop build gate green",
            card.Sources.Single(source => source.Kind == "pre-develop-build-gate").Summary, StringComparison.Ordinal);
        TaskScopedTestEvidenceReader.ReadGate(path, "pre-develop-build-gate", "Integration gate", _store);
        Assert.Empty(TakeOpened());
        Assert.Equal(4, _store.Count);
    }

    [Fact]
    public void KeptValues_CannotBeChangedByACaller()
    {
        var fact = TaskScopedTestEvidenceReader.ReadRemoteReviewAttempts(_card, _store)[0];

        Assert.Throws<NotSupportedException>(() => ((IList<ReviewVerdictRow>)fact.VerdictRows).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<string>)fact.BuildSteps).Clear());
        Assert.Throws<NotSupportedException>(
            () => ((IList<AgentStudio.Review.IntegrationBranchRedFinding>)fact.IntegrationBranchRed!).Clear());
    }

    [Fact]
    public void ProductionEntryPoint_KeepsTheResultWhileLengthAndWriteTimeAreTheSame()
    {
        var before = TaskScopedTestEvidenceReader.Read(_card);
        foreach (var path in Directory.EnumerateFiles(_card.FolderPath, "*", SearchOption.AllDirectories))
        {
            var written = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, new string('x', (int)new FileInfo(path).Length));
            File.SetLastWriteTimeUtc(path, written);
        }

        AssertSame(before, TaskScopedTestEvidenceReader.Read(_card));
        Assert.Equal(2, TaskScopedTestEvidenceReader.ReadRemoteReviewAttempts(_card).Count);
    }

    private TaskEvidenceFileStore NewStore(
        Func<string, string?>? read = null, int maxFiles = TaskEvidenceFileStore.DefaultMaxFiles) =>
        new(path =>
        {
            _opened.Enqueue(Path.GetFileName(path));
            return (read ?? File.ReadAllText)(path);
        }, maxFiles);

    private string[] TakeOpened()
    {
        var names = _opened.Order(StringComparer.Ordinal).ToArray();
        _opened.Clear();
        return names;
    }

    private static void AssertSame(TaskScopedTestEvidenceSnapshot expected, TaskScopedTestEvidenceSnapshot actual)
    {
        Assert.Equal(expected.Signature, actual.Signature);
        Assert.Equal(JsonSerializer.Serialize(expected.Sources), JsonSerializer.Serialize(actual.Sources));
    }

    private TaskInfo NewCard(string name)
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(folder, "post-steps"));
        var card = new TaskInfo { Id = name, FolderPath = folder };
        WriteReport(card, "first", "pass", hour: 1);
        WriteReport(card, "second", "pass", hour: 2);
        foreach (var log in new[] { GateLog, MergeGateLog })
            File.WriteAllText(Path.Combine(folder, "post-steps", log), $"""
                verdict=Ok
                reason=all commands passed
                testedSha={Commit}
                gateRunId={log}
                completedAtUtc=2026-12-28T03:00:00Z
                """);
        return card;
    }

    private static void WriteReport(TaskInfo card, string attempt, string status, int hour) =>
        File.WriteAllText(Path.Combine(card.FolderPath, $"remote-review-grade-{attempt}.md"), $"""
            ---
            type: remote-review-grade
            attemptId: "{attempt}"
            actualHead: "{Commit}"
            receivedAt: "2026-12-28T0{hour}:00:00Z"
            outcome: "Pass"
            ---

            ## Aspect verdicts

            | Aspect | Status | Classification | Summary |
            |---|---|---|---|
            | build-tests | {status} | verification | Review command 'verify-1' ended. |
            """);
}
