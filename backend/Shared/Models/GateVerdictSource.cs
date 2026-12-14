using System.Text.Json.Serialization;

namespace AgentStudio.Shared;

/// <summary>How a gate verdict was obtained. This is independent of pass/fail.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GateVerdictSource>))]
public enum GateVerdictSource
{
    Executed,
    CacheHit,
}
