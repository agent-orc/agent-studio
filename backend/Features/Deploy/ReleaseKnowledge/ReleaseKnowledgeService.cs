using System.Text;
using AgentStudio.Git;
using AgentStudio.Registry;

namespace AgentStudio.Deploy;

/// <summary>Outcome of a deploy knowledge write: the stored knowledge, or a refusal with its HTTP status.</summary>
public sealed record ReleaseKnowledgeWriteResult(ReleaseKnowledge? Knowledge, int Status, string? Error);

/// <summary>
/// Reads and writes the project's <see cref="ReleaseKnowledgeFile.Path"/>
/// (AGT-5140). Writes go through <see cref="ManagedRepositoryMutationService"/>,
/// Studio's commit boundary for backend-owned writes to tracked repository
/// files, so a failed commit restores the file and never reports success.
/// </summary>
public sealed class ReleaseKnowledgeService(ProjectRegistry projects, GitService git,
    ManagedRepositoryMutationService mutations)
{
    internal const string OperationId = "release-knowledge-write";

    public ReleaseKnowledge? Read(string project)
        => Resolve(project) is { } resolved ? ReleaseKnowledgeFile.Read(resolved.Id, resolved.Root) : null;

    public ReleaseKnowledgeWriteResult Write(string project, ReleaseKnowledgeWriteRequest request)
    {
        if (ReleaseKnowledgeFile.Refusal(request.Content) is { } invalid)
            return new(null, StatusCodes.Status400BadRequest, invalid);
        if (Resolve(project) is not { } resolved)
            return new(null, StatusCodes.Status404NotFound, $"Unknown project '{project}'.");
        if (string.IsNullOrWhiteSpace(resolved.Root) || !Directory.Exists(resolved.Root))
            return new(null, StatusCodes.Status409Conflict, "The project has no repository checkout.");

        var content = request.Content!.Replace("\r\n", "\n", StringComparison.Ordinal);
        var full = Path.Combine(resolved.Root, ReleaseKnowledgeFile.Path);
        var exists = File.Exists(full);
        var mutation = mutations.Execute(resolved.Name, resolved.Root, OperationId,
            exists ? "deploy: update release knowledge" : "deploy: add release knowledge",
            [ReleaseKnowledgeFile.Path],
            () =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, content, new UTF8Encoding(false));
            },
            precondition: () =>
            {
                if (request.ExpectedDigest is not { Length: > 0 } expected) return null;
                var current = ReleaseKnowledgeFile.Read(resolved.Id, resolved.Root);
                return current.Digest == expected ? null
                    : "The deploy knowledge file changed since it was opened. Reload it and apply the edit again.";
            });
        if (!mutation.Success)
            return new(null, mutation.PreconditionFailed ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest,
                mutation.Error ?? "The deploy knowledge file could not be written.");
        return new(ReleaseKnowledgeFile.Read(resolved.Id, resolved.Root) with { CommitSha = mutation.CommitSha },
            StatusCodes.Status200OK, null);
    }

    private (string Id, string Name, string? Root)? Resolve(string project)
    {
        var record = projects.FindByIdOrDisplayName(project);
        if (record is null) return null;
        var root = string.IsNullOrWhiteSpace(record.RepositoryPath) ? git.ResolveRepoRootForProject(project) : record.RepositoryPath;
        return (record.Id, project, root);
    }
}
