using AgentStudio.DecisionRecords;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>What one brief check reads: the card text and the context its agent would get.</summary>
/// <param name="CardKey">The card key for the call ledger; null for an evaluation without a card.</param>
/// <param name="CliType">The card's CLI, which selects the rule blocks of its launch.</param>
/// <param name="Mode">The card's mode, which selects the rule blocks of its launch.</param>
/// <param name="JobFolderPath">The card folder; the prompt is recorded there when set.</param>
public sealed record BriefCheckInput(
    string Project,
    string? Summary,
    string Brief,
    string? CardKey = null,
    string? CliType = null,
    string? Mode = null,
    string? JobFolderPath = null,
    string? WatchPath = null)
{
    internal string? DecisionId { get; init; }
    internal string? Decider { get; init; }
    internal string? TaskId { get; init; }
}

/// <summary>The result of one brief check call. <see cref="Status"/> is pass, findings or unavailable.</summary>
public sealed record BriefCheckOutcome(
    string Status,
    IReadOnlyList<BriefCheckFinding> Findings,
    string? Reason,
    string? Detail,
    string CliType,
    string Model,
    string ThinkingLevel,
    string GuideVersion,
    long InputTokens,
    long OutputTokens,
    decimal? CostUsd,
    long DurationMs,
    string Hash)
{
    internal BriefHoldVerdict? HoldVerdict { get; init; }
    internal IReadOnlyList<StudioDecisionSource> ReadSources { get; init; } = [];
    internal IReadOnlyList<DecisionCitationV1> Citations { get; init; } = [];
    /// <summary>The run whose version set this check's decider entry records (AGT-4975).</summary>
    internal string? VersionRun { get; init; }
}

