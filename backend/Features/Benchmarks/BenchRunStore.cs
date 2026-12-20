using System.Text.Json;

namespace AgentStudio.Benchmarks;

public sealed class BenchRunStore(IConfiguration configuration, IAtomicJsonFileWriter writer)
{
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string? _root = configuration["TaskRepository"] is { Length: > 0 } root
        ? Path.Combine(root, ".metadata", "bench") : null;

    internal bool Available => _root is not null;

    internal IReadOnlyList<BenchRun> List() =>
        _root is not null && Directory.Exists(_root)
            ? Directory.EnumerateFiles(_root, "*.json")
                .Concat(Directory.EnumerateDirectories(_root).Select(folder => Path.Combine(folder, "run.json")).Where(File.Exists))
                .Select(ReadFile).GroupBy(run => run.Id).Select(group => group.Last()).OrderByDescending(run => run.CreatedAt).ToArray()
            : [];

    internal BenchRun? Read(Guid id) =>
        _root is null ? null : File.Exists(PathFor(id)) ? ReadFile(PathFor(id))
            : File.Exists(LegacyPath(id)) ? ReadFile(LegacyPath(id)) : null;

    internal BenchRun? FindByProject(string project) => project.StartsWith("bench-", StringComparison.OrdinalIgnoreCase)
        && Guid.TryParseExact(project[6..], "N", out var id) ? Read(id) : null;

    internal BenchRun? Update(Guid id, Func<BenchRun, BenchRun?> change)
    {
        lock (_gate)
        {
            if (Read(id) is not { } current || change(current) is not { } next) return null;
            Write(next);
            return next;
        }
    }

    internal bool TryWritePhase(BenchRun run) => Update(run.Id, current =>
        current.State == BenchRunStates.Running && current.PendingLimit is null && current.PhaseRevision == run.PhaseRevision
            ? run with { PhaseRevision = run.PhaseRevision + 1 } : null) is not null;

    internal void Write(BenchRun run)
    {
        if (_root is null) throw new InvalidOperationException("The task repository is not configured.");
        lock (_gate)
        {
            Directory.CreateDirectory(RunDirectory(run.Id));
            writer.WriteJson(PathFor(run.Id), run, Json);
        }
    }

    internal string RunDirectory(Guid id) => Path.Combine(_root!, id.ToString("N"));
    private string PathFor(Guid id) => Path.Combine(RunDirectory(id), "run.json");
    private string LegacyPath(Guid id) => Path.Combine(_root!, id.ToString("N") + ".json");

    internal void WriteKit(Guid id, VerifiedBenchKit kit) => writer.WriteJson(Path.Combine(RunDirectory(id), "kit.json"), kit, Json);
    internal VerifiedBenchKit ReadKit(Guid id) => JsonSerializer.Deserialize<VerifiedBenchKit>(
        File.ReadAllText(Path.Combine(RunDirectory(id), "kit.json")), Json)!;

    internal BenchScreenshot WriteScreenshot(Guid id, BenchPhase phase, int width, byte[] png)
    {
        var path = $"{phase.Id}/round-{phase.Rounds}-{width}.png";
        var target = Path.Combine(RunDirectory(id), path);
        AtomicFilePublication.Replace(target, ParentDirectoryPolicy.Create, stream => stream.Write(png));
        return new(width, path);
    }

    /// <summary>The absolute file of a screenshot path inside the run directory, or null when it is absent or outside.</summary>
    internal string? ScreenshotFile(Guid id, string path)
    {
        if (_root is null) return null;
        var directory = Path.GetFullPath(RunDirectory(id)) + Path.DirectorySeparatorChar;
        var file = Path.GetFullPath(Path.Combine(directory, path));
        return file.StartsWith(directory, StringComparison.Ordinal) && File.Exists(file) ? file : null;
    }

    private static BenchRun ReadFile(string path) =>
        JsonSerializer.Deserialize<BenchRun>(File.ReadAllText(path), Json)
        ?? throw new InvalidDataException("A benchmark run record is unreadable.");
}
