using System.Net;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Projects;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5244: a review step move of a distribution round writes the step route through the
/// step-route writer and undoes it at its expiry, also after a backend restart. An undo refused
/// because a later write changed the step ends the move as superseded; a hard pin is never moved.
/// </summary>
public sealed class StepMoveTests : IDisposable
{
    private const string Project = "Move Project";
    private const string Step = "aspect-code-quality";
    private const string Type = "task";
    private static readonly DateTime Reset = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly SelectionRoute Claude = new("claude", "claude-opus-5-5", "high");
    private static readonly SelectionRoute Codex = new("codex", "gpt-6-sol", "medium");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "step-moves-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
    private string Watch => Path.Combine(_root, "cards");
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private IConfiguration Config()
    {
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(Watch, state));
        return new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = Watch,
            ["WatchPaths:0:RootPath"] = Watch,
        }).Build();
    }

    /// <summary>A fresh backend: every service is built again over the same files.</summary>
    private (StepMoveService Moves, ProjectSettingsService Settings, CardMoveStore Store, OrchestratorLog Feed) Backend(
        Action<string>? replan = null)
    {
        var config = Config();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var store = new CardMoveStore(config, new AtomicJsonFileWriter());
        var log = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, config);
        var moves = new StepMoveService(store, settings, new StepRouteWriter(settings, replan ?? (_ => { })),
            new DistributionFeed(scanner, log), _clock, config, NullLogger<StepMoveService>.Instance);
        return (moves, settings, store, log);
    }

    private static QuotaOutlookWindow Window(string provider, double used, DateTime reset) =>
        new(provider, null, "Weekly", used, reset, (reset - new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc)).TotalHours,
            95, 85, 95 - used, used, null, null, "fresh", 1);

    private static DistributionAction Action(string project = Project) =>
        new("step-move", project, "use-before-reset", Reset, Window("claude", 95, Reset),
            new(Codex, null, 2, 2, "standard", 1), Type, Step);

    private static StepMoveRequest Request(DistributionDecision decision, string round = "round-1") =>
        new(Project, Type, Step, round, "decision-1", "Use Codex for review while Claude is in its reset tail", decision);

    private static DistributionDecision Allowed(params DistributionAction[] actions) => new([], actions, [], actions);

    private void SeedClaudeRoute(ProjectSettingsService settings, string pin = "preference") =>
        settings.SetPipelineStep(Project, Type, Step, new PipelineStepSetting
        {
            Enabled = true, CliType = Claude.CliType, Model = Claude.Model, ThinkingLevel = Claude.ThinkingLevel, PinMode = pin,
        }, synchronizeModelRoute: true);

    private List<OrchestratorLogEntry> Events(OrchestratorLog log) =>
        log.Read(Watch).Where(entry => entry.Topic == OrchestratorLogTopics.DistributionStepMove).ToList();

    [Fact]
    public void StepMove_applies_through_the_writer_and_restores_the_original_route_at_until()
    {
        var backend = Backend();
        SeedClaudeRoute(backend.Settings);
        var before = backend.Settings.PreviewStepRoute(Project, Type, Step);

        var applied = backend.Moves.Apply(Request(Allowed(Action())), "operator");
        Assert.Null(applied.Reason);
        var move = Assert.IsType<StepMove>(applied.Move);
        Assert.Equal(DistributionMoveStatus.Active, move.Status);
        Assert.Equal(Reset, move.Until);
        Assert.Equal(Claude, move.From);
        Assert.False(string.IsNullOrWhiteSpace(move.StepName));
        var change = Assert.Single(StepRouteEndpoints.History(backend.Settings, Project));
        Assert.Equal(change.Id, move.ChangeId);
        Assert.Contains("round round-1", change.Reason);
        Assert.Contains("decision record decision-1", change.Reason);
        Assert.Equal("codex", backend.Settings.PreviewStepRoute(Project, Type, Step).Setting?.CliType);
        Assert.Equal(Codex, backend.Settings.PreviewStepRoute(Project, Type, Step).Selection?.Primary);
        Assert.Equal(move, backend.Moves.Apply(Request(Allowed(Action())), "operator").Move);
        Assert.Equal("active-move", backend.Moves.Apply(Request(Allowed(Action()), "round-2"), "operator").Reason);

        _clock.Advance(TimeSpan.FromMinutes(119));
        Assert.Single(backend.Moves.Reconcile());
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(backend.Moves.Reconcile());

        var ended = Assert.Single(backend.Store.ReadStepMoves());
        Assert.Equal(DistributionMoveStatus.Restored, ended.Status);
        Assert.Equal("expired", ended.EndReason);
        var history = Assert.Single(StepRouteEndpoints.History(backend.Settings, Project));
        Assert.NotNull(history.UndoneAt);
        Assert.Equal(before.Setting, Assert.Single(history.Steps).BeforeSetting);
        Assert.Equal(before.Setting, backend.Settings.PreviewStepRoute(Project, Type, Step).Setting);
        Assert.Equal(before.Selection, backend.Settings.PreviewStepRoute(Project, Type, Step).Selection);
        Assert.Equal(new[] { $"{OrchestratorLogTopics.DistributionStepMove}:{move.Id}:apply",
                $"{OrchestratorLogTopics.DistributionStepMove}:{move.Id}:restored" },
            Events(backend.Feed).Select(entry => entry.ReceiptId));
    }

    [Fact]
    public void StepMove_restores_after_a_backend_restart_once_until_has_passed()
    {
        var first = Backend();
        SeedClaudeRoute(first.Settings);
        var before = first.Settings.PreviewStepRoute(Project, Type, Step);
        var move = Assert.IsType<StepMove>(first.Moves.Apply(Request(Allowed(Action())), "operator").Move);

        _clock.Advance(TimeSpan.FromHours(3));
        var restarted = Backend();
        Assert.Equal("codex", restarted.Settings.PreviewStepRoute(Project, Type, Step).Setting?.CliType);
        Assert.Empty(restarted.Moves.Reconcile());

        Assert.Equal(DistributionMoveStatus.Restored, Assert.Single(restarted.Store.ReadStepMoves()).Status);
        Assert.Equal(before.Setting, restarted.Settings.PreviewStepRoute(Project, Type, Step).Setting);
        Assert.NotNull(Assert.Single(StepRouteEndpoints.History(restarted.Settings, Project), c => c.Id == move.ChangeId).UndoneAt);
    }

    [Fact]
    public void StepMove_keeps_a_write_whose_replan_failed_and_restores_it()
    {
        var backend = Backend(_ => throw new InvalidOperationException("Re-plan failed after the write."));
        SeedClaudeRoute(backend.Settings);
        var before = backend.Settings.PreviewStepRoute(Project, Type, Step);
        var move = Assert.IsType<StepMove>(backend.Moves.Apply(Request(Allowed(Action())), "operator").Move);
        Assert.Equal(DistributionMoveStatus.Active, move.Status);
        Assert.NotNull(move.ChangeId);

        _clock.Advance(TimeSpan.FromHours(2));
        var restarted = Backend();
        restarted.Moves.Reconcile();
        Assert.Equal(DistributionMoveStatus.Restored, Assert.Single(restarted.Store.ReadStepMoves()).Status);
        Assert.Equal(before.Setting, restarted.Settings.PreviewStepRoute(Project, Type, Step).Setting);
    }

    [Fact]
    public void StepMove_cut_off_by_a_restart_is_confirmed_from_the_writer_ledger_and_never_written_twice()
    {
        var backend = Backend();
        SeedClaudeRoute(backend.Settings);
        StepMove Row(string id, string round) => new(id, Project, Type, Step, Codex.CliType, Codex.Model!, Codex.ThinkingLevel!,
            Reset, round, "decision-1", "Use Codex", "operator", Now, DistributionMoveStatus.Active);
        backend.Store.TransactStepMoves(rows => (new[] { Row("landed", "round-1"), Row("lost", "round-0") }, true));
        var landed = backend.Settings.ApplyStepRoutes(Project, [(Type, Step)], new ScopedRoute(Codex.CliType, Codex.Model!,
            Codex.ThinkingLevel!, "preference"), "operator",
            "quota-distribution step move landed: round round-1, decision record decision-1: Use Codex", _clock.GetUtcNow());

        var restarted = Backend();
        var replay = restarted.Moves.Apply(Request(Allowed(Action())), "operator");

        Assert.Null(replay.Reason);
        Assert.Equal(landed.Id, replay.Move!.ChangeId);
        Assert.Single(StepRouteEndpoints.History(restarted.Settings, Project));
        Assert.Empty(restarted.Moves.Reconcile().Where(move => move.Id == "lost"));
        var lost = Assert.Single(restarted.Store.ReadStepMoves(), move => move.Id == "lost");
        Assert.Equal(DistributionMoveStatus.Failed, lost.Status);
        Assert.Equal("not-written", lost.EndReason);
    }

    [Fact]
    public void StepMove_target_changed_on_undo_ends_as_superseded_without_forcing()
    {
        var backend = Backend();
        SeedClaudeRoute(backend.Settings);
        var move = Assert.IsType<StepMove>(backend.Moves.Apply(Request(Allowed(Action())), "operator").Move);
        backend.Settings.ApplyStepRoutes(Project, [(Type, Step)], new ScopedRoute("claude", "claude-sonnet-5-5", "medium", "preference"),
            "operator", "Owner choice", _clock.GetUtcNow());

        _clock.Advance(TimeSpan.FromHours(2));
        Assert.Empty(backend.Moves.Reconcile());

        var ended = Assert.Single(backend.Store.ReadStepMoves());
        Assert.Equal(DistributionMoveStatus.Superseded, ended.Status);
        Assert.Equal("target-changed", ended.EndReason);
        Assert.Equal("claude-sonnet-5-5", backend.Settings.PreviewStepRoute(Project, Type, Step).Setting?.Model);
        Assert.Null(Assert.Single(StepRouteEndpoints.History(backend.Settings, Project), c => c.Id == move.ChangeId).UndoneAt);
        Assert.Contains(Events(backend.Feed), entry => entry.ReceiptId == $"{OrchestratorLogTopics.DistributionStepMove}:{move.Id}:superseded");
    }

    [Theory]
    [InlineData("setting")]
    [InlineData("selection")]
    public void StepMove_never_changes_a_hard_pinned_step(string pinned)
    {
        var backend = Backend();
        if (pinned == "setting") SeedClaudeRoute(backend.Settings, "hard");
        else backend.Settings.ApplyStepRoutes(Project, [(Type, Step)], new ScopedRoute(Claude.CliType, Claude.Model!,
            Claude.ThinkingLevel!, "hard"), "owner", "Pin", _clock.GetUtcNow());
        var before = backend.Settings.PreviewStepRoute(Project, Type, Step);
        var changes = StepRouteEndpoints.History(backend.Settings, Project).Count;

        var response = backend.Moves.Apply(Request(Allowed(Action())), "operator");

        Assert.Null(response.Move);
        Assert.Equal("hard-pin", response.Reason);
        Assert.Equal(before, backend.Settings.PreviewStepRoute(Project, Type, Step));
        Assert.Equal(changes, StepRouteEndpoints.History(backend.Settings, Project).Count);
        Assert.Empty(backend.Store.ReadStepMoves());
    }

    /// <summary>AGT-5440: records written before the move kept its original route still load.</summary>
    [Fact]
    public void StepMove_record_without_the_original_route_still_loads()
    {
        var backend = Backend();
        var directory = Path.Combine(_root, ".runtime", "quota-distribution");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "step-moves.json"), $$"""
            [{"id":"old","project":"{{Project}}","pipelineType":"task","stepId":"{{Step}}","targetCli":"codex","model":"gpt-6-sol",
              "thinkingLevel":"medium","until":"2026-12-15T12:00:00Z","roundId":"r","decisionRecordId":"d","reason":"x",
              "setBy":"s","setAt":"2026-12-15T10:00:00Z","status":"restored","changeId":"sr-1","endReason":"expired"}]
            """);

        var old = Assert.Single(backend.Store.ReadStepMoves());

        Assert.Equal(DistributionMoveStatus.Restored, old.Status);
        Assert.Null(old.From);
        Assert.Null(old.StepName);
    }

    [Fact]
    public async Task StepMove_undo_endpoint_restores_the_route_and_repeats_the_same_answer()
    {
        Config();
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = Watch,
                ["WatchPaths:0:RootPath"] = Watch,
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
            });
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
        SeedClaudeRoute(settings);
        var before = settings.PreviewStepRoute(Project, Type, Step).Setting;
        var move = Assert.IsType<StepMove>(factory.Services.GetRequiredService<StepMoveService>()
            .Apply(Request(Allowed(Action())), "operator").Move);

        using var list = JsonDocument.Parse(await client.GetStringAsync("/api/quota-distribution/step-moves"));
        var row = Assert.Single(list.RootElement.EnumerateArray());
        Assert.Equal("active", row.GetProperty("status").GetString());
        Assert.Equal("claude", row.GetProperty("from").GetProperty("cliType").GetString());
        Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("stepName").GetString()));

        using var unknown = await client.PostAsync("/api/quota-distribution/step-moves/unknown/undo", null);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("codex", settings.PreviewStepRoute(Project, Type, Step).Setting?.CliType);

        string? first = null;
        for (var call = 0; call < 2; call++)
        {
            using var response = await client.PostAsync($"/api/quota-distribution/step-moves/{move.Id}/undo", null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            using var undone = JsonDocument.Parse(body);
            Assert.Equal(move.Id, undone.RootElement.GetProperty("id").GetString());
            Assert.Equal("restored", undone.RootElement.GetProperty("status").GetString());
            Assert.Equal("undone", undone.RootElement.GetProperty("endReason").GetString());
            Assert.Equal(first ?? body, body);
            first = body;
        }
        Assert.Equal(before, settings.PreviewStepRoute(Project, Type, Step).Setting);
    }

    [Fact]
    public void StepMove_not_allowed_in_the_round_is_not_written()
    {
        var backend = Backend();
        SeedClaudeRoute(backend.Settings);
        var refused = new DistributionDecision([], [], [new("step-move", Project, "target-not-open", "codex", Type, Step)], []);

        Assert.Equal("target-not-open", backend.Moves.Apply(Request(refused), "operator").Reason);
        Assert.Equal("not-allowed", backend.Moves.Apply(Request(Allowed(Action("Other Project"))), "operator").Reason);
        Assert.Equal("beyond-reset", backend.Moves.Apply(Request(Allowed(Action())) with { Until = Reset.AddMinutes(1) }, "operator").Reason);
        Assert.Empty(StepRouteEndpoints.History(backend.Settings, Project));
        Assert.Empty(backend.Store.ReadStepMoves());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
