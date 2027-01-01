using System.Text.Json;
using AgentStudio.CliHosting;
using AgentStudio.Operator;
using AgentStudio.Review;
using AgentStudio.Security;

namespace AgentStudio.Cli;

/// <summary>
/// The stored shared limit of heavy Claude attempts (AGT-5482). A null
/// <see cref="Limit"/> means no shared limit; a missing one means the default.
/// </summary>
public sealed record ClaudeParallelSetting(int? Limit = ClaudeParallelSetting.Default)
{
    public const int Default = ProviderProcessAdmission.ClaudeHeavyLimit;
    public const int Min = 1;
    public const int Max = 40;

    public static bool IsValid(int? limit) => limit is null or (>= Min and <= Max);

    /// <summary>The value in force; a missing or out-of-range stored entry reads as the default.</summary>
    public static int? Of(ModelSelectionPolicy policy) =>
        policy.ClaudeParallel is { } setting && IsValid(setting.Limit) ? setting.Limit : Default;
}

/// <summary>Body of <c>PUT /api/cli/quota/claude-parallel-limit</c>: a whole number, or an explicit null for no shared limit.</summary>
public sealed record ClaudeParallelLimitRequest(JsonElement Limit = default);

/// <param name="Limit">The value in force; null means no shared limit.</param>
/// <param name="ActiveAttempts">Coding and review leases on Claude that are live now, over all hosts and sign-ins.</param>
/// <param name="CanChange">Whether this session may store a new value.</param>
public sealed record ClaudeParallelLimitResponse(
    int? Limit, int ActiveAttempts, int DefaultLimit, int MinLimit, int MaxLimit, bool CanChange);

public static class ClaudeParallelLimitEndpoints
{
    public const string Path = "/api/cli/quota/claude-parallel-limit";

    public static void MapClaudeParallelLimitEndpoints(this WebApplication app)
    {
        app.MapGet(Path, (ModelSelectionPolicyStore policy, AttemptAuthorityService authority, HttpContext context) =>
            Results.Ok(View(ClaudeParallelSetting.Of(policy.Get()), authority, context)));

        app.MapPut(Path, (ClaudeParallelLimitRequest request, ModelSelectionPolicyStore policy,
            AttemptAuthorityService authority, HttpContext context, ControlPlaneAuditLog audit) =>
        {
            if (!TryRead(request.Limit, out var limit))
                return Results.BadRequest(new { error = $"The shared limit must be a whole number from {ClaudeParallelSetting.Min} "
                    + $"to {ClaudeParallelSetting.Max}, or \"No shared limit\"." });
            policy.SetClaudeParallelLimit(limit, previous => audit.Append(new(ControlPlaneAuditStreams.Operator,
                OperatorEndpoints.Actor(context), "claude-parallel-limit-set", "applied", "claudeParallel.limit",
                Details: new { previous, limit })));
            return Results.Ok(View(limit, authority, context));
        });
    }

    // An absent limit is refused, so an incomplete body cannot switch the limit off.
    private static bool TryRead(JsonElement value, out int? limit)
    {
        limit = null;
        if (value.ValueKind == JsonValueKind.Null) return true;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number)) return false;
        limit = number;
        return ClaudeParallelSetting.IsValid(limit);
    }

    private static ClaudeParallelLimitResponse View(int? limit, AttemptAuthorityService authority, HttpContext context) =>
        new(limit, authority.ActiveClaudeAttempts(), ClaudeParallelSetting.Default, ClaudeParallelSetting.Min, ClaudeParallelSetting.Max,
            context.Items[AccessSecurityMiddleware.RequestAccessItem] is not RequestAccess access
            || access.Allows(IamPermissions.WorkspaceSettingsWrite, PermissionTarget.WorkspaceWide));
}
