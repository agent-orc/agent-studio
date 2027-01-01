using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;
using DialCli = TokenEconomy.DialCli;
using EffortDial = TokenEconomy.EffortDial;

namespace AgentStudio.ModelRouting;

// ModelRoutingVendorOverride and ModelRoutingTier live in the contracts package
// (ModelSelection/ModelRoutingTierContracts.cs) with the shared planner.

public sealed record ModelRoutingTaskTypeDefault
{
    public string Tier { get; init; } = "";
    public string? HardFloorTier { get; init; }
    public string? EconomyFloorTier { get; init; }
    /// <summary>Tier for a card the intake marked as large (AGT-4659).</summary>
    public string? LargeCardTier { get; init; }
    public int Score { get; init; }
}

public sealed record ModelRoutingEconomyMode
{
    public int DowngradeSteps { get; init; } = 1;
    public string Label { get; init; } = "Economy mode";
}

// ProviderRejectionModelFallback lives in the contracts package as well.

public sealed record ModelRoutingPolicyDocument
{
    public string Version { get; init; } = "";
    public string WikiPath { get; init; } = "";
    public List<ModelRoutingTier> Tiers { get; init; } = [];
    /// <summary>
    /// Tiers that only an explicit owner pin reaches. They stay in the ladder so
    /// a pinned route still clears floors, but no default, floor, large-card
    /// route or economy step may select them (AGT-4659: gpt-6.2-astra).
    /// </summary>
    public List<string> PinOnlyTiers { get; init; } = [];
    /// <summary>Card tag the intake sets on a card it estimates as large.</summary>
    public string? LargeCardTag { get; init; }
    public Dictionary<string, ModelRoutingTaskTypeDefault> TaskTypeDefaults { get; init; } =
        new(StringComparer.OrdinalIgnoreCase);
    public List<ProviderRejectionModelFallback> ProviderRejectionFallbacks { get; init; } = [];
    public ModelRoutingEconomyMode EconomyMode { get; init; } = new();
}

public sealed record ModelRoutingRecommendation
{
    public DialSelection? Dial { get; init; }
    public string PolicyVersion { get; init; } = "";
    public string PolicyWikiPath { get; init; } = "";
    public string TaskType { get; init; } = "";
    public string Tier { get; init; } = "";
    public string Model { get; init; } = "";
    public string? ThinkingLevel { get; init; }
    public int Score { get; init; }
    public bool EconomyMode { get; init; }
    public bool EconomyDowngraded { get; init; }
    public string? CorrectnessFloorTier { get; init; }
    public string Reason { get; init; } = "";
    public int EstimatedSavingsPercent { get; init; }
}

/// <summary>
/// Repository-versioned routing rules. The JSON resource is the machine view;
/// Policy.WikiPath identifies the human-readable view of the same contract.
/// No appsettings value can change tiers, defaults, or correctness floors.
/// </summary>
public sealed class ModelRoutingPolicyRegistry
{
    private const string ResourceSuffix = "Policies.model-routing-policy.v1.json";

