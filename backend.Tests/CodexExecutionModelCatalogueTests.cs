using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

public sealed class CodexExecutionModelCatalogueTests
{
    private static readonly DateTime Now = new(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void One_shot_checks_model_acceptance_across_fresh_open_hosts()
    {
        var codex = Host("ready", Now, Capability(CapabilityProtocol.CliExecution(CliTypes.Codex)),
            Capability(CapabilityProtocol.ModelAcceptance(CliTypes.Codex, ModelIds.Gpt62Sol)));
        var claude = Host("stale", Now.AddMinutes(-4),
            Capability(CapabilityProtocol.CliExecution(CliTypes.Claude), version: "2.1.293"),
            Capability(CapabilityProtocol.ModelAcceptance(CliTypes.Claude, ModelIds.ClaudeHaiku55)));
        var accepts = CodexExecutionModelCatalogue.OneShotAcceptance([codex, claude], Now);
        Assert.True(accepts!(CliTypes.Codex, ModelIds.Gpt62Sol));
        Assert.False(accepts(CliTypes.Claude, ModelIds.ClaudeHaiku55));
        Assert.False(accepts(CliTypes.Codex, ModelIds.Gpt62Astra));
    }

    [Fact]
    public void Fleet_advertisements_drive_availability_and_keep_older_pins_selectable()
    {
        var coding = Host("coding", Now,
            Capability("cli-execution:codex", models: [ModelIds.Gpt62Sol, ModelIds.Gpt6Sol]));
        var review = Host("review", Now,
            Capability("cli-execution:codex"),
            Capability("model-acceptance:codex:gpt-6.2-astra"));
        var stale = Host("stale", Now.AddMinutes(-4),
            Capability("cli-execution:codex", models: [ModelIds.Gpt61Sol]));

        var catalogue = CodexExecutionModelCatalogue.Build([coding, review, stale], Now);
        var sol = Assert.Single(catalogue.Models, model => model.IsDefault);
        Assert.Equal("execution-hosts", catalogue.Source);
        Assert.Equal(ModelIds.Gpt62Sol, sol.Id);
        Assert.True(sol.Available);
        Assert.Equal("medium", sol.DefaultThinkingLevel);
        Assert.True(Assert.Single(catalogue.Models, model => model.Id == ModelIds.Gpt62Astra).Available);
        Assert.False(Assert.Single(catalogue.Models, model => model.Id == ModelIds.Gpt61Sol).Available);
        var superseded = Assert.Single(catalogue.Models, model => model.Id == ModelIds.Gpt6Sol);
        Assert.True(superseded.Available);
        Assert.False(superseded.Deprecated);
        Assert.Contains("Superseded", superseded.AvailabilityNote);
    }

    [Fact]
    public void Gpt63Astra_is_an_advertised_pin_that_is_not_superseded_and_not_the_default()
    {
        var host = Host("coding", Now,
            Capability("cli-execution:codex", models: [ModelIds.Gpt62Sol]),
            Capability("model-acceptance:codex:gpt-6.3-astra"));

        var catalogue = CodexExecutionModelCatalogue.Build([host], Now);

        var astra = Assert.Single(catalogue.Models, model => model.Id == ModelIds.Gpt63Astra);
        Assert.True(astra.Available);
        Assert.False(astra.IsDefault);
        Assert.Null(astra.AvailabilityNote);
        Assert.Equal(["low", "medium", "high", "xhigh", "max", "ultra"], astra.ThinkingLevels);
        Assert.Equal(ModelIds.Gpt62Sol, Assert.Single(catalogue.Models, model => model.IsDefault).Id);
    }

    [Fact]
    public void A_fresh_refusal_overrides_the_same_hosts_cli_model_list()
    {
        var host = Host("coding", Now,
            Capability("cli-execution:codex", models: [ModelIds.Gpt62Sol]),
            Capability("model-acceptance:codex:gpt-6.2-sol", status: "blocked"),
            Capability("model-acceptance:codex:gpt-6.2-astra", freshUntil: Now));

        var catalogue = CodexExecutionModelCatalogue.Build([host], Now);
        Assert.All(catalogue.Models, model => Assert.False(model.Available));
        Assert.Equal(ModelIds.Gpt62Sol, Assert.Single(catalogue.Models, model => model.IsDefault).Id);
    }

    [Fact]
    public void Claude_picker_requires_acceptance_for_a_specific_host_at_or_above_the_floor()
    {
        var modelKey = CapabilityProtocol.ModelAcceptance(CliTypes.Claude, ModelIds.ClaudeHaiku55);
        var cliKey = CapabilityProtocol.CliExecution(CliTypes.Claude);
        var old = Host("old", Now, Capability(cliKey, version: "2.1.292"), Capability(modelKey));
        var gateway = Host("gateway", Now, Capability(cliKey, version: "2.1.293", models: [ModelIds.ClaudeHaiku55]),
            Capability(modelKey, status: "unavailable"),
            Capability(CapabilityProtocol.ModelAcceptance(CliTypes.Claude, ModelIds.ClaudeHaiku45)));
        var first = CodexExecutionModelCatalogue.BuildClaude([old], Now);
        Assert.Contains("2.1.293", first.Models.Single(model => model.Id == ModelIds.ClaudeHaiku55).AvailabilityNote);
        var second = CodexExecutionModelCatalogue.BuildClaude([old, gateway], Now);
        Assert.False(second.Models.Single(model => model.Id == ModelIds.ClaudeHaiku55).Available);
        Assert.True(second.Models.Single(model => model.Id == ModelIds.ClaudeHaiku45).Available);

        var direct = Host("direct", Now, Capability(cliKey, version: "2.1.293"), Capability(modelKey),
            Capability(CapabilityProtocol.ModelAcceptance(CliTypes.Claude, ModelIds.ClaudeFable52)));
        var third = CodexExecutionModelCatalogue.BuildClaude([old, gateway, direct], Now);
        Assert.True(third.Models.Single(model => model.Id == ModelIds.ClaudeHaiku55).Available);
        Assert.True(third.Models.Single(model => model.Id == ModelIds.ClaudeFable52).Available);
    }

    private static RunnerCapabilitySnapshotDto Host(string id, DateTime lastSeen, params CapabilityHealthDto[] capabilities)
        => new(id, id, id, "instance", "test", 1, "active", lastSeen, lastSeen,
            new RemoteHostAdmissionDto(id, "open", null, null, null, null), capabilities, null);

    private static CapabilityHealthDto Capability(string key, string status = "ready",
        DateTime? freshUntil = null, string[]? models = null, string version = "0.166.0")
        => new(key, "test", status, "healthy", null, Now, freshUntil ?? Now.AddMinutes(1), true,
            null, null, null, null, 0, version, null, null, [], [], SupportedModels: models);
}
