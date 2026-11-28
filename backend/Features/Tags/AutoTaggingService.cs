using System.Text.Json;
using System.Collections.Concurrent;
using System.Threading.Channels;
using AgentStudio.Areas;
using AgentStudio.Prompts;
using AgentStudio.Projects;
using AgentStudio.Runner;
using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Shared;

namespace AgentStudio.Tags;

public sealed record AutoTagResult(string Kind, string Id, string Status, string[] Tags,
    double Confidence, DateTimeOffset At)
{
    public string[] AreaTags { get; init; } = [];
    public string[] FacetTags { get; init; } = [];
    public string ThinkingLevel { get; init; } = "low";
    public string? Reason { get; init; }
}
public sealed record AutoTagReport(string Project, bool Applied, int Eligible, int AlreadyTagged, int Classified,
    Dictionary<string, int> CountsPerArea, List<AutoTagResult> LowConfidence,
    TagGoldenSetReport GoldenSet, List<AutoTagResult> Items)
{
    public int Failed { get; init; }
    public int Deferred { get; init; }
    public int Capped { get; init; }
    public string[] CappedKeys { get; init; } = [];
    public List<string> SkippedConflicts { get; init; } = [];
}
internal sealed record AutoTagPendingApply(AutoTagReport Report, List<TagMaintenanceChange> Changes);

public sealed record AutoTagProjectStatus(DateTimeOffset? LastSuccessfulCycle = null,
    string? LastError = null, string? BlockingItem = null);

public sealed record AutoTagBackfillJob(string Id, string Project, bool Apply, string Status,
    DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt = null, string? Error = null);

public static class AutoTaggingPolicy
{
    public const double ConfidenceThreshold = 0.8;
    public static bool EligibleCard(TaskInfo task) => !task.Fixture && task.State != TaskStates.Archive;
    public static bool IsValid(TagClassificationPrediction prediction, TagMaintenanceItem item,
        IReadOnlySet<string> allowed, IReadOnlySet<string> areas) =>
        prediction.Kind == item.Kind && prediction.Id == item.Id &&
        prediction.Confidence is >= 0 and <= 1 &&
        prediction.Tags.Length is >= 1 and <= 8 &&
        prediction.Tags.Distinct(StringComparer.Ordinal).Count() == prediction.Tags.Length &&
        prediction.Tags.All(allowed.Contains) && prediction.Tags.Any(areas.Contains);

    public static string Status(double confidence) =>
        confidence >= ConfidenceThreshold ? "tagged" : "tags-proposed";
}

public interface IAutoTagClassifier
{
    AutoTagAttempt Prepare(string project, TagMaintenanceItem item, TagMaintenanceSnapshot snapshot,
        string thinkingLevel, bool recordPrompt = true);
}

public sealed record AutoTagRoute(string Cli, string Model, string? ThinkingLevel = null);

public sealed record AutoTagAttempt(string Fingerprint, AutoTagRoute RequestedRoute,
    Func<Action<AutoTagRoute>, CancellationToken, Task<AutoTagValidation>> RunAsync);

public sealed record AutoTagValidation(AutoTagOutcome Outcome, TagClassificationPrediction? Prediction = null,
    OrchestratorTokenUsage? Usage = null)
{
    public static AutoTagValidation Accepted(TagClassificationPrediction prediction) =>
        new(AutoTagOutcome.Accepted, prediction);
}

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<AutoTagOutcome>))]
public enum AutoTagOutcome
{
    TransientFailure,
    CapacityDeferred,
    PromptLimit,
    OutputTokenLimit,
    TurnLimit,
    OutputSizeLimit,
    InvalidClassification,
    Accepted,
}

