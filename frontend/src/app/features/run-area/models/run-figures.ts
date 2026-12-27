import type { GroupedJobs, TaskInfo } from '../../../models/task.model';
import { laneSince } from '../../../models/work-lanes';
import type { RunDeployRecord, RunExecutionSnapshot, RunInstallation, RunMatrix } from './run-sources';

/**
 * Figures of the Increment 3 Run pages (AGT-5023). Every figure is derived
 * from an existing API response; a value the source does not carry stays
 * null so the page can name the missing source instead of a number.
 */

/** Cards in Completed, newest first, by the time they entered the lane. */
export function recentlyCompleted(grouped: GroupedJobs, limit = 30): TaskInfo[] {
  return byLaneTime(grouped.completed ?? [], 'newest').slice(0, limit);
}

/** Cards in Ready, longest waiting first. */
export function readyOldestFirst(grouped: GroupedJobs): TaskInfo[] {
  return byLaneTime(grouped.ready ?? [], 'oldest');
}

/** Cards that entered Completed on the UTC day of `nowMs`. */
export function completedOnDay(grouped: GroupedJobs, nowMs: number): number {
  const day = new Date(nowMs).toISOString().slice(0, 10);
  return (grouped.completed ?? []).filter(task => {
    const at = laneSince(task);
    return Number.isFinite(at) && new Date(at).toISOString().slice(0, 10) === day;
  }).length;
}

/** Cards that entered Completed after `sinceIso`; null without a time. */
export function completedSince(tasks: readonly TaskInfo[], sinceIso: string | null): number | null {
  const since = sinceIso ? Date.parse(sinceIso) : NaN;
  if (!Number.isFinite(since)) return null;
  return tasks.filter(task => laneSince(task) > since).length;
}

function byLaneTime(tasks: readonly TaskInfo[], order: 'newest' | 'oldest'): TaskInfo[] {
  const time = (task: TaskInfo) => { const at = laneSince(task); return Number.isFinite(at) ? at : 0; };
  return tasks.slice().sort((a, b) => order === 'newest' ? time(b) - time(a) : time(a) - time(b));
}

const INFRASTRUCTURE_KINDS = {
  'Review infrastructure': [
    'review-infrastructure', 'gate-infrastructure', 'gate-capacity', 'review-subject-unmaterialisierbar', 'auto-review-stranded',
  ],
  'Integration': ['integration', 'integration-recovery-exhausted', 'worktree-blocked'],
  'Host environment': [
    'host-environment', 'infra-crash', 'runner-environment-broken', 'remote-claim-environment',
    'remote-environment-preparation', 'remote-repository-unavailable', 'environment-blocker', 'environmental',
    'cli-launch-failed', 'auth-refresh-failed', 'provider-rejected-request', 'quota-exhausted', 'watchdog-kill', 'remote-outcome-unknown',
  ],
} as const;

/** Prefer the specific escalation cause when the marker's category is broad. */
export function infrastructureKind(task: TaskInfo): string | null {
  const park = task.parkedBlocker;
  if (!park) return null;
  const kinds: readonly [string, readonly string[]][] = Object.entries(INFRASTRUCTURE_KINDS);
  for (const value of [park.causeDetail, park.blockerType]) {
    const category = value?.trim().toLowerCase().replace(/\s+/g, '-');
    const match = kinds.find(([, aliases]) => !!category && aliases.includes(category));
    if (match) return match[0];
  }
  return null;
}

/** Escalated cards with an infrastructure category, longest parked first. */
export function infrastructureEscalations(grouped: GroupedJobs): TaskInfo[] {
  return (grouped.escalated ?? []).filter(task => infrastructureKind(task) !== null)
    .sort((a, b) => parkedTime(a) - parkedTime(b));
}

function parkedTime(task: TaskInfo): number {
  const at = Date.parse(task.parkedBlocker?.parkedAt ?? '');
  return Number.isFinite(at) ? at : laneSince(task);
}

/** The installation the deploy matrix reports (the Studio's own project), or null. */
export function studioInstallation(matrix: RunMatrix | null): { project: string; installation: RunInstallation } | null {
  const row = matrix?.projects.find(candidate => candidate.installation);
  return row?.installation ? { project: row.projectId, installation: row.installation } : null;
}

export interface EnvironmentRow {
  readonly key: string;
  readonly project: string;
  readonly environment: string;
  readonly kind: string;
  readonly tenant: string | null;
  readonly version: string | null;
  readonly commit: string | null;
  readonly sinceUtc: string | null;
  readonly deploymentState: string | null;
  readonly health: 'healthy' | 'unhealthy' | 'unknown';
  readonly newerVersion: string | null;
  readonly cardsWaiting: number;
}

