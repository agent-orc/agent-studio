import type { CliContextSource } from '../domain/tokens/run-timeline.model';
import { TIMELINE_KIND, type TaskTimelineEvent } from '../domain/tasks/task-timeline-event';

export interface TimelineDetailEntry {
  key: string;
  label: string;
  value: string;
}

export interface TimelineSourceDisclosure {
  label: string;
  origin: string | null;
  sources: CliContextSource[];
}

const KIND_LABELS: Readonly<Record<string, string>> = {
  [TIMELINE_KIND.promptCreated]: 'Prompt created',
  [TIMELINE_KIND.agentRunStarted]: 'Run started',
  [TIMELINE_KIND.quotaFallbackActivated]: 'Quota fallback activated',
  [TIMELINE_KIND.quotaAdmissionDecision]: 'Quota admission decision',
  [TIMELINE_KIND.loadThrottleDecision]: 'Run deferred for host load',
  [TIMELINE_KIND.runnerSlotAdmission]: 'Slot admitted',
  [TIMELINE_KIND.runContinuedAfterRestart]: 'Continuing after restart',
  [TIMELINE_KIND.runLostAcrossRestart]: 'Run lost across restart',
  [TIMELINE_KIND.integrationLease]: 'Integration lease',
  [TIMELINE_KIND.agentRunFinished]: 'Run finished',
  [TIMELINE_KIND.preStepStarted]: 'Pre-step started',
  [TIMELINE_KIND.preStepFinished]: 'Pre-step finished',
  [TIMELINE_KIND.postStepStarted]: 'Post-step started',
  [TIMELINE_KIND.postStepFinished]: 'Post-step finished',
  [TIMELINE_KIND.orchestratorEscalated]: 'Escalated to human',
  [TIMELINE_KIND.orchestratorSteered]: 'Steered',
  [TIMELINE_KIND.steerTimeoutResolved]: 'Steer timeout resolved',
  [TIMELINE_KIND.orchestratorVerdictAccepted]: 'Verdict accepted',
  [TIMELINE_KIND.qualityLoopReopened]: 'Re-opened',
  [TIMELINE_KIND.humanReviewDecided]: 'Human review decided',
  [TIMELINE_KIND.operatorRequeued]: 'Requeued by operator',
  [TIMELINE_KIND.postAcceptanceReviewReportRecorded]: 'Post-acceptance review recorded',
  [TIMELINE_KIND.taskReleased]: 'Released for dependents',
  [TIMELINE_KIND.laneChanged]: 'Lane changed',
  [TIMELINE_KIND.ownerMoveRefused]: 'Owner move refused',
  [TIMELINE_KIND.mergedIn]: 'Merged in',
  [TIMELINE_KIND.readOnlyContainmentViolation]: 'Containment violation',
  [TIMELINE_KIND.executionContext]: 'Execution context',
  [TIMELINE_KIND.taskSpawned]: 'Follow-up task spawned',
  [TIMELINE_KIND.externalCompletion]: 'Completed externally',
  [TIMELINE_KIND.deliveryUnverified]: 'Delivery unverified - stamp refused',
  [TIMELINE_KIND.integrationPendingWarning]: 'Delivery not integrated',
  [TIMELINE_KIND.integrationRecoveryQueued]: 'Integration recovery queued',
  [TIMELINE_KIND.mergeRoundStartedWithOpenDependency]: 'Merge round started',
  [TIMELINE_KIND.mergeStopped]: 'Stopped at the merge',
  [TIMELINE_KIND.integrationWithdrawn]: 'Delivery not merged',
  [TIMELINE_KIND.followUpConsumed]: 'Follow-up delivered',
  [TIMELINE_KIND.followUpSuperseded]: 'Follow-up superseded',
  [TIMELINE_KIND.steeringFeedback]: 'Steering receipt',
  [TIMELINE_KIND.continuationBaseRecorded]: 'Run base recorded',
  [TIMELINE_KIND.briefChanged]: 'Brief changed',
  [TIMELINE_KIND.routeChanged]: 'Route changed',
  [TIMELINE_KIND.distributionMove]: 'Distribution move',
  [TIMELINE_KIND.completionContentRefused]: 'Acceptance refused',
  [TIMELINE_KIND.completionContentOverridden]: 'Accepted with a reason',
  [TIMELINE_KIND.contentReviewRequested]: 'Content review requested',
  [TIMELINE_KIND.briefCheckPassed]: 'Brief check passed',
  [TIMELINE_KIND.briefCheckFindings]: 'Brief check findings',
  [TIMELINE_KIND.briefCheckUnavailable]: 'Brief check unavailable',
  [TIMELINE_KIND.briefCheckReleased]: 'Run anyway',
  [TIMELINE_KIND.briefCheckSkipped]: 'Brief check skipped',
};

