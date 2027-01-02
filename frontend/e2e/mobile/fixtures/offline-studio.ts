/**
 * A Studio of its own for the offline specs (AGT-5399): the built app from the
 * prebuilt stack and a small backend, on one origin with a real service worker.
 * `page.route` does not see what a service worker fetches, so the network is
 * switched off, held and slowed down here. `slow` follows the "Fast 3G" preset of
 * Chrome: 562.5 ms until the answer starts, 1.44 Mbit/s shared by all answers.
 */
import http, { type IncomingMessage, type ServerResponse } from 'node:http';
import type { AddressInfo } from 'node:net';
import { gzipSync } from 'node:zlib';
import { PROJECTS, briefOf } from '../../../src/app/features/mobile/testing/project-fixtures';
import { CODING_SERVER, NO_BACKUP, serversOf } from '../../../src/app/features/mobile/testing/server-fixtures';
import { BRIEF, NOTES_DOCUMENT, NOTES_ID, PROJECT, SERVERS_ID, serversDocument } from './reading-fixtures';

const FAST_3G = { latencyMs: 562.5, bytesPerMs: 1_440_000 / 8 / 1000 };
const ago = (hours: number) => new Date(Date.now() - hours * 3_600_000).toISOString();

export interface Person { readonly id: string; readonly name: string }
export const ANNA: Person = { id: 'u-anna', name: 'Anna' };
export const BEN: Person = { id: 'u-ben', name: 'Ben' };

export function question(index: number, title: string) {
  return {
    occurrenceId: `decision-card.opened|PROJ-1|ALPHA-${index}`, subjectKind: 'card', subjectKey: `ALPHA-${index}`, cardKey: `ALPHA-${index}`,
    group: 'questions', title, shortText: 'Websites and coding work share two servers. One cluster decides where a program runs.',
    waitingSince: ago(50 - index), project: 'PROJ-1', projectName: 'Agent Studio', choices: 2, recommended: 'Yes, with three nodes', heldCards: 0,
  };
}

export const CLUSTER = 'Should both servers form one cluster?';
const QUESTIONS = [
  CLUSTER, 'Which restore path should we use?', 'How long do we keep the logs?', 'Who may start a release?',
  'Do we move the backups?', 'Which day is the cleanup?', 'Should the tests run at night?', 'Do we need a second region?',
].map((title, index) => question(index + 1, title));

const NOW = {
  at: ago(0), timeZone: 'UTC', health: { state: 'good', problems: [] as { level: string; text: string; target: string }[] },
  counts: { running: 1, waiting: 4, inReview: 2, finishedToday: 7 },
  days: [3, 8, 5, 9, 2, 0, 7].map((finished, index) => ({ date: ago((6 - index) * 24).slice(0, 10), finished })),
  running: [{
    key: 'ALPHA-20', title: 'The backup runs every night', project: 'Agent Studio', step: 'coding', minutes: 12,
    steps: [{ step: 'coding', startedAt: ago(0.2), endedAt: null }],
  }],
  version: { name: 'Version 2.4', switchedAt: ago(5), healthy: true }, subscriptions: [], unavailable: [],
};

const GOAL = { project: PROJECT.id, projectName: PROJECT.name, kind: 'goal', state: 'running', steps: 4, stepsDone: 2, next: 'The next test' };
const TEAM_WORKSPACES = [{ id: 'ws-main', isDefault: true, projects: [] }, { id: 'ws-other', isDefault: false, projects: [] }];
const TEAM = {
  team: { state: 'working', since: ago(90), permission: 'ending', permissionEndsAt: ago(-8), canRenew: true, members: 4, workingMembers: 4 },
  goals: [{ ...GOAL, key: 'G1', title: 'The websites run on the new server' }, { ...GOAL, key: 'G2', title: 'A new version every day' }],
  members: ['Iris', 'Noah', 'Otto', 'Quinn'].map((name, index) => ({
    id: `prs_${name.toLowerCase()}`, name, role: 'Engineer', department: 'reliability', state: 'working',
    lastRun: { at: ago(index + 2), text: 'All servers answer.' },
  })),
  activity: [{ at: ago(2), member: 'prs_iris', text: 'All servers answer.' }, { at: ago(3), member: 'prs_noah', text: 'The restore test took 48 minutes.' }],
};

function replaced(text: string, part: string, by: string): string {
  if (!text.includes(part)) throw new Error(`The service worker of Angular no longer contains "${part}".`);
  return text.replace(part, by);
}

