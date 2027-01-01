import type { TaskDetail, TaskInfo } from '../../../models/task.model';
import type { ResourceName, TaskCore } from '../../../models/task-core.model';

/**
 * `restricted`: the session's role may not read this optional section. The
 * section stays hidden and is not retried; the rest of the card stays open.
 */
export type ResourcePhase = 'idle' | 'loading' | 'warming' | 'ready' | 'stale' | 'unavailable' | 'restricted' | 'error';
export interface ResourceAnswer { phase: ResourcePhase; reason: string | null }
/**
 * `answered`: while a resource reloads (`loading`), the last state the server
 * answered for it, so a re-read of an unchanged stale or unavailable section
 * does not clear and repaint its banner (AGT-5127). Absent on a first read.
 */
export type ResourceState = ResourceAnswer & { answered?: ResourceAnswer };
export type ResourceStates = Record<ResourceName, ResourceState>;

/** The resource state to show: the last answer while a reload is in flight. */
export const shownResourceState = (state: ResourceState): ResourceAnswer =>
  state.phase === 'loading' && state.answered ? state.answered : state;

/**
 * The next state of a resource. A reload remembers the last answered state;
 * a first read after a reset to idle has none to remember.
 */
export function nextResourceState(previous: ResourceState, phase: ResourcePhase, reason: string | null): ResourceState {
  if (phase !== 'loading') return { phase, reason };
  const answered = previous.phase === 'loading' ? previous.answered
    : previous.phase === 'idle' ? undefined : { phase: previous.phase, reason: previous.reason };
  return answered ? { phase, reason, answered } : { phase, reason };
}

export const idleResources = (): ResourceStates => ({
  git: { phase: 'idle', reason: null }, usage: { phase: 'idle', reason: null },
  review: { phase: 'idle', reason: null }, documents: { phase: 'idle', reason: null },
  history: { phase: 'idle', reason: null },
  overview: { phase: 'idle', reason: null },
});

export const emptyDetail = (info: TaskInfo, core: TaskCore): TaskDetail => ({
  info,
  promptMarkdown: core.prompt.text ?? null,
  promptHistory: [], titleHistory: [],
  statusMarkdown: core.statusSummary.text ?? null,
  contextUsage: null, log: [], summaryState: null, reviewEvidence: [],
});

export function resourceReasonLabel(reason: string | null): string {
  switch (reason) {
    case 'git-snapshot-pending': return 'The Git snapshot is still warming.';
    case 'git-snapshot-refreshing': return 'The Git snapshot is being refreshed.';
    case 'git-snapshot-restored': return 'The Git snapshot was restored after a restart and is being confirmed.';
    case 'review-projection-pending': return 'The review projection is still warming.';
    case 'document-read-failed': return 'The document could not be read.';
    case 'document-access-denied': return 'The document is not accessible.';
    case 'section-not-found': return 'This section is no longer available for the card.';
    case 'task-index-warming': return 'The task index is still warming.';
    case 'core-generation-changed': return 'The task changed while this section loaded.';
    default: return reason ?? 'The request failed.';
  }
}