/// <summary>
/// One brief check (AGT-4727): one model call that reads the card summary and
/// brief and answers <c>pass</c> or <c>findings</c> by the checklist of the
/// project's effective card-writing guide. The call has no repository checkout.
/// It is recorded in the call ledgers with step and source <c>brief-check</c>
/// and the card key. Every failure is an <c>unavailable</c> outcome, never an
/// exception, so the caller can let the card run.
/// </summary>
public sealed class BriefCheckRunner(
    CliOneShotRegistry oneShots,
    RuntimePromptService prompts,
    ProjectSettingsService settings,
    ILogger<BriefCheckRunner> logger,
    ProjectStyleGuideService? repositories = null,
    ITokenPricing? pricing = null,
    StudioDecisionStore? versions = null,
    AgentStudio.StudioData.StudioProjectData? projectData = null)
{
    public const string StepId = AdHocUsageSources.BriefCheck;
    public const string TemplateName = "brief-check.md";
    private const int MaxFindings = 20;
    private const int MaxText = 2000;

    /// <summary>Wall-clock cap of one call; tests shorten it.</summary>
    internal TimeSpan Timeout { get; init; } = BriefCheckGate.CallTimeout;

    /// <summary>
    /// AGT-4975: a brief check or Card steward call stores the versions it knows when it
    /// starts: team, prompt template, model and platform. Its read sources join at the decision.
    /// </summary>
    private string? StartRunVersions(BriefCheckInput input, string? template, string cli, string model, string thinking,
        string hash)
    {
        if (versions?.Capture is not { } capture) return null;
        var run = StudioRunIds.BriefCheck(input.Project, input.CardKey ?? input.TaskId ?? "card", hash + ":" + Guid.NewGuid().ToString("N"));
        var now = DateTime.UtcNow;
        try
        {
            versions.StartRun(run, capture.Run(input.Project, template, cli, model, thinking, now), now);
            return run;
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Brief check run versions could not be stored for {Card}", input.CardKey);
            return null;
        }
    }

    public Task<BriefCheckOutcome> CheckAsync(BriefCheckInput input, CancellationToken ct) =>
        RunAsync(input, null, null, null, null, false, ct);

    internal Task<BriefCheckOutcome> CheckStewardAsync(BriefCheckInput input, string prompt,
        IReadOnlyList<StudioDecisionSource> sources, string thinking, string workspace, CancellationToken ct, bool holdReview = false) =>
        RunAsync(input, prompt, sources, thinking, workspace, holdReview, ct);

    private async Task<BriefCheckOutcome> RunAsync(BriefCheckInput input, string? stewardPrompt,
        IReadOnlyList<StudioDecisionSource>? sources, string? stewardThinking, string? workspace, bool holdReview, CancellationToken ct)
    {
        var setting = settings.Get(input.Project).BriefCheck ?? new BriefCheckSetting();
        var (cli, model, thinking) = (setting.EffectiveCliType, setting.EffectiveModel,
            stewardThinking ?? setting.EffectiveThinkingLevel);
        var hash = BriefCheckGate.Hash(input.Summary, input.Brief);
        var repositoryRoot = stewardPrompt is null ? repositories?.GetRepositoryRoot(input.Project) : null;
        var ruleFiles = stewardPrompt is null
            ? projectData?.Rules(input.Project, repositoryRoot) ?? AgentStudio.Runner.PromptRuleCatalogue.ReadCheckout(repositoryRoot)
            : null;
        var guide = stewardPrompt is null
            ? CardWritingGuide.Read(AgentStudio.Runner.PromptRuleCatalogue.Default, ruleFiles) : null;
        var step = stewardPrompt is null ? StepId : AgentStudio.TeamMembers.CardStewardRole.Id;
        var started = DateTime.UtcNow;
        string? versionRun = null;

        BriefCheckOutcome Outcome(string status, IReadOnlyList<BriefCheckFinding> findings, string? reason, string? detail,
            CliOneShotResult? result = null) =>
            new(status, findings, reason, detail, result?.EffectiveCliType ?? cli, result?.EffectiveModel ?? model,
                result?.EffectiveThinkingLevel ?? thinking, guide?.Version ?? "", result?.Usage?.InputTokens ?? 0,
                result?.Usage?.OutputTokens ?? 0, Cost(result), (long)(DateTime.UtcNow - started).TotalMilliseconds, hash)
            { VersionRun = versionRun };

        var oneShot = oneShots.Get(cli);
        if (oneShot is null)
            return Outcome(BriefCheckStatuses.Unavailable, [], BriefCheckUnavailableReasons.ModelError,
                $"No one-shot runner is registered for CLI '{cli}'.");

        IReadOnlyList<IntakeConstraintSelection> rules = stewardPrompt is null ? RuleBlocks(input, ruleFiles) : [];
        var card = new { summary = input.Summary ?? "", brief = input.Brief };
        var readSources = sources ??
        [
            StudioDecisionSource.Capture("brief", "card", card, hash),
            StudioDecisionSource.Capture(guide!.ProjectSourcePath is null ? "guide" : "rule", "card-writing-guide",
                guide.Markdown, guide.ProjectFileVersion ?? guide.Hash, input.Project, guide.ProjectSourcePath),
            .. rules.Select(rule => StudioDecisionSource.Capture(
                rule.SourceVerification == "project-rule-file" ? "rule" : "platform-rule",
                rule.Id, new { rule.Id, rule.Title, rule.Revision }, rule.FileVersion ?? rule.Revision, input.Project, rule.Source)),
        ];
        var prompt = stewardPrompt ?? prompts.Render(TemplateName, new Dictionary<string, string?>
        {
            ["checklist"] = guide!.ChecklistMarkdown,
            ["guide"] = guide.Markdown,
            ["rule_blocks"] = rules.Count == 0 ? "None." :
                string.Join("\n", rules.Select(rule => $"- `{rule.Id}` ({rule.Title}, version {rule.Revision})")),
            ["card"] = JsonSerializer.Serialize(card,
                new JsonSerializerOptions { WriteIndented = true }),
        }, new PromptCallContext(input.Project, StepId, model));

        versionRun = StartRunVersions(input, stewardPrompt is null ? TemplateName : null, cli, model, thinking, hash);
        // No repository checkout: the call runs in an empty directory.
        var workingDirectory = Directory.CreateTempSubdirectory("brief-check-").FullName;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Timeout);
        using var attribution = input.DecisionId is null ? null : ModelInvocationPublisher.Attribute(
            new(stewardPrompt is null ? "orchestrator-decision" : "team-member", workspace, input.Project,
                input.TaskId ?? input.CardKey, Guid.NewGuid().ToString("N"), ManifestId: step,
                TeamMember: stewardPrompt is null ? null : input.Decider, DecisionId: input.DecisionId,
                Decider: input.Decider));
        CliOneShotResult? result = null;
        try
        {
            result = await oneShot.RunAsync(new CliOneShotRequest(cli, model, prompt)
            {
                IsExplicitPin = true,
                ThinkingLevel = thinking,
                Timeout = Timeout,
                Source = step,
                StepId = step,
                TemplateRef = holdReview ? CardStewardCheck.HoldTemplateName : stewardPrompt is null ? TemplateName : null,
                Project = input.Project,
                WorkspaceId = workspace,
                JobId = input.CardKey,
                JobFolderPath = stewardPrompt is null ? input.JobFolderPath : null,
                WatchPath = input.WatchPath,
                CardMode = input.Mode,
                WorkingDirectory = workingDirectory,
                ExtraArgs = cli switch
                {
                    CliTypes.Codex => ["--skip-git-repo-check"],
                    CliTypes.Claude => ["--tools", ""],
                    _ => null,
                },
            }, deadline.Token).WaitAsync(Timeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return Outcome(BriefCheckStatuses.Unavailable, [], BriefCheckUnavailableReasons.Timeout,
                $"The check took longer than {Timeout.TotalMinutes:0.#} minutes.") with { ReadSources = readSources };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return Outcome(BriefCheckStatuses.Unavailable, [], BriefCheckUnavailableReasons.ModelError,
                Short(ex.Message, 500)) with { ReadSources = readSources };
        }
        catch (Exception ex) when (holdReview && ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Card steward hold model call failed for {Card}", input.CardKey);
            return Outcome(BriefCheckStatuses.Unavailable, [], BriefCheckUnavailableReasons.ModelError,
                Short(ex.Message, 500)) with { ReadSources = readSources };
        }
        finally
        {
            try { Directory.Delete(workingDirectory, recursive: true); }
            catch (IOException ex) { logger.LogDebug(ex, "brief-check working directory cleanup failed"); }
        }

        if (!result.Ok)
        {
            var timedOut = deadline.IsCancellationRequested && !ct.IsCancellationRequested
                || result.Error?.StartsWith("timeout", StringComparison.OrdinalIgnoreCase) == true;
            return Outcome(BriefCheckStatuses.Unavailable, [],
                timedOut ? BriefCheckUnavailableReasons.Timeout : BriefCheckUnavailableReasons.ModelError,
                Short(result.Error ?? $"The CLI exited with code {result.ExitCode}.", 500), result) with { ReadSources = readSources };
        }

        if (holdReview)
        {
            if (BriefHoldVerdict.Parse(result.ParsedText) is not { } review)
                return Outcome(BriefCheckStatuses.Unavailable, [], BriefCheckUnavailableReasons.UnparseableVerdict,
                    "The Card steward did not return a valid hold verdict.", result) with { ReadSources = readSources };
            return Outcome(BriefCheckStatuses.Pass, [], null, null, result) with
            {
                HoldVerdict = review, ReadSources = readSources, Citations = review.Citations,
            };
        }

        var allowed = sources?.Where(source => source.Kind != "brief").Select(source => source.Ref).ToHashSet(StringComparer.Ordinal);
        if (!TryParse(result.ParsedText, out var verdict, out var findings, out var error, allowed, out var citations))
        {
            logger.LogWarning("brief-check verdict unparseable for {Card} in {Project}: {Error}",
                input.CardKey, input.Project, error);
            return Outcome(BriefCheckStatuses.Unavailable, [], BriefCheckUnavailableReasons.UnparseableVerdict,
                error, result) with { ReadSources = readSources };
        }
        return Outcome(verdict, findings, null, null, result) with
        {
            ReadSources = readSources,
            Citations = citations ?? findings.Where(finding => finding.Quote.Length > 0)
                .SelectMany(finding => (finding.Sources ?? ["card"]).Select(reference =>
                    new DecisionCitationV1(reference, DecisionCitationV1.Cited, Short(finding.Quote, 500)))).ToArray(),
        };
    }

    /// <summary>
    /// Strict verdict reader. Accepts one JSON object, optionally inside a
    /// Markdown fence; <c>pass</c> must have no findings, <c>findings</c> at
    /// least one, and each finding needs an item, a quote and a proposal.
    /// </summary>
    internal static bool TryParse(string? text, out string verdict, out IReadOnlyList<BriefCheckFinding> findings,
        out string? error, IReadOnlySet<string>? sources = null) =>
        TryParse(text, out verdict, out findings, out error, sources, out _);

    private static bool TryParse(string? text, out string verdict, out IReadOnlyList<BriefCheckFinding> findings,
        out string? error, IReadOnlySet<string>? sources, out IReadOnlyList<DecisionCitationV1>? citations)
    {
        citations = null;
        verdict = "";
        findings = [];
        error = null;
        var start = text?.IndexOf('{') ?? -1;
        var end = text?.LastIndexOf('}') ?? -1;
        if (start < 0 || end <= start)
        {
            error = "The reply contains no JSON object.";
            return false;
        }
        try
        {
            using var document = JsonDocument.Parse(text![start..(end + 1)]);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("verdict", out var verdictElement) || verdictElement.ValueKind != JsonValueKind.String
                || verdictElement.GetString() is not (BriefCheckStatuses.Pass or BriefCheckStatuses.Findings))
            {
                error = "The verdict must be \"pass\" or \"findings\".";
                return false;
            }
            var list = new List<BriefCheckFinding>();
            if (root.TryGetProperty("findings", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray().Take(MaxFindings))
                {
                    if (sources is not null)
                    {
                        if (ReadObjection(item, sources) is not { } objection)
                        {
                            error = "Each objection needs a reason, a proposal and known sources.";
                            return false;
                        }
                        list.Add(objection);
                        continue;
                    }
                    var checklistItem = Text(item, "item");
                    var proposal = Text(item, "proposal");
                    if (item.ValueKind != JsonValueKind.Object || checklistItem.Length == 0 || proposal.Length == 0
                        || !item.TryGetProperty("quote", out _))
                    {
                        error = "Each finding needs an item, a quote and a proposal.";
                        return false;
                    }
                    list.Add(new(Short(checklistItem, 200), Short(Text(item, "quote"), MaxText), Short(proposal, MaxText)));
                }
            }
            else if (root.TryGetProperty("findings", out var other) && other.ValueKind is not JsonValueKind.Null)
            {
                error = "The findings must be a list.";
                return false;
            }
            var answer = verdictElement.GetString()!;
            if ((answer == BriefCheckStatuses.Pass) != (list.Count == 0))
            {
                error = answer == BriefCheckStatuses.Pass
                    ? "A pass verdict must not list findings."
                    : "A findings verdict must list at least one finding.";
                return false;
            }
            if (!DecisionCitationV1.TryRead(root, out citations))
            {
                error = "Citations must have a reference, a weight and a short quote.";
                return false;
            }
            verdict = answer;
            findings = list;
            return true;
        }
        catch (JsonException ex)
        {
            error = "The reply is not valid JSON: " + Short(ex.Message, 200);
            return false;
        }
    }

    private static BriefCheckFinding? ReadObjection(JsonElement item, IReadOnlySet<string> sources)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("sources", out var references)
            || references.ValueKind != JsonValueKind.Array || references.GetArrayLength() is < 1 or > 10)
            return null;
        var cited = new List<string>();
        foreach (var reference in references.EnumerateArray())
        {
            if (reference.ValueKind != JsonValueKind.String || reference.GetString() is not { } id
                || !sources.Contains(id))
                return null;
            cited.Add(id);
        }
        var reason = Text(item, "reason");
        var proposal = Text(item, "proposal");
        if (reason.Length == 0 || proposal.Length == 0) return null;
        return new("Card steward", Short(Text(item, "quote"), MaxText), Short(proposal, MaxText))
        {
            Reason = Short(reason, MaxText),
            Sources = cited.Distinct(StringComparer.Ordinal).ToArray(),
        };
    }

    /// <summary>The ids of the rule blocks the card's launch would add, which the agent therefore receives.</summary>
    private static IReadOnlyList<IntakeConstraintSelection> RuleBlocks(BriefCheckInput input,
        AgentStudio.Runner.ProjectRuleFiles? ruleFiles)
    {
        var selection = AgentStudio.Runner.PromptRuleCatalogue.Default.Select(
            string.IsNullOrWhiteSpace(input.CliType) ? CliTypes.Codex : input.CliType,
            TaskModes.Normalize(input.Mode), input.Brief, ruleFiles);
        return selection.Constraints;
    }

    private decimal? Cost(CliOneShotResult? result)
    {
        if (pricing is null || result?.Usage is not { } usage) return null;
        var input = usage.InputIncludesCached == true
            ? Math.Max(0, usage.InputTokens - usage.CacheReadTokens) : usage.InputTokens;
        var estimate = pricing.Estimate(result.EffectiveModel ?? usage.Model, input, usage.OutputTokens,
            usage.CacheReadTokens, usage.CacheCreationTokens, DateTime.UtcNow);
        return estimate.ModelKnown ? estimate.Total : null;
    }

    private static string Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!.Trim(),
                JsonValueKind.Number => value.GetRawText(),
                _ => "",
            }
            : "";

    private static string Short(string text, int limit) => text.Length <= limit ? text : text[..limit];
}
