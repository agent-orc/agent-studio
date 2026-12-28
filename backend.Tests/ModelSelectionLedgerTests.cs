using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ModelSelectionLedgerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "selection-ledger-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = new(2026, 11, 4, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Attention_uses_class_waits_instead_of_a_single_provider_limit()
    {
        var ledger = Create(_now);
        var limits = new AgentStudio.Runner.ProviderLimitRegistry();
        limits.Record(new("claude", _now.UtcDateTime, _now.AddHours(1).UtcDateTime, "quota", true));
        var source = new AgentStudio.Operator.OperatorProviderLimitFactSource(limits, ledger);
        Assert.Empty(source.Collect(_now.UtcDateTime)!);
        Assert.True(ledger.Append(Sample(_now) with { Kind = "waiting", To = null,
            Reason = "waiting: no provider can take this class" }));
        Assert.Single(source.Collect(_now.UtcDateTime)!);
        Assert.True(ledger.Append(Sample(_now) with { Id = "switch" }));
        Assert.Empty(source.Collect(_now.UtcDateTime)!);
        Assert.True(ledger.Append(Sample(_now) with { Id = "hard-wait", Kind = "waiting", To = null, Rule = "pin" }));
        Assert.Empty(source.Collect(_now.UtcDateTime)!);
    }

    [Fact]
    public void Execution_usage_counts_completed_calls_once_and_filters_projects()
    {
        var ledger = Create(_now);
        var selected = Sample(_now);
        Assert.True(ledger.Append(selected));
        Assert.Empty(ledger.ExecutionUsage(_now.AddMinutes(-1), new HashSet<string> { "demo" }));
        Assert.True(ledger.RecordExecution(selected.Id, ProviderCallCauses.Completed));
        Assert.False(ledger.RecordExecution(selected.Id, ProviderCallCauses.Completed));
        var usage = Assert.Single(ledger.ExecutionUsage(_now.AddMinutes(-1), new HashSet<string> { "demo" }));
        Assert.Equal("codex", usage.Provider);
        Assert.Equal(1, usage.Executions);
        Assert.Equal(1, usage.SwitchExecutions);
        Assert.Empty(ledger.ExecutionUsage(_now.AddMinutes(-1), new HashSet<string> { "other" }));
    }

    [Fact]
    public void Return_to_primary_does_not_count_as_a_fallback_execution()
    {
        var ledger = Create(_now);
        var returned = Sample(_now) with { Kind = "returned" };
        ledger.Append(returned);
        Assert.True(ledger.RecordExecution(returned.Id, ProviderCallCauses.Completed));
        var usage = Assert.Single(ledger.ExecutionUsage(_now.AddMinutes(-1), new HashSet<string> { "demo" }));
        Assert.Equal(0, usage.SwitchExecutions);
    }

    [Fact]
    public void Task_server_reports_use_stored_routing_and_replay_once_after_restart()
    {
        var ledger = Create(_now);
        var selected = Sample(_now) with { Host = "assigned-host", ExecutorId = "assigned-executor", AttemptId = "decision" };
        var unscoped = selected with { Id = "unscoped", ExecutorId = null };
        Assert.True(ledger.Append(selected));
        Assert.True(ledger.Append(unscoped));
        var assignment = new ModelRouteAssignment(selected.Id, "decision", "issued-run", "assigned-executor",
            "assigned-host", "demo", "DEMO-1", null, new("codex", "gpt-6-sol", "high"));
        var report = new ModelRouteExecutionReport(assignment, true, ProviderCallCauses.LimitReached);
        Assert.False(ledger.RecordExecution(selected.Id, ProviderCallCauses.Completed));

        foreach (var unbound in new[]
        {
            assignment with { Host = "other-host" },
            assignment with { ExecutorId = "other-executor" },
            assignment with { Project = "other-project" },
            assignment with { TaskKey = "other-task" },
            assignment with { DecisionId = "other-decision" },
            assignment with { AttemptId = assignment.DecisionId },
            assignment with { SelectionId = unscoped.Id },
        })
        {
            Assert.Equal(ModelSelectionExecutionStatus.Rejected,
                ledger.RecordTaskServerExecution(report with { Assignment = unbound }, out var rejectedProvider));
            Assert.Null(rejectedProvider);
        }
        Assert.Equal(ModelSelectionExecutionStatus.Recorded, ledger.RecordTaskServerExecution(report, out var provider));
        Assert.Equal(selected.To!.CliType, provider);

        var restored = Create(_now);
        var executed = Assert.Single(restored.Query().Events, entry => entry.Kind == "executed");
        Assert.Equal(selected.Host, executed.Host);
        Assert.Equal(selected.Project, executed.Project);
        Assert.Equal(assignment.AttemptId, executed.AttemptId);
        Assert.Equal(assignment.ExecutorId, executed.ExecutorId);
        Assert.Equal(selected.To.CliType, executed.ExecutionProvider);
        Assert.Equal((true, ProviderCallCauses.LimitReached), (executed.ProviderFailure, executed.Cause));
        Assert.Equal(ModelSelectionExecutionStatus.Duplicate, restored.RecordTaskServerExecution(report, out var replayedProvider));
        Assert.Null(replayedProvider);
        Assert.Equal(ModelSelectionExecutionStatus.Rejected, restored.RecordTaskServerExecution(
            report with { Assignment = assignment with { AttemptId = "another-run" } }, out _));
    }

    [Fact]
    public void An_entry_without_a_cause_can_still_be_read_and_replayed()
    {
        var selected = Sample(_now) with { Host = "assigned-host", ExecutorId = "assigned-executor", AttemptId = "decision" };
        Assert.True(Create(_now).Append(selected));
        var report = new ModelRouteExecutionReport(new(selected.Id, "decision", "issued-run", "assigned-executor",
            "assigned-host", "demo", "DEMO-1", null, new("codex", "gpt-6-sol", "high")), true, ProviderCallCauses.TimedOut);
        Assert.Equal(ModelSelectionExecutionStatus.Recorded, Create(_now).RecordTaskServerExecution(report, out _));
        var file = Directory.GetFiles(_root, "*.jsonl", SearchOption.AllDirectories).Single();
        var text = File.ReadAllText(file);
        Assert.Contains("\"cause\":\"timed-out\"", text);
        File.WriteAllText(file, text.Replace(",\"cause\":\"timed-out\"", ""));

        var restored = Create(_now);
        var executed = Assert.Single(restored.Query().Events, entry => entry.Kind == "executed");
        Assert.Null(executed.Cause);
        Assert.True(executed.ProviderFailure);
        Assert.Equal(ModelSelectionExecutionStatus.Duplicate, restored.RecordTaskServerExecution(report, out _));
    }

    [Fact]
    public void RoundTrip_RedactsAndFiltersWithIdempotentIngestion()
    {
        var ledger = Create(_now);
        var entry = Sample(_now) with { Evidence = new ModelSelectionEvidence("token=private " + new string('a', 350), "provider-rejected") };
        Assert.True(ledger.Append(entry));
        Assert.False(ledger.Append(entry));
        var restored = Create(_now);
        var result = restored.Query(provider: "codex", project: "demo", consumer: "remote-claim", rule: "quota-cap", from: "opus-5", to: "gpt-6-sol");
        var saved = Assert.Single(result.Events);
        Assert.Equal(entry.Id, saved.Id);
        Assert.Equal("opus-5", saved.From?.Model);
        Assert.Equal("gpt-6-sol", saved.To?.Model);
        Assert.DoesNotContain("private", saved.Evidence?.Excerpt);
        Assert.True(saved.Evidence?.Excerpt?.Length <= 300);
        Assert.Empty(restored.Query(provider: "gemini").Events);
        Assert.Equal(entry.Id, Assert.Single(restored.Query(taskKey: "DEMO-1", eventId: entry.Id).Events).Id);
        Assert.Empty(restored.Query(taskKey: "other-card", eventId: entry.Id).Events);
        Assert.Empty(restored.Query(since: _now.AddMinutes(1)).Events);
        Assert.Equal(entry.Id, Assert.Single(restored.Query(since: _now.AddMinutes(-1), until: _now.AddMinutes(1)).Events).Id);
    }

    [Fact]
    public void Retention_RemovesDay91AndKeepsSummary()
    {
        var old = _now.AddDays(-91);
        var ledger = Create(old);
        Assert.True(ledger.Append(Sample(old)));
        var restarted = Create(_now);
        Assert.Empty(restarted.Query().Events);
        Assert.False(File.Exists(Path.Combine(restarted.DirectoryPath, $"{old:yyyy-MM-dd}.jsonl")));
        var summary = Path.Combine(restarted.DirectoryPath, $"{old:yyyy-MM-dd}.summary.json");
        Assert.True(File.Exists(summary));
        Assert.Contains("quota-cap", File.ReadAllText(summary));
    }

    [Fact]
    public void RepeatedWaitsCollapseAndActiveProjectionRestarts()
    {
        var ledger = Create(_now);
        var wait = Sample(_now) with { Kind = "waiting", To = null };
        Assert.True(ledger.Append(wait));
        Assert.True(ledger.Append(wait with { Id = "second" }));
        Assert.Equal(2, Assert.Single(ledger.Query().Events).Count);
        Assert.True(ledger.Append(Sample(_now) with { Id = "switch" }));
        Assert.Equal(ledger.Active(), Create(_now).Active());
        var returned = ledger.ReturnToPrimary("remote-claim", "demo", "DEMO-1",
            new ModelSelectionRoute("claude", "opus-5", "high"), "Primary quota recovered");
        Assert.NotNull(returned);
        Assert.Equal("switch", returned.ClosesId);
        Assert.Equal("returned", returned.Kind);
        Assert.Empty(ledger.Active());
        Assert.Empty(Create(_now).Active());
    }

    [Fact]
    public void HealthClearClosesTheMatchingHostModelWithoutAStoredMarkId()
    {
        var ledger = Create(_now);
        var mark = Sample(_now) with
        {
            Kind = "health-marked", Host = "host-a", Rule = "model-capacity",
            From = new("codex", "gpt-6-sol", "medium"),
            To = new("codex", "gpt-6-sol", "medium"), ReturnToPrimaryAt = _now.AddHours(1),
        };
        Assert.True(ledger.Append(mark));
        Assert.True(ledger.Append(mark with { Id = "other-host", Host = "host-b" }));
        Assert.True(ledger.Append(mark with { Id = "cleared", Kind = "health-cleared",
            At = _now.AddMinutes(1), ReturnToPrimaryAt = null }));

        Assert.Equal("other-host", Assert.Single(ledger.Active()).Id);
        Assert.Equal("other-host", Assert.Single(Create(_now).Active()).Id);
    }

    private ModelSelectionLedger Create(DateTimeOffset now)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build();
        return new ModelSelectionLedger(config, new FixedTime(now));
    }

    private static ModelSelectionEvent Sample(DateTimeOffset at) => new()
    {
        Id = "first", At = at, Kind = "switched", Consumer = "remote-claim", Project = "demo", TaskKey = "DEMO-1",
        From = new("claude", "opus-5", "high"), To = new("codex", "gpt-6-sol", "high"),
        Rule = "quota-cap", Reason = "Weekly cap reached", ReturnToPrimaryAt = at.AddHours(3),
        Quota = new("claude", "Weekly", 98, 95, 100, at.AddHours(3), 12),
        Equivalence = new("demanding", "TokenEconomy 0.3.7", "catalogue"),
        PricePerMTok = new(15, 10),
    };

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
