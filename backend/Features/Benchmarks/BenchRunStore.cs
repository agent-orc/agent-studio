using System.Text.Json;

namespace AgentStudio.Benchmarks;

internal sealed class BenchRunStore(IConfiguration configuration, IAtomicJsonFileWriter writer)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string? _root = configuration["TaskRepository"] is { Length: > 0 } root
        ? Path.Combine(root, ".metadata", "bench") : null;

    internal bool Available => _root is not null;

    internal IReadOnlyList<BenchRun> List() =>
        _root is not null && Directory.Exists(_root)
            ? Directory.EnumerateFiles(_root, "*.json").Select(ReadFile).OrderByDescending(run => run.CreatedAt).ToArray()
            : [];

    internal BenchRun? Read(Guid id) =>
        _root is not null && File.Exists(PathFor(id)) ? ReadFile(PathFor(id)) : null;

    internal void Write(BenchRun run)
    {
        if (_root is null) throw new InvalidOperationException("The task repository is not configured.");
        Directory.CreateDirectory(_root);
        writer.WriteJson(PathFor(run.Id), run, Json);
    }

    private string PathFor(Guid id) => Path.Combine(_root!, id.ToString("N") + ".json");

    private static BenchRun ReadFile(string path) =>
        JsonSerializer.Deserialize<BenchRun>(File.ReadAllText(path), Json)
        ?? throw new InvalidDataException("A benchmark run record is unreadable.");
}
