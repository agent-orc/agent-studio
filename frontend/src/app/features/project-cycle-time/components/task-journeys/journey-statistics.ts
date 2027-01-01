import { TaskState } from '../../../../models/task.model';
import {
  CYCLE_TIME_STAGE_KEYS,
  type CycleTimeStageKey,
  type ProjectCycleTimeResponse,
  type TaskCycleTimeRow,
} from '../../models/project-cycle-time.model';

export type JourneyMetric = 'lead' | 'active' | 'wait' | 'efficiency';
export type JourneyPath = 'all' | 'first' | 'loops' | 'escalated';

function distribution(values: number[]) {
  if (!values.length) return null;
  values.sort((a, b) => a - b);
  const count = values.length;
  const rank = (fraction: number) => values[Math.ceil(fraction * count) - 1];
  const median = (values[Math.floor((count - 1) / 2)] + values[Math.floor(count / 2)]) / 2;
  return { count, median, p10: rank(0.1), p25: rank(0.25), p75: rank(0.75), p90: rank(0.9), p95: rank(0.95),
    mean: values.reduce((sum, value) => sum + value, 0) / count };
}

function looped(task: TaskCycleTimeRow): boolean {
  return task.codingRuns > 1 || task.backwardTransitions > 0;
}

function escalated(task: TaskCycleTimeRow): boolean {
  return task.transitions?.some(move => move.to === TaskState.Escalated || move.from === TaskState.Escalated) ?? false;
}

/** Model filter value of a card without a recorded model. */
export const NO_MODEL = 'none';

/** The model a journey is filtered by: the card's model, or `NO_MODEL`. */
export function journeyModel(task: TaskCycleTimeRow): string {
  return task.model?.trim() || NO_MODEL;
}

export function matchesPath(task: TaskCycleTimeRow, path: JourneyPath): boolean {
  switch (path) {
    case 'all': return true;
    case 'first': return Boolean(task.transitions?.length) && task.codingRuns === 1 && !looped(task) && !escalated(task);
    case 'loops': return looped(task);
    case 'escalated': return escalated(task);
  }
}

function flowEfficiency(task: TaskCycleTimeRow): number | null {
  const active = task.activeSeconds ?? task.flow?.activeSeconds;
  const total = task.episodeSeconds ?? task.flow?.episodeSeconds;
  return active != null && total && total > 0 ? 100 * active / total : null;
}

function metricValue(task: TaskCycleTimeRow, metric: JourneyMetric): number | null | undefined {
  switch (metric) {
    case 'lead': return task.leadTimeSeconds;
    case 'active': return task.activeSeconds ?? task.flow?.activeSeconds;
    case 'wait': {
      const flow = task.flow ?? task;
      const waits = [flow.resourceWaitSeconds, flow.humanWaitSeconds, flow.dependencyWaitSeconds];
      return waits.every(value => value != null) ? waits.reduce<number>((sum, value) => sum + (value ?? 0), 0) : null;
    }
    case 'efficiency': return flowEfficiency(task);
  }
}

function metricDistribution(tasks: readonly TaskCycleTimeRow[], metric: JourneyMetric) {
  return distribution(tasks.map(task => metricValue(task, metric))
    .filter((value): value is number => value != null && Number.isFinite(value) && value >= 0));
}

export function summarizeJourneys(tasks: readonly TaskCycleTimeRow[], metric: JourneyMetric) {
  return {
    count: tasks.length,
    metric: metricDistribution(tasks, metric),
    efficiency: metricDistribution(tasks, 'efficiency'),
    recordedPaths: tasks.filter(task => task.transitions?.length).length,
    loops: tasks.filter(looped).length,
    escalations: tasks.filter(escalated).length,
  };
}

// The additive stages track lane dwell. Only dedicated wait and execution
// stages have a known split. Episode totals cannot be assigned to mixed stages.
const WAIT_PERCENT: Partial<Record<CycleTimeStageKey, number>> = {
  queueWait: 100, reviewWait: 100, humanReview: 100,
  testGate: 0, integration: 0,
};

export function journeyStages(data: ProjectCycleTimeResponse, cohort: readonly TaskCycleTimeRow[]) {
  const labels = new Map(data.aggregates.filter(row => row.kind === 'stage').map(row => [row.stage, row.label]));
  return CYCLE_TIME_STAGE_KEYS.flatMap(key => {
    const values = cohort.map(task => task.stages?.[key]).filter((value): value is number =>
      value != null && Number.isFinite(value) && value > 0);
    const stats = distribution(values);
    return stats ? [{ key, label: labels.get(key) ?? key, waitPercent: WAIT_PERCENT[key] ?? null, ...stats }] : [];
  });
}
