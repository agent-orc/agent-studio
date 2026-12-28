import type { Page, WebSocketRoute } from '@playwright/test';
import { readFileSync } from 'fs';
import * as path from 'path';
import { json, mockBackend, setTheme } from '../../helpers/mobile-phone';

/**
 * The Studio and the provider behind `mobile-talk.spec.ts` (AGT-5595): a team that
 * can answer, one question with a recommendation, and a fake of Google's service.
 */

/** 09:00 on a Monday. */
const NOW = new Date('2026-12-28T09:00:00Z');
const at = (hours: number) => new Date(NOW.getTime() + hours * 3_600_000).toISOString();
const PROJECT = { project: 'PROJ-001', projectName: 'Fixture Project' };
export const QUESTION_ID = 'decision-card.opened|PROJ-001|FIX-1';
export const QUESTION_ADDRESS = `/#/m/decide/${encodeURIComponent(QUESTION_ID)}`;
export const QUESTION_TITLE = 'When should the websites move?';
const TOKEN = 'auth_tokens/fixture-once';
export const SETUP = { model: 'models/gemini-live-1' };
/** The policy of the delivered shell, which the test server does not send. */
const SHELL = readFileSync(path.resolve(__dirname, '../../../../deploy/k8s/base/Caddyfile.frontend'), 'utf8');
const header = (name: string) => new RegExp(`${name} "([^"]+)"`).exec(SHELL)![1];

export type Message = Record<string, any>; // eslint-disable-line @typescript-eslint/no-explicit-any

const none = { state: 'unavailable', value: null, provenance: null };
const known = (value: unknown) => ({ state: 'known', value, provenance: null });
const item = {
  ...PROJECT, occurrenceId: QUESTION_ID, subjectKind: 'card', subjectKey: 'FIX-1', cardKey: 'FIX-1', group: 'questions', title: QUESTION_TITLE,
  shortText: 'The websites are offline for one hour while they move.', waitingSince: at(-50), heldCards: 4, choices: 2,
};
const detail = {
  occurrenceId: QUESTION_ID, subjectKind: 'card', subjectKey: 'FIX-1', project: 'PROJ-001', revision: '1', cardRevision: 'card-1',
  title: QUESTION_TITLE, shortText: item.shortText, question: QUESTION_TITLE, owner: { label: 'Card', href: '/api/tasks/FIX-1?project=PROJ-001' },
  requester: known('team-member:prs_sam/session:s-1'), requiredDecider: 'owner', acceptsOwnAnswer: true,
  whyNow: 'The decision is open.', whatWaits: known([]), noAnswerOutcome: known('The websites stay where they are.'), noAnswerAt: none,
  options: [
    { id: 'friday', label: 'On Friday evening', consequences: 'Few people visit the websites then.' },
    { id: 'monday', label: 'On Monday morning', consequences: 'Everybody is there when something fails.' },
  ],
  recommendation: known({ optionId: 'friday', reason: known('Few people visit the websites on Friday evening.'), provenance: null }),
  permittedActions: [{ id: 'decide', owner: null, requiresReason: false }], safeChoice: none, evidence: [], recordedChoice: none, decisionId: null,
};
const member = (id: string, name: string, role: string, text: string, answers = true) => ({
  id, name, role, department: 'team', state: 'working', lastRun: { at: at(-2), text }, nextRunAt: at(21),
  ...(answers ? { chat: { handle: `@${name.toLowerCase()}`, projectName: PROJECT.projectName } } : {}),
});
const MEMBERS = [
  member('prs_iris', 'Iris', 'Design lead', 'The phone pages follow the design rules.'),
  member('prs_noah', 'Noah', 'Reliability engineer', 'All servers answer. One disk fills up in nine days.', false),
  member('prs_rowan', 'Rowan', 'Chief of staff', 'Four cards wait for the same answer.'),
  member('prs_sam', 'Sam', 'Release manager', 'The new server is ready for the websites.'),
];
const TEAM = {
  team: { state: 'working', permission: 'valid', permissionEndsAt: at(90), canRenew: true, members: 4, workingMembers: 4 },
  goals: [{ ...PROJECT, key: 'FIX-G1', title: 'The websites run on the new server', kind: 'goal', state: 'running', steps: 4, stepsDone: 3, next: 'The websites move',
    responsible: { handle: '@iris', name: 'Iris', role: 'design-lead', filled: true, instanceId: 'prs_iris' } }],
  members: MEMBERS,
  activity: MEMBERS.map(row => ({ at: row.lastRun.at, member: row.id, text: row.lastRun.text })),
};

export interface Studio {
  errors: string[];
  /** Requests and connections that leave Studio. */
  outside: string[];
  /** The bodies of the token requests. */
  sessions: Message[];
  /** Every request that changes something, as "POST /path". */
  writes: string[];
  /** What the browser sent to Google, without its speech. */
  sent: Message[];
  speech: () => number;
  closed: () => number | undefined;
  /** One message of Google. */
  say: (content: object) => void;
  finishLookup: (result: object) => void;
}

export const ON = { enabled: true, keyStored: true, canEdit: true };