/** Where a round's run base came from (AGT-3483), keyed by the event's `base` or `reason` detail. */
const RUN_BASE_ORIGINS: Readonly<Record<string, string>> = {
  'latest-result': 'latest result',
  explicit: 'requested ref',
  'review-fix-round': 'reviewed delivery',
};

const HIDDEN_DETAILS = new Set([
  'gap', 'reason', 'findings', 'attempt', 'maxAttempts', 'followUpPrompt', 'decisionId',
]);

const HIDDEN_BY_KIND: Readonly<Record<string, ReadonlySet<string>>> = {
  [TIMELINE_KIND.agentRunFinished]: new Set(['cli', 'status', 'durationSeconds']),
  [TIMELINE_KIND.runnerSlotAdmission]: new Set(['slot', 'maxParallelism']),
  [TIMELINE_KIND.executionContext]: new Set([
    'cli', 'source', 'sources', 'sourceItems', 'mcp', 'model', 'thinkingLevel', 'permissionMode',
  ]),
  [TIMELINE_KIND.laneChanged]: new Set(['from', 'to', 'designDecisionIds', 'designDecisionReason']),
  // The summary names both lanes and the branch.
  [TIMELINE_KIND.integrationWithdrawn]: new Set(['from', 'to', 'integrationBranch', 'stage']),
  // `released` is the title; the dependent key list is the audit value and stays.
  [TIMELINE_KIND.taskReleased]: new Set(['released']),
  [TIMELINE_KIND.taskSpawned]: new Set(['targetProject', 'targetKey', 'targetJobId']),
  [TIMELINE_KIND.externalCompletion]: new Set(['source']),
  [TIMELINE_KIND.steeringFeedback]: new Set(['identity', 'current']),
  // The title names the origin and the summary the mode; `source` is the entry point.
  [TIMELINE_KIND.continuationBaseRecorded]: new Set(['source', 'base', 'mode']),
  [TIMELINE_KIND.completionContentRefused]: new Set(['text']),
  // The title names the operation and both providers; the record is a link of its own.
  [TIMELINE_KIND.distributionMove]: new Set(['operation', 'decisionRecordId']),
};

/** Details shown even when the prose already carries them: the fact the row exists for. */
const ALWAYS_SHOWN_BY_KIND: Readonly<Record<string, ReadonlySet<string>>> = {
  // A fenced result ref embeds the SHA, but the run base SHA is what the operator checks.
  [TIMELINE_KIND.continuationBaseRecorded]: new Set(['sha']),
  // The title names the providers only; the full routes are the fact.
  [TIMELINE_KIND.distributionMove]: new Set(['from', 'to']),
};

/** Title verb of a distribution move by its `operation` detail (AGT-5243). */
const DISTRIBUTION_OPERATIONS: Readonly<Record<string, string>> = {
  apply: 'Distribution move applied',
  undo: 'Distribution move undone',
  end: 'Distribution move ended',
};

/** Decision record ids the Decisions route opens (`#/decisions/<id>`). */
const DECISION_RECORD_ID = /^DEC-[A-Z0-9]+-[0-9]+$/i;

const BRIEF_CHECK_DETAIL_LABELS: Readonly<Record<string, string>> = {
  model: 'Model', cost: 'Cost', guideVersion: 'Guide version', durationMs: 'Duration (ms)',
  items: 'Checklist items', cause: 'Cause', detail: 'Detail', findingCount: 'Findings',
  ...Object.fromEntries(Array.from({ length: 10 }, (_, index) => [`finding${index + 1}`, `Finding ${index + 1}`])),
};

