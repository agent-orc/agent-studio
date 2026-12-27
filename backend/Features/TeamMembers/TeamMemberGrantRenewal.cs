using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>The answer of <c>POST /api/workspaces/{id}/team-members/renew-grants</c> (AGT-5457).</summary>
public sealed record TeamMemberGrantRenewalResponse(
    IReadOnlyList<StandingGrantResponse> Grants, IReadOnlyList<TeamMemberGrantSkipResponse> Skipped);

/// <summary>An active member whose grants were not renewed, and why.</summary>
public sealed record TeamMemberGrantSkipResponse(string InstanceId, string? DisplayName, string RoleTitle, string Reason);
