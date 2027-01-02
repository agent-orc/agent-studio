import { QUOTA_RESET_HEADLINE } from '../../../../models/ready-wait-reason';
import { isTerminalTaskState, TaskState, integrationRecordTooltip, latestIntegratedRecord } from '../../../../models/task.model';
import type { TaskInfo, ClientSummary, CliType, TagRegistryEntry, AutoLoopSnapshot, PendingIntent, TaskMode } from '../../../../models/task.model';
import type { TaskCommitInfo } from '../../../../features/git';
import type { StructuredTooltip } from 'coding-agent-chat/shared';
import type { MenuItem } from '@studio/ui/components/menu/index';
import type { AutoReviewStatusView } from '../../../../services/auto-review-status.store';
import { cliTypeLabel, shortModelName, taskModeIcon, taskModeLabel } from '../../../../services/format.util';
import { shouldShowFailureToast } from '../../../task-detail/services/run-outcome.util';
import { buildThinkingLevelIndicator, type ThinkingLevelIndicator } from '../../../../services/thinking-level.util';
import { phaseStaticLabel } from '../../../../services/lifecycle-phase.util';
import { browserTimeZone, formatZonedWithUtc } from '../../../../services/usage-time.util';
import { isCapacityWait, isTaskRunActive, resolveRunActivityKind, resultUploadHeadline, type StalledTaskState } from '../../../../services/run-activity.util';
import { buildTokenCostTooltip, formatTokenCostDisplay } from '../../../tokens';
import { laneName, lanePresentation } from '../../../../models/lane-presentation';
import { laneMoveRefusal, laneMoveRefusalText } from '../../../../models/lane-move-guard';
import { MANUAL_MOVE_LANES, manualMoveSkipsExecution } from '../../../task-detail/state/triage-actions.model';
import type { IconName } from '../../../../models/icon-name';
import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { StudioIconName } from '@studio/ui/components/studio-icon/studio-icon.component';
import { capacityWaitHeadline } from '../../../../components/task-live-status/task-live-status.util';
import { dependencyTone, issueTone } from './task-card-status-tones';

export function taskTypeIconName(kind: string): StudioIconName {
  if (kind === 'bug') return 'warn';
  if (kind === 'feature') return 'plus';
  return 'dot';
}

export interface TaskTypeChip {
  kind: string;
  label: string;
  icon: string;
  tooltip: string;
}

export interface TaskTokenBubbleEntry {
  ts: string;
  tsLabel: string;
  model: string | null;
  total: number;
  /** Cost estimate priced at this entry's own timestamp, not today's rate. */
  costLabel: string;
  pinnedModel: string | null;
  modelMismatch: boolean;
}

export interface TaskTokenBubble {
  label: string;
  total: number;
  input: number;
  output: number;
  cacheRead: number;
  cacheWrite: number;
  /** Short single-line honest total, e.g. "$1.25" or "incomplete (1 run without price)". */
  costLine: string;
  /** Full estimate caveat + pricing-gap detail; rendered in a hover tooltip, not inline. */
  costTooltip: string;
  model: string | null;
  lastUpdate: string | null;
  tier: 'neutral' | 'blue' | 'mauve' | 'peach';
  entries: TaskTokenBubbleEntry[];
  hasModelMismatch: boolean;
}

const FILE_LIST_MAX = 12;

export function buildTaskTypeChip(taskType: TaskInfo['taskType']): TaskTypeChip {
  const type = (taskType || 'chore').toLowerCase();
  if (type === 'bug') return { kind: 'bug', label: 'Bug', icon: 'warn', tooltip: 'Task type: Bug' };
  if (type === 'feature' || type === 'user-story') {
    return { kind: 'feature', label: 'Feature', icon: 'plus', tooltip: 'Task type: Feature' };
  }
  return { kind: 'chore', label: 'Chore', icon: 'dot', tooltip: 'Task type: Chore (default)' };
}

export interface ModeBadge {
  mode: TaskMode;
  label: string;
  icon: IconName;
  tooltip: string;
}

const MODE_TOOLTIP: Record<Exclude<TaskMode, 'coding'>, string> = {
  planning: 'Planning mode: read-only. The agent investigates and produces a plan without writing source.',
  research: 'Research mode: read-only with web access. The agent gathers information and reports findings.',
  concept: 'Concept mode: one docs-only Dossier awaiting human review.',
};

/**
 * Mode badge for the card. Only non-coding modes get a badge so that the board
 * stays quiet for the common case (coding is the default) while planning and
 * research cards are immediately recognizable. Returns null for coding or when
 * the field is absent (older payloads).
 */
export function buildModeBadge(mode: TaskInfo['mode']): ModeBadge | null {
  if (mode !== 'planning' && mode !== 'research' && mode !== 'concept') return null;
  return {
    mode,
    label: taskModeLabel(mode),
    icon: taskModeIcon(mode),
    tooltip: MODE_TOOLTIP[mode],
  };
}

export function buildCommitTooltip(commit: TaskInfo['commit']): StructuredTooltip | string {
  if (!commit) return '';
  const subject = (commit.message || '').split('\n')[0];
  const files = commit.files ?? [];
  const title = `${commit.shortSha} - ${commit.filesChanged} file(s) changed`;
  const parts: string[] = [];
  if (subject) {
    parts.push(`<div>${escapeHtml(subject)}</div>`);
  }
  if (files.length > 0) {
    const shown = files.slice(0, FILE_LIST_MAX);
    const overflow = files.length - shown.length;
    const items = shown
      .map((file) => `<li><code>${escapeHtml(file)}</code></li>`)
      .join('');
    parts.push(`<ul>${items}</ul>`);
    if (overflow > 0) {
      parts.push(`<div><small>+${overflow} more file(s)</small></div>`);
    }
  }
  if (parts.length === 0) {
    return { title, body: `${commit.filesChanged} file(s) changed` };
  }
  return { title, body: parts.join('') };
}

/** Newest-first commit chain for a task. SSOT: prefer `commits[]`; fall back
 *  to the legacy singular `commit` only when `commits[]` is absent/empty, so
 *  older payloads still render. Never sources from repo HEAD. */
export function commitChainOf(job: TaskInfo): TaskCommitInfo[] {
  const chain = job.commits && job.commits.length > 0
    ? job.commits
    : (job.commit ? [job.commit] : []);
  // Stored oldest -> newest; the card shows the latest commit first.
  return [...chain].reverse();
}

export interface CommitRowView {
  shortSha: string;
  subject: string;
  filesChanged: number;
  hasFiles: boolean;
  tooltip: StructuredTooltip | string;
}

export interface CommitChainView {
  variant: 'full' | 'review';
  rows: CommitRowView[];
  moreCount: number;
  totalCount: number;
  anyFiles: boolean;
  moreTooltip: StructuredTooltip | string;
}

/** How many commit rows the card renders before collapsing to "+N more"
 *  (AC#4: 2-3 commits show in full; >3 show top-3 plus a disclosure). */
const COMMIT_ROWS_MAX = 3;

function commitSubject(commit: TaskCommitInfo): string {
  return (commit.message || '').split('\n')[0].trim();
}

export function buildCommitChainView(job: TaskInfo, variant: 'full' | 'review'): CommitChainView | null {
  const chain = commitChainOf(job);
  if (chain.length === 0 && job.commitSummary) {
    const summary = job.commitSummary;
    // A board card names the chain length once, as commitCount.
    const count = job.commitCount ?? 1;
    return {
      variant,
      rows: [{
        shortSha: summary.latestShortSha,
        subject: summary.latestSubject,
        filesChanged: summary.latestFilesChanged,
        hasFiles: summary.hasFiles,
        tooltip: summary.latestSubject,
      }],
      moreCount: Math.max(0, count - 1),
      totalCount: count,
      anyFiles: summary.hasFiles,
      moreTooltip: count > 1 ? `${count - 1} earlier commits. Open the task for the full chain.` : '',
    };
  }
  if (chain.length === 0) return null;
  const shown = chain.slice(0, COMMIT_ROWS_MAX);
  const rows: CommitRowView[] = shown.map((c) => ({
    shortSha: c.shortSha,
    subject: commitSubject(c),
    filesChanged: c.filesChanged,
    hasFiles: (c.files?.length ?? 0) > 0,
    tooltip: buildCommitTooltip(c),
  }));
  const rest = chain.slice(COMMIT_ROWS_MAX);
  return {
    variant,
    rows,
    moreCount: rest.length,
    totalCount: chain.length,
    anyFiles: rows.some((r) => r.hasFiles),
    moreTooltip: rest.length > 0 ? buildMoreCommitsTooltip(rest) : '',
  };
}

function buildMoreCommitsTooltip(rest: TaskCommitInfo[]): StructuredTooltip {
  const items = rest
    .map((c) => `<li><code>${escapeHtml(c.shortSha)}</code> ${escapeHtml(commitSubject(c))} <small>(${c.filesChanged} file(s))</small></li>`)
    .join('');
  return { title: `${rest.length} more commit(s)`, body: `<ul>${items}</ul>` };
}

// Lanes where the per-task commit chain is shown. Review lanes render the
// `review` variant; 3-progress shows the `full` variant that prefixes each row
// with the ⏺ glyph so the working agent can correlate it with its own
// auto-commit. Every other lane hides the chain entirely.
const COMMIT_PILL_LANES = new Set<string>([TaskState.Progress, TaskState.AutoReview, TaskState.HumanReview, TaskState.Escalated, '4-review']);
const COMMIT_REVIEW_LANES = new Set<string>([TaskState.AutoReview, TaskState.HumanReview, TaskState.Escalated, '4-review']);

/** Which commit-chain variant a lane renders, or null when the lane shows no
 *  chain. Keeps the lane->variant policy in one testable place instead of as
 *  component statics. */
export function commitChainVariant(state: string): 'full' | 'review' | null {
  if (!COMMIT_PILL_LANES.has(state)) return null;
  return COMMIT_REVIEW_LANES.has(state) ? 'review' : 'full';
}

/** Chain-aware commit tooltip. A single commit reuses the per-commit file
 *  list; a multi-commit chain lists every SHA with its subject and the rolled
 *  up file-change total. Empty chain -> no tooltip. Never sources repo HEAD. */
export function buildCommitChainTooltip(job: TaskInfo): StructuredTooltip | string {
  const chain = commitChainOf(job);
  if (chain.length === 0 && job.commitSummary) {
    const summary = job.commitSummary;
    return `${job.commitCount ?? 1} commit(s). Latest: ${summary.latestShortSha} ${summary.latestSubject}. Open the task for the full chain.`;
  }
  if (chain.length === 0) return '';
  if (chain.length === 1) return buildCommitTooltip(chain[0]);
  const totalFiles = chain.reduce((sum, c) => sum + (c.filesChanged ?? 0), 0);
  const items = chain
    .map((c) => `<li><code>${escapeHtml(c.shortSha)}</code> ${escapeHtml(commitSubject(c))} <small>(${c.filesChanged} file(s))</small></li>`)
    .join('');
  return {
    title: `${chain.length} commits - ${totalFiles} file(s) changed`,
    body: `<ul>${items}</ul>`,
  };
}

