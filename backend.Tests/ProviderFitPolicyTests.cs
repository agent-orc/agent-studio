using System.Text;
using AgentStudio.Dispatch;
using AgentStudio.OrchestrationDecisions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the date in the table revision is a string identifier.
public sealed class ProviderFitPolicyTests
{
    private static ProviderFitTable Seed => new ProviderFitRegistry(NullLogger<ProviderFitRegistry>.Instance).Table;

    [Theory]
    [InlineData("frontend/src/app/features/tasks/card.ts", "claude", "frontend")]
    [InlineData("backend/Features/Tasks/Task.cs", "codex", "backend-infrastructure")]
    [InlineData("docs/quota-aware-distribution/index.html", "claude", "design-dossier")]
    [InlineData("Directory.Build.props", "codex", "build")]
    [InlineData("deploy/service.yml", "codex", "backend-infrastructure")]
    [InlineData("README.md", "either", null)]
    public void Seed_classifies_declared_paths(string path, string expected, string? rule)
    {
        var result = ProviderFitPolicy.Classify(Seed, "AGT-1", [path], DispatchForecast.Unknown, "coding", "Sample");
        Assert.Equal(expected, result.Fit);
        Assert.Equal("2026-12-21.1", result.TableRevision);
        if (rule is null) Assert.Empty(result.RuleIds);
        else Assert.Equal(new[] { rule }, result.RuleIds);
    }

    [Fact]
    public void Mixed_fit_retains_both_rules_in_table_order()
    {
        var result = ProviderFitPolicy.Classify(Seed, "AGT-2",
            ["backend/Features/Tasks/Task.cs", "frontend/src/app/card.ts"], DispatchForecast.Unknown, "coding", "Sample");
        Assert.Equal("either", result.Fit);
        Assert.Equal(new[] { "frontend", "backend-infrastructure" }, result.RuleIds);
        Assert.Equal(2, result.Evidence.Count);
    }

    [Theory]
    [InlineData("coding", "Chat composer", "claude")]
    [InlineData("concept", "Sample", "claude")]
    [InlineData("coding", "Build scaffolding", "codex")]
    [InlineData("coding", "Rebuild documentation", "either")]
    [InlineData("coding", "Sample", "either")]
    public void Missing_scope_uses_type_and_whole_title_words(string type, string title, string expected)
    {
        Assert.Equal(expected, ProviderFitPolicy.Classify(Seed, "AGT-3", [], DispatchForecast.Unknown, type, title).Fit);
    }

    [Fact]
    public void Forecast_modules_use_segment_prefixes()
    {
        var forecast = new DispatchForecast([], ["frontend/src/app/features/chat", "backendish"], DispatchForecastConfidence.Low);
        var fit = ProviderFitPolicy.Classify(Seed, "AGT-4", [], forecast, "coding", "Sample");
        Assert.Equal("claude", fit.Fit);
        Assert.Equal("module", Assert.Single(fit.Evidence).Field);
    }

    [Fact]
    public void Pure_classifier_rejects_an_invalid_table_even_when_an_earlier_rule_matches()
    {
        var table = new ProviderFitTable(1, "invalid",
            [new("frontend", new(ScopeGlobs: ["frontend/**"]), "claude"),
             new("frontend", new(TitleWords: ["sample"]), "codex")]);
        Assert.NotNull(ProviderFitPolicy.Validate(table));
        var result = ProviderFitPolicy.Classify(table, "AGT-5", ["frontend/card.ts"], DispatchForecast.Unknown, "coding", "Sample");
        Assert.Equal("either", result.Fit);
        Assert.Empty(result.RuleIds);
        Assert.Equal("unavailable", result.TableRevision);
    }

    [Theory]
    [InlineData("""{"schemaVersion":1,"revision":"bad","rules":[{"id":"a","fit":"other","match":{"titleWords":["chat"]}}]}""")]
    [InlineData("""{"schemaVersion":1,"revision":"bad","rules":[{"id":"a","fit":"claude","match":{"titleWords":["chat"]}},{"id":"a","fit":"codex","match":{"titleWords":["chat"]}}]}""")]
    [InlineData("""{"schemaVersion":2,"revision":"bad","rules":[]}""")]
    [InlineData("{")]
    public void Invalid_table_is_entirely_rejected(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var table = ProviderFitRegistry.Load(stream, NullLogger.Instance);
        var result = ProviderFitPolicy.Classify(table, "AGT-5", ["frontend/card.ts"], DispatchForecast.Unknown, "coding", "Chat");
        Assert.Equal("either", result.Fit);
        Assert.Empty(result.RuleIds);
        Assert.Equal("unavailable", result.TableRevision);
    }
}