public sealed class AutoTagClassifier(CliOneShotRegistry oneShots, RuntimePromptService prompts,
    AreaRegistryService areas, ProjectSettingsService settings) : IAutoTagClassifier
{
    public const string StepId = PipelineCatalogue.AutoTagStepId;
    public const int MaxPromptCharacters = 16000;
    public const int MaxResponseCharacters = 2048;
    public const int MaxOutputTokens = 512;
    public static AutoTagRoute ResolveRoute(ProjectSettings? settings)
    {
        var cli = PipelineStepConfigResolver.ResolveCliType(settings, StepId) ?? CliTypes.Claude;
        var fallback = ModelMetadataRegistry.DefaultForCli(cli)
            ?? ModelFamilyResolver.Resolve(ModelFamilies.ClaudeSonnet);
        var model = PipelineStepConfigResolver.Lookup(settings, StepId)?.Model
            ?? (cli == CliTypes.Claude ? ModelIds.ClaudeHaiku55 : fallback);
        if (!ModelMetadataRegistry.IsCompatibleWithCli(cli, model))
            throw new InvalidOperationException("Auto-tag step model is incompatible with its CLI.");
        return new(cli, model);
    }

    public AutoTagAttempt Prepare(string project, TagMaintenanceItem item, TagMaintenanceSnapshot snapshot,
        string thinkingLevel, bool recordPrompt = true)
    {
        var route = ResolveRoute(settings.Get(project)) with { ThinkingLevel = thinkingLevel };
        var registry = areas.EffectiveTags(project);
        var areaIds = areas.List(project).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        var allowed = registry.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var input = TagMaintenancePolicy.Encode(new
        {
            item = new { item.Kind, item.Id, item.Title, body = item.Text[..Math.Min(item.Text.Length, 4000)] },
            registry = registry.OrderBy(t => t.Id, StringComparer.Ordinal)
                .Select(t => new { t.Id, t.Label, t.Description, t.Kind }),
            glossaries = snapshot.Glossaries.OrderBy(x => x.Key, StringComparer.Ordinal)
                .ToDictionary(x => x.Key, x => x.Value.Take(20).Select(t => new { t.Term, t.Definition, t.Synonyms })),
        });
        var values = new Dictionary<string, string?> { ["input"] = input };
        var prompt = recordPrompt
            ? prompts.Render("auto-tag.md", values, new PromptCallContext(project, StepId, route.Model))
            : prompts.RenderUnrecorded("auto-tag.md", values);
        var fingerprint = TagMaintenancePolicy.Fingerprint(TagMaintenancePolicy.Encode(new
        {
            version = 1, prompt, areaIds = areaIds.Order(StringComparer.Ordinal),
            MaxPromptCharacters, MaxResponseCharacters, MaxOutputTokens,
        }));
        return new(fingerprint, route, ClassifyAsync);

        async Task<AutoTagValidation> ClassifyAsync(Action<AutoTagRoute> beforeLaunch, CancellationToken ct)
        {
            if (prompt.Length > MaxPromptCharacters)
                return new(AutoTagOutcome.PromptLimit);
            if (oneShots.Get(route.Cli) == null)
                return new(AutoTagOutcome.TransientFailure);
            var result = await oneShots.DispatchAsync(new(route.Cli, route.Model, prompt)
            {
                ThinkingLevel = thinkingLevel, Timeout = TimeSpan.FromMinutes(2),
                Project = project, JobId = item.Kind == "card" ? item.Id : null,
                Source = StepId, StepId = StepId, ClaudeMaxOutputTokens = MaxOutputTokens,
                ExtraArgs = route.Cli == CliTypes.Claude ? ["--max-budget-usd", "0.10"] : [],
            }, ct, effective => beforeLaunch(new(effective.CliType, effective.Model, effective.ThinkingLevel)));
            if (!result.Ok)
            {
                var failure = result.Error switch
                {
                    OneShotJobErrors.TurnLimit => AutoTagOutcome.TurnLimit,
                    OneShotJobErrors.OutputTokenLimit => AutoTagOutcome.OutputTokenLimit,
                    OneShotJobErrors.OutputByteLimit or OneShotJobErrors.RawOutputByteLimit => AutoTagOutcome.OutputSizeLimit,
                    _ when result.QuotaDeferred || result.HostWaiting => AutoTagOutcome.CapacityDeferred,
                    _ => AutoTagOutcome.TransientFailure,
                };
                return new(failure, Usage: result.Usage);
            }

            // ParsedText is the provider's answer channel. Usage includes reasoning
            // and other provider output and is retained independently.
            if (result.ParsedText.Length > MaxResponseCharacters)
                return new(AutoTagOutcome.OutputSizeLimit, Usage: result.Usage);
            var prediction = AutoTagCallPolicy.Parse(result.ParsedText, item, allowed, areaIds);
            return prediction == null
                ? new(AutoTagOutcome.InvalidClassification, Usage: result.Usage)
                : new(AutoTagOutcome.Accepted, prediction, result.Usage);
        }
    }
}