export interface CommitEmptyBadge {
  tone: 'no-code' | 'discovery' | 'integrated';
  label: string;
  tooltip: string;
}

/** Zero-commit diagnostic for review-lane cards (AC#3, bug (3)). Only fires in
 *  review lanes and only when the attributed chain is genuinely empty.
 *  `codeActivityDetected` (scanner signal, never repo HEAD) and the canonical
 *  delivery ref disambiguate the two cases the operator could not tell apart:
 *   - `false` -> analysis-only task: a calm "no code changes" badge.
 *   - `true` or a delivery ref -> work exists but no commit is attributed: an amber
 *     "commit discovery pending" diagnostic so a lost/undiscovered commit is
 *     visibly different from a correct no-op. */
export function buildCommitEmptyBadge(job: TaskInfo): CommitEmptyBadge | null {
  if (!COMMIT_REVIEW_LANES.has(job.state)) return null;
  if (commitChainOf(job).length > 0 || (job.commitCount ?? 0) > 0) return null;
  const record = latestIntegratedRecord(job.integrationRecords);
  if (record) {
    return { tone: 'integrated', label: 'integrated via operator merge', tooltip: integrationRecordTooltip(record) };
  }
  const deliveryRef = job.integration?.deliveryRef?.trim() || null;
  if (job.codeActivityDetected || deliveryRef) {
    return {
      tone: 'discovery',
      label: 'commit discovery pending',
      tooltip: deliveryRef
        ? `Delivery ref ${deliveryRef} exists, but no commit is attributed to this task yet. Open the task and check the Git view: the attribution backfill may still be pending, or the rule could not associate the delivered commit. This is NOT an analysis-only task.`
        : 'This task moved repository HEAD during a run, but no commit is attributed to it yet. Open the task and check the Git view: the attribution backfill may still be pending, or a commit landed that the rule could not associate. This is NOT an analysis-only task.',
    };
  }
  return {
    tone: 'no-code',
    label: 'no code changes',
    tooltip: 'No commit is attributed to this task and no run moved repository HEAD. This is an analysis-only / no-op task by design, not a lost commit.',
  };
}

export function buildTokenBubble(tokenSummary: TaskInfo['tokenSummary']): TaskTokenBubble | null {
  if (!tokenSummary) return null;
  const input = tokenSummary.inputTokens ?? 0;
  const output = tokenSummary.outputTokens ?? 0;
  const cacheRead = tokenSummary.cacheReadTokens ?? 0;
  const cacheWrite = tokenSummary.cacheCreationTokens ?? 0;
  const total = input + output + cacheRead + cacheWrite;
  // A run that ended without usage leaves a zero-token unpriced marker
  // (AGT-4660); the bubble stays visible so the missing receipt is seen.
  const markers = (tokenSummary.entries ?? []).filter((entry) => !!entry.unpricedReason).length;
  const unpricedWithoutUsage = total <= 0 && (markers > 0 || tokenSummary.allModelsPriced === false);
  if (total <= 0 && !unpricedWithoutUsage) return null;
  const tier = total >= 5_000_000 ? 'peach'
    : total >= 500_000 ? 'mauve'
      : total >= 50_000 ? 'blue'
        : 'neutral';
  const entries = (tokenSummary.entries ?? []).map((entry) => {
    const entryTotal = (entry.inputTokens ?? 0) + (entry.outputTokens ?? 0) + (entry.cacheReadTokens ?? 0) + (entry.cacheCreationTokens ?? 0);
    return {
      ts: entry.ts,
      tsLabel: formatZonedWithUtc(entry.ts, browserTimeZone()) ?? entry.ts,
      model: entry.displayModel ?? entry.model,
      total: entryTotal,
      // Each run is priced with the rate valid on its own timestamp
      // (entry.estimatedApiCostUsd), never today's rate.
      costLabel: entry.unpricedReason
        ? `no usage reported (${entry.unpricedReason})`
        : formatTokenCostDisplay({
          costUsd: entry.estimatedApiCostUsd,
          totalTokens: entryTotal,
          unpricedRuns: entry.modelPriced ? 0 : 1,
        }),
      pinnedModel: entry.pinnedModel ?? null,
      modelMismatch: entry.modelMismatch === true,
    };
  });
  const unpricedRuns = (tokenSummary.entries ?? [])
    .filter((entry) => !entry.modelPriced && (!!entry.unpricedReason
      || (entry.inputTokens ?? 0) + (entry.outputTokens ?? 0) + (entry.cacheReadTokens ?? 0) + (entry.cacheCreationTokens ?? 0) > 0))
    .length || (tokenSummary.allModelsPriced === false && !tokenSummary.entries?.length ? 1 : 0);
  return {
    label: formatTokens(total),
    total,
    input,
    output,
    cacheRead,
    cacheWrite,
    costLine: unpricedWithoutUsage
      ? 'no usage reported'
      : formatTokenCostDisplay({ costUsd: tokenSummary.estimatedApiCostUsd, totalTokens: total, unpricedRuns }),
    costTooltip: buildTokenCostTooltip({
      costUsd: tokenSummary.estimatedApiCostUsd,
      priceKnown: tokenSummary.allModelsPriced !== false,
      totalTokens: total,
      unpricedRuns,
    }),
    model: tokenSummary.lastModel ?? null,
    lastUpdate: formatZonedWithUtc(tokenSummary.lastUpdate, browserTimeZone()),
    tier,
    entries,
    hasModelMismatch: tokenSummary.hasModelMismatch === true
      || entries.some((entry) => entry.modelMismatch),
  };
}

/** Compact tokens label: 850 -> "850", 2400 -> "2.4k", 850000 -> "850k", 3_100_000 -> "3.1M". */
export function formatTokens(n: number): string {
  if (!isFinite(n) || n <= 0) return '0';
  if (n < 1000) return Math.round(n).toString();
  if (n < 1_000_000) {
    const k = n / 1000;
    return (k >= 100 ? Math.round(k) : Number(k.toFixed(1))) + 'k';
  }
  const m = n / 1_000_000;
  return (m >= 100 ? Math.round(m) : Number(m.toFixed(1))) + 'M';
}

export function formatShortTime(iso: string): string {
  try {
    return new Date(iso).toLocaleString('en-US');
  } catch {
    return iso;
  }
}

function escapeHtml(value: string): string {
  return value
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}

export type EffectiveModelSource = 'fallback' | 'run' | 'policy' | 'explicit' | 'default' | 'human' | 'unknown';

export interface EffectiveModelChip {
  label: string;
  fullModel: string | null;
  cliType: CliType | null;
  cliLabel: string | null;
  source: EffectiveModelSource;
  isDefault: boolean;
  tooltip: StructuredTooltip;
  thinkingLevel: ThinkingLevelIndicator | null;
}

const CLI_TYPES_SET = new Set(['claude', 'codex', 'gemini']);

function isCliType(v: string | null | undefined): v is CliType {
  return !!v && CLI_TYPES_SET.has(v);
}

export function buildEffectiveModelChip(job: TaskInfo, owner: ClientSummary): EffectiveModelChip {
  const execution = job.execution;
  const jobCli = isCliType(job.cliType) ? job.cliType : null;
  const ownerCli = isCliType(owner.defaultCliType) ? owner.defaultCliType : null;
  const ownerModel = owner.defaultModel ?? null;

  let label: string;
  let fullModel: string | null;
  let effectiveCliType: CliType | null;
  let cliLbl: string | null;
  let source: EffectiveModelSource;
  let isDefault: boolean;

  if (job.quotaFallback) {
    const cli = isCliType(job.quotaFallback.cliType) ? job.quotaFallback.cliType : null;
    label = `fallback: ${shortModelName(job.quotaFallback.model)}`;
    fullModel = job.quotaFallback.model;
    effectiveCliType = cli;
    cliLbl = cli ? cliTypeLabel(cli) : null;
    source = 'fallback';
    isDefault = false;
  } else if (execution?.status === 'running' && execution.model) {
    const cli = jobCli ?? ownerCli;
    label = shortModelName(execution.model);
    fullModel = execution.model;
    effectiveCliType = cli;
    cliLbl = cli ? cliTypeLabel(cli) : null;
    source = 'run';
    isDefault = false;
  } else if (jobCli || job.model) {
    const cli = jobCli ?? ownerCli;
    label = shortModelName(job.model ?? ownerModel);
    fullModel = job.model ?? ownerModel;
    effectiveCliType = cli;
    cliLbl = cli ? cliTypeLabel(cli) : null;
    source = job.modelExplicit === false ? 'policy' : 'explicit';
    isDefault = false;
  } else if (ownerCli || ownerModel) {
    label = shortModelName(ownerModel);
    fullModel = ownerModel;
    effectiveCliType = ownerCli;
    cliLbl = ownerCli ? cliTypeLabel(ownerCli) : null;
    source = 'default';
    isDefault = true;
  } else if (owner.kind === 'human') {
    label = 'human';
    fullModel = null;
    effectiveCliType = null;
    cliLbl = null;
    source = 'human';
    isDefault = false;
  } else {
    label = 'unknown';
    fullModel = null;
    effectiveCliType = null;
    cliLbl = null;
    source = 'unknown';
    isDefault = false;
  }

  const thinkingLevel = buildThinkingLevelIndicator(
    job.execution,
    job.thinkingLevel,
    owner.defaultThinkingLevel,
    fullModel,
  );
  const tooltip = buildModelTooltip(job, owner, source, ownerCli, ownerModel, thinkingLevel);

  return { label, fullModel, cliType: effectiveCliType, cliLabel: cliLbl, source, isDefault, tooltip, thinkingLevel };
}

function buildModelTooltip(
  job: TaskInfo,
  owner: ClientSummary,
  source: EffectiveModelSource,
  ownerCli: CliType | null,
  ownerModel: string | null,
  thinkingLevel: ThinkingLevelIndicator | null,
): StructuredTooltip {
  const lines: string[] = [];

  const jobCli = isCliType(job.cliType) ? job.cliType : null;
  const fallbackCli = isCliType(job.quotaFallback?.cliType) ? job.quotaFallback.cliType : null;
  const effectiveCli = source === 'fallback' ? fallbackCli : jobCli ?? ownerCli;
  const effectiveModel = source === 'fallback'
    ? job.quotaFallback?.model
    : source === 'run'
    ? job.execution?.model ?? job.model ?? ownerModel
    : job.model ?? ownerModel;

  lines.push(`<b>Model:</b> ${escapeHtml(effectiveModel ?? 'none')}${source === 'default' ? ' <i>(client default)</i>' : source === 'run' ? ' <i>(running)</i>' : source === 'policy' ? ' <i>(policy suggestion)</i>' : ''}`);
  lines.push(`<b>CLI:</b> ${effectiveCli ? escapeHtml(cliTypeLabel(effectiveCli)) : 'none'}${!jobCli && ownerCli ? ' <i>(client default)</i>' : ''}`);
  if (thinkingLevel) {
    lines.push(`<b>Thinking level:</b> ${escapeHtml(thinkingLevel.effective)}${thinkingLevel.differsFromConfigured ? ' <i>(effective)</i>' : ''}`);
    if (thinkingLevel.differsFromConfigured) {
      lines.push(`<b>Configured thinking level:</b> ${escapeHtml(thinkingLevel.configured ?? 'none')}`);
    }
  }
  lines.push(`<b>Agent:</b> ${escapeHtml(job.agent || 'none')} <i>(pickup permission)</i>`);
  if (source === 'fallback') {
    const fallbackReason = job.quotaFallback?.reason ?? 'quota cap reached';
    lines.push(`<b>Reason:</b> ${escapeHtml(fallbackReason)}`);
  }

  const ownerLabel = owner.displayName || owner.id;
  const defaultParts: string[] = [];
  if (ownerCli) defaultParts.push(cliTypeLabel(ownerCli));
  if (ownerModel) defaultParts.push(ownerModel);
  const defaultsStr = defaultParts.length > 0 ? defaultParts.join(' / ') : 'none';
  lines.push(`<b>Owner:</b> ${escapeHtml(ownerLabel)} (${escapeHtml(owner.id)})`);
  lines.push(`<b>Defaults:</b> ${escapeHtml(defaultsStr)}`);

  return {
    title: source === 'fallback' ? 'Quota fallback active' : source === 'run' ? 'Running model' : source === 'policy' ? 'Policy-derived model' : source === 'default' ? 'Effective model (client default)' : 'Effective model',
    body: lines.join('<br>'),
  };
}

