using System.Text.Json;
using System.Text.Json.Serialization;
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
    // Preserve the serialized event identity when replaying older pending batches.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InputDigest { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EscalationReason { get; init; }
}
public sealed record AutoTagReport(string Project, bool Applied, int Eligible, int AlreadyTagged, int Classified,
    Dictionary<string, int> CountsPerArea, List<AutoTagResult> LowConfidence,
    TagGoldenSetReport GoldenSet, List<AutoTagResult> Items)
{
    public int Failed { get; init; }
    public string? InventoryError { get; init; }
    public int Deferred { get; init; }
    public int Capped { get; init; }
    public string[] CappedKeys { get; init; } = [];
    public List<string> SkippedConflicts { get; init; } = [];
}
internal sealed record AutoTagPendingApply(AutoTagReport Report, List<TagMaintenanceChange> Changes);

public sealed record AutoTagProjectStatus(DateTimeOffset? LastSuccessfulCycle = null,
    string? LastError = null, string? BlockingItem = null);

public sealed record AutoTagBackfillJob(string Id, string Project, bool Apply, string Status,
    DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt = null, string? Error = null)
{
    public string[] AdmittedKeys { get; init; } = [];
}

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
    Func<Action<AutoTagRoute>, CancellationToken, Task<AutoTagValidation>> RunAsync)
{
    public bool Shortlisted { get; init; }
    internal int PromptCharacters { get; init; }
    internal IReadOnlySet<string> AllowedTags { get; init; } = new HashSet<string>();
}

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
        string thinkingLevel, bool recordPrompt = true) =>
        Prepare(project, item, snapshot, thinkingLevel, recordPrompt, fullCatalogue: false);

    internal AutoTagAttempt Prepare(string project, TagMaintenanceItem item, TagMaintenanceSnapshot snapshot,
        string thinkingLevel, bool recordPrompt, bool fullCatalogue)
    {
        var routePolicy = ResolveRoute(settings.Get(project));
        var route = routePolicy with { ThinkingLevel = thinkingLevel };
        var areaIds = areas.List(project).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        var body = item.Text[..Math.Min(item.Text.Length, 4000)];
        var full = AutoTagCatalogue.Full(areas.EffectiveTags(project), snapshot);
        var (shortlist, terms) = AutoTagCatalogue.Match(full, areaIds, item.Title, body);
        (string Text, Action<PromptCallContext?> Record) Render(AutoTagCatalogue.Projection projection) =>
            prompts.PrepareRender("auto-tag.md", new Dictionary<string, string?> { ["input"] = projection.Encode(item, body) });

        var baseline = Render(full);
        var compact = Render(full with { Glossaries = terms });
        if (compact.Text.Length > MaxPromptCharacters)
            compact = Render(full with { Glossaries = new(StringComparer.Ordinal) });
        var search = shortlist == null ? compact : Render(shortlist);
        var wide = baseline.Text.Length <= MaxPromptCharacters ? baseline : compact;
        var canShortlist = shortlist != null && search.Text.Length <= MaxPromptCharacters
            && search.Text.Length < compact.Text.Length;
        var normal = canShortlist ? search : compact;
        var shortlisted = !fullCatalogue && thinkingLevel == "low" && canShortlist;
        var (prompt, record) = fullCatalogue ? baseline : thinkingLevel == "high" ? wide : normal;
        var allowed = (shortlisted ? shortlist! : full).Registry.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var receiptDigest = TagMaintenancePolicy.Fingerprint(TagMaintenancePolicy.Encode(new
        {
            version = 2, project, baseline = baseline.Text,
            normalPrompt = TagMaintenancePolicy.Fingerprint(normal.Text),
            escalationPrompt = TagMaintenancePolicy.Fingerprint(wide.Text),
            areaIds = areaIds.Order(StringComparer.Ordinal), routePolicy,
            normal = "low", escalation = "high", AutoTaggingPolicy.ConfidenceThreshold,
            MaxPromptCharacters, MaxResponseCharacters, MaxOutputTokens,
        }));
        return new(receiptDigest, route, ClassifyAsync)
        {
            Shortlisted = shortlisted, PromptCharacters = prompt.Length, AllowedTags = allowed,
        };

        async Task<AutoTagValidation> ClassifyAsync(Action<AutoTagRoute> beforeLaunch, CancellationToken ct)
        {
            if (prompt.Length > MaxPromptCharacters)
                return new(AutoTagOutcome.PromptLimit);
            if (oneShots.Get(route.Cli) == null)
                return new(AutoTagOutcome.TransientFailure);
            var result = await oneShots.DispatchAsync(new(route.Cli, route.Model, prompt)
            {
                ThinkingLevel = thinkingLevel, Timeout = TimeSpan.FromMinutes(2),
                Project = item.Creation?.Project ?? project,
                JobId = item.Kind == "card" && item.Creation is null ? item.Id : null,
                CreationCorrelationId = item.Creation?.CreationId, ActorId = item.Creation?.Actor,
                WorkspaceId = item.Creation?.Workspace, CardClass = item.Creation?.CardClass,
                CardMode = item.Creation?.CardMode,
                Source = StepId, StepId = StepId, TemplateRef = "auto-tag.md", ClaudeMaxOutputTokens = MaxOutputTokens,
                ExtraArgs = route.Cli == CliTypes.Claude ? ["--max-budget-usd", "0.10"] : [],
            }, ct, effective =>
            {
                beforeLaunch(new(effective.CliType, effective.Model, effective.ThinkingLevel));
                if (recordPrompt) record(new(project, StepId, effective.Model));
            });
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
    ProjectSettingsService settings, TaskScannerService scanner,
    AreaRegistryService areaRegistry,
    TimelineLog timeline, OrchestratorLog activity, IConfiguration configuration, TimeProvider? clock = null,
    AutoTagCallBudget? callBudget = null, ILogger<AutoTaggingService>? logger = null,
    IHostApplicationLifetime? lifetime = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly AutoTagCallBudget budget = callBudget ?? new AutoTagCallBudget(configuration, clock);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly AutoTagReceiptStore _receipts = new(configuration);
    private readonly ConcurrentDictionary<(string Project, bool Apply), Lazy<Task<AutoTagReport>>> _backfills = new();
    private readonly ConcurrentDictionary<string, string> _applyingItems = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<string> Projects() => workspace.Projects();
    public bool Enabled(string project) => settings.Get(project).AutoTag;
    internal async Task<string[]?> ClassifyCreationAsync(string project, TagMaintenanceItem item, CancellationToken ct)
    {
        if (!Enabled(project) || !Projects().Contains(project) || areaRegistry.List(project).Count == 0)
            return null;

        var snapshot = workspace.CaptureForClassification(project);
        var attempt = classifier.Prepare(project, item, snapshot, "low");
        try
        {
            var result = await attempt.RunAsync(route => budget.Admit(project, item, attempt, route), ct);
            if (result.Prediction is not { } prediction) return [];
            if (prediction.Confidence >= AutoTaggingPolicy.ConfidenceThreshold) return prediction.Tags;

            var escalation = classifier.Prepare(project, item, snapshot, "high");
            if (escalation.Fingerprint != attempt.Fingerprint) return [];
            result = await escalation.RunAsync(route => budget.Admit(project, item, escalation, route), ct);
            return result.Prediction is { Confidence: >= AutoTaggingPolicy.ConfidenceThreshold } accepted
                ? accepted.Tags : [];
        }
        catch (AutoTagAdmissionDeniedException)
        {
            return [];
        }
    }

    private AutoTagAttempt? TryPrepare(string project, TagMaintenanceItem item, TagMaintenanceSnapshot snapshot,
        string thinkingLevel, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return classifier.Prepare(project, item, snapshot, thinkingLevel);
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

    private sealed record ObservedInventory(HashSet<string> Seen, HashSet<string> Tracked, HashSet<string> Baselined);
    private static readonly string[] ItemKinds = ["card", "wiki", "dossier"];

    private static string ItemKey(TagMaintenanceItem item) => item.Kind + ":" + item.Id;

    private IReadOnlySet<string> Observe(string project, IReadOnlyList<TagMaintenanceItem> items,
        IReadOnlyList<TagMaintenanceUnreadableItem> unreadable)
    {
        var path = Path.ChangeExtension(StatePath(project), ".observed.json");
        var inventory = new ObservedInventory(new(StringComparer.Ordinal), new(StringComparer.Ordinal),
            new(StringComparer.Ordinal));
        var changed = false;
        if (File.Exists(path))
        {
            using var previous = JsonDocument.Parse(File.ReadAllText(path));
            if (previous.RootElement.ValueKind == JsonValueKind.Array)
            {
                // The old worker omitted capped keys from its observed inventory.
                inventory.Seen.UnionWith(previous.RootElement.Deserialize<HashSet<string>>(TagMaintenancePolicy.Json)!);
                inventory.Baselined.UnionWith(ItemKinds);
                changed = true;
            }
            else
            {
                inventory = previous.RootElement.Deserialize<ObservedInventory>(TagMaintenancePolicy.Json)
                    ?? throw new InvalidOperationException("Auto-tag observed inventory is empty.");
            }
        }

        var unavailable = unreadable.Where(item => item.Project == project).Select(item => item.Kind)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var kind in ItemKinds)
        {
            // Delay a kind's first baseline while its inventory is unavailable. A restored
            // checkout must not turn its existing wiki articles or Dossiers into arrivals.
            if (kind != "card" && (unavailable.Contains("checkout") || unavailable.Contains(kind + "-inventory")))
                continue;
            var baseline = inventory.Baselined.Add(kind);
            changed |= baseline;
            if (baseline)
                foreach (var item in unreadable.Where(item => item.Project == project && item.Kind == kind))
                    inventory.Seen.Add(kind + ":" + item.Id);
            foreach (var item in items.Where(item => item.Kind == kind))
            {
                var key = ItemKey(item);
                if (!inventory.Seen.Add(key)) continue;
                changed = true;
                if (!baseline) inventory.Tracked.Add(key);
            }
        }
        if (changed) new AtomicJsonFileWriter().Write(path, TagMaintenancePolicy.Encode(inventory));
        return inventory.Tracked;
    }

    public Task<AutoTagReport> BackfillAsync(string project, bool apply, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = (project, apply);
        // Duplicate callers share the batch and its bound. A disconnected caller
        // cancels only its wait, while shutdown still cancels the shared batch.
        var work = _backfills.GetOrAdd(key, _ => new(() =>
            RunAsync(project, apply, automatic: false, lifetime?.ApplicationStopping ?? CancellationToken.None)));
        var task = work.Value;
        _ = task.ContinueWith(completed =>
        {
            _ = completed.Exception;
            _backfills.TryRemove(new(key, work));
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task.WaitAsync(ct);
    }

    internal Task<AutoTagReport> ResumeBackfillAsync(AutoTagBackfillJob job, Action<string[]> persistAdmissions,
        CancellationToken ct) => RunAsync(job.Project, job.Apply, automatic: false, ct,
            new HashSet<string>(job.AdmittedKeys, StringComparer.Ordinal), persistAdmissions);

    internal async Task<AutoTagReport> ScanAsync(string project, CancellationToken ct)
    {
        var report = await RunAsync(project, apply: true, automatic: true, ct);
        RecordCycle(project, report.InventoryError);
        return report;
    }

    private async Task<AutoTagReport> RunAsync(string project, bool apply, bool automatic, CancellationToken ct,
        HashSet<string>? admittedKeys = null, Action<string[]>? persistAdmissions = null)
    {
        var gate = _gates.GetOrAdd(project, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (apply && HasPendingApply(project)) return CompletePending(project, ct);
            var snapshot = ProposedGlossaryContext.Apply(project, workspace.CaptureForClassification(project));
            var inventoryError = snapshot.Unreadable.FirstOrDefault()?.Error;
            if (inventoryError != null)
                logger?.LogWarning("auto-tag-inventory-partial project={Project} reason={Reason}", project, inventoryError);
            var projectItems = snapshot.Items.Where(i => i.Project == project).ToList();
            var tracked = automatic ? Observe(project, projectItems, snapshot.Unreadable) : null;
            var prior = Read(project).ToDictionary(x => (x.Kind, x.Id));
            var nonArchivedCards = scanner.ScanAllJobsWithArchive()
                .Where(t => t.ProjectName == project && AutoTaggingPolicy.EligibleCard(t))
                .Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            bool Eligible(TagMaintenanceItem item) => item.Kind == "card"
                ? nonArchivedCards.Contains(item.Id) : item.Active;
            var eligible = projectItems.Where(Eligible).ToList();
            // Dossier descriptors are authored by agents and often carry free words. Those ids cannot be
            // written back through the Dossier tag boundary, so such a Dossier still awaits classification.
            var vocabulary = areaRegistry.EffectiveTags(project).Select(tag => tag.Id).ToHashSet(StringComparer.Ordinal);
            bool Untagged(TagMaintenanceItem item) => item.Tags.Length == 0
                || (item.Kind == "dossier" && !item.Tags.All(vocabulary.Contains));
            var candidates = eligible.Where(i => Untagged(i)
                && (tracked == null || tracked.Contains(ItemKey(i))
                    || prior.GetValueOrDefault((i.Kind, i.Id))?.InputDigest != null)
                // Older settled results lack evidence digests. Preserve them across upgrades.
                && (!prior.TryGetValue((i.Kind, i.Id), out var result) || result.InputDigest != null));
            var golden = new TagGoldenSetReport
            {
                Message = "Golden-set quality is evaluated by tag maintenance.",
            };
            var results = new List<AutoTagResult>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var low = new List<AutoTagResult>();
            var areas = areaRegistry.List(project).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            var changes = new List<TagMaintenanceChange>();
            var failed = 0;
            var deferred = 0;
            var capped = 0;
            var cappedKeys = new List<string>();
            var itemLimit = Math.Clamp(configuration.GetValue("AutoTag:BackfillItemLimit", 60), 1, 1000);
            admittedKeys ??= new(StringComparer.Ordinal);

            void Cap(TagMaintenanceItem item)
            {
                capped++;
                cappedKeys.Add(ItemKey(item));
            }

            async Task<(TagClassificationPrediction? Prediction, AutoTagRoute? Route)> ClassifyAsync(
                TagMaintenanceItem item, AutoTagAttempt? attempt, string? escalationReason)
            {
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
                                if (!automatic && admittedKeys.Add(ItemKey(item)))
                                    persistAdmissions?.Invoke(admittedKeys.Order(StringComparer.Ordinal).ToArray());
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
                        Cap(item);
                    else deferred++;
                    return (null, null);
                }
                if (route == null) ct.ThrowIfCancellationRequested();

                var effectiveRoute = route ?? attempt?.RequestedRoute;
                if (validation.Outcome != AutoTagOutcome.Accepted)
                {
                    budget.Failed(project, item, attempt, effectiveRoute, validation);
                    failed++;
                }
                logger?.LogInformation(
                    "auto-tag-validation project={Project} kind={Kind} id={Id} input={Fingerprint} cli={Cli} model={Model} thinking={Thinking} outcome={Outcome} escalation={EscalationReason} inputTokens={InputTokens} outputTokens={OutputTokens} cacheReadTokens={CacheReadTokens} cacheCreationTokens={CacheCreationTokens} reasoningTokens={ReasoningTokens}",
                    project, item.Kind, item.Id, attempt?.Fingerprint ?? AutoTagCallPolicy.ContentFingerprint(item),
                    effectiveRoute?.Cli, effectiveRoute?.Model, effectiveRoute?.ThinkingLevel, validation.Outcome, escalationReason,
                    validation.Usage?.InputTokens,
                    validation.Usage?.OutputTokens, validation.Usage?.CacheReadTokens,
                    validation.Usage?.CacheCreationTokens, validation.Usage?.ReasoningTokens);
                return (validation.Prediction, effectiveRoute);
            }

            foreach (var existing in eligible.Where(i => !Untagged(i)))
                foreach (var area in existing.Tags.Where(areas.Contains))
                    counts[area] = counts.GetValueOrDefault(area) + 1;
            foreach (var item in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var normal = TryPrepare(project, item, snapshot, "low", ct);
                var digest = normal?.Fingerprint;
                if (digest != null && prior.GetValueOrDefault((item.Kind, item.Id))?.InputDigest == digest)
                    continue;

                var receipt = digest == null ? null : _receipts.Read(project, item, digest);
                if (receipt?.Settled != true)
                {
                    if (!automatic && admittedKeys.Count >= itemLimit && !admittedKeys.Contains(ItemKey(item)))
                    {
                        Cap(item);
                        continue;
                    }
                    if (receipt == null)
                    {
                        var (initial, route) = await ClassifyAsync(item, normal, null);
                        if (initial == null || route == null || digest == null) continue;
                        var escalate = initial.Confidence < AutoTaggingPolicy.ConfidenceThreshold;
                        var reason = !escalate ? null : normal!.Shortlisted
                            ? "low-confidence-shortlist" : "low-confidence";
                        receipt = new(initial, route, time.GetUtcNow(), reason, Settled: !escalate);
                        _receipts.Save(project, item, digest, receipt);
                    }

                    if (!receipt.Settled)
                    {
                        var high = TryPrepare(project, item, snapshot, "high", ct);
                        // A configuration edit between the two prepares belongs to the next scan.
                        if (high != null && high.Fingerprint != digest) continue;
                        var (escalated, route) = await ClassifyAsync(item, high, receipt.EscalationReason);
                        if (escalated == null || route == null) continue;
                        receipt = receipt with { Prediction = escalated, Route = route, Settled = true };
                        _receipts.Save(project, item, digest!, receipt);
                    }
                    budget.Succeeded(project, item);
                }
                ct.ThrowIfCancellationRequested();
                var prediction = receipt.Prediction;
                var accepted = AutoTaggingPolicy.Status(prediction.Confidence) == "tagged";
                var result = new AutoTagResult(item.Kind, item.Id,
                    accepted ? "tagged" : "tags-proposed", prediction.Tags,
                    prediction.Confidence, receipt.At)
                {
                    AreaTags = prediction.Tags.Where(areas.Contains).ToArray(),
                    FacetTags = prediction.Tags.Where(tag => !areas.Contains(tag)).ToArray(),
                    ThinkingLevel = receipt.Route.ThinkingLevel ?? (receipt.EscalationReason == null ? "low" : "high"),
                    InputDigest = digest,
                    EscalationReason = receipt.EscalationReason,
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
                eligible.Count(i => !Untagged(i)), results.Count, counts, low, golden, results)
            {
                Failed = failed, Deferred = deferred, Capped = capped,
                CappedKeys = cappedKeys.ToArray(), InventoryError = inventoryError,
            };
            if (automatic && changes.Count == 0 && failed == 0 && deferred == 0 && capped == 0)
                return report;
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

    private readonly object _admission = new();
    private bool _restored;

    public AutoTagBackfillJob Enqueue(string project, bool apply)
    {
        if (!service.Projects().Contains(project)) throw new ArgumentException("Unknown project.");
        lock (_admission)
        {
            RestoreQueue();
            var pending = _jobs.Values.Where(job => job.Status is "queued" or "running").ToArray();
            var duplicate = pending.FirstOrDefault(job => job.Project == project && job.Apply == apply);
            if (duplicate != null) return duplicate;
            if (pending.Length >= 32)
                throw new InvalidOperationException("The auto-tag backfill queue is full.");
            var job = new AutoTagBackfillJob(Guid.NewGuid().ToString("N"), project, apply, "queued", DateTimeOffset.UtcNow);
            Save(job);
            if (!_queue.Writer.TryWrite(job)) throw new InvalidOperationException("The auto-tag backfill queue is closed.");
            return job;
        }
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
        var path = Path.Combine(DirectoryPath, job.Id + ".json");
        new AtomicJsonFileWriter().Write(path, TagMaintenancePolicy.Encode(job));
        _jobs[job.Id] = job;
    }

    // Enqueue can run before the scanner's first publication. Restore under the
    // same lock so requests can match pending jobs even during startup.
    private void RestoreQueue()
    {
        if (_restored) return;
        if (Directory.Exists(DirectoryPath))
        {
            foreach (var path in Directory.GetFiles(DirectoryPath, "*.json").Order(StringComparer.Ordinal))
            {
                try
                {
                    var job = JsonSerializer.Deserialize<AutoTagBackfillJob>(File.ReadAllText(path), TagMaintenancePolicy.Json);
                    if (job == null || job.Status is not ("queued" or "running") || !_jobs.TryAdd(job.Id, job)) continue;
                    if (!_queue.Writer.TryWrite(job))
                        throw new InvalidOperationException("The auto-tag backfill queue is closed.");
                }
                catch (Exception ex) { logger.LogWarning(ex, "auto-tag-job-read-failed path={Path}", path); }
            }
        }
        _restored = true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
        lock (_admission) RestoreQueue();
        await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            var running = job with { Status = "running", Error = null };
            try
            {
                Save(running);
                await service.ResumeBackfillAsync(running, keys =>
                {
                    var checkpoint = running with { AdmittedKeys = keys };
                    Save(checkpoint);
                    running = checkpoint;
                }, stoppingToken);
                Save(running with { Status = "completed", CompletedAt = DateTimeOffset.UtcNow, Error = null });
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogError(ex, "auto-tag-backfill-failed project={Project} job={Job}", job.Project, job.Id);
                Save(running with { Status = "failed", CompletedAt = DateTimeOffset.UtcNow, Error = ex.Message });
            }
        }
    }
}

/// <summary>Creation detector. First start records the existing inventory; later scans classify new active items.</summary>
public sealed class AutoTagCreationWorker(AutoTaggingService service,
    TaskScannerService scanner, ILogger<AutoTagCreationWorker> logger) : BackgroundService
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
                var report = await service.ScanAsync(project, ct);
                classified += report.Classified;
                failed += report.Failed;
                deferred += report.Deferred;
                capped += report.Capped;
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