const DETAIL_LABELS_BY_KIND: Readonly<Record<string, Readonly<Record<string, string>>>> = {
  [TIMELINE_KIND.briefCheckPassed]: BRIEF_CHECK_DETAIL_LABELS,
  [TIMELINE_KIND.briefCheckFindings]: BRIEF_CHECK_DETAIL_LABELS,
  [TIMELINE_KIND.briefCheckUnavailable]: BRIEF_CHECK_DETAIL_LABELS,
  [TIMELINE_KIND.briefCheckReleased]: BRIEF_CHECK_DETAIL_LABELS,
  [TIMELINE_KIND.briefCheckSkipped]: BRIEF_CHECK_DETAIL_LABELS,
  [TIMELINE_KIND.completionContentRefused]: {
    code: 'Refusal code',
    currentBriefVersion: 'Current brief',
    deliveryBriefVersion: 'Delivery brief',
    reviewBriefVersion: 'Reviewed brief',
  },
  [TIMELINE_KIND.completionContentOverridden]: {
    currentBriefVersion: 'Current brief',
    deliveryBriefVersion: 'Delivery brief',
    reviewBriefVersion: 'Reviewed brief',
  },
  [TIMELINE_KIND.distributionMove]: { from: 'From', to: 'To', moveId: 'Move' },
  [TIMELINE_KIND.continuationBaseRecorded]: {
    ref: 'Base ref',
    sha: 'Base SHA',
    resultAttemptId: 'Result attempt',
    reviewAttemptId: 'Review attempt',
  },
};

const DEFAULT_VALUES = new Set(['', '0', 'false', 'none', 'null', 'unknown', 'yolo']);
const COUNT_KEY = /(?:count|sources|mcp|artifacts|commits|items|files|created)$/i;

export function timelineKindLabel(kind: string): string {
  return KIND_LABELS[kind] ?? humanize(kind);
}

export function timelineEventTitle(event: TaskTimelineEvent): string {
  if (event.kind === TIMELINE_KIND.steeringFeedback) {
    const subject = clean(event.summary)?.split(':')[0] ?? 'Steering';
    const state = clean(event.details?.['state']) ?? 'recorded';
    return `${subject[0].toUpperCase()}${subject.slice(1)} ${state}`;
  }
  if (event.kind === TIMELINE_KIND.agentRunStarted) {
    return 'Run started';
  }

  if (event.kind === TIMELINE_KIND.agentRunFinished) {
    const status = clean(event.details?.['status']) ?? statusFromRunSummary(event.summary);
    const outcome = status === 'completed'
      ? 'finished'
      : status === 'failed'
        ? 'failed'
        : status === 'stopped' || status === 'cancelled'
          ? 'stopped'
          : 'ended';
    const duration = runDuration(event);
    return `Run ${outcome}${duration ? ` · ${duration}` : ''}`;
  }

  if (isPipelineStep(event.kind)) {
    const phase = event.kind.startsWith('pre_') ? 'Pre-step' : 'Post-step';
    const recordedReason = clean(event.details?.['reason'])?.toLowerCase();
    const rawStatus = clean(event.details?.['status'])?.toLowerCase();
    const recordedStatus = rawStatus === 'skipped' && recordedReason === 'no verify commands derivable'
      ? 'notapplicable'
      : rawStatus;
    const status = event.kind.endsWith('_started')
      ? 'started'
      : recordedStatus === 'passed'
        ? 'passed'
        : recordedStatus === 'failed'
          ? 'failed'
          : recordedStatus === 'skipped'
            ? 'skipped'
            : recordedStatus === 'notapplicable' || recordedStatus === 'not-applicable'
              ? 'not applicable'
          : 'finished';
    const subject = stepSummarySubject(event.summary);
    return `${phase} ${status}${subject ? ` · ${subject}` : ''}`;
  }

  if (event.kind === TIMELINE_KIND.runnerSlotAdmission) {
    const slot = clean(event.details?.['slot']);
    const maximum = clean(event.details?.['maxParallelism']);
    return `Slot admitted${slot && maximum ? ` · ${slot}/${maximum}` : ''}`;
  }

  if (event.kind === TIMELINE_KIND.humanReviewDecided) {
    const decision = clean(event.details?.['decision'])?.toLowerCase();
    if (decision === 'accept') return 'Human review accepted';
    if (decision === 'reject') return 'Human review rejected';
    if (decision === 'reissue') return 'Human review requested changes';
    // AGT-3670: the Reviewer's send back; the summary carries the note.
    if (decision === 'send-back') return 'Human review sent back';
  }

  if (event.kind === TIMELINE_KIND.operatorRequeued) {
    const reason = clean(event.details?.['reason']);
    return `Requeued by operator${reason ? ` · ${reason}` : ''}`;
  }

  if (event.kind === TIMELINE_KIND.laneChanged && clean(event.summary)) {
    return `Lane changed · ${event.summary.trim()}`;
  }

  // AGT-2709: the release flag is reversible, so the row has to name the
  // direction rather than reuse the one kind label for both decisions.
  if (event.kind === TIMELINE_KIND.taskReleased) {
    return clean(event.details?.['released']) === 'false'
      ? 'Release withdrawn'
      : 'Released for dependents';
  }

  if (event.kind === TIMELINE_KIND.taskSpawned) {
    const key = clean(event.details?.['targetKey']);
    const project = clean(event.details?.['targetProject']);
    if (key && project) return `Follow-up spawned · ${key} in ${project}`;
    if (key) return `Follow-up spawned · ${key}`;
  }

  if (event.kind === TIMELINE_KIND.externalCompletion) {
    const source = clean(event.details?.['source']);
    if (source) return `Completed externally · ${source}`;
  }

  if (event.kind === TIMELINE_KIND.integrationPendingWarning) {
    const branch = clean(event.details?.['integrationBranch']);
    return `Delivery pending${branch ? ` · ${branch}` : ''}`;
  }

  if (event.kind === TIMELINE_KIND.followUpConsumed) {
    const run = clean(event.runId);
    return `Follow-up delivered${run ? ` to run ${run}` : ''}`;
  }

  if (event.kind === TIMELINE_KIND.followUpSuperseded) {
    return 'Follow-up superseded by completion';
  }

  if (event.kind === TIMELINE_KIND.distributionMove) {
    const title = DISTRIBUTION_OPERATIONS[clean(event.details?.['operation']) ?? ''] ?? 'Distribution move';
    const from = providerOf(event.details?.['from']);
    const to = providerOf(event.details?.['to']);
    return from && to ? `${title} · ${from} to ${to}` : title;
  }

  if (event.kind === TIMELINE_KIND.continuationBaseRecorded) {
    const origin = RUN_BASE_ORIGINS[clean(event.details?.['base']) ?? '']
      ?? RUN_BASE_ORIGINS[clean(event.details?.['reason']) ?? ''];
    return origin ? `Run base · ${origin}` : 'Run base recorded';
  }

  return timelineKindLabel(event.kind);
}