export interface TaskTagChip {
  id: string;
  label: string;
  color: string;
  ghost: boolean;
  concern: boolean;
  unparseable: boolean;
  tooltip: string;
}

const SUPPRESSED_CARD_TAG_TEXT = new Set([
  'ready',
  'reviewed',
  'reviewready',
  'readytosignoff',
  'autoreview',
  'autoreviewing',
  'humanreview',
  'concern',
  'concerns',
  'classifier',
  'classifierunknown',
  'classification',
  'orchestratormove',
  'orchestratormoved',
  'movedbyorchestrator',
  'qas',
  'qandas',
  'questionsandanswers',
]);

const LANE_MIRROR_CARD_TAG_TEXT: Record<string, readonly string[]> = {
  [TaskState.Backlog]: ['backlog'],
  [TaskState.Preparation]: ['preparation', 'prep'],
  [TaskState.OrchestratorPrep]: ['orchestratorprep', 'orchestratorpreparation', 'prep'],
  [TaskState.Ready]: ['ready'],
  [TaskState.Progress]: ['progress', 'inprogress'],
  [TaskState.FailedPickup]: ['failedpickup', 'pickupfailed'],
  [TaskState.AutoReview]: ['autoreview', 'review'],
  '4-review': ['review', 'autoreview'],
  [TaskState.HumanReview]: ['humanreview', 'review', 'reviewready', 'readytosignoff'],
  [TaskState.Escalated]: ['escalated', 'escalate', 'humanreview', 'decisionneeded'],
  [TaskState.Completed]: ['completed', 'complete', 'done'],
  [TaskState.Archive]: ['archive', 'archived'],
};

const HISTORY_TAG_RE = /^(?:reissue|abort-review):(.+)$/i;
const CONCERN_ROUND_USED_TAG_RE = /^review:concern-round-(\d+)-of-(\d+)-used$/i;
const HISTORY_PRESENTATION_LANES = new Set<string>([
  TaskState.HumanReview,
  TaskState.Completed,
  TaskState.Archive,
]);

function compactTagText(value: string): string {
  return value
    .trim()
    .toLowerCase()
    .replace(/&/g, 'and')
    .replace(/[^a-z0-9]+/g, '');
}

function isSuppressedCardTag(id: string, entry: TagRegistryEntry | undefined, state: string | undefined): boolean {
  if (/^[a-z][a-z0-9-]*:(?:concerns?|unparseable)$/i.test(id)) return true;
  // The quality grade has its own prominent badge ({@link buildCodeReviewGradeBadge});
  // suppress the raw `code-review:grade-*` tag so it does not also render as a
  // dull chip in the tag row.
  if (CODE_REVIEW_GRADE_TAG_RE.test(id)) return true;
  const compactId = compactTagText(id);
  const compactLabel = entry ? compactTagText(entry.label) : '';
  // Internal transaction recovery marker. The computed integration badge is
  // the only card-facing source for integration truth.
  if (compactId === 'integrationpending' || compactLabel === 'integrationpending') return true;
  if (SUPPRESSED_CARD_TAG_TEXT.has(compactId) || SUPPRESSED_CARD_TAG_TEXT.has(compactLabel)) return true;
  const laneMirrors = state ? LANE_MIRROR_CARD_TAG_TEXT[state] ?? [] : [];
  return laneMirrors.includes(compactId) || (compactLabel.length > 0 && laneMirrors.includes(compactLabel));
}

/**
 * Tag chips on the card. Looks up label + colour from the workspace registry
 * map; tags whose id no longer exists render as a faint "ghost" chip with the
 * raw id so the user knows to clean up.
 */
export function buildTagChips(
  ids: readonly string[] | undefined,
  byId: Map<string, TagRegistryEntry>,
  state?: string,
): TaskTagChip[] {
  const list = ids ?? [];
  if (list.length === 0) return [];
  return list.flatMap((id) => {
    const entry = byId.get(id);
    if (isSuppressedCardTag(id, entry, state)) return [];
    // Reissue/abort tags are event history, not current card status.
    if (HISTORY_TAG_RE.test(id)) return [];
    const concernRound = CONCERN_ROUND_USED_TAG_RE.exec(id);
    if (concernRound) {
      const label = `Concern round ${concernRound[1]} of ${concernRound[2]} used`;
      return [{
        id,
        label,
        color: '#f9e2af',
        ghost: false,
        concern: false,
        unparseable: false,
        tooltip: `${label}. Further concerns require human review.`
      }];
    }
    if (entry) {
      return {
        id,
        label: entry.label,
        color: entry.color,
        ghost: false,
        concern: false,
        unparseable: false,
        tooltip: entry.description ? `${entry.label}: ${entry.description}` : entry.label
      };
    }
    return {
      id,
      label: id,
      color: '#475569',
      ghost: true,
      concern: false,
      unparseable: false,
      tooltip: `Unknown tag '${id}'; registry entry was removed`
      };
  });
}

export interface OwnerChip {
  id: string;
  label: string;
  initials: string;
  emoji: string;
  background: string;
  border: string;
  foreground: string;
  tooltip: string;
}

function tintFromHex(hex: string, alpha: number): string {
  const m = /^#([0-9a-f]{3}|[0-9a-f]{6})$/i.exec(hex.trim());
  if (!m) return `rgba(100,116,139,${alpha})`;
  let body = m[1];
  if (body.length === 3) body = body.split('').map(ch => ch + ch).join('');
  const r = parseInt(body.slice(0, 2), 16);
  const g = parseInt(body.slice(2, 4), 16);
  const b = parseInt(body.slice(4, 6), 16);
  return `rgba(${r},${g},${b},${alpha})`;
}

function ownerInitials(label: string, id: string): string {
  const words = label
    .trim()
    .split(/[^\p{L}\p{N}]+/u)
    .filter(Boolean);
  const source = words.length >= 2
    ? `${words[0][0]}${words[1][0]}`
    : (words[0] ?? id).slice(0, 2);
  return (source || '??').toUpperCase();
}

/** Owner-attribution chip: compact user marker + the owner's chosen colour. */
export function buildOwnerChip(owner: ClientSummary): OwnerChip {
  const baseColour = owner.colour || '#64748b';
  const label = owner.displayName || owner.id;
  return {
    id: owner.id,
    label,
    initials: ownerInitials(label, owner.id),
    emoji: owner.emoji || '·',
    background: tintFromHex(baseColour, 0.12),
    border: tintFromHex(baseColour, 0.32),
    foreground: '#e2e8f0',
    tooltip: `Owner: ${label} (${owner.id})`
  };
}

export type GitStateBadgeKind = 'pre-merge' | 'post-merge' | 'tagged';

export interface GitStateBadge {
  kind: GitStateBadgeKind;
  label: string;
  /** Text glyph for the git context; empty for `tagged`, which the card draws as the `tag` icon. */
  glyph: string;
  tooltip: string;
}

// Lane -> which cards may carry a git-state pill. Early lanes still stay quiet
// unless a real branch/tip is recorded; this lets prepared/ready worktree tasks
// show their branch before the first commit without inventing context for
// ordinary backlog cards. The lane no longer decides the LABEL: that comes from
// the provenance ground truth below. Completed/Archive still map straight
// through because the lane itself is the terminal fact (accepted into develop /
// archived).
const GIT_STATE_LANES: ReadonlySet<string> = new Set<string>([
  TaskState.Backlog,
  TaskState.Preparation,
  TaskState.OrchestratorPrep,
  TaskState.Ready,
  TaskState.Progress,
  TaskState.CodeNotComplete,
  TaskState.FailedPickup,
  TaskState.AutoReview,
  TaskState.HumanReview,
  TaskState.Escalated,
  TaskState.Completed,
  TaskState.Archive,
]);

const EARLY_GIT_CONTEXT_LANES: ReadonlySet<string> = new Set<string>([
  TaskState.Backlog,
  TaskState.Preparation,
  TaskState.OrchestratorPrep,
  TaskState.Ready,
  TaskState.FailedPickup,
]);

// Review lanes a PARALLEL run only reaches AFTER its task/<id> worktree was
// auto-integrated into develop and torn down (ADR-0052 / ASS-1731-1732). A card
// sitting here therefore has NO live worktree: its work already landed. A
// SEQUENTIAL run reaches the same lanes with no task branch at all, so we still
// gate the "landed" read on a branch having existed (a recorded branchTip).
const POST_INTEGRATION_REVIEW_LANES: ReadonlySet<string> = new Set<string>([
  TaskState.AutoReview,
  TaskState.HumanReview,
]);

function shortSha(sha: string): string {
  return sha.length > 7 ? sha.slice(0, 7) : sha;
}

/**
 * The CURRENT attempt's `task/<id>` tip: the newest recorded transition that
 * carries a non-null `branchTip`. Walking from the end makes a reissue point at
 * the live worktree, not an earlier run's tip. Null when no transition ever saw
 * a branch (a sequential run in the shared main checkout never cuts one).
 */
/**
 * The task branch named by the board card's git context. The card leaves out
 * the default `task/{id}` branch, so an absent branch on a present context is
 * that default; an empty one stays empty.
 */
export function gitContextBranch(job: Pick<TaskInfo, 'id' | 'gitContext'>): string | null {
  const context = job.gitContext;
  if (!context) return null;
  return context.branch === undefined ? `task/${job.id}` : context.branch || null;
}

function currentBranchTip(prov: TaskInfo['provenance']): string | null {
  const transitions = prov?.transitions;
  if (!transitions?.length) return null;
  for (let i = transitions.length - 1; i >= 0; i--) {
    const tip = transitions[i]?.branchTip;
    if (tip) return tip;
  }
  return null;
}

/** Historical merge attempt SHA used only for pre-accept worktree context. */
function recordedMergeSha(prov: TaskInfo['provenance']): string | null {
  const sha = prov?.merge?.mergeCommit;
  return sha && sha.trim().length > 0 ? sha : null;
}

