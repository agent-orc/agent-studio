import type { RunRecord } from '../../domain/tokens/run-timeline.model';
import type { TaskTokenSummary } from '../../domain/tokens/task-token-summary.model';
import { formatTokenCostDisplay } from '../../domain/tokens/token-cost-tooltip.util';
import { kindLabel, type TokenAnalysisCard, type TokenAnalysisCardDetail } from '../../domain/tokens/token-analysis.model';
import type { UsageBreakdown, UsageMedianDelta, UsageModelRow, UsagePart, UsagePartKind } from './hover-inspector.model';

/** Comparable cards needed before a median is worth showing. */
const MEDIAN_MIN_SAMPLE = 3;

/** Days of usage the median of comparable cards looks at. */
export const MEDIAN_WINDOW_DAYS = 30;

const PART_LABELS: Record<UsagePartKind, string> = {
  input: 'Input',
  'cache-read': 'Cache read',
  'cache-write': 'Cache write',
  output: 'Output',
};

interface Counts {
  input: number;
  cacheRead: number;
  cacheWrite: number;
  output: number;
}

/** Cost label; a total with unpriced usage is a lower bound and ends with "+". */
export function usageCostLabel(costUsd: number | null | undefined, totalTokens: number, complete: boolean): string | null {
  if (costUsd == null && totalTokens <= 0) return null;
  const label = formatTokenCostDisplay({ costUsd, totalTokens, unpricedRuns: complete ? 0 : 1 });
  return !complete && Number.isFinite(costUsd) && costUsd! > 0 ? `${label}+` : label;
}

function parts(counts: Counts): UsagePart[] {
  const total = counts.input + counts.cacheRead + counts.cacheWrite + counts.output;
  const rows: [UsagePartKind, number][] = [
    ['input', counts.input], ['cache-read', counts.cacheRead], ['cache-write', counts.cacheWrite], ['output', counts.output],
  ];
  return rows
    .filter(([, tokens]) => tokens > 0)
    .map(([kind, tokens]) => ({ kind, label: PART_LABELS[kind], tokens, share: total > 0 ? tokens / total : 0 }));
}

function cacheShare(counts: Counts): number | null {
  const prompt = counts.input + counts.cacheRead + counts.cacheWrite;
  return prompt > 0 ? counts.cacheRead / prompt : null;
}

function shareRows(rows: Omit<UsageModelRow, 'share'>[]): UsageModelRow[] {
  const total = rows.reduce((sum, row) => sum + row.tokens, 0);
  return rows
    .map(row => ({ ...row, share: total > 0 ? row.tokens / total : 0 }))
    .sort((a, b) => b.tokens - a.tokens || a.model.localeCompare(b.model));
}

/**
 * The card popover from the token analysis drill-down
 * (`GET /api/projects/{p}/token-usage/analysis/cards/{jobId}`): kinds and
 * models from the usage cube, duration from the timed events.
 */
export function breakdownFromCardDetail(detail: TokenAnalysisCardDetail, title: string): UsageBreakdown {
  const { card } = detail;
  const counts: Counts = { input: 0, cacheRead: 0, cacheWrite: 0, output: 0 };
  let reasoning: number | null = null;
  let calls = 0;
  const byModel = new Map<string, { tokens: number; costUsd: number; priced: boolean; roles: Set<string> }>();
  for (const slice of card.slices) {
    counts.input += slice.input;
    counts.cacheRead += slice.cacheRead;
    counts.cacheWrite += slice.cacheWrite;
    counts.output += slice.output;
    if (slice.reasoning != null) reasoning = (reasoning ?? 0) + slice.reasoning;
    calls += slice.calls;
    const model = slice.model || 'Unknown model';
    const row = byModel.get(model) ?? { tokens: 0, costUsd: 0, priced: true, roles: new Set<string>() };
    row.tokens += slice.input + slice.cacheRead + slice.cacheWrite + slice.output;
    row.costUsd += slice.costUsd;
    row.priced &&= slice.priced;
    row.roles.add(kindLabel(slice.kind));
    byModel.set(model, row);
  }
  const timed = detail.events.filter(event => event.durationMs != null && event.durationMs > 0);
  return {
    title,
    totalTokens: card.totalTokens,
    costLabel: usageCostLabel(card.costUsd, card.totalTokens, card.costComplete),
    parts: parts(counts),
    thinkingTokens: reasoning != null && reasoning > 0 ? reasoning : null,
    cacheShare: cacheShare(counts),
    calls: calls > 0 ? calls : null,
    durationMs: timed.length ? timed.reduce((sum, event) => sum + event.durationMs!, 0) : null,
    models: shareRows([...byModel].map(([model, row]) => ({
      model,
      role: [...row.roles].join(', '),
      tokens: row.tokens,
      costLabel: usageCostLabel(row.costUsd, row.tokens, row.priced) ?? '',
    }))),
    modelMismatch: false,
    source: 'Token analysis of the card',
  };
}

