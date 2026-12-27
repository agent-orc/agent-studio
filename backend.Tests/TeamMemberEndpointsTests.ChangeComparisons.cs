using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Prompts;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using AgentStudio.Tokens;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the host runs on the class's fake clock (_clock); every time is taken from it.

/// <summary>AGT-4979: the optional comparison run of a prompt change on recent cases with stored inputs.</summary>
public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task A_prompt_used_by_team_member_runs_is_compared_in_shadow_and_kept_on_its_change_record()
    {
        var model = new ComparisonModel();
        using var factory = BuildFactory(configureServices: services =>
        {
            WithoutOrganisationWorker(services);
            services.RemoveAll<IChangeComparisonModel>();
            services.AddSingleton<IChangeComparisonModel>(model);
            services.RemoveAll<ITokenPricing>();
            services.AddSingleton<ITokenPricing>(new ComparisonPricing());
        });
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var workspace = project.WorkspaceId;
        TeamMemberActivationV1 member;
        using (var seeding = await OwnerClientAsync(factory))
            member = await CreateNoteTeamMember(seeding, $"/api/workspaces/{workspace}/team-members/instances",
                new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var store = services.GetRequiredService<StudioDecisionStore>();
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var occurrence = services.GetRequiredService<TeamMemberOccurrenceService>();
        var prompts = services.GetRequiredService<RuntimePromptService>();
        var now = _clock.GetUtcNow().UtcDateTime;

        // A team member run in hiring Shadow renders the hiring-shadow prompt into its instructions; its
        // version set names that prompt (the run capture path), and its grounds are stored at the claim.
        var oldText = HiringShadow.Prompt(prompts);
        var instructions = "You are team member Quality lead.\n" + oldText + "Return one JSON object.\n";
        var receipt = Assert.Single(scheduling.Sweep(workspace, now, null, [member],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [member.InstanceId!] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, "comparison-test")],
            }, _ => new("ok", true, ["runner"], true)));
        var grounds = occurrence.BuildGrounds(receipt, member, now);
        var claimed = scheduling.Claim(workspace, receipt.Key, "runner", now, TeamMemberOccurrenceService.GroundsDigest(grounds),
            "claude-sonnet-4-5", cliType: "claude", thinkingLevel: "medium")!;
        occurrence.SaveGrounds(claimed.ClaimToken!, grounds);
        Assert.NotNull(scheduling.Finish(workspace, receipt.Key, "runner", claimed.ClaimToken!, true, null, 4_000, 800, null,
            finishedAt: now));
        var capture = services.GetRequiredService<StudioVersionCapture>();
        var run = StudioRunIds.TeamMember(workspace, receipt.Key);
        store.StartRun(run, capture.TeamMemberRun(workspace, member, "claude", "claude-sonnet-4-5", "medium", instructions,
            null, [], now, [HiringShadow.TemplateName]), now);
        var before = Assert.Single(store.RunVersions(run), entry => entry.Id == HiringShadow.TemplateName).Version;

        // The Owner saves a new version of the prompt: one change record.
        _clock.Advance(TimeSpan.FromHours(2));
        var newText = oldText.TrimEnd('\n') + " Name every suppressed effect.\n";
        store.KeepVersion(StudioVersionKinds.Prompt, HiringShadow.TemplateName, "v-new", _clock.GetUtcNow().UtcDateTime,
            newText, actor: StudioChangeActor.From("human:owner", "Ask for every suppressed effect."), current: true);
        var change = Assert.Single(store.ChangeHistory(StudioVersionKinds.Prompt, HiringShadow.TemplateName)).DecisionId;
        var recordsBefore = store.Changes(now.AddDays(-1), _clock.GetUtcNow().UtcDateTime.AddDays(1)).Count;

        using var owner = await OwnerClientAsync(factory);
        var offered = (await ReadOk<ComparisonView>(owner.GetAsync($"/api/decision-records/{change}/comparison"), ComparisonJson))!;
        Assert.True(offered.Plan.Available, offered.Plan.Reason);
        Assert.Null(offered.Result);
        Assert.Equal((before, "v-new", 5, 20), (offered.Plan.BeforeVersion, offered.Plan.AfterVersion, offered.Plan.Limit, offered.Plan.MaxLimit));
        var sampled = Assert.Single(offered.Plan.Cases);
        Assert.Equal((run, StudioComparisonCaseKinds.TeamMember, "claude-sonnet-4-5", "medium"),
            (sampled.Run, sampled.Kind, sampled.Model, sampled.ThinkingLevel));
        Assert.True(offered.Plan.Priced);
        Assert.True(offered.Plan.EstimatedUsd > 0);
        Assert.Equal(sampled.EstimatedUsd, offered.Plan.EstimatedUsd);
        Assert.Empty(model.Calls);

        // A start with another estimate than the plan's is refused; no model is called.
        using (var stale = await owner.PostAsJsonAsync($"/api/decision-records/{change}/comparison",
                   new StudioComparisonStartRequest(5, offered.Plan.EstimatedUsd + 1)))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using (var started = await owner.PostAsJsonAsync($"/api/decision-records/{change}/comparison",
                   new StudioComparisonStartRequest(5, offered.Plan.EstimatedUsd)))
            Assert.True(started.StatusCode == HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync());
        await services.GetRequiredService<ChangeComparisonService>().Running(change)!;

        // Old and new ran on the same stored input; only the prompt text differs. The judge saw both blind.
        var stored = TeamMemberOccurrenceService.PromptGrounds(TeamMemberOccurrenceService.LoadGrounds(
            _workspace, claimed.ClaimToken!, scheduling.Receipts(workspace).Single(row => row.Key == receipt.Key).GroundsDigest)!);
        var calls = model.Calls.ToArray();
        Assert.Equal(["old", "new", "judge"], calls.Select(call => call.Purpose));
        Assert.Equal(instructions + stored, calls[0].Prompt);
        Assert.Equal(instructions.Replace(oldText.TrimEnd('\n'), newText.TrimEnd('\n'), StringComparison.Ordinal) + stored,
            calls[1].Prompt);
        Assert.All(calls, call => Assert.Equal(("claude", "claude-sonnet-4-5", "medium"), (call.Cli, call.Model, call.ThinkingLevel)));
        // The judge's input leaves the compared text out, so it cannot tell which version a result used.
        Assert.Contains(ChangeComparisonCases.LeftOut, calls[2].Prompt, StringComparison.Ordinal);
        Assert.Contains("Step: team member run", calls[2].Prompt, StringComparison.Ordinal);
        Assert.Contains("Result of the old instructions", calls[2].Prompt, StringComparison.Ordinal);
        Assert.Contains("Result of the new instructions", calls[2].Prompt, StringComparison.Ordinal);
        Assert.Contains("RESULT B>>>", calls[2].Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(oldText.TrimEnd('\n'), calls[2].Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(newText.TrimEnd('\n'), calls[2].Prompt, StringComparison.Ordinal);

        var result = (await ReadOk<ComparisonView>(owner.GetAsync($"/api/decision-records/{change}/comparison"), ComparisonJson))!.Result!;
        Assert.Equal((StudioComparisonStates.Completed, StudioComparisonSummaries.NewBetter), (result.State, result.Summary));
        var compared = Assert.Single(result.Cases);
        Assert.Equal((run, "judge", (string?)null), (compared.Run, compared.Scoring, compared.Error));
        Assert.Equal((2, StudioComparisonVerdicts.Worse, "Misses an effect."), (compared.Old.Score, compared.Old.Verdict, compared.Old.Note));
        Assert.Equal((5, StudioComparisonVerdicts.Better, "Names every effect."), (compared.New.Score, compared.New.Verdict, compared.New.Note));
        Assert.StartsWith("human:", result.StartedBy, StringComparison.Ordinal);
        Assert.True(result.ActualUsd > 0);
        Assert.Equal(compared.CostUsd, result.ActualUsd);
        Assert.Equal(StudioComparisonStates.Completed, store.Comparison(change)!.State);

        // Shadow: no item, report or change record came from the replays, and the run's receipt is untouched.
        Assert.Empty(services.GetRequiredService<TeamMemberItemStore>().List(workspace));
        Assert.DoesNotContain(services.GetRequiredService<TeamMemberReportStore>().List(workspace),
            report => report.OccurrenceKey == receipt.Key);
        Assert.Equal(recordsBefore, store.Changes(now.AddDays(-1), _clock.GetUtcNow().UtcDateTime.AddDays(1)).Count);
        Assert.Equal(TeamMemberOccurrenceStates.Completed, scheduling.Receipts(workspace).Single(row => row.Key == receipt.Key).State);
    }

    [Fact]
    public async Task Coding_launch_references_with_missing_inputs_are_listed_and_refused()
    {
        using var factory = BuildFactory(configureServices: WithoutOrganisationWorker);
        var project = RegisterAlpha(factory);
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        var capture = factory.Services.GetRequiredService<StudioVersionCapture>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var selection = AgentStudio.Runner.RunSkillSelector.Select("T-1", "coding", null, ["backend/X.cs"]);
        var run = StudioRunIds.Coding(project.Id, "T-1", "attempt");
        capture.StartCodingRun(project.Id, "T-1", "attempt", null, "codex", "gpt-6-sol", "high",
            selection, now, "brief-hash", "coding", new string('a', 40));
        var skill = Assert.Single(store.RunVersions(run), entry => entry.Kind == StudioVersionKinds.Skill);
        store.KeepVersion(skill.Kind, skill.Id, "new", now.AddMinutes(1), "New instructions.", current: true);
        var change = Assert.Single(store.ChangeHistory(skill.Kind, skill.Id)).DecisionId;
        using var owner = await OwnerClientAsync(factory);
        var response = (await ReadOk<StudioRunVersionsResponse>(owner.GetAsync($"/api/versions/runs/{run}"), ComparisonJson))!;
        Assert.Equal(new string('a', 40), response.CodingInput!.BaseCommit);
        Assert.Equal(skill, Assert.Single(response.CodingInput.SkillDigests));
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(response.CodingInput, ComparisonJson).Length < 16 * 1024);
        var view = (await ReadOk<ComparisonView>(owner.GetAsync($"/api/decision-records/{change}/comparison"), ComparisonJson))!;
        Assert.False(view.Plan.Available);
        Assert.Equal(20, view.Plan.Limit);
        var candidate = Assert.Single(view.Plan.Cases);
        Assert.Equal(StudioComparisonCaseKinds.Coding, candidate.Kind);
        Assert.False(candidate.Replayable);
        Assert.Equal(run, candidate.Run);
        using var refused = await owner.PostAsJsonAsync($"/api/decision-records/{change}/comparison",
            new StudioComparisonStartRequest(5, 0));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
    }

    [Fact]
    public async Task A_prompt_used_only_by_coding_runs_answers_that_no_comparison_is_possible()
    {
        var model = new ComparisonModel();
        using var factory = BuildFactory(configureServices: services =>
        {
            WithoutOrganisationWorker(services);
            services.RemoveAll<IChangeComparisonModel>();
            services.AddSingleton<IChangeComparisonModel>(model);
        });
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        var now = _clock.GetUtcNow().UtcDateTime;
        const string template = "runner-fresh-start-comparison.md";
        store.KeepVersion(StudioVersionKinds.Prompt, template, "v1", now.AddDays(-3), "Start the card.\n", current: true);
        store.StartRun(StudioRunIds.Coding("alpha", "alpha-card", "run-1"),
            [new(StudioVersionKinds.Prompt, template, "v1")], now.AddDays(-2));
        store.KeepVersion(StudioVersionKinds.Prompt, template, "v2", now, "Start the card and read the brief.\n",
            actor: StudioChangeActor.From("human:owner"), current: true);
        var change = Assert.Single(store.ChangeHistory(StudioVersionKinds.Prompt, template)).DecisionId;

        using var owner = await OwnerClientAsync(factory);
        var view = (await ReadOk<ComparisonView>(owner.GetAsync($"/api/decision-records/{change}/comparison"), ComparisonJson))!;
        Assert.False(view.Plan.Available);
        Assert.Equal("This prompt is used only by coding runs, which keep no stored inputs.", view.Plan.Reason);
        Assert.Empty(view.Plan.Cases);
        using var refused = await owner.PostAsJsonAsync($"/api/decision-records/{change}/comparison",
            new StudioComparisonStartRequest(5, 0));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("comparison-unavailable", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(model.Calls);
        Assert.Null(store.Comparison(change));

        // Only prompt and skill changes have a comparison.
        using var other = await owner.GetAsync("/api/decision-records/DEC-INST-999/comparison");
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    [Fact]
    public async Task An_engine_decision_call_is_replayed_from_the_prompt_its_job_sent()
    {
        var model = new ComparisonModel();
        using var factory = BuildFactory(configureServices: services =>
        {
            WithoutOrganisationWorker(services);
            services.RemoveAll<IChangeComparisonModel>();
            services.AddSingleton<IChangeComparisonModel>(model);
        });
        var services = factory.Services;
        var store = services.GetRequiredService<StudioDecisionStore>();
        var engine = services.GetRequiredService<AgentStudio.Runner.OrchestratorDecisionStore>();
        var at = _clock.GetUtcNow().UtcDateTime;
        const string template = "engine-comparison.md";
        const string oldText = "Prefer the reversible action.";
        store.KeepVersion(StudioVersionKinds.Prompt, template, "v1", at.AddDays(-1), oldText + "\n", current: true);

        var fact = new GroundsFactV1("host.queue", "capacity", "Eligible queue", "6", "cards",
            new("capacity-snapshot", "snapshot:host-1"), at, "complete", GroundsReliability.Reliable, true);
        var grounds = new DecisionGroundsInputV1("capacity:host-1:comparison",
            new("capacity-check", "capacity-check", at, "scheduled"),
            new("host", null, null, null, null, null, "host-1", "workspace"),
            null, null, "drv_pinned", new("codex", "gpt-5.6-sol", "high", DecisionModelCustody.RunnerHostJob), [fact],
            [new(DecisionActionKinds.Defer, "intake:15m", "reversible", "A1", true)],
            [], new CardRunLedgerV1(0, 0, 0, DecisionTokenUsageV1.Zero, 0,
                DecisionTokenUsageV1.Zero, 0, 0, 0, [], DecisionPriceStatuses.NoUsage, "host", []),
            new("host.v1", "No card rounds", null, 0, 0, 0), []);
        engine.FreezeInputs(new(grounds, DecisionActionKinds.Observe, "host-1", "host occurrence", DecisionReceiptPolicy.ActiveMode));
        var frozen = DecisionGroundsPolicy.Freeze(grounds);
        var prompt = oldText + "\n" + DecisionReceiptPolicy.RenderPrompt(frozen);
        var job = engine.CreateJob(new(grounds.OccurrenceId, "", "", 1, frozen.ContentDigest, prompt,
            "codex", "gpt-5.6-sol", "high", 8_000, 1_000));
        var claim = engine.Claim(new("runner-1", "runner-1")).Work!;
        Assert.True(engine.Complete(new(claim.JobId, claim.ClaimToken, "runner-1", true,
            """{"chosenActions":[{"action":"defer","target":"intake:15m"}],"confidence":0.8,"reasoning":"Busy.","citedFacts":["host.queue"]}""",
            "gpt-5.6-sol", [new("call-1", "gpt-5.6-sol", 100, 0, 0, 20, false)], at, at.AddSeconds(2), null, false)));
        engine.PutReceipt(DecisionReceiptPolicy.Build(new(frozen, new(DecisionActionKinds.Observe, "host-1", "none"),
            "host occurrence", engine.GetJob(job.JobId), 1, false, null, DecisionReceiptPolicy.ActiveMode)));
        // The call's version set names the prompt it used.
        var run = StudioRunIds.Engine(grounds.OccurrenceId);
        store.AddRunVersions(run, [new(StudioVersionKinds.Prompt, template, "v1")]);

        _clock.Advance(TimeSpan.FromHours(1));
        store.KeepVersion(StudioVersionKinds.Prompt, template, "v2", _clock.GetUtcNow().UtcDateTime,
            "Prefer the reversible action and name its target.\n", actor: StudioChangeActor.From("human:owner"), current: true);
        var change = Assert.Single(store.ChangeHistory(StudioVersionKinds.Prompt, template)).DecisionId;
        var comparisons = services.GetRequiredService<ChangeComparisonService>();
        var plan = comparisons.Plan(store.Read(change)!, 3)!;
        Assert.True(plan.Available, plan.Reason);
        var sampled = Assert.Single(plan.Cases);
        Assert.Equal((run, StudioComparisonCaseKinds.Engine, "codex", "gpt-5.6-sol", "high", 3),
            (sampled.Run, sampled.Kind, sampled.Cli, sampled.Model, sampled.ThinkingLevel, plan.Limit));

        var start = comparisons.Start(store.Read(change)!, "human:owner", 3, plan.EstimatedUsd);
        Assert.NotNull(start.Started);
        await comparisons.Running(change)!;
        var calls = model.Calls.ToArray();
        Assert.Equal(prompt, calls[0].Prompt);
        Assert.Equal(prompt.Replace(oldText, "Prefer the reversible action and name its target.", StringComparison.Ordinal),
            calls[1].Prompt);
        Assert.Equal(StudioComparisonStates.Completed, store.Comparison(change)!.State);
    }

    [Theory]
    [InlineData("{\"a\": 4, \"b\": 2, \"aNote\": \"Cites its sources.\", \"bNote\": \"Cites none.\"}", 4, 2)]
    [InlineData("Scores follow.\n```json\n{\"a\":3,\"b\":3}\n```", 3, 3)]
    public void The_judge_answer_yields_two_scores(string text, int a, int b)
    {
        var scores = ChangeComparisonService.ParseJudge(text);
        Assert.Equal((a, b), (scores!.Value.A, scores.Value.B));
    }

    [Theory]
    [InlineData("{\"a\": 7, \"b\": 2}")]
    [InlineData("No scores.")]
    public void A_judge_answer_without_valid_scores_is_no_verdict(string text) =>
        Assert.Null(ChangeComparisonService.ParseJudge(text));
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected static readonly JsonSerializerOptions ComparisonJson = new(JsonSerializerDefaults.Web);

    private protected sealed record ComparisonView(StudioChangeComparisonPlan Plan, StudioChangeComparison? Result);

    /// <summary>
    /// Stub model: a replay answers by the version it was given, and the judge scores the result of the
    /// new version 5 and the other 2 wherever the blind order put it.
    /// </summary>
    private protected sealed class ComparisonModel : IChangeComparisonModel
    {
        internal bool Complete { get; set; }
        internal bool FailNext { get; set; }
        internal ConcurrentQueue<ChangeComparisonCall> Calls { get; } = new();

        public Task<ChangeComparisonReply> RunAsync(ChangeComparisonCall call, CancellationToken ct)
        {
            Calls.Enqueue(call);
            if (call.Worktree is { } checkout)
            {
                if (FailNext)
                {
                    FailNext = false;
                    throw new IOException("Fixture call failed.");
                }
                var file = Path.Combine(checkout, "fixture.txt");
                Assert.Equal("Recorded base", File.ReadAllText(file));
                Assert.Contains("Frozen platform rules", call.Prompt, StringComparison.Ordinal);
                Assert.Contains("Use the required spacing scale.", call.Prompt, StringComparison.Ordinal);
                File.WriteAllText(file, call.Prompt.Contains("Short style.", StringComparison.Ordinal) ? "Short" : "Full");
                return Task.FromResult(new ChangeComparisonReply(true, "Done", 100, 50, 0, 0, call.Model, null));
            }
            if (call.Prompt.Contains("Step: coding run", StringComparison.Ordinal))
            {
                Assert.DoesNotContain("Short style.", call.Prompt, StringComparison.Ordinal);
                var a = call.Prompt.Split("<<<RESULT A", StringSplitOptions.None)[1].Split("RESULT A>>>", StringSplitOptions.None)[0];
                var style = a.Contains("+Short", StringComparison.Ordinal) ? "a" : "b";
                var completeness = Complete ? "same" : style == "a" ? "b" : "a";
                var verdicts = JsonSerializer.Serialize(new { correctness = "same", permissionSafety = "same", completeness, style });
                return Task.FromResult(new ChangeComparisonReply(true, verdicts, 100, 50, 0, 0, call.Model, null));
            }
            var text = call.Purpose switch
            {
                "judge" => Judge(call.Prompt),
                _ when call.Prompt.Contains("Name every suppressed effect.", StringComparison.Ordinal) =>
                    """{"items":[{"kind":"finding","title":"Result of the new instructions"}]}""",
                _ => """{"items":[{"kind":"finding","title":"Result of the old instructions"}]}""",
            };
            return Task.FromResult(new ChangeComparisonReply(true, text, 1_000, 200, 0, 0, call.Model, null));
        }

        private static string Judge(string prompt)
        {
            var a = prompt[prompt.IndexOf("<<<RESULT A", StringComparison.Ordinal)..prompt.IndexOf("RESULT A>>>", StringComparison.Ordinal)];
            return a.Contains("new instructions", StringComparison.Ordinal)
                ? """{"a": 5, "b": 2, "aNote": "Names every effect.", "bNote": "Misses an effect."}"""
                : """{"a": 2, "b": 5, "aNote": "Misses an effect.", "bNote": "Names every effect."}""";
        }
    }

    private protected sealed class ComparisonPricing : ITokenPricing
    {
        public TokenCostEstimate Estimate(string? modelId, long inputTokens, long outputTokens,
            long cacheReadTokens, long cacheCreationTokens, DateTime? recordedAt = null)
        {
            var (input, output) = (inputTokens * 3m / 1_000_000m, outputTokens * 15m / 1_000_000m);
            return new(input, output, 0, 0, input + output, modelId ?? "unknown", true, TokenEconomy.PriceStatus.Resolved, null);
        }

        public IReadOnlyList<PricedTokenEntry> Price(IReadOnlyList<OrchestratorLogEntry> ledger) => [];
    }
}
