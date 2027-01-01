using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TestSupport;
using AgentStudio.WorkApps;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5177: the work app validator accepts the shipped template and examples, accepts a
/// German-field app after mapping, and rejects broken apps with a message. The examples also
/// match <c>docs/app/schemas/work-app.schema.json</c>, so validator and schema stay aligned.
/// </summary>
public sealed class WorkAppValidatorTests : IDisposable
{
    // clock-independent: the dates are fixture content of work apps and are never compared with now.
    private static readonly string Root = RepositoryRoot.Find();
    private static readonly string TemplatePath = Path.Combine(Root, "docs", "app", "templates", "work-app", "work-app.v1.html");
    private static readonly string ExamplePath = Path.Combine(Root, "docs", "guides", "work-apps", "example-coding-chat.html");
    private static readonly string GermanPath = Path.Combine(Root, "backend.Tests", "Fixtures", "work-apps", "german-fields.html");
    private readonly TempWorkspace _workspace = new("atp-work-app");

    public void Dispose() => _workspace.Dispose();

    private static string Example() => File.ReadAllText(ExamplePath);

    [Fact]
    [Trait("Category", "Guard")]
    public void English_example_and_template_are_accepted_without_findings()
    {
        foreach (var path in new[] { TemplatePath, ExamplePath })
        {
            var result = WorkAppValidator.Validate(File.ReadAllText(path));
            Assert.True(result.Valid, $"{path}: {string.Join("; ", result.Errors.Select(issue => issue.Message))}");
            Assert.Empty(result.Warnings);
            Assert.Equal(WorkAppValidator.SupportedEngine, result.EngineVersion);
        }
    }

