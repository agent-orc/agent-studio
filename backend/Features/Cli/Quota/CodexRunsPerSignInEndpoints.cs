using System.Text.Json;
using AgentStudio.CliHosting;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Review;
using AgentStudio.RunnerProtocol;
using AgentStudio.Security;

namespace AgentStudio.Cli;

/// <summary>
/// AGT-5789: the stored limit of heavy Codex runs per sign-in, for all hosts and for named hosts
/// (keyed by the hostname their runners report). A missing or invalid entry means that scope has no
/// Studio choice: the host keeps its own <see cref="ProviderProcessAdmission.CodexLimitSetting"/> or
/// the recommendation.
/// </summary>
public sealed record CodexRunsPerSignInSetting(int? Limit = null, long Version = 0)
{
    public const int Min = 1;
    public const int Max = ProviderProcessAdmission.MaximumCodexLimit;
    public const int Recommended = ProviderProcessAdmission.RecommendedCodexRunsPerSignIn;

    public Dictionary<string, int> HostOverrides { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsValid(int? limit) => limit is null or (>= Min and <= Max);

    /// <summary>The value for all hosts without their own override; null means no choice.</summary>
    public static int? GlobalOf(ModelSelectionPolicy policy) =>
        policy.CodexRunsPerSignIn.Limit is { } limit && IsValid(limit) ? limit : null;

    /// <summary>
    /// Resolution order for one host: its own override, then the all-hosts value, else null
    /// ("no choice": the host keeps its own <see cref="ProviderProcessAdmission.CodexLimitSetting"/>
    /// or the recommendation, entirely resolved on the host - see <see cref="ProviderProcessAdmission.ForHost"/>).
    /// </summary>
    public static int? Of(ModelSelectionPolicy policy, string hostId) =>
        policy.CodexRunsPerSignIn.HostOverrides.TryGetValue(hostId, out var hostLimit) && IsValid(hostLimit)
            ? hostLimit : GlobalOf(policy);
}

/// <summary>
/// Thrown when a PUT of <see cref="CodexRunsPerSignInEndpoints"/> names a version other than the one
/// currently stored. The endpoint maps this to 409 and changes nothing.
/// </summary>
public sealed class CodexRunsPerSignInVersionConflictException(long currentVersion)
    : Exception($"Expected codex-runs-per-sign-in version {currentVersion}.")
{
    public long CurrentVersion { get; } = currentVersion;
}

/// <summary>Body of <c>PUT /api/cli/quota/codex-runs-per-sign-in</c>. A host missing from
/// <see cref="Hosts"/>, or named with a null value, has no override. All three fields are
/// required on the wire - a default <see cref="JsonElement"/> (kind <see cref="JsonValueKind.Undefined"/>)
/// marks a field the client omitted, which the endpoint refuses rather than treating as a value
/// (zero for <see cref="Version"/>, or an empty replacement for <see cref="Hosts"/>).</summary>
public sealed record CodexRunsPerSignInRequest(
    JsonElement Limit = default, JsonElement Hosts = default, JsonElement Version = default);

public sealed record CodexRunsPerSignInHostView(
    string Hostname, string DisplayName, int? Override, int? LimitInForce, string Source,
    int? ValidSignIns, int? PlacesInUse, int? HostSlotsInForce, int? RunsAtMost, string State);

public sealed record CodexRunsPerSignInResponse(
    int? Limit, int Recommended, int MinLimit, int MaxLimit, bool CanChange, long Version,
    IReadOnlyList<CodexRunsPerSignInHostView> Hosts);

public static class CodexRunsPerSignInEndpoints
{
    public const string Path = "/api/cli/quota/codex-runs-per-sign-in";

    internal const string Applied = "applied";
    internal const string Pending = "pending";
    internal const string NotUpdated = "not-updated";
    internal const string Offline = "offline";

    internal const string SourceHost = "host";
    internal const string SourceAll = "all";
    internal const string SourceHostVariable = "host-variable";
    internal const string SourceRecommended = "recommended";

    public static void MapCodexRunsPerSignInEndpoints(this WebApplication app)
    {
        app.MapGet(Path, (ModelSelectionPolicyStore policy, V1ReviewExecutorRegistry registry, HttpContext context) =>
            Results.Ok(View(policy.Get(), registry, context)));

        app.MapPut(Path, async (CodexRunsPerSignInRequest request, ModelSelectionPolicyStore policy,
            V1ReviewExecutorRegistry registry, HttpContext context, ControlPlaneAuditLog audit,
            AgentStudio.Host.CodexRunsPerSignInSyncService sync, CancellationToken ct) =>
        {
            if (!TryReadLimit(request.Limit, out var limit))
                return Results.BadRequest(new { error = InvalidLimitMessage });
            if (!TryReadVersion(request.Version, out var version))
                return Results.BadRequest(new { error = "The version of the last read is required." });
            if (!TryReadHosts(request.Hosts, out var rawHosts))
                return Results.BadRequest(new { error = "Hosts must be an object of host to limit, or null." });
            var known = KnownHosts(registry, policy.Get().CodexRunsPerSignIn);
            var overrides = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (host, value) in rawHosts)
            {
                if (string.IsNullOrWhiteSpace(host) || !known.Contains(host))
                    return Results.BadRequest(new { error = $"Unknown host '{host}'." });
                if (!TryReadLimit(value, out var hostLimit))
                    return Results.BadRequest(new { error = InvalidLimitMessage });
                if (hostLimit is { } concrete) overrides[host] = concrete;
            }
            try
            {
                policy.SetCodexRunsPerSignIn(version, limit, overrides, previous => audit.Append(new(
                    ControlPlaneAuditStreams.Operator, OperatorEndpoints.Actor(context), "codex-runs-per-sign-in-set",
                    "applied", "codexRunsPerSignIn",
                    Details: new { previous = new { limit = previous.Limit, hostOverrides = previous.HostOverrides }, limit, hosts = overrides })));
            }
            catch (CodexRunsPerSignInVersionConflictException conflict)
            {
                return Results.Conflict(new { error = conflict.Message, version = conflict.CurrentVersion });
            }
            // Best-effort: the standalone Task Server's claim-plane cache also refreshes on its own
            // short interval, so a failure here does not fail this request.
            await sync.PushOnceAsync(ct);
            return Results.Ok(View(policy.Get(), registry, context));
        });
    }