/**
 * A popover from a recorded call rollup (`TaskTokenSummary`): the card rollup
 * when the analysis has no record, or one run's own rollup.
 */
export function breakdownFromSummary(
  summary: TaskTokenSummary,
  title: string,
  options: { role: string; durationMs: number | null; source: string },
): UsageBreakdown {
  const counts: Counts = {
    input: summary.inputTokens ?? 0,
    cacheRead: summary.cacheReadTokens ?? 0,
    cacheWrite: summary.cacheCreationTokens ?? 0,
    output: summary.outputTokens ?? 0,
  };
  const total = summary.totalTokens || counts.input + counts.cacheRead + counts.cacheWrite + counts.output;
  const byModel = new Map<string, { tokens: number; costUsd: number | null; priced: boolean }>();
  for (const entry of summary.entries ?? []) {
    const tokens = (entry.inputTokens ?? 0) + (entry.outputTokens ?? 0)
      + (entry.cacheReadTokens ?? 0) + (entry.cacheCreationTokens ?? 0);
    if (tokens <= 0) continue;
    const model = entry.displayModel || entry.model || 'Unknown model';
    const row = byModel.get(model) ?? { tokens: 0, costUsd: null, priced: true };
    row.tokens += tokens;
    if (entry.estimatedApiCostUsd != null) row.costUsd = (row.costUsd ?? 0) + entry.estimatedApiCostUsd;
    row.priced &&= entry.modelPriced !== false;
    byModel.set(model, row);
  }
  return {
    title,
    totalTokens: total,
    costLabel: summary.estimatedApiCostUsd == null
      ? null : usageCostLabel(summary.estimatedApiCostUsd, total, summary.allModelsPriced !== false),
    parts: parts(counts),
    thinkingTokens: null,
    cacheShare: cacheShare(counts),
    calls: summary.calls > 0 ? summary.calls : null,
    durationMs: options.durationMs,
    models: shareRows([...byModel].map(([model, row]) => ({
      model,
      role: options.role,
      tokens: row.tokens,
      costLabel: row.costUsd == null ? '' : usageCostLabel(row.costUsd, row.tokens, row.priced) ?? '',
    }))),
    modelMismatch: summary.hasModelMismatch === true,
    source: options.source,
  };
}

/** One run's popover; null when the run recorded no usage. */
export function breakdownFromRun(run: RunRecord, title: string, role: string): UsageBreakdown | null {
  if (!run.tokenSummary) return null;
  return breakdownFromSummary(run.tokenSummary, title, {
    role,
    durationMs: run.durationSeconds != null && run.durationSeconds > 0 ? run.durationSeconds * 1000 : null,
    source: 'Recorded calls of this run',
  });
}

function median(values: number[]): number {
  const sorted = [...values].sort((a, b) => a - b);
  const middle = Math.floor(sorted.length / 2);
  return sorted.length % 2 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
}

/**
 * Difference of a card's tokens to the median of comparable cards: finished
 * cards of the same project and type with usage in the analysis window.
 * Null when fewer than {@link MEDIAN_MIN_SAMPLE} cards compare.
 */
export function medianDelta(
  cards: readonly TokenAnalysisCard[],
  self: { project: string; jobId: string; taskType: string | null; totalTokens: number },
): UsageMedianDelta | null {
  if (self.totalTokens <= 0) return null;
  const type = self.taskType?.toLowerCase() ?? null;
  const peers = cards.filter(card =>
    card.project.toLowerCase() === self.project.toLowerCase()
    && card.jobId !== self.jobId
    && !card.inFlight
    && card.totalTokens > 0
    && (type === null || card.taskType?.toLowerCase() === type));
  if (peers.length < MEDIAN_MIN_SAMPLE) return null;
  const middle = median(peers.map(card => card.totalTokens));
  if (middle <= 0) return null;
  return {
    delta: (self.totalTokens - middle) / middle,
    medianTokens: middle,
    sampleSize: peers.length,
    basis: `median of ${peers.length} finished ${type ?? ''}${type ? ' ' : ''}cards, last ${MEDIAN_WINDOW_DAYS} days`,
  };
}
