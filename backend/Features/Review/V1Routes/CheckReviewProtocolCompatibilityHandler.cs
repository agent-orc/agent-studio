using Microsoft.AspNetCore.Http;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// POST /api/v1/protocol/compatibility: answers whether a client kind and
/// protocol version may use this mount, with 426 when it may not.
/// </summary>
internal sealed class CheckReviewProtocolCompatibilityHandler
{
    public IResult Handle(Contract.ProtocolCompatibilityRequest request)
    {
        var supported = Contract.TaskServerProtocol.Supports(request.ProtocolVersion)
                        && request.ClientKind is "runner" or "review-runner" or Contract.TaskServerProtocol.EngineClientKind;
        var response = new Contract.ProtocolCompatibilityResponse(
            supported,
            GetReviewProtocolHandler.Range(),
            supported
                ? null
                : $"{request.ClientKind} protocol {request.ProtocolVersion} is not supported.");
        return supported
            ? Results.Ok(response)
            : Results.Json(response, statusCode: StatusCodes.Status426UpgradeRequired);
    }
}
