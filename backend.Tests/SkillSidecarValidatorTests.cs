using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

public sealed class SkillSidecarValidatorTests
{
    private const string ValidSidecar = """
        {
          "schemaVersion": 1,
          "id": "studio/design",
          "version": "1.0.0-rc.1+build.2",
          "kind": "area-best-practice",
          "ownerRoleId": "design-lead",
          "roles": ["developer", "design-lead"],
          "triggers": {
            "anyOf": [
              { "paths": ["frontend/src/**/*.component.ts", "frontend/src/**/*.scss"] },
              { "paths": ["docs/quality/design/**"] }
            ],
            "modes": ["coding", "concept"]
          },
          "generatedFrom": "docs/quality/design/studio-design-rules.md",
          "deliveryFiles": ["references/rules.md"]
        }
        """;

    [Theory]
    [InlineData("operator", "operations-warden")]
    [InlineData("task-api", "queue-keeper")]
    public void Reads_installed_task_procedure_sidecars(string folder, string owner)
    {
        var package = Assert.Single(AgentStudio.Runner.RunSkillSelector.InstalledPackages(),
            entry => entry.Package == folder);
        Assert.Null(package.Error);
        var skill = Assert.IsType<SkillSidecarV1>(package.Sidecar);

        Assert.Equal(($"studio/{folder}", "1.0.0", "task-procedure", owner),
            (skill.Id, skill.Version, skill.Kind, skill.OwnerRoleId));
        Assert.Contains(owner, skill.Roles);
        Assert.Equal(["coding", "concept"], skill.Triggers.Modes);
        if (folder == "task-api")
            Assert.Equal(["references/endpoints.md", "references/known-pitfalls.md", "references/states.md"], skill.DeliveryFiles);
        else
            Assert.Empty(skill.DeliveryFiles);
    }

    [Fact]
    public void Reads_a_valid_sidecar()
    {
        var skill = SkillSidecarValidator.Parse(ValidSidecar);

        Assert.Equal("studio/design", skill.Id);
        Assert.Equal("design-lead", skill.OwnerRoleId);
        Assert.Equal(["developer", "design-lead"], skill.Roles);
        Assert.Equal(["coding", "concept"], skill.Triggers.Modes);
        Assert.Equal(2, skill.Triggers.AnyOf.Count);
        Assert.Equal("docs/quality/design/studio-design-rules.md", skill.GeneratedFrom);
        Assert.Equal("references/rules.md", Assert.Single(skill.DeliveryFiles));
    }

    [Theory]
    [InlineData("""{"anyOf":[],"modes":["coding"]}""", "triggers.anyOf")]
    [InlineData("""{"anyOf":[{"paths":[]}],"modes":["coding"]}""", "triggers.anyOf[0].paths")]
    [InlineData("""{"anyOf":[{"paths":["frontend/**"]}],"modes":[]}""", "triggers.modes")]
    [InlineData("""{"anyOf":[{"paths":["frontend/**"]}],"modes":["documentation"]}""", "triggers.modes")]
    public void Rejects_triggers_without_valid_paths_and_modes(string triggers, string field)
    {
        var json = JsonNode.Parse(ValidSidecar)!;
        json["triggers"] = JsonNode.Parse(triggers);

        Assert.Contains(field, Assert.Throws<JsonException>(() => SkillSidecarValidator.Parse(json.ToJsonString())).Message);
    }

    [Theory]
    [InlineData("../frontend/**")]
    [InlineData("/frontend/**")]
    [InlineData("frontend/[styles")]
    [InlineData("frontend/**.ts")]
    [InlineData("frontend\\*.ts")]
    public void Rejects_an_invalid_glob(string glob)
    {
        var json = JsonNode.Parse(ValidSidecar)!;
        json["triggers"]!["anyOf"]![0]!["paths"] = new JsonArray(JsonValue.Create(glob));
        var error = Assert.Throws<JsonException>(() => SkillSidecarValidator.Parse(json.ToJsonString()));
        Assert.Contains("triggers.anyOf[0].paths", error.Message);
    }

    [Fact]
    public void Rejects_duplicate_id_properties()
    {
        var json = ValidSidecar.Replace("\"id\": \"studio/design\",",
            "\"id\": \"studio/design\", \"id\": \"studio/dotnet\",", StringComparison.Ordinal);

        Assert.Throws<JsonException>(() => SkillSidecarValidator.Parse(json));
    }

    [Fact]
    public void Schema_version_requires_a_json_integer_and_generated_from_can_be_omitted()
    {
        var json = JsonNode.Parse(ValidSidecar)!.AsObject();
        json["schemaVersion"] = "1";
        Assert.Throws<JsonException>(() => SkillSidecarValidator.Parse(json.ToJsonString()));

        json["schemaVersion"] = 1;
        json["generatedFrom"] = null;
        Assert.Throws<JsonException>(() => SkillSidecarValidator.Parse(json.ToJsonString()));

        json.Remove("generatedFrom");
        Assert.Null(SkillSidecarValidator.Parse(json.ToJsonString()).GeneratedFrom);
    }

    [Theory]
    [InlineData("version", "^1.0.0")]
    [InlineData("version", "1.0.0-01")]
    [InlineData("kind", "procedure")]
    public void Rejects_invalid_package_metadata(string field, string value)
    {
        var json = JsonNode.Parse(ValidSidecar)!;
        json[field] = value;

        Assert.StartsWith(field, Assert.Throws<JsonException>(() => SkillSidecarValidator.Parse(json.ToJsonString())).Message);
    }
}
