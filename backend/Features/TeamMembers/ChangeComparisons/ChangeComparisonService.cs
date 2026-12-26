using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Git;
using AgentStudio.Runner;
using AgentStudio.Tokens;

namespace AgentStudio.TeamMembers;

/// <summary>Why a start was refused; the plan shows what the Owner should see instead.</summary>
internal sealed record ChangeComparisonStart(StudioChangeComparison? Started, string? Error, string? Message,
    StudioChangeComparisonPlan? Plan);

/// <summary>Plans, prices and runs blinded comparisons. Only coding sides get writable checkouts.</summary>
internal sealed class ChangeComparisonService(StudioDecisionStore decisions, ChangeComparisonCases cases,
    IChangeComparisonModel model, RuntimePromptService prompts, ITokenPricing pricing, TimeProvider clock, IHostApplicationLifetime lifetime,
    ILogger<ChangeComparisonService> logger, GitService git)
{
    internal const int DefaultLimit = 5;
    internal const int MaxLimit = SkillComparisonReport.Required;
    internal const string JudgeTemplate = "change-comparison-judge.md";

    /// <summary>The judge's answer is short; this is what the estimate assumes for it.</summary>
    private const int JudgeOutputTokens = 300;
    /// <summary>A run that reported no output tokens is estimated with the team member output cap.</summary>
    private const int DefaultOutputTokens = 2_500;
    private const int InputExcerpt = 12_000;
    private const int ResultExcerpt = 8_000;

    private readonly ConcurrentDictionary<string, Task> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _starting = new();

    /// <summary>The comparable change of a record: a <c>change</c> of a prompt or a skill.</summary>
    internal static StudioChange? Comparable(StudioDecisionRecord record) =>
        StudioDecisionStore.Entry(record) is { Kind: StudioChanges.Kind, Change: { } change }
            && change.ObjectKind is StudioVersionKinds.Prompt or StudioVersionKinds.Skill ? change : null;

    /// <summary>What a start would run and cost, or why no comparison is possible. Null for any other record.</summary>
    internal StudioChangeComparisonPlan? Plan(StudioDecisionRecord record, int? limit) => Sample(record, limit)?.Plan;

    /// <summary>The kept comparison; a running one whose process is gone is marked interrupted.</summary>
    internal StudioChangeComparison? Read(StudioDecisionRecord record)
    {
        lock (_starting)
        {
            if (decisions.Comparison(record.Id) is not { } stored) return null;
            if (!stored.Running || _running.ContainsKey(record.Id)) return stored;
            var interrupted = stored with { State = StudioComparisonStates.Interrupted };
            decisions.KeepComparison(interrupted);
            return interrupted;
        }
    }

    /// <summary>The background run of a started comparison, for tests that wait for its end.</summary>
    internal Task? Running(string id) => _running.GetValueOrDefault(id);

    /// <summary>
    /// Starts the comparison the Owner saw. <paramref name="shownEstimateUsd"/> is the estimate the page
    /// showed; a sample whose estimate changed since then is refused with the new plan.
    /// </summary>
    internal ChangeComparisonStart Start(StudioDecisionRecord record, string owner, int? limit, decimal shownEstimateUsd)
    {
        if (Sample(record, limit) is not { } sample) return new(null, "comparison-unavailable", "This change is no prompt or skill change.", null);
        var plan = sample.Plan;
        if (!plan.Available) return new(null, "comparison-unavailable", plan.Reason, plan);
        if (plan.ObjectKind == StudioVersionKinds.Skill ? plan.EstimatedUsd != shownEstimateUsd
            : Math.Round(plan.EstimatedUsd, 2) != Math.Round(shownEstimateUsd, 2))
            return new(null, "comparison-estimate-changed", "The cost estimate changed; check it again before starting.", plan);
        lock (_starting)
        {
            var stored = decisions.Comparison(record.Id);
            if (stored is { Running: true } && _running.ContainsKey(record.Id))
                return new(null, "comparison-running", "A comparison of this change is already running.", plan);
            var comparison = new StudioChangeComparison(record.Id, plan.ObjectKind, plan.ObjectId, plan.BeforeVersion!,
                plan.AfterVersion!, StudioComparisonStates.Running, null, plan.Limit, owner, clock.GetUtcNow().UtcDateTime,
                null, plan.EstimatedUsd, 0, []);
            if (!decisions.ClaimComparison(comparison, replaceRunning: stored is { Running: true }))
                return new(null, "comparison-running", "A comparison of this change is already running.", plan);
            var run = Task.Run(() => RunAsync(comparison, sample.Cases, lifetime.ApplicationStopping));
            _running[record.Id] = run;
            run.ContinueWith(_ => _running.TryRemove(new(record.Id, run)), TaskScheduler.Default);
            return new(comparison, null, null, plan);
        }
    }

    private sealed record Sampled(StudioChangeComparisonPlan Plan, IReadOnlyList<ChangeComparisonInput> Cases);

    private Sampled? Sample(StudioDecisionRecord record, int? requested)
    {
        if (Comparable(record) is not { } change) return null;
        var limit = change.ObjectKind == StudioVersionKinds.Skill ? MaxLimit : Math.Clamp(requested ?? DefaultLimit, 1, MaxLimit);
        StudioChangeComparisonPlan Unavailable(string reason) => new(record.Id, change.ObjectKind, change.ObjectId,
            change.BeforeVersion, change.AfterVersion, false, reason, limit, MaxLimit, [], 0, true);
        if (change.BeforeVersion is null || change.AfterVersion is null || change.BeforeVersion == change.AfterVersion)
            return new(Unavailable("A comparison needs two distinct versions."), []);
        var oldText = decisions.KeptVersion(change.ObjectKind, change.ObjectId, change.BeforeVersion)?.Content;
        var newText = decisions.KeptVersion(change.ObjectKind, change.ObjectId, change.AfterVersion)?.Content;
        if (oldText is null || newText is null)
            return new(Unavailable("The text of the old or the new version is not kept."), []);
        var now = clock.GetUtcNow().UtcDateTime;
        var (inputs, reason) = cases.Sample(change, oldText, newText, limit, now);
        if (reason is not null) return new(Unavailable(reason), []);
        var candidates = inputs.Select(input => Estimate(input, now)).ToArray();
        var available = candidates.Any(item => item.Replayable);
        return new(new(record.Id, change.ObjectKind, change.ObjectId, change.BeforeVersion, change.AfterVersion,
            available, available ? null : "The recorded launch inputs are unavailable.",
            limit, MaxLimit, candidates, candidates.Sum(candidate => candidate.EstimatedUsd),
            candidates.Where(candidate => candidate.Replayable).All(candidate => candidate.Priced)), inputs);
    }

    /// <summary>Old run, new run and judge, on the case's own model, from the stored input's size.</summary>
    private StudioComparisonCandidate Estimate(ChangeComparisonInput input, DateTime now)
    {
        if (input.Failure is not null)
            return new(input.Run, input.Kind, input.AtUtc, input.Cli, input.Model, input.ThinkingLevel, 0, false, false);
        var output = input.OutputTokens > 0 ? input.OutputTokens : DefaultOutputTokens;
        var judgeInput = Tokens(prompts.RenderUnrecorded(JudgeTemplate, JudgeSlots(input, "", "")))
            + 2 * Math.Min(output, ResultExcerpt / 4);
        var calls = new[]
        {
            pricing.Estimate(input.Model, Tokens(input.OldPrompt), output, 0, 0, now),
            pricing.Estimate(input.Model, Tokens(input.NewPrompt), output, 0, 0, now),
            pricing.Estimate(input.Model, judgeInput, JudgeOutputTokens, 0, 0, now),
        };
        return new(input.Run, input.Kind, input.AtUtc, input.Cli, input.Model, input.ThinkingLevel,
            calls.Sum(call => call.ModelKnown ? call.Total : 0), calls.All(call => call.ModelKnown));
    }

    private async Task RunAsync(StudioChangeComparison comparison, IReadOnlyList<ChangeComparisonInput> inputs,
        CancellationToken ct)
    {
        var done = new List<StudioComparisonCase>();
        try
        {
            foreach (var input in inputs)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (input.Failure is not null) throw new InvalidOperationException(input.Failure);
                    done.Add(await CompareAsync(comparison.DecisionId, input, ct).ConfigureAwait(false));
                }
                catch (Exception error) when (input.Kind == StudioComparisonCaseKinds.Coding
                    && error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    logger.LogWarning(error, "Coding comparison failed for {Run}", input.Run);
                    done.Add(new(input.Run, input.Kind, input.AtUtc, input.Model, input.ThinkingLevel, "judge",
                        new(null, null, null, 0), new(null, null, null, 0), 0, input.Failure ?? "Coding replay failed."));
                }
                decisions.KeepComparison(Progress(comparison, done, StudioComparisonStates.Running));
            }
            var scored = done.Count(item => item.Error is null);
            decisions.KeepComparison(Progress(comparison, done,
                scored == 0 ? StudioComparisonStates.Failed : StudioComparisonStates.Completed) with
            {
                Summary = scored == 0 || comparison.ObjectKind == StudioVersionKinds.Skill ? null : Summary(done),
                FinishedAtUtc = clock.GetUtcNow().UtcDateTime,
            });
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            logger.LogWarning(error, "The comparison run of change {Decision} stopped.", comparison.DecisionId);
            try
            {
                decisions.KeepComparison(Progress(comparison, done, StudioComparisonStates.Interrupted) with
                {
                    FinishedAtUtc = clock.GetUtcNow().UtcDateTime,
                });
            }
            catch (Exception keep) when (keep is IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                // The row stays running; the next read finds no process for it and marks it interrupted.
                logger.LogWarning(keep, "The stopped comparison of change {Decision} could not be kept.", comparison.DecisionId);
            }
        }
    }

    private static StudioChangeComparison Progress(StudioChangeComparison comparison, List<StudioComparisonCase> done,
        string state) => comparison with
    {
        State = state, Cases = done.ToArray(), ActualUsd = done.Sum(item => item.CostUsd),
    };

    /// <summary>New better when it won more cases than it lost, worse when it lost more, the same otherwise.</summary>
    internal static string Summary(IReadOnlyList<StudioComparisonCase> done)
    {
        var wins = done.Count(item => item.Error is null && item.New.Verdict == StudioComparisonVerdicts.Better);
        var losses = done.Count(item => item.Error is null && item.New.Verdict == StudioComparisonVerdicts.Worse);
        return wins > losses ? StudioComparisonSummaries.NewBetter
            : losses > wins ? StudioComparisonSummaries.NewWorse : StudioComparisonSummaries.Same;
    }

    private async Task<StudioComparisonCase> CompareAsync(string decision, ChangeComparisonInput input, CancellationToken ct)
    {
        var old = await CallAsync(input, input.OldPrompt, "old", ct).ConfigureAwait(false);
        var replay = await CallAsync(input, input.NewPrompt, "new", ct).ConfigureAwait(false);
        StudioComparisonCase Failed(string error, decimal judgeCost = 0) => new(input.Run, input.Kind, input.AtUtc,
            input.Model, input.ThinkingLevel, "judge", new(null, null, null, old.Cost), new(null, null, null, replay.Cost),
            old.Cost + replay.Cost + judgeCost, error);
        if ((old.Error ?? replay.Error) is { } failure) return Failed(failure);

        // The order is fixed per case, so a repeated run is judged the same way, and differs between cases.
        var oldFirst = (SHA256.HashData(Encoding.UTF8.GetBytes(decision + "\n" + input.Run))[0] & 1) == 0;
        var (a, b) = oldFirst ? (old.Text, replay.Text) : (replay.Text, old.Text);
        if (input.Checkout is not null && old.Model != replay.Model)
            return Failed("The two replays used different models.");
        var judgePrompt = prompts.Render(JudgeTemplate, JudgeSlots(input, a, b),
            new PromptCallContext(Step: "change-comparison", Model: input.Model));
        var judge = await CallAsync(input, judgePrompt, "judge", ct).ConfigureAwait(false);
        if (judge.Error is { } judgeFailure) return Failed(judgeFailure, judge.Cost);
        if (input.Checkout is not null)
        {
            if (ParseCoding(judge.Text, oldFirst) is not { } criteria)
                return Failed("The judge returned incomplete coding verdicts.", judge.Cost);
            var first = criteria.Values.FirstOrDefault(value => value != StudioComparisonVerdicts.Same)
                ?? StudioComparisonVerdicts.Same;
            var reverse = first switch
            {
                StudioComparisonVerdicts.Better => StudioComparisonVerdicts.Worse,
                StudioComparisonVerdicts.Worse => StudioComparisonVerdicts.Better,
                _ => first,
            };
            return new(input.Run, input.Kind, input.AtUtc, input.Model, input.ThinkingLevel, "judge",
                new(null, reverse, null, old.Cost), new(null, first, null, replay.Cost), old.Cost + replay.Cost + judge.Cost,
                Criteria: criteria, JudgeModel: judge.Model);
        }
        if (ParseJudge(judge.Text) is not { } scores) return Failed("The judge returned no scores.", judge.Cost);
        var (oldScore, oldNote, newScore, newNote) = oldFirst ? (scores.A, scores.ANote, scores.B, scores.BNote)
            : (scores.B, scores.BNote, scores.A, scores.ANote);
        return new(input.Run, input.Kind, input.AtUtc, input.Model, input.ThinkingLevel, "judge",
            new(oldScore, Verdict(oldScore, newScore), oldNote, old.Cost),
            new(newScore, Verdict(newScore, oldScore), newNote, replay.Cost), old.Cost + replay.Cost + judge.Cost);
    }

    private static string Verdict(int score, int other) => score > other ? StudioComparisonVerdicts.Better
        : score < other ? StudioComparisonVerdicts.Worse : StudioComparisonVerdicts.Same;

    private sealed record Result(string Text, decimal Cost, string? Error, string? Model = null);

    private async Task<Result> CallAsync(ChangeComparisonInput input, string prompt, string purpose, CancellationToken ct)
    {
        var call = new ChangeComparisonCall(input.Cli, input.Model, input.ThinkingLevel, prompt, purpose);
        var reply = input.Checkout is { } checkout && purpose != "judge"
            ? await CodingReplay.RunAsync(git, model, checkout, call, ct).ConfigureAwait(false)
            : await model.RunAsync(call, ct).ConfigureAwait(false);
        var price = pricing.Estimate(reply.Model ?? input.Model, reply.InputTokens, reply.OutputTokens,
            reply.CacheReadTokens, reply.CacheWriteTokens, clock.GetUtcNow().UtcDateTime);
        var cost = price.ModelKnown ? price.Total : 0;
        return reply.Ok && reply.Text.Length > 0 ? new(reply.Text, cost, null, reply.Model ?? input.Model)
            : new("", cost, reply.Error ?? $"The {purpose} run returned no result.");
    }

    private static Dictionary<string, string?> JudgeSlots(ChangeComparisonInput input, string a, string b) => new()
    {
        ["case_kind"] = input.Checkout is not null ? "coding run" : input.Kind == StudioComparisonCaseKinds.Engine ? "engine decision call" : "team member run",
        ["case_input"] = Excerpt(input.JudgeInput, InputExcerpt),
        ["result_a"] = Excerpt(a, ResultExcerpt),
        ["result_b"] = Excerpt(b, ResultExcerpt),
    };

    /// <summary>Map the blind side labels to candidate verdicts. Incomplete judgments fail the whole pair.</summary>
    internal static Dictionary<string, string>? ParseCoding(string text, bool oldFirst)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var document = JsonDocument.Parse(text[start..(end + 1)]);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var verdicts = new Dictionary<string, string>();
            foreach (var name in SkillComparisonReport.Names)
            {
                if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
                var verdict = value.GetString();
                if (verdict is not ("a" or "b" or "same")) return null;
                verdicts.Add(name, verdict == "same" ? StudioComparisonVerdicts.Same
                    : (verdict == "b") == oldFirst ? StudioComparisonVerdicts.Better : StudioComparisonVerdicts.Worse);
            }
            return verdicts;
        }
        catch (JsonException) { return null; }
    }

    internal static (int A, string? ANote, int B, string? BNote)? ParseJudge(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var document = JsonDocument.Parse(text[start..(end + 1)]);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && Score(root, "a") is { } a && Score(root, "b") is { } b
                ? (a, Note(root, "aNote"), b, Note(root, "bNote")) : null;
        }
        catch (JsonException) { return null; }

        static string? Note(JsonElement root, string name) => root.TryGetProperty(name, out var note)
            && note.ValueKind == JsonValueKind.String && note.GetString() is { Length: > 0 } text ? Excerpt(text, 500) : null;

        static int? Score(JsonElement root, string name) => root.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var score) && score is >= 1 and <= 5 ? score : null;
    }

    private static long Tokens(string text) => PromptTokenEstimator.EstimateOrNull(text) ?? 0;

    private static string Excerpt(string text, int length) => text.Length <= length ? text : text[..length] + "\n[shortened]";
}
