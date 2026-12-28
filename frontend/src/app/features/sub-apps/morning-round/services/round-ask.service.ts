import { DestroyRef, Injectable, inject, signal } from '@angular/core';
import { firstValueFrom, type Observable } from 'rxjs';
import { JobsHubClient } from '../../../../services/jobs-hub-client.service';
import { TaskService } from '../../../../services/task.service';
import { serverErrorMessage } from '../../../../utils/server-error-message';
import { clearVisibleInterval, setVisibleInterval, type VisibleIntervalHandle } from '../../../../utils/visible-interval';
import { OrchestratorChatActivityService, OrchestratorChatTurnStreamStore, type FollowUpSendBody, type LiveChatTurn } from '../../../orchestrator';
import { isOpen, storedAnswer, type AskedMember, type RoundAsk } from '../models/round-ask';

const POLL_MS = 1_000;
/** While the live connection brings the events, the read only fills gaps. */
const CONNECTED_EVERY = 5;

/**
 * The questions the person types in the round. Each one is a message in the project chat, so the chat
 * keeps question and answer; this service only follows them while the round is open. One question per
 * page is open at a time. The stores of the chat hold the running turn, so the chat goes on with it
 * when the person opens it there.
 */
@Injectable()
export class RoundAskService {
  private readonly tasks = inject(TaskService);
  private readonly stream = inject(OrchestratorChatTurnStreamStore);
  private readonly activity = inject(OrchestratorChatActivityService);
  private readonly hub = inject(JobsHubClient);
  private readonly rows = signal<readonly RoundAsk[]>([]);
  private readonly drafts = signal<ReadonlyMap<string, string>>(new Map());
  /** Reads of the queue that found the question neither waiting behind a turn nor answered. */
  private readonly quiet = new Map<number, number>();
  private readonly checking = new Set<number>();
  private timer: VisibleIntervalHandle | null = null;
  private ticks = 0;
  private lastId = 0;

  constructor() {
    const ended = this.stream.ended.subscribe(turn => {
      const ask = this.rows().find(row => row.state === 'running' && row.turnId === turn.turnId);
      if (ask) void this.settle(ask, turn);
    });
    inject(DestroyRef).onDestroy(() => {
      ended.unsubscribe();
      clearVisibleInterval(this.timer);
    });
  }

  /** The questions of one page in one project chat, oldest first. */
  of(chat: string, page: string): readonly RoundAsk[] {
    return this.rows().filter(ask => ask.chat === chat && ask.member.page === page);
  }

  /** Whether another question of this visit was asked after this one; then its handover is outdated. */
  isLast(ask: RoundAsk): boolean {
    return this.rows().filter(row => row.chat === ask.chat && row.state !== 'unsent').at(-1)?.id === ask.id;
  }

  draft(chat: string, page: string): string {
    return this.drafts().get(`${chat} ${page}`) ?? '';
  }

  write(chat: string, page: string, text: string): void {
    this.drafts.update(drafts => new Map(drafts).set(`${chat} ${page}`, text));
  }

  /** The running turn of a question with its steps and text. */
  live(ask: RoundAsk): LiveChatTurn | null {
    return ask.turn ?? this.stream.turnsFor(ask.chat).find(turn => turn.turnId === ask.turnId) ?? null;
  }

  /** Send a question to the chat, or into its queue while another answer runs there. */
  async ask(chat: string, member: AskedMember, body: FollowUpSendBody): Promise<void> {
    if (!body.text || this.of(chat, member.page).some(isOpen)) return;
    const id = ++this.lastId;
    this.rows.update(rows => [...rows, {
      id, chat, member, body, state: 'sending', queued: null, stuck: false, turnId: null, turn: null, reply: null, unread: false, error: null,
    }]);
    try {
      const { runningTurnId } = await firstValueFrom(this.tasks.listOrchestratorChatFollowUps(chat));
      if (runningTurnId) {
        const { item } = await firstValueFrom(this.tasks.queueOrchestratorChatFollowUp(chat, body));
        this.patch(id, { state: 'waiting', queued: { id: item.id, at: item.queuedAt } });
        this.watch();
      } else {
        const { turnId } = await firstValueFrom(this.tasks.sendOrchestratorChatByContext(chat, body));
        this.follow(id, turnId);
      }
    } catch (error) {
      this.patch(id, { state: 'unsent', error: serverErrorMessage(error, 'The chat did not take the question.') });
    }
  }

  /** Ask a question once more that was refused or got no answer. */
  again(ask: RoundAsk): void {
    if (this.of(ask.chat, ask.member.page).some(isOpen)) return;
    if (ask.state === 'unsent') this.drop(ask.id);
    void this.ask(ask.chat, ask.member, ask.body);
  }

  stop(ask: RoundAsk): void {
    this.stream.stop(ask.chat);
  }

