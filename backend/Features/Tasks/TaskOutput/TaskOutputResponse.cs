namespace AgentStudio.Tasks;

/// <summary>
/// Answer of <c>GET /api/tasks/{jobId}/output?position=</c>. With
/// <see cref="StartOver"/> the lines are the whole output and replace what the
/// caller has; without it they follow the lines the caller already has.
/// <see cref="Position"/> is opaque and belongs in the next request.
/// </summary>
public sealed record TaskOutputResponse(bool StartOver, string Position, IReadOnlyList<CliOutputLine> Lines);
