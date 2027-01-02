using AgentStudio.Shared;

namespace AgentStudio.Security;

/// <summary>
/// Small, fail-closed browser route surface for the Product role. The
/// Product-session decision lives in <see cref="IsProductSession(StudioUser)"/>
/// so AGT-3228 can replace the role check with role bindings.
/// </summary>
public static class ContributorAccessPolicy
{
    private static readonly HashSet<string> DeniedSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "credentials", "hosts", "settings", "quotas", "security", "tokens", "usage",
        "logs", "raw-logs", "merges", "promotions", "secrets", "integration",
        "output", "trace", "session-events", "agent-work-detail", "conversation"
    };

    private static readonly HashSet<string> ReadableResultExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".avif", ".bmp", ".html", ".htm", ".md"
    };

    public static bool IsProductSession(StudioUser user) => user.Role == StudioRoles.Contributor;

    public static StudioUser? ProductSessionUser(HttpContext context)
        => context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
            && IsProductSession(human.User)
            ? human.User
            : null;

    public static bool IsProductSession(HttpContext context) => ProductSessionUser(context) is not null;

    /// <summary>Screenshots, HTML reports and Markdown; never logs, TRX, JSONL or other raw output.</summary>
    public static bool AllowsResultFile(string path) => ReadableResultExtensions.Contains(Path.GetExtension(path));

    /// <summary>
    /// A Product wish carries no run controls: project defaults choose the CLI,
    /// model, thinking level, mode, web access and integration, and the card
    /// records the signed-in user as its creator.
    /// </summary>
    public static CreateTaskRequest ForProductCreate(CreateTaskRequest request, string userId) => request with
    {
        Model = null,
        CliType = null,
        ThinkingLevel = null,
        ModelExplicit = null,
        ThinkingLevelExplicit = null,
        Mode = null,
        AllowWebAccess = null,
        NoBranchExpected = false,
        RequiresIntegration = null,
        Fixture = false,
        CreatedBy = userId,
    };

    public static bool AllowsTransition(string? currentState, string? targetState, bool operatorOverride, bool archiveOverride)
        => !operatorOverride && !archiveOverride
            && ((currentState is (TaskStates.Backlog or TaskStates.Ready)
                    && targetState is (TaskStates.Backlog or TaskStates.Ready))
                || (currentState == TaskStates.HumanReview && targetState == TaskStates.Completed));

    public static bool Allows(string method, string path, string? cardState, bool canApproveProduction)
    {
        if (path is "/api/auth/status" or "/api/auth/session" or "/api/auth/logout" or "/api/auth/change-password")
            return true;
        if (path.StartsWith("/api/auth/totp/", StringComparison.OrdinalIgnoreCase)
            || path is "/api/auth/passkeys/register-options" or "/api/auth/passkeys/register")
            return true;
        if (path.StartsWith("/api/auth/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api/v1/", StringComparison.OrdinalIgnoreCase)) return false;

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(DeniedSegments.Contains)) return false;

        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))
        {
            if (segments.Length >= 4 && path.StartsWith("/api/tasks/", StringComparison.OrdinalIgnoreCase))
            {
                if (segments[3].Equals("checkout", StringComparison.OrdinalIgnoreCase)) return false;
                if (segments[3].Equals("files", StringComparison.OrdinalIgnoreCase))
                    return segments.Length == 5 && (segments[4].Equals("prompt.md", StringComparison.OrdinalIgnoreCase)
                        || segments[4].Equals("status.md", StringComparison.OrdinalIgnoreCase))
                        || segments.Length >= 6 && segments[4].Equals("results", StringComparison.OrdinalIgnoreCase)
                            && AllowsResultFile(path);
                if (segments[3].Equals("results", StringComparison.OrdinalIgnoreCase))
                    return segments.Length >= 5 && AllowsResultFile(path);
            }
            if (path.StartsWith("/api/runner/", StringComparison.OrdinalIgnoreCase))
                return path.Contains("/orchestrator-chat", StringComparison.OrdinalIgnoreCase);
            if (path.StartsWith("/api/orchestrator/", StringComparison.OrdinalIgnoreCase))
                return path.StartsWith("/api/orchestrator/context/", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/api/orchestrator/sessions/", StringComparison.OrdinalIgnoreCase);
            // The shell's workspace, project and watch-path lists. Each
            // handler filters its collection by the session's project
            // bindings; sub-resources of these roots stay closed.
            return path.StartsWith("/api/tasks", StringComparison.OrdinalIgnoreCase)
                // AGT-5587: the phone's page of a card, readable like the card itself.
                || segments is ["api", "operator", "cards", _, "brief"]
                || path.Equals("/api/projects", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/api/workspaces", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/api/watch-paths", StringComparison.OrdinalIgnoreCase)
                || AgentStudio.DecisionRecords.StudioDecisionEndpoints.Owns(path)
                || AgentStudio.DecisionRecords.StudioVersionEndpoints.Owns(path)
                || (segments.Length >= 4 && segments[0] == "api" && segments[1] == "projects"
                    && segments[3] is "chat" or "docs" or "visual-evidence" or "snapshot"
                        or "throughput" or "cycle-time" or "completed-lane")
                || path.StartsWith("/api/registry", StringComparison.OrdinalIgnoreCase)
                // MAG-1: members read the magazines of what they can see; the handler decides the scope.
                || path.Equals("/api/magazine", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/api/magazine/", StringComparison.OrdinalIgnoreCase);
        }

        if (HttpMethods.IsPost(method) && segments.Length == 5
            && path.StartsWith("/api/magazine/", StringComparison.OrdinalIgnoreCase)
            && segments[4].Equals(AgentStudio.Magazine.MagazineEndpoints.ReadStateSuffix, StringComparison.OrdinalIgnoreCase))
            return true;
        if (HttpMethods.IsPost(method) && path == "/api/tasks/reference-status") return true;
        if (HttpMethods.IsPost(method) && AgentStudio.TeamMembers.TeamDefinitionEndpoints.IsProjectResolution(path)) return true;
        if (HttpMethods.IsPost(method) && path == "/api/tasks") return true;
        if (HttpMethods.IsPost(method) && path.StartsWith("/api/runner/", StringComparison.OrdinalIgnoreCase))
            return path.Contains("/orchestrator-chat", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith("/attachments", StringComparison.OrdinalIgnoreCase);
        if (HttpMethods.IsPut(method) && path.StartsWith("/api/tasks/", StringComparison.OrdinalIgnoreCase))
        {
            if (path.EndsWith("/release", StringComparison.OrdinalIgnoreCase))
                return canApproveProduction;
            if (path.EndsWith("/state", StringComparison.OrdinalIgnoreCase))
                return cardState is (TaskStates.Backlog or TaskStates.Ready or TaskStates.HumanReview);
            if (cardState is not (TaskStates.Backlog or TaskStates.Ready)) return false;
            return path.EndsWith("/title", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/summary", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/tags", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/improvement", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/references", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/waits-on", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/files/prompt.md", StringComparison.OrdinalIgnoreCase);
        }
        if (HttpMethods.IsDelete(method) && path.StartsWith("/api/tasks/", StringComparison.OrdinalIgnoreCase))
            return segments.Length == 4 && segments[3].Equals("improvement", StringComparison.OrdinalIgnoreCase)
                && cardState is (TaskStates.Backlog or TaskStates.Ready);
        if (HttpMethods.IsPost(method) && path.StartsWith("/api/tasks/", StringComparison.OrdinalIgnoreCase))
            return path.EndsWith("/preview-comments", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/conditions/check", StringComparison.OrdinalIgnoreCase) && cardState == TaskStates.HumanReview
                || (path.EndsWith("/move", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith("/state", StringComparison.OrdinalIgnoreCase))
                && cardState is (TaskStates.Backlog or TaskStates.Ready or TaskStates.HumanReview);
        return false;
    }
}
