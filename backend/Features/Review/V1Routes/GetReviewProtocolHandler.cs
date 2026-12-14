using Microsoft.AspNetCore.Http;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// GET /api/v1/protocol: the protocol range this monolith mount speaks.
/// </summary>
internal sealed class GetReviewProtocolHandler
{
    public IResult Handle() => Results.Ok(Range());

    internal static Contract.ProtocolRangeDto Range()
    {
        var version = typeof(V1ReviewPlaneEndpoints).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        return new Contract.ProtocolRangeDto(
            Contract.TaskServerProtocol.Current,
            Contract.TaskServerProtocol.MinimumSupported,
            Contract.TaskServerProtocol.MaximumSupported,
            version,
            "orchestrator-monolith",
            ["runner", "review-runner", Contract.TaskServerProtocol.EngineClientKind],
            ["review-plane", "capability-advertisement", "orchestration-plane"]);
    }
}