    private static readonly string InvalidLimitMessage =
        $"The limit must be a whole number from {CodexRunsPerSignInSetting.Min} to {CodexRunsPerSignInSetting.Max}, or null for \"Recommended\".";

    // An absent limit is refused, so an incomplete body cannot switch the limit off; an
    // explicit null is accepted (it means "no choice"/"Recommended").
    private static bool TryReadLimit(JsonElement value, out int? limit)
    {
        limit = null;
        if (value.ValueKind == JsonValueKind.Null) return true;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number)) return false;
        limit = number;
        return CodexRunsPerSignInSetting.IsValid(limit);
    }

    // An absent version binds to a default JsonElement (kind Undefined), not the number 0, so an
    // incomplete body cannot coincide with a fresh policy's real version of 0.
    private static bool TryReadVersion(JsonElement value, out long version)
    {
        version = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out version);
    }

    // An absent hosts map binds to a default JsonElement (kind Undefined), not null, so an
    // incomplete body cannot be read as an explicit, intentional replacement with no overrides.
    private static bool TryReadHosts(JsonElement hosts, out Dictionary<string, JsonElement> entries)
    {
        entries = new(StringComparer.OrdinalIgnoreCase);
        if (hosts.ValueKind == JsonValueKind.Null) return true;
        if (hosts.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in hosts.EnumerateObject()) entries[property.Name] = property.Value;
        return true;
    }

    private static HashSet<string> KnownHosts(V1ReviewExecutorRegistry registry, CodexRunsPerSignInSetting setting)
    {
        var known = registry.ListCodexSignInReports().Select(report => report.HostId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        known.UnionWith(setting.HostOverrides.Keys);
        return known;
    }

    private static CodexRunsPerSignInResponse View(ModelSelectionPolicy policy, V1ReviewExecutorRegistry registry, HttpContext context)
    {
        var setting = policy.CodexRunsPerSignIn;
        var reportsByHost = registry.ListCodexSignInReports()
            .GroupBy(report => report.HostId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(report => report.ReportedAt).First(),
                StringComparer.OrdinalIgnoreCase);
        var hostnames = reportsByHost.Keys.Concat(setting.HostOverrides.Keys).Concat(registry.RegisteredCodingHostIds())
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(host => host, StringComparer.OrdinalIgnoreCase);
        var hosts = hostnames.Select(host => BuildHostView(policy, host, reportsByHost.GetValueOrDefault(host))).ToArray();
        return new(setting.Limit, CodexRunsPerSignInSetting.Recommended, CodexRunsPerSignInSetting.Min,
            CodexRunsPerSignInSetting.Max, CanChange(context), setting.Version, hosts);
    }

    private static CodexRunsPerSignInHostView BuildHostView(ModelSelectionPolicy policy, string hostname, CodexSignInReport? report)
    {
        var hostOverride = policy.CodexRunsPerSignIn.HostOverrides.TryGetValue(hostname, out var raw)
            && CodexRunsPerSignInSetting.IsValid(raw) ? (int?)raw : null;
        var globalLimit = CodexRunsPerSignInSetting.GlobalOf(policy);
        var validEntries = report?.Entries.Where(entry => entry.Valid).ToArray() ?? [];
        // The host's own PlaceLimit report already reflects whatever it has locally adopted
        // (Studio's value if taken over, else its own RUNNER_CODEX_RUNS_PER_SIGN_IN, else the
        // recommendation) - see ProviderProcessAdmission.ResolveCodexLimit.
        var reportedLimit = validEntries.Select(entry => entry.PlaceLimit).FirstOrDefault(limit => limit is not null);
        var limitInForce = hostOverride ?? globalLimit ?? reportedLimit ?? CodexRunsPerSignInSetting.Recommended;
        var source = hostOverride is not null ? SourceHost
            : globalLimit is not null ? SourceAll
            : reportedLimit is not null && reportedLimit != CodexRunsPerSignInSetting.Recommended ? SourceHostVariable
            : SourceRecommended;
        var validSignIns = report is null ? (int?)null : validEntries.Length;
        var placesInUse = report is null ? (int?)null : validEntries.Sum(EntryOccupancy);
        var state = report is null ? Offline
            : !report.SupportsCentralLimit ? NotUpdated
            : reportedLimit == limitInForce ? Applied : Pending;
        var runsAtMost = report is null ? (int?)null : Math.Min(report.HostSlotsInForce, validEntries.Length * limitInForce);
        return new(hostname, hostname, hostOverride, limitInForce, source, validSignIns, placesInUse,
            report?.HostSlotsInForce, runsAtMost, state);
    }

    private static int EntryOccupancy(CodexSignInEntry entry)
    {
        if (entry.PlaceLimit is >= 1 and <= ProviderProcessAdmission.MaximumCodexLimit && entry.PlacesInUse is >= 0)
            return entry.PlacesInUse.Value;
        return entry.Busy ? 1 : 0;
    }

    private static bool CanChange(HttpContext context) =>
        context.Items[AccessSecurityMiddleware.RequestAccessItem] is not RequestAccess access
        || access.Allows(IamPermissions.WorkspaceSettingsWrite, PermissionTarget.WorkspaceWide);
}
