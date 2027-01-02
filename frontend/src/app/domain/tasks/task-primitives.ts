/**
 * Canonical task primitives shared by the task model and the run timeline
 * wire contracts (AGT-5001, frontend layering slice F04). This file imports
 * nothing from features or from models/task.model.ts; that file re-exports
 * these types for its existing consumers.
 */

export type TaskExecutionState =
  | 'local-running'
  | 'remote-running'
  | 'remote-disconnected'
  /**
   * No authority covers this remote run any more: its heartbeat is older than
   * the lease it was renewing, or no lease is held and no activity arrives.
   * Distinct from `remote-disconnected`, where the lease is still valid.
   */
  | 'remote-stale'
  | 'queued-remote'
  | 'recovering'
  | 'no-active-execution';

export interface RemoteDispatchRejection {
  code: string;
  runnerId: string;
  runnerName: string;
  reason: string;
  rejectedAtUtc: string;
  /** AGT-3840: capability key the runner lacked, e.g. `model-acceptance:codex:<model>`. */
  capability?: string | null;
  /** AGT-4692: provider a quota-admission wait waits for, e.g. `codex`. */
  quotaCliType?: string | null;
  /** AGT-4692: quota window that holds the card, e.g. `Weekly`. */
  quotaWindow?: string | null;
}

export interface TaskExecutionLocation {
  state: TaskExecutionState;
  executionKind: 'local' | 'remote' | 'none';
  runnerId?: string | null;
  clientId?: string | null;
  hostDisplayName?: string | null;
  configuredRunnerId?: string | null;
  startedAt?: string | null;
  lastHeartbeat?: string | null;
  lastActivityAt?: string | null;
  processId?: number | null;
  sessionId?: string | null;
  branch?: string | null;
  worktreePath?: string | null;
  /** Board cards omit `none`, the trust reason and the detail-only facts above. */
  connectionState?: string;
  leaseState?: string;
  trustReason?: string;
  historical?: boolean;
  /** Latest remote Runner refusal during the task's current Ready-lane stay. */
  lastRejection?: RemoteDispatchRejection | null;
  /** Last runner event the server can name, shown for a disconnected or stale remote run. */
  lastRunnerEvent?: string | null;
  /** Result files a live remote run has sent so far; absent while it sends none. */
  resultUpload?: { sent: number; total: number } | null;
}

export interface ContextUsageMetric {
  label: string;
  value: string;
}
