using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Cli;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>
/// One versioned Agent role descriptor. Mirrors
/// <c>docs/app/schemas/team-member.schema.json</c>; <see cref="TeamMemberDescriptorValidator"/>
/// enforces the schema in code plus the rules a schema cannot state (focus
/// weights sum to 100, A2 and manager operations only for managers).
/// </summary>
public sealed record TeamMemberDescriptorV1(
    int SchemaVersion,
    string Id,
    string Revision,
    string Title,
    string Aspect,
    string Kind,
    string Charter,
    TeamMemberScopeV1 Scope,
    TeamMemberAttributesV1 Attributes,
    IReadOnlyList<string> Operations,
    TeamMemberModelV1 Model,
    TeamMemberCadenceV1 Cadence,
    IReadOnlyList<string> Triggers,
    TeamMemberBudgetV1 Budget,
    TeamMemberReportV1 Report,
    IReadOnlyList<string> Floors,
    bool? StartsActive = null,
    TeamMemberDispatchV1? Dispatch = null)
{
    [DisallowNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Places { get; init; }
    [DisallowNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxPerPlace { get; init; }

    [DisallowNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProjectPlacementScope { get; init; }

    [DisallowNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Alarms { get; init; }

    [DisallowNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RoleSkillDeclaration>? Skills { get; init; }

    public bool AllowsPlace(string kind) => Places?.Contains(kind, StringComparer.Ordinal) ?? kind == TeamMemberPlaces.Workspace;

    [DisallowNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RequiredCapabilities { get; init; }
    [DisallowNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, JsonElement>? Extensions { get; init; }
}

public static class TeamMemberPlaces
{
    public const string Installation = "installation";
    public const string Workspace = "workspace";
    public const string Project = "project";
}

public sealed record TeamMemberDispatchStrategyV1(string Id, string Revision);
public sealed record TeamMemberDispatchV1(TeamMemberDispatchStrategyV1 Strategy,
    IReadOnlyDictionary<string, string>? Parameters = null, string Mode = "shadow", string Forecast = "model-free");

public sealed record TeamMemberScopeV1(
    IReadOnlyList<string> Projects,
    IReadOnlyList<string> Areas,
    IReadOnlyList<string>? ExcludedPaths = null,
    IReadOnlyList<string>? Hosts = null);

public sealed record TeamMemberAttributesV1(
    string Autonomy,
    string RiskAppetite,
    int Thoroughness,
    int SignalThreshold,
    IReadOnlyDictionary<string, int>? Focus = null);

public sealed record TeamMemberModelV1(string Thinking, string? CapabilityClass = null);

public sealed record TeamMemberCadenceV1(
    string Report,
    string Window,
    IReadOnlyList<string>? Days = null,
    string? DueAtLocal = null,
    string? Investigation = null,
    string? Review = null,
    [property: DisallowNull] string? MinGap = null);

public sealed record TeamMemberBudgetV1(
    int TokensPerWeek,
    int SessionsPerWeek,
    int ProposalsPerWeek,
    int DraftCardsPerWeek,
    int MinutesPerSession,
    int? InvestigationsPerWeek = null);

public sealed record TeamMemberReportV1(
    string Template,
    int MaxItems,
    int? MaxWords = null,
    IReadOnlyList<string>? Sections = null);

public static class TeamMemberKinds
{
    public const string TeamMember = "team-member";
    public const string Presenter = "presenter";
    public const string Manager = "manager";
    public const string Dispatcher = "dispatcher";
}

public static class TeamMemberAutonomy
{
    public const string Observe = "A0";
    public const string Propose = "A1";
    public const string Decide = "A2";

    private static readonly string[] ObserveOperations = ["observe", "team-member.item.publish", "team-member.report.publish", OperatorOperationIds.GoalDraft];
    private static readonly string[] ProposeOperations =
    [
        "team-member.proposal.draft", "team-member.decision.request",
        OperatorOperationIds.DesignRuleChange, OperatorOperationIds.DesignReviewUi, OperatorOperationIds.CardPlan,
    ];

    /// <summary>Operations only a manager at A2 may hold (PT-D6).</summary>
    public static readonly IReadOnlyList<string> ManagerOperations =
    [
        "team-member.proposal.accept", "team-member.importance.adjust", "team-member.budget.rebalance", "team-member.pause", "card.requeue",
    ];

    public static readonly IReadOnlyList<string> AllOperations = [.. ObserveOperations, .. ProposeOperations, .. ManagerOperations];

    /// <summary>
    /// The named effect of the autonomy attribute: A0 publishes findings and
    /// reports, A1 adds drafts and role-specific decision operations, A2 adds the manager
    /// operations. The result keeps the descriptor's order.
    /// </summary>
    public static IReadOnlyList<string> Grantable(TeamMemberDescriptorV1 descriptor, string autonomy)
    {
        IReadOnlyList<string> allowed = autonomy switch
        {
            Decide => AllOperations,
            Propose => [.. ObserveOperations, .. ProposeOperations],
            _ => ObserveOperations,
        };
        if (descriptor.Id == CardStewardRole.Id && autonomy == Propose)
            return descriptor.Operations.Where(op => op == CardStewardRole.Object).ToArray();
        if (descriptor.Id == SteeringPolicy.Id && descriptor.Operations.Any(SteeringPolicy.Operations.Contains))
            return descriptor.Operations.Where(op => SteeringPolicy.Operations.Contains(op)
                && (autonomy == Propose || op is SteeringPolicy.Read or SteeringPolicy.Publish)).ToList();
        if (descriptor.Kind == TeamMemberKinds.Dispatcher)
            return descriptor.Operations.Where(op => op is "observe" or "dispatch.shadow.record").ToList();
        // AGT-5140: the Release manager starts deploy runs from A1 on; at A0 it only observes.
        if (descriptor.Id == ReleaseManagerRole.Id)
            return descriptor.Operations.Where(op => allowed.Contains(op)
                || (op == ReleaseManagerRole.StartDeploy || op == OperatorOperationIds.DeployRecord) && autonomy != Observe).ToList();
        // AGT-5247: the Quota steward applies a round's allowed moves from A1 on; the T2 escalation stays with the Owner.
        if (descriptor.Id == QuotaStewardRole.Id)
            return descriptor.Operations.Where(op => allowed.Contains(op)
                || op == QuotaStewardRole.Apply && autonomy != Observe).ToList();
        if (descriptor.Id == InstallationMeasurements.OperationsRole)
            return descriptor.Operations.Where(op => allowed.Contains(op) || op == OperatorOperationIds.ToolUseRead).ToList();
        return descriptor.Operations.Where(allowed.Contains).ToList();
    }
}

public static class TeamMemberDescriptorJson
{
    /// <summary>Strict reading: a missing required field or an unknown field fails like the schema.</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = TeamMemberDataNames.ApiResolver,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static TeamMemberDescriptorV1 Parse(string json)
        => JsonSerializer.Deserialize<TeamMemberDescriptorV1>(json, Options)
           ?? throw new JsonException("A team member descriptor is a JSON object.");
}

/// <summary>
/// The descriptor digest an activation records and occurrence receipts carry:
/// <c>sha256:</c> over the descriptor as compact JSON with object keys sorted
/// ordinally, so formatting and key order never change it but every value does.
/// </summary>
public static class TeamMemberDescriptorDigest
{
    // Activations and receipts carry digests computed over the earlier field names (AGT-4986).
    private static readonly JsonSerializerOptions DigestJson = new(TeamMemberDescriptorJson.Options)
    {
        TypeInfoResolver = TeamMemberDataNames.HashResolver,
    };

    public static string Compute(TeamMemberDescriptorV1 descriptor)
    {
        var node = JsonSerializer.SerializeToNode(descriptor, DigestJson)!;
        var canonical = Canonical(node)!.ToJsonString();
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static JsonNode? Canonical(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => KeyValuePair.Create(pair.Key, Canonical(pair.Value)))),
        JsonArray array => new JsonArray(array.Select(Canonical).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };
}

/// <summary>In-code validation mirroring team-member.schema.json, plus the rules a schema cannot express.</summary>
public static partial class TeamMemberDescriptorValidator
{
    public const int MaxCharterLength = 600;
    public const int MaxTokensPerWeek = 5_000_000;

    private static readonly string[] Aspects =
    [
        "security", "operations", "reliability", "quality", "design", "product", "cost", "documentation",
        "improvement", "presentation", "management", "delivery",
    ];
    private static readonly string[] Kinds = [TeamMemberKinds.TeamMember, TeamMemberKinds.Presenter, TeamMemberKinds.Manager, TeamMemberKinds.Dispatcher];
    private static readonly string[] Autonomies = [TeamMemberAutonomy.Observe, TeamMemberAutonomy.Propose, TeamMemberAutonomy.Decide];
    private static readonly string[] RiskAppetites = ["low", "medium", "high"];
    private static readonly string[] ThinkingLevels = ["low", "medium", "high", "xhigh"];

    [GeneratedRegex("^[0-9]{4}\\.(1[0-2]|[1-9])\\.[1-9][0-9]*$")] public static partial Regex RevisionPattern();
    [GeneratedRegex("^[a-z][a-z0-9-]*(\\.[a-z0-9-]+)+$")] private static partial Regex DottedName();
    [GeneratedRegex("^PT(?=[0-9HMS]*[1-9])(?:[0-9]{1,6}H)?(?:[0-9]{1,6}M)?(?:[0-9]{1,6}S)?(?![\\s\\S])")] private static partial Regex Gap();
    [GeneratedRegex("^P[1-9][0-9]?D$")] private static partial Regex Days();
    [GeneratedRegex("^P[1-9][0-9]?[DM]$")] private static partial Regex Period();
    [GeneratedRegex("^([01][0-9]|2[0-3]):[0-5][0-9]$")] private static partial Regex LocalTime();
    [GeneratedRegex("^[a-z][a-z0-9-]*-v[0-9]+$")] private static partial Regex Template();
    [GeneratedRegex("^[a-z][a-z0-9-]*(\\.[a-z0-9-]+)*([<>]=?[0-9]+[hdm%]?)?:(100|[1-9]?[0-9])$")] private static partial Regex Floor();

    public static IReadOnlyList<string> Validate(TeamMemberDescriptorV1 d) => Validate(d, fromPolicy: false);

    internal static IReadOnlyList<string> Validate(TeamMemberDescriptorV1 d, bool fromPolicy)
    {
        var errors = new List<string>();
        void Check(bool ok, string message) { if (!ok) errors.Add(message); }

        Check(RuntimeAssetContracts.TeamMember.FormatMajors.Contains(d.SchemaVersion), "schemaVersion must be 1.");
        if (d.RequiredCapabilities is { } requirements)
            for (var index = 0; index < requirements.Count; index++)
                if (RuntimeAssetContracts.TeamMember.UnsupportedRequirement(requirements[index]) is { } message)
                    errors.Add($"requiredCapabilities[{index}]: {message}");
        Check(d.Id is { Length: <= 64 } && TeamMemberSlug.Pattern().IsMatch(d.Id), "id must be a lowercase slug of at most 64 characters.");
        Check(d.Revision is not null && RevisionPattern().IsMatch(d.Revision), "revision must be year.month.sequence.");
        Check(d.Title is { Length: >= 1 and <= 80 }, "title must have 1 to 80 characters.");
        Check(Aspects.Contains(d.Aspect), "aspect is not a catalogued aspect.");
        Check(Kinds.Contains(d.Kind), "kind must be team member, presenter, manager or dispatcher.");
        Check(d.Kind != TeamMemberKinds.Manager || d.Aspect == "management", "a manager has aspect management.");
        Check(d.Kind != TeamMemberKinds.Presenter || d.Aspect == "presentation", "a presenter has aspect presentation.");
        Check(d.Charter is { Length: >= 1 and <= MaxCharterLength }, $"charter must have 1 to {MaxCharterLength} characters.");
        if (d.Places is { } places)
            Check(places.Count > 0 && places.Distinct(StringComparer.Ordinal).Count() == places.Count
                && places.All(place => place is TeamMemberPlaces.Installation or TeamMemberPlaces.Workspace or TeamMemberPlaces.Project),
                "places must be a non-empty list of distinct installation, workspace, or project values.");
        Check(d.MaxPerPlace is null or >= 1, "maxPerPlace must be a positive integer.");
        Check(d.ProjectPlacementScope is null || d.ProjectPlacementScope == "destination" && d.AllowsPlace(TeamMemberPlaces.Project),
            "projectPlacementScope must be destination and requires the project place.");
        RoleSkillValidator.Validate(d.Skills, errors, fromPolicy);
        ValidateScope(d.Scope, errors);
        ValidateAttributes(d.Kind, d.Attributes, errors);
        Check(d.Operations is { Count: > 0 } && d.Operations.Distinct().Count() == d.Operations.Count
              && d.Operations.All(op => TeamMemberAutonomy.AllOperations.Contains(op)
                  || (d.Id == CardStewardRole.Id && op == CardStewardRole.Object)
                  || (d.Id == SteeringPolicy.Id && SteeringPolicy.Operations.Contains(op))
                  || (d.Id == InstallationMeasurements.OperationsRole && op == OperatorOperationIds.ToolUseRead)
                  || (d.Id == ReleaseManagerRole.Id && (op == ReleaseManagerRole.StartDeploy || op == OperatorOperationIds.DeployRecord))
                  || (d.Id == QuotaStewardRole.Id && QuotaStewardRole.Operations.Contains(op))
                  || (d.Kind == TeamMemberKinds.Dispatcher && AgentStudio.Dispatch.DispatcherCapabilities.Operations.Contains(op))), "operations must be distinct catalogued team member operations.");
        Check(d.Id == ReleaseManagerRole.Id || d.Operations?.Any(ReleaseManagerRole.DeployStartOperations.Contains) != true,
            "only the Release manager starts deploy runs.");
        Check(d.Kind == TeamMemberKinds.Manager || d.Operations?.Any(TeamMemberAutonomy.ManagerOperations.Contains) != true,
            "only a manager holds manager operations.");
        Check(d.Model is not null && ThinkingLevels.Contains(d.Model.Thinking)
              && (d.Model.CapabilityClass is null || TeamMemberModelCategory.IsValid(d.Model.CapabilityClass)),
            "model needs a thinking level and may name a published Token Economy capability tier.");
        ValidateCadence(d.Cadence, errors);
        Check(d.Triggers is not null && d.Triggers.Distinct().Count() == d.Triggers.Count
              && d.Triggers.All(IsEventName), "triggers must be distinct dotted event names.");
        Check(d.Alarms is null || d.Alarms.Distinct().Count() == d.Alarms.Count
              && d.Alarms.All(IsEventName), "alarms must be distinct dotted event names.");
        ValidateBudget(d.Budget, errors);
        Check(d.Report is not null && Template().IsMatch(d.Report.Template) && d.Report.MaxItems is >= 1 and <= 20
              && d.Report.MaxWords is null or (>= 50 and <= 1200)
              && (d.Report.Sections is null || (d.Report.Sections.Distinct().Count() == d.Report.Sections.Count
                  && d.Report.Sections.All(TeamMemberSlug.Pattern().IsMatch))), "report needs a versioned template, 1 to 20 items and 50 to 1200 words.");
        Check(d.Floors is not null && d.Floors.Distinct().Count() == d.Floors.Count && d.Floors.All(Floor().IsMatch),
            "floors must be distinct '<fact>[<op><threshold>]:<0-100>' rules.");
        if (d.Kind == TeamMemberKinds.Dispatcher)
        {
            Check(d.Aspect == "delivery", "a dispatcher has aspect delivery.");
            Check(d.Dispatch is not null, "a dispatcher requires a dispatch block.");
        }
        else Check(d.Dispatch is null, "only a dispatcher has a dispatch block.");
        if (d.Dispatch is { } dispatch)
        {
            Check(dispatch.Mode is "shadow" or "live", "dispatch.mode must be shadow or live; live authority requires a lease.");
            Check(dispatch.Forecast is "model-free" or "model-assisted", "dispatch.forecast must be model-free or model-assisted.");
            if (dispatch.Strategy is null) errors.Add("dispatch.strategy is required.");
            else errors.AddRange(AgentStudio.OrchestrationDecisions.DispatchStrategies.Validate(
                new(dispatch.Strategy.Id, dispatch.Strategy.Revision, dispatch.Parameters)));
            Check(dispatch.Strategy?.Id == AgentStudio.OrchestrationDecisions.DispatchStrategies.PackageThenChain
                  || d.Operations?.Any(op => op.StartsWith("dispatch.recut.", StringComparison.Ordinal)) != true,
                "recut operations are for packaging team members only.");
        }
        return errors;
    }

    public static void ValidateScope(TeamMemberScopeV1? scope, List<string> errors)
    {
        if (scope is null) { errors.Add("scope is required."); return; }
        if (scope.Projects is not { Count: > 0 } || scope.Projects.Distinct().Count() != scope.Projects.Count
            || scope.Projects.Any(p => string.IsNullOrWhiteSpace(p) || p.Length > 200))
            errors.Add("scope.projects must name '*' or distinct projects.");
        if (scope.Areas is not { Count: > 0 } || scope.Areas.Distinct().Count() != scope.Areas.Count
            || !scope.Areas.All(DottedName().IsMatch))
            errors.Add("scope.areas must name distinct source families such as operations.backups.");
        if (scope.ExcludedPaths is not null && (scope.ExcludedPaths.Distinct().Count() != scope.ExcludedPaths.Count
            || scope.ExcludedPaths.Any(p => string.IsNullOrWhiteSpace(p) || p.Length > 260)))
            errors.Add("scope.excludedPaths must be distinct paths.");
        if (scope.Hosts is not null && (scope.Hosts.Distinct(StringComparer.OrdinalIgnoreCase).Count() != scope.Hosts.Count
            || scope.Hosts.Any(host => string.IsNullOrWhiteSpace(host) || host.Length > 200)
            || scope.Hosts.Contains("*") && scope.Hosts.Count != 1))
            errors.Add("scope.hosts must name '*' or distinct host ids.");
    }

    public static void ValidateAttributes(string kind, TeamMemberAttributesV1? a, List<string> errors)
    {
        if (a is null) { errors.Add("attributes are required."); return; }
        if (!Autonomies.Contains(a.Autonomy)) errors.Add("attributes.autonomy must be A0, A1 or A2.");
        if (a.Autonomy == TeamMemberAutonomy.Decide && kind != TeamMemberKinds.Manager)
            errors.Add("autonomy A2 is for managers only.");
        if (!RiskAppetites.Contains(a.RiskAppetite)) errors.Add("attributes.riskAppetite must be low, medium or high.");
        if (a.Thoroughness is < 1 or > 5) errors.Add("attributes.thoroughness must be 1 to 5.");
        if (a.SignalThreshold is < 0 or > 100) errors.Add("attributes.signalThreshold must be 0 to 100.");
        if (a.Focus is not null && (a.Focus.Count == 0 || a.Focus.Keys.Any(key => key.Length > 64 || !TeamMemberSlug.Pattern().IsMatch(key))
            || a.Focus.Values.Any(weight => weight is < 0 or > 100) || a.Focus.Values.Sum() != 100))
            errors.Add("attributes.focus weights must be 0 to 100 per slug area and sum to 100.");
    }

    public static void ValidateBudget(TeamMemberBudgetV1? b, List<string> errors)
    {
        if (b is null) { errors.Add("budget is required."); return; }
        if (b.TokensPerWeek is < 0 or > MaxTokensPerWeek || b.SessionsPerWeek is < 0 or > 50
            || b.ProposalsPerWeek is < 0 or > 20 || b.DraftCardsPerWeek is < 0 or > 10
            || b.MinutesPerSession is < 1 or > 15 || b.InvestigationsPerWeek is < 0 or > 1)
            errors.Add($"budget must stay within 0 to {MaxTokensPerWeek} tokens, 50 sessions, 20 proposals, 10 draft cards, "
                + "1 investigation and 1 to 15 minutes per session.");
    }

    private static bool IsEventName(string? name) => name is { Length: <= 80 } && DottedName().IsMatch(name);

    private static void ValidateCadence(TeamMemberCadenceV1? c, List<string> errors)
    {
        if (c is null) { errors.Add("cadence is required."); return; }
        if (c.Report is null || !Days().IsMatch(c.Report)) errors.Add("cadence.report must be a day duration such as P1D.");
        if (c.Window is null || !Days().IsMatch(c.Window)) errors.Add("cadence.window must be a day duration such as P7D.");
        if (c.Days is not null && (c.Days.Count == 0 || c.Days.Distinct().Count() != c.Days.Count))
            errors.Add("cadence.days must name distinct weekdays.");
        if (c.Report is not null && Days().IsMatch(c.Report) && TeamMemberReportRhythm.UnreachableDays(c) is { Count: > 0 } unreachable)
            errors.Add($"cadence.days must name lowercase weekdays that cadence.report {c.Report} reaches; never reached: {string.Join(", ", unreachable)}.");
        if (c.DueAtLocal is not null && !LocalTime().IsMatch(c.DueAtLocal)) errors.Add("cadence.dueAtLocal must be HH:mm.");
        if (c.Investigation is not null && !Days().IsMatch(c.Investigation)) errors.Add("cadence.investigation must be a day duration.");
        if (c.MinGap is not null && !Gap().IsMatch(c.MinGap)) errors.Add("cadence.minGap must be a positive ISO 8601 time duration such as PT30M.");
        if (c.Review is not null && !Period().IsMatch(c.Review)) errors.Add("cadence.review must be a day or month duration.");
    }

    /// <summary>The length of one report period, which is also the shadow period after activation.</summary>
    internal static TimeSpan MinimumWakeGap(TeamMemberCadenceV1 cadence)
        => System.Xml.XmlConvert.ToTimeSpan(cadence.MinGap ?? "PT30M");

    public static TimeSpan ReportPeriod(TeamMemberCadenceV1 cadence)
        => TimeSpan.FromDays(int.Parse(cadence.Report[1..^1], System.Globalization.CultureInfo.InvariantCulture));
}
