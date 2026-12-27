import { TaskState, type TaskExecutionLocation, type TaskInfo } from '../../../../models/task.model';

/** The card's own execution location, or one built from the runner of a remote run in progress. */
export function remoteRunLocation(job: TaskInfo): TaskExecutionLocation | null {
  if (job.executionLocation) return job.executionLocation;
  const runner = job.state === TaskState.Progress ? job.runner : null;
  if (!runner?.isRemote) return null;
  return {
    state: 'remote-running',
    executionKind: 'remote',
    runnerId: runner.runnerName || runner.runnerId,
    hostDisplayName: runner.hostname,
    startedAt: runner.acquiredAt,
    lastHeartbeat: runner.acquiredAt,
    lastActivityAt: runner.acquiredAt,
    connectionState: 'connected',
    leaseState: 'active',
    trustReason: 'The task server holds the fenced run lease.',
  };
}

/** Age of the last activity relative to `now` (epoch milliseconds). */
export function relativeActivityLabel(lastActivity: string | null | undefined, now: number): string {
  if (!lastActivity) return 'never';
  const diff = now - new Date(lastActivity).getTime();
  const mins = Math.floor(diff / 60000);
  if (mins < 1) return 'just now';
  if (mins < 60) return mins + 'm ago';
  const hrs = Math.floor(mins / 60);
  if (hrs < 24) return hrs + 'h ago';
  return Math.floor(hrs / 24) + 'd ago';
}
