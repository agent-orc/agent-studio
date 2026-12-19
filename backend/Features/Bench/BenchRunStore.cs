using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Bench;

/// <summary>Installation event data. Each run has an atomic, independently readable record.</summary>
internal sealed class BenchRunStore(IConfiguration configuration, IAtomicJsonFileWriter writer)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string? _root = configuration["TaskRepository"] is { Length: > 0 } root
        ? Path.Combine(root, ".metadata", "bench") : null;

    internal bool IsConfigured => _root is not null;

    internal void Save(BenchRun run) =>
        writer.WriteJson(Path.Combine(_root ?? throw new InvalidOperationException("Task repository is unavailable."),
            run.Id.ToString("D") + ".json"), run, Json);

    internal BenchRun? Find(Guid id)
    {
        if (_root is null) return null;
        var path = Path.Combine(_root, id.ToString("D") + ".json");
        return File.Exists(path) ? Read(path) : null;
    }

    internal IReadOnlyList<BenchRun> List() =>
        _root is null || !Directory.Exists(_root) ? [] :
            Directory.EnumerateFiles(_root, "*.json").Select(Read).OrderByDescending(run => run.CreatedAt).ToArray();

    private static BenchRun Read(string path) =>
        JsonSerializer.Deserialize<BenchRun>(File.ReadAllText(path), Json)
        ?? throw new InvalidDataException("A benchmark run record is unreadable.");
}
