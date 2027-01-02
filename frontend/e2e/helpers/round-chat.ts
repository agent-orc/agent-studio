/** The project chat behind the questions of the morning round: a transcript, a queue and one turn at a time, moved on by the spec. */
import type { Page, Route } from '@playwright/test';
import type { OrchestratorChatTurn } from '../../src/app/features/orchestrator/models/orchestrator.model';
import { json } from './mobile-phone';
import { TEAM } from './morning-round';

interface Body { text: string; recipient?: { instanceId: string | null }; handover?: { turnId: string }; navigationContext?: Record<string, string> }
interface Turn { id: string; body: Body; status: string; events: Record<string, unknown>[] }

const CHAT = '/api/runner/project%3AFixture%20Project/orchestrator-chat';
const START = Date.parse('2026-12-28T08:10:00Z');

const memberOf = (instanceId: string) => {
  const { name, role } = TEAM[Number(instanceId.split('-')[1]) - 1];
  return { instanceId, handle: `@${name.toLowerCase()}`, name, role };
};

export class RoundChat {
  readonly key = 'project:Fixture Project';
  readonly transcript: Partial<OrchestratorChatTurn>[] = [];
  readonly queue: { id: string; queuedAt: string; request: Body }[] = [];
  /** Every body that reached the chat or its queue. */
  readonly bodies: Body[] = [];
  /** Members that cannot answer, with the reason of the preview. */
  readonly unavailable: Record<string, string> = {};
  refusal: string | null = null;
  private readonly turns: Turn[] = [];
  private count = 0;

  static async open(page: Page): Promise<RoundChat> {
    const chat = new RoundChat();
    await page.route(url => decodeURIComponent(url.pathname).startsWith(decodeURIComponent(CHAT)), route => chat.answer(route));
    return chat;
  }

  private get running(): Turn | null { return this.turns.find(turn => turn.status === 'running') ?? null; }
  private next(prefix: string): string { return `${prefix}-${++this.count}`; }
  private at(): string { return new Date(START + ++this.count * 1000).toISOString(); }

  /** A message of the chat itself, or of the round once it arrives. */
  begin(body: Body): string {
    const turn: Turn = { id: this.next('turn'), body, status: 'running', events: [] };
    this.turns.push(turn);
    this.transcript.push({ id: this.next('user'), ts: this.at(), role: 'user', text: body.text });
    return turn.id;
  }

  step(label: string, stepId = label, type = 'step.completed'): void { this.emit(this.running!, { type, stepId, label, status: 'completed', kind: 'command' }); }
  say(text: string): void { this.emit(this.running!, { type: 'text.completed', label: 'Text', text }); }

  /** The member's answer is stored; the first question of the queue starts. */
  finish(text: string, more: Partial<OrchestratorChatTurn> = {}, instanceId = this.answers(this.running!)): void {
    this.end('turn.finished', 'completed', { text, ...this.author(instanceId), ...more });
    this.sendQueue();
  }

  /** A failed turn leaves the queue as it is. */
  fail(message: string): void { this.end('turn.failed', 'failed', { text: '', errorMessage: message }, message); }

  /** The member a turn goes to; null for the Studio chat. */
  private answers({ body }: Turn): string | null { return body.recipient ? body.recipient.instanceId : 'TMI-1'; }

  private author(instanceId: string | null): Partial<OrchestratorChatTurn> {
    if (instanceId === null) return {};
    const { handle, name, role } = memberOf(instanceId);
    return { memberInstanceId: instanceId, memberHandle: handle, memberName: name, memberRole: role };
  }

  private emit(turn: Turn, event: Record<string, unknown>): void {
    turn.events.push({ contextKey: this.key, turnId: turn.id, seq: turn.events.length + 1, at: this.at(), ...event });
  }

  private end(type: string, status: string, reply: Partial<OrchestratorChatTurn>, error: string | null = null): void {
    const turn = this.running!;
    const stored = { id: this.next('reply'), ts: this.at(), role: 'orchestrator' as const, ...reply };
    this.transcript.push(stored);
    this.emit(turn, { type, label: status, status, replyTurnId: stored.id, error });
    turn.status = status;
  }

  private sendQueue(): void {
    const [first] = this.queue.splice(0, 1);
    if (first) this.begin(first.request);
  }

  private async answer(route: Route): Promise<void> {
    const request = route.request();
    const url = new URL(request.url());
    const [place, id, act] = decodeURIComponent(url.pathname).slice(decodeURIComponent(CHAT).length + 1).split('/');
    const post = request.method() === 'POST';
    const body = post ? request.postDataJSON() as Body : null;
    const refuse = (status: number, error: string) => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify({ error }) });
    switch (place) {
      case '': case undefined:
        return json(route, { project: 'Fixture Project', turns: this.transcript });
      case 'recipient': {
        const team = TEAM.map((_, index) => memberOf(`TMI-${index + 1}`));
        return json(route, {
          recipient: null, reason: 'multiple', candidates: team.filter(member => !this.unavailable[member.instanceId]),
          unavailable: team.filter(member => this.unavailable[member.instanceId]).map(member => ({ member, reason: this.unavailable[member.instanceId] })),
        });
      }
      case 'turns': {
        if (!id) {
          if (this.refusal) return refuse(409, this.refusal);
          this.bodies.push(body!);
          return route.fulfill({ status: 202, json: { contextKey: this.key, turnId: this.begin(body!), status: 'running' } });
        }
        const turn = this.turns.find(candidate => candidate.id === id);
        if (!turn) return refuse(404, 'Unknown chat turn.');
        if (act === 'stop') {
          const said = turn.events.filter(event => event.type === 'text.completed').map(event => event.text).join('\n\n');
          this.end('turn.stopped', 'stopped', { text: said, ...this.author(this.answers(turn)) });
          this.sendQueue();
          return json(route, { contextKey: this.key, turnId: id, status: 'stopped' });
        }
        const after = Number(url.searchParams.get('after') ?? 0);
        return json(route, { contextKey: this.key, turnId: id, status: turn.status, lastSeq: turn.events.length, droppedEvents: 0,
          events: turn.events.filter(event => (event.seq as number) > after) });
      }
      case 'follow-ups': {
        if (request.method() === 'GET') return json(route, { contextKey: this.key, items: this.queue, runningTurnId: this.running?.id ?? null });
        const index = this.queue.findIndex(item => item.id === id);
        if (id && index < 0) return refuse(404, 'This message was already sent.');
        if (request.method() === 'DELETE') {
          this.queue.splice(index, 1);
          return route.fulfill({ status: 204 });
        }
        if (act === 'send-now') {
          const [item] = this.queue.splice(index, 1);
          return route.fulfill({ status: 202, json: { contextKey: this.key, turnId: this.begin(item.request), status: 'running', stoppedTurnId: null } });
        }
        this.bodies.push(body!);
        const item = { id: this.next('queued'), queuedAt: this.at(), request: body! };
        this.queue.push(item);
        return json(route, { contextKey: this.key, item, startedTurnId: null });
      }
      default:
        return json(route, []);
    }
  }
}