export function timelineEventSummary(event: TaskTimelineEvent): string | null {
  const summary = clean(event.summary);
  if (!summary) return null;
  if (event.kind === TIMELINE_KIND.executionContext
    || event.kind === TIMELINE_KIND.laneChanged
    || event.kind === TIMELINE_KIND.taskSpawned
    || event.kind === TIMELINE_KIND.taskReleased
    || event.kind === TIMELINE_KIND.externalCompletion
    || event.kind === TIMELINE_KIND.followUpConsumed
    || event.kind === TIMELINE_KIND.followUpSuperseded
    || event.kind === TIMELINE_KIND.postAcceptanceReviewReportRecorded
    || event.kind === TIMELINE_KIND.distributionMove) {
    return null;
  }
  if (event.kind === TIMELINE_KIND.agentRunStarted
    && /^(?:\S+\s+)?(?:CLI\s+)?(?:run\s+)?start(?:ed)?$/i.test(summary)) {
    return null;
  }
  if (event.kind === TIMELINE_KIND.agentRunFinished
    && /^(?:\S+\s+)?run\s+(?:completed|failed|stopped|cancelled|unknown)(?:\s+after\s+[\d.,]+\s*s)?$/i.test(summary)) {
    return null;
  }
  if (isPipelineStep(event.kind) && stepSummarySubject(summary)) return null;
  if (event.kind === TIMELINE_KIND.humanReviewDecided
    && /^human review (?:accepted|rejected|requested changes)\b/i.test(summary)) {
    return null;
  }
  if (event.kind === TIMELINE_KIND.operatorRequeued
    && /^operator (?:reopened|requeued)\b/i.test(summary)) {
    return null;
  }

  const withoutRepeatedLead = compactSummary(event.kind, summary);
  if (!withoutRepeatedLead) return null;

  const normalizedSummary = normalize(withoutRepeatedLead);
  const normalizedTitle = normalize(timelineEventTitle(event));
  const normalizedKind = normalize(timelineKindLabel(event.kind));
  if (normalizedSummary === normalizedTitle || normalizedSummary === normalizedKind) return null;
  return withoutRepeatedLead;
}

