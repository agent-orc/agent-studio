using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;

namespace AgentStudio.TaskServer;

internal sealed partial class ModelCallStore
{
    private sealed record StoredPrice(string Status, long? Nanos, string? Evidence, string Catalog);

    private static bool ValidPricingFacts(string? serviceTier, ModelCallPricingFacts? facts,
        long respondedAt, long? prompt, long? cached)
        => (serviceTier is null || Matches(serviceTier, "[a-z][a-z0-9-]{0,31}"))
            && (facts?.RequestStartedAtMs is not { } started || started >= 0 && started <= respondedAt)
            && (facts?.CacheWrite is not { } write || write.Tokens is >= 0 and <= 100_000_000
                && (write.Policy is null || Matches(write.Policy, "[a-z0-9-]{1,24}"))
                && write.Semantics is null or "disjoint" or "subset"
                && (write.Semantics is null || prompt is null || write.Tokens <= prompt - (cached ?? 0)))
            && (facts?.ProviderPoints is not { } points || points.Amount >= 0
                && Matches(points.Unit, "[a-z][a-z0-9-]{0,31}"));

    private static string? EncodeFacts(ModelCallPricingFacts? facts)
        => facts is null or { RequestStartedAtMs: null, CacheWrite: null, ProviderPoints: null }
            ? null : JsonSerializer.Serialize(facts);

    private static ModelCallPricingFacts? DecodeFacts(string? facts)
        => facts is null ? null : JsonSerializer.Deserialize<ModelCallPricingFacts>(facts);

    private StoredPrice ResolvePrice(HistoricalModelCall call)
    {
        var facts = call.PricingFacts;
        var write = facts?.CacheWrite;
        var estimate = pricing.EstimateCall(new TokenCallPricingRequest(call.Model,
            DateTimeOffset.FromUnixTimeMilliseconds(call.HappenedAtMs).UtcDateTime,
            facts?.RequestStartedAtMs is { } start ? DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime : null,
            call.ServiceTier, call.PromptTokens, call.PromptTokens - call.CachedInput - (write?.Tokens ?? 0),
            call.CachedInput, call.Output, write?.Tokens ?? 0, write?.Policy, write?.Semantics));
        var catalog = estimate.PriceBasis?.CatalogRevision ?? TokenEconomyPriceProvider.Version;
        if (!estimate.ModelKnown)
            return new(estimate.IncompleteReason ?? estimate.Status.ToString(), null, null, catalog);
        if (estimate.PriceBasis is not { Currency: "USD", PricedAt: { } pricedAt } basis)
            return new("unsupported-currency", null, null, catalog);

        var evidence = new ModelCallPriceEvidence(catalog, basis.DateBasis!, basis.Currency, basis.ValidFrom,
            basis.Source, basis.InputPerMillion, basis.CacheReadPerMillion, basis.OutputPerMillion,
            estimate.InputUsd, estimate.CacheReadUsd, estimate.OutputUsd, basis.ValidTo, basis.ValidFromBasis,
            basis.PromptTierMinTokens, basis.ServiceTier, basis.CacheWritePolicy, basis.PromptTokens,
            new DateTimeOffset(pricedAt).ToUnixTimeMilliseconds(), basis.CacheWritePerMillion,
            estimate.CacheWriteUsd, estimate.Total, "provider-inclusive-prompt", basis.EvidenceUrl);
        return new("priced", decimal.ToInt64(decimal.Round(estimate.Total * UsdScale, 0, MidpointRounding.ToEven)),
            JsonSerializer.Serialize(evidence), catalog);
    }

    public async Task<ModelCallPriceRepairAck?> RepairPriceAsync(ProjectDto project, string id,
        ModelCallPriceRepair request, string actor, CancellationToken ct)
    {
        if (!IsCallId(id)) return null;
        await writer.WaitAsync(ct);
        try
        {
            await using var connection = await OpenAsync(ct);
            using var transaction = connection.BeginTransaction();
            var newRevision = request.ExpectedPriceRevision + 1;
            await using var lookup = Command(connection, transaction, $"""
                SELECT c.card, c.run, c.ordinal, c.happened_at_ms, r.kind, r.model,
                       r.reasoning_level, r.service_tier, r.prompt_tokens, r.cached_input,
                       r.output, r.reasoning, r.pricing_facts, {PriceStatus}, {PriceNanos},
                       {PriceEvidence}, COALESCE(p.catalog_revision, r.catalog_revision), COALESCE(p.price_revision, 1),
                       c.current_revision, EXISTS (
                           SELECT 1 FROM model_call_price_repair saved
                           WHERE saved.call_id = c.id AND saved.usage_revision = r.revision
                             AND saved.price_revision = $new)
                FROM model_call c
                JOIN model_call_revision r ON r.call_id = c.id AND r.revision = $usage
                {CurrentPrices}
                {ProjectFilter} AND c.id = $id;
                """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId), ("$id", id),
                ("$usage", request.UsageRevision), ("$new", newRevision));
            HistoricalModelCall call;
            StoredPrice previous;
            await using (var row = await lookup.ExecuteReaderAsync(ct))
            {
                if (!await row.ReadAsync(ct)) return null;
                if (row.GetBoolean(19)) return new(request.UsageRevision, newRevision, Revised: true);
                if (row.GetInt32(18) != request.UsageRevision || row.GetInt32(17) != request.ExpectedPriceRevision)
                    throw new TaskServerConflictException("model-call-price-conflict", "The call has a different current revision.");
                call = new(row.GetString(0), row.GetInt32(1), row.GetInt32(2), row.GetInt64(3), request.UsageRevision,
                    row.GetString(4), String(row, 5), String(row, 6), Long(row, 8), Long(row, 9), Long(row, 10),
                    Long(row, 11), ServiceTier: String(row, 7), PricingFacts: DecodeFacts(String(row, 12)));
                previous = new(row.GetString(13), Long(row, 14), String(row, 15), String(row, 16) ?? "");
            }

            if (call.HappenedAtMs < await ReadSealedBeforeAsync(connection, transaction, ct, project))
                throw Conflict("Correct sealed days through an audited rollup repair.");
            var price = ResolvePrice(call);
            if (price == previous) return new(request.UsageRevision, request.ExpectedPriceRevision, Revised: false);
            await using var append = Command(connection, transaction, """
                INSERT INTO model_call_price_repair
                    (call_id, usage_revision, price_revision, received_ms, actor_id, catalog_revision,
                     price_status, usd_nanos, price_evidence)
                VALUES ($id, $usage, $revision, $received, $actor, $catalog, $status, $nanos, $evidence);
                UPDATE model_call_revision SET current_price_revision = $revision WHERE call_id = $id AND revision = $usage;
                """, ("$id", id), ("$usage", request.UsageRevision), ("$revision", newRevision),
                ("$received", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("$actor", actor),
                ("$catalog", price.Catalog), ("$status", price.Status), ("$nanos", price.Nanos), ("$evidence", price.Evidence));
            await append.ExecuteNonQueryAsync(ct);
            transaction.Commit();
            return new(request.UsageRevision, newRevision, Revised: true);
        }
        finally { writer.Release(); }
    }
}
