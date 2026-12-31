import { boardCardReferenceKey, type GroupedJobs, type GroupedJobsResponse, type TaskInfo } from '../../../models/task.model';

/** Stable card identity across board snapshots (board cards may omit `taskKey`). */
function boardCardIdentity(job: TaskInfo): string {
  return job.taskKey || `${job.watchPath}::${job.id}`;
}

export function windowIdentities(grouped: GroupedJobs, references?: GroupedJobsResponse['laneReferences']): Set<string> {
  const referenced = references && new Set(Object.values(references).flat().map(boardCardReferenceKey));
  const ids = new Set<string>();
  for (const lane of Object.values(grouped)) {
    for (const job of lane ?? []) {
      if (referenced?.has(`${job.projectName}::${job.key ?? job.id}`)) continue;
      ids.add(boardCardIdentity(job));
    }
  }
  return ids;
}

/** Track removals for one full read, including cards that arrived after it started. */
export class BoardWindowChanges {
  readonly removed = new Set<string>();

  constructor(
    private previous: GroupedJobs,
    private references: GroupedJobsResponse['laneReferences'],
  ) {}

  observe(current: GroupedJobs, references: GroupedJobsResponse['laneReferences']): void {
    if (current === this.previous) return;
    // Only a new page can confirm displacement. Local deletions leave its list intact.
    const newerReferences = references === this.references ? undefined : references;
    for (const id of windowIdentities(this.previous, newerReferences)) this.removed.add(id);
    for (const id of windowIdentities(current)) this.removed.delete(id);
    this.previous = current;
    this.references = references;
  }
}

/**
 * AGT-5129: keep a held full board current from a windowed board snapshot.
 * A card in the window replaces its full-board copy, including its lane, and
 * leads its lane in window order; the cards outside the window follow.
 * The current window takes precedence even if a removed card has returned.
 */
export function mergeBoardWindow(
  full: GroupedJobs,
  window: GroupedJobs,
  removed: ReadonlySet<string>,
): GroupedJobs {
  const inWindow = windowIdentities(window);
  const lanes = new Set([...Object.keys(full), ...Object.keys(window)]) as Set<keyof GroupedJobs>;
  const merged = {} as Record<keyof GroupedJobs, TaskInfo[]>;
  for (const lane of lanes) {
    const outside = (full[lane] ?? []).filter(job => {
      const id = boardCardIdentity(job);
      return !inWindow.has(id) && !removed.has(id);
    });
    merged[lane] = [...(window[lane] ?? []), ...outside];
  }
  return merged as GroupedJobs;
}
