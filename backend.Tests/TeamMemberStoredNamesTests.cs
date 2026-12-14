using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-4986: stored team member records use the team member names and still read the earlier ones.</summary>
public sealed class TeamMemberStoredNamesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "stored-names-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Now = new(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);

    private sealed record Sample(string TeamMemberId, string Kind, IReadOnlyList<string> Triggers);

    [Fact]
    public void Storage_writes_team_member_names_reads_both_and_hash_forms_keep_the_earlier_names()
    {
        var storage = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = TeamMemberDataNames.StorageResolver };
        var hash = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = TeamMemberDataNames.HashResolver };
        var sample = new Sample("prs_one", "team-member", ["team-member-message"]);

        Assert.Equal("""{"teamMemberId":"prs_one","kind":"team-member","triggers":["team-member-message"]}""",
            JsonSerializer.Serialize(sample, storage));
        Assert.Equal("""{"personaId":"prs_one","kind":"persona","triggers":["persona-message"]}""",
            JsonSerializer.Serialize(sample, hash));
        Assert.Equal(sample.TeamMemberId, JsonSerializer.Deserialize<Sample>(
            """{"personaId":"prs_one","kind":"persona","triggers":["persona-message"]}""", storage)!.TeamMemberId);
        var earlier = JsonSerializer.Deserialize<Sample>(
            """{"personaId":"prs_one","kind":"persona","triggers":["persona-message"]}""", storage)!;
        Assert.Equal((sample.Kind, sample.Triggers.Single()), (earlier.Kind, earlier.Triggers.Single()));
    }

    [Fact]
    public void Read_path_falls_back_to_the_folder_of_the_other_spelling()
    {
        var legacy = Path.Combine(_root, "persona-items");
        var current = Path.Combine(_root, "team-member-items");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "ws.json"), "[]");

        Assert.Equal(Path.Combine(legacy, "ws.json"), TeamMemberDataNames.ReadPath(Path.Combine(current, "ws.json")));
        Directory.CreateDirectory(current);
        File.WriteAllText(Path.Combine(current, "ws.json"), "[]");
        Assert.Equal(Path.Combine(current, "ws.json"), TeamMemberDataNames.ReadPath(Path.Combine(current, "ws.json")));
        Assert.Equal(Path.Combine(current, "other.json"), TeamMemberDataNames.ReadPath(Path.Combine(current, "other.json")));
    }

    [Fact]
    public void Migration_moves_the_earlier_folder_keeps_newer_records_and_changes_nothing_the_second_time()
    {
        var legacy = Path.Combine(_root, ".metadata", "persona-reports");
        var current = Path.Combine(_root, ".metadata", "team-member-reports");
        Directory.CreateDirectory(Path.Combine(legacy, "nested"));
        File.WriteAllText(Path.Combine(legacy, "ws.json"), "earlier");
        File.WriteAllText(Path.Combine(legacy, "kept.json"), "earlier");
        File.WriteAllText(Path.Combine(legacy, "rollback.json"), "written after a rollback");
        File.WriteAllText(Path.Combine(legacy, "nested", "a.json"), "nested");
        Directory.CreateDirectory(current);
        File.WriteAllText(Path.Combine(current, "kept.json"), "newer");
        File.WriteAllText(Path.Combine(current, "rollback.json"), "before the rollback");
        File.SetLastWriteTimeUtc(Path.Combine(legacy, "kept.json"), Now.AddHours(-2));
        File.SetLastWriteTimeUtc(Path.Combine(current, "kept.json"), Now.AddHours(-1));
        File.SetLastWriteTimeUtc(Path.Combine(current, "rollback.json"), Now.AddHours(-1));
        File.SetLastWriteTimeUtc(Path.Combine(legacy, "rollback.json"), Now);

        Assert.Equal(current, TeamMemberDataNames.MigrateDirectory(current));
        Assert.Equal("earlier", File.ReadAllText(Path.Combine(current, "ws.json")));
        Assert.Equal("nested", File.ReadAllText(Path.Combine(current, "nested", "a.json")));
        Assert.Equal("newer", File.ReadAllText(Path.Combine(current, "kept.json")));
        Assert.Equal("written after a rollback", File.ReadAllText(Path.Combine(current, "rollback.json")));
        // The older earlier file stays where it was instead of overwriting the newer record.
        Assert.Equal(["kept.json"], Directory.GetFiles(legacy).Select(Path.GetFileName));
        var first = Snapshot();

        Assert.Equal(current, TeamMemberDataNames.MigrateDirectory(current));
        Assert.Equal(first, Snapshot());
    }

    [Fact]
    public void Item_store_reads_an_earlier_record_from_the_earlier_folder_and_writes_team_member_names()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
        }).Build();
        var seed = new TeamMemberItemStore(Path.Combine(_root, "seed"));
        var item = seed.Upsert("ws", "operations-warden", "operations-warden", "occurrence-1",
            new(TeamMemberItemKinds.Finding, "Backup gap", "Evidence", null, [], 2, 3, 0.7, "backup-gap"), 0, Now);
        var legacy = Path.Combine(_root, ".metadata", "persona-items");
        Directory.CreateDirectory(legacy);
        var earlier = Legacy(File.ReadAllText(Path.Combine(_root, "seed", "ws.json")));
        Assert.Contains("\"personaId\"", earlier);
        File.WriteAllText(Path.Combine(legacy, "ws.json"), earlier);

        var store = new TeamMemberItemStore(config);
        var current = Path.Combine(_root, ".metadata", "team-member-items", "ws.json");
        Assert.False(Directory.Exists(legacy));
        Assert.Equal(earlier, File.ReadAllText(current));
        var loaded = Assert.Single(store.List("ws"));
        Assert.Equal((item.Id, item.TeamMemberId), (loaded.Id, loaded.TeamMemberId));

        store.Upsert("ws", "operations-warden", "operations-warden", "occurrence-2",
            new(TeamMemberItemKinds.Finding, "Restore gap", "Evidence", null, [], 2, 3, 0.7, "restore-gap"), 0, Now);
        var rewritten = File.ReadAllText(current);
        Assert.Contains("\"teamMemberId\"", rewritten);
        Assert.DoesNotContain("\"personaId\"", rewritten);
        var migrated = Snapshot();

        Assert.Equal(2, new TeamMemberItemStore(config).List("ws").Count);
        Assert.Equal(migrated, Snapshot());
    }

    /// <summary>The record as a store before AGT-4986 wrote it.</summary>
    private static string Legacy(string json)
    {
        static JsonNode? Rename(JsonNode? node) => node switch
        {
            JsonObject value => new JsonObject(value.Select(pair =>
                KeyValuePair.Create(TeamMemberDataNames.LegacyProperty(pair.Key), Rename(pair.Value?.DeepClone())))),
            JsonArray value => new JsonArray(value.Select(entry => Rename(entry?.DeepClone())).ToArray()),
            _ => node,
        };
        return Rename(JsonNode.Parse(json))!.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private string Snapshot() => string.Join('\n', Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(path => Path.GetRelativePath(_root, path) + "=" + File.ReadAllText(path)));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