  /** Take a waiting question out of the queue; its text returns to the input. A handover returns to its button. */
  async takeBack(ask: RoundAsk): Promise<void> {
    if (!ask.queued || !await this.change(ask, this.tasks.removeOrchestratorChatFollowUp(ask.chat, ask.queued.id))) return;
    this.drop(ask.id);
    if (!ask.body.handover && !this.draft(ask.chat, ask.member.page).trim()) this.write(ask.chat, ask.member.page, ask.body.text);
  }

  /** The turn before the question failed, so the person sends it. */
  async sendNow(ask: RoundAsk): Promise<void> {
    if (!ask.queued) return;
    const accepted = await this.change(ask, this.tasks.sendOrchestratorChatFollowUpNow(ask.chat, ask.queued.id));
    if (accepted) this.follow(ask.id, accepted.answer.turnId);
  }

  /** Read the stored answer again after the chat could not be read. */
  async readAgain(ask: RoundAsk): Promise<void> {
    if (ask.turn) await this.settle(ask, ask.turn);
  }

  /** A change of a waiting question; null when the chat refused it. A question that left the queue meanwhile is found by the next read. */
  private async change<T>(ask: RoundAsk, request: Observable<T>): Promise<{ readonly answer: T } | null> {
    try {
      return { answer: await firstValueFrom(request) };
    } catch (error) {
      this.patch(ask.id, { error: (error as { status?: number }).status === 404 ? null : serverErrorMessage(error, 'The chat did not take the change.') });
      return null;
    }
  }

  private follow(id: number, turnId: string): void {
    const ask = this.rows().find(row => row.id === id);
    if (!ask) return;
    this.patch(id, { state: 'running', turnId, stuck: false, error: null });
    this.activity.start(ask.chat);
    this.stream.begin(ask.chat, turnId);
    this.watch();
  }

  /** The turn ended: the stored answer has the final text and the mark. */
  private async settle(ask: RoundAsk, turn: LiveChatTurn): Promise<void> {
    const state = turn.status === 'completed' ? 'answered' : turn.status === 'stopped' ? 'stopped' : 'failed';
    this.patch(ask.id, { turn, unread: false });
    let reply = null;
    let unread = false;
    if (turn.replyTurnId) {
      try {
        const { turns } = await firstValueFrom(this.tasks.getOrchestratorChatByContext(ask.chat));
        reply = turns.find(stored => stored.id === turn.replyTurnId) ?? null;
      } catch {
        unread = true;
      }
    }
    this.patch(ask.id, { state, reply, unread, error: state === 'failed' ? reply?.errorMessage ?? turn.error : null });
  }

  /** Where a waiting question is: still in the queue, being answered, or answered already. */
  private async locate(ask: RoundAsk): Promise<void> {
    if (!ask.queued || this.checking.has(ask.id)) return;
    this.checking.add(ask.id);
    try {
      const { items, runningTurnId } = await firstValueFrom(this.tasks.listOrchestratorChatFollowUps(ask.chat));
      const item = items.find(row => row.id === ask.queued!.id);
      if (item) {
        // Between two turns no turn runs for a moment, so one such read says nothing yet.
        this.patch(ask.id, { stuck: item.delivery === 'not-delivered' || (!runningTurnId && this.isQuiet(ask.id)) });
        if (runningTurnId) this.quiet.delete(ask.id);
        return;
      }
      const { turns } = await firstValueFrom(this.tasks.getOrchestratorChatByContext(ask.chat));
      const reply = storedAnswer(turns, ask.body.text, ask.queued.at);
      if (reply) {
        this.patch(ask.id, { state: reply.errorMessage ? 'failed' : 'answered', reply, stuck: false, error: reply.errorMessage ?? null });
      } else if (runningTurnId) {
        this.follow(ask.id, runningTurnId);
      } else if (this.isQuiet(ask.id)) {
        this.patch(ask.id, { state: 'failed', error: 'The question is no longer in the queue of the chat.' });
      }
    } catch {
      // The next read tries again.
    } finally {
      this.checking.delete(ask.id);
    }
  }

  private isQuiet(id: number): boolean {
    const reads = (this.quiet.get(id) ?? 0) + 1;
    this.quiet.set(id, reads);
    return reads > 1;
  }

  private watch(): void {
    this.timer ??= setVisibleInterval(() => this.tick(), POLL_MS);
  }

  private tick(): void {
    const open = this.rows().filter(isOpen);
    if (open.length === 0) {
      clearVisibleInterval(this.timer);
      this.timer = null;
      return;
    }
    if (open.some(ask => ask.state === 'running') && (!this.hub.connected() || ++this.ticks % CONNECTED_EVERY === 0)) this.stream.replayRunning();
    for (const ask of open) if (ask.state === 'waiting') void this.locate(ask);
  }

  private patch(id: number, change: Partial<RoundAsk>): void {
    this.rows.update(rows => rows.map(row => row.id === id ? { ...row, ...change } : row));
  }

  private drop(id: number): void {
    this.rows.update(rows => rows.filter(row => row.id !== id));
  }
}