/**
 * Git-state badge (ASS-1665, reworked for ASS-1752). Accepted cards derive
 * target-branch location only from `job.integration`; earlier lanes use
 * provenance to describe their active worktree context:
 *
 *  1. Active worktree — a `task/<id>` branch exists (newest transition has a
 *     `branchTip`) and is not yet integrated. Names the branch + current-attempt
 *     tip, so a reissue tracks the live worktree.
 *  2. Landed in develop - computed attributed-commit membership for accepted
 *     cards, or legacy pre-accept integration context.
 *  3. Shared main checkout - a sequential run with no task branch at all. Says so
 *     instead of inventing a `task/<id>` that was never cut.
 *
 * Archived cards collapse to a quiet `tagged` pill. The three kinds keep the
 * existing pre-merge / post-merge / tagged styling.
 */
export function buildGitStateBadge(job: TaskInfo): GitStateBadge | null {
  if (!GIT_STATE_LANES.has(job.state)) return null;

  if (job.state === TaskState.Archive) {
    return {
      kind: 'tagged',
      label: 'tagged',
      glyph: '',
      tooltip:
        'Git state: archived. The computed integration badge shows current target-branch membership.',
    };
  }

  const prov = job.provenance ?? null;
  const branchName = gitContextBranch(job) || prov?.branch || `task/${job.key || job.id}`;
  const tip = job.gitContext?.branchTip || currentBranchTip(prov);
  const mergeSha = job.gitContext?.mergeSha || recordedMergeSha(prov);
  const canonicalIntegration = currentIntegrationStatus(job);
  const usesCanonicalIntegration = INTEGRATION_STATUS_LANES.has(job.state);
  const deliveryRef = usesCanonicalIntegration
    ? canonicalIntegration?.deliveryRef?.trim() || null
    : null;

  if (EARLY_GIT_CONTEXT_LANES.has(job.state) && !tip && !mergeSha) {
    return null;
  }

  // Accepted cards use only the target-branch membership projection. Earlier
  // lanes retain the worktree lifecycle fallback because they have no
  // integration projection yet.
  const landed = usesCanonicalIntegration
    ? canonicalIntegration?.status === 'integrated'
    : !!mergeSha || (POST_INTEGRATION_REVIEW_LANES.has(job.state) && !!tip);
  if (landed) {
    const landedSha = usesCanonicalIntegration ? canonicalIntegration?.sha : mergeSha;
    const landedBranch = usesCanonicalIntegration
      ? canonicalIntegration?.integrationBranch || 'develop'
      : 'develop';
    const label = landedSha ? `${landedBranch} @${shortSha(landedSha)}` : landedBranch;
    return {
      kind: 'post-merge',
      label,
      glyph: '⬇',
      tooltip: landedSha
        ? `Git state: attributed commits are present in ${landedBranch} at ${shortSha(landedSha)}.`
        : `Git state: attributed commits are present in ${landedBranch}.`,
    };
  }

  // Accepted remote deliveries and settled local task branches use the same
  // backend-projected ref. This deliberately precedes the local branch-tip
  // heuristic so runner/<host>/<KEY> never falls through to "main checkout".
  if (deliveryRef) {
    return {
      kind: 'pre-merge',
      label: deliveryRef,
      glyph: '⎇',
      tooltip: `Git state: delivery ref ${deliveryRef} exists and is not yet fully integrated into ${canonicalIntegration?.integrationBranch || 'develop'}.`,
    };
  }

  // (1) Active worktree run. A real task/<id> branch exists and is not yet
  // integrated. The tip is the CURRENT attempt's, so a reissue tracks the live
  // worktree rather than an earlier run.
  if (tip) {
    return {
      kind: 'pre-merge',
      label: branchName,
      glyph: '⎇',
      tooltip: `Git state: pre-merge — this task's work lives in its own ${branchName} worktree (current run, tip ${shortSha(tip)}) and is not yet integrated into develop.`,
    };
  }

  // (3) Sequential run in the shared main checkout: no task/<id> worktree was
  // ever cut. Say so instead of showing a branch that does not exist.
  return {
    kind: 'pre-merge',
    label: 'main checkout',
    glyph: '✎',
    tooltip:
      "Git state: pre-merge — this is a sequential run working directly in the shared main checkout; no isolated task/<id> worktree was created. Its work is not yet integrated into develop.",
  };
}

/**
 * AGT-2046 — the always-on two-segment merge signal shown on every board card
 * that carries git work: "gemerged in develop / gemerged in main". The operator
 * scans the board for these two facts, so the card renders a compact
 * `[d|m]` indicator whose segments read filled/green when merged and muted/empty
 * when not.
 *
 * Main membership comes from the backend-computed
 * {@link TaskInfo.mergeSignal}. On accepted cards the develop segment is always
 * overlaid from {@link TaskInfo.integration}, including when the merge signal is
 * stale or absent. Lane and provenance facts never substitute for membership.
 *
 * Semantics + colours match the detail-header landed-state (ASS-1724 / AGT-1989):
 * develop and main are the same worktree -> develop -> main ladder rungs.
 */
export interface MergeSignalSegment {
  key: 'develop' | 'main';
  /** One-letter scan glyph: `d` (develop) / `m` (main). */
  short: 'd' | 'm';
  /** Full branch label for the tooltip ("develop" / "main"). */
  label: string;
  merged: boolean;
  /** Short SHA that proves the membership, when known. */
  sha: string | null;
}

export interface MergeSignalView {
  branch: string | null;
  develop: MergeSignalSegment;
  main: MergeSignalSegment;
  /** Display segments; identical integration and release targets collapse to one. */
  segments: readonly MergeSignalSegment[];
  /** Plain-text tooltip: branch + merge-target status in Klartext. */
  tooltip: string;
  /** Compact aria label for screen readers ("in develop, not in main"). */
  ariaLabel: string;
}

const INTEGRATION_STATUS_LANES = new Set<string>([
  TaskState.HumanReview,
  TaskState.Completed,
  TaskState.Archive,
]);

/** Defensive lane gate for a read-time integration overlay from an older poll. */
export function currentIntegrationStatus(job: TaskInfo): TaskInfo['integration'] {
  return INTEGRATION_STATUS_LANES.has(job.state) ? job.integration ?? null : null;
}

function shortShaOf(sha: string | null | undefined): string | null {
  if (!sha) return null;
  const s = sha.trim();
  if (s.length === 0) return null;
  return s.length > 7 ? s.slice(0, 7) : s;
}

/**
 * True when the card has at least one attributed TASK commit (the SSOT
 * {@link commitChainOf}). The merge signal is a statement about the task's own
 * commits, so this is the whole gate. AGT-2063: a card that committed nothing
 * gets NO signal - not from the backend `mergeSignal`, not from a recorded
 * branch tip, not from a merge fact. A `task/<id>` branch that was cut but never
 * produced a commit has its base commit as the tip, and the base is trivially an
 * ancestor of develop/main; keying off it painted commit-less cards as "in
 * develop", the false statement the operator hit.
 */
function hasTaskCommits(job: TaskInfo): boolean {
  return (job.commitCount ?? commitChainOf(job).length) > 0;
}

/**
 * Build the two-segment merge signal for a card. Returns null when the card has
 * no attributed task commit to describe: a card without commits shows no signal
 * at all, not an empty or default one (AGT-2063).
 */
export function buildMergeSignal(job: TaskInfo): MergeSignalView | null {
  if (!hasTaskCommits(job)) return null;

  const sig = job.mergeSignal ?? null;
  const prov = job.provenance ?? null;
  const canonicalIntegration = currentIntegrationStatus(job);
  const usesCanonicalIntegration = INTEGRATION_STATUS_LANES.has(job.state);

  let inDevelop: boolean;
  let inMain: boolean;
  let developSha: string | null;
  let mainSha: string | null;
  let branch: string | null;
  let integrationLabel: string;
  let releaseLabel: string;

  if (sig) {
    inDevelop = usesCanonicalIntegration
      ? canonicalIntegration?.status === 'integrated'
      : sig.inIntegration === true;
    inMain = sig.inRelease === true;
    developSha = usesCanonicalIntegration
      ? inDevelop ? canonicalIntegration?.sha ?? null : null
      : sig.integrationSha ?? null;
    mainSha = sig.releaseSha ?? null;
    branch = sig.branch || gitContextBranch(job) || prov?.branch || null;
    integrationLabel = canonicalIntegration?.integrationBranch || sig.integrationBranch || 'develop';
    releaseLabel = sig.releaseBranch || 'main';
  } else {
    // Conservative degradation: only the canonical integration projection can
    // prove target-branch membership. Lane and provenance never substitute.
    inDevelop = canonicalIntegration?.status === 'integrated';
    inMain = false;
    developSha = inDevelop ? shortShaOf(canonicalIntegration?.sha) : null;
    mainSha = null;
    branch = gitContextBranch(job) || prov?.branch || null;
    integrationLabel = canonicalIntegration?.integrationBranch || 'develop';
    releaseLabel = 'main';
  }

  const develop: MergeSignalSegment = {
    key: 'develop',
    short: 'd',
    label: integrationLabel,
    merged: inDevelop,
    sha: developSha,
  };
  const main: MergeSignalSegment = {
    key: 'main',
    short: 'm',
    label: releaseLabel,
    merged: inMain,
    sha: mainSha,
  };

  const sameTarget = integrationLabel.trim() === releaseLabel.trim();
  const unifiedTarget: MergeSignalSegment = {
    ...main,
    merged: inDevelop || inMain,
    sha: mainSha ?? developSha,
  };
  const segments = sameTarget ? [unifiedTarget] : [develop, main];

  const developLine = inDevelop
    ? developSha
      ? `In ${integrationLabel} since ${developSha}`
      : `In ${integrationLabel}`
    : `Not yet in ${integrationLabel}`;
  const mainLine = inMain
    ? mainSha
      ? `In ${releaseLabel} (${mainSha})`
      : `In ${releaseLabel}`
    : `Not in ${releaseLabel}`;

  const unifiedLine = unifiedTarget.merged
    ? unifiedTarget.sha
      ? `In ${unifiedTarget.label} (${unifiedTarget.sha})`
      : `In ${unifiedTarget.label}`
    : `Not yet in ${unifiedTarget.label}`;
  const tooltip = [
    branch ? `Branch: ${branch}` : null,
    'Merge status:',
    ...(sameTarget ? [`• ${unifiedLine}`] : [`• ${developLine}`, `• ${mainLine}`]),
  ].filter((line): line is string => line !== null).join('\n');

  const ariaLabel = sameTarget
    ? `Merge status: ${unifiedTarget.merged ? 'in' : 'not in'} ${unifiedTarget.label}`
    : `Merge status: ${inDevelop ? `in ${integrationLabel}` : `not in ${integrationLabel}`}, ` +
      `${inMain ? `in ${releaseLabel}` : `not in ${releaseLabel}`}`;

  return { branch, develop, main, segments, tooltip, ariaLabel };
}

export type PipelineDotStatus = 'done' | 'active' | 'pending' | 'blocked';

export interface PipelineDot {
  id: 'pre' | 'run' | 'post' | 'review';
  label: string;
  status: PipelineDotStatus;
}

