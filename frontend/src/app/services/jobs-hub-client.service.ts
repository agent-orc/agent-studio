import { QuickChangeUpdates } from '../core/quick-change-updates';
import { Injectable, inject, signal } from '@angular/core';
import {
  HubConnection,
  HubConnectionBuilder,
  HttpTransportType,
  LogLevel,
} from '@microsoft/signalr';
import type { TaskInfo } from '../models/task.model';
import type { WorkbenchHubEvent } from '../models/project-docs.model';
import { AuthSessionState } from './auth.service';
import { BuildUpdateNoticeService } from './build-update-notice.service';

/**
 * Callbacks the {@link TaskService} registers for the fine-grained task
 * mutation pushes that {@link backend/Hubs/TaskHubBroadcaster.cs} fans out
 * over the versioned `/hubs/v1/studio` SignalR hub (OrchestratorApi serves it
 * from its `/hubs/jobs` hub; the connector forwards it to the Task Server).
 * Every handler is optional; only the ones supplied are wired onto the
 * connection.
 *
 * `reconnected` is the convergence hook — fired after the initial connect AND
 * after every auto-reconnect, so the caller can re-pull the full board to
 * catch anything emitted while the socket was down.
 */
export interface JobsHubHandlers {
  jobCreated?: (info: TaskInfo) => void;
  jobUpdated?: (info: TaskInfo) => void;
  jobMoved?: (e: { id: string; fromState: string; toState: string }) => void;
  jobDeleted?: (e: { id: string; watchPath: string }) => void;
  jobsReordered?: (e: { projectName: string; lane: string | null }) => void;
  jobsBulkChanged?: () => void;
  gitStateChanged?: (e: { projectName: string; gitStateAt: string }) => void;
  runnerStatusChanged?: () => void;
  cliStarted?: () => void;
  cliFinished?: () => void;
  reconnected?: () => void;
}

/** Answer of the hub's `SubscribeToStructure`: the scope as deltas name it and the server's revision. */
export interface StructureSubscription {
  scope: string;
  environment: string | null;
  revision: number;
}

export interface PlanUpdatedEvent {
  jobId: string;
  cliType: string;
  revision: number;
}

/**
 * Owns the single browser→backend SignalR connection for board-level task
 * mutation events. Push is the primary update path; the {@link TaskService}
 * heartbeat poll is the fallback that still converges if the socket is down.
 *
 * Resilience model:
 *  - `withAutomaticReconnect` retries a *dropped* connection on the documented
 *    back-off schedule. It does NOT cover an initial connect that fails (the
 *    backend was not up yet at app boot) or the case where the back-off
 *    schedule is exhausted, so a cold-retry timer restarts the connection
 *    every {@link COLD_RETRY_MS} until it sticks. The board never blocks on
 *    this — the poll keeps it live in the meantime.
 *  - Every connect/reconnect flips {@link connected} and invokes the
 *    `reconnected` convergence hook.
 */
@Injectable({ providedIn: 'root' })
export class JobsHubClient {
  private readonly auth = inject(AuthSessionState);
  private readonly buildUpdateNotice = inject(BuildUpdateNoticeService);
  private readonly changes = inject(QuickChangeUpdates);
  /** True while the shared hub is connected. */
  readonly connected = this.changes.connected;
  /** True between {@link start} and {@link stop}. On the phone only pages using live updates start the socket. */
  readonly started = signal(false);
  /** ISO timestamp of the latest connected/disconnected transition. */
  readonly connectionChangedAtUtc = signal<string | null>(null);
  /** Latest Dossier change on the same shared hub connection. */
  readonly workbenchEvent = signal<WorkbenchHubEvent | null>(null);
  readonly workbenchCatalogueRevision = signal(0);
  /** Monotonic refresh hint for the central Task Server Chat History view. */
  readonly orchestratorContextsRevision = signal(0);
  /** Latest native agent-plan update, delivered on the shared jobs hub. */
  readonly planUpdated = signal<PlanUpdatedEvent | null>(null);

  private connection: HubConnection | null = null;
  private readonly structureDeltaHandlers = new Set<(delta: unknown) => void>();
  private readonly chatTurnEventHandlers = new Set<(event: unknown) => void>();
  private readonly reconnectHandlers = new Set<() => void>();
  private handlers: JobsHubHandlers | null = null;
  private coldRetryHandle: ReturnType<typeof setTimeout> | null = null;
  private stopped = false;
  private hasConnected = false;

