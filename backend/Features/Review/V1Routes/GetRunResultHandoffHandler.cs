using Microsoft.AspNetCore.Http;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// GET /api/v1/runs/{runId}/result-handoff: the persisted immutable result
/// envelope of a run.
/// </summary>
internal sealed class GetRunResultHandoffHandler(AttemptAuthorityService authority)
{
    public IResult Handle(string runId)
        => authority.GetResultHandoff(runId) is { } handoff
            ? Results.Ok(handoff)
            : Results.NotFound(new Contract.ApiError(
                "result-envelope-not-found",
                "This run has no persisted immutable result envelope."));
}
