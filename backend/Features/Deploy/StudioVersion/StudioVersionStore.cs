using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Security;

namespace AgentStudio.Deploy;

/// <summary>
/// <c>&lt;TaskRepository&gt;/deployments/studio-version.json</c>. A file that cannot be read is an
/// error and never a default, so that a damaged hold does not release a version.
/// </summary>
public sealed class StudioVersionStore(IConfiguration configuration, IAtomicJsonFileWriter writer, ControlPlaneAuditLog audit)
{
    internal const string FileName = "studio-version.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();

    public StudioVersionState Read()
    {
        lock (_gate) return Load();
    }

    /// <summary>Applies one change of a person or of the deploy service and records it. An unchanged state writes nothing.</summary>
    public DeployOutcome<StudioVersionState> Change(string actor, string operation, string target, object details,
        Func<StudioVersionState, DeployOutcome<StudioVersionState>> change)
    {
        lock (_gate)
        {
            var state = Load();
            var outcome = change(state);
            if (outcome.Kind != DeployOutcomeKind.Ok || ReferenceEquals(outcome.Value, state)) return outcome;
            var request = new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator, actor, operation, "requested",
                target, Details: details);
            audit.Append(request);
            writer.WriteJson(FilePath(), outcome.Value, Json);
            audit.Append(request with { Outcome = "changed" });
            return outcome;
        }
    }

    /// <summary>Keeps the last question, so that Studio can show the next version. This changes no setting.</summary>
    public StudioVersionState Remember(NextStudioVersion next)
    {
        lock (_gate)
        {
            var state = Load() with { Next = next };
            writer.WriteJson(FilePath(), state, Json);
            return state;
        }
    }

    private string FilePath() => Path.Combine(configuration["TaskRepository"]
        ?? throw new InvalidOperationException("TaskRepository is required."), "deployments", FileName);

    private StudioVersionState Load()
    {
        var path = FilePath();
        return File.Exists(path)
            ? JsonSerializer.Deserialize<StudioVersionState>(File.ReadAllText(path), Json)
                ?? throw new JsonException("The Studio version state is empty.")
            : new();
    }
}