export function timelineEventReason(event: TaskTimelineEvent): string | null {
  // A run base's `reason` is its machine reason code; the title already says it in words.
  if (event.kind === TIMELINE_KIND.continuationBaseRecorded) return null;
  const reason = clean(event.details?.['reason']);
  if (!reason || DEFAULT_VALUES.has(reason.toLowerCase())) return null;
  const story = normalize(`${timelineEventTitle(event)} ${timelineEventSummary(event) ?? ''}`);
  return story.includes(normalize(reason)) ? null : reason;
}

/**
 * The decision record a distribution move links (AGT-5248, QD-D6 option B):
 * its id and the Decisions route that opens it, or null for other kinds.
 */
export function timelineDecisionRecordLink(event: TaskTimelineEvent): { id: string; href: string } | null {
  if (event.kind !== TIMELINE_KIND.distributionMove) return null;
  const id = clean(event.details?.['decisionRecordId']);
  return id && DECISION_RECORD_ID.test(id) ? { id, href: `#/decisions/${id.toUpperCase()}` } : null;
}

export function timelineDesignDecisionIds(event: TaskTimelineEvent): string[] {
  return event.kind === TIMELINE_KIND.laneChanged
    ? (event.details?.['designDecisionIds'] ?? '').split(',').filter(id => DECISION_RECORD_ID.test(id)) : [];
}

export function timelineDetailEntries(event: TaskTimelineEvent): TimelineDetailEntry[] {
  const details = event.details;
  if (!details) return [];
  const hiddenForKind = HIDDEN_BY_KIND[event.kind] ?? new Set<string>();
  const labels = DETAIL_LABELS_BY_KIND[event.kind] ?? {};
  const alwaysShown = ALWAYS_SHOWN_BY_KIND[event.kind] ?? new Set<string>();
  const story = normalize(`${timelineEventTitle(event)} ${timelineEventSummary(event) ?? ''}`);

  return Object.entries(details)
    .filter(([key, value]) => {
      if (HIDDEN_DETAILS.has(key) || hiddenForKind.has(key)) return false;
      const cleaned = clean(value);
      if (!cleaned || DEFAULT_VALUES.has(cleaned.toLowerCase())) return false;
      if (cliIsImpliedByModel(key, details)) return false;
      if (COUNT_KEY.test(key) && /^\d+$/.test(cleaned)) return false;
      if (alwaysShown.has(key)) return true;
      return normalize(cleaned).length < 3 || !story.includes(normalize(cleaned));
    })
    .map(([key, value]) => ({ key, label: labels[key] ?? humanize(key), value: value.trim() }));
}

export function executionContextDisclosure(
  event: TaskTimelineEvent,
  fallbackSources: readonly CliContextSource[] = [],
): TimelineSourceDisclosure | null {
  if (event.kind !== TIMELINE_KIND.executionContext) return null;
  const sources = parseSources(event.details?.['sourceItems']);
  const resolved = sources.length > 0 ? sources : [...fallbackSources];
  const count = resolved.length;
  if (count === 0) return null;

  const source = clean(event.details?.['source']);
  const cli = clean(event.details?.['cli']);
  const origin = source === 'init-frame'
    ? 'CLI init frame'
    : source === 'convention'
      ? `${titleCase(cli ?? 'CLI')} config conventions`
      : source;
  return {
    label: `${count} source${count === 1 ? '' : 's'}`,
    origin,
    sources: resolved,
  };
}

function runDuration(event: TaskTimelineEvent): string | null {
  const raw = clean(event.details?.['durationSeconds'])
    ?? event.summary.match(/\bafter\s+([\d.,]+)\s*s\b/i)?.[1]
    ?? null;
  if (!raw) return null;
  const seconds = Number.parseFloat(raw.replace(',', '.'));
  if (!Number.isFinite(seconds) || seconds < 0) return null;
  return `${seconds.toLocaleString('en-US', { maximumFractionDigits: 1 })}s`;
}

