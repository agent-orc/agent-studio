using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Goals;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Docs;

/// <summary>Body of <c>PUT /api/projects/{project}/workbenches/{id}/goals</c>: replace-all; an empty list clears the link.</summary>
public sealed record SetWorkbenchGoalsRequest
{
    public List<string>? Goals { get; init; }
}

public sealed record WorkbenchGoalsResult(
    bool Success,
    string? ErrorCode,
    string? Error,
    string WorkbenchId,
    string[] Goals,
    string? Revision);

/// <summary>
/// Writes the optional <c>goals[]</c> field of a Dossier descriptor (AGT-4768):
/// the keys of the goals the document contributes to. Unknown goal keys are
/// refused at this boundary against the goal files of the writable checkout;
/// reads stay lenient, so a goal file that later turns invalid never
/// invalidates the Dossier. The goal API projects the same field from the
/// other side as the goal's contributing documents.
///
/// The write follows the document state write: one per-descriptor gate, a
/// check that no other descriptor writer landed since the snapshot, one
/// atomic JSON write, one path-scoped managed commit.
/// </summary>
public sealed class WorkbenchGoalService
{
    public const int MaxGoals = 50;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);
    private readonly WorkbenchCatalogueService _catalogue;
    private readonly GoalService _goals;
    private readonly ManagedRepositoryMutationService _mutations;
    private readonly IAtomicJsonFileWriter _writer;
    private readonly Action? _afterSnapshot;

    public WorkbenchGoalService(
        WorkbenchCatalogueService catalogue,
        GoalService goals,
        GitService git,
        IAtomicJsonFileWriter? writer = null,
        ManagedRepositoryMutationService? mutations = null)
        : this(catalogue, goals, git, writer, mutations, afterSnapshot: null)
    {
    }

    internal WorkbenchGoalService(
        WorkbenchCatalogueService catalogue,
        GoalService goals,
        GitService git,
        IAtomicJsonFileWriter? writer,
        ManagedRepositoryMutationService? mutations,
        Action? afterSnapshot)
    {
        _catalogue = catalogue;
        _goals = goals;
        _writer = writer ?? new AtomicJsonFileWriter();
        _mutations = mutations ?? new ManagedRepositoryMutationService(git);
        _afterSnapshot = afterSnapshot;
    }

    public WorkbenchGoalsResult Set(string projectName, string id, SetWorkbenchGoalsRequest body)
    {
        if (body?.Goals == null) return Failure(id, "goals is required; send [] to clear the link.");
        var keys = body.Goals.Select(key => key?.Trim() ?? "").Distinct(StringComparer.Ordinal).ToList();
        if (keys.Count > MaxGoals) return Failure(id, $"A Dossier names at most {MaxGoals} goals.");
        if (keys.FirstOrDefault(key => !GoalContracts.IsKey(key)) is { } malformed)
            return Failure(id, $"'{malformed}' is not a goal key such as AGT-G1.");
        var known = _goals.WritableKeys(projectName);
        if (known == null)
            return Failure(id, "The Dossier is not writable or its descriptor is invalid.", "not-found");
        if (keys.FirstOrDefault(key => !known.Contains(key)) is { } unknown)
            return Failure(id, $"Goal {unknown} does not exist in this project.");

        var initial = _catalogue.ResolveCanonicalForMutation(projectName, id);
        if (initial == null)
            return Failure(id, "The Dossier is not writable or its descriptor is invalid.", "not-found");

        var gate = Gates.GetOrAdd(initial.DescriptorPath, _ => new SemaphoreSlim(1, 1));
        gate.Wait();
        try
        {
            var snapshot = _catalogue.ResolveCanonicalForMutation(projectName, id);
            if (snapshot == null)
                return Failure(id, "The Dossier changed before its goals could be written.", "stale-revision");

            if (keys.Count == 0) snapshot.Descriptor.Remove("goals");
            else snapshot.Descriptor["goals"] = new JsonArray(keys.Select(key => (JsonNode)key).ToArray());
            if (GoalDocumentPolicy.Refusal(_catalogue, snapshot) is { } refusal)
                return Failure(id, refusal, GoalDocumentPolicy.ErrorCode);
            _afterSnapshot?.Invoke();
            var mutation = _mutations.Execute(
                projectName,
                snapshot.Root,
                $"workbench-goals-{id}",
                $"chore(workbench): set goals for {id}",
                [snapshot.DescriptorRelPath],
                () => _writer.Write(snapshot.DescriptorPath, RepositoryTextLayout.IndentedJsonFor(
                    snapshot.DescriptorPath, snapshot.Descriptor)),
                precondition: () => DescriptorUnchanged(snapshot)
                    ? GoalDocumentPolicy.Refusal(_catalogue, snapshot)
                    : "The Dossier changed while its goals were being written.");
            if (mutation.PreconditionFailed)
                return Failure(id, mutation.Error ?? "The Dossier changed before its goals could be written.", "stale-revision");
            if (!mutation.Success)
                return Failure(id, $"The Dossier goals could not be persisted: {mutation.Error}", "write-failed");
            return new(true, null, null, id, [.. keys], mutation.CommitSha ?? snapshot.Revision);
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// The optional <c>goals[]</c> of a descriptor, read leniently: entries
    /// that are not goal keys are skipped and a non-array value reads as none,
    /// so the field can never invalidate a Dossier written before or beside it.
    /// </summary>
    internal static string[] ReadDescriptorGoals(JsonElement descriptor)
    {
        if (!descriptor.TryGetProperty("goals", out var value) || value.ValueKind != JsonValueKind.Array) return [];
        return value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String && GoalContracts.IsKey(item.GetString()))
            .Select(item => item.GetString()!)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxGoals)
            .ToArray();
    }

    /// <summary>No other descriptor writer (tags, review, state) landed since the snapshot.</summary>
    internal static bool DescriptorUnchanged(WorkbenchMutationSnapshot snapshot)
    {
        try
        {
            return WorkbenchCatalogueService.ComputeDescriptorFingerprint(File.ReadAllText(snapshot.DescriptorPath))
                == snapshot.DescriptorFingerprint;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "Descriptor could not be re-read before the Dossier goals write.");
            return false;
        }
    }

    private static WorkbenchGoalsResult Failure(string id, string error, string code = "validation") =>
        new(false, code, error, id, [], null);
}
