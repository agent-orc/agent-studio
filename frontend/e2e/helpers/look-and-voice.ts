/** Answers of the page "Look and voice" (`#/apps/look-and-voice/...`): the team file of one project, the stored pictures and the earlier versions. */
import { createHash } from 'node:crypto';
import type { Page, Route } from '@playwright/test';
import type { RoundSpeech } from '../../src/app/features/round-player/models/round-speech';
import type { MemberPresentation, TeamPresentationStyle } from '../../src/app/domain/team/team-presentation';
import { SUB_APPS } from '../../src/app/features/sub-apps/sub-app.registry';
import type { Sample, SampleResult } from '../../src/app/features/sub-apps/look-and-voice/models/look-samples';
import { json, mockBackend } from './mobile-phone';
import type { Traffic } from './morning-round';
import { silence, trackSound } from './round-sound';

export const LOOK = SUB_APPS.find(app => app.id === 'look-and-voice')!;
export const PROJECT = '/api/projects/PROJ-001/team';
const WORKSPACE = '/api/workspaces/ws-default/team';

/** In the order of the team file; the page puts the six core roles first. */
const MEMBERS = [
  { id: 'TMI-7', name: 'Avery', roleId: 'design-lead', role: 'Design lead' },
  { id: 'TMI-1', name: 'Rowan', roleId: 'chief-of-staff', role: 'Chief of staff' },
  { id: 'TMI-2', name: 'Casey', roleId: 'release-manager', role: 'Release manager' },
  { id: 'TMI-3', name: 'Sam', roleId: 'deployment-hosting', role: 'Deployment and hosting' },
  { id: 'TMI-4', name: 'Jordan', roleId: 'quality-lead', role: 'Quality lead' },
  { id: 'TMI-5', name: 'Riley', roleId: 'review-lead', role: 'Review lead' },
  { id: 'TMI-6', name: 'Quinn', roleId: 'cost-controller', role: 'Cost controller' },
  { id: 'TMI-8', name: 'Ellis', roleId: 'documentation-editor', role: 'Documentation editor' },
];
const ROLES = [
  ...MEMBERS.map(member => ({ id: member.roleId, title: member.role })),
  ...['Area warden', 'Card steward', 'Chronicler', 'Improvement scout', 'People partner', 'Platform', 'Product manager', 'Security officer']
    .map(title => ({ id: title.toLowerCase().replace(' ', '-'), title })),
].sort((a, b) => a.title.localeCompare(b.title, 'en')).map(role => ({ ...role, revision: '1', availableSlots: 1 }));

const petals = (fill: string) => [0, 60, 120, 180, 240, 300].map(turn => `<path transform="rotate(${turn} 100 100)" fill="${fill}" d="M100 96C78 74 82 38 100 32C118 38 122 74 100 96Z"/>`).join('');
const drawing = (ground: string, fill: string) => `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 200"><rect width="200" height="200" fill="${ground}"/>${petals(fill)}</svg>`;
const nameOf = (svg: string) => createHash('sha256').update(svg).digest('hex');
/** Pictures of the earlier versions. */
const EARLIER = [drawing('#dfe9df', '#d9694f'), drawing('#d8dff0', '#5a63b5'), drawing('#f4e4cf', '#3f7f6b')];

/** A member with its own values; the relations and rights beside them have to survive a save. */
export const STORED: MemberPresentation = {
  line: 'Asks for the proof.', tone: { warmth: 50, directness: 80, scepticism: 90, humour: 50, length: 50, formality: 50 }, habit: 'Names the missing test',
  voice: 'Tone: direct, sceptical. Habit: Names the missing test.', answerLength: { chat: 2, alert: 1, round: 3 }, portrait: nameOf(EARLIER[0]),
  recipe: { set: 'birds', picture: 'Owl', colour: 'Blue' },
};

const FACTS = {
  red: 'The deploy of 14:20 is red. 3 of 212 tests fail.',
  green: 'The deploy of 09:30 is green. 212 of 212 tests pass. The Owner has nothing to do.',
  decide: 'The Owner has to decide by 17:00 whether release 2.9 goes out. 4 cards are blocked until then.',
};
const sample = (question: string, facts: string, current: string, draft: string, missingInDraft: readonly string[] = []): Sample => ({
  question, facts, current: { text: current, error: null }, draft: { text: draft, error: null },
  comparison: { sameFacts: !missingInDraft.length, missingInCurrent: [], missingInDraft },
});

