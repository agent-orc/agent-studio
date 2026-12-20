using System.Net;
using System.Net.Http.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using AgentStudio.Tokens;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class ModelCallPricingEndpointTests : ModelCallEndpointTestBase
{
    [Fact]
    public async Task Catalog_repair_advances_only_price_and_preserves_the_published_call_after_restart()
    {
        using var data = new TempDirectory();
        var ownerToken = Guid.NewGuid().ToString("N");
        var engineToken = Guid.NewGuid().ToString("N");
        var boundary = new DateTimeOffset(2026, 10, 20, 0, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(boundary.AddDays(1));
        var at = boundary.ToUnixTimeMilliseconds();
        const string reads = "/api/v1/projects/ledger/model-calls";
        const string management = "/api/v1/management/model-calls/ledger";
        var list = $"{reads}/query?fromMs={at}&untilMs={at + 2}&card=AGT-1&run=1";
        var call = new HistoricalModelCall("AGT-1", 1, 1, at + 1, 1, "work", "gpt-6.1-sol", "high",
            272_001, 272_000, 12, 6, ServiceTier: "standard",
            PricingFacts: new(at - 1, ProviderPoints: new(0, "codex-credits")));
        var batch = new HistoricalModelCallBatch(new string('a', 64), [call]);
        string detailPath, repairPath, importerToken;
        ModelCallDetail published;
        await using (var factory = new Factory(data.Path, ownerToken, engineToken, clock))
        {
            using var owner = Client(factory, ownerToken);
            await PostAsync(owner, "/api/v1/workspaces", new CreateWorkspaceRequest("Ledger", "ledger-workspace"));
            await PostAsync(owner, "/api/v1/projects", new CreateProjectRequest("ledger-workspace", "Ledger", "AGT", "ledger"));
            await PostAsync(owner, "/api/v1/projects/ledger/tasks", new CreateTaskRequest("Coding card", TaskKey: "AGT-1"));
            importerToken = await ProvisionImporterAsync(owner);
            using var importer = Client(factory, importerToken);
            Assert.Equal(1, (await ImportAsync(importer, $"{management}/historical-import", batch)).Inserted);

            var id = Assert.Single((await owner.GetFromJsonAsync<ModelCallWindow>(list))!.Responses).Id;
            detailPath = $"{reads}/{id}";
            repairPath = $"{management}/{id}/repair-price";
            published = (await owner.GetFromJsonAsync<ModelCallDetail>(detailPath))!;
            Assert.Equal(1, published.PriceRevision);
            Assert.Equal("observed", published.ProviderPointsStatus);
            Assert.Equal(new ModelCallProviderPoints(0, "codex-credits"), published.PricingFacts!.ProviderPoints);
            Assert.Equal("request-start", published.Price!.DateBasis);
            Assert.Equal(at - 1, published.Price.PricedAtMs);
            Assert.Equal(272_001, published.Price.PromptTierMinTokens);
            Assert.StartsWith("https://", published.Price.EvidenceUrl);
            Assert.Equal(4m, published.Price.InputPerMillion);
            Assert.Equal(0.054584m, published.ListUsd);

            using var denied = await owner.PostAsJsonAsync(repairPath, new ModelCallPriceRepair(1, 1));
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using var noChange = await importer.PostAsJsonAsync(repairPath, new ModelCallPriceRepair(1, 1));
            Assert.Equal(new ModelCallPriceRepairAck(1, 1, false), await noChange.Content.ReadFromJsonAsync<ModelCallPriceRepairAck>());
        }

        await using (var factory = new Factory(data.Path, ownerToken, engineToken, clock))
        await using (var correctedFactory = factory.WithWebHostBuilder(host =>
            host.ConfigureServices(services => services.AddSingleton<ITokenPricing, CorrectedCatalog>())))
        {
            using var owner = Client(correctedFactory, ownerToken);
            using var importer = Client(correctedFactory, importerToken);
            using var repaired = await importer.PostAsJsonAsync(repairPath, new ModelCallPriceRepair(1, 1));
            Assert.Equal(new ModelCallPriceRepairAck(1, 2, true), await repaired.Content.ReadFromJsonAsync<ModelCallPriceRepairAck>());
            Assert.Equal(1, (await ImportAsync(importer, $"{management}/historical-import", batch)).Replayed);
            var current = (await owner.GetFromJsonAsync<ModelCallDetail>(detailPath))!;
            Assert.Equal(1, current.UsageRevision);
            Assert.Equal(2, current.PriceRevision);
            Assert.Equal(0.054596m, current.ListUsd);
            Assert.Equal("corrected-catalog", current.Price!.CatalogRevision);
            Assert.Equal(published, await owner.GetFromJsonAsync<ModelCallDetail>($"{detailPath}?usageRevision=1&priceRevision=1"));
            Assert.Equal(current.ListUsd, (await owner.GetFromJsonAsync<ModelCallWindow>(list))!.Totals.ListUsd);
            using var absent = await owner.GetAsync($"{detailPath}?usageRevision=1&priceRevision=3");
            Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        }

        await using (var factory = new Factory(data.Path, ownerToken, engineToken, clock))
        {
            using var owner = Client(factory, ownerToken);
            using var importer = Client(factory, importerToken);
            using var replay = await importer.PostAsJsonAsync(repairPath, new ModelCallPriceRepair(1, 1));
            Assert.Equal(new ModelCallPriceRepairAck(1, 2, true), await replay.Content.ReadFromJsonAsync<ModelCallPriceRepairAck>());
            Assert.Equal(0.054596m, (await owner.GetFromJsonAsync<ModelCallDetail>(detailPath))!.ListUsd);

            Assert.Equal(1, (await ImportAsync(importer, $"{management}/historical-import",
                batch with { Calls = [call with { Revision = 2, PricingFacts = new(at - 1) }] })).Revised);
            var current = (await owner.GetFromJsonAsync<ModelCallDetail>(detailPath))!;
            Assert.Equal(1, current.PriceRevision);
            Assert.Equal("unknown", current.ProviderPointsStatus);
            Assert.Null(current.PricingFacts!.ProviderPoints);
            Assert.Equal(0.054596m, (await owner.GetFromJsonAsync<ModelCallDetail>(
                $"{detailPath}?usageRevision=1&priceRevision=2"))!.ListUsd);
        }
    }

    private sealed class CorrectedCatalog : ITokenPricing
    {
        private readonly TokenEconomyPriceProvider provider = new();

        public TokenCostEstimate Estimate(string? modelId, long inputTokens, long outputTokens, long cacheReadTokens,
            long cacheCreationTokens, DateTime? recordedAt = null)
            => provider.Estimate(modelId, inputTokens, outputTokens, cacheReadTokens, cacheCreationTokens, recordedAt);

        public TokenCostEstimate EstimateCall(TokenCallPricingRequest call)
        {
            var original = provider.EstimateCall(call);
            var basis = original.PriceBasis!;
            var adjustment = call.Output!.Value / 1_000_000m;
            return original with
            {
                OutputUsd = original.OutputUsd + adjustment,
                Total = original.Total + adjustment,
                PriceBasis = basis with { CatalogRevision = "corrected-catalog", OutputPerMillion = basis.OutputPerMillion + 1 },
            };
        }
    }
}