  // Matches the task spec's auto-reconnect schedule (0s, 2s, 5s, 10s, 30s).
  private static readonly RECONNECT_DELAYS_MS = [0, 2000, 5000, 10000, 30000];
  private static readonly COLD_RETRY_MS = 5000;

  /** Idempotent. Builds the connection, wires handlers, and starts connecting. */
  start(handlers: JobsHubHandlers): void {
    if (this.connection) return;
    if (typeof window === 'undefined') return; // SSR / non-browser: poll-only.

    this.handlers = handlers;
    this.stopped = false;

    const builder = new HubConnectionBuilder();
    // The one-box BFF forwards HTTP requests, including SignalR long polls.
    const transport = this.auth.status()?.standaloneTaskServer
      ? builder.withUrl('/hubs/v1/studio', HttpTransportType.LongPolling)
      : builder.withUrl('/hubs/v1/studio');
    const conn = transport
      .withAutomaticReconnect([...JobsHubClient.RECONNECT_DELAYS_MS])
      .configureLogging(LogLevel.Warning)
      .build();

    const refreshQuick = () => this.changes.refresh();
    conn.on('quickChangeUpdated', refreshQuick);
    conn.on('jobCreated', (card: TaskInfo) => { if (card?.quick) refreshQuick(); });
    conn.on('jobUpdated', (card: TaskInfo) => { if (card?.quick) refreshQuick(); });
    if (handlers.jobCreated) conn.on('jobCreated', handlers.jobCreated);
    if (handlers.jobUpdated) conn.on('jobUpdated', handlers.jobUpdated);
    conn.on('jobMoved', event => {
      refreshQuick();
      this.publishOrchestratorContextRefresh();
      handlers.jobMoved?.(event);
    });
    if (handlers.jobDeleted) conn.on('jobDeleted', handlers.jobDeleted);
    if (handlers.jobsReordered) conn.on('jobsReordered', handlers.jobsReordered);
    if (handlers.jobsBulkChanged) conn.on('jobsBulkChanged', handlers.jobsBulkChanged);
    if (handlers.gitStateChanged) conn.on('gitStateChanged', handlers.gitStateChanged);
    if (handlers.runnerStatusChanged) conn.on('runnerStatusChanged', handlers.runnerStatusChanged);
    if (handlers.cliStarted) conn.on('cliStarted', handlers.cliStarted);
    if (handlers.cliFinished) conn.on('cliFinished', handlers.cliFinished);
    const workbenchEvent = (event: WorkbenchHubEvent) => {
      this.workbenchEvent.set(event);
      this.workbenchCatalogueRevision.update(revision => revision + 1);
    };
    conn.on('workbenchCreated', workbenchEvent);
    conn.on('workbenchUpdated', workbenchEvent);
    conn.on('workbenchDecisionRecorded', workbenchEvent);
    conn.on('workbenchReviewRecorded', workbenchEvent);
    conn.on('workbenchStatusChanged', workbenchEvent);
    conn.on('orchestratorContextChanged', () => {
      this.publishOrchestratorContextRefresh();
    });
    conn.on('planUpdated', (jobId: string, cliType: string) => {
      this.planUpdated.update(previous => ({
        jobId,
        cliType,
        revision: (previous?.revision ?? 0) + 1,
      }));
    });

    // AGT-3954: every delta is delivered, in order; a signal would coalesce two in one turn.
    conn.on('structureDelta', (delta: unknown) => {
      for (const handler of this.structureDeltaHandlers) handler(delta);
    });
    // CH-1 streamed chat turns: every event is delivered in seq order, so a
    // listener set instead of a signal that would coalesce two events.
    conn.on('orchestratorChatTurnEvent', (event: unknown) => {
      for (const handler of this.chatTurnEventHandlers) handler(event);
    });

    conn.onreconnecting(() => this.setConnected(false));
    conn.onreconnected(() => {
      this.setConnected(true);
      this.buildUpdateNotice.checkAfterReconnect();
      this.publishWorkbenchReconnect();
      this.handlers?.reconnected?.();
      this.notifyReconnect();
    });
    // Final close (initial-connect failure or back-off exhausted): keep trying
    // cold so a long backend outage still self-heals once it returns.
    conn.onclose(() => {
      this.setConnected(false);
      this.scheduleColdRetry();
    });

    this.connection = conn;
    this.started.set(true);
    this.setConnected(false);
    this.connect();
  }