export interface PipelineDotsView {
  dots: PipelineDot[];
  currentLabel: string | null;
  tooltip: string;
}

function pipelineView(
  current: PipelineDot['id'] | null,
  blocked: PipelineDot['id'] | null,
  doneThrough: PipelineDot['id'] | null,
): PipelineDotsView {
  const order: PipelineDot['id'][] = ['pre', 'run', 'post', 'review'];
  const labels: Record<PipelineDot['id'], string> = {
    pre: 'Pre steps',
    run: 'Core agent work',
    post: 'Post steps',
    review: 'Review',
  };
  const doneIndex = doneThrough ? order.indexOf(doneThrough) : -1;
  const dots = order.map((id, index): PipelineDot => ({
    id,
    label: labels[id],
    status: blocked === id ? 'blocked'
      : current === id ? 'active'
        : index <= doneIndex ? 'done'
          : 'pending',
  }));
  const currentLabel = current ? labels[current] : null;
  return {
    dots,
    currentLabel,
    tooltip: `Pipeline: ${dots.map((dot) => `${dot.label} ${dot.status}`).join(', ')}`,
  };
}

/**
 * Tiny card-level pipeline indicator. The board payload intentionally does not
 * carry the full per-task pipeline execution; that lives behind the detail
 * endpoint. The card therefore maps the existing lane/phase/execution signals
 * to the four visible sections (Pre steps, core agent work, post steps, review) without inventing
 * per-step results.
 */
export function buildPipelineDots(job: TaskInfo): PipelineDotsView {
  if (job.state === TaskState.Completed || job.state === TaskState.Archive) {
    return pipelineView(null, null, 'review');
  }
  switch (job.phase ?? null) {
    case 'intake-running':
      return pipelineView('pre', null, null);
    case 'intake-blocked':
      return pipelineView(null, 'pre', null);
    case 'intake-passed':
      return pipelineView(null, null, 'pre');
    case 'post-processing-running':
      return pipelineView('post', null, 'run');
    case 'post-processing-blocked':
      return pipelineView(null, 'post', 'run');
    case 'awaiting-review':
      return pipelineView(null, null, 'post');
  }

  if (job.state === TaskState.Progress) {
    if (job.execution?.status === 'running') {
      return pipelineView('run', null, 'pre');
    }
    return pipelineView(null, null, 'run');
  }

  if (job.state === TaskState.AutoReview || job.state === '4-review') {
    return pipelineView('review', null, 'post');
  }

  if (job.state === TaskState.HumanReview || job.state === TaskState.Escalated) {
    return pipelineView(null, null, 'review');
  }

  return pipelineView(null, null, null);
}

export type PhaseBadgeTone =
  | 'human-ready'
  | 'intake-running'
  | 'intake-blocked'
  | 'intake-passed'
  | 'loop-waiting'
  | 'steer-pending'
  | 'post-processing-running'
  | 'post-processing-blocked'
  | 'awaiting-review'
  | 'integrating';
export interface PhaseBadge { label: string; tone: PhaseBadgeTone; tooltip: string; }

export interface QuotaWaitBadge { label: string; minutesLeft: number; tooltip: string; }

/** Visible Run-Liveness-style projection of the durable quota-wait marker. */
export function buildQuotaWaitBadge(wait: TaskInfo['quotaWait'], nowMs: number): QuotaWaitBadge | null {
  if (!wait?.resetAt) return null;
  const resetMs = Date.parse(wait.resetAt);
  if (!Number.isFinite(resetMs)) return null;
  const minutesLeft = Math.max(0, Math.ceil((resetMs - nowMs) / 60_000));
  const resetLabel = new Date(resetMs).toLocaleTimeString('en-US', { hour: '2-digit', minute: '2-digit' });
  const remaining = minutesLeft > 0 ? `${minutesLeft} min remaining` : 'reset due · refreshing';
  return {
    label: `${QUOTA_RESET_HEADLINE} ${resetLabel} · ${remaining}`,
    minutesLeft,
    tooltip: `${wait.reason}. The runner keeps this state visible and retries admission after refreshing ${wait.cliType} quota.`,
  };
}

/**
 * Format a steer wait as compact total-minutes `mm:ss`. The card keeps this
 * established long-wait representation while lifecycle labels elsewhere use
 * the shared hour-aware formatter.
 */
export function formatSteerWait(elapsedMs: number): string {
  const total = Math.max(0, Math.floor(elapsedMs / 1000));
  const minutes = Math.floor(total / 60);
  const seconds = total % 60;
  return `${minutes}:${String(seconds).padStart(2, '0')}`;
}

/**
 * Card-pill tone + tooltip per lifecycle phase. Only the card-specific
 * presentation lives here; the visible label text comes from the shared
 * PHASE_LABELS source of truth via {@link phaseStaticLabel} so the pill and the
 * task-detail chip can never disagree on wording. Phases absent from this table
 * (human-ready, execution-running, execution-stalled) render no pill on the
 * card: the lane already says "Ready" and a live execution shows the
 * "Running live" chip instead.
 */
const PHASE_PILL: Partial<Record<string, { tone: PhaseBadgeTone; tooltip: string }>> = {
  'steer-pending': { tone: 'steer-pending',
    tooltip: 'The run asked a question and is waiting for an answer. If it stays unanswered it is auto-answered from the task context or escalated - it will not hang (Run-Liveness Slice B).' },
  'loop-waiting': { tone: 'loop-waiting',
    tooltip: 'The coding CLI has exited and freed its execution slot. The orchestrator is preparing a continuation, which must acquire a new slot before the CLI resumes.' },
  'intake-running': { tone: 'intake-running',
    tooltip: 'Orchestrator intake is checking this card (separate runner from the coding CLI).' },
  'intake-blocked': { tone: 'intake-blocked',
    tooltip: 'Orchestrator intake flagged this card. Check the activity log for the reason and resolve before the coding runner can pick it up.' },
  'intake-passed': { tone: 'intake-passed',
    tooltip: 'Orchestrator intake approved this card. The coding runner is now allowed to pick it up.' },
  'post-processing-running': { tone: 'post-processing-running',
    tooltip: 'The coding CLI has finished. An orchestrator or supporting agent is running post-processing before review.' },
  'post-processing-blocked': { tone: 'post-processing-blocked',
    tooltip: 'Orchestrator post-processing needs a human decision or failed before it could pass this task to review.' },
  'awaiting-review': { tone: 'awaiting-review',
    tooltip: 'Post-processing finished and the task is waiting for the review transition.' },
  'integrating': { tone: 'integrating',
    tooltip: 'Acceptance is integrating the reviewed delivery. The task stays in Review until integration succeeds.' },
};

/** The two intentional-wait phases whose pill carries a live "since m:ss" timer. */
const TIMED_WAIT_PHASES = new Set(['loop-waiting', 'steer-pending']);

/**
 * Lifecycle-phase chip. Surfaces the `phase` substate on cards that carry one.
 * Returns null when the job has no explicit phase (or a phase the card renders
 * elsewhere), so cards that predate the field render exactly like before. For
 * the two intentional-wait phases the optional `steerPendingSince` + `nowMs`
 * append the "since m:ss" timer (Run-Liveness Slices B/C).
 */
export function buildPhaseBadge(
  phase: TaskInfo['phase'],
  steerPendingSince?: string | null,
  nowMs?: number,
  state?: string,
): PhaseBadge | null {
  if (state === TaskState.Completed || state === TaskState.Archive) return null;
  if (state && HISTORY_PRESENTATION_LANES.has(state) && phase !== 'integrating') return null;
  if (!phase) return null;
  const pill = PHASE_PILL[phase];
  if (!pill) return null;
  let label = phaseStaticLabel(phase) ?? phase;
  if (TIMED_WAIT_PHASES.has(phase)) {
    const since = steerPendingSince ? Date.parse(steerPendingSince) : NaN;
    if (Number.isFinite(since) && typeof nowMs === 'number') {
      const separator = phase === 'steer-pending' ? ' · ' : ' ';
      label = `${label}${separator}${formatSteerWait(nowMs - since)}`;
    }
  }
  return { label, tone: pill.tone, tooltip: pill.tooltip };
}

/** AGT-4727: the brief check chip of a card. */
export interface BriefCheckBadge { label: string; tone: 'running' | 'warning'; tooltip: string; }

/**
 * The brief check holds a Ready card while it runs ("Brief check"), and a card
 * whose check found problems shows them until the brief is revised or the
 * card is released. Other verdicts need no chip; the card detail shows them.
 */
export function buildBriefCheckBadge(job: TaskInfo): BriefCheckBadge | null {
  const check = job.briefCheck;
  if (!check) return null;
  if ((check.status === 'pending' || check.status === 'running') && job.state === TaskState.Ready)
    return {
      label: 'Brief check', tone: 'running',
      tooltip: 'The brief check reads the summary and the brief before the run. The card runs anyway if the check fails or takes longer than five minutes.',
    };
  if (check.status === 'findings' && (job.state === TaskState.Preparation || job.state === TaskState.Ready)) {
    const count = check.findingCount ?? check.findings?.length ?? 0;
    return {
      label: count === 1 ? '1 brief finding' : `${count} brief findings`, tone: 'warning',
      tooltip: 'The brief check found problems in the brief. Open the card to read them, revise the brief, or run it anyway.',
    };
  }
  return null;
}

export interface ExecutionBadge { label: string; tone: 'running' | 'failed' | 'noop' | 'blocked' | 'needs-input' | 'stopped'; }

export function buildExecutionBadge(job: TaskInfo): ExecutionBadge | null {
  // Lane wins over execution-status. The backend overlay already clears
  // Execution for non-progress tasks (TaskEndpointHelpers.WithRuntime), but a
  // stale poll snapshot or an optimistic move can briefly land on the card
  // before the next round-trip. Without this guard, a card in 4-auto-review /
  // 5-human-review can flash "Running live" while the task is not actually
  // executing in this lane.
  if (job.state !== TaskState.Progress) return null;

  // The pipeline overlay is newer than the runner/execution overlays. A live
  // pre-step or between-step owner therefore wins over stale terminal CLI
  // state instead of flashing a false failure.
  if (isTaskRunActive(job)) {
    return { label: 'Running live', tone: 'running' };
  }

  const execution = job.execution;
  if (!execution) return null;

  if (shouldShowFailureToast(execution)) {
    return { label: execution.exitCode === null ? 'Failed' : `Failed (${execution.exitCode})`, tone: 'failed' };
  }

  if (execution.runOutcome === 'noop') {
    return { label: 'NoOp', tone: 'noop' };
  }

  if (execution.runOutcome === 'blocked') {
    return { label: 'Blocked', tone: 'blocked' };
  }

  if (execution.runOutcome === 'needs-input') {
    return { label: 'Needs input', tone: 'needs-input' };
  }

  // 'stopped' is the new deliberate-kill status from the backend (user pause,
  // Pause-&-Send, watchdog kill). Render as a calm "Stopped" pill, not a
  // failure. Legacy 'cancelled' value stays supported so older in-memory
  // CliExecution records keep rendering.
  if (execution.status === 'stopped' || execution.status === 'cancelled') {
    return { label: 'Stopped', tone: 'stopped' };
  }

  return null;
}

