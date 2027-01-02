using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// Reads the brief, the reviewed commit and <c>results/</c> for <see cref="ReviewConditionPolicy"/>
/// (AGT-5870): whether the proofs a review names for the acceptance conditions exist.
/// </summary>
internal static class ReviewConditionCheck
{
    private const int StatusBytes = 512 * 1024;

    /// <summary>Settles the conditions of a Remote Review report against the reviewed commit.</summary>
    public static ReviewReportRequest Apply(ReviewReportRequest request, TaskInfo task, string resultSha,
        string? resultRef, GitService git, CancellationToken ct)
    {
        if (!request.Verdicts.Any(verdict => verdict.Conditions is not null)) return request;
        var repository = new Lazy<(string? Root, string? Problem)>(() =>
        {
            var root = git.ResolveRepoRoot(task);
            return (root, root is null ? "the project has no repository on this server"
                : ReviewContentClaimCheck.EnsureDelivery(git, root, resultRef, resultSha, ct));
        });
        var commands = request.Commands
            .Select(command => string.Join(' ', command.Arguments.Prepend(command.FileName))).ToArray();
        return request with
        {
            Verdicts = request.Verdicts.Select(verdict => ReviewConditionPolicy.AppliesTo(verdict.Aspect)
                ? ReviewConditionPolicy.Check(verdict, Conditions(task.FolderPath) ?? [],
                    answer => Problem(answer, task.FolderPath, commands, path => repository.Value.Problem is { } problem
                        ? new(null, problem) : ReviewContentClaimCheck.ReadFile(repository.Value.Root!, resultSha, path)))
                : verdict with { Conditions = null }).ToArray(),
        };
    }

    /// <summary>Settles the conditions of one verdict of the local aspect review.</summary>
    public static ReviewVerdictDto Apply(ReviewVerdictDto verdict, AspectRunInputs inputs)
        => ReviewConditionPolicy.Check(verdict, Conditions(inputs), answer => Problem(answer, inputs.JobFolderPath, [],
            path => inputs.RepositoryPath is { } repository && inputs.ReviewedResultSha is { } sha
                ? ReviewContentClaimCheck.ReadFile(repository, sha, path)
                : new(null, "the reviewed commit is unknown")));

    /// <summary>The conditions as the numbered list that the prompt shows.</summary>
    public static string Numbered(AspectRunInputs inputs)
        => Conditions(inputs) is { Count: > 0 } conditions
            ? string.Join('\n', conditions.Select((text, index) => $"{index + 1}. {text}"))
            : "The brief lists no acceptance conditions.";

    /// <summary>The acceptance conditions of the stored brief; null when it is unreadable.</summary>
    internal static IReadOnlyList<string>? Conditions(string folder)
        => ReviewContentClaimCheck.Brief(folder) is { } brief ? ShortBriefReader.Conditions(CardBrief.Authored(brief)) : null;

    private static IReadOnlyList<string> Conditions(AspectRunInputs inputs)
        => Conditions(inputs.JobFolderPath) ?? ShortBriefReader.Conditions(CardBrief.Authored(inputs.TaskBody));

    /// <summary>Why the named proof does not count, or null when the delivery has it.</summary>
    private static string? Problem(ReviewConditionDto answer, string folder, IReadOnlyList<string> commands,
        Func<string, ReviewContentFile> readCommit)
    {
        var reference = answer.Reference!;
        if (answer.Kind == ReviewProofKinds.Command)
            return commands.Any(command => Mentions(command, reference)) || Mentions(Report(folder), reference)
                ? null : "The named command is not among the commands that ran.";
        if (answer.Kind is not (ReviewProofKinds.Test or ReviewProofKinds.File or ReviewProofKinds.Picture))
            return "The review gave no known kind of proof.";

        var split = answer.Kind == ReviewProofKinds.Test ? reference.IndexOf("::", StringComparison.Ordinal) : -1;
        if (answer.Kind == ReviewProofKinds.Test && split <= 0) return "The review named no test file.";
        var path = (split < 0 ? reference : reference[..split]).Trim().TrimStart('/');
        if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        if (answer.Kind == ReviewProofKinds.Picture && !IsPicture(path)) return "The named proof is not a picture.";
        if (answer.Kind != ReviewProofKinds.Test && InResults(folder, path)) return null;

        var file = readCommit(path);
        if (file.Problem is { } problem) return $"The proof could not be looked up: {problem}.";
        if (file.Text is null) return $"The delivery has no {path}.";
        if (split < 0) return null;
        var name = reference[(split + 2)..].Trim();
        return TestDeclarations.Read(path, file.Text).Any(test => test.Name == name || name.EndsWith("." + test.Name, StringComparison.Ordinal))
            ? null : $"{path} has no test with this name.";
    }

    private static bool Mentions(string text, string command) => text.Contains(command, StringComparison.Ordinal);

    private static bool IsPicture(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".svg" or ".avif";

    private static bool InResults(string folder, string path)
    {
        if (!path.StartsWith("results/", StringComparison.Ordinal)) return false;
        var root = Path.GetFullPath(Path.Combine(folder, "results")) + Path.DirectorySeparatorChar;
        var file = Path.GetFullPath(Path.Combine(folder, path));
        return file.StartsWith(root, StringComparison.Ordinal) && File.Exists(file);
    }

    private static string Report(string folder)
    {
        var path = Path.Combine(folder, "results", "status.md");
        return File.Exists(path) && BoundedFileRead.TryReadAllText(path, StatusBytes, out var text) ? text : "";
    }
}
