using AgentStudio.Security;

namespace AgentStudio.Personas;

internal static class PersonaMemoryEndpoints
{
    internal static void Map(RouteGroupBuilder group, Func<HttpContext, string> scope,
        Func<HttpContext, AccessSecurityStore, HumanPrincipal> owner)
    {
        group.MapGet("/{instanceId}/decisions", (string instanceId, HttpContext context,
            AccessSecurityStore security, PersonaActivationStore activations, PersonaItemStore items) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                owner(context, security);
                var team = scope(context);
                activations.RequireInstance(team, instanceId);
                return Results.Ok(items.List(team).Where(item => item.InstanceId == instanceId && PersonaDecisionV1.Includes(item))
                    .Select(PersonaDecisionV1.FromItem)
                    .OrderByDescending(entry => entry.OwnerDecision?.AtUtc ?? entry.CreatedAtUtc)
                    .ThenByDescending(entry => entry.Id, StringComparer.Ordinal).ToArray());
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapGet("/{instanceId}/log", (string instanceId, long? before, int? limit, HttpContext context,
            AccessSecurityStore security, PersonaActivationStore activations, PersonaSchedulingService scheduling) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                owner(context, security);
                var team = scope(context);
                activations.RequireInstance(team, instanceId);
                if (before is <= 0 || limit is < 1 or > 100)
                    return Results.BadRequest(new { error = "invalid-persona-log-page" });
                return Results.Ok(scheduling.ReadLog(team, instanceId, before, limit ?? 50));
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapGet("/{instanceId}/log/verify", (string instanceId, HttpContext context,
            AccessSecurityStore security, PersonaActivationStore activations, PersonaSchedulingService scheduling) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                owner(context, security);
                var team = scope(context);
                activations.RequireInstance(team, instanceId);
                return Results.Ok(scheduling.VerifyLog(team, instanceId));
            })).RequirePermission(IamPermissions.WorkspaceAdminister);
    }
}
