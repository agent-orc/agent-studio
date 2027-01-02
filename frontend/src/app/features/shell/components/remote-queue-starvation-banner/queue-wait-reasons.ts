import type { RemoteDispatchRejection } from '../../../../models/task.model';
import { hostCapabilityWait } from '../../../../models/ready-wait-reason';
import { executionHostRoute } from '../../../../models/remedy-action.model';
import { cliLabel } from '../../../../components/task-live-status/task-live-status.util';

/**
 * AGT-5684 - why the tasks of the queue banner wait, grouped by reason code.
 * The server decides the code; this module only turns it into a plain sentence,
 * says whether a person has to act, and names the one place to act.
 */
export interface QueueWaitItem {
  taskKey: string;
  taskId: string;
  projectName: string;
  title: string;
  enteredLaneAt: string;
  lastRejection?: RemoteDispatchRejection | null;
  blockReasonCode?: string | null;
  blockReason?: string | null;
}

/** A link target as a hash route without the leading `#`. */
interface QueueWaitLink {
  label: string;
  route: string;
}

export interface QueueWaitGroup {
  /** Known code or variant, the code and text for an unknown reason, or {@link NO_REASON}. */
  id: string;
  count: number;
  /** Why the tasks wait, without a full stop; null when only the server text or no reason exists. */
  cause: string | null;
  /** What ends the wait or what a person does; the server text for an unknown code. */
  next: string | null;
  needsPerson: boolean;
  /** Links to the cards, filled for at most {@link LINKED_TASK_LIMIT} tasks. */
  tasks: QueueWaitLink[];
  /** Where a person can solve the reason. Null when the wait ends by itself or the task links already lead there. */
  place: QueueWaitLink | null;
}

export const NO_REASON = 'no-reason';
const LINKED_TASK_LIMIT = 3;

/** Names shown in one sentence before the rest is counted. */
const NAME_LIMIT = 3;
const REMOTE_HOSTS_ROUTE = '/workspace/settings/environment';
/** The server stores this id when a refusal came without a runner. */
const UNKNOWN_RUNNER = 'unknown-runner';

interface ReasonText {
  needsPerson: boolean;
  cause: string;
  next: string;
  /** Only read when a person has to act. Default: the host that refused the task. */
  place?: 'host' | 'card';
  /** Name of the thing the task waits for, e.g. the model. */
  subject?: (item: QueueWaitItem) => string | null;
  /** The cause when at least one task names its subject; `several` for more than one name. */
  causeFor?: (subjects: string, several: boolean) => string;
}

const rejectedModel = (item: QueueWaitItem): string | null =>
  hostCapabilityWait(item.lastRejection?.capability ?? reasonText(item)).model;

const rejectedCapability = (item: QueueWaitItem): string | null =>
  rejectedModel(item) ?? hostCapabilityWait(item.lastRejection?.capability ?? reasonText(item)).key;

const quotaProvider = (item: QueueWaitItem): string | null => {
  const cli = item.lastRejection?.quotaCliType;
  return cli ? cliLabel(cli) : null;
};

const SKILL_REASON: Pick<ReasonText, 'needsPerson' | 'place'> = { needsPerson: true, place: 'card' };

/**
 * The codes `RemoteDispatchRejectionStore.Record` stores and
 * `RemoteQueueStarvationWatchdog` sets. A code without an entry shows the
 * reason text of the server.
 */
