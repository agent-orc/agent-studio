using AgentStudio.Git;

namespace AgentStudio.Integration;

/// <summary>
/// AGT-5584: finds the source of a red .NET test at the red commit, for its folder and its
/// <c>Category</c> traits. The checkout answers when the commit does not hold the file where expected.
/// </summary>
internal static class MissedFaultSource
{
    /// <summary>
    /// The file that declares the test and its traits. A null trait element is no literal. Null traits
    /// mean that no source declares the test.
    /// </summary>
    internal static (string? File, IReadOnlyList<string?>? Categories) Find(GitService? git, string? repository,
        string sha, string test, string? command, string? testFile)
    {
        if (repository is null || MissedFaultPolicy.DotNetName(test) is not { } name) return (testFile, null);
        var directory = (Path.GetDirectoryName(testFile) is { Length: > 0 } folder ? folder
            : Path.GetDirectoryName(MissedFaultPolicy.ProjectFile(command)))?.Replace('\\', '/');
        if (string.IsNullOrEmpty(directory)) return (testFile, null);
        // A partial class spreads its traits over the files that start with its name.
        var type = name.Class.Split('+')[0].Split('.')[^1];
        bool Declares(string path) => path == testFile || path.EndsWith(".cs", StringComparison.Ordinal)
            && Path.GetFileName(path).StartsWith(type + ".", StringComparison.Ordinal);
        var sources = git is null ? [] : Committed(git, repository, sha, directory, Declares);
        if (sources.Count == 0) sources = CheckedOut(repository, directory, Declares);
        var declared = sources.Select(source => (source.Path, Classes: DotNetReviewCase.Read(source.Text))).ToArray();
        bool IsTest(DotNetReviewCase item) => item.Class == name.Class.Replace('+', '.') && item.Method == name.Method;
        return (testFile ?? declared.FirstOrDefault(source => source.Classes.Any(type => type.Cases.Any(IsTest))).Path,
            DotNetReviewCase.ReadProject(declared.SelectMany(source => source.Classes)).FirstOrDefault(IsTest)?.Categories);
    }

    private static IReadOnlyList<(string Path, string Text)> Committed(GitService git, string repository, string sha,
        string directory, Func<string, bool> declares)
        => git.ListFilesAtCommit(repository, sha, directory)?.Where(declares).ToArray() is { Length: > 0 } files
            ? git.ReadFilesAtRevision(repository, sha, files).Files.Where(file => file.Value is not null)
                .Select(file => (file.Key, file.Value!)).ToArray()
            : [];

    private static IReadOnlyList<(string Path, string Text)> CheckedOut(string repository, string directory,
        Func<string, bool> declares)
    {
        var root = Path.Combine(repository, directory);
        return !Directory.Exists(root) ? [] : Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Select(path => (Path: Path.GetRelativePath(repository, path).Replace('\\', '/'), Full: path))
            .Where(file => declares(file.Path)).Select(file => (file.Path, File.ReadAllText(file.Full))).ToArray();
    }
}