/**
 * DtC drive-to-conclusion infra-retry budget: up to 3 total attempts per
 * run-chain (attempt 1 = original run + up to 2 infra retries). Mirrors the
 * backend `CompletionRetrigger` DefaultBudget; see the four-terminal model in
 * `docs/concepts/orchestrator-drive-to-conclusion.html`. The k/3 in the
 * CooldownRetry banner counts against this budget.
 */
export const INFRA_RETRY_BUDGET = 3;

export interface CooldownRetryBanner {
  /** Attempt this cooldown is holding for, clamped to [1, budget]. */
  attempt: number;
  budget: number;
  /**
   * Whole seconds until the scheduled re-pickup, at least 1. The banner only
   * exists while the backoff is still ahead of the card's clock, so there is no
   * elapsed case left to represent (AGT-2703).
   */
  secondsLeft: number;
  /** Primary line, e.g. `infra-crashed · retrying 2/3`. */
  label: string;
  /** Countdown fragment, e.g. `in 210s`. */
  countdown: string;
  tooltip: string;
}

/**
 * DtC step 6 — the CooldownRetry banner for a `3-progress` card that infra-crashed
 * and is holding out a scheduled re-pickup backoff (the `runActivity.failed-backoff`
 * state, ASS-1751). This is the ONLY non-live state allowed in 3-progress, and it
 * must read distinctly from the normal "Running live" chip so a cooling task does
 * not look like a fresh stall: the card renders it as a warn-toned banner
 * (`infra-crashed · retrying k/3 · in Ns`), not the running tint.
 *
 * Source is the already-overlaid `runActivity` (kind + backoffUntil + attempt) —
 * no new side-channel. `nowMs` is injected so the countdown ticks from the card's
 * shared clock signal, and since AGT-2703 the same clock also decides whether the
 * backoff is still holding at all: `resolveRunActivityKind` reinstates
 * `failed-backoff` from `backoffUntil`, which the server no longer compares
 * against its own clock. Returns null off the Progress lane, when no runActivity
 * is attached, or once the backoff has elapsed.
 */
export function buildCooldownRetryBanner(job: TaskInfo, nowMs: number): CooldownRetryBanner | null {
  if (job.state !== TaskState.Progress) return null;
  const activity = job.runActivity;
  if (!activity || resolveRunActivityKind(activity, nowMs) !== 'failed-backoff') return null;

  const untilMs = Date.parse(activity.backoffUntil ?? '');
  if (!Number.isFinite(untilMs)) return null;

  const attempt = Math.min(Math.max(activity.attempt, 1), INFRA_RETRY_BUDGET);
  const secondsLeft = Math.max(1, Math.round((untilMs - nowMs) / 1000));
  const countdown = `in ${secondsLeft}s`;

  const lastError = activity.lastError?.trim();
  const tooltipLines = [
    'Infra crash — the last run died before a terminal verdict.',
    `The orchestrator kept the loop and scheduled a re-pickup (attempt ${attempt} of ${INFRA_RETRY_BUDGET}) in ~${secondsLeft}s.`,
    'This is a held CooldownRetry, not a live run and not a stall.',
  ];
  if (lastError) tooltipLines.push(`Last error: ${lastError}`);

  return {
    attempt,
    budget: INFRA_RETRY_BUDGET,
    secondsLeft,
    label: `infra-crashed · retrying ${attempt}/${INFRA_RETRY_BUDGET}`,
    countdown,
    tooltip: tooltipLines.join('\n'),
  };
}

export interface ReviewBadge { label: string; tone: 'generating' | 'ready' | 'failed' | 'degraded'; tooltip: string; }

/**
 * Post-run summary descriptor. The card stays quiet after the summary settles.
 */
export function buildReviewBadge(summaryState: TaskInfo['summaryState']): ReviewBadge | null {
  if (!summaryState) return null;
  switch (summaryState.status) {
    case 'generating':
      return { label: 'summarizing', tone: 'generating',
               tooltip: 'Orchestrator is summarizing the run output (Haiku). The card will become quiet once status.md has been written.' };
    case 'ready':
      return null;
    case 'failed':
      return { label: 'review failed', tone: 'failed',
               tooltip: summaryState.errorMessage ?? 'Auto-review failed.' };
    case 'degraded': {
      const attempts = summaryState.attempt && summaryState.maxAttempts
        ? ` after ${summaryState.attempt}/${summaryState.maxAttempts} summary attempts`
        : '';
      return { label: 'result degraded', tone: 'degraded',
               tooltip: `Result summary degraded${attempts}. The completed core run remains reviewable. ${summaryState.errorMessage ?? ''}`.trim() };
    }
    default:
      return null;
  }
}

export interface AutoReviewProcessBadge {
  label: string;
  tone: 'active' | 'waiting' | 'gate-queued';
  tooltip: string;
}

/** Compact live-step or elapsed-wait descriptor for a Post Processing card. */
export function buildAutoReviewProcessBadge(job: TaskInfo, status: AutoReviewStatusView | null, nowMs: number): AutoReviewProcessBadge | null {
  if (job.state !== TaskState.AutoReview) return null;

  const activity = status?.activeJobs?.find(item =>
    item.jobId === job.id && item.project === job.projectName);
  const lifecycleStep = runningLifecycleStep(job);
  const matchesLegacyCurrent = !activity
    && !!status?.currentJob
    && status.currentJob === job.id
    && (!status.currentProject || status.currentProject === job.projectName);
  const phaseOnlyActive = !status && job.phase === 'post-processing-running';
  if (activity || matchesLegacyCurrent || lifecycleStep || phaseOnlyActive) {
    const step = activity?.step ?? lifecycleStep ?? (matchesLegacyCurrent ? 'aspects' : 'processing');
    const stepLabel = autoReviewStepLabel(step);
    if (step === 'gate-queued' || step.startsWith('gate-queued:')) {
      const queueStartedAt = Date.parse(activity?.startedAt ?? job.enteredLaneAt ?? job.lastActivity);
      const usage = /^gate-queued:(\d+)\/(\d+)$/.exec(step);
      return {
        label: `${usage ? `Waiting for a gate slot (${usage[1]}/${usage[2]} busy)` : 'Waiting for a gate slot'} · ${formatAutoReviewWait(Number.isFinite(queueStartedAt) ? nowMs - queueStartedAt : 0)}`,
        tone: 'gate-queued',
        tooltip: 'This task is waiting for a build/test gate slot on the host.',
      };
    }
    return {
      label: stepLabel,
      tone: 'active',
      tooltip: `Post-processing is active for this task. Current step: ${stepLabel}.`,
    };
  }

  const enteredAt = Date.parse(job.enteredLaneAt ?? job.lastActivity);
  const wait = formatAutoReviewWait(Number.isFinite(enteredAt) ? nowMs - enteredAt : 0);
  return {
    label: `waiting ${wait}`,
    tone: 'waiting',
    tooltip: `Waiting for a post-processing slot since ${new Date(
      Number.isFinite(enteredAt) ? enteredAt : nowMs).toLocaleString('en-US')}.`,
  };
}

function runningLifecycleStep(job: TaskInfo): string | null {
  const running = job.postProcessingChecks?.find(check => check.status === 'running');
  if (!running) return null;
  const name = running.name.toLowerCase();
  if (name.includes('build') || name.includes('gate')) return 'gate';
  if (name.includes('aspect')) return 'aspects';
  if (name.includes('grade') || name.includes('code-review')) return 'grade';
  if (name.includes('decision')) return 'decision';
  return 'processing';
}

function autoReviewStepLabel(step: string): string {
  const slot = /^gate:(\d+)\/(\d+)$/.exec(step);
  if (slot) return `Gate running (slot ${slot[1]}/${slot[2]})`;
  switch (step) {
    case 'gate': return 'Gate running';
    case 'aspects': return 'Aspects';
    case 'grade': return 'Grade';
    case 'decision': return 'Decision';
    default: return 'Processing';
  }
}

export function formatAutoReviewWait(elapsedMs: number): string {
  const totalMinutes = Math.max(0, Math.floor(elapsedMs / 60_000));
  if (totalMinutes < 60) return `${totalMinutes}m`;
  const hours = Math.floor(totalMinutes / 60);
  const minutes = totalMinutes % 60;
  return minutes > 0 ? `${hours}h ${minutes}m` : `${hours}h`;
}

export interface HumanReviewBadge { label: string; tone: 'attention'; tooltip: string; }

/** Decision-backlog impact is independent of the orchestrator review verdict. */
export function buildDecisionDamBadge(job: TaskInfo): HumanReviewBadge | null {
  const impact = job.transitiveWaiters;
  if ((![TaskState.HumanReview, TaskState.Escalated, TaskState.CodeNotComplete].some(state => state === job.state)
    && !job.parkedBlocker) || isTerminalTaskState(job.state) || !impact || impact.count <= 0) return null;
  return {
    label: `holds ${impact.count} ${impact.count === 1 ? 'card' : 'cards'}`,
    tone: 'attention',
    tooltip: `Holds ${impact.count} cards: ${impact.keys.join(', ')}. These cards depend directly or indirectly on this card.`,
  };
}

/**
 * Acute decision badge. The current lane is authoritative: only a card that is
 * still in 5e-escalated may render "Escalated". A journal verdict on Review is
 * historical and stays in the timeline.
 */
export function buildHumanReviewBadge(job: TaskInfo): HumanReviewBadge | null {
  if (job.state !== TaskState.Escalated) return null;
  const lane = lanePresentation(TaskState.Escalated);
  return {
    label: lane.name,
    tone: 'attention',
    tooltip: `This task is currently in the ${lane.name} lane and needs an operator decision.`
  };
}

export interface RunnerBadge {
  /** `remote` renders the arrow + runner name; `local` renders the quiet "lokal" chip. */
  kind: 'remote' | 'local';
  /** Arrow glyph for the remote case; empty for local. */
  glyph: string;
  label: string;
  tooltip: string;
}

/**
 * AGT-2003 runner badge shown next to the CLI badge on a running card. A remote
 * runner acquires the task's run lease (ADR-0060) before it spawns its CLI, so
 * `job.runner.isRemote` means the work is executing on another host: render
 * "→ <runner-name>". A local in-process run holds no run lease (it uses the disk
 * pickup-lock), so a running Progress card with no remote lease renders a quiet
 * "lokal" chip — the operator's "Abgleich im Stable Board" (lokal vs remote).
 * Returns null on non-running cards so the board stays quiet everywhere else.
 *
 * Recognizable-pattern sibling of the git-state / branch-context signal
 * (AGT-1984): a glyph + short label chip that reads at a glance.
 */
export function buildRunnerBadge(job: TaskInfo): RunnerBadge | null {
  const running = job.state === TaskState.Progress && job.execution?.status === 'running';
  const runner = job.state === TaskState.Progress ? job.runner ?? null : null;

  if (runner && runner.isRemote) {
    const name = (runner.runnerName || runner.runnerId || 'remote runner').trim();
    const host = (runner.hostname || '').trim();
    const parts = [`Running remotely on ${name}${host ? ` (${host})` : ''}.`];
    parts.push('This task is running on another host, not in-process (holds the run lease).');
    return { kind: 'remote', glyph: '⇥', label: `remote · ${name}`, tooltip: parts.join('\n') };
  }

  // Local: only assert "lokal" while the card is genuinely running in-process
  // (or a same-backend lease is held). Nothing to show once it stops.
  if (running || runner) {
    return {
      kind: 'local',
      glyph: '',
      label: 'lokal',
      tooltip: 'Running in-process on the local backend (no remote run lease held).',
    };
  }
  return null;
}