    private static readonly Regex CriticalFloorSignal = new(
        @"\b(P0|fencing|lease (ownership|authorit)|stale[- ]write|distributed (authority|concurr)|security|data[- ]loss|destructive migration|concurrent state machine)\w*\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SolFloorSignal = new(
        @"\b(public protocol|persistent[- ]state migration|schema migration)\w*\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RuntimeSubsystemSignal = new(
        @"\b(frontend|backend|runner|orchestrator|cli|database|storage)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public ModelRoutingPolicyDocument Policy { get; }

    public ModelRoutingPolicyRegistry()
        : this(ReadEmbeddedPolicy())
    {
    }

    internal ModelRoutingPolicyRegistry(ModelRoutingPolicyDocument policy)
    {
        Validate(policy);
        Policy = policy with
        {
            TaskTypeDefaults = new Dictionary<string, ModelRoutingTaskTypeDefault>(
                policy.TaskTypeDefaults, StringComparer.OrdinalIgnoreCase),
        };
    }

    // Keep the retired Copilot id on the catalogue path when reading older cards.
    // The execution router defaults unknown ids to Claude.
    internal static string CardProvider(string? provider)
        => string.Equals(provider, "copilot", StringComparison.OrdinalIgnoreCase) ? "copilot" : CliTypes.Normalize(provider);

    public static bool UsesDial(string? provider)
        => CardProvider(provider) is CliTypes.Codex or CliTypes.Claude;

    public ModelRoutingRecommendation RecommendCard(TaskInfo card, string prompt, bool economyMode,
        CliModelCatalog? catalogue = null)
    {
        var cli = CardProvider(card.CliType);
        var size = EstimatedSize(card);
        if (!UsesDial(cli))
            return Recommend(card.TaskType, catalogue ?? throw new ArgumentNullException(nameof(catalogue)),
                economyMode, card.Title, prompt, size);

        var floor = CorrectnessFloor(card.TaskType, card.Title, prompt);
        // A bug has a baseline floor even when the prompt contains no correctness signal.
        var critical = floor is not null && floor.Rank >= Tier("sol-medium").Rank;
        var type = TaskTypes.Normalize(card.TaskType);
        var large = size == TaskComplexity.Large;
        var workClass = (critical, card.Mode is TaskModes.Research or TaskModes.Concept, type, large) switch
        {
            (true, _, _, _) => "hard",
            (_, true, _, _) => "research",
            (_, _, TaskTypes.Chore, false) => "mechanical",
            _ => "feature-logic",
        };
        var conditions = DialConditions(card, prompt, workClass, critical);

        var dial = EffortDial.Default;
        var provider = cli == CliTypes.Codex ? DialCli.Codex : DialCli.Claude;
        var position = economyMode ? 25 : dial.DefaultPosition;
        var rung = dial.Pick(position, workClass, provider, conditions).Rung;
        if (large && workClass == "feature-logic"
            && dial.Escalate(workClass, provider, rung.Id) is { } next && dial.IsSelectable(next))
            rung = next;
        string? level = rung.Effort.ToString().ToLowerInvariant();
        var model = rung.ModelId;
        if (floor is not null && !DialMeetsFloor(cli, model, level, floor))
        {
            var vendor = cli == CliTypes.Claude ? floor.VendorOverrides.GetValueOrDefault("anthropic") : null;
            model = vendor?.Model ?? floor.Model;
            level = vendor?.ThinkingLevel ?? floor.ThinkingLevel;
        }
        var version = typeof(EffortDial).Assembly.GetName().Version!.ToString(3);
        var evidence = new DialSelection(version, workClass, position, rung.Id);
        return new ModelRoutingRecommendation
        {
            Dial = evidence,
            PolicyVersion = Policy.Version,
            PolicyWikiPath = Policy.WikiPath,
            TaskType = type,
            Tier = rung.Id,
            Model = model,
            ThinkingLevel = level,
            EconomyMode = economyMode,
            CorrectnessFloorTier = floor?.Id,
            Reason = evidence.Explain(cli, model, level),
        };
    }

    private static readonly Regex DocumentationScope = new(
        @"\b(?:docs?|documentation|config(?:uration)?)\s*[- ]only\b|\bonly (?:touch|edit|update|change) (?:the )?(?:docs?|documentation|config(?:uration)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    internal static IReadOnlyList<string> DialConditions(TaskInfo card, string prompt, string workClass, bool critical)
    {
        var conditions = new List<string>();
        if (critical) conditions.Add("correctness-critical");
        if (workClass != "research" && TaskTypes.Normalize(card.TaskType) == TaskTypes.Chore
            && !DocumentationOnly(card, prompt))
            conditions.Add("code-change");
        return conditions;
    }

    private static bool DocumentationOnly(TaskInfo card, string prompt)
        => IsDocumentation(card.TaskType)
            || card.Tags.Any(tag => IsDocumentation(tag) || tag is "config-only" or "configuration-only")
            || DocumentationScope.IsMatch(card.Title) || DocumentationScope.IsMatch(prompt);

    private static bool IsDocumentation(string value)
        => value?.Trim().ToLowerInvariant() is "docs" or "documentation" or "docs-only" or "documentation-only";

    public ModelRoutingRecommendation Recommend(
        string? taskType,
        CliModelCatalog catalogue,
        bool economyMode,
        string? title = null,
        string? prompt = null,
        TaskComplexity estimatedSize = TaskComplexity.Small)
    {
        var normalizedType = TaskTypes.Normalize(taskType);
        var typeDefault = Policy.TaskTypeDefaults[normalizedType];
        var requested = Tier(typeDefault.Tier);
        var largeCard = estimatedSize == TaskComplexity.Large
            && !string.IsNullOrWhiteSpace(typeDefault.LargeCardTier);
        if (largeCard) requested = Stronger(requested, Tier(typeDefault.LargeCardTier!));
        var score = typeDefault.Score;
        var correctnessFloor = string.IsNullOrWhiteSpace(typeDefault.HardFloorTier)
            ? null
            : Tier(typeDefault.HardFloorTier);
        var economyFloor = string.IsNullOrWhiteSpace(typeDefault.EconomyFloorTier)
            ? null
            : Tier(typeDefault.EconomyFloorTier);
        var text = $"{title}\n{prompt}";

        if (CriticalFloorSignal.IsMatch(text))
        {
            requested = Tier("sol-high");
            correctnessFloor = requested;
            score = Math.Max(score, 70);
        }
        else
        {
            var subsystemCount = RuntimeSubsystemSignal.Matches(text)
                .Select(match => match.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            if (SolFloorSignal.IsMatch(text) || subsystemCount >= 3)
            {
                requested = Stronger(requested, Tier("sol-medium"));
                correctnessFloor = Stronger(correctnessFloor, Tier("sol-medium"));
                score = Math.Max(score, 51);
            }
        }

        var selectedTier = requested;
        var downgraded = false;
        if (economyMode && Policy.EconomyMode.DowngradeSteps > 0)
        {
            var candidateRank = Math.Max(0, requested.Rank - Policy.EconomyMode.DowngradeSteps);
            var candidate = Policy.Tiers
                .Where(tier => tier.Rank <= candidateRank && !IsPinOnly(tier.Id))
                .OrderByDescending(tier => tier.Rank)
                .First();
            var floorRank = Math.Max(correctnessFloor?.Rank ?? 0, economyFloor?.Rank ?? 0);
            if (candidate.Rank >= floorRank && candidate.Rank < requested.Rank)
            {
                selectedTier = candidate;
                downgraded = true;
            }
        }

        var (model, thinkingLevel) = ResolveCatalogueRoute(selectedTier, catalogue);
        if (IsPinOnly(selectedTier.Id))
            throw new InvalidOperationException($"Routing policy selected pin-only tier '{selectedTier.Id}' automatically.");
        var floorReason = correctnessFloor == null
            ? ""
            : $"; correctness floor {correctnessFloor.Id}";
        var economyReason = economyMode
            ? downgraded
                ? $"; economy mode lowered {requested.Id} to {selectedTier.Id}"
                : "; economy mode retained the policy floor"
            : "";
        return new ModelRoutingRecommendation
        {
            PolicyVersion = Policy.Version,
            PolicyWikiPath = Policy.WikiPath,
            TaskType = normalizedType,
            Tier = selectedTier.Id,
            Model = model,
            ThinkingLevel = thinkingLevel,
            Score = score,
            EconomyMode = economyMode,
            EconomyDowngraded = downgraded,
            CorrectnessFloorTier = correctnessFloor?.Id,
            EstimatedSavingsPercent = selectedTier.EstimatedSavingsPercent,
            Reason = $"Policy {Policy.Version}: {normalizedType}{(largeCard ? " (large card)" : "")} defaults to {requested.Id}{floorReason}{economyReason}; selected {model} at {thinkingLevel ?? "model default"}",
        };
    }

    /// <summary>Value of the card field <c>estimatedSize</c> the intake writes for a large card.</summary>
    public const string LargeEstimate = "large";
    /// <summary>Value of the card field <c>estimatedSize</c> the intake writes for any other card.</summary>
    public const string SmallEstimate = "small";

    /// <summary>
    /// The intake's size estimate as persisted on the saved card
    /// (<see cref="TaskInfo.EstimatedSize"/>). Run qualification reads this field.
    /// </summary>
    public static TaskComplexity EstimatedSize(TaskInfo task)
        => string.Equals(task.EstimatedSize?.Trim(), LargeEstimate, StringComparison.OrdinalIgnoreCase)
            ? TaskComplexity.Large
            : TaskComplexity.Small;

    /// <summary>
    /// The intake's estimate from the card's accepted (saved) tags: a card
    /// carrying the policy's large-card tag is estimated large.
    /// </summary>
    public string EstimateSizeFromSavedTags(IEnumerable<string>? savedTags)
        => !string.IsNullOrWhiteSpace(Policy.LargeCardTag)
            && savedTags?.Any(tag => string.Equals(tag?.Trim(), Policy.LargeCardTag, StringComparison.OrdinalIgnoreCase)) == true
            ? LargeEstimate
            : SmallEstimate;

    /// <summary>Whether a tier is reachable only through an explicit owner pin.</summary>
    public bool IsPinOnly(string? tierId)
        => Policy.PinOnlyTiers.Any(id => string.Equals(id, tierId, StringComparison.OrdinalIgnoreCase));

    /// <summary>The explicitly declared same-provider sibling for a request refusal.</summary>
    public ProviderRejectionModelFallback? ProviderRejectionFallback(
        string? cliType,
        string? model)
        => ModelSelectionPlanner.RejectionSibling(
            Policy.ProviderRejectionFallbacks,
            candidate => (candidate.CliType, candidate.FromModel),
            cliType,
            model,
            ModelMetadataRegistry.NormalizeId,
            value => CliTypes.Normalize(value));

    /// <summary>
    /// The declared Claude sibling that an older Claude Code release already
    /// offers (Opus 5.6 to Opus 5.5), or null. A host below the requested
    /// model's CLI floor runs a non-hard route on it.
    /// </summary>
    public string? OlderReleaseSibling(string? cliType, string? model)
        => CliTypes.Normalize(cliType) == CliTypes.Claude
            && ProviderRejectionFallback(cliType, model) is { } sibling
            && ClaudeCliRelease.IsOlderReleaseSibling(model, sibling.ToModel)
                ? sibling.ToModel : null;

    /// <summary>
    /// Computes only the hard correctness floor. It deliberately ignores live
    /// model availability and economy state, so a recovery decision cannot
    /// weaken because a catalogue probe failed after the original run.
    /// </summary>
    public ModelRoutingTier? CorrectnessFloor(
        string? taskType,
        string? title,
        string? prompt)
    {
        var normalizedType = TaskTypes.Normalize(taskType);
        var typeDefault = Policy.TaskTypeDefaults[normalizedType];
        var floor = string.IsNullOrWhiteSpace(typeDefault.HardFloorTier)
            ? null
            : Tier(typeDefault.HardFloorTier);
        var text = $"{title}\n{prompt}";
        if (CriticalFloorSignal.IsMatch(text)) return Tier("sol-high");

        var subsystemCount = RuntimeSubsystemSignal.Matches(text)
            .Select(match => match.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        return SolFloorSignal.IsMatch(text) || subsystemCount >= 3
            ? Stronger(floor, Tier("sol-medium"))
            : floor;
    }

    /// <summary>
    /// Whether a concrete sibling route clears the named policy floor. Older
    /// generations of the same Claude family inherit the current generation's
    /// tier, and the GPT-5.6 Sol/Luna siblings inherit their GPT-6 tier
    /// (AGT-2903), so a pre-GPT-6 pin or a provider-rejection sibling keeps
    /// clearing the floor it cleared before the re-base; this is a provider
    /// sibling substitution, not an economy downgrade.
    /// </summary>
    public bool RouteMeetsFloor(string model, string? thinkingLevel, ModelRoutingTier? floor)
        => ModelSelectionPlanner.RouteMeetsFloor(
            Policy.Tiers, model, thinkingLevel, floor, ModelMetadataRegistry.NormalizeId);

    internal bool EffortMeetsFloor(string cli, ModelRoutingRecommendation pick, string? thinkingLevel)
        => pick.CorrectnessFloorTier is not { } tier || DialMeetsFloor(cli, pick.Model, thinkingLevel, Tier(tier));

    /// <summary>
    /// Whether a dial pick clears the card's correctness floor. The ladder
    /// only lists the exact model+thinking combinations its own tiers use by
    /// default, so a Claude family upgrade the dial picked on its own (e.g.
    /// Opus at a thinking level the ladder never pairs with Opus) is not a
    /// registered route even though Opus already outranks a Sonnet floor at
    /// any thinking level. For Claude, compare model family first and only
    /// fall back to the ladder lookup when the family itself is unknown; for
    /// every other provider the ladder lookup still applies unchanged
    /// (AGT-5661).
    /// </summary>
    private bool DialMeetsFloor(string cli, string model, string? thinkingLevel, ModelRoutingTier floor)
    {
        if (cli != CliTypes.Claude)
            return RouteMeetsFloor(model, thinkingLevel, floor);
        var floorRoute = floor.VendorOverrides.GetValueOrDefault("anthropic");
        var floorModel = floorRoute?.Model ?? floor.Model;
        var floorLevel = floorRoute?.ThinkingLevel ?? floor.ThinkingLevel;
        var modelFamily = ClaudeFamilyRank(ModelSelectionPlanner.NormalizeModelForFloor(model));
        var floorFamily = ClaudeFamilyRank(ModelSelectionPlanner.NormalizeModelForFloor(floorModel));
        if (modelFamily is null || floorFamily is null)
            return RouteMeetsFloor(model, thinkingLevel, floor);
        return modelFamily != floorFamily
            ? modelFamily > floorFamily
            : ClaudeThinkingAtLeast(thinkingLevel, floorLevel);
    }

    private static int? ClaudeFamilyRank(string model) => model switch
    {
        ModelIds.ClaudeHaiku55 => 0,
        ModelIds.ClaudeSonnet56 => 1,
        ModelIds.ClaudeOpus56 => 2,
        _ => null,
    };

    private static readonly string[] ClaudeThinkingOrder = ["low", "medium", "high", "xhigh", "max"];

    private static bool ClaudeThinkingAtLeast(string? actual, string? required)
    {
        var actualRank = Array.FindIndex(ClaudeThinkingOrder, v => string.Equals(v, actual, StringComparison.OrdinalIgnoreCase));
        var requiredRank = Array.FindIndex(ClaudeThinkingOrder, v => string.Equals(v, required, StringComparison.OrdinalIgnoreCase));
        return actualRank >= 0 && requiredRank >= 0 && actualRank >= requiredRank;
    }

    private static ModelRoutingTier Stronger(ModelRoutingTier? left, ModelRoutingTier right)
        => left == null || right.Rank > left.Rank ? right : left;

    private ModelRoutingTier Tier(string id)
        => Policy.Tiers.First(tier => string.Equals(tier.Id, id, StringComparison.OrdinalIgnoreCase));

    private (string Model, string? ThinkingLevel) ResolveCatalogueRoute(
        ModelRoutingTier tier,
        CliModelCatalog catalogue)
    {
        // Qualification chooses a policy route. The claiming host checks availability.
        if (catalogue.Models.Any(model => model.Vendor == "openai")
            && CodexRoutingPolicy.IsGpt62(tier.Model))
            return (tier.Model, CodexRoutingPolicy.ResolveThinkingLevel(tier.ThinkingLevel));

        var available = catalogue.Models
            .Where(model => model.Available && !model.Deprecated)
            .ToList();
        if (available.Count == 0)
            throw new InvalidOperationException("The CLI reported no available models.");

        var vendor = available.Select(model => model.Vendor).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        var overrideRoute = vendor != null && tier.VendorOverrides.TryGetValue(vendor, out var vendorOverride)
            ? vendorOverride
            : null;
        var targetModelId = overrideRoute?.Model ?? tier.Model;
        var targetThinkingLevel = overrideRoute?.ThinkingLevel ?? tier.ThinkingLevel;

        var selected = FindWithDeclaredSiblings(available, targetModelId);
        if (selected == null && overrideRoute == null)
        {
            // Unknown/future CLI vendor with no exact model or vendor
            // override: fall back to a positional pick from the ranked
            // catalogue as a last resort.
            var index = tier.Rank switch
            {
                >= 2 => 0,
                1 => Math.Min(available.Count - 1, available.Count / 2),
                _ => available.Count - 1,
            };
            selected = available[index];
        }
        selected ??= available[0];

        var levels = selected.ThinkingLevels ?? [];
        var thinking = levels.FirstOrDefault(level =>
            string.Equals(level, targetThinkingLevel, StringComparison.OrdinalIgnoreCase))
            ?? selected.DefaultThinkingLevel
            ?? levels.FirstOrDefault()
            ?? targetThinkingLevel;
        return (selected.Id, thinking);
    }

    /// <summary>
    /// Finds the tier model in the live catalogue, or else its declared
    /// provider-rejection sibling chain. A CLI that
    /// does not offer a GPT-6 tier model yet keeps the same-family route
    /// instead of reaching the positional fallback.
    /// </summary>
    private CliModelInfo? FindWithDeclaredSiblings(IReadOnlyList<CliModelInfo> available, string modelId)
    {
        foreach (var candidate in ModelSelectionPlanner.SiblingChain(
                     Policy.ProviderRejectionFallbacks, fallback => (fallback.FromModel, fallback.ToModel), modelId))
        {
            var match = available.FirstOrDefault(model =>
                string.Equals(model.Id, candidate, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
        }
        return null;
    }

    private static ModelRoutingPolicyDocument ReadEmbeddedPolicy()
    {
        var assembly = typeof(ModelRoutingPolicyRegistry).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .SingleOrDefault(name => name.EndsWith(ResourceSuffix, StringComparison.Ordinal));
        if (resource == null)
            throw new InvalidOperationException($"Embedded routing policy '{ResourceSuffix}' was not found.");
        using var stream = assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Embedded routing policy '{resource}' could not be opened.");
        return JsonSerializer.Deserialize<ModelRoutingPolicyDocument>(
                   stream,
                   new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? throw new InvalidOperationException("The embedded routing policy is empty.");
    }

    private static void Validate(ModelRoutingPolicyDocument policy)
    {
        if (string.IsNullOrWhiteSpace(policy.Version))
            throw new InvalidOperationException("Routing policy version is required.");
        if (string.IsNullOrWhiteSpace(policy.WikiPath))
            throw new InvalidOperationException("Routing policy wikiPath is required.");
        if (policy.Tiers.Count == 0 || policy.Tiers.Select(tier => tier.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != policy.Tiers.Count)
            throw new InvalidOperationException("Routing policy tiers must be non-empty and uniquely named.");
        foreach (var pinOnly in policy.PinOnlyTiers)
        {
            if (!policy.Tiers.Any(tier => string.Equals(tier.Id, pinOnly, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Routing policy pin-only tier '{pinOnly}' is unknown.");
        }
        bool PinOnly(string? id) => !string.IsNullOrWhiteSpace(id)
            && policy.PinOnlyTiers.Any(item => string.Equals(item, id, StringComparison.OrdinalIgnoreCase));
        // Automatic routes ("sol-high" for critical cards, "sol-medium" for cross-subsystem ones) must stay automatic.
        foreach (var automatic in new[] { "sol-high", "sol-medium" })
        {
            if (PinOnly(automatic))
                throw new InvalidOperationException($"Routing policy tier '{automatic}' is an automatic route and cannot be pin-only.");
        }
        foreach (var taskType in TaskTypes.All)
        {
            if (!policy.TaskTypeDefaults.TryGetValue(taskType, out var route))
                throw new InvalidOperationException($"Routing policy has no default for task type '{taskType}'.");
            if (!policy.Tiers.Any(tier => string.Equals(tier.Id, route.Tier, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Routing policy task type '{taskType}' references unknown tier '{route.Tier}'.");
            if (!string.IsNullOrWhiteSpace(route.HardFloorTier)
                && !policy.Tiers.Any(tier => string.Equals(tier.Id, route.HardFloorTier, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Routing policy task type '{taskType}' references unknown floor '{route.HardFloorTier}'.");
            if (!string.IsNullOrWhiteSpace(route.EconomyFloorTier)
                && !policy.Tiers.Any(tier => string.Equals(tier.Id, route.EconomyFloorTier, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Routing policy task type '{taskType}' references unknown economy floor '{route.EconomyFloorTier}'.");
            if (!string.IsNullOrWhiteSpace(route.LargeCardTier)
                && !policy.Tiers.Any(tier => string.Equals(tier.Id, route.LargeCardTier, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Routing policy task type '{taskType}' references unknown large-card tier '{route.LargeCardTier}'.");
            foreach (var automatic in new[] { route.Tier, route.HardFloorTier, route.EconomyFloorTier, route.LargeCardTier })
            {
                if (PinOnly(automatic))
                    throw new InvalidOperationException($"Routing policy task type '{taskType}' selects pin-only tier '{automatic}' automatically.");
            }
        }
        foreach (var tier in policy.Tiers)
        {
            foreach (var (vendor, route) in tier.VendorOverrides)
            {
                if (string.IsNullOrWhiteSpace(route.Model))
                    throw new InvalidOperationException($"Routing policy tier '{tier.Id}' has an empty vendor override model for '{vendor}'.");
            }
        }
        foreach (var fallback in policy.ProviderRejectionFallbacks)
        {
            if (!CliTypes.IsValid(fallback.CliType)
                || string.IsNullOrWhiteSpace(fallback.FromModel)
                || string.IsNullOrWhiteSpace(fallback.ToModel)
                || string.Equals(fallback.FromModel, fallback.ToModel, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Provider-rejection fallbacks require a valid CLI and distinct source and sibling models.");
        }
    }
}

public interface IModelRoutingModeProvider
{
    bool EconomyMode { get; }
}
