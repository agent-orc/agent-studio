/** Answers of the page "Schedule and skills" (`#/apps/morning-round/setup`): one stored schedule, seven runs, seven skills and a board. */
import type { Page, Route } from '@playwright/test';
import { CHARTS, notMeasured, widgetOf } from '../../src/app/features/report-widgets/testing/round-widgets.fixture';
import { json } from './mobile-phone';
import { TEAM, mockRound, type Traffic } from './morning-round';

const SKILLS: Readonly<Record<string, readonly [name: string, sentence: string]>> = {
  'chief-of-staff': ['decision-briefing', 'Reads the other reports and names what only the owner can decide.'],
  'release-manager': ['release-report', 'Says what reached the servers and what holds the next release.'],
  'deployment-hosting': ['host-report', 'Reports the state of every server by its name.'],
  'quality-lead': ['quality-report', 'Shows which proof is missing and which tests cannot be trusted.'],
  'review-lead': ['review-queue-report', 'Measures how long finished work waits for its review.'],
  'cost-controller': ['quota-report', 'Compares the use of the week with its limit.'],
};
const RULES = [
  'Start with the one fact that changed most since yesterday.', 'Every figure comes from the facts of the session and links to its source.',
  'Compare each figure with yesterday and with last week.', 'Write short sentences, and name people and servers by their names.',
];
const skill = (name: string, roleId: string | null, sentence: string) => ({
  name, roleId, version: roleId === 'quality-lead' ? '1.4' : '1.2', changedAtUtc: '2026-12-22T09:30:00Z', changedBy: 'Robin', sentence, rules: RULES,
  path: `.agents/skills/${name}/SKILL.md`,
});
const skills = [skill('morning-round', null, 'What every report of the round has in common.'),
  ...TEAM.map(member => skill(SKILLS[member.role][0], member.role, SKILLS[member.role][1]))];

/** Minutes from the start of the run to the start and to the end of a member. */
const TIMES: Readonly<Record<string, readonly [number, number, number]>> = {
  'chief-of-staff': [20, 24, 18], 'release-manager': [0, 9, 14], 'deployment-hosting': [0, 13, 13], 'quality-lead': [1, 12, 15], 'review-lead': [2, 8, 9], 'cost-controller': [0, 5, 12],
};
const after = (start: string, minutes: number) => new Date(Date.parse(start) + minutes * 60_000).toISOString();

export function runOf(id: string, start: string, changes: { failed?: Readonly<Record<string, string>>; only?: string; by?: string; open?: boolean } = {}) {
  const members = TEAM.filter(member => !changes.only || member.role === changes.only).map(member => {
    const [from, to, tokens] = TIMES[member.role];
    const reason = changes.failed?.[member.role];
    const shift = changes.only ? from : 0;
    return {
      instanceId: `TMI-${TEAM.indexOf(member) + 1}`, roleId: member.role, state: changes.open ? 'running' : reason ? 'failed' : 'written',
      startedAtUtc: after(start, from - shift), finishedAtUtc: changes.open ? null : after(start, to - shift), tokens: changes.open ? 0 : reason ? 2000 : tokens * 1000,
      ...(reason ? { reason } : {}), skills: ['morning-round', SKILLS[member.role][0]],
    };
  });
  return {
    id, startedAtUtc: start, finishedAtUtc: changes.open ? null : members.map(member => member.finishedAtUtc!).sort().at(-1)!,
    startedBy: changes.by ? { kind: 'person', name: changes.by } : { kind: 'schedule', name: 'schedule' },
    tokens: members.reduce((sum, member) => sum + member.tokens, 0), members,
  };
}

const widgets = [
  widgetOf(CHARTS.grid), widgetOf(CHARTS.runs), widgetOf(CHARTS.columns), widgetOf(CHARTS.bars), widgetOf(CHARTS.line), notMeasured(CHARTS.meter, 'meter'),
];

export interface SetupBackend {
  readonly traffic: Traffic;
  /** Bodies of the writes, in their order. */
  readonly writes: { method: string; path: string; body: unknown }[];
  settings: { enabled: boolean; days: string; start: string; memberBudgets: { instanceId: string; roleId: string; tokensLeft: number }[]; nextRunUtc: string | null };
  runs: ReturnType<typeof runOf>[];
}

