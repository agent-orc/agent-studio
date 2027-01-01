import { TaskInfo, TaskState, type RunnerStatus } from '../../../models/task.model';

/**
 * Lane phases for the 2-ready filesystem state. Mirrors backend
 * `LifecyclePhases` (only the Ready-group values; 3-progress phases live
 * on the same field but are not surfaced here). Centralised so the lane
 * split, the card phase chip, and any future test helpers agree on the
 * legal set.
 */
export const READY_PHASES = {
  humanReady: 'human-ready',
  intakeRunning: 'intake-running',
  intakeBlocked: 'intake-blocked',
  intakePassed: 'intake-passed',
} as const;

export interface ReadyLaneSplit {
  /** Human Ready: cards the user has marked ready, no intake verdict yet. */
  humanReady: TaskInfo[];
  /**
   * Preparation: cards the orchestrator preparation/intake loop is processing
   * (`intake-running`), has flagged for human attention (`intake-blocked`),
   * or has approved for pickup (`intake-passed`). Bundling the three lets
   * the UI render Preparation as one column with phase-aware chips on cards;
   * the lane stays empty (and so is hidden) when no card is mid-preparation.
   */
  intake: TaskInfo[];
}

/**
 * Splits the existing 2-ready bucket into the two lanes we render under
 * the Backlog group. Compatibility rule (see
 * docs/concepts/expanded-lifecycle-lanes-plan-2026-05.md section 10):
 * a job with no `phase` defaults to Human Ready, so existing job folders
 * that predate the field continue to render correctly.
 *
 * Pure so the lane projection stays unit-testable without TestBed.
 */
export function splitReadyByPhase(jobs: readonly TaskInfo[]): ReadyLaneSplit {
  const humanReady: TaskInfo[] = [];
  const intake: TaskInfo[] = [];
  for (const j of jobs) {
    if (isReadyIntake(j.phase)) {
      intake.push(j);
    } else {
      humanReady.push(j);
    }
  }
  return { humanReady, intake };
}

export function isReadyIntake(phase: string | null | undefined): boolean {
  return phase === READY_PHASES.intakeRunning
    || phase === READY_PHASES.intakeBlocked
    || phase === READY_PHASES.intakePassed;
}

/**
 * AGT-3587: true for the one Ready card per project that the runner takes
 * next. The runner status `queuedJobIds` list is the pickup order itself
 * (the per-project lane order minus held cards), so its head is the card a
 * free slot claims; every other Ready card is merely queued.
 */
export function isReadyQueueHead(job: TaskInfo, status: RunnerStatus): boolean {
  if (job.state !== TaskState.Ready) return false;
  return status.projects[job.projectName]?.queuedJobIds?.[0] === job.id;
}