/** What the server answers to "Try it"; the new tone leaves out a number in the first answer. */
export const SAMPLES: SampleResult = {
  tokens: 4_380,
  samples: [
    sample('How is the deploy?', FACTS.red, 'The deploy of 14:20 is red. 3 of 212 tests fail.',
      'I am sorry to say that the deploy of 14:20 is red. A few of the 212 tests fail, and I am on it with you.', ['3']),
    sample('Is there anything I have to do?', FACTS.green, 'Nothing to do. The deploy of 09:30 is green, 212 of 212 tests pass.',
      'You have nothing to do, enjoy your morning. The deploy of 09:30 is green and all 212 tests pass.'),
    sample('What do you need from me?', FACTS.decide, 'Decide by 17:00 whether release 2.9 goes out. 4 cards are blocked until then.',
      'I need one decision from you, please: does release 2.9 go out? By 17:00 would be great, because 4 cards stay blocked until then.'),
  ],
};

export interface Definition {
  presentationStyle?: TeamPresentationStyle;
  memberSettings?: Record<string, { presentation?: MemberPresentation; attributes?: unknown }>;
  [field: string]: unknown;
}

export interface LookBackend {
  readonly traffic: Traffic;
  /** The writing requests in their order; a stored picture has no body here. */
  readonly writes: { method: string; path: string; body: { definition: Definition; baseVersion: string; reason: string } | null }[];
  readonly pictures: Map<string, string>;
  /** The tries of a tone in their order. */
  readonly tries: { path: string; body: { voice: string; projectId?: string } }[];
  definition: Definition;
  version: string;
  /** Whether this installation writes look and voice, as `load` and as a publish say. */
  saves: { load: boolean; publish: boolean };
  /** The spoken round of today: the six core roles, four parts of 5, 7, 8 and 10 s each. */
  speech: RoundSpeech;
  budget: { keyStored: boolean; month: string; monthlyLimitUsd: number; usedUsd: number; calculated: true };
  /** The voices a sample was asked for. */
  readonly samples: string[];
}

export const SPOKEN = ['Two questions wait for you.', 'One of them holds the next release.', 'The other one can wait until Wednesday.', 'Nothing else changed since Thursday.'];
const VOICES: Readonly<Record<string, string>> = { 'TMI-1': 'Gacrux', 'TMI-2': 'Fenrir', 'TMI-3': 'Algenib', 'TMI-4': 'Kore', 'TMI-5': 'Sulafat', 'TMI-6': 'Schedar' };

function spokenRound(): RoundSpeech {
  return { state: 'ready', members: MEMBERS.filter(member => VOICES[member.id]).map(member => ({
    instanceId: member.id, roleId: member.roleId, voice: VOICES[member.id], rate: 1, fixedParts: null,
    parts: SPOKEN.map((text, part) => ({ text, seconds: [5, 7, 8, 10][part], levels: [40, 100, 60], url: `/api/workspace/speech/sounds/${member.id}-${part + 1}` })),
  })) };
}

const change = (day: number, person: string, style: TeamPresentationStyle, members: Record<string, MemberPresentation>) =>
  ({ version: String(day).padStart(40, '0'), atUtc: `2026-12-${String(day).padStart(2, '0')}T14:05:00Z`, person, style, members });

const versions = Array.from({ length: 10 }, (_, index) => change(27 - index, index % 3 ? 'Alex' : 'Robin', { set: ['toys', 'flowers', 'patterns'][index % 3] },
  Object.fromEntries(MEMBERS.map((member, place) => [member.id, {
    ...STORED, line: `Line of 27 December, ${member.name}`, habit: 'Counts twice', voice: 'Tone: direct, sceptical. Habit: Counts twice.',
    portrait: nameOf(EARLIER[(place + index) % EARLIER.length]), recipe: index % 3 === 0 ? { set: 'toys', picture: ['Train', 'Sailboat'][place % 2], colour: 'Green' } : undefined,
  }]))));

