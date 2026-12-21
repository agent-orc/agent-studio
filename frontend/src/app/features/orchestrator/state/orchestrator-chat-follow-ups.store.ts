import { Injectable, OnDestroy, effect, inject, signal, untracked } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { Subject } from 'rxjs';
import {
  editFollowUp,
  removeFollowUp,
  setFollowUpDelivery,
  type ChatFollowUpCapabilities,
  type ChatFollowUpEdit,
  type ChatFollowUpSteer,
  type ChatQueuedFollowUp,
} from 'coding-agent-chat/core';
import { TaskService } from '../../../services/task.service';
import type { OrchestratorChatFollowUp } from '../models/orchestrator.model';
import { OrchestratorChatActivityService } from './orchestrator-chat-activity.service';
import { OrchestratorChatTurnStreamStore } from './orchestrator-chat-turn-stream.store';

/** The send body of a queued message; the same body the turns route takes. */
export type FollowUpSendBody = Parameters<TaskService['sendOrchestratorChatByContext']>[1];

/**
 * Browser view of the server-side follow-up queue of each chat context
 * (CH-6, decision CH-D6 option A). The backend owns the queue and starts the
 * next turn itself when a turn ends; this store mirrors the list for
 * `<cac-chat [queuedFollowUps]>` and follows every turn the queue starts.
 * A message the backend has not accepted yet stays in the list as `waiting`,
 * and as `not-delivered` with its body when the queue route refused it, so
 * Send again can post it once more.
 */
@Injectable({ providedIn: 'root' })
export class OrchestratorChatFollowUpStore implements OnDestroy {
  private readonly tasks = inject(TaskService);
  private readonly turnStream = inject(OrchestratorChatTurnStreamStore);
  private readonly activity = inject(OrchestratorChatActivityService);

  private readonly _items = signal<ReadonlyMap<string, readonly ChatQueuedFollowUp[]>>(new Map());
  /** Bodies of messages the queue route has not accepted, by local id. */
  private readonly unsent = new Map<string, FollowUpSendBody>();
  /** Bodies of listed server messages, so Send again can post an undelivered one once more. */
  private readonly listed = new Map<string, FollowUpSendBody>();
  /** Contexts whose running turn takes steered messages, as the list route last said (TM-12). */
  private readonly _steerable = signal<ReadonlySet<string>>(new Set());

  /** Followed turns whose question the transcript has not shown yet. */
  private readonly unread = new Set<string>();
  private readonly _questionStored = new Subject<string>();
  /**
   * Emits the context key once a turn the queue or Send now started reports
   * its first event. The backend stores the turn's question before that, so
   * the host reads the transcript again to show it.
   */
  readonly questionStored = this._questionStored.asObservable();
  private readonly watchUnread = effect(() => {
    for (const turns of this.turnStream.turns().values()) {
      for (const turn of turns) {
        if (turn.lastSeq > 0 && this.unread.delete(turn.turnId)) {
          untracked(() => this._questionStored.next(turn.contextKey));
        }
      }
    }
  });

  // A turn end is when the backend sends the queue: read which turn it started.
  private readonly ended = this.turnStream.ended.subscribe(turn => this.load(turn.contextKey));
  // A steered message was read, queued again or not delivered: show its new state.
  private readonly deliveries = this.turnStream.followUpUpdated.subscribe(contextKey => this.load(contextKey));

  ngOnDestroy(): void {
    this.ended.unsubscribe();
    this.deliveries.unsubscribe();
    this.watchUnread.destroy();
  }

  itemsFor(contextKey: string | null): readonly ChatQueuedFollowUp[] {
    return contextKey ? (this._items().get(contextKey) ?? []) : [];
  }

  /** True when the context's running turn takes a message into the turn (Enter steers). */
  canSteer(contextKey: string | null): boolean {
    return !!contextKey && (this._steerable().has(contextKey) || this.turnStream.running(contextKey)?.canSteer === true);
  }

  /** TM-12: Enter steers the running turn when its CLI session can; Tab always queues; Stop interrupts. */
  capabilities(contextKey: string | null, sending: boolean): ChatFollowUpCapabilities {
    return {
      steer: this.canSteer(contextKey),
      queue: true,
      interrupt: sending && this.turnStream.running(contextKey) !== null,
    };
  }

  /** Read the stored queue and follow the context's running turn, if any. */
  load(contextKey: string): void {
    this.tasks.listOrchestratorChatFollowUps(contextKey).subscribe({
      next: list => {
        const local = this.itemsFor(contextKey).filter(item => this.unsent.has(item.id));
        for (const item of list.items) this.listed.set(item.id, item.request as FollowUpSendBody);
        this.set(contextKey, [...list.items.map(toQueued), ...local]);
        const steerable = !!list.steer && !!list.runningTurnId;
        if (steerable !== this._steerable().has(contextKey)) {
          this._steerable.update(current => {
            const next = new Set(current);
            if (steerable) next.add(contextKey);
            else next.delete(contextKey);
            return next;
          });
        }
        if (list.runningTurnId) this.follow(contextKey, list.runningTurnId);
      },
      // Keep what is shown; the next turn end or panel poll reads again.
      error: () => undefined,
    });
  }

  /** `followUpQueued`: post the message to the context's queue. */
  queue(contextKey: string, item: ChatQueuedFollowUp, body: FollowUpSendBody): void {
    this.unsent.set(item.id, body);
    const waiting: ChatQueuedFollowUp = { ...item, text: body.text, delivery: 'waiting' };
    this.set(contextKey, [...this.itemsFor(contextKey).filter(current => current.id !== item.id), waiting]);
    this.post(contextKey, item.id);
  }

