using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5396: <c>GET /api/workbenches?view=brief</c>, the small document list of
/// the phone view, against a running Studio with 200 documents on disk, and the
/// pure rules behind it.
/// </summary>
// clock-independent: the brief list never compares a document date with the current time.
public sealed class WorkbenchBriefTests : IDisposable
{
    private const int DocumentCount = 200;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "workbench-brief-" + Guid.NewGuid().ToString("N"));

    public WorkbenchBriefTests() => Directory.CreateDirectory(Path.Combine(_root, "docs"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task Brief_list_of_200_documents_is_small_and_plain_and_the_full_answer_keeps_its_shape()
    {
        for (var index = 0; index < DocumentCount; index++) WriteDocument(index);
        var damaged = Directory.CreateDirectory(Path.Combine(_root, "docs", "damaged-document")).FullName;
        File.WriteAllText(Path.Combine(damaged, "workbench.json"), "{ not json");
        File.WriteAllText(Path.Combine(damaged, "index.html"), "<p>Text</p>");
        using var factory = Factory();
        using var http = factory.CreateClient();
        // The hosted warm-up is off in tests; a read request must not start git to fill the cache.
        factory.Services.GetRequiredService<WikiContentCache>().Preload("Project");

        using var response = await http.GetAsync("/api/workbenches?view=brief");
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.InRange(body.Length, 1, 60_000);
        using var brief = JsonDocument.Parse(body);
        Assert.Equal(DocumentCount, brief.RootElement.GetProperty("count").GetInt32());
        var project = Assert.Single(brief.RootElement.GetProperty("projects").EnumerateArray());
        Assert.Equal("Project", project.GetProperty("name").GetString());
        Assert.False(string.IsNullOrEmpty(project.GetProperty("id").GetString()));
        var documents = project.GetProperty("documents").EnumerateArray().ToList();
        Assert.Equal(DocumentCount, documents.Count);
        foreach (var document in documents)
        {
            Assert.Equal(["id", "key", "title", "kind", "updatedAt", "sentence", "minutes", "questions", "current"],
                document.EnumerateObject().Select(property => property.Name));
            foreach (var name in new[] { "title", "sentence" })
            {
                var text = document.GetProperty(name).GetString()!;
                Assert.DoesNotMatch(@"[*`#]|\]\(|\n|</?\w", text);
                Assert.InRange(text.Length, 1, WorkbenchBriefPolicy.SentenceLimit);
            }
        }
        var first = documents.Single(document => document.GetProperty("id").GetString() == "document-000-of-the-brief-list");
        Assert.Equal((2, 3, true), (first.GetProperty("questions").GetInt32(), first.GetProperty("minutes").GetInt32(),
            first.GetProperty("current").GetBoolean()));
        Assert.Equal("Document 000 explains the brief list", first.GetProperty("title").GetString());
        var history = documents.Single(document => document.GetProperty("id").GetString() == "document-001-of-the-brief-list");
        Assert.Equal((0, false), (history.GetProperty("questions").GetInt32(), history.GetProperty("current").GetBoolean()));

        Assert.Equal(Encoding.UTF8.GetString(body), await http.GetStringAsync("/api/workbenches?view=brief&project=Project"));

        // Without the parameter the route answers the full overview, decisions and history included.
        var full = await http.GetStringAsync("/api/workbenches");
        Assert.Equal(full, await http.GetStringAsync("/api/workbenches?view=other"));
        using var overview = JsonDocument.Parse(full);
        Assert.Equal(["projectName", "count", "currentCount", "historyCount", "items", "columns", "kinds", "unsetKindStates"],
            overview.RootElement.EnumerateObject().Select(property => property.Name));
        var item = overview.RootElement.GetProperty("items").EnumerateArray()
            .Select(row => row.GetProperty("workbench"))
            .Single(row => row.GetProperty("id").GetString() == "document-000-of-the-brief-list");
        Assert.Equal(2, item.GetProperty("decisionEntries").GetArrayLength());
        Assert.NotEqual(0, item.GetProperty("lifecycleHistory").GetArrayLength());
        Assert.Contains("**brief list**", item.GetProperty("summary").GetString());
        Assert.True(full.Length > body.Length * 3);
    }

    [Theory]
    [InlineData("The **phone** view shows `four` pages. More follows.", "The phone view shows four pages.")]
    [InlineData("# Goal\n\n- Read [the guide](docs/guide.md) first! Then start.", "Goal Read the guide first!")]
    [InlineData("On 9. August the team, e.g. Quinn, moved. Then it stopped.", "On 9. August the team, e.g. Quinn, moved.")]
    [InlineData("Keep file_name_x and _this_ word", "Keep file_name_x and this word")]
    [InlineData("<b>Bold</b> text with 3 < 4 &amp; more", "Bold text with 3 < 4 & more")]
    public void Sentence_is_the_first_plain_sentence(string summary, string expected) =>
        Assert.Equal(expected, WorkbenchBriefPolicy.Document(Item(summary: summary), "").Sentence);

    [Fact]
    public void Long_sentence_ends_at_a_word_within_the_limit()
    {
        var sentence = WorkbenchBriefPolicy.Document(Item(summary: string.Join(' ', Enumerable.Repeat("wording", 60))), "").Sentence;

        Assert.InRange(sentence.Length, 120, WorkbenchBriefPolicy.SentenceLimit);
        Assert.EndsWith("wording…", sentence);
    }

    [Fact]
    public void Reading_time_counts_only_visible_words()
    {
        var words = string.Join(' ', Enumerable.Repeat("word", 600));

        Assert.Equal(3, WorkbenchBriefPolicy.ReadingMinutes(
            $"<head><title>{words}</title></head><style>{words}</style><!-- <p> {words} --><header>x</header><p>{words}</p><script>{words}</script>", "html"));
        Assert.Equal(3, WorkbenchBriefPolicy.ReadingMinutes(words, "markdown"));
        Assert.Equal(1, WorkbenchBriefPolicy.ReadingMinutes("", "html"));
        Assert.Equal(3, WorkbenchBriefPolicy.ReadingMinutes($"<p>{words}</p><script>{words}", "html"));
        Assert.Equal(3, WorkbenchBriefPolicy.ReadingMinutes($"<p>{words}</p><unfinished {words}", "html"));
    }

    [Fact]
    public void Recorded_answers_and_settled_documents_leave_no_open_question()
    {
        const string page = "<div data-decision-id='a' data-decision-kind='single'><p data-option-id='x'>X</p></div>"
            + "<div data-decision-id='b' data-decision-kind='single'><p data-option-id='x'>X</p></div>";
        var pending = Item() with { OpenDecisionCount = 2 };
        var answered = pending with { RecordedResponses = [new WorkbenchDecisionResponse { DecisionId = "a", Kind = "single", SelectedOptionIds = ["x"] }] };

        Assert.Equal(2, WorkbenchBriefPolicy.OpenQuestions(pending, page));
        Assert.Equal(1, WorkbenchBriefPolicy.OpenQuestions(answered, page));
        Assert.Equal(0, WorkbenchBriefPolicy.OpenQuestions(pending with { Status = "decided" }, page));
        Assert.Equal(0, WorkbenchBriefPolicy.OpenQuestions(pending, "<p>The gate alone is no question.</p>"));
        Assert.Equal(0, WorkbenchBriefPolicy.OpenQuestions(pending with { OpenDecisionCount = 0 }, page));
        Assert.Equal(0, WorkbenchBriefPolicy.OpenQuestions(pending with { EntryFormat = "markdown" }, page));
    }

    [Theory]
    [InlineData("archive", "succeeded", 0)]
    [InlineData("rework", "pending", 2)]
    [InlineData("record-only", "succeeded", 2)]
    public void Only_a_completed_final_decision_closes_the_questions(string outcome, string state, int expected)
    {
        var decision = new WorkbenchDecisionProjection(outcome, state, "op", null, null, "", "", null, null, null, null, null, [], [],
            null, null, null, null, null, null);
        var item = Item() with { OpenDecisionCount = 2, Decision = decision, DecisionEntries = [Entry("D1", "one", "open"), Entry("D2", null, "open")] };

        Assert.Equal(expected, WorkbenchBriefPolicy.OpenQuestions(item, ""));
    }

    [Fact]
    public void Decision_entries_count_only_while_open_and_unanswered_by_either_id()
    {
        WorkbenchDecisionResponse Answer(string id, params string[] options) => new() { DecisionId = id, Kind = "single", SelectedOptionIds = [.. options] };
        var item = Item() with
        {
            OpenDecisionCount = 5,
            DecisionEntries = [Entry("D1", "one", "open"), Entry("D2", null, "open"), Entry("D3", null, "open"), Entry("D4", null, "decided"), Entry("D5", null, "assumed")],
            RecordedResponses = [Answer("one", "x"), Answer("D2", "x"), Answer("D3")],
        };

        Assert.Equal(1, WorkbenchBriefPolicy.OpenQuestions(item, ""));
    }

    private static DocumentDecisionEntry Entry(string id, string? decisionId, string status) => new(id, decisionId, "Title", null,
        new Dictionary<string, string>(), null, null, null, null, status, null, null, null, null, null, null, null);

    [Fact]
    public void Size_budget_shortens_history_before_current_documents()
    {
        var sentence = string.Join(' ', Enumerable.Repeat("wording", 14));
        WorkbenchBriefDocument Row(int index) => new($"document-{index:000}", $"AGT-W{index}",
            "A document title of a usual length for the list", "plan", new DateTime(2026, 12, 27, 9, 0, 0, DateTimeKind.Utc),
            sentence, 12, 2, Current: index % 2 == 0);

        var overview = WorkbenchBriefPolicy.Overview([new("PROJ-001", "Project", Enumerable.Range(0, 200).Select(Row).ToArray())]);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(overview, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Length;
        Assert.InRange(bytes, 1, 62_000); // The strict encoder escapes the ellipsis; the wire does not.
        var documents = overview.Projects[0].Documents;
        Assert.All(documents.Where(document => document.Current), document => Assert.Equal(sentence, document.Sentence));
        Assert.All(documents.Where(document => !document.Current), document => Assert.True(document.Sentence.Length < sentence.Length));
    }

    [Fact]
    public void Size_budget_leaves_short_sentences_alone_and_drops_all_when_titles_fill_it()
    {
        WorkbenchBriefProject Project(int titleLength) => new("PROJ-001", "Project", Enumerable.Range(0, 200).Select(index =>
            new WorkbenchBriefDocument($"d{index}", null, new string('t', titleLength), null, default, "One short sentence.", 1, 0, index % 2 == 0)).ToArray());

        Assert.All(WorkbenchBriefPolicy.Overview([Project(20)]).Projects[0].Documents, document => Assert.Equal("One short sentence.", document.Sentence));
        Assert.All(WorkbenchBriefPolicy.Overview([Project(400)]).Projects[0].Documents, document => Assert.Equal("", document.Sentence));
        Assert.Equal(0, WorkbenchBriefPolicy.Overview([]).Count);
    }

    private static WorkbenchListItem Item(string summary = "Summary.") => new("id", "Title", summary, "decision-pending", null,
        new DateTime(2026, 12, 27, 9, 0, 0, DateTimeKind.Utc), "docs/id/index.html", true, null, []);

    private void WriteDocument(int index)
    {
        var id = $"document-{index:000}-of-the-brief-list";
        var folder = Directory.CreateDirectory(Path.Combine(_root, "docs", id)).FullName;
        var history = index % 2 == 1;
        var entries = Enumerable.Range(1, 2).Select(number => new
        {
            id = $"D{number}", title = $"Question {number}", question = $"Which **way** is right for question {number}?",
            options = new Dictionary<string, string> { ["A"] = "The first way", ["B"] = "The second way" },
            recommended = "A", rationale = string.Join(' ', Enumerable.Repeat("reason", 40)),
        });
        File.WriteAllText(Path.Combine(folder, "workbench.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1, id, title = $"Document `{index:000}` explains the **brief list**",
            summary = $"## Goal\n\nThe **brief list** of [document {index}](index.html) carries `one` plain sentence that is long enough "
                + "to need a cut because it names every part of the page, every reader of the page and every reason for it. "
                + string.Join(' ', Enumerable.Repeat("More *detail* follows here.", 40)),
            status = history ? "documented" : "decision-pending", phase = history ? null : "decision-ready",
            updatedAt = "2026-12-20T09:00:00Z", entrypoint = "index.html", sourceTaskKeys = Array.Empty<string>(),
            openDecisions = entries,
            lifecycleHistory = new[] { new { state = "draft", editedBy = "Quinn", editedAt = "2026-12-19T09:00:00Z", note = "Started." } },
        }));
        var page = new StringBuilder("<!doctype html><html><head><title>Page</title></head><body><h1>Page</h1><p>");
        for (var word = 0; word < 600; word++) page.Append("word ");
        File.WriteAllText(Path.Combine(folder, "index.html"), page.Append("</p></body></html>").ToString());
    }

    private WebApplicationFactory<Program> Factory() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Test");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = Path.Combine(_root, ".orchestrator"),
            ["WatchPaths:0:Name"] = "Project",
            ["WatchPaths:0:RootPath"] = _root,
            ["WatchPaths:0:Path"] = Path.Combine(_root, ".orchestrator", "jobs"),
            ["ReviewDecisionOrchestrator:Enabled"] = "false",
        }));
    });
}
