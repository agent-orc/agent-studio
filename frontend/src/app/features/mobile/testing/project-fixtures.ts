import type { BriefStageId } from '../models/brief-stage';
import type { BriefNumber, BriefProject, BriefState, ProjectsBrief } from '../models/project-brief';

/** Invented projects for the phone pages of AGT-5590, in the wire form of `GET /api/operator/projects/brief`. */
export function numberOf(id: string, name: string, value: number | null, unit: string, extra: Partial<BriefNumber> = {}): BriefNumber {
  return { id, name, value, unit, better: 'higher', state: value === null ? 'none' : 'ok', means: 'Cards finished in seven days.',
    how: 'Counts completed cards.', series: value === null ? [] : [value], ...extra };
}

export const FINISHED = numberOf('finished-cards', 'Finished cards', 41, 'cards', { series: [30, 33, 31, 38, 36, 35, 39, 41] });
const FIRST_ROUND = numberOf('first-round', 'Done in one round', 71, 'percent', { series: [60, 62, null, 66, 70, 69, 70, 71],
  means: 'Finished cards that no review sent back.', how: 'Share of the cards finished in seven days.' });
const VERSIONS = numberOf('versions', 'Versions', 6, 'versions', { series: [4, 4, 5, 4, 4, 5, 3, 6], means: 'Versions that went live in seven days.' });
const ANSWERS = numberOf('answers', 'Answers', 99.95, 'percent', { series: [99.9, 99.8, 100, 100, 99.9, 99.95, 99.9, 99.95],
  means: 'Share of requests answered in seven days.', how: 'Health checks, weakest environment.' });
const SPEED = numberOf('answer-time', 'Time to answer', 420, 'ms', { better: 'lower', series: [180, 190, 200, 380, 420],
  means: 'Half of the answers were faster.', how: 'Health checks of 24 hours, slowest environment.' });

export function projectOf(id: string, name: string, workspace: string, stages: Partial<Record<BriefStageId, readonly BriefNumber[]>>,
  extra: Partial<BriefProject> = {}): BriefProject {
  const state = (numbers: readonly BriefNumber[]): BriefState => numbers.some(number => number.state === 'warning') ? 'warning'
    : numbers.some(number => number.state === 'ok') ? 'ok' : 'none';
  return { id, name, workspace, success: null, ...extra, stages: (['build', 'release', 'run', 'use', 'learn'] as const)
    .map(stage => ({ id: stage, state: state(stages[stage] ?? []), numbers: stages[stage] ?? [] })) };
}

/** Stores a measure of success as the server does. */
export function withMeasure(project: BriefProject, id: string, target: number): BriefProject {
  const stages = project.stages.map(stage => {
    const numbers = stage.numbers.map(number => number.id !== id ? number
      : { ...number, target, state: (number.better === 'higher' ? number.value! >= target : number.value! <= target) ? 'ok' as const : 'warning' as const });
    return { ...stage, numbers, state: numbers.some(number => number.state === 'warning') ? 'warning' as const : stage.state };
  });
  const stage = stages.find(entry => entry.numbers.some(number => number.id === id))!;
  const number = stage.numbers.find(entry => entry.id === id)!;
  return { ...project, stages, success: { stage: stage.id, id, name: number.name, value: number.value, unit: number.unit, better: number.better,
    target, verdict: number.state === 'warning' ? 'no' : 'yes' } };
}

export const STUDIO = withMeasure(projectOf('PROJ-1', 'Agent Studio', 'studio', { build: [FINISHED, FIRST_ROUND], release: [VERSIONS], run: [ANSWERS, SPEED] }), 'first-round', 60);
export const WEBSITE = withMeasure(projectOf('PROJ-2', 'Product website', 'studio', { build: [{ ...FINISHED, value: 5, series: [5, 5, 5] }], release: [VERSIONS], run: [ANSWERS] }), 'finished-cards', 4);
/** Misses its target: the finished cards fell for three weeks. */
export const LEARNING = withMeasure(projectOf('PROJ-4', 'Learning site', 'learning',
  { build: [{ ...FINISHED, value: 12, series: [18, 19, 21, 20, 22, 19, 15, 12] }], run: [ANSWERS] }), 'finished-cards', 20);
export const PRICES = projectOf('PROJ-3', 'Price list', 'studio', { build: [{ ...FINISHED, value: 2, series: [1, 3, 2] }], release: [{ ...VERSIONS, value: 0, series: [0] }], run: [ANSWERS] },
  { canSetMeasure: true });
export const NOTES = projectOf('PROJ-5', 'Notes', 'learning', {}, { unread: ['release'] });
export const PROJECTS = [STUDIO, WEBSITE, PRICES, LEARNING, NOTES];
export const WELL = [STUDIO, WEBSITE];

export function briefOf(projects: readonly BriefProject[], extra: Partial<ProjectsBrief> = {}): ProjectsBrief {
  const values = (id: string) => projects.flatMap(project => project.stages).flatMap(stage => stage.numbers)
    .flatMap(number => number.id === id && number.value !== null ? [number.value] : []);
  const sum = (id: string) => values(id).length ? values(id).reduce((all, value) => all + value, 0) : null;
  const answers = values('answers');
  return {
    measuredAt: '2026-12-28T08:56:00Z', workspaces: [{ id: 'studio', name: 'Agent Studio' }, { id: 'learning', name: 'Learning' }],
    totals: [{ stage: 'build', name: 'Finished cards', value: sum('finished-cards'), unit: 'cards' }, { stage: 'release', name: 'Versions', value: sum('versions'), unit: 'versions' },
      { stage: 'run', name: 'Answers', value: answers.length ? answers.reduce((all, value) => all + value, 0) / answers.length : null, unit: 'percent' },
      { stage: 'use', value: null }, { stage: 'learn', value: null }],
    projects, ...extra,
  };
}
