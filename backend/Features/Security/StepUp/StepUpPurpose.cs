namespace AgentStudio.Security;

/// <summary>
/// The catalogued actions a second-factor confirmation can be given for. Every
/// call that spends or requires a step-up names one of them, and the step-up
/// request names the same one. <c>StepUpPurposeGuardTests</c> keeps the list,
/// the callers and the browser's copy in step.
/// </summary>
public static class StepUpActions
{
    public const string FactorRemove = "factor.remove";
    public const string DeviceRequests = "device.requests";
    public const string DeviceMark = "device.mark";
    public const string DeviceRemove = "device.remove";
    public const string RoleBindingRemove = "role-binding.remove";
    public const string SessionRevoke = "session.revoke";
    public const string AuthenticatorAdd = "factor.authenticator.add";
    public const string PasskeyAdd = "factor.passkey.add";
    public const string HostEnrollmentApprove = "host-enrollment.approve";
    public const string StandingGrantIssue = "standing-grant.issue";
    public const string StandingGrantRenew = "standing-grant.renew";
    public const string TeamGrantsRenew = "team-grants.renew";
    /// <summary>Choose how long the team grants last; it also renews them.</summary>
    public const string TeamGrantDurationChange = "team-grants.duration";
    public const string OperatorSignInConfirm = "operator-sign-in.confirm";
    public const string OperatorBatchDecide = "operator-batch.decide";
    /// <summary>One request, or the shown list of a bulk decision: either way one confirmation.</summary>
    public const string OperatorApprovalDecide = "operator-approval.decide";
    public const string SessionLimitsChange = "operator-session-limits.change";
    public const string AgentLifetimeLimitChange = "operator-agent.lifetime-limit";
    public const string OperatorClassRearm = "operator-class.rearm";
    public const string ConfirmationLevelChange = "confirmation-level.change";
    public const string BreakGlassCredentialIssue = "break-glass.credential.issue";
    public const string BreakGlassWindowOpen = "break-glass.window.open";
    /// <summary>Activate, place, hire or change team members, on any route that does it.</summary>
    public const string TeamMemberChange = "team-member.change";
    public const string OperatorFamilyEnable = "operator-family.enable";
    public const string RouteChangeConfirm = "route-change.confirm";
    public const string RunnerCapacityChange = "runner-capacity.change";
    public const string DevelopStopLift = "develop-stop.lift";
    public const string GreenDeployReleaseSet = "project.green-deploy-release.set";
    public const string BenchRunStart = "bench-run.start";
    public const string ApiTokenCreate = "api-token.create";
    /// <summary>Create a service account that starts with a role; one without a role holds nothing.</summary>
    public const string ServiceAccountCreate = "service-account.create";
    public const string ServiceAccountTokenCreate = "service-account.token.create";
    public const string RoleBindingAdd = "role-binding.add";
    /// <summary>Add members to a group that carries a role.</summary>
    public const string GroupMembersAdd = "group.members.add";
    /// <summary>Create an operator agent that starts with a role; one without a role holds nothing.</summary>
    public const string OperatorAgentCreate = "operator-agent.create";
    public const string OperatorSessionStart = "operator-session.start";
    public const string OperatorSessionRenew = "operator-session.renew";
    public const string UserCreate = "user.create";
    public const string UserInvite = "user.invite";
    /// <summary>Give a user a permission they do not hold, or enable a disabled user.</summary>
    public const string UserAccessWiden = "user.access.widen";
    public const string UserPasswordReset = "user.password.reset";
    public const string RunnerEnrollmentCreate = "runner-enrollment.create";
    public const string RunnerCredentialIssue = "runner.credential.issue";
    public const string RunnerProjectsAdd = "runner.projects.add";
    public const string RunnerRenewalEnable = "runner.renewal.enable";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        FactorRemove, DeviceRequests, DeviceMark, DeviceRemove, RoleBindingRemove, SessionRevoke, AuthenticatorAdd, PasskeyAdd, HostEnrollmentApprove, StandingGrantIssue, StandingGrantRenew,
        TeamGrantsRenew, TeamGrantDurationChange, OperatorSignInConfirm, OperatorBatchDecide, OperatorApprovalDecide, SessionLimitsChange,
        AgentLifetimeLimitChange, OperatorClassRearm, ConfirmationLevelChange, BreakGlassCredentialIssue,
        BreakGlassWindowOpen, TeamMemberChange, OperatorFamilyEnable, RouteChangeConfirm, RunnerCapacityChange,
        DevelopStopLift, GreenDeployReleaseSet, BenchRunStart, ApiTokenCreate, ServiceAccountCreate, ServiceAccountTokenCreate, RoleBindingAdd,
        GroupMembersAdd, OperatorAgentCreate, OperatorSessionStart, OperatorSessionRenew, UserCreate, UserInvite, UserAccessWiden,
        UserPasswordReset, RunnerEnrollmentCreate, RunnerCredentialIssue, RunnerProjectsAdd, RunnerRenewalEnable,
    };
}

/// <summary>What one confirmation admits: a catalogued action and the parameter digest of its exact request.</summary>
public sealed record StepUpPurpose(string Action, string Digest)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? ConfirmationId { get; init; }
}

/// <summary>
/// The purpose as a step-up request states it: the action and the request the
/// person confirms. Studio computes the digest itself, so a caller cannot
/// state one that belongs to other content.
/// </summary>
/// <param name="Action">The catalogue entry for the requested operation.</param>
/// <param name="Method">The HTTP method of that operation.</param>
/// <param name="Path">The escaped request path without the query.</param>
/// <param name="Query">The escaped query as it is sent, empty for none.</param>
/// <param name="Body">The exact request body text, empty for none.</param>
/// <param name="ConfirmationId">The optional waiting request id, 32 hexadecimal characters from the device overview.</param>
public sealed record StepUpPurposeRequest(string? Action, string? Method, string? Path, string? Query = null, string? Body = null, string? ConfirmationId = null)
{
    internal static async Task<StepUpPurpose> ResolveAsync(StepUpPurposeRequest? request, CancellationToken ct)
    {
        if (request is null)
            throw new SecurityOperationException(400, "step-up-purpose-required",
                "Name the action this confirmation is for. Reload Studio and verify again.");
        if (request.Action is not { } action || !StepUpActions.All.Contains(action))
            throw new SecurityOperationException(400, "step-up-action-unknown", "This action is not in the step-up catalogue.");
        if (string.IsNullOrWhiteSpace(request.Method) || request.Path?.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) != true)
            throw new SecurityOperationException(400, "step-up-purpose-invalid", "Name the method and the API path of the action.");
        if (request.ConfirmationId is { } id && !Guid.TryParseExact(id, "N", out _))
            throw new SecurityOperationException(400, "confirmation-id-invalid", "Choose a waiting request from Access.");
        var query = string.IsNullOrEmpty(request.Query) || request.Query.StartsWith('?') ? request.Query : "?" + request.Query;
        var path = ParameterDigest.NormalizePath(PathString.FromUriComponent(request.Path).Value);
        var digest = await ParameterDigest.OfAsync(request.Method.Trim(), path, query, request.Body, ct);
        return digest.Complete ? new StepUpPurpose(action, digest.Value) { ConfirmationId = request.ConfirmationId }
            : throw new SecurityOperationException(400, "step-up-content-too-large", "This request is too large to confirm with a second factor.");
    }
}
