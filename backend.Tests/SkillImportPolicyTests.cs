using AgentStudio.Runner;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

public sealed class SkillImportPolicyTests
{
    [Theory]
    [InlineData(true, null, true)]
    [InlineData(true, "local", true)]
    [InlineData(false, "local", true)]
    [InlineData(false, null, false)]
    [InlineData(false, "Local", false)]
    [InlineData(false, "local,local", false)]
    [InlineData(true, "remote", false)]
    public void Only_an_explicit_local_decision_can_publish(bool dryRun, string? trust, bool allowed)
    {
        var request = new SkillImportRequest([], dryRun, trust);
        Assert.Equal(allowed ? null : "skill-trust-required", request.Validate()?.Error);
    }

    [Theory]
    [InlineData("product", SkillCatalogue.IdTaken)]
    [InlineData("retired", WorkspaceSkillUpload.VersionExists)]
    [InlineData("unknown", WorkspaceSkillUpload.ReplacesUnknown)]
    [InlineData("taken", WorkspaceSkillUpload.ReplacementTaken)]
    public void Preview_identifies_the_exact_conflict_that_prevents_acceptance(string scenario, string expected)
    {
        var core = SkillCatalogueRelationTests.Package("studio/core");
        var replacement = Incoming("offline/rules", "studio/core");
        var incoming = scenario switch
        {
            "product" => Incoming("studio/core"),
            "unknown" => Incoming("offline/rules", "studio/absent"),
            _ => replacement,
        };
        var installed = scenario == "taken" ? new[] { Incoming("other/rules", "studio/core").Package } : [];
        var stored = new HashSet<(string, string)>();
        if (scenario == "retired") stored.Add(("offline/rules", "1.0.0"));

        var (preview, invalid) = SkillImport.Plan([incoming], [core], installed, stored, true, true);
        Assert.Null(invalid);
        Assert.Equal(expected, Assert.Single(preview).Conflict);
        var (_, blocked) = SkillImport.Plan([incoming], [core], installed, stored, false, true);
        Assert.Equal(409, blocked!.Status);
        Assert.Equal(expected, blocked.Error);
    }

    [Fact]
    public void A_new_version_shows_the_installed_version_replacement_and_conflicts_in_both_directions()
    {
        var incoming = Incoming("offline/rules", "studio/core", ["studio/guide"]);
        var product = new[]
        {
            SkillCatalogueRelationTests.Package("studio/core"),
            SkillCatalogueRelationTests.Package("studio/guide"),
            SkillCatalogueRelationTests.Package("studio/checks", conflictsWith: ["offline/rules"]),
        };
        var earlier = SkillCatalogueRelationTests.Package("offline/rules", "0.9.0");
        var stored = new HashSet<(string, string)> { ("offline/rules", "0.9.0") };

        var (preview, invalid) = SkillImport.Plan([incoming], product, [earlier], stored, true, false);
        Assert.Null(invalid);
        var entry = Assert.Single(preview);
        Assert.Equal("0.9.0", entry.InstalledVersion);
        Assert.Equal("studio/core", entry.Replaces);
        Assert.Equal(["studio/checks", "studio/guide"], entry.ConflictsWith);
        Assert.Null(entry.Conflict);
        Assert.Null(entry.Status);
        var (_, refused) = SkillImport.Plan([incoming], product, [earlier], stored, false, false);
        Assert.Equal(503, refused!.Status);
        Assert.Equal("skill-history-unavailable", refused.Error);
        var (entries, failure) = SkillImport.Plan([incoming], product, [earlier], stored, false, true);
        Assert.Null(failure);
        Assert.Equal("candidate", Assert.Single(entries).Status);
    }

    private static SkillImportPackage Incoming(string id, string? replaces = null, string[]? conflicts = null)
    {
        var package = SkillCatalogueRelationTests.Package(id, conflictsWith: conflicts);
        var sidecar = package.Sidecar! with { Replaces = replaces };
        return new(package with { Sidecar = sidecar }, new(sidecar, new Dictionary<string, byte[]>(), "unused"));
    }
}
