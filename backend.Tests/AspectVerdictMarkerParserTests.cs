using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

public sealed class AspectVerdictMarkerParserTests
{
    private const string Agt2794Marker = """
        > [[ASPECT_VERDICT: status=concerns;
        > summary=Clean, well-structured diff with one dead no-op assertion in a new spec file;
        > evidence_checked=frontend/src/app/example.spec.ts and git diff;
        > missing=none; classification=code-quality;
        > summary=one leftover issue.]] [[TASK_DONE]]
        """;

    [Theory]
    [InlineData("pass", "pass")]
    [InlineData("concerns", "concerns")]
    [InlineData("block", "block")]
    [InlineData(" 'CoNcErN' ", "concerns")]
    [InlineData("**`BLOCKED`**", "block")]
    [InlineData("\"PASS\"", "pass")]
    [InlineData("<pass|concerns|block>; summary=<one short sentence>", null)]
    [InlineData("mystery", null)]
    [InlineData("pass, explanation without a field", null)]
    [InlineData("pass|block, classification=none", null)]
    [InlineData("'pass", null)]
    public void NormalizeStatusToken_ValidatesTheStatusFromAMarker(string fields, string? expected)
    {
        var marker = Assert.IsType<AspectVerdictMarker>(
            AspectVerdictMarkerParser.ParseLast($"[[ASPECT_VERDICT: status={fields}]]"));

        Assert.Equal(expected, AspectVerdictMarkerParser.NormalizeStatusToken(marker.Status));
    }

    [Theory]
    [InlineData("", "Board filtering, sorting and paging.")]
    [InlineData("; summary=Canonical summary.", "Canonical summary.")]
    public void ParseLast_UsesCommaFieldsWhenSemicolonFieldsAreAbsent(string suffix, string expectedSummary)
    {
        var marker = Assert.IsType<AspectVerdictMarker>(AspectVerdictMarkerParser.ParseLast(
            "[[ASPECT_VERDICT: status=pass, classification=none, summary=Board filtering, sorting and paging., "
            + $"evidence_checked=board.ts, board.spec.ts, missing=none{suffix}]]"));

        Assert.Equal("pass", AspectVerdictMarkerParser.NormalizeStatusToken(marker.Status));
        Assert.Equal(expectedSummary, marker.Summary);
        Assert.Equal("none", marker.Classification);
        Assert.Equal("board.ts, board.spec.ts", marker.EvidenceChecked);
        Assert.Equal("none", marker.Missing);
    }

    [Fact]
    public void ParseLast_Agt2794Marker_KeepsFirstSummaryAndFlagsDuplicateAsDetail()
    {
        var marker = Assert.IsType<AspectVerdictMarker>(
            AspectVerdictMarkerParser.ParseLast(Agt2794Marker));

        Assert.Equal("concerns", marker.Status);
        Assert.Equal(
            "Clean, well-structured diff with one dead no-op assertion in a new spec file",
            marker.Summary);
        Assert.Contains("frontend/src/app/example.spec.ts", marker.EvidenceChecked);
        Assert.Equal("none", marker.Missing);
        Assert.Equal("code-quality", marker.Classification);
        Assert.Equal("summary=one leftover issue.", marker.Detail);
        Assert.Equal([AspectVerdictMarkerParser.DuplicateKey], marker.Malformed);
        Assert.Equal(
            "code-quality; malformed: duplicate-key",
            AspectVerdictMarkerParser.ClassificationWithMalformed(marker, "RemoteAspectVerdict"));
    }

    [Fact]
    public void ParseLast_KeepsPreviousRecheckSeparateFromTheNewBlockerCitation()
    {
        var marker = Assert.IsType<AspectVerdictMarker>(AspectVerdictMarkerParser.ParseLast("""
            [[ASPECT_VERDICT: status=block; classification=quality-independent;
            summary=Verification failure still enables the launcher;
            evidence_checked=docs/setup.md migration step 3; missing=Abort before enabling;
            previous_evidence_checked=src/Parser.cs AssertionFingerprint;
            previous_recheck=Passing sibling output is excluded from the fingerprint.]]
            """));

        Assert.Equal("docs/setup.md migration step 3", marker.EvidenceChecked);
        Assert.Equal("src/Parser.cs AssertionFingerprint", marker.PreviousEvidenceChecked);
        Assert.Equal("Passing sibling output is excluded from the fingerprint.", marker.PreviousRecheck);
        Assert.Empty(marker.Malformed);
    }

    [Fact]
    public void ParseLast_UsesLastWrappedMarkerAndFirstValueForEveryDuplicate()
    {
        var marker = AspectVerdictMarkerParser.ParseLast("""
            [[ASPECT_VERDICT: status=pass; summary=old; missing=none]]
            ```text
            [[ASPECT_VERDICT: status=block; status=pass; summary=first;
            evidence_checked=a.cs; missing=test; classification=delivery]]
            ```
            """);

        Assert.NotNull(marker);
        Assert.Equal("block", marker.Status);
        Assert.Equal("first", marker.Summary);
        Assert.Equal("status=pass", marker.Detail);
        Assert.Contains(AspectVerdictMarkerParser.DuplicateKey, marker.Malformed);
    }
}