const REASONS: Readonly<Record<string, ReasonText>> = {
  // Waits that end by themselves
  'codex-sign-in-busy': { needsPerson: false,
    cause: 'all places for Codex sign-ins are in use', next: 'Work starts when a place opens.' },
  'claude-parallel-cap': { needsPerson: false,
    cause: 'all places for Claude runs are in use', next: 'Work starts when one is free.' },
  'quota-admission': { needsPerson: false,
    cause: 'the usage limit of the provider allows no new run', next: 'Work starts when the limit allows it.',
    subject: quotaProvider, causeFor: names => `the usage limit of ${names} allows no new run` },
  'quota-evidence-missing': { needsPerson: false,
    cause: 'the current usage of the provider is not known yet', next: 'Work starts when the host has read it.' },
  'project-concurrency-full': { needsPerson: false,
    cause: 'the project already runs as many tasks as it allows', next: 'Work starts when one of them ends.' },
  'parallel-conflict': { needsPerson: false,
    cause: 'other tasks in progress could change the same files', next: 'Work starts when they are done.' },
  'linked-integration-conflict:waiting': { needsPerson: false,
    cause: 'a merge conflict with other work is not solved yet', next: 'Work starts when it is solved.' },
  'completion-pending': { needsPerson: false,
    cause: 'the result of an earlier run is still being saved', next: 'Work starts when that is done.' },
  'earlier-run-still-leased': { needsPerson: false,
    cause: 'an earlier run still holds the task', next: 'Work starts when that run is closed.' },
  'lease-acquire-refused': { needsPerson: false,
    cause: 'the task is still reserved for other work', next: 'Work starts when the reservation ends.' },
  'dispatch-plan-refresh': { needsPerson: false,
    cause: 'the work plan changed at the last start', next: 'The next host that asks for work tries again.' },
  // The watchdog reports a gate that is still closed as a block, which has its own banner text.
  'build-profile-gate': { needsPerson: false,
    cause: 'the build profile was not validated at the last start', next: 'The next host that asks for work tries again.' },
  'runner-claim-hold:temporary': { needsPerson: false,
    cause: 'the hosts take no new work at the moment', next: 'Work starts when a host has room again.' },
  'host-capability-missing:verifying': { needsPerson: false,
    cause: 'a host is still checking its models', next: 'Work starts when the check is done.',
    subject: rejectedModel, causeFor: (names, several) => `a host is still checking the ${several ? 'models' : 'model'} ${names}` },
  'coding_preparation_held:retry': { needsPerson: false,
    cause: 'a host could not prepare the repository', next: 'The host tries again by itself.' },

  // Waits a person ends at the host
  'runner-claim-hold': { needsPerson: true,
    cause: 'the hosts take no new work at the moment', next: 'Check the hosts that have paused pickup.' },
  'codex-sign-in-required': { needsPerson: true,
    cause: 'a Codex sign-in is missing', next: 'Sign in to Codex on the host.' },
  'host-model-unavailable': { needsPerson: true,
    cause: 'no host offers the model', next: 'Repair the sign-in or the model access of the host.',
    subject: rejectedModel, causeFor: (names, several) => `no host offers the ${several ? 'models' : 'model'} ${names}` },
  'host-capability-missing': { needsPerson: true,
    cause: 'the host lacks something the task needs', next: 'Update or repair the host.',
    subject: rejectedCapability, causeFor: names => `the host has not confirmed ${names}` },
  'capability-mismatch': { needsPerson: true,
    cause: 'the host lacks something the task needs', next: 'Repair the host.',
    subject: rejectedCapability, causeFor: names => `the host is not ready for ${names}` },
  'provider-auth-latched': { needsPerson: true,
    cause: 'the sign-in check of a host is stuck', next: 'Restart the runner on the host.' },
  'model-unsupported': { needsPerson: true,
    cause: 'the host cannot run the chosen model', next: 'Update the host or choose another model on the card.' },
  'runner-version-outdated': { needsPerson: true,
    cause: 'the runner on the host is too old', next: 'Update the host.' },
  'host-disk-pressure': { needsPerson: true,
    cause: 'the disk of a host is almost full', next: 'Free space on the host.' },
  'project-preflight-failed': { needsPerson: true,
    cause: 'the host cannot use the repository of the project', next: 'Repair the repository access.' },

  // Waits a person ends at the card
  'linked-integration-conflict': { needsPerson: true, place: 'card',
    cause: 'a merge conflict needs attention', next: 'Check the conflict on the card.' },
  'linked-integration-conflict:review': { needsPerson: true, place: 'card',
    cause: 'the work is already merged', next: 'Open the card and review it.' },
  'coding_preparation_held': { needsPerson: true, place: 'card',
    cause: 'a host could not prepare the repository several times', next: 'Change the card to try again.' },
  'repository-url-missing': { needsPerson: true, place: 'card',
    cause: 'the project has no repository address', next: 'Add it in the project settings.' },
  'remote-execution-required': { needsPerson: true, place: 'card',
    cause: 'the project has no host that may run its tasks', next: 'Choose a host for the project.' },
  'dispatch-preparation-failed': { needsPerson: true, place: 'card',
    cause: 'the instructions for the agent could not be prepared', next: 'Open the card to see why.' },
  'dispatch-transition-failed': { needsPerson: true, place: 'card',
    cause: 'the start of the card was refused', next: 'Open the card to see why.' },
  'skill-context-overflow': { ...SKILL_REASON,
    cause: 'the chosen skills are too large for the model', next: 'Choose fewer skills on the card.' },
  'skill-pin-missing': { ...SKILL_REASON,
    cause: 'a chosen skill does not exist', next: 'Correct the skills on the card.' },
  'skill-conflict': { ...SKILL_REASON,
    cause: 'the chosen skills contradict each other', next: 'Correct the skills on the card.' },
  'skill-dependency-missing': { ...SKILL_REASON,
    cause: 'a chosen skill needs another skill that is missing', next: 'Correct the skills on the card.' },
};

/** Groups the tasks by reason; the largest group leads, and a tie favours the group that needs a person. */
export function groupQueueWaits(items: readonly QueueWaitItem[]): QueueWaitGroup[] {
  const byReason = new Map<string, QueueWaitItem[]>();
  for (const item of items) {
    const id = reasonId(item);
    const members = byReason.get(id);
    if (members) members.push(item);
    else byReason.set(id, [item]);
  }
  return [...byReason].map(([id, members]) => describe(id, members)).sort((left, right) =>
    right.count - left.count
    || Number(right.needsPerson) - Number(left.needsPerson)
    || left.id.localeCompare(right.id));
}

