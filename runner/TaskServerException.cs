namespace AgentRunner;

/// <summary>A non-success HTTP reply from the Task Server, carrying the status code for branching.</summary>
public sealed class TaskServerException(int statusCode, string message, string? errorCode = null)
    : Exception(statusCode switch
    {
        413 => $"ProxyBodyLimitExceeded: {message}",
        524 => $"ProxyOriginTimeout: {message}",
        _ => message,
    })
{
    public int StatusCode { get; } = statusCode;
    public string? ErrorCode { get; } = statusCode switch
    {
        413 => "ProxyBodyLimitExceeded",
        524 => "ProxyOriginTimeout",
        _ => errorCode,
    };
}