  /**
   * `followUpSteer` (Enter while a turn runs, TM-12): the running turn's CLI
   * session takes the message into the turn. When it cannot, the backend
   * queues the message instead, and the item says so.
   */
  steer(contextKey: string, item: ChatFollowUpSteer, body: FollowUpSendBody): void {
    this.unsent.set(item.id, body);
    const waiting: ChatQueuedFollowUp = { id: item.id, text: body.text, delivery: 'waiting' };
    this.set(contextKey, [...this.itemsFor(contextKey).filter(current => current.id !== item.id), waiting]);
    this.post(contextKey, item.id, true);
  }

  /**
   * `followUpRetry`: post a message the queue route refused once more, or one
   * the running turn's session could not deliver.
   */
  retry(contextKey: string | null, id: string): void {
    if (!contextKey) return;
    const undelivered = this.listed.get(id);
    if (!this.unsent.has(id) && undelivered) {
      this.unsent.set(id, undelivered);
      this.set(contextKey, setFollowUpDelivery(this.itemsFor(contextKey), id, 'waiting'));
      this.tasks.removeOrchestratorChatFollowUp(contextKey, id).subscribe({
        next: () => this.post(contextKey, id),
        error: () => {
          this.unsent.delete(id);
          this.load(contextKey);
        },
      });
      return;
    }
    if (!this.unsent.has(id)) return;
    this.set(contextKey, setFollowUpDelivery(this.itemsFor(contextKey), id, 'waiting'));
    this.post(contextKey, id);
  }

  /** `followUpEdited`: new text, same position. */
  edit(contextKey: string | null, edit: ChatFollowUpEdit): void {
    if (!contextKey) return;
    this.set(contextKey, editFollowUp(this.itemsFor(contextKey), edit));
    const body = this.unsent.get(edit.id);
    if (body) {
      this.unsent.set(edit.id, { ...body, text: edit.text });
      return;
    }
    this.tasks.editOrchestratorChatFollowUp(contextKey, edit.id, edit.text)
      .subscribe({ error: () => this.load(contextKey) });
  }

  /** `followUpRemoved`: drop the message before it is sent. */
  remove(contextKey: string | null, id: string): void {
    if (!contextKey) return;
    this.set(contextKey, removeFollowUp(this.itemsFor(contextKey), id));
    if (this.unsent.delete(id)) return;
    this.tasks.removeOrchestratorChatFollowUp(contextKey, id)
      .subscribe({ error: () => this.load(contextKey) });
  }

  /**
   * `followUpSendNow`: the backend stops the running turn and starts one
   * turn with its partial answer, its finished steps, every queued message
   * and this one, so the whole stored queue leaves the list.
   */
  sendNow(contextKey: string | null, id: string): void {
    if (!contextKey) return;
    if (this.unsent.has(id)) {
      this.retry(contextKey, id);
      return;
    }
    const before = this.itemsFor(contextKey);
    this.set(contextKey, setFollowUpDelivery(before, id, 'waiting'));
    this.tasks.sendOrchestratorChatFollowUpNow(contextKey, id).subscribe({
      next: accepted => {
        this.set(contextKey, this.itemsFor(contextKey).filter(item => this.unsent.has(item.id)));
        this.follow(contextKey, accepted.turnId);
        // A steering session took the message into the running turn: show its state.
        if (accepted.stoppedTurnId === null && accepted.status === 'running') this.load(contextKey);
      },
      error: () => this.load(contextKey),
    });
  }

  private post(contextKey: string, id: string, steer = false): void {
    const body = this.unsent.get(id);
    if (!body) return;
    const request = steer
      ? this.tasks.steerOrchestratorChatFollowUp(contextKey, body)
      : this.tasks.queueOrchestratorChatFollowUp(contextKey, body);
    request.subscribe({
      next: queued => {
        this.unsent.delete(id);
        if (queued.startedTurnId) {
          // No turn ran any more: the backend sent the whole queue at once.
          this.set(contextKey, this.itemsFor(contextKey).filter(item => this.unsent.has(item.id)));
          this.follow(contextKey, queued.startedTurnId);
          return;
        }
        this.listed.set(queued.item.id, body);
        this.set(contextKey, this.itemsFor(contextKey).map(item => item.id === id ? toQueued(queued.item) : item));
      },
      error: (error: unknown) => {
        if (!this.unsent.has(id)) return;
        this.set(contextKey, setFollowUpDelivery(this.itemsFor(contextKey), id, 'not-delivered', refusalReason(error)));
      },
    });
  }

  /** Track a turn this browser did not start itself, once. */
  private follow(contextKey: string, turnId: string): void {
    if (this.turnStream.turnsFor(contextKey).some(turn => turn.turnId === turnId)) return;
    this.unread.add(turnId);
    this.activity.start(contextKey);
    this.turnStream.begin(contextKey, turnId);
  }

  private set(contextKey: string, items: readonly ChatQueuedFollowUp[]): void {
    this._items.update(current => {
      const next = new Map(current);
      if (items.length) next.set(contextKey, items);
      else next.delete(contextKey);
      return next;
    });
  }
}

function toQueued(item: OrchestratorChatFollowUp): ChatQueuedFollowUp {
  return {
    id: item.id, text: item.request.text, queuedAt: item.queuedAt, delivery: item.delivery ?? 'queued',
    ...(item.deliveryReason ? { reason: item.deliveryReason } : {}),
  };
}

function refusalReason(error: unknown): string {
  if (error instanceof HttpErrorResponse) {
    const body = error.error as { error?: unknown } | null;
    if (body && typeof body.error === 'string' && body.error.trim()) return body.error;
    if (error.status === 0) return 'Studio could not be reached.';
  }
  return 'The message could not be queued.';
}