function describe(id: string, items: readonly QueueWaitItem[]): QueueWaitGroup {
  const tasks = items.length <= LINKED_TASK_LIMIT ? items.map(item => cardLink(item, item.taskKey)) : [];
  const group = { id, count: items.length, tasks };
  if (id === NO_REASON) return { ...group, cause: null, next: null, needsPerson: true, place: null };

  const text = Object.hasOwn(REASONS, id) ? REASONS[id] : null;
  if (!text) {
    return { ...group, cause: null, next: reasonText(items[0]), needsPerson: true, place: hostLink(items) ?? firstCard(items) };
  }
  const subjects = text.subject ? items.map(text.subject).filter((name): name is string => !!name) : [];
  return {
    ...group,
    cause: subjects.length > 0 && text.causeFor ? text.causeFor(joinNames(subjects), new Set(subjects).size > 1) : text.cause,
    next: text.next,
    needsPerson: text.needsPerson,
    place: !text.needsPerson ? null
      : text.place === 'card' ? firstCard(items)
        : hostLink(items) ?? firstCard(items),
  };
}

/** A block the watchdog names outranks the last refusal, as in the `causes=` log line of the server. */
function reasonId(item: QueueWaitItem): string {
  const code = item.blockReasonCode || item.lastRejection?.code;
  const reason = reasonText(item);
  if (!code && !reason) return NO_REASON;
  if (!code || !Object.hasOwn(REASONS, code)) return JSON.stringify([code || null, reason]);

  // These codes cover both automatic waits and manual fixes. Unrecognised wording keeps the warning.
  if (code === 'host-capability-missing' && hostCapabilityWait(reason).verifying) return `${code}:verifying`;
  if (code === 'coding_preparation_held' && /\bcan retry after\b/i.test(reason)) return `${code}:retry`;
  if (code === 'linked-integration-conflict') {
    if (/\bwas published at \S+ by gate\b/.test(reason)) return `${code}:review`;
    if (reason.includes('is owned by card') || reason.includes('is waiting for its fenced resolution')
        || reason.includes('has its own integration recovery round queued or running')) {
      return `${code}:waiting`;
    }
  }
  if (code === 'runner-claim-hold') {
    // RemoteQueueStarvationPolicy.DescribeHostHolds embeds each runner's hold code before "since".
    const holds = [...reason.matchAll(/(\S+) since \S+:/g)].map(match => match[1]);
    if (holds.includes('host-disk-pressure')) return 'host-disk-pressure';
    if (holds.length > 0 && holds.every(hold => TEMPORARY_HOLDS.has(hold))) return `${code}:temporary`;
  }
  return code;
}

function reasonText(item: QueueWaitItem): string {
  return (item.blockReason || item.lastRejection?.reason || item.blockReasonCode || item.lastRejection?.code || '').trim();
}

const TEMPORARY_HOLDS = new Set([
  'host-load-gate', 'memory-available', 'memory-pressure', 'worker-throttled', 'post-merge-reservation',
]);

/** The one host every refusal of the group names, or the host list for several; null when no refusal names a runner. */
function hostLink(items: readonly QueueWaitItem[]): QueueWaitLink | null {
  const hosts = new Map<string, string>();
  for (const { lastRejection } of items) {
    const id = lastRejection?.runnerId?.trim();
    if (id && id !== UNKNOWN_RUNNER) hosts.set(id, lastRejection?.runnerName || id);
  }
  if (hosts.size === 0) return null;
  if (hosts.size > 1) return { label: 'Open Remote hosts', route: REMOTE_HOSTS_ROUTE };
  const [[id, name]] = hosts;
  return { label: `Open host ${name}`, route: executionHostRoute(id) };
}

/** Up to {@link LINKED_TASK_LIMIT} tasks already link to their cards, so a second link would only repeat one. */
function firstCard(items: readonly QueueWaitItem[]): QueueWaitLink | null {
  return items.length > LINKED_TASK_LIMIT ? cardLink(items[0], `Open ${items[0].taskKey}`) : null;
}

function cardLink(item: QueueWaitItem, label: string): QueueWaitLink {
  return { label, route: `/tasks/${encodeURIComponent(item.taskKey)}` };
}

/** Distinct names as `a, b and c`; names past {@link NAME_LIMIT} are counted. */
function joinNames(values: readonly string[]): string {
  const names = [...new Set(values)];
  const shown = names.slice(0, NAME_LIMIT);
  const rest = names.length - shown.length;
  const parts = rest > 0 ? [...shown, `${rest} more`] : shown;
  return parts.length < 2 ? parts.join('') : `${parts.slice(0, -1).join(', ')} and ${parts[parts.length - 1]}`;
}
