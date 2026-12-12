using AgentStudio.DecisionRecords;
using System.Text.Json;
using AgentStudio.Prompts;

namespace AgentStudio.Tags;

public interface ITagMaintenanceSynthesis
{
    string Model { get; }
    Task<IReadOnlyList<TagMaintenanceProposal>> ProposeAsync(string project, string runId, string input, CancellationToken ct);
}

public sealed class TagMaintenanceSynthesis(CliOneShotRegistry oneShots, RuntimePromptService prompts) : ITagMaintenanceSynthesis
{
    public const string PromptTemplate = "tag-maintenance-synthesis.md";
    public string Model => ModelFamilyResolver.Resolve(ModelFamilies.ClaudeSonnet);
    public async Task<IReadOnlyList<TagMaintenanceProposal>> ProposeAsync(string project, string runId, string input, CancellationToken ct)
    {
        var prompt = prompts.Render(PromptTemplate, new Dictionary<string, string?> { ["input"] = input },
            new PromptCallContext(Project: project, Step: "periodic-tag-maintenance", Model: Model));
        if (prompt.Length > 220_000) throw new InvalidOperationException("Maintenance context exceeds the bounded synthesis budget.");
        var cli = oneShots.Get(CliTypes.Claude) ?? throw new InvalidOperationException("Sonnet synthesis CLI unavailable.");
        var result = await cli.RunAsync(new(CliTypes.Claude, Model, prompt)
        {
            ThinkingLevel = "high", Timeout = TimeSpan.FromMinutes(3), Project = project,
            Source = "tag-maintenance", StepId = "periodic-tag-maintenance",
            TemplateRef = PromptTemplate,
            SelectionConsumer = AgentStudio.TaskServer.Contracts.SelectionConsumers.OneShot("tags"),
        }, ct);
        if (!result.Ok) throw new InvalidOperationException(result.Error ?? "Tag synthesis failed.");
        var json = JsonReplyExtractor.ExtractJsonArray(result.ParsedText);
        try
        {
            return JsonSerializer.Deserialize<List<TagMaintenanceProposal>>(json ?? "", TagMaintenancePolicy.Json)
                ?? throw new JsonException("Proposal array was null.");
        }
        catch (JsonException ex)
        {
            var prefix = result.ParsedText.Replace("\r", " ").Replace("\n", " ");
            if (prefix.Length > 120) prefix = prefix[..120];
            throw new InvalidOperationException(
                $"Tag maintenance run {runId} returned invalid proposal JSON. Answer begins: '{prefix}'. {ex.Message}", ex);
        }
    }
}

