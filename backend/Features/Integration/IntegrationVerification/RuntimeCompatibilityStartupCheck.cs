using AgentStudio.Bus;

namespace AgentStudio.Integration;

/// <summary>
/// Reports an unusable runtime compatibility artifact directory once at startup, so the
/// operator learns about it before the first delivery that changes runtime assets holds
/// on it (AGT-4758). Publication itself still refuses without evidence.
/// </summary>
public sealed class RuntimeCompatibilityStartupCheck(IConfiguration configuration, AgentMessageBusBridge bus,
    ILogger<RuntimeCompatibilityStartupCheck> logger) : BackgroundService
{
    public const string Setting = "RuntimeCompatibility:ArtifactRoot";

    /// <summary>Why the configured directory cannot serve publication, or null when it can.</summary>
    internal static string? Problem(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return "is not set";
        if (!Path.IsPathFullyQualified(root)) return $"is '{root}', which is not an absolute path";
        try
        {
            using var catalog = File.OpenRead(Path.Combine(root, "catalog.json"));
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"is '{root}', which has no readable catalog.json";
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var problem = Problem(configuration[Setting]);
        if (problem is null) return;
        var message = $"{Setting} {problem}. Deliveries that change runtime assets cannot publish "
            + "until the runtime compatibility artifact catalog is provisioned.";
        logger.LogWarning("Runtime compatibility evidence is unavailable: {Problem}", message);
        await bus.EmitRuntimeCompatibilityUnavailableAsync(Setting, message, stoppingToken);
    }
}