export interface ExternalDoneBadge { label: string; tooltip: string; }

/**
 * "extern erledigt" badge for a task completed out-of-band (operator chat,
 * external agent, remote host) and reconciled through the external-completion
 * endpoint. Renders next to the CLI/model chip so a card whose work happened
 * outside the runner reads as intentionally done, not abandoned. See
 * docs/concepts/out-of-band-task-completion.md §3.
 */
export function buildExternalDoneBadge(job: TaskInfo): ExternalDoneBadge | null {
  const ext = job.externalCompletion;
  if (!ext) return null;
  const source = (ext.source ?? '').trim() || 'external';
  const when = formatExternalCompletionDate(ext.completedAt);
  const summary = (ext.summary ?? '').trim();
  const parts = [`Completed out-of-band by ${source}${when ? ` on ${when}` : ''}.`];
  if (summary) parts.push(summary);
  parts.push('Reconciled via the external-completion endpoint; see results/deliverables.md.');
  return { label: 'extern erledigt', tooltip: parts.join('\n\n') };
}

function formatExternalCompletionDate(iso: string | null | undefined): string {
  if (!iso) return '';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? '' : d.toLocaleDateString('en-US');
}

/** Host-level attention follows the current acute lane, never an old verdict. */
export function cardNeedsAttention(job: TaskInfo): boolean {
  return job.state === TaskState.Escalated;
}

/** Matches the per-task quality-grade tag the automatic code-review step hangs
 *  (`code-review:grade-a` .. `code-review:grade-d`). */
const CODE_REVIEW_GRADE_TAG_RE = /^code-review:grade-([abcd])$/i;

export type CodeReviewGradeLetter = 'A' | 'B' | 'C' | 'D';

export interface CodeReviewGradeBadge {
  grade: CodeReviewGradeLetter;
  /** Lower-case letter, drives the per-grade colour class on the badge. */
  tone: 'a' | 'b' | 'c' | 'd';
  tooltip: string;
}

const CODE_REVIEW_GRADE_MEANING: Record<CodeReviewGradeLetter, string> = {
  A: 'Solves the goal clearly — complete, coherent, and backed by tests / evidence.',
  B: 'Solid work that does the job, with small gaps a human can accept.',
  C: 'Concerns — the work is half-done or unclear; a reviewer would want changes before shipping.',
  D: 'Misses the goal, redundantly redoes existing behaviour, or leaves broken / half-finished work.',
};

/**
 * Quality-grade badge (ASS-1657). Every task that runs through the pipeline
 * gets an automatic A/B/C/D code-review grade, carried as a
 * `code-review:grade-{a-d}` tag. This lifts the grade out of the tag row into a
 * prominent, colour-coded card badge so the operator reads the quality verdict
 * at a glance. Returns null when no grade tag is present (older cards, or a task
 * that has not reached the grade step yet).
 */
export function buildCodeReviewGradeBadge(tags: readonly string[] | undefined): CodeReviewGradeBadge | null {
  for (const id of tags ?? []) {
    const m = CODE_REVIEW_GRADE_TAG_RE.exec(id);
    if (m) {
      const tone = m[1].toLowerCase() as 'a' | 'b' | 'c' | 'd';
      const grade = tone.toUpperCase() as CodeReviewGradeLetter;
      return {
        grade,
        tone,
        tooltip: `Quality grade ${grade} — automatic code-review step. ${CODE_REVIEW_GRADE_MEANING[grade]}`,
      };
    }
  }
  return null;
}

export interface OutcomeIssueBadge { label: string; tone: 'info' | 'warn' | 'high'; tooltip: string; }

const CURRENT_OUTCOME_ISSUE_LANES = new Set<string>([
  TaskState.Progress,
  TaskState.FailedPickup,
  TaskState.CodeNotComplete,
  TaskState.AutoReview,
  TaskState.Escalated,
]);
const SUCCESSFUL_RUN_OUTCOMES = new Set(['success', 'noop']);
const INTEGRATION_ISSUE_KINDS = new Set(['integration-error', 'integration-conflict']);

export function buildOutcomeIssueBadge(job: TaskInfo): OutcomeIssueBadge | null {
  const issue = job.outcomeIssue;
  if (!issue) return null;
  const isActivePrepareBackoff = job.state === TaskState.Ready
    && issue.kind.toLowerCase() === 'worktree-preparation-failed';
  if (!CURRENT_OUTCOME_ISSUE_LANES.has(job.state) && !isActivePrepareBackoff) return null;
  const runOutcome = (job.execution?.runOutcome ?? '').toLowerCase();
  if (SUCCESSFUL_RUN_OUTCOMES.has(runOutcome)) return null;
  if (job.integration?.status === 'integrated'
      && INTEGRATION_ISSUE_KINDS.has(issue.kind.toLowerCase())) return null;
  const severity = (issue.severity ?? '').toLowerCase();
  const tone = severity === 'high' ? 'high' : severity === 'warn' ? 'warn' : 'info';
  const seen = issue.lastSeenAt ? `\nLast seen: ${formatShortTime(issue.lastSeenAt)}` : '';
  const summary = issue.summary ? `\n\n${issue.summary}` : '';
  return {
    label: issue.label || issue.kind,
    tone,
    tooltip: `Runner outcome issue: ${issue.kind}${seen}${summary}`
  };
}

export interface CompactReason {
  tone: StatusTone;
  label: string;
  detail: string | null;
  /** Visible second line below the label. */
  note?: string | null;
  /** Show the whole label on several lines instead of cutting it at the card's edge. */
  wrap?: boolean;
}

/** Pick one current reason for a compact card. The lane facts own escalations. */
export function buildCompactReason(job: TaskInfo, stalled: StalledTaskState | null, running: boolean): CompactReason | null {
  if (job.state === TaskState.Escalated && job.parkedBlocker?.reason?.trim()) return null;

  if (isCapacityWait(job)) {
    const queue = job.liveStatus?.queue;
    return { tone: 'neutral' as const, label: capacityWaitHeadline(queue?.since), detail: null, note: queue?.reason };
  }
  const integration = job.liveStatus?.queue;
  if (job.state === TaskState.AutoReview && integration?.state === 'integration') {
    return { tone: 'neutral', label: 'Waiting for delivery integration', detail: null, note: integration.reason };
  }
  const issue = buildOutcomeIssueBadge(job);
  if (issue) return { tone: issueTone(issue.tone), label: issue.label, detail: issue.tooltip };
  if (stalled) return { tone: 'warning' as const, label: stalled.label, detail: stalled.tooltip };
  const dependency = job.waitsOn?.blocked ? buildVisibleDependencyChip(job) : null;
  if (dependency) {
    return { tone: dependencyTone(dependency.tone), label: dependency.label, detail: dependency.tooltip };
  }
  const label = (job.plainReason ?? job.waitingReason)?.trim();
  // AGT-5675: this reason ends with who can change it, so the card shows it in full.
  if (label && job.pickupHold?.mechanism === 'runner-project-binding') return { tone: 'warning' as const, label, detail: null, wrap: true };
  if (label) return { tone: 'neutral' as const, label, detail: label };
  return running ? { tone: 'running' as const, label: resultUploadHeadline(job) ?? 'Running', detail: null } : null;
}

/**
 * AGT-2029 waits-on dependency chip. Consumes the backend-computed
 * `waitsOn` status (fulfilled/open per target, blocked, cycle) so the card
 * shows what the task is waiting on, in which state, and can route to the
 * target - matching the scheduler's own decision (the runner uses the same
 * evaluation to gate auto-pickup). Null when the task has no dependencies.
 *
 * States: `open` (hourglass, at least one dependency is awaiting completion or an
 * explicit release - the card is held back from auto-pickup), `ready` (check, all complete - the card is
 * workable), `cycle` (warning, a dependsOn cycle that can never be fulfilled -
 * a configuration error). AGT-2818 adds `blocked` (warning, a release gate whose
 * archived target no run can release): the same class of fault as a cycle, and
 * previously indistinguishable from an ordinary wait.
 */
export interface DependencyChip {
  icon: IconName;
  label: string;
  tone: 'open' | 'ready' | 'cycle' | 'blocked';
  tooltip: string;
  /** F33 key the chip navigates to on click (first open target, else the first). */
  targetKey: string | null;
  /** Direct nav target resolved by the backend (works across lanes/projects, incl. archive). */
  targetJobId: string | null;
  targetWatchPath: string | null;
}

export function buildDependencyChip(waitsOn: TaskInfo['waitsOn']): DependencyChip | null {
  if (!waitsOn || waitsOn.items.length === 0) return null;
  const items = waitsOn.items;
  const count = waitsOn.itemCount ?? items.length;
  const tooltip = dependencyTooltip(items, waitsOn.cycleDetected)
    + (count > items.length ? `\n+${count - items.length} more dependencies` : '');

  if (waitsOn.cycleDetected) {
    const primary = items[0];
    return {
      icon: 'alert-triangle',
      label: 'dep cycle',
      tone: 'cycle',
      tooltip,
      targetKey: primary?.key ?? null,
      targetJobId: primary?.targetJobId ?? null,
      targetWatchPath: primary?.targetWatchPath ?? null,
    };
  }

  const open = items.filter((i) => !i.fulfilled);
  const blocked = open.find((i) => i.unsatisfiable);
  if (blocked) {
    const extra = (waitsOn.openCount ?? open.length) - 1;
    return {
      icon: 'alert-triangle',
      label: `gate cannot open: ${blocked.key}${extra > 0 ? ` +${extra}` : ''}`,
      tone: 'blocked',
      tooltip,
      targetKey: blocked.key,
      targetJobId: blocked.targetJobId ?? null,
      targetWatchPath: blocked.targetWatchPath ?? null,
    };
  }

  if (open.length > 0) {
    const primary = open[0];
    const extra = (waitsOn.openCount ?? open.length) - 1;
    const waitReason = primary.waitingForRelease ? 'release'
      : primary.fulfillmentRule === 'delivery-integration' ? 'delivery integration' : 'completion';
    return {
      icon: 'hourglass',
      label: `waits for ${waitReason}: ${primary.key}${extra > 0 ? ` +${extra}` : ''}`,
      tone: 'open',
      tooltip,
      targetKey: primary.key,
      targetJobId: primary.targetJobId ?? null,
      targetWatchPath: primary.targetWatchPath ?? null,
    };
  }

  const primary = items[0];
  const extra = count - 1;
  const releasedBy = primary.fulfillmentRule === 'integrated-delivery' ? 'delivery integrated: '
    : primary.fulfillmentRule === 'completion' ? 'completed: '
    : primary.fulfillmentRule === 'explicit-release' ? 'released: '
    : primary.fulfillmentRule === 'merge-round' ? 'merge round, not waiting for: ' : '';
  return {
    icon: 'check-circle',
    label: `${releasedBy}${primary.key}${extra > 0 ? ` +${extra}` : ''}`,
    tone: 'ready',
    tooltip,
    targetKey: primary.key,
    targetJobId: primary.targetJobId ?? null,
    targetWatchPath: primary.targetWatchPath ?? null,
  };
}

