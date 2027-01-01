using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.TeamMembers;
using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>The same fixtures run against the historical source build and today's binary.</summary>
public sealed class RuntimeAssetMatrixTests : IDisposable
{
#if HISTORICAL_ASSET_READER
    private static readonly bool Historical = true;
#else
    private static readonly bool Historical = false;
#endif
    private readonly TempWorkspace _work = new("asset-matrix");
    private readonly string _fixtures = Path.Combine(RepositoryRoot.Find(), "backend.Tests/Fixtures/runtime-assets");

    public void Dispose() => _work.Dispose();

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public void Project_checkout_preserves_declared_commands(int major, bool extended)
    {
        var dir = _work.Directory(".agent-studio");
        File.WriteAllText(Path.Combine(dir, "prepare"), "true");
        var yaml = $"schemaVersion: {major}\nstack: [shell]\ncommands:\n  prepare: .agent-studio/prepare\n  test: [run-tests]\n";
        if (major == 2) yaml += "project:\n  id: sample\n";
        if (extended) yaml += "requiredCapabilities: [project.commands]\nextensions:\n  commands: [ignored]\n";
        File.WriteAllText(Path.Combine(dir, "project.yml"), yaml);

        var result = ProjectDefinitionReader.ReadWorkspace(_work.Path);
        if (Historical && extended)
        {
            Assert.Null(result.Definition);
            Assert.Contains(result.Issues, i => i.Path == "requiredCapabilities" && i.Code == "unknown-field");
        }
        else Assert.Equal(["run-tests"], result.Definition!.Commands.Test);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Quality_checkout_applies_only_named_step_overrides(bool extended)
    {
        var policy = new JsonObject
        {
            ["$schema"] = QualityAnalysisPolicyFiles.SchemaId,
            ["schemaVersion"] = 1,
            ["steps"] = new JsonObject { [PipelineCatalogue.QualitySecurityStepId] = new JsonObject { ["enabled"] = false } },
        };
        if (extended)
        {
            policy["requiredCapabilities"] = new JsonArray("quality.step-overrides");
            policy["extensions"] = new JsonObject { ["steps"] = "display only" };
        }
        File.WriteAllText(Path.Combine(_work.Directory(".quality"), "agent-studio.json"), policy.ToJsonString());

        QualityAnalysisSelection Read() => QualityAnalysisPolicy.Resolve(_work.Path, ["backend/Subject.cs"]);
        if (Historical && extended) Assert.Throws<InvalidDataException>(Read);
        else
        {
            var selection = Read();
            Assert.DoesNotContain(PipelineCatalogue.QualitySecurityStepId, selection.EnabledSteps);
            Assert.Contains(PipelineCatalogue.QualityDotNetRulesStepId, selection.EnabledSteps);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Catalogue_admission_preserves_installed_authority(bool extended)
    {
        var installed = new TeamMemberCatalogue().Find("operations-warden")!;
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(_fixtures, "operations-warden.team-member.json")))!.AsObject();
        var original = TeamMemberDescriptorJson.Parse(json.ToJsonString());
        if (extended)
        {
            json["requiredCapabilities"] = new JsonArray("team-member.operations");
            json["extensions"] = new JsonObject { ["operations"] = new JsonArray("additional.grant") };
        }
        TeamMemberCatalogue Read() => new([TeamMemberDescriptorJson.Parse(json.ToJsonString())]);
        if (Historical && extended) Assert.Throws<JsonException>(Read);
        else
        {
            var entry = Read().Find("operations-warden")!;
            Assert.Equal(original.Operations, entry.Descriptor.Operations);
            Assert.Equal(installed.Digest, new TeamMemberCatalogue().Find("operations-warden")!.Digest);
            Assert.Equal(extended, entry.Digest != TeamMemberDescriptorDigest.Compute(original));
        }
    }

    [Theory]
    [InlineData("review-legacy.json", false, false)]
    [InlineData("review-required.json", false, true)]
    [InlineData("review-required.json", true, true)]
    public void Fixed_review_reads_the_historical_policy_blobs(string fixture, bool envelope, bool requiresProof)
    {
        var dir = _work.Directory(".agent-studio");
        File.Copy(Path.Combine(_fixtures, "project.yml"), Path.Combine(dir, "project.yml"));
        File.WriteAllText(Path.Combine(dir, "prepare"), "true");
        var rows = File.ReadAllText(Path.Combine(_fixtures, fixture));
        var policy = envelope ? $$"""
            {"schemaVersion":2,"requiredCapabilities":["review.required-classes"],
             "extensions":{"requiredClasses":["Info.Only"]},"checks":{{rows}}}
            """ : rows;
        File.WriteAllText(Path.Combine(dir, "review-base.json"), policy);

        var declared = VerifyCommandPlanner.Plan(_work.Path, null);
        Assert.Equal(VerifyPlan.SourceProjectDefinition, declared.Source);
        StagedVerifyPlan Read() => PerCardVerifyPlanner.WithReviewBase(_work.Path, declared,
            new StagedVerifyPlan([], new TestSelectionAudit()), ["backend/Subject.cs"]);
        if (Historical && requiresProof)
        {
            var error = Assert.Throws<JsonException>(Read);
            Assert.Equal(envelope ? "$" : "$[0].requiredClasses", error.Path);
            return;
        }
        var plan = Read();
        Assert.Contains(plan.Commands, command => command.Command.Contains("Category=ReviewBase", StringComparison.Ordinal));
#if !HISTORICAL_ASSET_READER
        if (requiresProof)
        {
            var proof = Assert.Single(plan.Commands, command => command.RequiredTests is not null).RequiredTests!;
            Assert.Equal(JsonNode.Parse(rows)![0]!["requiredClasses"]!.Deserialize<string[]>(), proof.Classes);
            Assert.NotNull(ReviewRequiredTestPolicy.Missing(proof, null, 0, null));
        }
        else Assert.DoesNotContain(plan.Commands, command => command.RequiredTests is not null);
#endif
    }
}