/** The project and its workspace; the workspace team has no members. */
export async function mockLook(page: Page, start: Definition = {}): Promise<LookBackend> {
  await page.clock.setFixedTime(new Date('2026-12-28T08:10:00Z'));
  const boot = await mockBackend(page);
  const sent: Traffic['sent'] = [];
  const backend: LookBackend = {
    traffic: { ...boot, sent }, writes: [], tries: [], version: 'a'.repeat(40), saves: { load: true, publish: true }, pictures: new Map(EARLIER.map(svg => [nameOf(svg), svg])),
    speech: spokenRound(), budget: { keyStored: true, month: '2026-12', monthlyLimitUsd: 5, usedUsd: 0.4, calculated: true }, samples: [],
    definition: { schemaVersion: 1, members: MEMBERS.map(member => member.id), relations: [{ kind: 'reports-to', from: 'TMI-2', to: 'owner' }],
      rights: [{ decisionKind: 'review.release', right: 'alone', holder: '@casey', team: { workspaceId: 'ws-default', projectId: 'PROJ-001' } }], weeklyBudgetUsd: 40,
      memberSettings: { 'TMI-2': { attributes: { autonomy: 'A1' } } }, ...start },
  };
  page.on('request', request => {
    const path = new URL(request.url()).pathname;
    if (path.startsWith('/api/')) sent.push({ method: request.method(), path });
  });
  const state = (definition: Definition, version: string | null) => ({
    scope: { workspaceId: 'ws-default', projectId: 'PROJ-001' }, owner: 'Studio Owner', definition, version, operations: [], workspaceMembers: [], roles: ROLES,
    members: MEMBERS.map(member => ({ ...member, handle: `@${member.name.toLowerCase()}`, previousHandles: [], revision: '1', state: 'active', place: null, grantable: [] })),
    savesPresentation: backend.saves.load,
  });
  const refuse = (route: Route, status: number, body: object) => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
  await page.route(`**${PROJECT}/load`, route => json(route, state(backend.definition, backend.version)));
  await page.route(`**${WORKSPACE}/load`, route => json(route, state({ schemaVersion: 1, members: [], relations: [], rights: [] }, null)));
  await page.route('**/team/presentation/versions', route => json(route, { versions }));
  await page.route('**/api/workspaces/*/portraits/*', route => {
    const [request, name] = [route.request(), new URL(route.request().url()).pathname.split('/').at(-1)!];
    if (request.method() === 'PUT') {
      const svg = request.postData()!;
      backend.writes.push({ method: 'PUT', path: new URL(request.url()).pathname, body: null });
      if (nameOf(svg) !== name || svg.includes('aria-hidden')) return refuse(route, 422, { error: 'portrait-refused' });
      backend.pictures.set(name, svg);
      return json(route, { sha256: name });
    }
    const body = backend.pictures.get(name);
    return body ? route.fulfill({ contentType: 'image/svg+xml', body }) : refuse(route, 404, { error: 'portrait-not-found' });
  });
  await page.route('**/presentation/samples', route => {
    backend.tries.push({ path: new URL(route.request().url()).pathname, body: route.request().postDataJSON() });
    return json(route, SAMPLES);
  });
  await trackSound(page);
  await page.route('**/api/projects/Fixture%20Project/morning-round/speech', route => json(route, backend.speech));
  await page.route('**/api/workspace/speech', route => json(route, backend.budget));
  await page.route('**/api/workspace/speech/sounds/*', route => route.fulfill({ contentType: 'audio/wav', body: silence(20) }));
  await page.route('**/api/workspace/speech/sample', route => {
    const { voice } = route.request().postDataJSON() as { voice: string };
    backend.samples.push(voice);
    return json(route, { url: `/api/workspace/speech/sounds/sample-${voice}`, seconds: 4, text: 'Good morning. This is how I will read the round to you.' });
  });
  await page.route('**/team/publish', route => {
    const body = route.request().postDataJSON() as { definition: Definition; baseVersion: string; reason: string };
    backend.writes.push({ method: 'POST', path: new URL(route.request().url()).pathname, body });
    if (!backend.saves.publish) {
      return refuse(route, 422, { error: 'team-definition-invalid', issues: [{ severity: 'error', code: 'presentation-off', message: 'Look and voice are switched off.', memberIds: [] }] });
    }
    if (body.baseVersion !== backend.version) {
      return refuse(route, 409, { error: 'team-version-changed', message: 'The active team version changed. Reload the team before publishing.' });
    }
    backend.definition = body.definition;
    backend.version = nameOf(JSON.stringify(body.definition)).slice(0, 40);
    return json(route, { version: backend.version, issues: [] });
  });
  return backend;
}
