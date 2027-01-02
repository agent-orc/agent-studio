using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-4761: the page limits and the shared kind map behind <c>studio-op doc</c>.</summary>
public sealed class DossierPagePolicyTests
{
    [Theory]
    [InlineData("<script src=\"https://cdn.example.com/a.js\"></script>")]
    [InlineData("<SCRIPT type=module src='//cdn.example.com/a.js'></SCRIPT>")]
    [InlineData("<script src=http://cdn.example.com/a.js></script>")]
    [InlineData("<script type=\"module\">import { x } from \"https://esm.example.com/x.js\";</script>")]
    [InlineData("<script>import('https://esm.example.com/x.js')</script>")]
    [InlineData("<link rel=\"stylesheet\" href=\"https://fonts.example.com/a.css\">")]
    [InlineData("<link href='//fonts.example.com/a.css' rel='preload' as='style'>")]
    [InlineData("<style>@import url(\"https://fonts.example.com/a.css\");</style>")]
    [InlineData("# Page\n\n<script src=\"https://cdn.example.com/a.js\"></script>\n")]
    public void A_script_or_stylesheet_from_another_host_is_refused(string page)
    {
        var refusal = DossierPagePolicy.Check(page.StartsWith('#') ? "markdown" : "html", page);

        Assert.NotNull(refusal);
        Assert.Equal("remote-resource", refusal!.Code);
    }

    [Theory]
    [InlineData("<script>console.log('https://example.com')</script>")]
    [InlineData("<script src=\"./local.js\"></script>")]
    [InlineData("<link rel=\"icon\" href=\"https://example.com/favicon.ico\">")]
    [InlineData("<a href=\"https://example.com/guide.css\">the stylesheet guide</a>")]
    [InlineData("<img src=\"https://example.com/chart.png\">")]
    [InlineData("<style>body { color: red }</style>")]
    public void Inline_or_local_resources_and_plain_links_pass(string page)
    {
        Assert.Null(DossierPagePolicy.Check("html", page));
    }

    [Fact]
    public void The_size_limit_counts_utf8_bytes_and_the_format_must_be_known()
    {
        var atLimit = new string('ä', DossierPagePolicy.MaxPageBytes / 2);

        Assert.Null(DossierPagePolicy.Check("markdown", atLimit));
        Assert.Equal("page-too-large", DossierPagePolicy.Check("markdown", atLimit + "x")!.Code);
        Assert.Equal("invalid-format", DossierPagePolicy.Check("pdf", "# x")!.Code);
        Assert.Equal("page-empty", DossierPagePolicy.Check("html", "  ")!.Code);
    }

    [Fact]
    public void The_map_names_the_decided_kinds_and_every_kind_starts_as_a_draft()
    {
        Assert.Equal(["plan", "decision", "research", "guide", "story", "goal"], DossierKinds.KindIds);
        Assert.Equal(["draft", "proposed", "in-delivery", "current", "archived"], DossierKinds.Map.Columns.Select(column => column.Id));
        Assert.All(DossierKinds.Map.Kinds, kind => Assert.Equal("draft", kind.States[0].State));
        Assert.Equal(["draft", "open", "decided", "superseded"], DossierKinds.StatesOf("decision"));
    }

    [Theory]
    [InlineData("plan", "in-delivery", "decided", "in-delivery")]
    [InlineData("story", "done", "documented", "archived")]
    [InlineData("decision", "decided", "decided", "current")]
    [InlineData(null, null, "decision-pending", "proposed")]
    [InlineData(null, null, "active", "in-delivery")]
    [InlineData("guide", null, "documented", "current")]
    [InlineData("guide", "no-such-state", "draft", "draft")]
    public void The_column_comes_from_the_state_when_the_kind_has_it_otherwise_from_the_status(
        string? kind, string? state, string status, string column)
    {
        Assert.Equal(column, DossierKinds.Column(kind, state, status));
    }

    [Theory]
    [InlineData("research", "in-progress", "active", "plan", "proposed")]
    [InlineData("research", "in-progress", "active", "decision", "open")]
    [InlineData("research", "draft", "draft", "plan", "draft")]
    [InlineData("plan", "current", "documented", "guide", "current")]
    [InlineData(null, null, "decided", "plan", "in-delivery")]
    [InlineData("guide", "current", "documented", "story", null)]
    public void A_kind_change_maps_the_state(string? from, string? state, string status, string to, string? expected)
    {
        Assert.Equal(expected, DossierKinds.StateAfterKindChange(from, state, status, to));
    }

    [Theory]
    [InlineData("Gate retry budget", "gate-retry-budget")]
    [InlineData("  Über Größe & Kosten!  ", "uber-gro-e-kosten")]
    [InlineData("---", "")]
    public void A_title_gives_a_folder_slug(string title, string slug)
    {
        Assert.Equal(slug, DossierAuthoringService.Slug(title));
    }
}