/// <summary>One serialized coordinator, durable run reports and a write-ahead decision audit.</summary>
public sealed class TagMaintenanceService(ITagMaintenanceWorkspace workspace, ITagMaintenanceSynthesis synthesis,
    TagGoldenSetEvaluator goldenSets, IConfiguration configuration, TimeProvider? clock = null,
    StudioDecisionStore? decisions = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    public IReadOnlyList<string> Projects() => workspace.Projects();
    private string PathFor(string project)
    {
        if (!workspace.Projects().Contains(project)) throw new ArgumentException("Unknown project.");
        var root = configuration["TaskRepository"];
        if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException("TaskRepository is required for maintenance reports.");
        return Path.Combine(root, "tag-maintenance", TagMaintenancePolicy.Fingerprint(project) + ".json");
    }
    public TagMaintenanceState Read(string project)
    {
        var path = PathFor(project);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<TagMaintenanceState>(File.ReadAllText(path), TagMaintenancePolicy.Json)
                ?? throw new InvalidOperationException("Invalid maintenance report.")
            : new();
    }
    private void Save(string project, TagMaintenanceState state)
    {
        var path = PathFor(project);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, TagMaintenancePolicy.Encode(state));
        File.Move(temporary, path, overwrite: true);
    }

    public async Task<TagMaintenanceRun?> RunAsync(string project, bool force = false, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var state = Read(project);
            var interval = TimeSpan.FromHours(Math.Clamp(configuration.GetValue<int?>("TagMaintenance:IntervalHours") ?? 168, 1, 8760));
            var retryDelay = TimeSpan.FromMinutes(Math.Clamp(
                configuration.GetValue<int?>("TagMaintenance:RetryDelayMinutes") ?? 60, 1, 1440));
            if (!force && !TagMaintenancePolicy.Due(state, time.GetUtcNow(), interval, retryDelay)) return null;
            // Recover a persisted proposal whose card creation was interrupted before its receipt.
            foreach (var decision in state.Decisions.Where(d => d.CardId.Length == 0))
                decision.CardId = workspace.CreateCard(project, decision);
            var run = new TagMaintenanceRun { StartedAt = time.GetUtcNow(), Model = synthesis.Model };
            state.Runs.Add(run);
            // Bounded history: repeated failures cannot grow the report file without limit.
            TagMaintenancePolicy.TrimRuns(state, Math.Clamp(
                configuration.GetValue<int?>("TagMaintenance:RunHistoryLimit") ?? 50, 10, 1000));
            Save(project, state);
            try
            {
                var snapshot = workspace.Capture(project);
                run.Unreadable = snapshot.Unreadable;
                run.UsageComplete = snapshot.UsageComplete;
                run.ProjectsWithoutCheckout = snapshot.WithoutCheckout;
                run.GoldenSet = await goldenSets.EvaluateAsync(project, snapshot, ct);
                var active = snapshot.Items.Where(item => item.Project == project && item.Active).ToArray();
                run.EligibleItems = active.Length;
                if (snapshot.WithoutCheckout.Contains(project))
                {
                    // Every proposal kind is planned against an area glossary page, which needs a checkout.
                    run.SynthesisSkipped = "Project has no repository checkout, so it has no area glossary to plan a proposal against.";
                    run.Status = "reported";
                    Save(project, state);
                    return run;
                }
                var offset = state.ItemsReviewedTotal
                    ?? state.Runs.Where(r => r.Status == "reported").Sum(r => r.ItemsReviewed);
                var selected = active.Length == 0 ? [] : Enumerable.Range(0, Math.Min(30, active.Length))
                    .Select(i => active[(offset + i) % active.Length]).ToArray();
                run.ItemsReviewed = selected.Length;
                run.TextOffset = active.Length == 0 ? 0 : offset % active.Length;
                run.GlobalUsage = snapshot.Registry.ToDictionary(t => t.Id,
                    t => snapshot.Items.Count(i => i.Tags.Contains(t.Id)));
                var input = TagMaintenancePolicy.Encode(new
                {
                    project, snapshot.Registry, snapshot.AreaIds, snapshot.Glossaries,
                    globalUsage = run.GlobalUsage,
                    usageComplete = snapshot.UsageComplete,
                    unreadable = snapshot.Unreadable,
                    otherProjectUsage = snapshot.Registry.ToDictionary(t => t.Id,
                        t => snapshot.Items.Count(i => i.Project != project && i.Tags.Contains(t.Id))),
                    eligibleItems = active.Length, offset,
                    excerptLimit = 4000,
                    items = selected.Select(i => i with { Text = i.Text.Length > 4000 ? i.Text[..4000] : i.Text }),
                });
                var proposals = await synthesis.ProposeAsync(project, run.Id, input, ct);
                if (proposals.Count > 20) throw new ArgumentException("Synthesis exceeded 20 proposals.");
                // Incomplete usage counts cannot prove a tag unused; the other proposal kinds continue.
                if (!snapshot.UsageComplete)
                {
                    run.RetireProposalsSuppressed = proposals.Count(p => p.Kind == "retire");
                    proposals = proposals.Where(p => p.Kind != "retire").ToArray();
                }
                // Validate the whole response before any proposal card is persisted.
                var planned = proposals.Select(proposal =>
                {
                    var changes = TagMaintenancePolicy.Plan(project, snapshot, proposal);
                    return new TagMaintenanceDecision
                    {
                        Id = TagMaintenancePolicy.Fingerprint(TagMaintenancePolicy.Encode(changes)),
                        Proposal = proposal, Changes = changes,
                    };
                }).ToArray();
                foreach (var decision in planned)
                {
                    if (state.Decisions.Any(d => d.Id == decision.Id)) continue;
                    state.Decisions.Add(decision);
                    run.Decisions.Add(decision.Id);
                    Save(project, state);
                    decision.CardId = workspace.CreateCard(project, decision);
                    Save(project, state);
                }
                state.ItemsReviewedTotal = offset + selected.Length;
                run.Status = "reported";
            }
            catch (OperationCanceledException)
            {
                state.Runs.Remove(run);
                Save(project, state);
                throw;
            }
            catch (Exception ex)
            {
                run.Status = "failed";
                run.Error = ex.Message;
            }
            Save(project, state);
            return run;
        }
        finally { _gate.Release(); }
    }

    public async Task<TagMaintenanceDecision> DecideAsync(string project, string id, string option, string actor,
        CancellationToken ct = default)
    {
        if (option is not ("apply" or "keep") || string.IsNullOrWhiteSpace(actor))
            throw new ArgumentException("An explicit apply/keep choice and actor are required.");
        await _gate.WaitAsync(ct);
        try
        {
            var state = Read(project);
            var decision = state.Decisions.SingleOrDefault(d => d.Id == id)
                ?? throw new ArgumentException("Unknown decision.");
            if (decision.Status is "applied" or "rejected") return decision;
            if (option == "keep")
            {
                if (decision.Status != "pending") throw new InvalidOperationException("A partially applied decision must be resumed, not rejected.");
                decision.Status = "rejected";
                state.Audit.Add(new(time.GetUtcNow(), id, actor, "rejected", "Operator chose keep."));
                SaveChoice("Operator chose keep.");
                return decision;
            }
            // Validate every preimage before the first side effect, including retries after interruption.
            foreach (var change in decision.Changes)
            {
                var current = workspace.Read(change);
                if (current != change.Before && current != change.After)
                    throw new InvalidOperationException($"Stale proposal: {change.Kind}/{change.Id}. No further writes applied.");
            }
            var snapshot = workspace.Capture(project);
            // Fail closed: incomplete counts cannot prove that every reference of the source tag is rewritten.
            if (decision.Proposal.Kind is "merge" or "retire" && !snapshot.UsageComplete)
                throw new InvalidOperationException(
                    $"Usage counts are incomplete ({snapshot.Unreadable.Count} unreadable inventory items); a {decision.Proposal.Kind} cannot be applied. No writes applied.");
            if (decision.Proposal.Kind == "add" && snapshot.AreaIds.Contains(decision.Proposal.Target))
                throw new InvalidOperationException("Proposed facet id became an area. Request a fresh proposal.");
            if (decision.Proposal.Kind is "merge" or "retire")
            {
                var references = snapshot.Items.Where(i => i.Tags.Contains(decision.Proposal.Source));
                if (references.Any(i => !decision.Changes.Any(c => c.Kind == i.Kind && c.Project == i.Project && c.Id == i.Id))
                    || snapshot.AreaIds.Contains(decision.Proposal.Source))
                    throw new InvalidOperationException("Source tag gained new references or became an area. Request a fresh proposal.");
            }
            decision.Status = "applying";
            decision.Error = null;
            state.Audit.Add(new(time.GetUtcNow(), id, actor, "approved", "Operator chose apply; exact before/after plan retained in decision."));
            SaveChoice("Operator chose apply."); // Approval must be durable before mutation.
            try
            {
                foreach (var change in decision.Changes)
                {
                    if (workspace.Write(change))
                    {
                        state.Audit.Add(new(time.GetUtcNow(), id, actor, "written", $"{change.Kind}/{change.Id}"));
                        Save(project, state);
                        try
                        {
                            if (workspace.Read(change) != change.After)
                                throw new InvalidOperationException("The persisted value does not match the approved change.");
                        }
                        catch (Exception ex)
                        {
                            var detail = $"{change.Kind}/{change.Id}: mutation applied, verification failed: {ex.Message}";
                            state.Audit.Add(new(time.GetUtcNow(), id, actor, "verification-failed", detail));
                            Save(project, state);
                            throw new InvalidOperationException(detail, ex);
                        }
                    }
                }
                decision.Status = "applied";
                state.Audit.Add(new(time.GetUtcNow(), id, actor, "applied", "All changes verified."));
            }
            catch (Exception ex)
            {
                decision.Status = "partial";
                decision.Error = ex.Message;
                state.Audit.Add(new(time.GetUtcNow(), id, actor, "partial", ex.Message));
            }
            Save(project, state);
            return decision;

            void SaveChoice(string reason)
            {
                if (decisions is null || decision.DecisionId is not null)
                {
                    Save(project, state);
                    return;
                }
                var source = StudioDecisionWriter.Source("tag-proposal", decisions.ProjectKey(project), decision.Id);
                var step = StudioDecisionWriter.Step("tag-proposal", time.GetUtcNow().UtcDateTime, option, reason,
                    actor, StudioDecisionDecider.ActorKind(actor));
                decisions.WriteChoice(source, project, $"Tag proposal for {decision.Proposal.Target}", decision.CardId, step, recordId =>
                {
                    decision.DecisionId = recordId;
                    Save(project, state);
                    return true;
                });
            }
        }
        finally { _gate.Release(); }
    }
}
