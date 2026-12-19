import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { TaskDetailPane } from '../../../../core/navigation/task-detail-pane';
import type { TaskInfo } from '../../../../models/task.model';
import { formatTokens } from '../../../../services/format.util';
import type { PipelineExecutionRecord, PipelineStepStatus } from '../../../task-pipeline';
import type { ProtocolVerdict } from '../protocol-pane/protocol-verdict';
import { protocolVerdictTone } from '../protocol-pane/protocol-verdict-banner/protocol-verdict-tone';

import { formatStepDuration } from '../prompt-pane/overview-pane/overview-pane-formatters';

export interface SummaryTile {
  id: 'now' | 'pipeline' | 'proof' | 'cost';
  label: string;
  value: string;
  detail: string;
  /** The pane that holds the tile's facts in full. */
  pane: TaskDetailPane;
  tone: StatusTone | null;
  steps: readonly { id: string; tone: StatusTone; title: string }[];
}

export interface SummaryTileInputs {
  info: TaskInfo;
  outcome: ProtocolVerdict;
  running: boolean;
  elapsed: string;
  execution: PipelineExecutionRecord | null;
  /** Display names of the pipeline's steps by step id. */
  stepNames: ReadonlyMap<string, string>;
  commits: number;
}

const STEP_TONES: Readonly<Record<PipelineStepStatus, StatusTone>> = {
  passed: 'success',
  running: 'running',
  failed: 'danger',
  needsDecision: 'danger',
  pending: 'neutral',
  planned: 'neutral',
  skipped: 'neutral',
  notApplicable: 'neutral',
};

const plural = (count: number, word: string, words = `${word}s`) => `${count} ${count === 1 ? word : words}`;

/**
 * The four summary tiles of the Increment 3 task detail (AGT-5021): what
 * happens now, how far the pipeline got, the proof and code so far, and what
 * the card spent and depends on. Each tile names only facts the card already
 * carries and opens the pane that shows them in full.
 */
export function buildSummaryTiles(inputs: SummaryTileInputs): SummaryTile[] {
  return [nowTile(inputs), pipelineTile(inputs), proofTile(inputs), costTile(inputs.info)];
}

function nowTile({ outcome, running, elapsed }: SummaryTileInputs): SummaryTile {
  return {
    id: 'now', label: 'Now', pane: running ? 'runs' : 'result', steps: [],
    value: running ? `Running${elapsed ? ' · ' + elapsed : ''}` : outcome.label,
    detail: outcome.detail,
    tone: running ? 'running' : protocolVerdictTone(outcome),
  };
}

function pipelineTile({ execution, stepNames, running, elapsed }: SummaryTileInputs): SummaryTile {
  const recordedSteps = execution?.steps ?? [];
  const steps = recordedSteps.map(step => ({
    id: step.stepId,
    tone: STEP_TONES[step.status] ?? 'neutral',
    title: `${stepNames.get(step.stepId) ?? step.stepId}: ${step.status}`,
  }));
  const counted = recordedSteps.filter(step => step.status !== 'skipped' && step.status !== 'notApplicable');
  const passed = counted.filter(step => step.status === 'passed').length;
  const failed = counted.filter(step => STEP_TONES[step.status] === 'danger').length;
  const attempt = execution?.attempt ?? 1;
  const durationMs = Date.parse(execution?.completedAt ?? '') - Date.parse(execution?.startedAt ?? '');
  const duration = durationMs >= 0 ? formatStepDuration(durationMs) : running ? elapsed : '';
  return {
    id: 'pipeline', label: 'Pipeline', pane: 'runs', tone: null, steps,
    value: execution ? `${passed}/${counted.length} passed${duration ? ' · ' + duration : ''}` : 'No pipeline run yet',
    detail: execution
      ? [`Attempt ${attempt}`, failed ? `${failed} need attention` : null].filter(Boolean).join(' · ')
      : 'Steps appear when the card runs',
  };
}

function proofTile({ info, commits }: SummaryTileInputs): SummaryTile {
  const reviews = info.reviewProjection?.attempts?.length ?? 0;
  const branch = info.executionLocation?.branch || info.gitContext?.branch || null;
  return {
    id: 'proof', label: 'Proof & code', pane: info.mode === 'concept' ? 'review' : 'changes', tone: null, steps: [],
    value: `${plural(commits, 'commit')} · ${plural(reviews, 'review')}`,
    detail: branch ?? (commits > 0 ? 'Commits on the task branch' : 'No branch yet'),
  };
}

function costTile(info: TaskInfo): SummaryTile {
  const summary = info.tokenSummary;
  const cost = summary?.estimatedApiCostUsd;
  const references = info.references;
  const dependencies = references?.dependsOn?.length ?? 0;
  const related = (references?.relatedTo?.length ?? 0) + (references?.blockedBy?.length ?? 0)
    + (references?.supersedes?.length ?? 0) + (references?.workbenches?.length ?? 0);
  return {
    id: 'cost', label: 'Cost & relations', pane: 'relations', tone: null, steps: [],
    value: summary && summary.totalTokens > 0
      ? `${cost == null ? '' : '$' + cost.toFixed(2) + ' · '}${formatTokens(summary.totalTokens)} tok`
      : 'No usage recorded',
    detail: `${plural(dependencies, 'dependency', 'dependencies')} · ${plural(related, 'reference')}`,
  };
}
