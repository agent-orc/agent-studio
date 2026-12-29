using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5654: which fields of a newer role revision are knowledge and which need the Owner.</summary>
public sealed class TeamMemberRoleChangesTests
{
    private static readonly TeamMemberDescriptorV1 Role = new TeamMemberCatalogue().Find("operations-warden")!.Descriptor with
    {
        Skills = [new("skill", "restore-check", "^1.0.0"), new("prompt", "warden-brief", "^2.0.0")],
    };

    [Fact]
    public void Text_and_the_version_of_a_declared_skill_are_knowledge()
    {
        var change = TeamMemberRoleChanges.Compare(Role, Role with
        {
            Revision = "2099.1.1", Title = "Recovery warden", Charter = "Watch the backups first.",
            Skills = [Role.Skills![0] with { Version = "^1.1.0" }, Role.Skills[1]],
        });

        Assert.Equal(TeamMemberRoleChanges.Knowledge, change.Kind);
        Assert.Equal(["title", "charter", "skills.restore-check.version"], change.Fields.Select(field => field.Field));
        Assert.Equal(("^1.0.0", "^1.1.0"), ((string)change.Fields[2].From!, (string)change.Fields[2].To!));
    }

    [Fact]
    public void A_revision_number_alone_changes_no_field()
    {
        var change = TeamMemberRoleChanges.Compare(Role, Role with { Revision = "2099.1.1" });
        Assert.Equal((TeamMemberRoleChanges.Knowledge, 0), (change.Kind, change.Fields.Count));
    }

    [Theory]
    [InlineData("2026.12.9", "2026.12.10", TeamMemberRoleChanges.Newer)]
    [InlineData("2026.9.4", "2026.12.1", TeamMemberRoleChanges.Newer)]
    [InlineData("2026.12.7", "2027.1.1", TeamMemberRoleChanges.Newer)]
    [InlineData("2026.12.10", "2026.12.9", TeamMemberRoleChanges.Older)]
    [InlineData("2027.1.1", "2026.12.7", TeamMemberRoleChanges.Older)]
    [InlineData("2026.12.5", "2026.12.5", TeamMemberRoleChanges.UnknownOrder)]
    [InlineData("night-build", "2026.12.5", TeamMemberRoleChanges.UnknownOrder)]
    [InlineData("2026.12.5", "2026.12.99999999999", TeamMemberRoleChanges.UnknownOrder)]
    [InlineData(null, "2026.12.5", TeamMemberRoleChanges.UnknownOrder)]
    public void Revisions_are_ordered_by_year_month_and_sequence(string? current, string next, string order)
        => Assert.Equal(order, TeamMemberRoleChanges.Order(current, next));

    public static TheoryData<string, string, string, string> OwnerChanges => new()
    {
        { "operations", """["observe"]""", """["observe","cards.create"]""", "operations" },
        { "budget", """{"tokensPerWeek":40000,"sessionsPerWeek":7}""", """{"tokensPerWeek":60000,"sessionsPerWeek":7}""", "budget.tokensPerWeek" },
        { "budget", """{"tokensPerWeek":60000}""", """{"tokensPerWeek":40000}""", "budget.tokensPerWeek" },
        { "scope", """{"projects":["*"],"areas":["tests.gaps"]}""", """{"projects":["*"],"areas":["tests.gaps","repository.root"]}""", "scope.areas" },
        { "attributes", """{"autonomy":"A1","riskAppetite":"low"}""", """{"autonomy":"A2","riskAppetite":"low"}""", "attributes.autonomy" },
        { "attributes", """{"autonomy":"A1","riskAppetite":"low"}""", """{"autonomy":"A1","riskAppetite":"high"}""", "attributes.riskAppetite" },
        { "attributes", """{"focus":{"bugs":60,"tests":40}}""", """{"focus":{"bugs":50,"tests":50}}""", "attributes.focus" },
        { "startsActive", "null", "true", "startsActive" },
        { "alarms", "null", """["backup.failed"]""", "alarms" },
        { "skills", """[{"kind":"skill","id":"a","version":"^1.0.0"}]""",
            """[{"kind":"skill","id":"a","version":"^1.0.0"},{"kind":"skill","id":"b","version":"^1.0.0"}]""", "skills" },
        { "skills", """[{"kind":"skill","id":"a","version":"^1.0.0"}]""", "null", "skills" },
        { "skills", """[{"kind":"skill","id":"a","version":"^1.0.0"}]""",
            """[{"kind":"tool","id":"a","version":"^1.0.0"}]""", "skills.a.kind" },
        { "extensions", "null", """{"mailbox":"read"}""", "extensions.mailbox" },
        { "fieldAddedLater", "null", "\"anything\"", "fieldAddedLater" },
    };

    [Theory]
    [MemberData(nameof(OwnerChanges))]
    public void Everything_else_needs_the_owner_and_is_named(string field, string before, string after, string changed)
    {
        JsonObject Descriptor(string value, string charter)
        {
            var json = JsonSerializer.SerializeToNode(Role, TeamMemberDescriptorJson.Options)!.AsObject();
            json["charter"] = charter;
            if (JsonNode.Parse(value) is { } node) json[field] = node;
            else json.Remove(field);
            return json;
        }

        var alone = TeamMemberRoleChanges.Compare(Descriptor(before, "Same."), Descriptor(after, "Same."));
        Assert.Equal((TeamMemberRoleChanges.NeedsOwner, changed), (alone.Kind, Assert.Single(alone.Fields).Field));

        // Together with new text the whole revision waits, and only the cause is named.
        var both = TeamMemberRoleChanges.Compare(Descriptor(before, "Old text."), Descriptor(after, "New text."));
        Assert.Equal((TeamMemberRoleChanges.NeedsOwner, changed), (both.Kind, Assert.Single(both.Fields).Field));
    }

    [Fact]
    public void Every_field_of_the_descriptor_except_the_allowlist_needs_the_owner()
    {
        var json = JsonSerializer.SerializeToNode(Role, TeamMemberDescriptorJson.Options)!.AsObject();
        var knowledge = new List<string>();
        foreach (var name in json.Select(pair => pair.Key).Where(name => name is not ("revision" or "skills")).ToArray())
        {
            var next = json.DeepClone().AsObject();
            next[name] = "changed";
            if (TeamMemberRoleChanges.Compare(json, next).Kind == TeamMemberRoleChanges.Knowledge) knowledge.Add(name);
        }
        Assert.Equal(["title", "charter"], knowledge);
    }

    [Fact]
    public void A_changed_field_carries_both_values()
    {
        var change = TeamMemberRoleChanges.Compare(Role with { Budget = Role.Budget with { TokensPerWeek = 40_000 } },
            Role with { Budget = Role.Budget with { TokensPerWeek = 60_000 } });
        var field = Assert.Single(change.Fields);
        Assert.Equal((40_000, 60_000), ((int)field.From!, (int)field.To!));
    }
}
