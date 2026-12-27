using Xunit;

namespace AgentStudio.Tests;

public sealed class ModelPinAdmissionPolicyTests
{
    [Fact]
    public void Local_pickup_rejects_Claude_pin_below_registry_minimum()
    {
        var decision = ModelPinAdmissionPolicy.Evaluate(
            CliTypes.Claude,
            "claude-opus-5-5",
            explicitlyPinned: true,
            installedCliVersion: "2.1.270 (Claude Code)");

        Assert.False(decision.IsAllowed);
        Assert.Equal("model-unsupported", decision.Code);
        Assert.Equal(
            "model unsupported by installed CLI 2.1.270 (minimum 2.1.281)",
            decision.Reason);
    }

    [Fact]
    public void Local_pickup_allows_Claude_pin_at_registry_minimum()
    {
        var decision = ModelPinAdmissionPolicy.Evaluate(
            CliTypes.Claude,
            "claude-opus-5-5",
            explicitlyPinned: true,
            installedCliVersion: "2.1.281",
            supportedModels: [ModelIds.ClaudeOpus55]);

        Assert.True(decision.IsAllowed);
    }

    [Theory]
    [InlineData("2.1.292", true, true, false)]
    [InlineData("2.1.293-beta.1", true, true, false)]
    [InlineData(null, true, true, false)]
    [InlineData("2.1.293", false, true, false)]
    [InlineData("2.1.293", null, true, false)]
    [InlineData("2.1.293", null, false, false)]
    [InlineData("2.1.293", true, true, true)]
    [InlineData("2.1.293", true, false, true)]
    public void Haiku55_requires_the_cli_floor_and_provider_listing(
        string? version, bool? listed, bool explicitlyPinned, bool allowed)
    {
        var decision = ModelPinAdmissionPolicy.Evaluate(CliTypes.Claude, "claude-haiku-5.5",
            explicitlyPinned, installedCliVersion: version,
            supportedModels: listed switch
            {
                true => [ModelIds.ClaudeHaiku55],
                false => [ModelIds.ClaudeHaiku45],
                null => null,
            });
        Assert.Equal(allowed, decision.IsAllowed);
    }

    [Fact]
    public void Remote_pickup_rejects_Codex_pin_missing_from_advertised_live_catalogue()
    {
        var decision = ModelPinAdmissionPolicy.Evaluate(
            CliTypes.Codex,
            "gpt-6-astra",
            explicitlyPinned: true,
            installedCliVersion: "0.153.0",
            supportedModels: ["gpt-5.6-sol", "gpt-5.5"]);

        Assert.False(decision.IsAllowed);
        Assert.Contains("not offered by live catalogue", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Remote_pickup_allows_Codex_pin_in_advertised_live_catalogue()
    {
        var decision = ModelPinAdmissionPolicy.Evaluate(
            CliTypes.Codex,
            "gpt-6-astra",
            explicitlyPinned: true,
            installedCliVersion: "0.153.0",
            supportedModels: ["gpt-6-astra", "gpt-5.6-sol"]);

        Assert.True(decision.IsAllowed);
    }

    [Theory]
    [InlineData(ModelIds.Gpt61Sol)]
    [InlineData(AgentStudio.TaskServer.Contracts.CodexCliRelease.Gpt61Terra)]
    [InlineData(ModelIds.Gpt62Sol)]
    [InlineData(ModelIds.Gpt62Astra)]
    public void Codex_pin_below_verified_floor_names_cli_version_even_if_catalogue_lists_model(string model)
    {
        var decision = ModelPinAdmissionPolicy.Evaluate(
            CliTypes.Codex, model, explicitlyPinned: true,
            installedCliVersion: "codex-cli 0.155.0", supportedModels: [model]);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ModelPinAdmissionPolicy.RejectionCode, decision.Code);
        Assert.Contains("not offered by codex-cli 0.155.0", decision.Reason);
        Assert.Contains("requires 0.166.0", decision.Reason);
    }

    [Theory]
    [InlineData(ModelIds.Gpt62Sol)]
    [InlineData(ModelIds.Gpt62Astra)]
    public void Gpt62_pin_is_admitted_at_the_verified_floor_when_the_catalogue_lists_it(string model)
    {
        var decision = ModelPinAdmissionPolicy.Evaluate(
            CliTypes.Codex, model, explicitlyPinned: true,
            installedCliVersion: "codex-cli 0.166.0", supportedModels: [model, ModelIds.Gpt61Sol]);

        Assert.True(decision.IsAllowed);
    }

    [Theory]
    [InlineData(ModelIds.ClaudeOpus56, "2.1.353 (Claude Code)", false)]
    [InlineData(ModelIds.ClaudeOpus56, "2.1.354 (Claude Code)", true)]
    [InlineData(ModelIds.ClaudeSonnet56, "2.1.332", false)]
    [InlineData(ModelIds.ClaudeSonnet56, "2.1.354", true)]
    public void Claude56_pin_is_admitted_only_from_claude_code_21354(string model, string installed, bool allowed)
    {
        var decision = ModelPinAdmissionPolicy.Evaluate(
            CliTypes.Claude, model, explicitlyPinned: true,
            installedCliVersion: installed, supportedModels: [model]);

        Assert.Equal(allowed, decision.IsAllowed);
        if (!allowed)
        {
            Assert.Equal(ModelPinAdmissionPolicy.RejectionCode, decision.Code);
            Assert.Contains("(minimum 2.1.354)", decision.Reason);
        }
    }

    [Theory]
    [InlineData("codex-cli 0.177.0", false)]
    [InlineData("codex-cli 0.177.1", true)]
    [InlineData("codex-cli 0.177.4", true)]
    public void Gpt63Astra_pin_is_admitted_only_from_codex_cli_0177_1(string installed, bool allowed)
    {
        var decision = ModelPinAdmissionPolicy.Evaluate(
            CliTypes.Codex, ModelIds.Gpt63Astra, explicitlyPinned: true,
            installedCliVersion: installed, supportedModels: [ModelIds.Gpt63Astra, ModelIds.Gpt62Sol]);

        Assert.Equal(allowed, decision.IsAllowed);
        if (!allowed)
        {
            Assert.Equal(ModelPinAdmissionPolicy.RejectionCode, decision.Code);
            Assert.Contains("requires 0.177.1", decision.Reason);
        }
    }

}
