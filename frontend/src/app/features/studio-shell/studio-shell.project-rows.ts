import type { GroupedJobs, TaskInfo } from '../../models/task.model';
import { projectIdentity } from '../../services/project-identity.util';
import { isDecisionCard, isDecisionOpen } from '../../models/decision-card-presentation';

export interface ExplorerLaneCounts {
  ready: number;
  progress: number;
  humanReview: number;
  /**
   * AGT-2795: open decision cards waiting for their decider. Not a lane (they
   * sit in Preparation), but active work waiting on a person, so the project
   * number includes them.
   * Absent on older callers; read as zero.
   */
  decisions?: number;
}

export interface ProjectSidebarRow {
  name: string;
  initial: string;
  color: string;
  totalJobs: number;
  laneCounts: ExplorerLaneCounts;
  isActive: boolean;
}

interface ProjectAccumulator {
  laneCounts: ExplorerLaneCounts;
}

const EMPTY_LANE_COUNTS: ExplorerLaneCounts = { ready: 0, progress: 0, humanReview: 0 };

function emptyLaneCounts(): ExplorerLaneCounts {
  return { ...EMPTY_LANE_COUNTS };
}

export function buildProjectSidebarRows(
  grouped: GroupedJobs,
  knownProjectNames: readonly string[],
  active: string | null,
): ProjectSidebarRow[] {
  const projects = new Map<string, ProjectAccumulator>();
  const ensureProject = (name: string): ProjectAccumulator => {
    let value = projects.get(name);
    if (!value) {
      value = { laneCounts: emptyLaneCounts() };
      projects.set(name, value);
    }
    return value;
  };

  for (const [laneKey, lane] of Object.entries(grouped)) {
    // `review` is the legacy alias of `autoReview` (see GroupedJobs) - iterating
    // it would double-count every auto-review card. `archive` is terminal.
    // Neither feeds a visible board chip, so skip both outright.
    if (laneKey === 'archive' || laneKey === 'review') continue;
    for (const job of lane as TaskInfo[]) {
      // Register the project so a row still appears for it even when all its
      // work sits in lanes that do not feed the active-work count (backlog,
      // completed, ...).
      const project = ensureProject(job.projectName ?? '');
      if (isDecisionCard(job)) {
        // A decision card never enters a runner lane; count it once, as an
        // open decision, never also as lane work.
        if (job.decision && isDecisionOpen(job.decision)) {
          project.laneCounts.decisions = (project.laneCounts.decisions ?? 0) + 1;
        }
        continue;
      }
      if (laneKey === 'ready'
          && job.pickupHold?.classification !== 'stalled'
          && job.pickupHold?.classification !== 'unsatisfiable') project.laneCounts.ready++;
      else if (laneKey === 'progress') project.laneCounts.progress++;
      // Escalations wait on the human just like a plain human-review card
      // (arguably more urgently), so they fold into the Human Review chip
      // rather than falling out of every counter.
      else if (laneKey === 'humanReview' || laneKey === 'escalated') project.laneCounts.humanReview++;
    }
  }

  for (const name of knownProjectNames) ensureProject(name);

  return Array.from(projects.entries())
    .map(([name, project]) => {
      const id = projectIdentity(name);
      const { ready, progress, humanReview, decisions = 0 } = project.laneCounts;
      return {
        name,
        initial: id.initial,
        color: id.color,
        // The project number is "active work" and, by construction, the exact
        // sum of the board chips shown directly under it (three lanes plus
        // open decisions) (invariant:
        // every aggregate equals the sum of its visible children). Backlog,
        // Delivered/Completed and Archive are intake / done - not running
        // work - so they count nowhere here.
        totalJobs: ready + progress + humanReview + decisions,
        laneCounts: project.laneCounts,
        isActive: active === name,
      };
    })
    .sort((a, b) => a.name.localeCompare(b.name));
}
