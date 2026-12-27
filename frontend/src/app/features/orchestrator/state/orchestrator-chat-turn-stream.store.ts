import { Injectable, OnDestroy, inject, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { Subject } from 'rxjs';
import { TaskService } from '../../../services/task.service';
import { JobsHubClient } from '../../../services/jobs-hub-client.service';
import type {
  OrchestratorChatSteeringMessage,
  OrchestratorChatTurnEventPage,
  OrchestratorChatTurnStatus,
  OrchestratorChatTurnStreamEvent,
} from '../models/orchestrator.model';
import { OrchestratorChatActivityService } from './orchestrator-chat-activity.service';

/** One step row of a streamed turn, keyed by the CLI item id. */
export interface LiveChatTurnStep {
  stepId: string;
  label: string;
  kind: string;
  status: 'running' | 'done' | 'failed';
  startedAt: string;
  finishedAt: string | null;
  seq: number;
}

/**
 * Browser view of one streamed chat turn (CH-1 events, CH-3 rendering).
 * The backend's in-memory event log stays authoritative; this state is
 * rebuilt from it by sequence number.
 */
export interface LiveChatTurn {
  contextKey: string;
  turnId: string;
  status: OrchestratorChatTurnStatus;
  /** Highest `seq` applied. Events at or below it are duplicates. */
  lastSeq: number;
  /** Browser time of the 202, so live rows never sort above the user's message. */
  acceptedAt: string;
  steps: readonly LiveChatTurnStep[];
  steeringMessages?: readonly OrchestratorChatSteeringMessage[];
  /** Completed agent messages, joined the way the backend joins a partial answer. */
  messages: readonly string[];
  /** Text of `text.delta` events since the last completed message. */
  draft: string;
  textAt: string | null;
  replyTurnId: string | null;
  error: string | null;
  endedAt: string | null;
  stopRequested: boolean;
  /** True once the turn reports a CLI session that takes steered messages (TM-12). */
  canSteer?: boolean;
}

/** Finished turns kept per context so their collapsed step row stays visible. */
const FINISHED_TURNS_PER_CONTEXT = 20;

/** Message shown when the backend no longer knows a turn, for example after a restart. */
export const UNKNOWN_TURN_ERROR = 'The backend no longer knows this turn, for example after a restart.';

/**
 * Tracks the streamed chat turns this browser started. The hub delivers
 * `orchestratorChatTurnEvent` in seq order; a gap in seq, a reconnect, the
 * 202 itself and the side sheet's slow poll all read the replay route after
 * the last applied seq, so a dropped connection recovers without duplicate
 * rows.
 */
@Injectable({ providedIn: 'root' })
export class OrchestratorChatTurnStreamStore implements OnDestroy {
  private readonly tasks = inject(TaskService);
  private readonly hub = inject(JobsHubClient);
  private readonly activity = inject(OrchestratorChatActivityService);

  private readonly _turns = signal<ReadonlyMap<string, readonly LiveChatTurn[]>>(new Map());
  /** Live turns by context key, oldest first. */
  readonly turns = this._turns.asReadonly();

  private readonly _ended = new Subject<LiveChatTurn>();
  /** Emits once per turn when it reaches `completed`, `stopped` or `failed`. */
  readonly ended = this._ended.asObservable();

  private readonly _followUpUpdated = new Subject<string>();
  /** Emits the context key when a follow-up handed to its running turn changed state (TM-12). */
  readonly followUpUpdated = this._followUpUpdated.asObservable();

  private readonly _opinionUpdated = new Subject<string>();
  /** Emits the context key when one of its second-opinion exchanges changed (AGT-5103). */
  readonly opinionUpdated = this._opinionUpdated.asObservable();

  private readonly replaying = new Map<string, boolean>();
  private readonly detachEvents = this.hub.onOrchestratorChatTurnEvent<OrchestratorChatTurnStreamEvent>(
    event => this.apply(event, false));
  private readonly detachReconnect = this.hub.onReconnected(() => this.replayRunning());

  ngOnDestroy(): void {
    this.detachEvents();
    this.detachReconnect();
  }

  turnsFor(contextKey: string | null): readonly LiveChatTurn[] {
    return contextKey ? (this._turns().get(contextKey) ?? []) : [];
  }

  running(contextKey: string | null): LiveChatTurn | null {
    return this.turnsFor(contextKey).find(turn => turn.status === 'running') ?? null;
  }

  /** Track a turn the turns route accepted, then read what it emitted before the hub caught up. */
  begin(contextKey: string, turnId: string): void {
    const turn: LiveChatTurn = {
      contextKey, turnId, status: 'running', lastSeq: 0, acceptedAt: new Date().toISOString(),
      steps: [], messages: [], draft: '', textAt: null, replyTurnId: null, error: null,
      endedAt: null, stopRequested: false,
    };
    this._turns.update(current => {
      const next = new Map(current);
      const kept = (current.get(contextKey) ?? []).filter(item => item.turnId !== turnId);
      next.set(contextKey, [...kept, turn].slice(-FINISHED_TURNS_PER_CONTEXT));
      return next;
    });
    this.replay(contextKey, turnId);
  }

  /** Ask the backend to stop the running turn of a context. The terminal event ends it. */
  stop(contextKey: string | null): void {
    const turn = this.running(contextKey);
    if (!contextKey || !turn || turn.stopRequested) return;
    this.update(contextKey, turn.turnId, current => ({ ...current, stopRequested: true }));
    this.tasks.stopOrchestratorChatTurn(contextKey, turn.turnId).subscribe({
      next: () => this.replay(contextKey, turn.turnId),
      error: (error: unknown) => {
        if (isUnknownTurn(error)) {
          this.endUnknown(contextKey, turn.turnId);
          return;
        }
        // Keep the turn running so the operator can ask again.
        this.update(contextKey, turn.turnId, current => ({ ...current, stopRequested: false }));
      },
    });
  }

  /** Replay every running turn; used after a reconnect and by the side sheet's slow poll. */
  replayRunning(): void {
    for (const turns of this._turns().values()) {
      for (const turn of turns) {
        if (turn.status === 'running') this.replay(turn.contextKey, turn.turnId);
      }
    }
  }

  private replay(contextKey: string, turnId: string): void {
    const key = `${contextKey}\n${turnId}`;
    if (this.replaying.has(key)) {
      this.replaying.set(key, true);
      return;
    }
    const turn = this.find(contextKey, turnId);
    if (!turn || turn.status !== 'running') return;
    this.replaying.set(key, false);
    this.tasks.getOrchestratorChatTurnEvents(contextKey, turnId, turn.lastSeq).subscribe({
      next: (page: OrchestratorChatTurnEventPage) => {
        for (const event of [...page.events].sort((left, right) => left.seq - right.seq)) {
          this.apply(event, true);
        }
        this.finishReplay(key, contextKey, turnId);
      },
      error: (error: unknown) => {
        if (isUnknownTurn(error)) this.endUnknown(contextKey, turnId);
        this.finishReplay(key, contextKey, turnId);
      },
    });
  }

  private finishReplay(key: string, contextKey: string, turnId: string): void {
    const again = this.replaying.get(key) === true;
    this.replaying.delete(key);
    if (again) this.replay(contextKey, turnId);
  }

  private apply(event: OrchestratorChatTurnStreamEvent, fromReplay: boolean): void {
    if (event.type === 'opinion.updated') {
      this._opinionUpdated.next(event.contextKey);
      return;
    }
    const turn = this.find(event.contextKey, event.turnId);
    if (!turn || turn.status !== 'running' || event.seq <= turn.lastSeq) return;
    if (event.seq > turn.lastSeq + 1) {
      // A hub event overtook ones this browser missed: read them in order.
      if (!fromReplay) this.replay(event.contextKey, event.turnId);
      else this.applyInOrder(turn, event);
      return;
    }
    this.applyInOrder(turn, event);
  }

  private applyInOrder(turn: LiveChatTurn, event: OrchestratorChatTurnStreamEvent): void {
    const next = reduceTurnEvent(turn, event);
    this.update(turn.contextKey, turn.turnId, () => next);
    if (event.type === 'follow-up.updated') this._followUpUpdated.next(turn.contextKey);
    if (next.status !== 'running') this.end(next);
  }

  private endUnknown(contextKey: string, turnId: string): void {
    const turn = this.find(contextKey, turnId);
    if (!turn || turn.status !== 'running') return;
    const next: LiveChatTurn = {
      ...turn,
      status: 'failed',
      error: UNKNOWN_TURN_ERROR,
      endedAt: new Date().toISOString(),
      steps: settleSteps(turn.steps, 'failed'),
    };
    this.update(contextKey, turnId, () => next);
    this.end(next);
  }

  private end(turn: LiveChatTurn): void {
    // Send now starts the next turn before the stopped one reports its end.
    if (!this.running(turn.contextKey)) this.activity.finish(turn.contextKey);
    this._ended.next(turn);
  }

  private find(contextKey: string, turnId: string): LiveChatTurn | null {
    return this._turns().get(contextKey)?.find(turn => turn.turnId === turnId) ?? null;
  }

  private update(contextKey: string, turnId: string, change: (turn: LiveChatTurn) => LiveChatTurn): void {
    this._turns.update(current => {
      const turns = current.get(contextKey);
      if (!turns?.some(turn => turn.turnId === turnId)) return current;
      const next = new Map(current);
      next.set(contextKey, turns.map(turn => turn.turnId === turnId ? change(turn) : turn));
      return next;
    });
  }
}

/** Apply one in-order event to a turn. Pure, so the mapping is unit-tested directly. */
export function reduceTurnEvent(turn: LiveChatTurn, event: OrchestratorChatTurnStreamEvent): LiveChatTurn {
  const base = { ...turn, lastSeq: event.seq };
  switch (event.type) {
    case 'step.started': {
      const stepId = event.stepId || `seq-${event.seq}`;
      if (turn.steps.some(step => step.stepId === stepId)) return base;
      return {
        ...base,
        steps: [...turn.steps, {
          stepId, label: event.label, kind: event.kind ?? 'other', status: 'running',
          startedAt: event.at, finishedAt: null, seq: event.seq,
        }],
      };
    }
    // A stored artifact version shows as a finished step row, for example "wrote pomodoro/v2".
    case 'artifact.version':
    case 'step.completed': {
      const stepId = event.stepId || `seq-${event.seq}`;
      const status = event.status === 'failed' ? 'failed' : 'done';
      const existing = turn.steps.find(step => step.stepId === stepId);
      // Codex can report an item only once, as completed.
      if (!existing) {
        return {
          ...base,
          steps: [...turn.steps, {
            stepId, label: event.label, kind: event.kind ?? 'other', status,
            startedAt: event.at, finishedAt: event.at, seq: event.seq,
          }],
        };
      }
      return {
        ...base,
        steps: turn.steps.map(step => step.stepId === stepId
          ? { ...step, label: event.label || step.label, status, finishedAt: event.at }
          : step),
      };
    }
    case 'turn.session':
      return { ...base, canSteer: event.status === 'steer' };
    case 'steering.message':
      return { ...base, steeringMessages: [...(turn.steeringMessages ?? []), {
        id: event.stepId ?? String(event.seq), at: event.at, text: event.text ?? '',
      }] };
    case 'text.delta':
      return { ...base, draft: turn.draft + (event.text ?? ''), textAt: turn.textAt ?? event.at };
    case 'text.completed':
      return event.text
        ? { ...base, messages: [...turn.messages, event.text], draft: '', textAt: turn.textAt ?? event.at }
        : base;
    case 'turn.finished':
    case 'turn.stopped':
    case 'turn.failed': {
      const status: OrchestratorChatTurnStatus = event.type === 'turn.finished'
        ? 'completed' : event.type === 'turn.stopped' ? 'stopped' : 'failed';
      return {
        ...base,
        status,
        replyTurnId: event.replyTurnId ?? null,
        error: event.error ?? null,
        endedAt: event.at,
        steps: settleSteps(turn.steps, status === 'failed' ? 'failed' : 'done'),
      };
    }
    default:
      return base;
  }
}

function settleSteps(steps: readonly LiveChatTurnStep[], status: 'done' | 'failed'): readonly LiveChatTurnStep[] {
  return steps.map(step => step.status === 'running' ? { ...step, status } : step);
}

function isUnknownTurn(error: unknown): boolean {
  return error instanceof HttpErrorResponse && error.status === 404;
}
