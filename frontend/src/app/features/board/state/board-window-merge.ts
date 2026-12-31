import { boardCardReferenceKey, type GroupedJobs, type GroupedJobsResponse, type TaskInfo } from '../../../models/task.model';

/** Stable card identity across board snapshots (board cards may omit `taskKey`). */
function boardCardIdentity(job: TaskInfo): string {
  return job.taskKey || `${job.watchPath}::${job.id}`;
}

function windowIdentities(grouped: GroupedJobs, references?: GroupedJobsResponse['laneReferences']): Set<string> {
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

/**
 * AGT-5129: keep a held full board current from a windowed board snapshot.
 * A card in the window replaces its full-board copy, including its lane, and
 * leads its lane in window order; the cards outside the window follow.
 * When a newer page still references a missing card, keep its full copy.
 */
export function mergeBoardWindow(
  full: GroupedJobs,
  previousWindow: GroupedJobs | null,
  window: GroupedJobs,
  references?: GroupedJobsResponse['laneReferences'],
): GroupedJobs {
  const inWindow = windowIdentities(window);
  const left = previousWindow ? windowIdentities(previousWindow, references) : new Set<string>();
  for (const id of inWindow) left.delete(id);
  const lanes = new Set([...Object.keys(full), ...Object.keys(window)]) as Set<keyof GroupedJobs>;
  const merged = {} as Record<keyof GroupedJobs, TaskInfo[]>;
  for (const lane of lanes) {
    const outside = (full[lane] ?? []).filter(job => {
      const id = boardCardIdentity(job);
      return !inWindow.has(id) && !left.has(id);
    });
    merged[lane] = [...(window[lane] ?? []), ...outside];
  }
  return merged as GroupedJobs;
}
