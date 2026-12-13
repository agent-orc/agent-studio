using AgentStudio.Gates;
using AgentStudio.Integration;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// GAT-1: integration scope recovery probes the declared
/// <c>integration.buildAnchors</c> next to its root solution and
/// <c>frontend/package.json</c> defaults, so a Python or nested project with a
/// docs-only visible diff no longer gets a false NotApplicable receipt.
/// </summary>
public sealed class IntegrationBuildAnchorTests : IDisposable
{
    private const string Definition = """
        schemaVersion: 1
        stack: [python]
        commands:
          prepare: .agent-studio/prepare
          build: [python -m build]
          test: [python -m pytest]
          lint: []

        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "build-anchors-" + Guid.NewGuid().ToString("N"));

    public IntegrationBuildAnchorTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".agent-studio"));
        Directory.CreateDirectory(Path.Combine(_root, "service"));
        File.WriteAllText(Path.Combine(_root, ".agent-studio", "prepare"), "#!/bin/sh\n");
        File.WriteAllText(Path.Combine(_root, "pyproject.toml"), "[project]\nname = \"demo\"\n");
        File.WriteAllText(Path.Combine(_root, "service", "pyproject.toml"), "[project]\nname = \"service\"\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void Without_a_declaration_recovery_keeps_the_default_anchors_and_the_docs_only_verdict()
    {
        WriteDefinition(Definition);
        Assert.True(ProjectDefinitionReader.ReadWorkspace(_root).IsValid);
        Assert.Empty(ProjectDefinitionReader.ReadWorkspace(_root).Definition!.IntegrationBuildAnchors);

        var anchors = MergeIntoDevelopRunner.RecoveryBuildAnchors(_root);

        Assert.Empty(anchors);
        Assert.False(PreDevelopBuildGate.AppliesTo(null, ["docs/notes.md", .. anchors], _root));

        Directory.CreateDirectory(Path.Combine(_root, "frontend"));
        File.WriteAllText(Path.Combine(_root, "frontend", "package.json"), "{}");
        File.WriteAllText(Path.Combine(_root, "demo.sln"), string.Empty);
        Assert.Equal(["demo.sln", "frontend/package.json"], MergeIntoDevelopRunner.RecoveryBuildAnchors(_root));
    }

    [Fact]
    public void A_declared_pyproject_anchor_turns_a_false_not_applicable_into_a_required_check()
    {
        WriteDefinition(Definition + """
            integration:
              buildAnchors:
                - pyproject.toml
                - service/pyproject.toml
                - missing/pyproject.toml

            """);
        var read = ProjectDefinitionReader.ReadWorkspace(_root);
        Assert.True(read.IsValid, string.Join("; ", read.Issues.Select(issue => issue.Message)));
        Assert.Equal(["pyproject.toml", "service/pyproject.toml", "missing/pyproject.toml"],
            read.Definition!.IntegrationBuildAnchors);

        var anchors = MergeIntoDevelopRunner.RecoveryBuildAnchors(_root);

        Assert.Equal(["pyproject.toml", "service/pyproject.toml"], anchors);
        Assert.True(PreDevelopBuildGate.AppliesTo(null, ["docs/notes.md", .. anchors], _root));
    }

    [Theory]
    [InlineData("../pyproject.toml")]
    [InlineData("/etc/pyproject.toml")]
    [InlineData("./pyproject.toml")]
    [InlineData("service/")]
    [InlineData("service\\pyproject.toml")]
    [InlineData("*/pyproject.toml")]
    public void An_invalid_anchor_path_is_refused_with_a_reason(string path)
    {
        var read = ProjectDefinitionReader.Parse(Definition + $"""
            integration:
              buildAnchors: ["{path}"]

            """, _ => true);

        var issue = Assert.Single(read.Issues);
        Assert.Equal("integration.buildAnchors", issue.Path);
        Assert.Equal("build-anchor-invalid", issue.Code);
        Assert.Contains("repository-relative file path", issue.Message, StringComparison.Ordinal);
        Assert.Null(read.Definition);

        WriteDefinition(Definition + $"""
            integration:
              buildAnchors: ["{path}"]

            """);
        Assert.Empty(MergeIntoDevelopRunner.RecoveryBuildAnchors(_root));
    }

    [Fact]
    public void An_unknown_integration_field_is_reported_like_other_unknown_fields()
    {
        var read = ProjectDefinitionReader.Parse(Definition + """
            integration:
              anchors: [pyproject.toml]

            """, _ => true);

        var issue = Assert.Single(read.Issues);
        Assert.Equal("unknown-field", issue.Code);
        Assert.Equal("integration.anchors", issue.Path);
        Assert.Empty(read.Parsed!.IntegrationBuildAnchors);
    }

    private void WriteDefinition(string yaml)
        => File.WriteAllText(Path.Combine(_root, ".agent-studio", "project.yml"), yaml);
}
