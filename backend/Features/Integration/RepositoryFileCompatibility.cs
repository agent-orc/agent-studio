using System.Text.Json;
using AgentStudio.Git;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>Compares the merge candidate's Studio declarations with the integrating server's readers.</summary>
internal static class RepositoryFileCompatibility
{
    internal static string? LocalDefinitionRefusal(GitService git, string repository, string candidate)
    {
        var read = git.ReadFilesAtRevision(repository, candidate, [ProjectPreparationPaths.Definition]);
        if (read.Failure is { } failure) return failure;
        if (read.Files.GetValueOrDefault(ProjectPreparationPaths.Definition) is not { } yaml) return null;
        var issues = ProjectDefinitionReader.Parse(yaml,
            path => git.FileExistsAtCommit(repository, candidate, path)).Issues;
        return issues.Count == 0 ? null : ProjectDefinitionIssueText.RefusalReason(issues);
    }

    internal static void InspectCandidate(GitService git, string repository, string candidate,
        IReadOnlyList<string>? changedPaths, ILogger logger)
    {
        foreach (var warning in CandidateWarnings(git, repository, candidate, changedPaths))
            logger.LogWarning("integration-repository-file-warning candidate={Candidate} detail={Warning}", candidate, warning);
    }

    internal static IReadOnlyList<string> CandidateWarnings(GitService git, string repository, string candidate,
        IReadOnlyList<string>? changedPaths)
    {
        string[] declarations = [ReviewBaseChecks.InventoryPath, ProjectPreparationPaths.Definition, TestQuarantineFile.RelativePath];
        var paths = declarations.Where(path => changedPaths is null || changedPaths.Contains(path, StringComparer.Ordinal)
            || path == ReviewBaseChecks.InventoryPath && changedPaths.Contains(ProjectPreparationPaths.Definition, StringComparer.Ordinal))
            .ToArray();
        if (paths.Length == 0) return [];
        var read = git.ReadFilesAtRevision(repository, candidate, paths.Contains(ReviewBaseChecks.InventoryPath)
            ? paths.Append(ProjectPreparationPaths.Definition).Distinct().ToArray() : paths);
        if (read.Failure is { } failure)
            return [RepositoryReaderWarning.Describe(string.Join(", ", paths), failure)];
        var definition = read.Files.GetValueOrDefault(ProjectPreparationPaths.Definition) is { } yaml
            ? ProjectDefinitionReader.ParseForRuntime(yaml, path => git.FileExistsAtCommit(repository, candidate, path))
            : null;
        var warnings = new List<string>();
        foreach (var path in paths)
        {
            if (read.Files.GetValueOrDefault(path) is not { } content) continue;
            void Warn(string detail) => warnings.Add(RepositoryReaderWarning.Describe(path, detail));
            switch (path)
            {
                case ReviewBaseChecks.InventoryPath:
                    try
                    {
                        ReviewBaseChecks.Inspect(content, definition?.Definition, Warn);
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidDataException)
                    {
                        Warn(ex.Message);
                    }
                    break;
                case ProjectPreparationPaths.Definition:
                    foreach (var issue in definition!.Issues) Warn(issue.Message);
                    warnings.AddRange(definition.Warnings);
                    break;
                case TestQuarantineFile.RelativePath:
                    warnings.AddRange(TestQuarantineFile.Parse(content).Issues);
                    break;
            }
        }
        return warnings;
    }
}
