import type { StudioChatTurnMetadata } from './models/orchestrator.model';
import manifest from '../../../../package.json';
import type { TurnMetadataBinding, TurnMetadataBindingCapabilities } from 'coding-agent-chat/core';

/** coding-agent-chat 0.5.0 (CAC-26) publishes the flat per-turn metadata binding. */
export type LibraryTurnMetadata = TurnMetadataBinding;
export type LibraryTurnMetadataCapabilities = TurnMetadataBindingCapabilities;

/** Opens the per-turn metadata rows from library 0.5.0 on, read from the pinned dependency. */
export function chatMetadataLibraryEnabled(version: string = manifest.dependencies['coding-agent-chat']): boolean {
  const match = /^(\d+)\.(\d+)\.(\d+)$/.exec(version);
  return !!match && (Number(match[1]) > 0 || Number(match[2]) > 5
    || (Number(match[2]) === 5 && Number(match[3]) >= 0));
}

/**
 * The model a turn row shows. When the turn ran another model than the one
 * it was configured with (a fallback), the row names both (CH-10).
 */
export function chatTurnModelLabel(executed: string | null | undefined, configured: string | null | undefined):
  string | null {
  if (!executed) return configured || null;
  return configured && configured.toLowerCase() !== executed.toLowerCase()
    ? `${executed} (configured ${configured})`
    : executed;
}

export function adaptChatTurnMetadata(source: StudioChatTurnMetadata | null | undefined, configuredModel?: string | null):
  { metadata: LibraryTurnMetadata; capabilities: LibraryTurnMetadataCapabilities } | null {
  if (!source) return null;
  const queueDurationMs = duration(source.queuedAt, source.startedAt);
  const runDurationMs = duration(source.startedAt, source.finishedAt);
  // coding-agent-chat 0.10.0 (CAC-37): both first-output times count from the start of the run.
  const firstOutputMs = duration(source.startedAt, source.firstEventAt);
  const firstTextMs = duration(source.startedAt, source.firstTextAt);
  return {
    metadata: {
      model: chatTurnModelLabel(source.model, configuredModel) ?? undefined,
      effort: source.effort ?? undefined,
      providerThreadId: source.providerThreadId ?? undefined,
      host: source.host ?? undefined,
      inputTokens: source.inputTokens ?? undefined,
      cachedInputTokens: source.cachedInputTokens ?? undefined,
      outputTokens: source.outputTokens ?? undefined,
      reasoningTokens: source.reasoningTokens ?? undefined,
      cost: source.cost ?? undefined,
      currency: source.currency ?? undefined,
      priceCatalogueVersion: source.priceCatalogueVersion ?? undefined,
      queueDurationMs: queueDurationMs ?? undefined,
      runDurationMs: runDurationMs ?? undefined,
      firstOutputMs: firstOutputMs ?? undefined,
      firstTextMs: firstTextMs ?? undefined,
    },
    capabilities: {
      tokens: source.inputTokens != null || source.outputTokens != null,
      cost: source.cost != null,
      reasoningTokens: source.reasoningTokens != null,
      queueDuration: queueDurationMs != null,
      runDuration: runDurationMs != null,
      providerThreadId: !!source.providerThreadId,
      firstOutput: firstOutputMs != null || firstTextMs != null,
    },
  };
}

function duration(start: string | null | undefined, finish: string | null | undefined): number | null {
  if (!start || !finish) return null;
  const milliseconds = Date.parse(finish) - Date.parse(start);
  return Number.isFinite(milliseconds) && milliseconds >= 0 ? milliseconds : null;
}