internal static class ProposedGlossaryContext
{
    public static TagMaintenanceSnapshot Apply(string project, TagMaintenanceSnapshot snapshot)
    {
        if (!string.Equals(project, "Agent Studio", StringComparison.OrdinalIgnoreCase)) return snapshot;
        string? path = null;
        for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "docs", "quality", "tagging-golden-set", "glossaries.json");
            if (File.Exists(candidate)) { path = candidate; break; }
        }
        if (path == null) return snapshot;
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        var source = json.RootElement.GetProperty("areas");
        var merged = snapshot.Glossaries.ToDictionary(x => x.Key, x => x.Value.ToList());
        foreach (var area in source.EnumerateObject())
        {
            if (!merged.TryGetValue(area.Name, out var current) || current.Count != 0) continue;
            merged[area.Name] = JsonSerializer.Deserialize<List<GlossaryTerm>>(area.Value,
                TagMaintenancePolicy.Json) ?? [];
        }
        return snapshot with { Glossaries = merged };
    }
}

/// <summary>One project-scoped dry-run/apply coordinator. All writes use the existing tag boundaries.</summary>
public sealed class AutoTaggingService(ITagMaintenanceWorkspace workspace, IAutoTagClassifier classifier,
    TagGoldenSetEvaluator goldenSets, ProjectSettingsService settings, TaskScannerService scanner,
    AreaRegistryService areaRegistry,
    TimelineLog timeline, OrchestratorLog activity, IConfiguration configuration, TimeProvider? clock = null,
    AutoTagCallBudget? callBudget = null, ILogger<AutoTaggingService>? logger = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly AutoTagCallBudget budget = callBudget ?? new AutoTagCallBudget(configuration, clock);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TagGoldenSetReport> _goldenReports = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _applyingItems = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<string> Projects() => workspace.Projects();
    public bool Enabled(string project) => settings.Get(project).AutoTag;
    public IReadOnlySet<string> DueFailedKeys(string project, TagMaintenanceSnapshot snapshot,
        IEnumerable<TagMaintenanceItem> items, CancellationToken ct)
    {
        var context = ProposedGlossaryContext.Apply(project, snapshot);
        return budget.DueFailedKeys(project, items,
            item => TryPrepare(project, item, context, "low", ct, recordPrompt: false));
    }

    private AutoTagAttempt? TryPrepare(string project, TagMaintenanceItem item, TagMaintenanceSnapshot snapshot,
        string thinkingLevel, CancellationToken ct, bool recordPrompt = true)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return classifier.Prepare(project, item, snapshot, thinkingLevel, recordPrompt);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Auto-tag preparation failed for {Project} {Kind} {Id}", project, item.Kind, item.Id);
            return null;
        }
    }
    private string StatePath(string project)
    {
        if (!Projects().Contains(project)) throw new ArgumentException("Unknown project.");
        var root = configuration["TaskRepository"]
            ?? throw new InvalidOperationException("TaskRepository is required for auto-tag state.");
        return Path.Combine(root, "auto-tag", TagMaintenancePolicy.Fingerprint(project) + ".json");
    }
    public IReadOnlyList<AutoTagResult> Read(string project)
    {
        var path = StatePath(project);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<List<AutoTagResult>>(File.ReadAllText(path), TagMaintenancePolicy.Json) ?? []
            : [];
    }
    private void Save(string project, IReadOnlyList<AutoTagResult> results)
    {
        var path = StatePath(project);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, TagMaintenancePolicy.Encode(results));
        File.Move(temp, path, overwrite: true);
    }
    private void SaveReport(string project, AutoTagReport report)
    {
        var path = Path.ChangeExtension(StatePath(project), ".report.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, TagMaintenancePolicy.Encode(report));
        File.Move(temp, path, overwrite: true);
    }
    public AutoTagReport? ReadReport(string project)
    {
        var path = Path.ChangeExtension(StatePath(project), ".report.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize<AutoTagReport>(File.ReadAllText(path), TagMaintenancePolicy.Json)
            : null;
    }
    private string PendingPath(string project) => Path.ChangeExtension(StatePath(project), ".pending.json");
    public bool HasPendingApply(string project) => File.Exists(PendingPath(project));
    public string? ApplyingItem(string project) => _applyingItems.GetValueOrDefault(project);
    private string StatusPath(string project) => Path.ChangeExtension(StatePath(project), ".status.json");
    public AutoTagProjectStatus ReadStatus(string project)
    {
        var path = StatusPath(project);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<AutoTagProjectStatus>(File.ReadAllText(path), TagMaintenancePolicy.Json) ?? new()
            : new();
    }
    public void RecordCycle(string project, string? error = null, string? blockingItem = null)
    {
        var previous = ReadStatus(project);
        var status = error == null
            ? new AutoTagProjectStatus(time.GetUtcNow())
            : previous with { LastError = error, BlockingItem = blockingItem };
        new AtomicJsonFileWriter().Write(StatusPath(project), TagMaintenancePolicy.Encode(status));
    }

    private void SavePending(string project, AutoTagPendingApply pending) =>
        new AtomicJsonFileWriter().Write(PendingPath(project), TagMaintenancePolicy.Encode(pending));

    // Replay the saved batch, including already tagged items. The item mutation is
    // atomic; its preimage/result and the event identities make every later effect retryable.
    private AutoTagReport CompletePending(string project, CancellationToken ct)
    {
        var path = PendingPath(project);
        var pending = JsonSerializer.Deserialize<AutoTagPendingApply>(File.ReadAllText(path), TagMaintenancePolicy.Json)
            ?? throw new InvalidOperationException("Auto-tag pending apply record is empty.");
        var watchPath = scanner.GetWatchPaths().Single(p => p.Name == project).Path;
        var prior = Read(project).ToDictionary(x => (x.Kind, x.Id));
        foreach (var change in pending.Changes)
        {
            ct.ThrowIfCancellationRequested();
            _applyingItems[project] = change.Kind + ":" + change.Id;
            var result = pending.Report.Items.Single(x => x.Kind == change.Kind && x.Id == change.Id);
            if (result.Status == "skipped-conflict")
            {
                prior.Remove((change.Kind, change.Id));
                Save(project, prior.Values.OrderBy(x => x.Kind).ThenBy(x => x.Id).ToList());
                continue;
            }
            string? current = null;
            try { current = workspace.Read(change); }
            catch (WikiTagWriteUnavailableException ex) when (change.Kind == "wiki")
            {
                result = RecordWikiProposal(project, pending, change, result, ex.Message);
            }
            // Proposals are durable in auto-tag state; repository files stay untouched.
            if (result.Status == "tags-proposed" && current != null && current != change.Before)
            {
                RecordConflict(project, pending, change, result);
                prior.Remove((change.Kind, change.Id));
                Save(project, prior.Values.OrderBy(x => x.Kind).ThenBy(x => x.Id).ToList());
                continue;
            }
            if (result.Status == "tagged" && current != change.After)
            {
                if (current != change.Before)
                {
                    RecordConflict(project, pending, change, result);
                    prior.Remove((change.Kind, change.Id));
                    Save(project, prior.Values.OrderBy(x => x.Kind).ThenBy(x => x.Id).ToList());
                    continue;
                }
                try
                {
                    if (!workspace.Write(change, result.Status))
                        throw new InvalidOperationException($"Auto-tag {change.Kind} write did not apply: {change.Id}.");
                }
                catch (WikiTagWriteUnavailableException ex) when (change.Kind == "wiki")
                {
                    result = RecordWikiProposal(project, pending, change, result, ex.Message);
                }
                catch (InvalidOperationException ex) when (ex.Message == $"Stale {change.Kind}/{change.Id}.")
                {
                    // The writer rechecks its preimage. A manual edit may land between our read and that check.
                    if (workspace.Read(change) != change.After)
                    {
                        RecordConflict(project, pending, change, result);
                        prior.Remove((change.Kind, change.Id));
                        Save(project, prior.Values.OrderBy(x => x.Kind).ThenBy(x => x.Id).ToList());
                        continue;
                    }
                }
            }
            var accepted = result.Status == "tagged";
            var timestamp = result.At.UtcDateTime;
            var eventId = TagMaintenancePolicy.Fingerprint(TagMaintenancePolicy.Encode(result));
            if (change.Kind == "card")
            {
                var task = scanner.FindJob(change.Id, watchPath)
                    ?? throw new InvalidOperationException("Auto-tag card disappeared before timeline persistence.");
                if (!timeline.ReadAll(task.FolderPath).Any(e => e.Kind == AutoTagClassifier.StepId
                    && e.Details?.GetValueOrDefault("autoTagOperationId") == eventId)
                    && !timeline.Append(task.FolderPath, new TimelineEvent
                    {
                        Ts = timestamp, Kind = AutoTagClassifier.StepId, Actor = "system",
                        Summary = accepted ? $"Auto-tagged: {string.Join(", ", result.Tags)}"
                            : $"Tags proposed: {string.Join(", ", result.Tags)}",
                        Details = new() { ["autoTagOperationId"] = eventId },
                    }))
                    throw new IOException("Auto-tag timeline write failed.");
            }
            prior[(result.Kind, result.Id)] = result;
            Save(project, prior.Values.OrderBy(x => x.Kind).ThenBy(x => x.Id).ToList());
            var entry = new OrchestratorLogEntry
            {
                Ts = timestamp,
                Kind = accepted ? OrchestratorLogKinds.Action : OrchestratorLogKinds.Observation,
                Topic = AutoTagClassifier.StepId,
                Summary = accepted
                    ? $"Auto-tagged {result.Kind} {result.Id}: {string.Join(", ", result.Tags)}"
                    : $"Tags proposed for {result.Kind} {result.Id}: {string.Join(", ", result.Tags)}"
                        + (result.Reason is { } reason ? $" ({reason})" : string.Empty),
                JobId = result.Kind == "card" ? result.Id : null,
            };
            if (!activity.Read(watchPath).Any(e => e.Topic == entry.Topic && e.Ts == timestamp
                && e.Summary == entry.Summary && e.JobId == entry.JobId)
                && !activity.Append(watchPath, entry))
                throw new IOException("Auto-tag activity write failed.");
        }
        SaveReport(project, pending.Report);
        File.Delete(path);
        _applyingItems.TryRemove(project, out _);
        return pending.Report;
    }

    private void RecordConflict(string project, AutoTagPendingApply pending,
        TagMaintenanceChange change, AutoTagResult result)
    {
        var key = change.Kind + ":" + change.Id;
        var skipped = result with { Status = "skipped-conflict", Reason = "Tags changed after auto-tag planning." };
        var index = pending.Report.Items.FindIndex(x => x.Kind == change.Kind && x.Id == change.Id);
        pending.Report.Items[index] = skipped;
        pending.Report.LowConfidence.RemoveAll(x => x.Kind == change.Kind && x.Id == change.Id);
        if (result.Status == "tagged")
            foreach (var area in result.AreaTags)
                pending.Report.CountsPerArea[area] = Math.Max(0,
                    pending.Report.CountsPerArea.GetValueOrDefault(area) - 1);
        if (!pending.Report.SkippedConflicts.Contains(key, StringComparer.Ordinal))
            pending.Report.SkippedConflicts.Add(key);
        SavePending(project, pending);
    }

    private AutoTagResult RecordWikiProposal(string project, AutoTagPendingApply pending,
        TagMaintenanceChange change, AutoTagResult result, string reason)
    {
        var proposal = result with { Status = "tags-proposed", Reason = reason };
        var index = pending.Report.Items.FindIndex(x => x.Kind == change.Kind && x.Id == change.Id);
        pending.Report.Items[index] = proposal;
        pending.Report.LowConfidence.Add(proposal);
        foreach (var area in result.AreaTags)
            pending.Report.CountsPerArea[area] = Math.Max(0,
                pending.Report.CountsPerArea.GetValueOrDefault(area) - 1);
        SavePending(project, pending);
        return proposal;
    }

    public async Task<AutoTagReport> BackfillAsync(string project, bool apply, CancellationToken ct,
        IReadOnlySet<string>? onlyKeys = null)
    {
        var gate = _gates.GetOrAdd(project, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (apply && HasPendingApply(project)) return CompletePending(project, ct);
            var snapshot = ProposedGlossaryContext.Apply(project, workspace.CaptureForClassification(project));
            if (!_goldenReports.TryGetValue(project, out var golden))
            {
                golden = await goldenSets.EvaluateAsync(project, snapshot, ct);
                if (golden.Status.StartsWith("evaluated", StringComparison.Ordinal))
                    _goldenReports[project] = golden;
            }
            var tier = golden.SelectedTier == 2 ? "high" : "low";
            var prior = Read(project).ToDictionary(x => (x.Kind, x.Id));
            var nonArchivedCards = scanner.ScanAllJobsWithArchive()
                .Where(t => t.ProjectName == project && AutoTaggingPolicy.EligibleCard(t))
                .Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            bool Eligible(TagMaintenanceItem item) => item.Kind == "card"
                ? nonArchivedCards.Contains(item.Id) : item.Active;
            var eligible = snapshot.Items.Where(i => i.Project == project && Eligible(i)).ToList();
            var candidates = eligible.Where(i => i.Tags.Length == 0
                && !prior.ContainsKey((i.Kind, i.Id))
                && (onlyKeys == null || onlyKeys.Contains(i.Kind + ":" + i.Id))).ToList();
            var results = new List<AutoTagResult>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var low = new List<AutoTagResult>();
            var areas = areaRegistry.List(project).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            var changes = new List<TagMaintenanceChange>();
            var failed = 0;
            var deferred = 0;
            var capped = 0;
            var cappedKeys = new List<string>();
            async Task<(TagClassificationPrediction? Prediction, string ThinkingLevel)> ClassifyAsync(
                TagMaintenanceItem item, string thinkingLevel)
            {
                var attempt = TryPrepare(project, item, snapshot, thinkingLevel, ct);
                if (attempt != null && thinkingLevel == "low" && budget.HasQuarantinedEscalation(project, item, attempt))
                {
                    thinkingLevel = "high";
                    attempt = TryPrepare(project, item, snapshot, thinkingLevel, ct);
                }

                AutoTagRoute? route = null;
                var validation = new AutoTagValidation(AutoTagOutcome.TransientFailure);
                var admitting = false;
                try
                {
                    budget.CheckBackoff(project, item, attempt);
                    if (attempt != null)
                    {
                        try
                        {
                            validation = await attempt.RunAsync(effective =>
                            {
                                admitting = true;
                                budget.Admit(project, item, attempt, effective);
                                admitting = false;
                                route = effective;
                            }, ct);
                        }
                        catch (Exception ex) when (!admitting && !ct.IsCancellationRequested)
                        {
                            logger?.LogWarning(ex, "Auto-tag dispatch failed for {Project} {Kind} {Id}", project, item.Kind, item.Id);
                        }
                    }
                }
                catch (AutoTagAdmissionDeniedException ex)
                {
                    if (ex.Reason == AutoTagDenial.HourlyCap)
                    {
                        capped++;
                        cappedKeys.Add(item.Kind + ":" + item.Id);
                    }
                    else deferred++;
                    return (null, thinkingLevel);
                }
                if (route == null) ct.ThrowIfCancellationRequested();

                var effectiveRoute = route ?? attempt?.RequestedRoute;
                if (validation.Outcome != AutoTagOutcome.Accepted)
                {
                    budget.Failed(project, item, attempt, effectiveRoute, validation);
                    failed++;
                }
                logger?.LogInformation(
                    "auto-tag-validation project={Project} kind={Kind} id={Id} input={Fingerprint} cli={Cli} model={Model} thinking={Thinking} outcome={Outcome} inputTokens={InputTokens} outputTokens={OutputTokens} cacheReadTokens={CacheReadTokens} cacheCreationTokens={CacheCreationTokens} reasoningTokens={ReasoningTokens}",
                    project, item.Kind, item.Id, attempt?.Fingerprint ?? AutoTagCallPolicy.ContentFingerprint(item),
                    effectiveRoute?.Cli, effectiveRoute?.Model, effectiveRoute?.ThinkingLevel, validation.Outcome, validation.Usage?.InputTokens,
                    validation.Usage?.OutputTokens, validation.Usage?.CacheReadTokens,
                    validation.Usage?.CacheCreationTokens, validation.Usage?.ReasoningTokens);
                ct.ThrowIfCancellationRequested();
                return (validation.Prediction, thinkingLevel);
            }

            foreach (var existing in eligible)
                foreach (var area in existing.Tags.Where(areas.Contains))
                    counts[area] = counts.GetValueOrDefault(area) + 1;
            foreach (var item in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var (prediction, thinkingLevel) = await ClassifyAsync(item, tier);
                if (prediction == null) continue;

                if (prediction.Confidence < AutoTaggingPolicy.ConfidenceThreshold && thinkingLevel == "low")
                {
                    (prediction, thinkingLevel) = await ClassifyAsync(item, "high");
                    if (prediction == null) continue;
                }
                budget.Succeeded(project, item);
                var accepted = AutoTaggingPolicy.Status(prediction.Confidence) == "tagged";
                var result = new AutoTagResult(item.Kind, item.Id,
                    accepted ? "tagged" : "tags-proposed", prediction.Tags,
                    prediction.Confidence, time.GetUtcNow())
                {
                    AreaTags = prediction.Tags.Where(areas.Contains).ToArray(),
                    FacetTags = prediction.Tags.Where(tag => !areas.Contains(tag)).ToArray(),
                    ThinkingLevel = thinkingLevel,
                };
                results.Add(result);
                if (!accepted) low.Add(result);
                if (accepted)
                    foreach (var area in prediction.Tags.Where(areas.Contains))
                        counts[area] = counts.GetValueOrDefault(area) + 1;
                if (apply)
                    changes.Add(new TagMaintenanceChange(item.Kind, project, item.Id,
                        TagMaintenancePolicy.Encode(item.Tags),
                        TagMaintenancePolicy.Encode(accepted ? prediction.Tags : item.Tags)));
            }
            var report = new AutoTagReport(project, apply, eligible.Count,
                eligible.Count(i => i.Tags.Length > 0), results.Count, counts, low, golden, results)
            { Failed = failed, Deferred = deferred, Capped = capped, CappedKeys = cappedKeys.ToArray() };
            if (apply)
            {
                SavePending(project, new(report, changes));
                return CompletePending(project, ct);
            }
            SaveReport(project, report);
            return report;
        }
        finally { gate.Release(); }
    }
}

/// <summary>Durable queue for project backfills. Interrupted jobs resume after a restart.</summary>
public sealed class AutoTagBackfillQueue(AutoTaggingService service, TaskScannerService scanner, IConfiguration configuration,
    ILogger<AutoTagBackfillQueue> logger) : BackgroundService
{
    private readonly Channel<AutoTagBackfillJob> _queue = Channel.CreateUnbounded<AutoTagBackfillJob>();
    private readonly ConcurrentDictionary<string, AutoTagBackfillJob> _jobs = new(StringComparer.Ordinal);
    private string DirectoryPath => Path.Combine(configuration["TaskRepository"]
        ?? throw new InvalidOperationException("TaskRepository is required for auto-tag jobs."), "auto-tag", "jobs");

    public AutoTagBackfillJob Enqueue(string project, bool apply)
    {
        if (!service.Projects().Contains(project)) throw new ArgumentException("Unknown project.");
        if (_jobs.Values.Count(job => job.Status is "queued" or "running") >= 32)
            throw new InvalidOperationException("The auto-tag backfill queue is full.");
        var job = new AutoTagBackfillJob(Guid.NewGuid().ToString("N"), project, apply, "queued", DateTimeOffset.UtcNow);
        Save(job);
        if (!_queue.Writer.TryWrite(job)) throw new InvalidOperationException("The auto-tag backfill queue is closed.");
        return job;
    }

    public AutoTagBackfillJob? Read(string project, string id)
    {
        if (_jobs.TryGetValue(id, out var cached)) return cached.Project == project ? cached : null;
        if (!Guid.TryParseExact(id, "N", out _)) return null;
        var path = Path.Combine(DirectoryPath, id + ".json");
        if (!File.Exists(path)) return null;
        var job = JsonSerializer.Deserialize<AutoTagBackfillJob>(File.ReadAllText(path), TagMaintenancePolicy.Json);
        return job?.Project == project ? job : null;
    }

    private void Save(AutoTagBackfillJob job)
    {
        Directory.CreateDirectory(DirectoryPath);
        var path = Path.Combine(DirectoryPath, job.Id + ".json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, TagMaintenancePolicy.Encode(job));
        File.Move(temp, path, overwrite: true);
        _jobs[job.Id] = job;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
        if (Directory.Exists(DirectoryPath))
        {
            foreach (var path in Directory.GetFiles(DirectoryPath, "*.json"))
            {
                try
                {
                    var job = JsonSerializer.Deserialize<AutoTagBackfillJob>(File.ReadAllText(path), TagMaintenancePolicy.Json);
                    if (job == null) continue;
                    if (_jobs.ContainsKey(job.Id)) continue;
                    _jobs[job.Id] = job;
                    if (job.Status is "queued" or "running") await _queue.Writer.WriteAsync(job, stoppingToken);
                }
                catch (Exception ex) { logger.LogWarning(ex, "auto-tag-job-read-failed path={Path}", path); }
            }
        }
        await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                Save(job with { Status = "running", Error = null });
                await service.BackfillAsync(job.Project, job.Apply, stoppingToken);
                Save(job with { Status = "completed", CompletedAt = DateTimeOffset.UtcNow, Error = null });
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogError(ex, "auto-tag-backfill-failed project={Project} job={Job}", job.Project, job.Id);
                Save(job with { Status = "failed", CompletedAt = DateTimeOffset.UtcNow, Error = ex.Message });
            }
        }
    }
}

