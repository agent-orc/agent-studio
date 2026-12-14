namespace AgentStudio.Instructions;

/// <summary>
/// Read surface of the Instructions catalogue (AGT-4787): every prompt,
/// override, skill, agent doc and team member charter with owner, last change and
/// release history, and per team member the instructions it owns and reads.
/// Read-only; prompt edits stay on <c>/api/admin/prompts</c>. None of these
/// routes starts Git: history comes from <see cref="InstructionHistoryService"/>.
/// </summary>
public static class InstructionEndpoints
{
    public static void MapInstructionEndpoints(this WebApplication app)
    {
        var instructions = app.MapGroup("/api/admin/instructions");

        instructions.MapGet("", (InstructionCatalogService catalog) => Results.Ok(catalog.GetCatalog()));

        // Ids carry repository paths with slashes, so the detail takes the id as a query value.
        instructions.MapGet("/detail", (string? id, InstructionCatalogService catalog) =>
        {
            if (string.IsNullOrWhiteSpace(id))
                return Results.BadRequest(new { error = "id is required" });
            var detail = catalog.GetDetail(id);
            return detail is null
                ? Results.NotFound(new { error = $"Unknown instruction '{id}'." })
                : Results.Ok(detail);
        });

        instructions.MapGet("/team-members/{teamMemberId}", (string teamMemberId, InstructionCatalogService catalog) =>
        {
            var result = catalog.GetTeamMemberInstructions(teamMemberId);
            return result is null
                ? Results.NotFound(new { error = $"Unknown team member '{teamMemberId}'." })
                : Results.Ok(result);
        });
    }
}