/** One row per project environment (and tenant) of the deploy matrix, in project then environment order. */
export function environmentRows(matrix: RunMatrix | null): EnvironmentRow[] {
  return (matrix?.projects ?? []).flatMap(row => [...row.statuses, ...row.tenantStatuses]
    .slice().sort((a, b) => a.environment.order - b.environment.order)
    .map((status): EnvironmentRow => ({
      key: `${row.projectId}/${status.environment.id}/${status.tenant ?? ''}`,
      project: row.projectId,
      environment: status.environment.name,
      kind: status.environment.kind,
      tenant: status.tenant ?? null,
      version: status.currentRelease?.version ?? null,
      commit: status.currentRelease?.commitSha ?? status.instance?.lastRun?.commitSha ?? null,
      sinceUtc: status.currentDeployment?.finishedAtUtc ?? status.instance?.liveSinceUtc ?? null,
      deploymentState: status.currentDeployment?.state ?? status.instance?.lastRun?.state ?? null,
      health: status.health,
      newerVersion: status.newerRelease?.version ?? null,
      cardsWaiting: status.cardsSinceLastDeploy.length,
    })));
}

/** Join a successful deploy report to the running installation by commit and switch time. */
export function liveDeploy(installation: RunInstallation | undefined, records: readonly RunDeployRecord[]): RunDeployRecord | null {
  const commit = installation?.commit?.toLowerCase();
  if (!commit) return null;
  const since = Date.parse(installation?.sinceUtc ?? '');
  return records.find(record => !record.project && record.outcome === 'succeeded' && record.toCommit.toLowerCase() === commit
    && (!Number.isFinite(since) || Date.parse(record.startedAtUtc) <= since)) ?? null;
}

/** Some reporters use a numbered human-facing ID. Other attempt IDs are opaque. */
export function deployNumber(record: RunDeployRecord | null): string | null {
  return /^(?:deploy[- ]+)?([1-9]\d*)$/i.exec(record?.id ?? '')?.[1] ?? null;
}

export interface InstallationEnvironment {
  readonly key: string;
  readonly name: string;
  readonly where: string;
  readonly version: string | null;
  readonly commit: string | null;
  readonly at: string | null;
  readonly state: string;
  readonly tone: 'success' | 'warning' | 'danger' | 'neutral';
}

export function installationEnvironments(installation: RunInstallation | undefined): InstallationEnvironment[] {
  if (!installation) return [];
  const rows: InstallationEnvironment[] = [];
  const api = installation.components.find(part => part.id === 'studio-api');
  if (api || installation.commit || installation.version) {
    rows.push({ key: 'production', name: 'Production', where: api?.machine ?? '',
      version: installation.version, commit: installation.commit, at: installation.sinceUtc,
      state: api?.health ?? 'Observed release', tone: api?.health === 'Responding' ? 'success' : 'neutral' });
  }
  for (const [role, label] of [['gate', 'Gate worker'], ['review', 'Review hosts']] as const) {
    const parts = installation.components.filter(part => part.id.startsWith(role + ':') || part.name.endsWith(' · ' + role));
    for (const part of parts) {
      const name = part.name.replace(' · ' + role, '');
      const where = name === part.machine ? name : name + ' · ' + part.machine;
      rows.push({ key: part.id, name: label, where,
        version: part.version, commit: part.commit, at: part.seenAtUtc ?? null,
        state: part.health, tone: part.health === 'Reporting' ? 'success' : part.health === 'Stale heartbeat' ? 'warning' : 'neutral' });
    }
  }
  if (installation.branch || installation.tip) {
    const verification = installation.verification;
    const state = verification?.state;
    rows.push({ key: 'develop', name: installation.branch || 'develop', where: 'Integration branch',
      version: null, commit: installation.tip ?? null, at: verification?.atUtc ?? null,
      state: state === 'green' ? 'Verified' : state === 'red' ? 'Verification failed' : 'Unverified',
      tone: state === 'green' ? 'success' : state === 'red' ? 'danger' : 'neutral' });
  }
  return rows;
}

/** Build start through the last reported successful coding-host installation. */
export function buildToHostSeconds(record: RunDeployRecord): number | null {
  if (record.outcome !== 'succeeded') return null;
  const steps = record.steps ?? [];
  const build = steps.find(step => step.name.toLowerCase() === 'build');
  const installs = steps.filter(step => step.outcome === 'succeeded' && step.endedAtUtc
    && (/^coding_install:/.test(step.name) || /^host installed$/i.test(step.name)));
  const last = installs.reduce<string | null>((latest, step) =>
    !latest || Date.parse(step.endedAtUtc!) > Date.parse(latest) ? step.endedAtUtc : latest, null);
  return span(build?.startedAtUtc ?? null, last);
}

export interface StepDuration {
  readonly name: string;
  readonly outcome: string | null;
  readonly startedAtUtc: string | null;
  readonly endedAtUtc: string | null;
  readonly seconds: number | null;
  /** Share of the longest step, 0 to 100, for the duration bar. */
  readonly share: number;
}

/** The record's steps with their measured durations; a step without both times has none. */
export function stepDurations(record: RunDeployRecord): StepDuration[] {
  const steps = (record.steps ?? []).map(step => ({ ...step, seconds: span(step.startedAtUtc, step.endedAtUtc) }));
  const longest = Math.max(0, ...steps.map(step => step.seconds ?? 0));
  return steps.map(step => ({
    name: step.name, outcome: step.outcome, startedAtUtc: step.startedAtUtc, endedAtUtc: step.endedAtUtc,
    seconds: step.seconds, share: step.seconds !== null && longest > 0 ? Math.max(2, Math.round(step.seconds / longest * 100)) : 0,
  }));
}