export class OfflineStudio {
  /** Connections break without an answer. */
  offline = false;
  slow = false;
  /** Answers of these paths wait until `release`. */
  hold: RegExp | null = null;
  questions = [...QUESTIONS];
  now = NOW;
  team = TEAM;
  documents = BRIEF;
  /** Answers that reached the server. */
  readonly sent: { path: string; body: unknown; csrf: string | undefined }[] = [];
  /** Compressed bytes of every program file and data answer since `resetTraffic`. */
  traffic = { files: 0, data: 0, requests: 0 };
  /** Another build of the app: the same files under a new manifest. */
  newVersion = false;
  origin = '';

  private readonly sessions = new Map<string, Person>();
  private readonly waiting: (() => void)[] = [];
  private readonly files = new Map<string, Promise<{ status: number; type: string; body: Buffer; zipped: Buffer }>>();
  private lineFreeAt = 0;
  private readonly server = http.createServer((request, response) => void this.answer(request, response).catch(() => response.destroy()));

  constructor(private readonly app: string) {}

  async start(): Promise<void> {
    await new Promise<void>(resolve => { this.server.listen(0, '127.0.0.1', resolve); });
    this.origin = `http://127.0.0.1:${(this.server.address() as AddressInfo).port}`;
  }

  async stop(): Promise<void> {
    this.release();
    this.server.closeAllConnections();
    await new Promise(resolve => { this.server.close(resolve); });
  }

  /** Signs a person in; returns the cookies of the session. */
  signIn(person: Person): { name: string; value: string; url: string }[] {
    const token = `${person.id}-${this.sessions.size}`;
    this.sessions.set(token, person);
    return [{ name: 'session', value: token, url: this.origin }, { name: 'agentstudio-csrf', value: `csrf-${token}`, url: this.origin }];
  }

  endSessions(): void {
    this.sessions.clear();
  }

  release(): void {
    this.hold = null;
    this.waiting.splice(0).forEach(go => go());
  }

  resetTraffic(): void {
    this.traffic = { files: 0, data: 0, requests: 0 };
  }

  private async answer(request: IncomingMessage, response: ServerResponse): Promise<void> {
    const path = request.url ?? '/';
    if (this.offline) { request.socket.destroy(); return; }
    if (this.hold?.test(path)) await new Promise<void>(resolve => { this.waiting.push(resolve); });
    if (path.startsWith('/hubs/')) { response.writeHead(404).end(); return; }
    if (path.startsWith('/api/')) {
      const chunks: Buffer[] = [];
      for await (const chunk of request) chunks.push(chunk as Buffer);
      const { status, body, cookies } = this.api(request, path, chunks.length ? JSON.parse(Buffer.concat(chunks).toString()) : null);
      if (this.offline) { request.socket.destroy(); return; }
      const zipped = gzipSync(JSON.stringify(body));
      this.traffic.data += zipped.length;
      await this.send(response, status, 'application/json', zipped, cookies);
      return;
    }
    const file = await this.file(path);
    this.traffic.files += file.zipped.length;
    await this.send(response, file.status, file.type, file.zipped);
  }

  private async send(response: ServerResponse, status: number, type: string, body: Buffer, cookies: string[] = []): Promise<void> {
    this.traffic.requests++;
    if (this.slow) {
      const start = Math.max(Date.now() + FAST_3G.latencyMs, this.lineFreeAt);
      this.lineFreeAt = start + body.length / FAST_3G.bytesPerMs;
      await new Promise(resolve => { setTimeout(resolve, this.lineFreeAt - Date.now()); });
    }
    response.writeHead(status, {
      'Content-Type': type, 'Content-Encoding': 'gzip', 'Content-Length': body.length, 'Cache-Control': 'no-cache', 'Set-Cookie': cookies,
    }).end(body);
  }

  private file(path: string) {
    const [name] = path.split('?');
    let file = this.files.get(name);
    if (!file) {
      file = fetch(this.app + name, { headers: { accept: 'text/html,*/*' } }).then(async answer => {
        let body = Buffer.from(await answer.arrayBuffer());
        // On localhost the worker answers nothing until it has stored the whole app; at a real address it stores in idle time.
        // Here that time starts after half a second instead of 5 to 30 seconds.
        if (name === '/ngsw-worker.js') body = Buffer.from(replaced(replaced(body.toString(),
          'isLocalhost(this.scope.registration.scope)', 'false'), 'var IDLE_DELAY = 5e3', 'var IDLE_DELAY = 500'));
        return { status: answer.status, type: answer.headers.get('content-type') ?? 'text/plain', body, zipped: gzipSync(body) };
      });
      this.files.set(name, file);
    }
    if (name !== '/ngsw.json' || !this.newVersion) return file;
    return file.then(manifest => {
      const body = Buffer.from(JSON.stringify({ ...JSON.parse(manifest.body.toString()), appData: { version: 'next' } }));
      return { ...manifest, body, zipped: gzipSync(body) };
    });
  }

