using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Projects;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ToolUseFindingLedgerTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private static readonly DateTime Fix = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string Build = ToolUseFingerprint.CheckFamily("scripts/agent-check.sh build");
    private static readonly ToolUseFindingKey Key = ToolUseFindingKey.For("G5", Build);

    [Fact]
    public void Interrupted_write_retries_the_same_item_without_confirming_a_partial_result()
    {
        var ledger = new ToolUseFindingLedger(_directory, new InterruptedWriter());
        Assert.Throws<IOException>(() => ledger.Publish("main", "alpha", Key, "item", "finding", Fix));
        Assert.Empty(ledger.Read("main", "alpha"));
        ledger.Publish("main", "alpha", Key, "item", "finding", Fix);
        ledger.Publish("main", "alpha", Key, "item", "finding", Fix);
        Assert.Equal("item", Assert.Single(Assert.Single(ledger.Read("main", "alpha")).ItemIds));
    }

    private sealed class InterruptedWriter : IAtomicJsonFileWriter
    {
        private bool _fail = true;
        public void Write(string path, string content)
        {
            if (_fail)
            {
                _fail = false;
                throw new IOException("Injected interruption.");
            }
            new AtomicJsonFileWriter().Write(path, content);
        }
    }

    [Fact]
    public void Identity_survives_removal_of_the_timeout_wrapper()
    {
        var old = ToolUseFingerprint.CheckFamily("timeout 1500 scripts/agent-check.sh build");
        Assert.Equal("agent-check build", old);
        Assert.Equal(Key, ToolUseFindingKey.For("G5", old));
        Assert.Matches("^tuf-G5-[0-9a-f]{8}$", Key.FindingId);
        Assert.NotEqual(Key.FindingId, ToolUseFindingKey.For("G7", old).FindingId);
        Assert.NotEqual(Key.FindingId, ToolUseFindingKey.For("G5", "agent-check test").FindingId);
    }

    [Theory]
    [InlineData(1, "improved")]
    [InlineData(4, "improved")]
    [InlineData(8, "not-improved")]
    public void Published_items_survive_restart_and_measure_the_first_complete_week(int reruns, string expected)
    {
        var store = new ToolUseFindingLedger(_directory, new AtomicJsonFileWriter());
        store.Publish("main", "alpha", Key, "item", "finding", Fix.AddDays(-10));
        Assert.Equal("new", Assert.Single(store.Read("main", "alpha")).State);
        store.Publish("main", "alpha", Key, "draft", "proposal", Fix.AddDays(-9));
        store.Publish("main", "alpha", Key, "draft", "proposal", Fix.AddDays(-9));
        var proposed = Assert.Single(store.Read("main", "alpha"));
        Assert.Equal("proposed", proposed.State);
        Assert.Equal(["item", "draft"], proposed.ItemIds);
        var card = new TeamMemberItemV1("draft", "warden", "operations-warden", "proposal", "Build", "Fix", null,
            [], 4, 4, 1, 0, 60, "stable", "accepted", Fix.AddDays(-9), Fix, [], PromotedTaskKey: "AGT-7");
        var digests = new ToolUseDigestStore(Path.Combine(_directory, "digests"));
        digests.AppendMany(Week(-1, 8));
        digests.AppendMany(Week(1, reruns).Take(19).ToArray());
        var windows = new List<DateTime>();
        void Refresh(DateTime end) => store.Refresh("main", "alpha", [card],
            key => key == "AGT-7" ? new("abc123", Fix) : null, end, (since, until) =>
            {
                windows.Add(since);
                return digests.Read(since, until);
            });

        Refresh(Fix.AddDays(6));
        Assert.Equal([Fix.AddDays(-7)], windows);
        Refresh(Fix.AddDays(7));
        var pending = Assert.Single(store.Read("main", "alpha"));
        Assert.Equal("fix-landed", pending.State);
        Assert.Equal("abc123", pending.FixCommit);
        Assert.Equal(.40, pending.Before!.Share);
        Assert.Null(pending.After);
        digests.Append(Week(1, reruns).Last());
        Refresh(Fix.AddDays(7));
        var reopened = new ToolUseFindingLedger(_directory, new AtomicJsonFileWriter());
        var row = Assert.Single(reopened.Read("main", "alpha"));
        Assert.Equal(expected, row.State);
        Assert.Equal(20, row.After!.Attempts);
        Assert.Equal(Fix, row.After.Since);
        Assert.Equal(Fix, row.Before!.Until);
        Assert.Equal(reruns / 20d, row.After.Share);
        Assert.Equal(expected == "not-improved", row.Summary.AlertPending);
        Assert.Empty(reopened.Read("main", "other"));
        Assert.Empty(reopened.Read("second", "alpha"));
        var view = ToolUseWeeklyFold.Fold("alpha", "current", Fix, Fix.AddDays(7),
            digests.Read(Fix, Fix.AddDays(7)), [row.Summary]);
        Assert.Equal(expected, Assert.Single(view.OpenFindings).State);
        Assert.Contains(Key, view.FindingKeys);
        if (row.Summary.AlertPending)
        {
            var digest = new TeamMemberToolUseDigest(view, view, true);
            var alert = Assert.Single(TeamMemberOccurrenceService.ToolUseAlerts(digest));
            Assert.Equal(Key.FindingId, alert.FindingId);
            Assert.Contains(alert.Evidence, e => e.Ref == "tool-use.finding-not-improved" && e.Measured);
            var line = TeamMemberOccurrenceService.WithMeasurements(alert with
            {
                Kind = TeamMemberItemKinds.ReportLine, Title = "tool-use", Body = "Measured this week.",
            }, digest);
            Assert.Contains("not-improved", line.Body);
            Assert.Contains(Key.FindingId, line.Body);
            reopened.Publish("main", "alpha", Key, "alert", "finding", Fix.AddDays(7), alert: true);
            Assert.False(Assert.Single(reopened.Read("main", "alpha")).Summary.AlertPending);
        }
        windows.Clear();
        Refresh(Fix.AddDays(14));
        Assert.Empty(windows);
    }

    [Theory]
    [InlineData(1, "improved")]
    [InlineData(8, "not-improved")]
    public void Proposal_linked_during_measurement_gets_its_own_comparison_after_restart(int reruns, string verdict)
    {
        var store = new ToolUseFindingLedger(_directory, new AtomicJsonFileWriter());
        var first = new TeamMemberItemV1("draft", "warden", "operations-warden", "proposal", "Build", "Fix", null,
            [], 4, 4, 1, 0, 60, "stable", "accepted", Fix.AddDays(-9), Fix, [], PromotedTaskKey: "AGT-7");
        var second = first with { Id = "follow-up", CreatedAtUtc = Fix.AddDays(1), PromotedTaskKey = "AGT-8" };
        var resolved = first with { Id = "issue", Kind = "finding", State = "resolved", PromotedTaskKey = null };
        var samples = Week(-1, 8).Concat(Week(1, reruns)).Concat(Week(8, 1)).ToArray();
        ToolUseFix? Integrated(string card) => card switch
        {
            "AGT-7" => new("abc", Fix),
            "AGT-8" => new("def", Fix.AddDays(7)),
            _ => throw new InvalidOperationException(),
        };
        store.Publish("main", "alpha", Key, resolved.Id, resolved.Kind, Fix.AddDays(-10));
        store.Publish("main", "alpha", Key, first.Id, first.Kind, first.CreatedAtUtc);
        store.Refresh("main", "alpha", [first], Integrated, Fix.AddDays(1), (_, _) => samples);
        store.Publish("main", "alpha", Key, second.Id, second.Kind, second.CreatedAtUtc);
        store.Refresh("main", "alpha", [first, second], Integrated, Fix.AddDays(7), (_, _) => samples);
        var measured = Assert.Single(store.Read("main", "alpha"));
        Assert.Equal(verdict, measured.State);
        if (measured.Summary.AlertPending)
            store.Publish("main", "alpha", Key, "alert", "finding", Fix.AddDays(7), alert: true);

        var reopened = new ToolUseFindingLedger(_directory, new AtomicJsonFileWriter());
        reopened.Publish("main", "alpha", Key, second.Id, second.Kind, second.CreatedAtUtc);
        var items = new[] { resolved, first, second };
        reopened.Refresh("main", "alpha", items, _ => null, null, (_, _) => throw new InvalidOperationException());
        var proposed = Assert.Single(reopened.Read("main", "alpha"));
        Assert.Equal("proposed", proposed.State);
        Assert.Equal("AGT-8", proposed.CardKey);
        Assert.Null(proposed.Before);
        Assert.Null(proposed.AlertItemId);
        reopened.Refresh("main", "alpha", items, Integrated, Fix.AddDays(14), (_, _) => samples);
        var row = Assert.Single(reopened.Read("main", "alpha"));
        Assert.Equal("AGT-8", row.CardKey);
        Assert.Equal("def", row.FixCommit);
        Assert.Equal("improved", row.State);
        Assert.Equal(Fix.AddDays(7), row.Before!.Until);
        Assert.Equal(reruns / 20d, row.Before.Share);
        Assert.Equal(.05, row.After!.Share);
        var prior = Assert.Single(row.EarlierFixes);
        Assert.Equal("AGT-7", prior.CardKey);
        Assert.Equal("abc", prior.FixCommit);
        Assert.Equal(verdict, prior.State);
        Assert.Equal(measured.After, prior.After);
        reopened.Refresh("main", "alpha", items, Integrated, Fix.AddDays(21), (_, _) => throw new InvalidOperationException());
        Assert.Single(Assert.Single(reopened.Read("main", "alpha")).EarlierFixes);
    }

    [Theory]
    [InlineData(7, 8, "improved")]
    [InlineData(14, 1, "not-improved")]
    public void Overlapping_fixes_keep_their_first_qualifying_week_even_after_a_missed_fold(
        int foldDay, int initialReruns, string firstState)
    {
        var store = new ToolUseFindingLedger(_directory, new AtomicJsonFileWriter());
        var first = new TeamMemberItemV1("draft", "warden", "operations-warden", "proposal", "Build", "Fix", null,
            [], 4, 4, 1, 0, 60, "stable", "accepted", Fix.AddDays(-9), Fix, [], PromotedTaskKey: "AGT-7");
        var second = first with { Id = "follow-up", CreatedAtUtc = Fix.AddDays(-2), PromotedTaskKey = "AGT-8" };
        ToolUseFix? Integrated(string card) => card switch
        {
            "AGT-7" => new("abc", Fix.AddDays(-1)),
            "AGT-8" => new("def", Fix),
            _ => throw new InvalidOperationException(),
        };
        var samples = Week(-8, initialReruns).Concat(Week(-1, 4)).Concat(Week(1, 2)).ToArray();
        store.Publish("main", "alpha", Key, first.Id, first.Kind, first.CreatedAtUtc);
        store.Refresh("main", "alpha", [first], Integrated, null, (_, _) => throw new InvalidOperationException());
        store.Publish("main", "alpha", Key, second.Id, second.Kind, second.CreatedAtUtc);
        store.Refresh("main", "alpha", [first, second], Integrated, Fix.AddDays(foldDay), (_, _) => samples);

        var reopened = new ToolUseFindingLedger(_directory, new AtomicJsonFileWriter());
        var row = Assert.Single(reopened.Read("main", "alpha"));
        var prior = Assert.Single(row.EarlierFixes);
        Assert.Equal("abc", prior.FixCommit);
        Assert.Equal(initialReruns / 20d, prior.Before!.Share);
        Assert.Equal(firstState, prior.State);
        Assert.Equal("def", row.FixCommit);
        Assert.Equal(.20, row.Before!.Share);
        Assert.Equal(Fix, row.After!.Since);
        Assert.Equal(Fix.AddDays(7), row.After.Until);
        Assert.Equal(.10, row.After.Share);
        Assert.Equal(prior.After, row.After);
        Assert.Equal("improved", row.State);
        if (firstState == "not-improved")
        {
            var view = ToolUseWeeklyFold.Fold("alpha", "current", Fix, Fix.AddDays(7), samples, row.WeeklySummaries().ToArray());
            var alert = Assert.Single(TeamMemberOccurrenceService.ToolUseAlerts(new(view, view, true)));
            Assert.Equal(Key.FindingId, alert.FindingId);
            reopened.Publish("main", "alpha", Key, "alert", "finding", Fix.AddDays(foldDay), alert: true);
            var acknowledged = Assert.Single(reopened.Read("main", "alpha"));
            Assert.False(Assert.Single(acknowledged.WeeklySummaries()).AlertPending);
        }
        reopened.Refresh("main", "alpha", [first, second], Integrated, Fix.AddDays(21),
            (_, _) => throw new InvalidOperationException());
        Assert.Single(Assert.Single(reopened.Read("main", "alpha")).EarlierFixes);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(19)]
    public void Missing_first_baseline_does_not_block_an_independent_follow_up_after_restart(int attempts)
    {
        var store = new ToolUseFindingLedger(_directory, new AtomicJsonFileWriter());
        var first = new TeamMemberItemV1("draft", "warden", "operations-warden", "proposal", "Build", "Fix", null,
            [], 4, 4, 1, 0, 60, "stable", "accepted", Fix.AddDays(-9), Fix, [], PromotedTaskKey: "AGT-7");
        var second = first with { Id = "follow-up", CreatedAtUtc = Fix.AddDays(1), PromotedTaskKey = "AGT-8" };
        var samples = Week(1, 8).Concat(Week(8, 1).Take(attempts)).Concat(Week(15, 8).Take(attempts)).ToArray();
        ToolUseFix Integrated(string card) => card == "AGT-7" ? new("abc", Fix) : new("def", Fix.AddDays(7));
        store.Publish("main", "alpha", Key, first.Id, first.Kind, first.CreatedAtUtc);
        store.Refresh("main", "alpha", [first], Integrated, Fix.AddDays(7), (_, _) => samples);
        store.Publish("main", "alpha", Key, second.Id, second.Kind, second.CreatedAtUtc);

        void CheckFold(ToolUseFindingLedger ledger, int day)
        {
            ledger.Refresh("main", "alpha", [first, second], Integrated, Fix.AddDays(day), (_, _) => samples);
            var row = Assert.Single(ledger.Read("main", "alpha"));
            if (attempts < 20)
            {
                Assert.Equal("missing-baseline", row.State);
                Assert.Null(row.Before);
                Assert.Null(row.After);
                Assert.Empty(row.EarlierFixes);
                return;
            }

            Assert.Equal("def", row.FixCommit);
            Assert.Equal("improved", row.State);
            Assert.Equal(.40, row.Before!.Share);
            Assert.Equal(.05, row.After!.Share);
            Assert.Equal(Fix.AddDays(7), row.After.Since);
            var prior = Assert.Single(row.EarlierFixes);
            Assert.Equal("abc", prior.FixCommit);
            Assert.Equal("missing-baseline", prior.State);
            Assert.Null(prior.Before);
            Assert.Null(prior.After);
            Assert.False(Assert.Single(row.WeeklySummaries()).AlertPending);
        }

        CheckFold(store, 14);
        var reopened = new ToolUseFindingLedger(_directory, new AtomicJsonFileWriter());
        CheckFold(reopened, 21);
        if (attempts < 20)
        {
            var backfilled = Week(-1, 8).Concat(samples).ToArray();
            reopened.Refresh("main", "alpha", [first, second], Integrated, Fix.AddDays(21), (_, _) => backfilled);
            var recovered = Assert.Single(reopened.Read("main", "alpha"));
            Assert.Equal("abc", recovered.FixCommit);
            Assert.Equal(Fix, recovered.After!.Since);
            Assert.Equal("not-improved", recovered.State);
        }
    }

    [Theory]
    [InlineData(true, 20, false)]
    [InlineData(false, 20, false)]
    [InlineData(true, 19, false)]
    [InlineData(true, 20, true)]
    public void Archived_baseline_retry_after_restart_respects_the_next_fix_and_closure(
        bool backfill, int attempts, bool close)
    {
        var store = new ToolUseFindingLedger(_directory, new AtomicJsonFileWriter());
        var first = new TeamMemberItemV1("draft", "warden", "operations-warden", "proposal", "Build", "Fix", null,
            [], 4, 4, 1, 0, 60, "stable", "accepted", Fix.AddDays(-9), Fix, [], PromotedTaskKey: "AGT-7");
        var second = first with { Id = "follow-up", CreatedAtUtc = Fix.AddDays(1), PromotedTaskKey = "AGT-8" };
        ToolUseFix Integrated(string card) => card == "AGT-7" ? new("abc", Fix) : new("def", Fix.AddDays(7));
        var samples = Week(1, 8).Take(attempts).Concat(Week(8, 1)).ToArray();
        store.Publish("main", "alpha", Key, first.Id, first.Kind, first.CreatedAtUtc);
        store.Publish("main", "alpha", Key, second.Id, second.Kind, second.CreatedAtUtc);
        store.Refresh("main", "alpha", [first, second], Integrated, Fix.AddDays(14), (_, _) => samples);
        var alert = first with { Id = "alert", Kind = "finding", State = "resolved", PromotedTaskKey = null };
        store.Publish("main", "alpha", Key, alert.Id, alert.Kind, Fix.AddDays(14), alert: true);
        if (close)
            store.Refresh("main", "alpha", [first, second, alert], Integrated, null, (_, _) => throw new InvalidOperationException());
        var original = Assert.Single(store.Read("main", "alpha"));
        Assert.Equal(close ? "closed" : "improved", original.State);
        Assert.Equal("missing-baseline", Assert.Single(original.EarlierFixes).State);

        var qualifies = backfill && attempts == 20 && !close;
        var reopened = new ToolUseFindingLedger(_directory, qualifies ? new AtomicJsonFileWriter() : new InterruptedWriter());
        var logs = backfill ? Week(-1, 8).Concat(samples).ToArray() : samples;
        reopened.Refresh("main", "alpha", [first, second], _ => throw new InvalidOperationException(), Fix.AddDays(21),
            (_, _) => close ? throw new InvalidOperationException() : logs);
        var row = Assert.Single(reopened.Read("main", "alpha"));
        Assert.Equal(original with { ItemIds = row.ItemIds, EarlierFixes = row.EarlierFixes }, row);
        Assert.Equal(original.ItemIds, row.ItemIds);
        var prior = Assert.Single(row.EarlierFixes);
        if (!qualifies)
        {
            Assert.Equal(Assert.Single(original.EarlierFixes), prior);
            return;
        }
        Assert.Equal("abc", prior.FixCommit);
        Assert.Equal("not-improved", prior.State);
        Assert.Equal(Fix.AddDays(-7), prior.Before!.Since);
        Assert.Equal(.40, prior.Before.Share);
        Assert.Equal(Fix, prior.After!.Since);
        Assert.Equal(.40, prior.After.Share);
        reopened.Refresh("main", "alpha", [first, second], Integrated, Fix.AddDays(28),
            (_, _) => throw new InvalidOperationException());
    }

    [Fact]
    public void Resolved_findings_close_without_erasing_the_item_link()
    {
        var ledger = new ToolUseFindingLedger(_directory, new AtomicJsonFileWriter());
        ledger.Publish("main", "alpha", Key, "row", "finding", Fix);
        var item = new TeamMemberItemV1("row", "warden", "operations-warden", "finding", "Build", "Fix", null,
            [], 4, 4, 1, 0, 60, "stable", "resolved", Fix, Fix, []);
        ledger.Refresh("main", "alpha", [item], _ => throw new InvalidOperationException(), Fix,
            (_, _) => throw new InvalidOperationException());
        var closed = Assert.Single(ledger.Read("main", "alpha"));
        Assert.Equal("closed", closed.State);
        Assert.Equal("row", Assert.Single(closed.ItemIds));
    }

    [Fact]
    public void Sparse_or_unrelated_attempts_and_missing_denominators_cannot_confirm_a_fix()
    {
        var row = new ToolUseFinding(Key.FindingId, Key.Class, Build, Key.Metric, Fix.AddDays(-8), "alpha", [],
            "AGT-7", "abc", Fix, State: "fix-landed");
        var samples = Week(-1, 8).Concat(Week(1, 1).Take(19)).ToList();
        samples.Add(samples.Last());
        samples.Add(samples.Last() with { AttemptId = "lint", ChecksByFamily = new Dictionary<string, int> { ["lint"] = 10 } });
        var result = row.Measure(Fix.AddDays(7), (_, _) => samples);
        Assert.Equal("fix-landed", result.State);
        Assert.Null(result.After);
        Assert.Null(row.Measure(Fix.AddDays(7), (_, _) => Week(1, 0)).Before);
    }

    [Fact]
    public void Family_breakdowns_exclude_other_checks_in_the_same_attempt()
    {
        var family = Week(1, 0).Select(d => d with
        {
            FailedChecksByFamily = new Dictionary<string, int> { [Build] = 1 },
            CheckSecondsByFamily = new Dictionary<string, double> { [Build] = 3 },
            WallSecondsByClass = new Dictionary<string, double> { ["shell"] = 10 },
            CheckWallSeconds = 10,
            StatusCommands = new(10, 0, 4),
        }).ToArray();
        double Figure(string group) => ToolUseMeasurementPolicy.Measure(ToolUseFindingKey.For(group, Build),
            Fix, Fix.AddDays(7), family)!.Share;
        Assert.Equal(1, Figure("G1"));
        Assert.Equal(.40, Figure("G4"));
        Assert.Equal(.30, Figure("G7"));
    }

    [Theory]
    [InlineData("G1", .14, "improved")]
    [InlineData("G4", .30, "not-improved")]
    [InlineData("G7", .84, "improved")]
    public void Thresholds_use_the_unrounded_share(string group, double share, string state)
    {
        var before = new ToolUseMeasurement(Fix.AddDays(-7), Fix, 5, share);
        Assert.Equal(state, ToolUseMeasurementPolicy.Verdict(ToolUseFindingKey.For(group, Build), before,
            new(Fix, Fix.AddDays(7), 20, share)));
    }

    private static ToolUseDigest[] Week(int day, int reruns) => Enumerable.Range(0, 20).Select(i => new ToolUseDigest
    {
        AttemptId = $"{day}-{i}", StartedAt = Fix.AddDays(day), WatchPath = "/alpha", TaskKey = "AGT-7",
        CheckCalls = 11, ChecksByFamily = new Dictionary<string, int> { [Build] = 1, ["dotnet test"] = 10 },
        TimeoutReruns = i < reruns ? [new(Build, 1, 1)] : [],
    }).ToArray();

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