function statusFromRunSummary(summary: string): string | null {
  return summary.match(/\brun\s+(completed|failed|stopped|cancelled|unknown)\b/i)?.[1]?.toLowerCase() ?? null;
}

function isPipelineStep(kind: string): boolean {
  return kind === TIMELINE_KIND.preStepStarted
    || kind === TIMELINE_KIND.preStepFinished
    || kind === TIMELINE_KIND.postStepStarted
    || kind === TIMELINE_KIND.postStepFinished;
}

function stepSummarySubject(summary: string): string | null {
  const match = clean(summary)?.match(/^(.+?)\s+(?:started|completed|finished|passed|failed|skipped|not applicable)\.?$/i);
  return match?.[1] ? sentenceCase(match[1]) : null;
}

function compactSummary(kind: string, summary: string): string {
  const patterns: Readonly<Partial<Record<string, RegExp>>> = {
    [TIMELINE_KIND.loadThrottleDecision]: /^launch deferred while\s+/i,
    [TIMELINE_KIND.runnerSlotAdmission]: /^admitted to slot \d+\s*\/\s*\d+\s*:\s*/i,
    [TIMELINE_KIND.runContinuedAfterRestart]: /^continuing after restart\s*:\s*/i,
    [TIMELINE_KIND.runLostAcrossRestart]: /^run lost across restart\s*:\s*/i,
    [TIMELINE_KIND.integrationLease]: /^integration lease\s+/i,
    [TIMELINE_KIND.orchestratorSteered]: /^steered\s+/i,
    [TIMELINE_KIND.steerTimeoutResolved]: /^steer timeout\s+/i,
    [TIMELINE_KIND.qualityLoopReopened]: /^re-opened\s*:\s*/i,
    [TIMELINE_KIND.orchestratorEscalated]: /^escalated(?: to human)?\s+/i,
    [TIMELINE_KIND.integrationRecoveryQueued]: /^integration recovery queued\s*:\s*/i,
  };
  if (kind === TIMELINE_KIND.integrationPendingWarning) {
    const detail = summary.match(/:\s*(.+)$/)?.[1];
    return detail ? sentenceCase(detail) : '';
  }
  const pattern = patterns[kind];
  return pattern ? sentenceCase(summary.replace(pattern, '')) : summary;
}

function parseSources(raw: string | undefined): CliContextSource[] {
  if (!raw) return [];
  try {
    const value: unknown = JSON.parse(raw);
    if (!Array.isArray(value)) return [];
    return value
      .filter((item): item is Record<string, unknown> => !!item && typeof item === 'object')
      .map(item => ({
        kind: typeof item['kind'] === 'string' ? item['kind'] : '',
        label: typeof item['label'] === 'string' ? item['label'] : 'Context source',
        path: typeof item['path'] === 'string' ? item['path'] : null,
        exists: typeof item['exists'] === 'boolean' ? item['exists'] : null,
        detail: typeof item['detail'] === 'string' ? item['detail'] : null,
      }));
  } catch {
    return [];
  }
}

/** The provider of a `cli/model/thinking` route detail. */
function providerOf(route: string | undefined): string | null {
  const cli = clean(route)?.split('/')[0];
  return cli ? titleCase(cli) : null;
}

function clean(value: string | null | undefined): string | null {
  const result = value?.trim();
  return result ? result : null;
}

function normalize(value: string): string {
  return value.toLowerCase().replace(/[^a-z0-9]+/g, ' ').trim();
}

function cliIsImpliedByModel(key: string, details: Readonly<Record<string, string>>): boolean {
  if (key === 'cli') return clean(details['model']) != null;
  if (!key.endsWith('Cli')) return false;
  return clean(details[`${key.slice(0, -3)}Model`]) != null;
}

function humanize(value: string): string {
  const spaced = value
    .replace(/[_-]+/g, ' ')
    .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
    .trim();
  return spaced ? spaced[0].toUpperCase() + spaced.slice(1) : value;
}

function titleCase(value: string): string {
  return value.length > 0 ? value[0].toUpperCase() + value.slice(1) : value;
}

function sentenceCase(value: string): string {
  const cleaned = value.trim();
  return cleaned.length > 0 ? cleaned[0].toUpperCase() + cleaned.slice(1) : '';
}
