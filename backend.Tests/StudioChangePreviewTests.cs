using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: fixed timestamps only order the stored previews, versions and records.

/// <summary>
/// AGT-4977: a save that showed its consequences stores that preview on its change record as
/// <c>consequencesShown</c>; the reverse index finds the runs that read an object.
/// </summary>
public sealed class StudioChangePreviewTests : IDisposable
{
    private static readonly DateTime At = new(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);
    private static readonly StudioChangeActor Owner = new(StudioChangeActorKinds.Owner, "human:owner-1", "Raised the model.");
    private readonly string _root = Directory.CreateTempSubdirectory("studio-previews-").FullName;

    private StudioDecisionStore Store()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, "studio"),
        }).Build();
        return new StudioDecisionStore(config, new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));
    }

    private static StudioChangePreview Preview(string kind, string id, DateTime at) =>
        new(Guid.NewGuid().ToString("N"), kind, id, "settings", at, [new("relation", "reports-to:a:b", "A reports to B")],
            [], [], [], new(12.5m, 30m, "measured"), []);

    [Fact]
    public void The_change_record_of_a_save_stores_the_preview_it_showed_for_the_same_object()
    {
        var store = Store();
        store.Revision(StudioVersionKinds.TeamMember, "prs_1", "sha256:a", At, "{\"modelCategory\":\"Balanced\"}");
        var shown = Preview(StudioVersionKinds.TeamMember, "prs_1", At.AddMinutes(1));
        store.KeepPreview(shown, "human:owner-1");

        using (StudioChangePreviewScope.Enter(shown.Id))
            store.Revision(StudioVersionKinds.TeamMember, "prs_1", "sha256:b", At.AddMinutes(2), "{\"modelCategory\":\"Frontier\"}", Owner);

        var entry = Assert.Single(store.ChangeHistory(StudioVersionKinds.TeamMember, "prs_1"));
        var stored = store.Read(entry.DecisionId)!.Timeline[0].ConsequencesShown;
        Assert.NotNull(stored);
        Assert.Equal((shown.Id, 30m, "A reports to B"), (stored.Id, stored.WeeklyCost!.AfterUsd, stored.UsedBy[0].Label));
        Assert.Null(StudioChangePreviewScope.Current);
    }

    [Fact]
    public void A_save_without_a_preview_a_preview_of_another_object_or_an_old_preview_stores_none()
    {
        var store = Store();
        store.KeepVersion(StudioVersionKinds.Prompt, "brief-check.md", "v1", At, "first");
        var other = Preview(StudioVersionKinds.Prompt, "card-steward.md", At);
        var old = Preview(StudioVersionKinds.Prompt, "brief-check.md", At.AddHours(-2));
        store.KeepPreview(other, "human:owner-1");
        store.KeepPreview(old, "human:owner-1");

        store.KeepVersion(StudioVersionKinds.Prompt, "brief-check.md", "v2", At.AddMinutes(1), "second", actor: Owner);
        using (StudioChangePreviewScope.Enter(other.Id))
            store.KeepVersion(StudioVersionKinds.Prompt, "brief-check.md", "v3", At.AddMinutes(2), "third", actor: Owner);
        using (StudioChangePreviewScope.Enter(old.Id))
            store.KeepVersion(StudioVersionKinds.Prompt, "brief-check.md", "v4", At.AddMinutes(3), "fourth", actor: Owner);

        var entries = store.ChangeHistory(StudioVersionKinds.Prompt, "brief-check.md");
        Assert.Equal(3, entries.Count);
        Assert.All(entries, entry => Assert.Null(store.Read(entry.DecisionId)!.Timeline[0].ConsequencesShown));
    }

    [Fact]
    public void The_reverse_index_lists_runs_that_read_an_object_since_a_time_including_reads_added_later()
    {
        var store = Store();
        var prompt = new StudioDecisionVersion(StudioVersionKinds.Prompt, "brief-check.md", "v1");
        store.StartRun("team-member:ws:old", [prompt], At.AddDays(-40));
        store.StartRun("team-member:ws:new", [new(StudioVersionKinds.TeamMember, "prs_1", "1")], At.AddDays(-1));
        Assert.Empty(store.Reads(prompt.Kind, prompt.Id, At.AddDays(-30)));

        store.AddRunVersions("team-member:ws:new", [prompt]);
        var read = Assert.Single(store.Reads(prompt.Kind, prompt.Id, At.AddDays(-30)));
        Assert.Equal("team-member:ws:new", read.Run);
        Assert.Contains(read.Versions, entry => entry.Kind == StudioVersionKinds.TeamMember && entry.Id == "prs_1");
        Assert.Equal(2, store.Reads(prompt.Kind, prompt.Id, At.AddDays(-60)).Count);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
