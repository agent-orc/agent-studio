using AgentStudio.Runner;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5254: catalogue validation of <c>requires</c> and <c>conflictsWith</c>.</summary>
public sealed class SkillCatalogueRelationTests
{
    [Fact]
    public void Requirement_provided_in_range_for_every_role_is_valid()
    {
        var catalogue = SkillCatalogue.ValidateRelations([
            Package("studio/runbook", requires: [new("studio/core", "^1.2.0")]),
            Package("studio/core", "1.4.0"),
        ]);

        Assert.All(catalogue, package => Assert.Null(package.Error));
    }

    [Theory]
    [InlineData("studio/absent", "^1.0.0")]
    [InlineData("studio/core", "^2.0.0")]
    [InlineData("studio/core", "1.0.0 - 1.3")]
    public void Missing_or_out_of_range_requirement_rejects_the_package(string id, string range)
    {
        var catalogue = SkillCatalogue.ValidateRelations([
            Package("studio/runbook", requires: [new(id, range)]),
            Package("studio/core", "1.4.0"),
        ]);

        Assert.StartsWith(SkillCatalogue.DependencyMissing, catalogue[0].Error);
        Assert.Contains($"{id} {range}", catalogue[0].Error);
        Assert.True(SkillCatalogue.IsRejected(catalogue[0]));
        Assert.Null(catalogue[1].Error);
    }

    [Fact]
    public void Requirement_that_does_not_list_a_role_of_the_dependent_is_missing()
    {
        var catalogue = SkillCatalogue.ValidateRelations([
            Package("studio/runbook", roles: ["developer", "operations-warden"], requires: [new("studio/core", "^1.0.0")]),
            Package("studio/core", roles: ["developer"]),
        ]);

        Assert.Equal($"{SkillCatalogue.DependencyMissing}: studio/core does not list role operations-warden.", catalogue[0].Error);
    }

    [Fact]
    public void Requirement_on_a_rejected_package_follows_the_chain()
    {
        var catalogue = SkillCatalogue.ValidateRelations([
            Package("studio/top", requires: [new("studio/middle", "^1.0.0")]),
            Package("studio/middle", requires: [new("studio/bottom", "^1.0.0")]),
            Package("studio/bottom") with { Error = SkillCatalogue.DuplicateId },
        ]);

        Assert.StartsWith(SkillCatalogue.DependencyMissing, catalogue[0].Error);
        Assert.StartsWith(SkillCatalogue.DependencyMissing, catalogue[1].Error);
        Assert.Equal(SkillCatalogue.DuplicateId, catalogue[2].Error);
    }

    [Fact]
    public void Every_package_on_a_cycle_is_rejected_and_its_dependents_are_missing()
    {
        var catalogue = SkillCatalogue.ValidateRelations([
            Package("studio/a", requires: [new("studio/b", "*")]),
            Package("studio/b", requires: [new("studio/c", "*")]),
            Package("studio/c", requires: [new("studio/a", "*")]),
            Package("studio/user", requires: [new("studio/a", "*")]),
            Package("studio/free"),
        ]);

        Assert.All(catalogue.Take(3), package =>
            Assert.StartsWith($"{SkillCatalogue.DependencyCycle}: {package.Sidecar!.Id} requires itself", package.Error));
        Assert.StartsWith(SkillCatalogue.DependencyMissing, catalogue[3].Error);
        Assert.Null(catalogue[4].Error);
    }

    [Fact]
    public void Conflict_declared_on_one_side_holds_in_both_directions()
    {
        var catalogue = SkillCatalogue.ValidateRelations([
            Package("design/editorial", conflictsWith: ["design/playful"]),
            Package("design/playful"),
            Package("design/other"),
        ]);

        Assert.All(catalogue, package => Assert.Null(package.Error));
        Assert.Equal(["design/playful"], SkillCatalogue.ConflictsOf(catalogue, "design/editorial"));
        Assert.Equal(["design/editorial"], SkillCatalogue.ConflictsOf(catalogue, "design/playful"));
        Assert.Empty(SkillCatalogue.ConflictsOf(catalogue, "design/other"));
    }

    [Fact]
    public void Installed_catalogue_has_no_relation_errors_and_design_directions_conflict()
    {
        var installed = SkillCatalogue.Installed;

        Assert.DoesNotContain(installed, package => SkillCatalogue.IsRejected(package));
        Assert.Equal(["design/playful"], SkillCatalogue.ConflictsOf(installed, "design/editorial"));
        Assert.Equal(["design/editorial"], SkillCatalogue.ConflictsOf(installed, "design/playful"));
    }

    internal static InstalledSkillPackage Package(string id, string version = "1.0.0",
        IReadOnlyList<string>? roles = null, IReadOnlyList<SkillRequirementV1>? requires = null,
        IReadOnlyList<string>? conflictsWith = null, string kind = "area-best-practice", string text = "skill text",
        IReadOnlyList<string>? paths = null) =>
        new(id.Replace('/', '-'), new SkillSidecarV1(1, id, version, kind, "developer", roles ?? ["developer"],
                new([new(paths ?? ["**/*.cs"])], ["coding", "concept"]), [], Requires: requires,
                ConflictsWith: conflictsWith),
            text, text, null);
}