  /** Tears down the connection and cancels any pending cold-retry. */
  stop(): void {
    this.stopped = true;
    this.started.set(false);
    if (this.coldRetryHandle) {
      clearTimeout(this.coldRetryHandle);
      this.coldRetryHandle = null;
    }
    const conn = this.connection;
    this.connection = null;
    this.setConnected(false);
    if (conn) conn.stop().catch(() => undefined);
  }

  /** Registers a listener for `structureDelta` pushes; returns the function that removes it. */
  onStructureDelta<T>(handler: (delta: T) => void): () => void {
    const listener = handler as (delta: unknown) => void;
    this.structureDeltaHandlers.add(listener);
    return () => this.structureDeltaHandlers.delete(listener);
  }

  /** Registers a listener for streamed chat turn events (CH-1); returns the function that removes it. */
  onOrchestratorChatTurnEvent<T>(handler: (event: T) => void): () => void {
    const listener = handler as (event: unknown) => void;
    this.chatTurnEventHandlers.add(listener);
    return () => this.chatTurnEventHandlers.delete(listener);
  }

  /**
   * Registers a listener called after every connect and reconnect, so a
   * consumer can replay what it missed while the socket was down.
   */
  onReconnected(handler: () => void): () => void {
    this.reconnectHandlers.add(handler);
    return () => this.reconnectHandlers.delete(handler);
  }

  /**
   * Joins the hub group of one structure scope. Null while the socket is down
   * or the server refuses; the caller then keeps reading with its entity tag.
   * Group membership ends with the connection, so callers subscribe again
   * whenever {@link connected} turns true.
   */
  async subscribeStructure(scope: string, environment: string | null): Promise<StructureSubscription | null> {
    const conn = this.connection;
    if (!conn || !this.connected()) return null;
    try { return await conn.invoke<StructureSubscription>('SubscribeToStructure', scope, environment); }
    catch { return null; }
  }

  unsubscribeStructure(scope: string, environment: string | null): void {
    const conn = this.connection;
    if (!conn || !this.connected()) return;
    conn.invoke('UnsubscribeFromStructure', scope, environment).catch(() => undefined);
  }

  private connect(): void {
    const conn = this.connection;
    if (!conn || this.stopped) return;
    conn
      .start()
      .then(() => {
        this.setConnected(true);
        this.buildUpdateNotice.checkAfterReconnect();
        this.publishWorkbenchReconnect();
        // Initial convergence pull: the board may have changed between the
        // last poll and the socket coming up.
        this.handlers?.reconnected?.();
        this.notifyReconnect();
      })
      .catch(() => {
        // Backend not reachable yet. withAutomaticReconnect does not cover the
        // initial connect, so retry cold. Poll fallback covers the board.
        this.setConnected(false);
        this.scheduleColdRetry();
      });
  }

  private setConnected(connected: boolean): void {
    const changed = this.connected() !== connected;
    this.connected.set(connected);
    if (changed || this.connectionChangedAtUtc() === null) {
      this.connectionChangedAtUtc.set(new Date().toISOString());
    }
  }

  private publishWorkbenchReconnect(): void {
    // The first connection is part of startup. Later connections may have
    // missed Dossier changes while the socket was down.
    if (this.hasConnected) this.workbenchCatalogueRevision.update(revision => revision + 1);
    this.hasConnected = true;
    this.workbenchEvent.set({
      type: 'reconnected',
      projectName: null,
      workbenchId: null,
      workbench: null,
      previousStatus: null,
      occurredAtUtc: new Date().toISOString(),
    });
  }

  private notifyReconnect(): void {
    for (const handler of this.reconnectHandlers) handler();
  }

  private publishOrchestratorContextRefresh(): void {
    this.orchestratorContextsRevision.update(revision => revision + 1);
  }

  private scheduleColdRetry(): void {
    if (this.stopped || this.coldRetryHandle || !this.connection) return;
    this.coldRetryHandle = setTimeout(() => {
      this.coldRetryHandle = null;
      this.connect();
    }, JobsHubClient.COLD_RETRY_MS);
  }
}
