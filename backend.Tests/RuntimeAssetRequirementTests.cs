using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.TeamMembers;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

public sealed class RuntimeAssetRequirementTests
{
    [Theory]
    [InlineData("requiredCapabilities: [future.permission]", "requiredCapabilities[0]")]
    [InlineData("requiredCapabilities:\n  - project.commands\n    future: true", "requiredCapabilities")]
    [InlineData("requiredCapabilities: []\nrequiredCapabilities: [future.permission]", "requiredCapabilities")]
    [InlineData("requiredCapabilities: [project.commands, '']", "requiredCapabilities[1]")]
    [InlineData("extensions: true", "extensions")]
    public void Project_requirements_cannot_be_dropped(string fields, string path)
    {
        var yaml = "schemaVersion: 1\nstack: [shell]\ncommands:\n  prepare: prepare\n" + fields;
        var read = ProjectDefinitionReader.Parse(yaml);
        Assert.Null(read.Definition);
        var issue = Assert.Single(read.Issues);
        Assert.Equal(path, issue.Path);
        Assert.NotNull(issue.Line);
    }

    [Theory]
    [InlineData("""{"schemaVersion":3,"checks":[]}""", "$.schemaVersion")]
    [InlineData("""{"schemaVersion":2,"requiredCapabilities":["future.proof"],"checks":[]}""", "requiredCapabilities[0]")]
    [InlineData("""{"schemaVersion":2,"requiredCapabilities":null,"checks":[]}""", "requiredCapabilities")]
    [InlineData("""{"schemaVersion":2,"receipts":[],"checks":[]}""", "$.receipts")]
    public void Review_reports_unknown_proof_without_issuing_fixed_checks(string json, string field)
    {
        using var work = new TempWorkspace("asset-proof");
        File.WriteAllText(Path.Combine(work.Directory(".agent-studio"), "review-base.json"), json);
        var warnings = new List<ReviewBaseChecks.Warning>();
        var plan = PerCardVerifyPlanner.WithReviewBase(work.Path,
            new VerifyPlan([], VerifyPlan.SourceProjectDefinition), new StagedVerifyPlan([], new TestSelectionAudit()),
            ["Subject.cs"], warnings: warnings);
        Assert.Empty(plan.Commands);
        var warning = Assert.Single(warnings);
        Assert.True(warning.Unreadable);
        Assert.Contains(RuntimeAssetContracts.ReviewPath, warning.Message);
        Assert.Contains(field, warning.Message);
    }

    [Fact]
    public void Existing_teamMembers_round_trip_through_workspace_json_without_new_fields()
    {
        var installed = new TeamMemberCatalogue().Find("operations-warden")!;
        var json = JsonSerializer.Serialize(installed.Descriptor, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var written = JsonDocument.Parse(json);
        Assert.False(written.RootElement.TryGetProperty("requiredCapabilities", out _));
        Assert.False(written.RootElement.TryGetProperty("extensions", out _));
        Assert.Equal(installed.Digest, TeamMemberDescriptorDigest.Compute(TeamMemberDescriptorJson.Parse(json)));
    }

    [Fact]
    public void Unknown_teamMember_authority_stops_catalogue_admission()
    {
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(RepositoryRoot.Find(),
            "backend.Tests/Fixtures/runtime-assets/operations-warden.team-member.json")))!.AsObject();
        json["requiredCapabilities"] = new JsonArray("future.grant");
        var error = Assert.Throws<InvalidOperationException>(() => new TeamMemberCatalogue([TeamMemberDescriptorJson.Parse(json.ToJsonString())]));
        Assert.Contains("requiredCapabilities[0]", error.Message);
        Assert.Contains("future.grant", error.Message);
        Assert.Contains("operations-warden", error.Message);

        json["requiredCapabilities"] = null;
        Assert.Throws<JsonException>(() => TeamMemberDescriptorJson.Parse(json.ToJsonString()));
    }
}