  private api(request: IncomingMessage, url: string, body: unknown): { status: number; body: unknown; cookies?: string[] } {
    const path = url.split('?')[0];
    const person = this.sessions.get(/(?:^|; )session=([^;]+)/.exec(request.headers.cookie ?? '')?.[1] ?? '');
    const status = (who: Person | undefined) => ({
      profile: 'networked', bootstrapRequired: false, authenticated: !!who,
      user: who ? { id: who.id, username: who.name.toLowerCase(), displayName: who.name, role: 'owner', projects: [], disabled: false,
        mustChangePassword: false, hasFactor: true } : null,
    });
    const ok = (value: unknown, cookies?: string[]) => ({ status: 200, body: value, cookies });
    if (path === '/api/auth/status') return ok(status(person));
    if (path === '/api/auth/login') {
      const who = (body as { username: string }).username === 'ben' ? BEN : ANNA;
      return ok(status(who), this.signIn(who).map(cookie => `${cookie.name}=${cookie.value}; Path=/; SameSite=Strict`));
    }
    if (!person) return { status: 401, body: { error: 'unauthorized' } };
    if (path === '/api/auth/logout') {
      this.sessions.clear();
      return ok(null, ['session=; Path=/; Max-Age=0', 'agentstudio-csrf=; Path=/; Max-Age=0']);
    }
    // Ben has questions of his own.
    if (path === '/api/operator/attention/brief') return ok({ counts: {}, items: person === ANNA ? this.questions : [question(90, 'A question for Ben')], unread: 0 });
    if (path === '/api/operator/attention/detail') return ok(this.detail((body as { occurrenceId: string }).occurrenceId));
    if (/^\/api\/tasks\/ALPHA-\d+\/decision$/.test(path)) {
      if (request.method === 'GET') return ok({ status: 'decided' }); // the app follows the delivery of a sent answer
      this.sent.push({ path, body, csrf: request.headers['x-csrf-token'] as string | undefined });
      const key = path.split('/')[3];
      this.questions = this.questions.filter(item => item.subjectKey !== key);
      return ok({ decision: { status: 'decided', chosenOptionId: (body as { optionId: string }).optionId }, targetState: '9' });
    }
    if (path === '/api/operator/now') return ok(this.now);
    if (path === '/api/operator/projects/brief') return ok(briefOf(PROJECTS));
    if (path === '/api/operator/servers/brief') return ok(serversOf([NO_BACKUP, CODING_SERVER]));
    if (path === '/api/v1/workspaces') return ok(TEAM_WORKSPACES);
    if (path === '/api/workspaces/ws-main/team-members/brief') return ok(this.team);
    if (path === '/api/workspaces/ws-other/team-members/brief') return ok({ ...this.team, goals: [], members: [], activity: [] });
    if (path === '/api/workbenches') return ok(person === ANNA ? this.documents : { count: 0, projects: [] });
    const documents = `/api/projects/${encodeURIComponent(PROJECT.name)}/workbenches/`;
    if (path === documents + SERVERS_ID) return ok(serversDocument([]));
    if (path === documents + NOTES_ID) return ok(NOTES_DOCUMENT);
    if (path === '/api/magazine/owner-notifications') return ok({ notices: [] });
    if (path === '/api/environment') return ok({ isDev: false, devTools: {} });
    return ok([]);
  }

  private detail(occurrenceId: string): unknown {
    const item = this.questions.find(candidate => candidate.occurrenceId === occurrenceId)!;
    const known = <T>(value: T) => ({ state: 'known', value });
    const source = { label: 'Source', href: '/api/operator/attention' };
    return {
      ...item, project: 'PROJ-1', revision: 'r1', owner: { label: 'Card', href: `/api/tasks/${item.subjectKey}?project=PROJ-1` }, question: item.title,
      requester: known('Release team'), whyNow: 'The decision is open.', whatWaits: known([]), noAnswerOutcome: known('The work stays where it is.'),
      noAnswerAt: { state: 'unavailable' }, safeChoice: { state: 'unavailable' }, evidence: [], recordedChoice: { state: 'unavailable' },
      cardRevision: 'card-r1', requiredDecider: 'owner', dueState: 'unscheduled', decisionId: null,
      options: [{ id: 'three', label: 'Yes, with three nodes', consequences: 'The websites move after a passed test.' },
        { id: 'no', label: 'No, keep them apart', consequences: 'Nothing changes.' }],
      recommendation: known({ optionId: 'three', reason: known('One failed server does not stop the websites.'), provenance: source }),
      permittedActions: [{ id: 'decide', owner: source, requiresReason: false }],
    };
  }
}