    [Fact]
    public void German_field_app_is_accepted_after_mapping_to_the_english_schema()
    {
        var result = WorkAppValidator.Validate(File.ReadAllText(GermanPath));

        Assert.True(result.Valid, string.Join("; ", result.Errors.Select(issue => issue.Message)));
        Assert.Equal(["missing-engine-marker"], result.Warnings.Select(issue => issue.Code));
        var state = result.State!;
        Assert.Equal("Deploy", (string?)state["title"]);
        Assert.Equal("waiting", (string?)state["status"]);
        Assert.Equal("2026-12-19T17:05:00Z", (string?)state["updatedAt"]);
        Assert.Equal("Owner entscheidet D1.", (string?)state["nextStep"]);
        Assert.Equal("https://stage.studio.example/", (string?)state["studioUrl"]);
        Assert.Equal("3", (string?)state["metrics"]![0]!["value"]);
        Assert.Equal("warn", (string?)state["metrics"]![0]!["tone"]);
        Assert.Equal("good", (string?)state["metrics"]![1]!["tone"]);
        Assert.Equal("Gate gruen", (string?)state["cards"]![0]!["note"]);
        Assert.Equal("done", (string?)state["checklist"]![0]!["status"]);
        Assert.Equal("Backup der Stage-Daten", (string?)state["checklist"]![0]!["what"]);
        Assert.Equal("Deploy heute Abend oder morgen frueh?", (string?)state["decisions"]![0]!["question"]);
        Assert.Null(state["decisions"]![0]!["choice"]);
        Assert.Equal(2, state["checks"]!.AsArray().Count);
        Assert.Equal("Deploy starten", (string?)state["prompts"]![0]!["title"]);
        Assert.Equal("Angelegt.", (string?)state["log"]![0]!["what"]);
        Assert.Equal("2026-12-19T17:05:00Z", (string?)state["log"]![0]!["at"]);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_accepted_data_block_matches_the_published_schema()
    {
        using var schema = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(Root, "docs", "app", "schemas", "work-app.schema.json")));
        foreach (var path in new[] { TemplatePath, ExamplePath, GermanPath })
        {
            var state = WorkAppValidator.Validate(File.ReadAllText(path)).State!;
            using var instance = JsonDocument.Parse(state.ToJsonString());
            Assert.Empty(JsonSchemaSubsetValidator.Validate(schema.RootElement, instance.RootElement));
        }
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Missing_required_field_is_rejected_with_its_name()
    {
        var html = Regex.Replace(Example(), "\\s*\"question\": \"How does a chat turn[^\"]*\",", "");

        var result = WorkAppValidator.Validate(html);

        Assert.False(result.Valid);
        var issue = Assert.Single(result.Errors);
        Assert.Equal("missing-field", issue.Code);
        Assert.Contains("'question'", issue.Message);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Duplicate_reference_id_in_the_data_block_is_rejected()
    {
        var html = Example().Replace("\"id\": \"E2\"", "\"id\": \"E1\"");

        var result = WorkAppValidator.Validate(html);

        var issue = Assert.Single(result.Errors);
        Assert.Equal("duplicate-reference-id", issue.Code);
        Assert.Contains("'E1'", issue.Message);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Duplicate_reference_id_in_the_html_is_rejected()
    {
        var html = Example().Replace("data-ref=\"A1\"", "data-ref=\"A1\"></article><article data-ref=\"A1\"");

        var issue = Assert.Single(WorkAppValidator.Validate(html).Errors);

        Assert.Equal("duplicate-reference-id", issue.Code);
        Assert.Contains("'A1'", issue.Message);
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("<script src=\"https://cdn.example.com/app.js\"></script>", "<script src=")]
    [InlineData("<link rel=\"stylesheet\" href=\"https://fonts.example.com/css\">", "<link href=")]
    [InlineData("<img src=\"https://example.com/chart.png\" alt=\"\">", "<img src=")]
    [InlineData("<style>@import url(https://example.com/x.css);</style>", "@import")]
    [InlineData("<div style=\"background:url(https://example.com/bg.png)\"></div>", "url(https://example.com/bg.png")]
    [InlineData("<script>fetch('https://example.com/data.json');</script>", "fetch(")]
    public void External_load_is_rejected_with_what_it_loads(string addition, string expected)
    {
        var html = Example().Replace("</body>", addition + "\n</body>");

        var errors = WorkAppValidator.Validate(html).Errors;

        Assert.NotEmpty(errors);
        Assert.All(errors, issue => Assert.Equal("external-load", issue.Code));
        Assert.Contains(errors, issue => issue.Message.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Inline_data_urls_and_links_to_other_pages_are_not_loads()
    {
        var html = Example().Replace("</body>",
            "<img src=\"data:image/png;base64,iVBORw0KGgo=\" alt=\"\"><a href=\"https://example.com/\">Link</a>\n</body>");

        Assert.True(WorkAppValidator.Validate(html).Valid);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Broken_structure_is_rejected()
    {
        var example = Example();
        Assert.Equal(["missing-data-block"], Codes(example.Replace("id=\"app-state\"", "id=\"other\"")));
        Assert.Equal(["invalid-json"], Codes(example.Replace("\"id\": \"coding-chat\",", "\"id\": \"coding-chat\",,")));
        Assert.Equal(["invalid-field"], Codes(example.Replace("\"status\": \"waiting\"", "\"status\": \"paused\"")));
        Assert.Equal(["unsupported-engine"], Codes(example.Replace("content=\"1\"", "content=\"2\"")));
        Assert.Equal(["duplicate-tab"], Codes(example.Replace("</main>",
            "<section class=\"tab\" data-tab=\"analysis\" data-name=\"Again\"></section></main>")));
        Assert.Equal(["field-name-conflict"], Codes(example.Replace("\"id\": \"coding-chat\",",
            "\"id\": \"coding-chat\", \"titel\": \"Coding-Chat\",")));
        Assert.Equal(["too-large"], Codes(example.Replace("</body>",
            $"<!-- {new string('x', WorkAppValidator.MaxBytes)} --></body>")));
        Assert.Equal(["empty"], Codes(""));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Data_block_shape_errors_are_rejected()
    {
        var example = Example();
        var second = "<script type=\"application/json\" id=\"app-state\">{}</script></body>";
        Assert.Contains("duplicate-data-block", Codes(example.Replace("</body>", second)));
        Assert.Equal(["invalid-data-block"], Codes(example.Replace(
            "<script type=\"application/json\" id=\"app-state\">", "<script type=\"text/plain\" id=\"app-state\">")));
        Assert.Equal(["invalid-json"], Codes(Regex.Replace(example,
            "(<script type=\"application/json\" id=\"app-state\">).*?(</script>)", "$1[1, 2]$2", RegexOptions.Singleline)));
        Assert.Equal(["missing-field"], Codes(example.Replace("\"status\": \"waiting\"", "\"status\": null")));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Unknown_top_level_field_is_a_warning_and_stays_in_the_state()
    {
        var result = WorkAppValidator.Validate(Example().Replace("\"id\": \"coding-chat\",", "\"id\": \"coding-chat\", \"owner\": \"pm\","));

        Assert.True(result.Valid);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal("unknown-field", warning.Code);
        Assert.Contains("'owner'", warning.Message);
        Assert.Equal("pm", (string?)result.State!["owner"]);
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("<base href=\"https://example.com/\">", "<base>")]
    [InlineData("<meta http-equiv=\"refresh\" content=\"0; url=https://example.com/\">", "<meta>")]
    [InlineData("<svg><image href=\"https://example.com/a.png\"/></svg>", "<image href=")]
    public void Redirects_and_svg_loads_are_rejected(string addition, string expected)
    {
        var errors = WorkAppValidator.Validate(Example().Replace("</body>", addition + "</body>")).Errors;

        var issue = Assert.Single(errors);
        Assert.Equal("external-load", issue.Code);
        Assert.Contains(expected, issue.Message);
    }

    [Fact]
    public void Cli_reports_a_file_far_above_the_limit_without_reading_it()
    {
        var huge = Path.Combine(_workspace.Path, "huge.html");
        using (var stream = File.Create(huge)) stream.SetLength(WorkAppValidator.MaxBytes * 2L + 1);
        var output = new StringWriter();

        Assert.Equal(1, WorkAppCommand.Run(["validate", huge], output, new StringWriter()));
        Assert.Contains($"FAIL {huge}", output.ToString());
        Assert.Contains("error too-large", output.ToString());
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Example_carries_the_current_engine_of_the_template()
    {
        static string[] Engine(string html) => Regex.Matches(html, "<style>.*?</style>|<script>.*?</script>", RegexOptions.Singleline)
            .Select(match => match.Value).ToArray();

        Assert.Equal(Engine(File.ReadAllText(TemplatePath)), Engine(Example()));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Template_resource_is_the_repository_template()
    {
        Assert.Equal(File.ReadAllText(TemplatePath), WorkAppCommand.Template());
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Cli_validates_files_and_writes_the_template_only_to_a_new_file()
    {
        var broken = Path.Combine(_workspace.Path, "broken.html");
        File.WriteAllText(broken, Example().Replace("</body>", "<script src=\"https://cdn.example.com/a.js\"></script></body>"));
        var output = new StringWriter();
        var error = new StringWriter();

        Assert.Equal(0, WorkAppCommand.Run(["validate", ExamplePath, GermanPath], output, error));
        Assert.Contains($"OK {GermanPath}", output.ToString());
        Assert.Contains("warning missing-engine-marker", output.ToString());
        Assert.Equal(1, WorkAppCommand.Run(["validate", ExamplePath, broken], output, error));
        Assert.Contains($"FAIL {broken}", output.ToString());
        Assert.Contains("error external-load", output.ToString());
        Assert.Equal(2, WorkAppCommand.Run(["validate", Path.Combine(_workspace.Path, "missing.html")], output, error));
        Assert.Equal(2, WorkAppCommand.Run([], output, error));

        var created = Path.Combine(_workspace.Path, "new-app.html");
        Assert.Equal(0, WorkAppCommand.Run(["template", created], output, error));
        Assert.True(WorkAppValidator.Validate(File.ReadAllText(created)).Valid);
        Assert.Equal(2, WorkAppCommand.Run(["template", created], output, error));
        Assert.Contains("exists", error.ToString());
    }

    private static string[] Codes(string html) =>
        WorkAppValidator.Validate(html).Errors.Select(issue => issue.Code).Distinct().ToArray();
}
