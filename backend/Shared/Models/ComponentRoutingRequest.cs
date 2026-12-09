namespace AgentStudio.Shared;

public sealed record ComponentRoutingRequest(
    string? ObservedSurface = null,
    string? Component = null,
    string? NavigationProjectId = null);
