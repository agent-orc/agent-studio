using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TeamMembers;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5549: which SVG files Studio stores as the picture of a member.</summary>
public sealed class TeamPortraitTests
{
    internal const string Picture = """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64" width="64" height="64">
          <rect width="64" height="64" fill="#d8e4dc"/>
          <g fill="none" stroke="rgb(20, 40, 60)" stroke-width="2.5" stroke-linecap="round" transform="translate(4 4) rotate(-3)">
            <path d="M10 20c0-8 6-14 14-14s14 6 14 14v6H10z" fill="hsl(20, 50%, 60%)" opacity=".9"/>
          </g>
        </svg>
        """;

    [Fact]
    public void A_drawn_picture_is_accepted_under_its_hash()
    {
        Assert.Null(TeamPortrait.Error(Picture));
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Picture)));
        Assert.Equal(name, TeamPortrait.NameOf(Picture));
        var validator = new TeamPortraitValidator();
        var path = $"workspaces/ws-default/portraits/{name}.svg";
        Assert.Equal(path, TeamPortrait.PathFor("ws-default", name));
        Assert.True(validator.Matches(path));
        Assert.Null(validator.Error(path, Picture));
        Assert.False(validator.Matches("workspaces/ws-default/team/team.json"));
    }

    /// <summary>The drawings of the frontend are held to the same file by <c>member-pictures.spec.ts</c> and <c>people.spec.ts</c>.</summary>
    [Fact]
    [Trait("Category", "Guard")]
    public void The_accepted_names_are_those_the_drawings_are_checked_against()
    {
        using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot.Find(), "testdata", "member-portrait-svg.json")));
        string[] Names(string kind) => file.RootElement.GetProperty(kind).EnumerateArray().Select(name => name.GetString()!).ToArray();
        Assert.Equal(TeamPortrait.Elements.Order(StringComparer.Ordinal), Names("elements").Order(StringComparer.Ordinal));
        Assert.Equal(TeamPortrait.Attributes.Order(StringComparer.Ordinal), Names("attributes").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_drawing_as_the_page_makes_it_is_accepted() => Assert.Null(TeamPortrait.Error(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 200" aria-hidden="true"><rect width="200" height="200" fill="#cdd7f6"/><path d="M10 10h12.5v-3z" fill="#2f4fc4" shape-rendering="crispEdges"/><path d="M1 2C3 4 5 6 7 8" fill="none" stroke="#1d2c6b" stroke-width="8" stroke-linecap="round" stroke-linejoin="round" opacity="0.35"/></svg>"""));

    [Theory]
    [InlineData("""<script>alert(1)</script>""")]
    [InlineData("""<style>path{fill:red}</style>""")]
    [InlineData("""<foreignObject><body xmlns="http://www.w3.org/1999/xhtml"/></foreignObject>""")]
    [InlineData("""<image href="https://example.test/a.png"/>""")]
    [InlineData("""<use href="#a"/>""")]
    [InlineData("""<a href="https://example.test"><path d="M0 0"/></a>""")]
    [InlineData("""<animate attributeName="d"/>""")]
    [InlineData("""<circle r="4"/>""")]
    [InlineData("""<svg viewBox="0 0 1 1"/>""")]
    [InlineData("""<path xmlns="http://www.w3.org/1999/xhtml" d="M0 0"/>""")]
    [InlineData("""<x:path xmlns:x="http://www.w3.org/2000/svg" d="M0 0"/>""")]
    [InlineData("""<path d="M0 0" onload="alert(1)"/>""")]
    [InlineData("""<path d="M0 0" onclick="alert(1)"/>""")]
    [InlineData("""<path d="M0 0" href="#a"/>""")]
    [InlineData("""<path d="M0 0" xmlns:xlink="http://www.w3.org/1999/xlink" xlink:href="#a"/>""")]
    [InlineData("""<path d="M0 0" style="fill:red"/>""")]
    [InlineData("""<path d="M0 0" class="a"/>""")]
    [InlineData("""<path d="M0 0" id="a"/>""")]
    [InlineData("""<path d="M0 0" filter="blur(2px)"/>""")]
    [InlineData("""<path d="M0 0" fill="url(https://example.test/a)"/>""")]
    [InlineData("""<path d="M0 0" fill="url(#a)"/>""")]
    [InlineData("""<path d="M0 0" fill="URL (#a)"/>""")]
    [InlineData("""<path d="M0 0" fill="u&#114;l(#a)"/>""")]
    [InlineData("""<path d="M0 0" fill="\75rl(#a)"/>""")]
    [InlineData("""<path d="M0 0" fill="rgb(1,2,3) url(#a)"/>""")]
    [InlineData("""<path d="M0 0" fill="data:image/png"/>""")]
    [InlineData("""text""")]
    [InlineData("""<!-- comment -->""")]
    [InlineData("""<![CDATA[x]]>""")]
    [InlineData("""<?xml-stylesheet href="a.css"?>""")]
    [InlineData("""<path d="M0 0">""")]
    public void Everything_else_inside_the_picture_is_refused(string part)
        => Assert.NotNull(TeamPortrait.Error($"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64">{part}</svg>"""));

    [Theory]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"/>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64"/>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 0 64"/>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64" onload="alert(1)"/>""")]
    [InlineData("""<svg viewBox="0 0 64 64"/>""")]
    [InlineData("""<g xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"/>""")]
    [InlineData("""<!DOCTYPE svg [<!ENTITY a "b">]><svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"/>""")]
    [InlineData("")]
    [InlineData("not a picture")]
    public void The_root_is_one_svg_with_a_view_box(string content) => Assert.NotNull(TeamPortrait.Error(content));

    [Fact]
    public void A_picture_has_at_most_32_KB()
    {
        static string Sized(int bytes)
        {
            const string start = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><path d="M""", end = "\"/></svg>";
            return start + new string('1', bytes - start.Length - end.Length) + end;
        }

        Assert.Null(TeamPortrait.Error(Sized(32 * 1024)));
        Assert.Contains("32 KB", TeamPortrait.Error(Sized(32 * 1024 + 1)));
    }

    [Theory]
    [InlineData("workspaces/ws-default/portraits/0000000000000000000000000000000000000000000000000000000000000000.svg")]
    [InlineData("workspaces/ws-default/portraits/quinn.svg")]
    [InlineData("workspaces/ws-default/portraits/notes.md")]
    [InlineData("workspaces/ws-default/portraits/more/a.svg")]
    public void The_portrait_folder_holds_only_pictures_named_by_their_hash(string path)
    {
        var validator = new TeamPortraitValidator();
        Assert.True(validator.Matches(path));
        Assert.Contains("SHA-256", validator.Error(path, Picture));
    }
}
