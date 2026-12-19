import type { RunRecord } from '../../domain/tokens/run-timeline.model';
import type { TaskTokenSummary } from '../../domain/tokens/task-token-summary.model';
import type { TaskInfo } from '../../models/task.model';

/**
 * What a hover inspector anchor points at (AGT-5028). The popover resolves
 * the content from existing usage and decision record APIs on first open.
 */
export type HoverInspectorTarget = CardUsageTarget | RunUsageTarget | DecisionTarget;

/** Usage of a whole card: the token analysis drill-down of the card. */
export interface CardUsageTarget {
  readonly kind: 'card';
  readonly project: string;
  readonly jobId: string;
  /** Short label for the popover heading, such as the card key. */
  readonly label: string;
  /** Card type used to pick comparable cards for the median. */
  readonly taskType: string | null;
  /** Card rollup used when the analysis has no record of the card. */
  readonly fallback: TaskTokenSummary | null;
}

/** Usage of one run of a card, from the run's own token rollup. */
export interface RunUsageTarget {
  readonly kind: 'run';
  readonly label: string;
  /** Why the run started, shown as the role of its models. */
  readonly role: string;
  readonly run: RunRecord;
}

/** One decision record, by its key such as `DEC-AGT-12`. */
export interface DecisionTarget {
  readonly kind: 'decision';
  readonly id: string;
}

/** The usage target of a card from its board or detail payload. */
export function cardUsageTarget(task: TaskInfo): CardUsageTarget {
  return {
    kind: 'card',
    project: task.projectName,
    jobId: task.id,
    label: task.key || task.id,
    taskType: task.taskType ?? null,
    fallback: task.tokenSummary ?? null,
  };
}

/** Stable identity of a target; a changed key closes an open popover. */
export function hoverInspectorKey(target: HoverInspectorTarget): string {
  switch (target.kind) {
    case 'card': return `card:${target.project}/${target.jobId}`;
    case 'run': return `run:${target.label}:${target.run.index}:${target.run.startedAt}`;
    case 'decision': return `decision:${target.id.toUpperCase()}`;
  }
}

export type UsagePartKind = 'input' | 'cache-read' | 'cache-write' | 'output';

/** One token kind with its share of the total. */
export interface UsagePart {
  readonly kind: UsagePartKind;
  readonly label: string;
  readonly tokens: number;
  readonly share: number;
}

/** One model with the steps it ran, its tokens, cost and share. */
export interface UsageModelRow {
  readonly model: string;
  readonly role: string;
  readonly tokens: number;
  readonly costLabel: string;
  readonly share: number;
}

/** Difference of this card to the median of comparable cards. */
export interface UsageMedianDelta {
  /** Fraction, such as 0.12 for 12 % above the median. */
  readonly delta: number;
  readonly medianTokens: number;
  readonly sampleSize: number;
  readonly basis: string;
}

/** Everything the usage popover shows; a field the source lacks is null. */
export interface UsageBreakdown {
  readonly title: string;
  readonly totalTokens: number;
  readonly costLabel: string | null;
  readonly parts: readonly UsagePart[];
  /** Reasoning tokens, a reported subset of output; null when not reported. */
  readonly thinkingTokens: number | null;
  /** Cache reads over all prompt tokens (input, cache read, cache write). */
  readonly cacheShare: number | null;
  readonly calls: number | null;
  readonly durationMs: number | null;
  readonly models: readonly UsageModelRow[];
  /** A recorded call reported a different model than the card pinned. */
  readonly modelMismatch: boolean;
  /** Where the numbers come from, shown in the footer. */
  readonly source: string;
}