/** Seconds from the record's start to its end; null while it runs. */
export function recordSeconds(record: RunDeployRecord): number | null {
  return span(record.startedAtUtc, record.endedAtUtc);
}

function span(from: string | null, to: string | null): number | null {
  const start = from ? Date.parse(from) : NaN;
  const end = to ? Date.parse(to) : NaN;
  return Number.isFinite(start) && Number.isFinite(end) && end >= start ? Math.round((end - start) / 1000) : null;
}

interface ExecutorSlots {
  readonly executorId: string;
  readonly name: string;
  readonly role: string;
  readonly container: string | null;
  readonly occupied: number | null;
  readonly advertised: number | null;
  /** Cards the executor holds a lease for right now. */
  readonly cards: readonly string[];
}

export interface HostSlots {
  readonly hostId: string;
  readonly kind: string | null;
  readonly cpuPercent: number | null;
  readonly cores: number | null;
  readonly executors: readonly ExecutorSlots[];
  readonly occupied: number;
  readonly advertised: number;
}

/**
 * Hosts with their executors' slots from the newest frame of the execution
 * snapshot, and the cards each executor holds a lease for.
 */
export function hostSlots(snapshot: RunExecutionSnapshot | null): HostSlots[] {
  const frame = snapshot?.frames.at(-1);
  if (!frame) return [];
  const leases = new Map<string, string[]>();
  for (const binding of snapshot?.currentWorkloads?.bindings ?? []) {
    const cards = leases.get(binding.lease.executorId) ?? [];
    cards.push(binding.lease.cardReference || binding.lease.cardKey);
    leases.set(binding.lease.executorId, cards);
  }
  const hosts = new Map<string, { kind: string | null; executors: ExecutorSlots[] }>();
  for (const slot of frame.roleSlots) {
    const host = hosts.get(slot.location.hostId) ?? { kind: slot.location.kind, executors: [] };
    host.executors.push({
      executorId: slot.executorId, name: slot.name, role: slot.role, container: slot.location.containerName,
      occupied: slot.occupied?.slots ?? null, advertised: slot.advertised.slots, cards: leases.get(slot.executorId) ?? [],
    });
    hosts.set(slot.location.hostId, host);
  }
  for (const cpu of frame.hostCpu) {
    if (!hosts.has(cpu.location.hostId)) hosts.set(cpu.location.hostId, { kind: cpu.location.kind, executors: [] });
  }
  return [...hosts.entries()].map(([hostId, host]) => {
    const cpu = frame.hostCpu.find(entry => entry.location.hostId === hostId);
    return {
      hostId, kind: host.kind, cpuPercent: cpu?.wholeHostPercent ?? null, cores: cpu?.logicalCores ?? null,
      executors: host.executors.sort((a, b) => a.role.localeCompare(b.role) || a.name.localeCompare(b.name)),
      occupied: host.executors.reduce((total, executor) => total + (executor.occupied ?? 0), 0),
      advertised: host.executors.reduce((total, executor) => total + (executor.advertised ?? 0), 0),
    };
  }).sort((a, b) => a.hostId.localeCompare(b.hostId));
}

/** Median of the values that exist; null when none does. */
export function median(values: readonly (number | null | undefined)[]): number | null {
  const known = values.filter((value): value is number => typeof value === 'number' && Number.isFinite(value))
    .sort((a, b) => a - b);
  if (known.length === 0) return null;
  const middle = Math.floor(known.length / 2);
  return known.length % 2 ? known[middle] : Math.round((known[middle - 1] + known[middle]) / 2);
}

/** "47 s", "2.5 min", "14 min", "1 h 4 min"; an em dash for a missing value is the caller's choice. */
export function formatSeconds(seconds: number): string {
  if (seconds < 90) return `${seconds} s`;
  if (seconds < 600) return `${Math.round(seconds / 6) / 10} min`;
  const minutes = Math.round(seconds / 60);
  if (minutes < 60) return `${minutes} min`;
  const rest = minutes % 60;
  return rest ? `${Math.floor(minutes / 60)} h ${rest} min` : `${minutes / 60} h`;
}

/** "13 Dec, 10:52 UTC". */
export function formatUtc(iso: string | null | undefined): string {
  const at = iso ? new Date(iso) : null;
  if (!at || Number.isNaN(at.getTime())) return '';
  return at.toLocaleString('en-GB', { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', timeZone: 'UTC' }) + ' UTC';
}

/** The UTC time of day, for example `05:41 UTC`. */
export function formatUtcTime(iso: string): string {
  return `${new Date(iso).toISOString().slice(11, 16)} UTC`;
}

/** The first nine characters of a commit, as the prototype and Git views show it. */
export function shortSha(sha: string | null | undefined): string {
  return sha ? sha.slice(0, 9) : '';
}
