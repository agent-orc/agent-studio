import { Injectable, OnDestroy, effect, inject, signal, untracked } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { Subject } from 'rxjs';
import {
  editFollowUp,
  removeFollowUp,
  setFollowUpDelivery,
  type ChatFollowUpEdit,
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

  ngOnDestroy(): void {
    this.ended.unsubscribe();
    this.watchUnread.destroy();
  }

  itemsFor(contextKey: string | null): readonly ChatQueuedFollowUp[] {
    return contextKey ? (this._items().get(contextKey) ?? []) : [];
  }

  /** Read the stored queue and follow the context's running turn, if any. */
  load(contextKey: string): void {
    this.tasks.listOrchestratorChatFollowUps(contextKey).subscribe({
      next: list => {
        const local = this.itemsFor(contextKey).filter(item => this.unsent.has(item.id));
        this.set(contextKey, [...list.items.map(toQueued), ...local]);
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

  /** `followUpRetry`: post a message the queue route refused once more. */
  retry(contextKey: string | null, id: string): void {
    if (!contextKey || !this.unsent.has(id)) return;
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
        this.set(contextKey, this.itemsFor(contextKey).filter(item =>
          accepted.steered ? item.id !== id : this.unsent.has(item.id)));
        this.follow(contextKey, accepted.turnId);
        if (accepted.steered) {
          this.turnStream.replayRunning();
          this.load(contextKey);
        }
      },
      error: () => this.load(contextKey),
    });
  }

  private post(contextKey: string, id: string): void {
    const body = this.unsent.get(id);
    if (!body) return;
    this.tasks.queueOrchestratorChatFollowUp(contextKey, body).subscribe({
      next: queued => {
        this.unsent.delete(id);
        if (queued.startedTurnId) {
          // No turn ran any more: the backend sent the whole queue at once.
          this.set(contextKey, this.itemsFor(contextKey).filter(item => this.unsent.has(item.id)));
          this.follow(contextKey, queued.startedTurnId);
          return;
        }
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
  return { id: item.id, text: item.request.text, queuedAt: item.queuedAt, delivery: 'queued' };
}

function refusalReason(error: unknown): string {
  if (error instanceof HttpErrorResponse) {
    const body = error.error as { error?: unknown } | null;
    if (body && typeof body.error === 'string' && body.error.trim()) return body.error;
    if (error.status === 0) return 'Studio could not be reached.';
  }
  return 'The message could not be queued.';
}
