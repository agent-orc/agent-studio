using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AgentStudio.Operator;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Projects;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Cli;

/// <summary>A consumer either follows catalogue equivalence or names ordered routes.</summary>
public sealed record ConsumerPolicyRoute(string Cli, string? Model = null, string? Thinking = null)
{
    public SelectionRoute ToSelectionRoute() => new(Cli, Model, Thinking);
}

[JsonConverter(typeof(ConsumerFallbacksConverter))]
public sealed record ConsumerFallbacks(string? Mode, IReadOnlyList<ConsumerPolicyRoute> Routes)
{
    public static ConsumerFallbacks Catalogue { get; } = new("catalogue", []);
}

public sealed class ConsumerFallbacksConverter : JsonConverter<ConsumerFallbacks>
{
    public override ConsumerFallbacks Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var mode = reader.GetString();
            if (mode != "catalogue") throw new JsonException("fallbacks must be catalogue or a route array.");
            return ConsumerFallbacks.Catalogue;
        }
        if (reader.TokenType == JsonTokenType.StartArray)
            return new ConsumerFallbacks(null, JsonSerializer.Deserialize<List<ConsumerPolicyRoute>>(ref reader, options) ?? []);
        throw new JsonException("fallbacks must be catalogue or a route array.");
    }

    public override void Write(Utf8JsonWriter writer, ConsumerFallbacks value, JsonSerializerOptions options)
    {
        if (value.Mode == "catalogue") writer.WriteStringValue("catalogue");
        else JsonSerializer.Serialize(writer, value.Routes, options);
    }
}

public sealed record ConsumerModelPolicy(
    ConsumerPolicyRoute? Primary = null,
    string? Route = null,
    ConsumerFallbacks? Fallbacks = null,
    bool SameClassOnly = false,
    bool StickyWithinCard = false,
    double? CostGuardFactor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Category = null);

public sealed record ModelSelectionHysteresis(int ReturnBelowCapPoints = 10, int MinDwellMinutes = 30);
public sealed record ModelSelectionMigration(int InheritedSteps, int ExplicitSteps, int Projects, bool Applied);