/// <summary>Creation detector. First start records the existing inventory; later scans classify new active items.</summary>
public sealed class AutoTagCreationWorker(AutoTaggingService service, ITagMaintenanceWorkspace workspace,
    TaskScannerService scanner, IConfiguration configuration, ILogger<AutoTagCreationWorker> logger) : BackgroundService
{
    private readonly SemaphoreSlim _wake = new(0, 1);
    public void Wake()
    {
        if (_wake.CurrentCount != 0) return;
        try { _wake.Release(); }
        catch (SemaphoreFullException ex) { SilentCatch.Note(ex, "An auto-tag scan is already queued."); }
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            await ScanOnceAsync(stoppingToken);
            await _wake.WaitAsync(TimeSpan.FromMinutes(2), stoppingToken);
        }
    }

    internal async Task ScanOnceAsync(CancellationToken ct)
    {
        var classified = 0;
        var failed = 0;
        var deferred = 0;
        var capped = 0;
        var projectErrors = 0;
        string? firstError = null;
        foreach (var project in service.Projects())
        {
            if (!service.Enabled(project)) continue;
            try
            {
                if (service.HasPendingApply(project))
                    await service.BackfillAsync(project, apply: true, ct);
                // A durable baseline keeps a deployment from silently applying a full backfill.
                var root = configuration["TaskRepository"];
                if (string.IsNullOrWhiteSpace(root)) continue;
                var path = Path.Combine(root, "auto-tag", TagMaintenancePolicy.Fingerprint(project) + ".observed.json");
                var nonArchivedCards = scanner.ScanAllJobsWithArchive()
                    .Where(task => task.ProjectName == project && AutoTaggingPolicy.EligibleCard(task))
                    .Select(task => task.Id).ToHashSet(StringComparer.Ordinal);
                var snapshot = workspace.CaptureForClassification(project);
                var items = snapshot.Items
                    .Where(item => item.Project == project && (item.Kind == "card"
                        ? nonArchivedCards.Contains(item.Id) : item.Active)).ToList();
                var inventoryError = snapshot.Unreadable.FirstOrDefault()?.Error;
                if (inventoryError != null)
                    logger.LogWarning("auto-tag-inventory-partial project={Project} reason={Reason}", project, inventoryError);
                var now = items.Select(i => i.Kind + ":" + i.Id).ToHashSet(StringComparer.Ordinal);
                if (!File.Exists(path))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, TagMaintenancePolicy.Encode(now));
                    service.RecordCycle(project, inventoryError);
                    continue;
                }
                var previous = JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(path), TagMaintenancePolicy.Json) ?? [];
                var dueFailures = service.DueFailedKeys(project, snapshot, items, ct);
                if (now.Except(previous).Any() || dueFailures.Count > 0)
                {
                    var recorded = service.Read(project).Select(result => result.Kind + ":" + result.Id)
                        .ToHashSet(StringComparer.Ordinal);
                    var newKeys = now.Except(previous).Concat(dueFailures).Except(recorded)
                        .ToHashSet(StringComparer.Ordinal);
                    if (newKeys.Count > 0)
                    {
                        var report = await service.BackfillAsync(project, apply: true, ct, newKeys);
                        classified += report.Classified;
                        failed += report.Failed;
                        deferred += report.Deferred;
                        capped += report.Capped;
                        now.ExceptWith(report.CappedKeys);
                    }
                    File.WriteAllText(path, TagMaintenancePolicy.Encode(now));
                }
                service.RecordCycle(project, inventoryError);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                projectErrors++;
                firstError ??= project + ": " + ex.GetType().Name + ": " + ex.Message;
                service.RecordCycle(project, ex.GetType().Name + ": " + ex.Message,
                    service.ApplyingItem(project));
            }
        }
        if (failed > 0 || projectErrors > 0)
            logger.LogWarning("auto-tag-cycle classified={Classified} failed={Failed} deferred={Deferred} capped={Capped} projectErrors={ProjectErrors} firstError={FirstError}",
                classified, failed, deferred, capped, projectErrors, firstError);
        else
            logger.LogInformation("auto-tag-cycle classified={Classified} failed={Failed} deferred={Deferred} capped={Capped} projectErrors={ProjectErrors}",
                classified, failed, deferred, capped, projectErrors);
    }
}

public static class AutoTaggingEndpoints
{
    public static void MapAutoTaggingEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/projects/{project}/auto-tag");
        group.MapGet("/", (string project, AutoTaggingService service) => Results.Ok(service.Read(project)));
        group.MapGet("/report", (string project, AutoTaggingService service) =>
            service.ReadReport(project) is { } report ? Results.Ok(report) : Results.NotFound());
        group.MapGet("/status", (string project, AutoTaggingService service) =>
            Results.Ok(service.ReadStatus(project)));
        group.MapPost("/backfill", async (string project, bool apply, AutoTaggingService service, CancellationToken ct) =>
            Results.Ok(await service.BackfillAsync(project, apply, ct)));
        group.MapPost("/backfill-jobs", (string project, bool apply, AutoTagBackfillQueue jobs) =>
        {
            var job = jobs.Enqueue(project, apply);
            return Results.Accepted($"/api/projects/{Uri.EscapeDataString(project)}/auto-tag/backfill-jobs/{job.Id}", job);
        });
        group.MapGet("/backfill-jobs/{id}", (string project, string id, AutoTagBackfillQueue jobs) =>
            jobs.Read(project, id) is { } job ? Results.Ok(job) : Results.NotFound());
    }
}