/**
 * TaskLiveStatus owns the one CURRENT wait reason on current payloads. Keep the
 * dependency chip only as a fallback without liveStatus or a recorded waiting reason.
 */
export function buildVisibleDependencyChip(job: TaskInfo): DependencyChip | null {
  if (job.state === TaskState.Completed || job.state === TaskState.Archive) return null;
  if (job.liveStatus || job.waitingReason) return null;
  // AGT-2795: an edge to a pending decision card already renders as its own
  // "blocked by" link; do not repeat it as a generic waits-on chip.
  const waitsOn = job.waitsOn;
  if (!waitsOn?.items.some((item) => item.pendingDecision)) return buildDependencyChip(waitsOn);
  const items = waitsOn.items.filter((item) => !item.pendingDecision);
  return items.length > 0 ? buildDependencyChip({ ...waitsOn, items }) : null;
}

/**
 * AGT-2029: resolve the task a dependency chip should open. Prefers the
 * backend-resolved target (jobId + watchPath — correct across projects and
 * lanes the board snapshot omits, e.g. an archived target), falling back to the
 * F33 key against the current board snapshot. Null when it is not loaded.
 */
export function resolveDependencyTarget(
  chip: DependencyChip,
  jobs: readonly TaskInfo[],
): TaskInfo | null {
  if (chip.targetJobId) {
    const byId = jobs.find(
      (t) => t.id === chip.targetJobId && (!chip.targetWatchPath || t.watchPath === chip.targetWatchPath),
    );
    if (byId) return byId;
  }
  if (chip.targetKey) {
    const upper = chip.targetKey.toUpperCase();
    const byKey = jobs.find((t) => (t.key ?? '').toUpperCase() === upper);
    if (byKey) return byKey;
  }
  return null;
}

function dependencyTooltip(
  items: NonNullable<TaskInfo['waitsOn']>['items'],
  cycle: boolean,
): string {
  const lines = items.map((i) => {
    const mark = i.fulfilled && i.fulfillmentRule !== 'merge-round' ? '✓' : i.unsatisfiable ? '!' : '◦';
    const state = i.fulfilled
      ? i.fulfillmentRule === 'integrated-delivery' ? 'current delivery integrated'
        : i.fulfillmentRule === 'merge-round' ? 'open, does not hold this merge round' : 'completed'
      : i.unsatisfiable
        ? 'archived, never released - this gate can never open'
        : i.waitingForRelease
          ? 'completed, release pending'
          : i.resolved !== false
            ? i.requiresCompletion ? 'completion required' : 'current delivery integration or completion pending'
            : 'not created yet';
    const title = i.targetTitle ? ` — ${i.targetTitle.slice(0, 40)}` : '';
    return `${mark} ${i.key} (${state})${title}`;
  });
  const head = cycle
    ? 'Dependency cycle: this task can never be auto-picked until the chain is fixed via its references.'
    : items.some((i) => i.unsatisfiable)
      ? 'This gate can never open by itself. Release the target, or drop the releaseGate edge and re-plan this card.'
      : items.every((i) => i.fulfilled)
        ? items.some((i) => i.fulfillmentRule === 'merge-round')
          ? 'The reviewed delivery only has to be merged again, so open dependencies do not hold this round.'
          : 'All dependency rules are fulfilled; this task is workable.'
        : 'Waiting for each dependency rule before pickup:';
  return `${head}\n${lines.join('\n')}`;
}

export function buildLoopTooltip(al: AutoLoopSnapshot): string {
  const tokenLine = `${al.tokensUsed.toLocaleString('en-US')} / ${al.maxTokens.toLocaleString('en-US')} orchestrator tokens`;
  const startedAt = (() => { try { return new Date(al.startedAt).toLocaleString('en-US'); } catch { return al.startedAt; } })();
  const lastQ = (al.lastQuestion ?? '').slice(0, 160);
  const lastErr = al.lastError ? `\nLast error: ${al.lastError}` : '';
  return `Auto-loop: orchestrator answering NEEDS_INPUT for this task.\n` +
         `Iteration ${al.iteration} of ${al.maxIterations}.\n` +
         `${tokenLine}.\nStarted ${startedAt}.${lastErr}\n\nLast question: ${lastQ}${(al.lastQuestion ?? '').length > 160 ? '...' : ''}`;
}

export function buildPendingTooltip(pi: PendingIntent): string {
  const when = (() => {
    try { return new Date(pi.savedAt).toLocaleString('en-US'); }
    catch { return pi.savedAt; }
  })();
  const preview = (pi.prompt ?? '').slice(0, 120);
  return `Pending follow-up (${pi.mode}) saved ${when}.\nWill run on next auto-pickup.\n\n${preview}${(pi.prompt ?? '').length > 120 ? '...' : ''}`;
}

// Context-menu action ids shared between the menu builder and the click
// handler in the component.
export const FILTER_DEPENDENTS_ID = 'filter-dependents';
/**
 * Destructive "Delete task" context-menu row. Replaces the hover trash button
 * that used to sit on every card (fehlklick-risk right where you click/drag).
 * Clicking it drives the same `deleteRequested` flow — the parent still owns
 * the confirm/undo semantics.
 */
export const DELETE_ID = 'delete-task';
export const REVIEW_FIRST_ID = 'review-first';
export const REVIEW_NORMAL_ID = 'review-normal';
export const MOVE_PREFIX = 'move-card:';
export const MOVE_TOP_ID = 'move-to-top';
export const MOVE_BOTTOM_ID = 'move-to-bottom';

/** Whether a Ready card already heads or ends its project's queue. */
export interface ReadyQueueEdge {
  first: boolean;
  last: boolean;
}

export function cardMoveTarget(id: string): string | null {
  const target = id.startsWith(MOVE_PREFIX) ? id.slice(MOVE_PREFIX.length) : null;
  return target && MANUAL_MOVE_LANES.includes(target) ? target : null;
}

/** Role scopes that narrow the card menu. Every flag only removes rows. */
export interface CardMenuScope {
  /** Ready lane is in Manual sort, so queue position can change. Defaults to true. */
  canReorder?: boolean;
  /**
   * AGT-3670: a Reviewer holds no lane move, review order, or delete, and
   * decides a Human Review card inside its detail.
   */
  reviewsOnly?: boolean;
  /**
   * AGT-3677: Product moves Backlog and Ready among each other and accepts a
   * reviewed card. No other lane, no queue order, no delete.
   */
  productSession?: boolean;
  /** AGT-3677: a Viewer or the public demo sees no mutation row at all. */
  readOnlySession?: boolean;
}

/**
 * Right-click context-menu rows for a card. `scope` narrows the rows to the
 * moves the session's role may actually make, so the menu never offers a move
 * the backend would refuse (AGT-3677).
 */
export function buildCardCtxMenuItems(
  job: TaskInfo,
  mutationsBlocked = false,
  visibleLanes: readonly string[] = MANUAL_MOVE_LANES,
  queueEdge: ReadyQueueEdge | null = null,
  scope: CardMenuScope = {},
): MenuItem[] {
  const { canReorder = true, reviewsOnly = false, productSession = false, readOnlySession = false } = scope;
  const items: MenuItem[] = [
    { kind: 'row', id: 'copy-name', label: 'Copy Name' },
    { kind: 'row', id: 'copy-id', label: 'Copy ID' },
  ];
  if (job.key) {
    items.push({ kind: 'row', id: 'copy-key', label: `Copy Key (${job.key})` });
    items.push({
      kind: 'row',
      id: FILTER_DEPENDENTS_ID,
      label: `Filter: tasks depending on ${job.key}`,
    });
  }
  // A Reviewer and a read-only session both stop at the copy and filter rows.
  if (reviewsOnly || readOnlySession) return items;
  if (!productSession && job.state === TaskState.AutoReview) {
    items.push({ kind: 'separator' });
    items.push({ kind: 'row', id: REVIEW_FIRST_ID, label: 'Review first',
      disabled: mutationsBlocked || job.reviewPriority === 'urgent' });
    items.push({ kind: 'row', id: REVIEW_NORMAL_ID, label: 'Normal review order',
      disabled: mutationsBlocked || job.reviewPriority !== 'urgent' });
  }

  // AGT-3588: every allowed manual target is listed by its lane name, so
  // Backlog reaches Ready in one move. Targets that would skip the run
  // (Human review, Accepted from an unrun card) are left out.
  const current = job.state === '2-ready-intake' ? TaskState.Ready : job.state;
  const targets = MANUAL_MOVE_LANES.filter((state) => visibleLanes.includes(state)
    && state !== current
    && !manualMoveSkipsExecution(current, state)
    && (!productSession || (
      (job.state === TaskState.Backlog && state === TaskState.Ready)
      || (job.state === TaskState.Ready && state === TaskState.Backlog)
      || (job.state === TaskState.HumanReview && state === TaskState.Completed)
    )));
  if (!productSession && current === TaskState.Ready) {
    items.push({ kind: 'separator' }, { kind: 'header', label: 'Queue position' });
    items.push({ kind: 'row', id: MOVE_TOP_ID, label: 'Move to top',
      disabled: mutationsBlocked || !canReorder || queueEdge?.first === true,
      hint: !canReorder ? 'Switch this lane to Manual' : undefined,
      tooltip: !canReorder ? 'Switch this lane to Manual to change queue position.' : undefined });
    items.push({ kind: 'row', id: MOVE_BOTTOM_ID, label: 'Move to bottom',
      disabled: mutationsBlocked || !canReorder || queueEdge?.last === true,
      hint: !canReorder ? 'Switch this lane to Manual' : undefined,
      tooltip: !canReorder ? 'Switch this lane to Manual to change queue position.' : undefined });
  }
  if (targets.length) {
    items.push({ kind: 'separator' }, { kind: 'header', label: 'Move' });
    for (const state of targets) {
      // AGT-3624: a move the lane guard will refuse stays visible but
      // disabled, and its tooltip says why and what to do instead.
      // AGT-5128: an Archive a started card may still take with a written
      // reason stays enabled and opens the move-refused dialog.
      const refusal = laneMoveRefusal(job, state);
      items.push({
        kind: 'row',
        id: MOVE_PREFIX + state,
        label: `Move to ${laneName(state)}`,
        disabled: mutationsBlocked || (refusal !== null && !refusal.archiveAnyway),
        ...(refusal ? { tooltip: laneMoveRefusalText(refusal) } : {}),
      });
    }
  }

  // Destructive delete lives at the very end behind a separator so it never
  // sits next to the everyday copy rows. Restricted roles do not see it.
  if (!productSession) {
    items.push({ kind: 'separator' });
    items.push({
      kind: 'row',
      id: DELETE_ID,
      label: 'Delete task',
      danger: true,
      disabled: mutationsBlocked,
    });
  }
  return items;
}