public sealed record WindowPaceSetting(string CliType, string WindowLabel, QuotaPace Pace)
{
    public bool Matches(string cli, string window) =>
        string.Equals(CliType, cli, StringComparison.OrdinalIgnoreCase)
        && string.Equals(WindowLabel, window, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A subscription cap scoped to one provider window. ResetAt names the approved window; a
/// later window with the same label does not inherit the cap. Entries without ResetAt keep the
/// label-wide meaning they were written with.</summary>
public sealed record SubscriptionWindowCap(string Provider, string SubscriptionKey, string Window, int Percent,
    DateTimeOffset? ResetAt = null)
{
    internal bool Matches(string provider, string? subscription, string window) =>
        SubscriptionKey == subscription && string.Equals(Provider, provider, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Window, window, StringComparison.OrdinalIgnoreCase);

    internal bool AppliesTo(string provider, string? subscription, string window, DateTimeOffset? resetAt) =>
        Matches(provider, subscription, window) && (ResetAt is null || ResetAt == resetAt);
}

/// <summary>The workspace setting <c>quotaDistribution.mode</c> (AGT-5246); see <see cref="QuotaDistributionModes"/>.</summary>
public sealed record QuotaDistributionSetting(string Mode = QuotaDistributionModes.Off)
{
    /// <summary>The effective mode; a missing or unknown stored value reads as <c>off</c>.</summary>
    public static string Of(ModelSelectionPolicy policy) =>
        policy.QuotaDistribution?.Mode is { } mode && QuotaDistributionModes.IsValid(mode) ? mode : QuotaDistributionModes.Off;
}

public sealed record ModelSelectionPolicy
{
    public int Version { get; init; } = 1;
    public long Revision { get; init; }
    internal IReadOnlyList<QuotaChangeRecord> QuotaChanges { get; set; } = [];
    public IReadOnlyList<SubscriptionWindowCap> SubscriptionCaps { get; init; } = [];

    public int CapFor(string provider, string window, string? subscription = null, DateTimeOffset? resetAt = null) =>
        ConfiguredCap(provider, window, subscription, resetAt)
        ?? (subscription is null ? null : ConfiguredCap(provider, window, null))
        ?? QuotaCapDefaults.CapPct;

    internal int? ConfiguredCap(string provider, string window, string? subscription, DateTimeOffset? resetAt = null) =>
        subscription is not null
            ? SubscriptionCaps.FirstOrDefault(cap => cap.AppliesTo(provider, subscription, window, resetAt))?.Percent
            : Caps.TryGetValue(provider, out var windows) && windows.TryGetValue(window, out var cap) ? cap : null;

    public Dictionary<string, ConsumerModelPolicy> Consumers { get; init; } = Defaults();
    public Dictionary<string, Dictionary<string, int>> Caps { get; init; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = new(StringComparer.OrdinalIgnoreCase) { ["weekly"] = 95, ["5h"] = 95 },
        ["codex"] = new(StringComparer.OrdinalIgnoreCase) { ["weekly"] = 95 },
    };
    public IReadOnlyList<WindowPaceSetting> WindowPaces { get; init; } = [];
    public QuotaPace PaceFor(string cli, string window) =>
        WindowPaces.FirstOrDefault(entry => entry.Matches(cli, window))?.Pace ?? QuotaPace.Steady;
    public double CostGuardFactor { get; init; } = 2.0;
    public int ShortStepReservePoints { get; init; } = 10;
    public ModelSelectionHysteresis Hysteresis { get; init; } = new();
    public Dictionary<string, SelectionRoute> ModelFallbacks { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    // Compatibility projection for the old model-routes endpoint. The old file
    // is read once and never written again.
    public Dictionary<string, CliModelRouteProfile> LegacyProfiles { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public ModelSelectionMigration Migration { get; init; } = new(0, 0, 0, false);
    /// <summary>AGT-4746: prefer one provider for new and waiting coding cards; null when none is set.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProviderPreference? ProviderPreference { get; init; }
    /// <summary>
    /// AGT-5246: whether quota distribution rounds only record (<c>shadow</c>) or also apply (<c>rules</c>,
    /// <c>team</c>). A policy written before it has no entry and reads as <c>off</c>.
    /// </summary>
    public QuotaDistributionSetting QuotaDistribution { get; init; } = new();
    /// <summary>
    /// AGT-5482: the shared limit of heavy Claude attempts over all hosts. A policy written
    /// before it has no entry and reads as <see cref="ClaudeParallelSetting.Default"/>.
    /// </summary>
    public ClaudeParallelSetting ClaudeParallel { get; init; } = new();

    /// <summary>
    /// AGT-5789: how many heavy Codex runs may share one sign-in, for all hosts and for named
    /// hosts. A policy written before it has no entry and reads as no Studio choice everywhere.
    /// </summary>
    public CodexRunsPerSignInSetting CodexRunsPerSignIn { get; init; } = new();

    internal const string TokenEconomyRoute = "token-economy";
    internal static ConsumerModelPolicy DefaultOneShot { get; } =
        new(Route: TokenEconomyRoute, Fallbacks: ConsumerFallbacks.Catalogue);

    // A pending receipt survives a crash between the policy rename and the ledger append.
    internal string? OneShotMigration { get; set; }

    internal static ConsumerModelPolicy DefaultTeamMember { get; } = new(Category: TeamMemberModelCategory.Default);

    private static Dictionary<string, ConsumerModelPolicy> Defaults()
    {
        var review = new ConsumerModelPolicy(
            new ConsumerPolicyRoute(CliTypes.Codex, CodexRoutingPolicy.StandardModel, CodexRoutingPolicy.StandardThinkingLevel),
            Fallbacks: ConsumerFallbacks.Catalogue,
            SameClassOnly: true, StickyWithinCard: true);
        return new(StringComparer.OrdinalIgnoreCase)
        {
            ["coding"] = new(Route: "qualification", Fallbacks: ConsumerFallbacks.Catalogue),
            ["review-aspect"] = review,
            ["review-deep"] = review,
            ["review-grade"] = review,
            ["concept-fit"] = review,
            ["chat"] = new(new ConsumerPolicyRoute(CliTypes.Codex), Fallbacks: ConsumerFallbacks.Catalogue),
            ["one-shot"] = DefaultOneShot,
            ["merge-resolver"] = new(new ConsumerPolicyRoute(CliTypes.Claude, ModelIds.ClaudeOpus56, "medium"), Fallbacks: ConsumerFallbacks.Catalogue),
            ["card-creation"] = new(Route: "qualification", Fallbacks: ConsumerFallbacks.Catalogue),
            [SelectionConsumers.TeamMember] = DefaultTeamMember,
        };
    }
}

/// <summary>One workspace policy, with a one-time migration of legacy routes and step pins.</summary>
public sealed class ModelSelectionPolicyStore(
    IConfiguration config, ProjectSettingsService projects, IModelSelectionLedger ledger,
    IAtomicJsonFileWriter? writer = null, ControlPlaneAuditLog? audit = null) : IQuotaChangePolicyStore
{
    private readonly LocalStateRoot.Location _localState = LocalStateRoot.Current;
    private readonly object _lock = new();
    private ModelSelectionPolicy? _cached;
    private readonly IAtomicJsonFileWriter _writer = writer ?? new AtomicJsonFileWriter();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers = { TeamMemberDataNames.UseStorageProperties, IncludeStorageFields },
        },
    };

    // Request details belong to the Owner-only quota route, not policy readers.
    private static void IncludeStorageFields(JsonTypeInfo type)
    {
        if (type.Type != typeof(ModelSelectionPolicy)) return;
        var property = type.CreateJsonPropertyInfo(typeof(IReadOnlyList<QuotaChangeRecord>), "quotaChanges");
        property.Get = value => ((ModelSelectionPolicy)value).QuotaChanges;
        property.Set = (value, requests) => ((ModelSelectionPolicy)value).QuotaChanges =
            (IReadOnlyList<QuotaChangeRecord>)requests!;
        type.Properties.Add(property);

        var receipt = type.CreateJsonPropertyInfo(typeof(string), "oneShotMigration");
        receipt.Get = value => ((ModelSelectionPolicy)value).OneShotMigration;
        receipt.Set = (value, id) => ((ModelSelectionPolicy)value).OneShotMigration = (string?)id;
        type.Properties.Add(receipt);
    }

    T IQuotaChangePolicyStore.Transact<T>(Func<ModelSelectionPolicy, (ModelSelectionPolicy? Update, T Result)> change)
    {
        lock (_lock)
        {
            var (update, result) = change(Get());
            if (update is not null) Save(update);
            return result;
        }
    }

    public ModelSelectionPolicy Get()
    {
        lock (_lock)
        {
            if (_cached is not null) return _cached;
            var path = Path.Combine(Root(), "model-selection-policy.json");
            if (File.Exists(path))
            {
                AtomicJsonFileWriter.FlushDirectory(path);
                var stored = JsonSerializer.Deserialize<ModelSelectionPolicy>(File.ReadAllText(path), Json)
                    ?? throw new InvalidDataException($"Invalid model selection policy: {path}");
                var consumers = new Dictionary<string, ConsumerModelPolicy>(stored.Consumers, StringComparer.OrdinalIgnoreCase);
                // Policies written before AGT-4986 keep the team member consumer under the earlier key.
                if (consumers.Remove(TeamMemberDataNames.LegacyKind, out var previous))
                    consumers.TryAdd(SelectionConsumers.TeamMember, previous);
                consumers.TryAdd("one-shot", ModelSelectionPolicy.DefaultOneShot);
                var policyWithComparers = stored with
                {
                    Consumers = consumers,
                    Caps = stored.Caps.ToDictionary(pair => pair.Key,
                        pair => new Dictionary<string, int>(pair.Value, StringComparer.OrdinalIgnoreCase),
                        StringComparer.OrdinalIgnoreCase),
                    ModelFallbacks = new(stored.ModelFallbacks, StringComparer.OrdinalIgnoreCase),
                    LegacyProfiles = new(stored.LegacyProfiles, StringComparer.OrdinalIgnoreCase),
                    CodexRunsPerSignIn = stored.CodexRunsPerSignIn with
                    {
                        HostOverrides = new(stored.CodexRunsPerSignIn.HostOverrides, StringComparer.OrdinalIgnoreCase),
                    },
                };
                var seedTeamMember = consumers.GetValueOrDefault(SelectionConsumers.TeamMember) is not { Category: not null } teamMember
                    || teamMember.Primary is not null || teamMember.Fallbacks is not null || teamMember.Route is not null;
                if (seedTeamMember)
                    consumers[SelectionConsumers.TeamMember] = ModelSelectionPolicy.DefaultTeamMember;
                return MigrateOneShot(policyWithComparers, seedTeamMember);
            }

            var policy = new ModelSelectionPolicy();
            var legacyPath = Path.Combine(Root(), "cli-model-routing.json");
            if (File.Exists(legacyPath))
            {
                var profiles = JsonSerializer.Deserialize<List<CliModelRouteProfile>>(File.ReadAllText(legacyPath), Json) ?? [];
                policy = policy with { LegacyProfiles = profiles.Where(p => !string.IsNullOrWhiteSpace(p.CliType))
                    .ToDictionary(p => p.CliType, StringComparer.OrdinalIgnoreCase) };
            }
            var capsPath = Path.Combine(Root(), "cli-quota-caps.json");
            if (File.Exists(capsPath))
            {
                var oldCaps = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, int>>>(
                    File.ReadAllText(capsPath), Json);
                if (oldCaps is not null) policy = policy with { Caps = oldCaps };
            }
            var migration = projects.MigrateModelSelectionSteps(policy.LegacyProfiles);
            policy = policy with { Migration = migration };
            Save(policy);
            ledger.Record(new SelectionLedgerEntry(Guid.CreateVersion7().ToString("N"), DateTime.UtcNow,
                "policy-migrated", "workspace", null, null, null, null, null, null, null,
                "policy-migration", new SelectionRoute("", null, null), new SelectionRoute("", null, null),
                "consumer-default", $"Migrated {migration.InheritedSteps} inherited and {migration.ExplicitSteps} explicit step pins across {migration.Projects} projects.",
                null, null, null, null));
            return policy;
        }
    }

    private ModelSelectionPolicy MigrateOneShot(ModelSelectionPolicy policy, bool policyChanged)
    {
        if (policy.OneShotMigration is null && policy.Consumers.GetValueOrDefault("one-shot") is
            { Primary.Model: ModelIds.ClaudeHaiku45 } legacy)
        {
            policy.Consumers["one-shot"] = legacy with { Primary = null, Route = ModelSelectionPolicy.TokenEconomyRoute };
            policy = policy with { OneShotMigration = ModelSelectionLedger.NewId() };
            policyChanged = true;
        }
        if (policyChanged) policy = SavePolicyEdit(policy);
        if (policy.OneShotMigration is null or "done") return _cached = policy;

        // Both receipts use the stored id so a restart can retry a partial write.
        _cached = null;
        const string operation = "one-shot-policy-migrated";
        if (audit is not null && audit.ReadNewest(entry => entry.Operation == operation
            && entry.ParameterDigest == policy.OneShotMigration, 1).Count == 0)
            audit.Append(new(ControlPlaneAuditStreams.Operator, "system", operation, "applied", "consumers.one-shot",
                ParameterDigest: policy.OneShotMigration,
                Details: new { policy.Revision, previous = ModelIds.ClaudeHaiku45, route = ModelSelectionPolicy.TokenEconomyRoute }));
        ledger.Record(new SelectionLedgerEntry(policy.OneShotMigration, DateTime.UtcNow,
            "policy-migrated", "one-shot", null, null, null, null, null, null, null,
            "policy-migration", new SelectionRoute(CliTypes.Claude, ModelIds.ClaudeHaiku45, null),
            OneShotEffortDial.Primary, ModelSelectionPolicy.TokenEconomyRoute,
            $"Migrated the one-shot primary from {ModelIds.ClaudeHaiku45} to token-economy at revision {policy.Revision}.",
            null, null, null, null) { EffortDial = OneShotEffortDial.Evidence(OneShotEffortDial.Primary) });
        return Save(policy with { OneShotMigration = "done" });
    }

    internal static string? ValidateConsumer(string consumer, ConsumerModelPolicy setting)
    {
        if (setting.CostGuardFactor is <= 0)
            return "costGuardFactor must be positive.";
        if (setting.Primary is { } primary && !CliTypes.IsValid(primary.Cli))
            return "Primary route has an unknown CLI.";
        if (setting.Fallbacks?.Routes.Any(route => route is null || !CliTypes.IsValid(route.Cli)) == true)
            return "Fallback route has an unknown CLI.";
        if (consumer.Equals("one-shot", StringComparison.OrdinalIgnoreCase)
            && setting.Route is not (null or ModelSelectionPolicy.TokenEconomyRoute))
            return "Unknown one-shot route.";
        if (setting.Route == ModelSelectionPolicy.TokenEconomyRoute &&
            (!consumer.Equals("one-shot", StringComparison.OrdinalIgnoreCase) || setting.Primary is not null
                || setting.Fallbacks is { Mode: null }))
            return "The token-economy route requires one-shot without explicit routes.";
        if (!string.Equals(consumer, SelectionConsumers.TeamMember, StringComparison.OrdinalIgnoreCase))
            return setting.Category is null ? null : "Only the team member consumer uses a category.";
        if (!TeamMemberModelCategory.IsValid(setting.Category))
            return "Team member category must be a published Token Economy capability tier.";
        return setting.Primary is null && setting.Fallbacks is null && setting.Route is null
            ? null : "Team member settings take a category without an explicit route.";
    }

    public ModelSelectionPolicy SetConsumer(string consumer, ConsumerModelPolicy setting)
    {
        if (ValidateConsumer(consumer, setting) is { } error) throw new ArgumentException(error);
        lock (_lock)
        {
            var current = Get();
            if (!current.Consumers.ContainsKey(consumer)) throw new ArgumentException("Unknown consumer class.");
            var consumers = new Dictionary<string, ConsumerModelPolicy>(current.Consumers, StringComparer.OrdinalIgnoreCase)
            {
                [consumer] = setting,
            };
            return SavePolicyEdit(current with
            {
                Consumers = consumers,
                OneShotMigration = consumer.Equals("one-shot", StringComparison.OrdinalIgnoreCase)
                    ? "done" : current.OneShotMigration,
            });
        }
    }

    public ModelSelectionPolicy SetLegacyProfile(CliModelRouteProfile profile)
    {
        lock (_lock)
        {
            var current = Get();
            var profiles = new Dictionary<string, CliModelRouteProfile>(current.LegacyProfiles, StringComparer.OrdinalIgnoreCase)
            {
                [profile.CliType] = profile,
            };
            return SavePolicyEdit(current with { LegacyProfiles = profiles });
        }
    }

    public ModelSelectionPolicy SetCap(string cli, string window, int value)
    {
        lock (_lock) return SavePolicyEdit(WithCap(Get(), cli, window, null, value));
    }

    internal static ModelSelectionPolicy WithCap(ModelSelectionPolicy current,
        string cli, string window, string? subscription, int? value, DateTimeOffset? resetAt = null)
    {
        if (subscription is not null)
        {
            var entries = current.SubscriptionCaps.Where(cap => !cap.Matches(cli, subscription, window)).ToList();
            if (value is { } percent) entries.Add(new(cli, subscription, window, percent, resetAt));
            return current with { SubscriptionCaps = entries };
        }

        var caps = new Dictionary<string, Dictionary<string, int>>(current.Caps, StringComparer.OrdinalIgnoreCase);
        var windows = new Dictionary<string, int>(caps.GetValueOrDefault(cli) ?? new(), StringComparer.OrdinalIgnoreCase);
        if (value is { } configured) windows[window] = configured;
        else windows.Remove(window);
        if (windows.Count == 0) caps.Remove(cli);
        else caps[cli] = windows;
        return current with { Caps = caps };
    }

    public ModelSelectionPolicy SetPace(WindowPaceSetting setting)
    {
        lock (_lock) return SavePolicyEdit(WithPace(Get(), setting.CliType, setting.WindowLabel, setting.Pace));
    }

    internal static ModelSelectionPolicy WithPace(ModelSelectionPolicy current, string cli, string window, QuotaPace? pace)
    {
        var settings = current.WindowPaces.Where(entry => !entry.Matches(cli, window)).ToList();
        if (pace is not null) settings.Add(new(cli, window, pace));
        return current with { WindowPaces = settings };
    }

    public ModelSelectionPolicy SetReserve(int points)
    {
        if (points is < 0 or > 50) throw new ArgumentOutOfRangeException(nameof(points));
        lock (_lock) return SavePolicyEdit(Get() with { ShortStepReservePoints = points });
    }

    /// <summary>Sets the provider preference, or ends it with null (AGT-4746).</summary>
    public ModelSelectionPolicy SetProviderPreference(ProviderPreference? preference)
    {
        lock (_lock) return SavePolicyEdit(Get() with { ProviderPreference = preference });
    }

    /// <summary>Sets the quota distribution round mode (AGT-5246).</summary>
    public ModelSelectionPolicy SetQuotaDistributionMode(string mode)
    {
        if (!QuotaDistributionModes.IsValid(mode)) throw new ArgumentException("Unknown quota distribution mode.", nameof(mode));
        lock (_lock) return SavePolicyEdit(Get() with { QuotaDistribution = new(mode) });
    }

    /// <summary>
    /// Sets the shared limit of heavy Claude attempts; null means no shared limit (AGT-5482).
    /// <paramref name="audit"/> receives the previous value. A change without its audit record
    /// is taken back, and an unchanged value writes nothing.
    /// </summary>
    public void SetClaudeParallelLimit(int? limit, Action<int?> audit)
    {
        if (!ClaudeParallelSetting.IsValid(limit)) throw new ArgumentOutOfRangeException(nameof(limit));
        lock (_lock)
        {
            var previous = ClaudeParallelSetting.Of(Get());
            if (previous == limit) return;
            try
            {
                SavePolicyEdit(Get() with { ClaudeParallel = new(limit) });
                audit(previous);
            }
            catch
            {
                if (ClaudeParallelSetting.Of(Get()) != previous)
                    SavePolicyEdit(Get() with { ClaudeParallel = new(previous) });
                throw;
            }
        }
    }

    /// <summary>
    /// AGT-5789: sets the limit for all hosts and replaces the full set of named-host overrides in
    /// one step. Throws <see cref="CodexRunsPerSignInVersionConflictException"/> and changes nothing
    /// when <paramref name="expectedVersion"/> no longer matches the stored version. Writes nothing
    /// when every value is unchanged. <paramref name="audit"/> receives the previous setting; a
    /// change without its audit record is taken back.
    /// </summary>
    public void SetCodexRunsPerSignIn(long expectedVersion, int? limit, IReadOnlyDictionary<string, int> hostOverrides,
        Action<CodexRunsPerSignInSetting> audit)
    {
        if (!CodexRunsPerSignInSetting.IsValid(limit)) throw new ArgumentOutOfRangeException(nameof(limit));
        var normalizedOverrides = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (host, value) in hostOverrides)
        {
            if (!CodexRunsPerSignInSetting.IsValid(value)) throw new ArgumentOutOfRangeException(nameof(hostOverrides));
            normalizedOverrides[host] = value;
        }
        lock (_lock)
        {
            var current = Get();
            var previous = current.CodexRunsPerSignIn;
            if (previous.Version != expectedVersion) throw new CodexRunsPerSignInVersionConflictException(previous.Version);
            if (previous.Limit == limit && HostOverridesEqual(previous.HostOverrides, normalizedOverrides)) return;
            var updated = new CodexRunsPerSignInSetting(limit, previous.Version + 1) { HostOverrides = normalizedOverrides };
            try
            {
                SavePolicyEdit(current with { CodexRunsPerSignIn = updated });
                audit(previous);
            }
            catch
            {
                if (Get().CodexRunsPerSignIn.Version != previous.Version)
                    SavePolicyEdit(Get() with { CodexRunsPerSignIn = previous });
                throw;
            }
        }
    }

    private static bool HostOverridesEqual(Dictionary<string, int> left, Dictionary<string, int> right)
        => left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && value == pair.Value);

    private ModelSelectionPolicy SavePolicyEdit(ModelSelectionPolicy policy) =>
        Save(policy with { Revision = checked(policy.Revision + 1) });

    private string Root() => string.IsNullOrWhiteSpace(config["TaskRepository"])
        ? _localState.Combine("agent-taskboard") : config["TaskRepository"]!;

    private ModelSelectionPolicy Save(ModelSelectionPolicy policy)
    {
        try
        {
            _writer.WriteJson(Path.Combine(Root(), "model-selection-policy.json"), policy, Json);
            return _cached = policy;
        }
        catch (DirectoryDurabilityException)
        {
            // The rename may have completed. Re-read and flush before replaying a receipt.
            _cached = null;
            throw;
        }
    }
}
