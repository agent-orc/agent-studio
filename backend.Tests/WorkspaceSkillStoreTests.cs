using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5259: the workspace skill store, its merge into the catalogue and replacement in selection.</summary>
public sealed class WorkspaceSkillStoreTests : IDisposable
{
    private readonly string _root = TestTempRoot.Create("workspace-skills");
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero));

    public void Dispose() => TestTempRoot.TryDelete(_root);

    [Fact]
    public void The_highest_active_version_is_selected_and_retirement_falls_back()
    {
        var store = Store([SkillCatalogueRelationTests.Package("studio/core")]);
        Assert.Null(store.Add("ws-1", Upload("acme/rules", "1.2.0", "Second."), "owner").Refusal);
        Assert.Null(store.Add("ws-1", Upload("acme/rules", "1.10.0", "Third."), "owner").Refusal);
        Assert.Null(store.Add("ws-1", Upload("acme/rules", "1.9.0", "Between."), "owner").Refusal);

        Assert.Equal("1.10.0", Assert.Single(store.Active("ws-1")).Sidecar!.Version);
        Assert.True(store.Retire("ws-1", "acme/rules", "1.10.0", "owner"));
        Assert.True(store.Retire("ws-1", "acme/rules", "1.10.0", "owner"));
        Assert.Equal("1.9.0", Assert.Single(store.Active("ws-1")).Sidecar!.Version);
        Assert.Empty(store.Active("ws-2"));
        Assert.False(store.Retire("ws-1", "acme/rules", "2.0.0", "owner"));
    }

    [Fact]
    public void Changed_bytes_on_disk_turn_the_version_into_a_rejected_error_row()
    {
        var store = Store([]);
        Assert.Null(store.Add("ws-1", Upload("acme/rules", "1.0.0", "Original."), "owner").Refusal);
        File.WriteAllText(Path.Combine(_root, "ws-1", "acme", "rules", "1.0.0", "package", "SKILL.md"), "Edited.");

        var package = Assert.Single(store.Catalogue("ws-1"));
        Assert.StartsWith("skill-digest-mismatch", package.Error);
        Assert.True(SkillCatalogue.IsRejected(package));
    }

    [Fact]
    public void A_dependency_the_merged_catalogue_cannot_provide_refuses_the_upload()
    {
        var store = Store([SkillCatalogueRelationTests.Package("studio/core", "1.4.0")]);
        var request = Upload("acme/rules", "1.0.0", "Rules.", requires: "^2.0.0");

        var refusal = store.Add("ws-1", request, "owner").Refusal!;

        Assert.Equal((400, SkillCatalogue.DependencyMissing), (refusal.Status, refusal.Error));
        Assert.Empty(store.Active("ws-1"));
        Assert.Null(store.Add("ws-1", Upload("acme/rules", "1.0.0", "Rules.", requires: "^1.0.0"), "owner").Refusal);
    }

    [Fact]
    public void A_workspace_package_with_a_product_id_never_shadows_the_product_package()
    {
        var product = SkillCatalogueRelationTests.Package("studio/core");
        var merged = SkillCatalogue.Merge([product],
            [SkillCatalogueRelationTests.Package("studio/core", "9.0.0", text: "shadow") with { Scope = SkillCatalogue.WorkspaceScope }]);

        Assert.Null(merged[0].Error);
        Assert.StartsWith(SkillCatalogue.IdTaken, merged[1].Error);
        var selection = RunSkillSelector.Select(Role(("area-best-practice", "studio/core")), "run", "coding", null, merged);
        Assert.Equal("skill text", Assert.Single(selection.Packages).Text);
    }

    [Fact]
    public void A_replacement_fills_the_declaration_and_keeps_its_optional_class()
    {
        var product = SkillCatalogueRelationTests.Package("studio/procedure", kind: "task-procedure");
        var replacement = Replacement("acme/procedure", "studio/procedure", "task-procedure", new string('x', 40_000));
        var catalogue = SkillCatalogue.Merge([product], [replacement]);

        var selection = RunSkillSelector.Select(Role(("task-procedure", "studio/procedure")), "run", "coding", null, catalogue);

        var candidate = Assert.Single(selection.Receipt.Candidates);
        Assert.Equal(("acme/procedure", RunSkillSelection.OmittedSize), (candidate.SkillId, candidate.Reason));
        Assert.Equal("studio/procedure", Assert.Single(selection.Packages).Replaces);
        Assert.Null(RunSkillPolicy.Admit(selection, selection.Receipt.Candidates));
    }

    [Fact]
    public void A_replacement_without_the_role_leaves_the_product_skill_in_place()
    {
        var product = SkillCatalogueRelationTests.Package("studio/core");
        var replacement = Replacement("acme/core", "studio/core", "area-best-practice", "Acme.", roles: ["reviewer"]);

        var selection = RunSkillSelector.Select(Role(("area-best-practice", "studio/core")), "run", "coding", null,
            SkillCatalogue.Merge([product], [replacement]));

        Assert.Equal("studio/core", Assert.Single(selection.Receipt.Candidates).SkillId);
    }

    [Theory]
    [InlineData("\"replaces\":\"acme/rules\"")]
    [InlineData("\"replaces\":null")]
    [InlineData("\"replaces\":\"Not An Id\"")]
    [InlineData("\"replaces\":\"studio/core\",\"conflictsWith\":[\"studio/core\"]")]
    public void The_validator_rejects_a_malformed_replaces(string field)
    {
        var json = Sidecar("acme/rules", "1.0.0").TrimEnd('}') + "," + field + "}";
        Assert.Throws<JsonException>(() => SkillSidecarValidator.Parse(json));
        Assert.Equal("studio/core",
            SkillSidecarValidator.Parse(Sidecar("acme/rules", "1.0.0").TrimEnd('}') + ",\"replaces\":\"studio/core\"}").Replaces);
    }

    [Theory]
    [InlineData("candidate", "released", "released", "1.10.0")]
    [InlineData("paused", "paused", "released", "1.2.0")]
    [InlineData("paused", "released", "released", "1.10.0")]
    [InlineData("released", "released", "released", "2.0.0")]
    [InlineData("candidate", "paused", "paused", "1.10.0")]
    [InlineData("candidate", "candidate", "candidate", "2.0.0")]
    public void The_library_shows_the_latest_version_and_selection_tracks_the_newest_release_or_omission(
        string latest, string middle, string oldest, string expected)
    {
        InstalledSkillPackage Package(string version, string status) =>
            SkillCatalogueRelationTests.Package("studio/core", version) with { ReleaseStatus = status };
        InstalledSkillPackage[] versions =
            [Package("1.2.0", oldest), Package("2.0.0", latest), Package("1.10.0", middle)];

        Assert.Equal(latest, Assert.Single(SkillReleases.Catalogue(versions, library: true)).ReleaseStatus);
        Assert.Equal(expected, Assert.Single(SkillReleases.Catalogue(versions, library: false)).Sidecar!.Version);
    }

    [Theory]
    [InlineData("candidate")]
    [InlineData("paused")]
    public void An_unavailable_requirement_stays_out_of_the_prompt_and_allows_admission(string status)
    {
        var core = SkillCatalogueRelationTests.Package("studio/core") with { ReleaseStatus = status };
        var job = SkillCatalogueRelationTests.Package("studio/runbook", requires: [new("studio/core", "^1.0.0")])
            with { ReleaseStatus = "released" };
        var selection = RunSkillSelector.Select(Role(("area-best-practice", "studio/runbook")),
            "run", "coding", null, [core, job]);

        Assert.DoesNotContain(selection.Receipt.Candidates, row => RunSkillSelection.IsDelivered(row.Reason));
        Assert.All(selection.Packages, package => Assert.Null(package.Text));
        Assert.Contains(selection.Receipt.Candidates, row => row.SkillId == "studio/core" && row.Reason == status);
        Assert.Null(AgentStudio.OrchestrationDecisions.RunSkillPolicy.AdmissionFailure(selection, selection.Receipt.Candidates));
    }

    [Fact]
    public void Deployment_retains_the_original_product_bundle_and_workspace_choices_across_restarts()
    {
        var (registry, decisions) = ReleaseDatabase();
        var original = SkillCatalogueRelationTests.Package("studio/core", "1.0.0", text: "Original retained bundle.");
        var upgrade = SkillCatalogueRelationTests.Package("studio/core", "1.1.0", text: "New bundle.");
        WorkspaceSkillStore Start(InstalledSkillPackage current)
        {
            var store = new WorkspaceSkillStore(Path.Combine(_root, "uploads"), _clock, registry, () => [current], decisions);
            store.InitializeReleases();
            return store;
        }

        Assert.Equal("released", Assert.Single(Start(original).Library("one")).ReleaseStatus);
        var next = Start(upgrade);
        var pending = Assert.Single(next.Library("one"));
        Assert.Equal("candidate", pending.ReleaseStatus);
        Assert.Equal(original.Bundle, Assert.Single(next.Catalogue("one")).Bundle);
        decisions.SetSkillRelease("one", pending, "released", "workspace-admin", "human:one", "Approved", _clock.GetUtcNow().UtcDateTime, ownerOverride: true);
        Assert.Equal(upgrade.Bundle, Assert.Single(next.Catalogue("one")).Bundle);
        Assert.Equal(original.Bundle, Assert.Single(next.Catalogue("two")).Bundle);
        decisions.SetSkillRelease("one", pending, "paused", "developer", "team-member:one", "Roll back", _clock.GetUtcNow().UtcDateTime);
        var restarted = Start(upgrade);
        Assert.Equal("paused", Assert.Single(restarted.Library("one")).ReleaseStatus);
        Assert.Equal(original.Bundle, Assert.Single(restarted.Catalogue("one")).Bundle);
        Assert.Equal("candidate", Assert.Single(restarted.Library("two")).ReleaseStatus);
    }

    [Fact]
    public void Failed_history_insert_rolls_back_status_and_retry_records_the_transition_once()
    {
        var (_, decisions) = ReleaseDatabase();
        var package = SkillCatalogueRelationTests.Package("studio/core") with { ReleaseStatus = "candidate" };
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Path.Combine(_root, ".metadata", "decision-records.sqlite")}");
        Assert.Equal("candidate", Assert.Single(decisions.ReleasePackages("one", [package])).ReleaseStatus);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_release BEFORE INSERT ON decisions
            BEGIN SELECT RAISE(ABORT, 'Simulated history write failure'); END;
            """;
        command.ExecuteNonQuery();

        void Publish() => decisions.SetSkillRelease("one", package, "released", "workspace-admin", "human:one",
            "Review complete.", _clock.GetUtcNow().UtcDateTime, ownerOverride: true);

        var refusal = Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(Publish);
        Assert.Contains("Simulated history write failure", refusal.Message);
        Assert.Equal("candidate", Assert.Single(decisions.ReleasePackages("one", [package])).ReleaseStatus);
        Assert.Empty(decisions.ChangeHistory(StudioVersionKinds.Skill, "studio/core"));

        command.CommandText = "DROP TRIGGER reject_release";
        command.ExecuteNonQuery();
        Publish();
        Publish();
        Assert.Equal("released", Assert.Single(decisions.ReleasePackages("one", [package])).ReleaseStatus);
        var change = Assert.Single(decisions.ChangeHistory(StudioVersionKinds.Skill, "studio/core"));
        Assert.Equal("Review complete.", change.Reason);
        Assert.Equal(StudioChangeActorKinds.Owner, change.ActorKind);
    }

    [Fact]
    public void Deployment_seeds_existing_uploads_once_and_leaves_later_uploads_pending()
    {
        var folder = Path.Combine(_root, "uploads");
        var product = SkillCatalogueRelationTests.Package("studio/core");
        var existing = new WorkspaceSkillStore(folder, _clock, product: () => [product]);
        Assert.Null(existing.Add("one", Upload("acme/rules", "1.0.0", "Existing."), "owner").Refusal);
        var (registry, decisions) = ReleaseDatabase();
        var store = new WorkspaceSkillStore(folder, _clock, registry, () => [product], decisions);
        store.InitializeReleases();
        Assert.Equal("released", store.Version("one", "acme/rules", "1.0.0")!.ReleaseStatus);
        Assert.Null(store.Add("one", Upload("acme/rules", "1.1.0", "Published later."), "owner").Refusal);
        store.InitializeReleases();
        Assert.Equal("candidate", store.Version("one", "acme/rules", "1.1.0")!.ReleaseStatus);
        Assert.Equal("1.0.0", store.Catalogue("one").Single(row => row.Sidecar?.Id == "acme/rules").Sidecar!.Version);
    }

    private (ProjectRegistry Registry, StudioDecisionStore Decisions) ReleaseDatabase()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
        }).Build();
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        return (registry, new StudioDecisionStore(config, registry));
    }

    private WorkspaceSkillStore Store(IReadOnlyList<InstalledSkillPackage> product) =>
        new(_root, _clock, product: () => product);

    private static InstalledSkillPackage Replacement(string id, string replaces, string kind, string text,
        IReadOnlyList<string>? roles = null)
    {
        var package = SkillCatalogueRelationTests.Package(id, kind: kind, text: text, roles: roles);
        return package with { Sidecar = package.Sidecar! with { Replaces = replaces }, Scope = SkillCatalogue.WorkspaceScope };
    }

    private static RunSkillRole Role(params (string Kind, string Id)[] skills)
    {
        var declarations = skills.Select(skill => new RoleSkillDeclaration(skill.Kind, skill.Id, "^1.0.0")).ToArray();
        return new("developer", "1", declarations,
            JsonSerializer.Serialize(new { skills = declarations }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static WorkspaceSkillUploadRequest Upload(string id, string version, string body, string? requires = null)
    {
        var sidecar = Sidecar(id, version);
        if (requires is not null)
            sidecar = sidecar.TrimEnd('}') + ",\"requires\":[{\"id\":\"studio/core\",\"version\":\"" + requires + "\"}]}";
        return new(new Dictionary<string, string> { ["skill.json"] = sidecar, ["SKILL.md"] = body });
    }

    private static string Sidecar(string id, string version) =>
        "{\"schemaVersion\":1,\"id\":\"" + id + "\",\"version\":\"" + version + "\",\"kind\":\"area-best-practice\","
        + "\"ownerRoleId\":\"developer\",\"roles\":[\"developer\"],"
        + "\"triggers\":{\"anyOf\":[{\"paths\":[\"**/*.cs\"]}],\"modes\":[\"coding\"]},\"deliveryFiles\":[]}";
}
