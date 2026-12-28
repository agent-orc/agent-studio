using System.Text.Json;

namespace AgentStudio.MorningRound;

/// <summary>
/// The settings and the runs of a project's round (AGT-5544): <c>settings.json</c> and <c>runs.json</c> beside its
/// texts. They are data of the Studio server and never part of the project's repository.
/// </summary>
internal sealed class RoundRunStore(MorningRoundStore rounds)
{
    /// <summary>A run is kept for this many local days, its own day included.</summary>
    internal const int RetentionDays = 35;
    private const int SchemaVersion = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record SettingsFile(int SchemaVersion, StoredRoundSettings Settings);
    private sealed record RunsFile(int SchemaVersion, IReadOnlyList<StoredRoundRun> Runs);

    internal StoredRoundSettings Settings(ProjectRecord project)
        => Load<SettingsFile>(project, "settings.json", file => file.SchemaVersion == SchemaVersion && file.Settings is not null)?.Settings
            ?? StoredRoundSettings.Default;

    internal void SaveSettings(ProjectRecord project, StoredRoundSettings settings)
        => Save(project, "settings.json", new SettingsFile(SchemaVersion, settings));

    /// <summary>The runs of the last <see cref="RetentionDays"/> days, newest first.</summary>
    /// <exception cref="InvalidDataException">The file cannot be read as runs.</exception>
    internal IReadOnlyList<StoredRoundRun> Runs(ProjectRecord project, DateOnly today)
        => (Load<RunsFile>(project, "runs.json", file => file.SchemaVersion == SchemaVersion && file.Runs is not null)?.Runs ?? [])
            .Where(run => run.Date > today.AddDays(-RetentionDays)).ToArray();

    /// <summary>Stores a new or changed run and drops the expired ones.</summary>
    internal void Save(ProjectRecord project, StoredRoundRun run, DateOnly today)
        => Save(project, "runs.json", new RunsFile(SchemaVersion, Runs(project, today).Where(other => other.Id != run.Id).Append(run)
            .OrderByDescending(other => other.StartedAtUtc).ThenByDescending(other => other.Id, StringComparer.Ordinal).ToArray()));

    private T? Load<T>(ProjectRecord project, string name, Func<T, bool> known) where T : class
    {
        if (!rounds.Available) return null;
        var path = Path.Combine(rounds.Folder(project.WorkspaceId, project.Id), name);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) is { } file && known(file)
                ? file : throw new InvalidDataException($"The morning round file {path} has an unknown format.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"The morning round file {path} is not valid JSON.", exception);
        }
    }

    private void Save<T>(ProjectRecord project, string name, T file)
    {
        if (!rounds.Available) throw new InvalidOperationException("A morning round requires the installation task repository.");
        DurableFile.WriteAllText(Path.Combine(rounds.Folder(project.WorkspaceId, project.Id), name), JsonSerializer.Serialize(file, Json));
    }
}
