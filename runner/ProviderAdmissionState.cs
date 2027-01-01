using System.Text.Json;
using AgentStudio.TaskServer.Contracts.RunnerWire;

namespace AgentRunner;

/// <summary>
/// AGT-5481: what a detached coding worker reports to its daemon about the
/// provider sign-in it needs before its first agent process.
/// </summary>
/// <param name="Wait">The current wait, or null when the worker has its sign-in.</param>
internal sealed record ProviderAdmissionState(RunCapacityWaitDto? Wait)
{
    private const string FileName = "provider-admission.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void Write(string workerDirectory, ProviderAdmissionState state)
    {
        var path = Path.Combine(workerDirectory, FileName);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(state, Json));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <summary>Null while the worker has not reached the admission, and for a worker that predates the report.</summary>
    internal static ProviderAdmissionState? Read(string workerDirectory)
    {
        try
        {
            var path = Path.Combine(workerDirectory, FileName);
            return File.Exists(path)
                ? JsonSerializer.Deserialize<ProviderAdmissionState>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>When the worker got its sign-in and could start its agent, or null when it recorded none.</summary>
    internal static DateTime? AdmittedAtUtc(string workerDirectory)
        => Read(workerDirectory) is { Wait: null }
            ? File.GetLastWriteTimeUtc(Path.Combine(workerDirectory, FileName)) : null;

    /// <summary>
    /// Whether this worker can no longer give its card back unstarted. A worker
    /// without a wait limit never does.
    /// </summary>
    internal static bool Passed(string workerDirectory)
        => DurableAgentProcess.TryReadSpec(workerDirectory) is { SignInWaitLimitSeconds: null }
           || Read(workerDirectory) is { Wait: null };
}
