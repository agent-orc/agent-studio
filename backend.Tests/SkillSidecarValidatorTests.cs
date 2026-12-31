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
    [InlineData("operator", "operations-warden", "2.0.0")]
    [InlineData("task-api", "queue-keeper", "1.0.0")]
    public void Reads_installed_task_procedure_sidecars(string folder, string owner, string version)
    {
        var package = Assert.Single(AgentStudio.Runner.RunSkillSelector.InstalledPackages(),
            entry => entry.Package == folder);
        Assert.Null(package.Error);
        var skill = Assert.IsType<SkillSidecarV1>(package.Sidecar);

        Assert.Equal(($"studio/{folder}", version, "task-procedure", owner),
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
    [Trait("Category", "Guard")]
    [InlineData(2, """{"anyOf":[],"modes":[],"sessions":["report","investigation","alarm","trigger","manual"]}""", true)]
    [InlineData(2, """{"anyOf":[{"paths":["**"]}],"modes":["coding"],"sessions":["report"]}""", true)]
    [InlineData(2, """{"anyOf":[{"paths":["**"]}],"modes":["coding"]}""", true)]
    [InlineData(2, """{"anyOf":[],"modes":[],"sessions":[]}""", false)]
    [InlineData(2, """{"anyOf":[],"modes":["coding"]}""", false)]
    [InlineData(2, """{"anyOf":[{"paths":["**"]}],"modes":[]}""", false)]
    [InlineData(2, """{"anyOf":[],"modes":[],"sessions":["report","report"]}""", false)]
    [InlineData(2, """{"anyOf":[],"modes":[],"sessions":["chat"]}""", false)]
    [InlineData(2, """{"anyOf":[],"modes":[],"sessions":null}""", false)]
    [InlineData(2, """{"anyOf":[],"modes":["unknown"],"sessions":["manual"]}""", false)]
    [InlineData(2, """{"anyOf":[{"paths":[]}],"modes":[],"sessions":["manual"]}""", false)]
    [InlineData(1, """{"anyOf":[{"paths":["**"]}],"modes":["coding"],"sessions":["report"]}""", false)]
    [InlineData(3, """{"anyOf":[{"paths":["**"]}],"modes":["coding"]}""", false)]
    public void Schema_and_reader_agree_on_session_triggers(int version, string triggers, bool accepted)
    {
        var json = JsonNode.Parse(ValidSidecar)!;
        json["schemaVersion"] = version;
        json["triggers"] = JsonNode.Parse(triggers);
        var text = json.ToJsonString();
        using var schema = Schema();
        using var document = JsonDocument.Parse(text);
        Assert.Equal(accepted, JsonSchemaSubsetValidator.Validate(schema.RootElement, document.RootElement).Count == 0);
        if (!accepted)
        {
            Assert.Throws<JsonException>(() => SkillSidecarValidator.Parse(text));
            return;
        }

        var sidecar = SkillSidecarValidator.Parse(text);
        Assert.Equal(version, sidecar.SchemaVersion);
        Assert.Equal(json["triggers"]!["sessions"]?.Deserialize<string[]>(), sidecar.Triggers.Sessions);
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
    [Fact]
    [Trait("Category", "Guard")]
    public void Every_installed_sidecar_validates_against_the_schema_and_the_validator()
    {
        using var schema = Schema();
        var files = Directory.GetFiles(Path.Combine(RepoRoot(), ".agents", "skills"), "skill.json", SearchOption.AllDirectories)
            .Where(file => Path.GetDirectoryName(Path.GetDirectoryName(file)) == Path.Combine(RepoRoot(), ".agents", "skills"))
            .Order(StringComparer.Ordinal).ToArray();

        Assert.Contains(files, file => file.EndsWith(Path.Combine("design-playful", "skill.json"), StringComparison.Ordinal));
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            using var document = JsonDocument.Parse(text);
            var errors = JsonSchemaSubsetValidator.Validate(schema.RootElement, document.RootElement);
            Assert.True(errors.Count == 0, $"{file}:\n  " + string.Join("\n  ", errors));
            SkillSidecarValidator.Parse(text);
        }
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("design-editorial", "design/playful")]
    [InlineData("design-playful", "design/editorial")]
    public void Design_directions_declare_each_other_as_conflicting(string folder, string other)
    {
        var skill = SkillSidecarValidator.Parse(File.ReadAllText(Path.Combine(RepoRoot(), ".agents", "skills", folder, "skill.json")));

        Assert.Equal("1.1.0", skill.Version);
        Assert.Equal([other], skill.ConflictingSkills);
        Assert.Empty(skill.RequiredSkills);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Reads_relations_and_treats_absent_relations_as_empty()
    {
        Assert.Null(SkillSidecarValidator.Parse(ValidSidecar).Requires);
        Assert.Empty(SkillSidecarValidator.Parse(ValidSidecar).RequiredSkills);
        Assert.Empty(SkillSidecarValidator.Parse(ValidSidecar).ConflictingSkills);

        var json = JsonNode.Parse(ValidSidecar)!;
        json["requires"] = JsonNode.Parse("""[{ "id": "studio/core", "version": "^1.2 || >= 2.0.0 <3" }]""");
        json["conflictsWith"] = JsonNode.Parse("""["design/playful"]""");
        using var schema = Schema();
        using var document = JsonDocument.Parse(json.ToJsonString());
        Assert.Empty(JsonSchemaSubsetValidator.Validate(schema.RootElement, document.RootElement));

        var skill = SkillSidecarValidator.Parse(json.ToJsonString());
        Assert.Equal(new SkillRequirementV1("studio/core", "^1.2 || >= 2.0.0 <3"), Assert.Single(skill.RequiredSkills));
        Assert.Equal(["design/playful"], skill.ConflictingSkills);
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("requires", """[{ "version": "^1.0.0" }]""")]
    [InlineData("requires", """[{ "id": "studio/core" }]""")]
    [InlineData("requires", """[{ "id": "core", "version": "^1.0.0" }]""")]
    [InlineData("requires", """[{ "id": "studio/core", "version": "one" }]""")]
    [InlineData("requires", """[{ "id": "studio/core", "version": "^1.0.0", "optional": true }]""")]
    [InlineData("requires", """["studio/core"]""")]
    [InlineData("requires", "null")]
    [InlineData("conflictsWith", """["playful"]""")]
    [InlineData("conflictsWith", """["design/Playful"]""")]
    [InlineData("conflictsWith", """["design/playful", "design/playful"]""")]
    [InlineData("conflictsWith", """[{ "id": "design/playful" }]""")]
    [InlineData("conflictsWith", "null")]
    [InlineData("replaces", """["studio/old"]""")]
    public void Validator_and_schema_reject_malformed_relations_and_unknown_fields(string field, string value)
    {
        var json = JsonNode.Parse(ValidSidecar)!;
        json[field] = JsonNode.Parse(value);

        Assert.Throws<JsonException>(() => SkillSidecarValidator.Parse(json.ToJsonString()));
        using var schema = Schema();
        using var document = JsonDocument.Parse(json.ToJsonString());
        Assert.NotEmpty(JsonSchemaSubsetValidator.Validate(schema.RootElement, document.RootElement));
    }

    [Theory]
    [InlineData("""[{ "id": "studio/design", "version": "^1.0.0" }]""", null, "requires[0].id")]
    [InlineData("""[{ "id": "studio/core", "version": "^1.0.0" }, { "id": "studio/core", "version": "^2.0.0" }]""", null, "requires[1].id")]
    [InlineData(null, """["studio/design"]""", "conflictsWith")]
    [InlineData("""[{ "id": "studio/core", "version": "^1.0.0" }]""", """["studio/core"]""", "conflictsWith")]
    public void Validator_rejects_relations_on_the_skill_itself_or_contradicting_each_other(
        string? requires, string? conflicts, string field)
    {
        var json = JsonNode.Parse(ValidSidecar)!;
        if (requires is not null) json["requires"] = JsonNode.Parse(requires);
        if (conflicts is not null) json["conflictsWith"] = JsonNode.Parse(conflicts);

        Assert.Contains(field, Assert.Throws<JsonException>(() => SkillSidecarValidator.Parse(json.ToJsonString())).Message);
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("^1.0.0")]
    [InlineData("~ 1.2")]
    [InlineData("1.x")]
    [InlineData("*")]
    [InlineData(">=1.0.0 <2.0.0-0")]
    [InlineData("1.0.0 - 2")]
    [InlineData("^1.0.0 || ^2.0.0")]
    [InlineData("=1.0.0-rc.1+build.5")]
    [InlineData("^1")]
    [InlineData("1.0")]
    [InlineData("")]
    [InlineData("^1.0.0 ||")]
    [InlineData("1.x.2")]
    [InlineData("1.0-rc.1")]
    [InlineData("v1.0.0")]
    [InlineData("^01.0.0")]
    [InlineData("1.0.0 -2.0.0")]
    public void Schema_range_pattern_matches_the_role_declaration_grammar(string range)
    {
        using var schema = Schema();
        var json = JsonNode.Parse(ValidSidecar)!;
        json["requires"] = new JsonArray(new JsonObject { ["id"] = "studio/core", ["version"] = range });
        using var document = JsonDocument.Parse(json.ToJsonString());

        var schemaAccepts = JsonSchemaSubsetValidator.Validate(schema.RootElement, document.RootElement).Count == 0;
        Assert.Equal(RoleSkillValidator.IsRange(range), schemaAccepts);
    }

    [Theory]
    [InlineData("^1.0.0", "1.4.2", true)]
    [InlineData("^1.0.0", "2.0.0", false)]
    [InlineData("^1.0.0", "2.0.0-rc.1", false)]
    [InlineData("^1.0.0", "1.1.0-rc.1", false)]
    [InlineData("^1.1.0-rc.1", "1.1.0-rc.2", true)]
    [InlineData("^1.1.0-rc.1", "1.1.0", true)]
    [InlineData("^0.2.3", "0.2.9", true)]
    [InlineData("^0.2.3", "0.3.0", false)]
    [InlineData("^0.0.3", "0.0.4", false)]
    [InlineData("^0.x", "0.9.0", true)]
    [InlineData("~1.2.3", "1.2.9", true)]
    [InlineData("~1.2.3", "1.3.0", false)]
    [InlineData("~1", "1.9.0", true)]
    [InlineData("1.x", "1.9.9", true)]
    [InlineData("1.x", "2.0.0", false)]
    [InlineData("1.0.0", "1.0.0+build.1", true)]
    [InlineData("1.0.0", "1.0.1", false)]
    [InlineData("*", "7.0.0", true)]
    [InlineData("*", "7.0.0-rc.1", false)]
    [InlineData(">1.2", "1.2.9", false)]
    [InlineData(">1.2", "1.3.0", true)]
    [InlineData("<=1.2", "1.2.9", true)]
    [InlineData("<1.2", "1.2.0-rc.1", false)]
    [InlineData("< *", "0.0.0", false)]
    [InlineData(">= 1.0.0 < 1.1.0", "1.0.5", true)]
    [InlineData("1.0.0 - 1.2", "1.2.7", true)]
    [InlineData("1.0.0 - 1.2", "1.3.0", false)]
    [InlineData("^2.0.0 || ~1.1.0", "1.1.4", true)]
    [InlineData("^2.0.0 || ~1.1.0", "1.2.0", false)]
    [InlineData("^1.0.0", "1.0", false)]
    [InlineData("not a range", "1.0.0", false)]
    public void Version_ranges_follow_the_role_declaration_semantics(string range, string version, bool expected) =>
        Assert.Equal(expected, SkillVersionRange.Satisfies(range, version));

    private static JsonDocument Schema() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "docs", "app", "schemas", "skill-sidecar.schema.json")));

    private static string RepoRoot() => AgentStudio.TestSupport.RepositoryRoot.Find();
}
