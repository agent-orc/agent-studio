using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4997 (inventory RUN-1, PRE-46): local coding checkout preparation uses
/// the project's declared <c>preparation.timeoutSeconds</c>, bounded by the
/// host upper limit, and 20 minutes when nothing is declared. The cases run the
/// real <see cref="ProjectRunner.PrepareCodingCheckoutAsync"/> path.
/// </summary>
public sealed class ProjectPreparationTimeoutTests : IDisposable
{
    private const string Head = """
        schemaVersion: 1
        stack: [shell]
        commands:
          prepare: .agent-studio/prepare
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "prepare-timeout-" + Guid.NewGuid().ToString("N"));
    private string Workspace => Path.Combine(_root, "repo");

    public ProjectPreparationTimeoutTests()
    {
        Directory.CreateDirectory(Path.Combine(Workspace, ".agent-studio"));
        WriteScript("#!/bin/sh\nset -eu\nprintf ready > prepared\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Local_preparation_without_a_declaration_keeps_twenty_minutes()
    {
        WriteDefinition(Head);
        var log = new List<string>();

        var result = await PrepareAsync(log.Add);

        Assert.True(result.Succeeded, result.FailureReason ?? result.Output);
        Assert.Equal(TimeSpan.FromMinutes(20), result.Timeout);
        Assert.Contains(log, line => line.StartsWith("project-prepare started", StringComparison.Ordinal)
                                     && line.EndsWith("timeout=1200s", StringComparison.Ordinal));
        ProjectPreparationExecutor.ReleaseRunRoot(result);
    }

    [Fact]
    public async Task Local_preparation_applies_the_declared_timeout()
    {
        WriteDefinition(Head + "\npreparation:\n  timeoutSeconds: 1\n");
        WriteScript("#!/bin/sh\nsleep 30\n");

        var result = await PrepareAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(TimeSpan.FromSeconds(1), result.Timeout);
        Assert.Equal(PreparationFailureKind.Timeout, result.FailureKind);
        Assert.Equal("prepare:timeout", result.FailureSignature);
    }

    [Fact]
    public async Task Local_preparation_clamps_a_declared_timeout_above_the_host_limit()
    {
        WriteDefinition(Head + "\npreparation:\n  timeoutSeconds: 86400\n");

        var result = await PrepareAsync();

        Assert.True(result.Succeeded, result.FailureReason ?? result.Output);
        Assert.Equal(TimeSpan.FromHours(2), result.Timeout);
        Assert.Equal(ProjectPreparationTimeout.HostUpperLimit, result.Timeout);
        ProjectPreparationExecutor.ReleaseRunRoot(result);
    }

    [Fact]
    public async Task Gate_preparation_keeps_the_budget_its_caller_passes()
    {
        WriteDefinition(Head + "\npreparation:\n  timeoutSeconds: 3600\n");

        var result = await ProjectPreparationExecutor.RunAsync(
            Workspace, Path.Combine(_root, "cache"), Path.Combine(_root, "manifest.json"), "gate-sha", null,
            TimeSpan.FromMinutes(7), CancellationToken.None);

        Assert.True(result.Succeeded, result.FailureReason ?? result.Output);
        Assert.Equal(TimeSpan.FromMinutes(7), result.Timeout);
        ProjectPreparationExecutor.ReleaseRunRoot(result);
    }

    [Theory]
    [InlineData(null, 1200)]
    [InlineData(600, 600)]
    [InlineData(7200, 7200)]
    [InlineData(7201, 7200)]
    public void Policy_defaults_and_clamps(int? declared, int expectedSeconds)
    {
        var definition = ProjectDefinitionReader.Parse(Head).Definition! with { PreparationTimeoutSeconds = declared };

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), ProjectPreparationTimeout.For(definition));
    }

    [Fact]
    public void Reader_reads_the_declared_value_and_leaves_it_null_when_absent()
    {
        var declared = ProjectDefinitionReader.Parse(Head + "\npreparation:\n  timeoutSeconds: 3600\n");
        var absent = ProjectDefinitionReader.Parse(Head);

        Assert.True(declared.IsValid, string.Join("; ", declared.Issues.Select(issue => issue.Message)));
        Assert.Equal(3600, declared.Definition!.PreparationTimeoutSeconds);
        Assert.True(absent.IsValid);
        Assert.Null(absent.Definition!.PreparationTimeoutSeconds);
    }

    [Theory]
    [InlineData("preparation:\n  timeoutSeconds: 0\n", "preparation-timeout-invalid")]
    [InlineData("preparation:\n  timeoutSeconds: -5\n", "preparation-timeout-invalid")]
    [InlineData("preparation:\n  timeoutSeconds: 1.5\n", "preparation-timeout-invalid")]
    [InlineData("preparation:\n  timeoutSeconds: soon\n", "preparation-timeout-invalid")]
    [InlineData("preparation:\n  retries: 2\n", "unknown-field")]
    [InlineData("preparation: 60\n", "preparation-shape-invalid")]
    public void Reader_refuses_an_invalid_declaration(string section, string code)
    {
        var result = ProjectDefinitionReader.Parse(Head + "\n" + section);

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue => issue.Code == code && issue.Path.StartsWith("preparation", StringComparison.Ordinal));
    }

    private void WriteDefinition(string yaml)
        => File.WriteAllText(Path.Combine(Workspace, ".agent-studio", "project.yml"), yaml);

    private void WriteScript(string script)
        => File.WriteAllText(Path.Combine(Workspace, ".agent-studio", "prepare"), script);

    private Task<ProjectPreparationResult> PrepareAsync(Action<string>? log = null)
        => ProjectRunner.PrepareCodingCheckoutAsync(
            Workspace, Path.Combine(_root, "cache"), Path.Combine(_root, "manifest.json"), "card-sha",
            log ?? (_ => { }), CancellationToken.None);
}