/** `navigator.wakeLock` of the page; `window.wake` counts and controls it. */
export async function fakeWakeLock(page: Page, mode: 'works' | 'refuses' | 'missing'): Promise<void> {
  await page.addInitScript(kind => {
    const wake = { requests: 0, released: 0, held: 0, inTap: [] as boolean[], locks: [] as EventTarget[], mode: kind, microphoneBefore: false, asked: false };
    Object.assign(window, { wake });
    const microphone = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
    navigator.mediaDevices.getUserMedia = constraints => { wake.asked = true; return microphone(constraints); };
    class Lock extends EventTarget {
      released = false;
      release(): Promise<void> {
        if (!this.released) {
          this.released = true;
          wake.released++;
          wake.held--;
          this.dispatchEvent(new Event('release'));
        }
        return Promise.resolve();
      }
    }
    const request = () => {
      wake.requests++;
      wake.inTap.push(window.event?.type === 'click');
      if (wake.asked && wake.requests === 1) wake.microphoneBefore = true;
      if (wake.mode === 'refuses') return Promise.reject(new DOMException('No.', 'NotAllowedError'));
      const lock = new Lock();
      wake.locks.push(lock);
      wake.held++;
      return Promise.resolve(lock);
    };
    Object.defineProperty(navigator, 'wakeLock', { configurable: true, value: kind === 'missing' ? undefined : { request } });
  }, mode);
}

/** Hides or shows the page as a phone does; the browser drops every wake lock of a hidden page. */
export async function setVisible(page: Page, visible: boolean): Promise<void> {
  await page.evaluate(shown => {
    Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => shown ? 'visible' : 'hidden' });
    const { wake } = window as unknown as { wake?: { locks: { release(): void }[] } };
    if (!shown) wake?.locks.forEach(lock => lock.release());
    document.dispatchEvent(new Event('visibilitychange'));
  }, visible);
}

export async function mockStudio(page: Page, options: { setting?: unknown; theme?: 'light' | 'dark'; wake?: 'works' | 'refuses' | 'missing' } = {}): Promise<Studio> {
  const boot = await mockBackend(page);
  await setTheme(page, options.theme ?? 'light');
  await page.clock.install({ time: NOW });
  await fakeWakeLock(page, options.wake ?? 'works');
  const outside: string[] = [];
  const sessions: Message[] = [];
  const writes: string[] = [];
  const sent: Message[] = [];
  const lookup = { status: 'running', events: [] as object[] };
  let socket: WebSocketRoute | null = null;
  let speech = 0;
  let closed: number | undefined;
  page.on('request', request => {
    const { hostname, protocol, pathname } = new URL(request.url());
    if (protocol.startsWith('http') && !['localhost', '127.0.0.1'].includes(hostname)) outside.push(request.url());
    if (request.method() !== 'GET' && pathname.startsWith('/api/')) writes.push(`${request.method()} ${pathname}`);
  });
  await page.route(url => url.pathname === '/', async route => {
    const response = await route.fetch();
    await route.fulfill({ response, headers: {
      ...response.headers(), 'content-security-policy': header('Content-Security-Policy'), 'permissions-policy': header('Permissions-Policy'),
    } });
  });
  await page.route('**/api/operator/attention/brief', route => json(route, { counts: { questions: 1 }, items: [item], unread: 0 }));
  await page.route('**/api/operator/attention/detail', route => json(route, detail));
  await page.route('**/api/tasks/FIX-1/decision?**', route => json(route, {
    decision: { status: 'decided', chosenOptionId: route.request().postDataJSON().optionId } }));
  await page.route('**/api/workspaces/*/team-members/brief', route => json(route, TEAM));
  await page.route('**/team-members/brief/members/*', route => {
    const row = MEMBERS.find(candidate => route.request().url().endsWith(candidate.id))!;
    return json(route, { member: row, purpose: 'Keeps the look of the Studio in one style.', chat: row.chat, budget: { used: 40, allowance: 100 },
      results: TEAM.activity.filter(result => result.member === row.id) });
  });
  await page.route('**/api/projects/*/voice-conversation', route => json(route, 'setting' in options ? options.setting : ON));
  await page.route('**/api/projects/*/morning-round/voice-session', route => {
    sessions.push(route.request().postDataJSON());
    return json(route, { token: TOKEN, expiresAt: at(0.25), setup: SETUP, lookupModel: 'claude-sonnet-5-5' });
  });
  await page.route('**/orchestrator-chat/lookups', route => json(route, { turnId: 'L1', status: 'running' }));
  await page.route('**/orchestrator-chat/lookups/L1/events**', route => json(route, lookup));
  await page.routeWebSocket(/generativelanguage\.googleapis\.com/, ws => {
    outside.push(ws.url());
    socket = ws;
    closed = undefined;
    ws.onMessage(data => {
      const message = JSON.parse(String(data)) as Message;
      if (message.realtimeInput?.audio) {
        speech++;
        return;
      }
      sent.push(message);
      if (message.setup) ws.send(Buffer.from(JSON.stringify({ setupComplete: {} })));
    });
    ws.onClose(code => { closed = code; });
  });
  return {
    errors: boot.errors, outside, sessions, writes, sent, speech: () => speech, closed: () => closed,
    say: content => socket!.send(Buffer.from(JSON.stringify(content))),
    finishLookup: result => {
      lookup.status = 'completed';
      lookup.events = [{ type: 'turn.finished', seq: 9, lookup: result }];
    },
  };
}