/** The round of `mockRound` with a server that stores the schedule, the runs and the chosen widgets. */
export async function mockSetup(page: Page): Promise<SetupBackend> {
  const traffic = await mockRound(page);
  const backend: SetupBackend = {
    traffic, writes: [],
    settings: { enabled: true, days: 'working', start: '07:00', memberBudgets: TEAM.map((person, i) =>
      ({ instanceId: `TMI-${i + 1}`, roleId: person.role, tokensLeft: 132_000 - i * 10_000 })), nextRunUtc: '2026-12-29T06:00:00Z' },
    runs: [
      runOf('today', '2026-12-28T06:00:00Z', { failed: { 'deployment-hosting': 'no-host' } }),
      runOf('fri-2', '2026-12-25T09:12:00Z', { only: 'quality-lead', by: 'Alex' }), runOf('fri', '2026-12-25T06:00:00Z'), runOf('thu', '2026-12-24T06:00:00Z'),
      runOf('wed', '2026-12-23T06:00:00Z', { failed: { 'release-manager': 'team-member-lease-expired', 'review-lead': 'round-text-refused' } }),
      runOf('tue', '2026-12-22T06:00:00Z'), runOf('mon', '2026-12-21T06:00:00Z'),
    ],
  };
  const choices = new Map(TEAM.map(member => [member.role, { overview: 'grid', report: ['grid', 'runs'] }]));
  const answer = (path: string, reply: (route: Route) => unknown) => page.route(`**/api/projects/*/morning-round/${path}`, async route => {
    if (route.request().method() !== 'GET') backend.writes.push({ method: route.request().method(), path: new URL(route.request().url()).pathname, body: route.request().postDataJSON() });
    const body = await reply(route);
    if (body !== undefined) await json(route, body);
  });
  await answer('settings', route => {
    if (route.request().method() === 'PUT') {
      Object.assign(backend.settings, route.request().postDataJSON());
      const hour = Number(backend.settings.start.slice(0, 2)) - 1;
      backend.settings.nextRunUtc = backend.settings.enabled ? `2026-12-29T0${hour}:00:00Z` : null;
    }
    return backend.settings;
  });
  await answer('skills', () => skills);
  await answer('board', () => ({ date: '2026-12-28', members: TEAM.map(member => ({
    roleId: member.role, instanceId: null, key: [], comparison: { columns: ['Today', 'Yesterday', 'Last week'], rows: [] }, widgets, ...choices.get(member.role)!,
  })) }));
  await answer('board/*/choice', route => {
    const role = new URL(route.request().url()).pathname.split('/').at(-2)!;
    choices.set(role, route.request().postDataJSON());
    return choices.get(role);
  });
  await answer('runs?limit=20', () => backend.runs);
  await answer('runs', async route => {
    const { instanceIds, allowOverLimit } = route.request().postDataJSON() as { instanceIds: string[]; allowOverLimit?: boolean };
    const left = backend.settings.memberBudgets.find(row => row.instanceId === instanceIds[0])!.tokensLeft;
    if (left < 13_500 && !allowOverLimit) {
      await route.fulfill({ status: 409, contentType: 'application/json', body: JSON.stringify({ errorCode: 'over-limit', error: 'The member has too few weekly tokens.', estimatedTokens: 13_500, tokensLeft: left }) });
      return undefined;
    }
    backend.runs = [runOf('again', '2026-12-28T08:09:00Z', { only: TEAM[Number(instanceIds[0].slice(4)) - 1].role, by: 'Alex', open: true }), ...backend.runs];
    await route.fulfill({ status: 202, contentType: 'application/json', body: JSON.stringify({ runId: 'again' }) });
    return undefined;
  });
  await page.route('**/api/tasks', async route => {
    if (route.request().method() !== 'POST') return route.fallback();
    backend.writes.push({ method: 'POST', path: '/api/tasks', body: route.request().postDataJSON() });
    return json(route, { id: '20261228-round-wish', taskKey: 'FIX-40', routing: null });
  });
  return backend;
}
