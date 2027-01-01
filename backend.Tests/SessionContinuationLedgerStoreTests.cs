using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

public sealed class SessionContinuationLedgerStoreTests
{
    [Fact]
    public void Failed_publication_preserves_the_prior_attempt_and_retry_records_the_admission_once()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var primary = new SessionContinuationLedgerEntry(
                "first", "TST-1", "codex", "repo", "tree", "branch", null, null, null, null,
                "original", "fresh-run", null, false, 0, null, null, null, null, null, DateTime.UnixEpoch);
            SessionContinuationLedgerStore.Append(folder, primary);
            var path = Path.Combine(folder, SessionContinuationLedgerStore.LedgerFileName);
            var before = File.ReadAllBytes(path);
            var origin = new SessionRouteOrigin(new("codex", "primary", "high"), true);
            var next = primary with { AttemptId = "second", Model = "other", CapturedSessionId = "fallback" };
            using (AtomicFilePublication.OverrideMoveForTests(
                (_, _, _) => throw new IOException("publication failed"), TimeSpan.Zero))
            {
                Assert.Throws<IOException>(() => SessionContinuationLedgerStore.RecordCompletion(folder, next, origin, 100));
            }

            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Single(Directory.EnumerateFiles(folder));
            SessionContinuationLedgerStore.RecordCompletion(folder, next, origin, 100);
            SessionContinuationLedgerStore.RecordCompletion(folder, next, origin, 100);
            Assert.Equal(2, File.ReadAllLines(path).Length);
            var recorded = SessionContinuationLedgerStore.Latest(folder)!;
            Assert.Equal(origin, recorded.RouteOrigin);
            Assert.Equal(100, recorded.TotalTokens);
            Assert.Equal("fallback", recorded.CapturedSessionId);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void Completion_cannot_recreate_a_card_that_moved_before_publication()
    {
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var entry = new SessionContinuationLedgerEntry("attempt", "TST-1", "codex", "repo", "tree", "branch",
            null, null, null, null, "session", "fresh-run", null, false, 0,
            null, null, null, null, null, DateTime.UnixEpoch);
        Assert.Throws<DirectoryNotFoundException>(() =>
            SessionContinuationLedgerStore.RecordCompletion(folder, entry, null, null));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void Missing_generation_after_a_conflict_cannot_authorize_the_older_session()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            SessionContinuationLedgerStore.Append(folder, new SessionContinuationLedgerEntry(
                "attempt-1", "AGT-1", "codex", "repo", "/work", "branch",
                "refs/heads/result", new string('a', 40), "host|home", null,
                "session-1", "fresh-run", null, false, 0,
                10, 2, 3, 15, 4, DateTime.UnixEpoch));
            File.AppendAllText(Path.Combine(folder, SessionContinuationLedgerStore.LedgerFileName), "null\n");

            var delta = new MechanicalRoundDelta(new string('b', 40),
                "refs/heads/result", new string('a', 40), ["a.cs"], "Steer", "Verify");
            SessionContinuationLedgerStore.SaveDelta(folder, delta);
            Assert.NotNull(SessionContinuationLedgerStore.ConsumeDelta(folder));
            Assert.Null(SessionContinuationLedgerStore.Latest(folder, entry => entry.AttemptId == "attempt-1",
                out var found));
            Assert.False(found);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void Fenced_generation_is_append_once_and_recovery_delta_is_single_use()
    {
        var folder = Path.Combine(Path.GetTempPath(), "session-ledger-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var entry = new SessionContinuationLedgerEntry(
                "attempt-1", "AGT-1", "codex", "repo", "/work", "branch",
                "refs/heads/result", new string('a', 40), "host|home", null,
                "session-1", "fresh-run", null, false, 0,
                10, 2, 3, 15, 4, DateTime.UtcNow);
            SessionContinuationLedgerStore.Append(folder, entry);
            SessionContinuationLedgerStore.Append(folder, entry);
            Assert.Equal("session-1", SessionContinuationLedgerStore.Latest(folder)?.CapturedSessionId);
            Assert.Single(File.ReadAllLines(Path.Combine(folder, SessionContinuationLedgerStore.LedgerFileName)));
            Assert.Contains("\"sessionMode\":\"fresh\"",
                File.ReadAllText(Path.Combine(folder, SessionContinuationLedgerStore.LedgerFileName)));
            Assert.Equal("resumed", (entry with { InputSessionId = "session-1" }).SessionMode);

            var delta = new MechanicalRoundDelta(new string('b', 40),
                "refs/heads/result", new string('a', 40), ["a.cs"], "Steer", "Verify");
            SessionContinuationLedgerStore.SaveDelta(folder, delta);
            Assert.Equal(delta.DeliverySha, SessionContinuationLedgerStore.PeekDelta(folder)?.DeliverySha);
            var consumed = SessionContinuationLedgerStore.ConsumeDelta(folder);
            Assert.Equal(delta.DeliverySha, consumed?.DeliverySha);
            Assert.Equal(["a.cs"], consumed?.ConflictPaths);
            Assert.Null(SessionContinuationLedgerStore.ConsumeDelta(folder));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void Resumed_generation_does_not_inherit_a_cross_generation_token_receipt()
    {
        var entry = new SessionContinuationLedgerEntry(
            "attempt-2", "AGT-1", "codex", "repo", "/work", "branch",
            "refs/heads/result", new string('a', 40), "host|home", "session-1",
            "session-1", "resumed", null, true, 1,
            null, null, null, 60, 4, DateTime.UtcNow);

        Assert.Equal(60, SessionContinuationLedgerStore.WithReceiptFallback(entry, 180).TotalTokens);
        Assert.Null(SessionContinuationLedgerStore.WithReceiptFallback(
            entry with { TotalTokens = null }, 180).TotalTokens);
        Assert.Equal(180, SessionContinuationLedgerStore.WithReceiptFallback(
            entry with { InputSessionId = null, TotalTokens = null }, 180).TotalTokens);
    }
}
