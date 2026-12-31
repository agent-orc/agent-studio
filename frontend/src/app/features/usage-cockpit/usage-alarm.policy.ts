import { usageCliKey } from './usage-detail.util';
import type { UsageCli, UsageCockpitResponse, UsageCostProjection } from './models/usage-cockpit.model';
import { ageExceedsTtl, cliDisplayName, findWindow, formatUsdExact, formatUsedPct, percentSpoken, trustedBudgetPeriods, type UsageBudgetPeriod, windowSpokenName } from './usage-chip.util';

/**
 * Usage alarm transitions (HUC-S5, docs/header-usage-cockpit/index.html
 * "Chip states"). Pure policy: evaluate one cockpit snapshot, then fold it
 * into the latched alarm state.
 *
 * - Quota warns when a fresh, confirmed window is strictly above 80% used.
 *   80 is headroom, 80.1 warns, values above 100 are never clamped.
 * - An explicit provider limit is an alarm at any percentage and outranks
 *   every other state.
 * - Cost warns when the known daily or weekly USD total strictly exceeds the
 *   configured budget. No budget, no alarm. Budgets are read from the
 *   projection only; this module never invents a financial limit.
 * - Only a trusted sample clears an alarm. Stale, suspicious, partial or
 *   unreadable data keeps the last confirmed alarm; a limit is never cleared
 *   by an untrusted sample.
 * - Each alarm is announced once per source, window and reset cycle.
 *
 * Visibility only: nothing here changes routing, correctness floors or
 * model pins.
 */

/** Strict threshold: used percentages above this value warn. */
export const QUOTA_WARNING_ABOVE_PCT = 80;

export type UsageAlarmKind = 'limited' | 'quota' | 'budget';
export type UsageAlarmSeverity = 'critical' | 'warning';

export interface UsageAlarm {
  /** Source, kind and window identity: `cli:codex/quota/codex/weekly`. */
  key: string;
  /** `cli:<id>` or `cost`. */
  source: string;
  kind: UsageAlarmKind;
  severity: UsageAlarmSeverity;
  /** Quota window id, `daily` or `weekly` for budgets, `null` for a limit. */
  window: string | null;
  /**
   * End of the reset cycle in epoch ms: provider reset instant or the end of
   * the workspace-local day or week. `null` when unknown (limits).
   */
  cycleEndsAt: number | null;
  /** Reading order within a source: limit, then weekly or daily, then session or weekly budget. */
  order: number;
  /** Short wording for the expanded view, e.g. `Weekly 84.5% used`. */
  label: string;
  /** One complete sentence for the accessible name and the announcement. */
  sentence: string;
}

export interface UsageSourceObservation {
  source: string;
  /** Alarms confirmed by this sample. */
  alarms: UsageAlarm[];
  /** Kinds this sample may clear; quota and budget also require the key in clearKeys. */
  clears: UsageAlarmKind[];
  /** Quota windows or budget periods whose own reading is trusted. */
  clearKeys?: string[];
}

// ------------------------------------------------------------ evaluation

function epoch(iso: string | null | undefined): number | null {
  if (!iso) return null;
  const at = Date.parse(iso);
  return Number.isFinite(at) ? at : null;
}

/**
 * A quota sample is trusted when it is present, complete, confirmed and
 * within its refresh interval. Stale, suspicious and unavailable samples
 * neither raise nor clear a quota alarm.
 */
export function isTrustedQuotaSample(cli: UsageCli, now: number): boolean {
  if (!cli.fetchedAt || cli.availability?.status !== 'complete') return false;
  if (cli.suspicious || cli.probeFailedAt) return false;
  if (cli.windows.some(w => !!w.suspiciousReason)) return false;
  const fetched = epoch(cli.fetchedAt);
  return fetched != null && !ageExceedsTtl(cli.fetchedAt, cli.ttlSeconds, now);
}

export function observeCli(cli: UsageCli, now: number): UsageSourceObservation {
  const source = `cli:${cli.cliId}`;
  // Provider limits are shared. Each subscription owns its quota windows and reset cycles.
  const quotaSource = `cli:${usageCliKey(cli)}`;
  const name = cliDisplayName(cli.cliId);
  const alarms: UsageAlarm[] = [];
  const clears: UsageAlarmKind[] = [];
  const clearKeys: string[] = [];

  const trusted = isTrustedQuotaSample(cli, now);
  // `limited === null` means the limit source could not be read: no claim
  // either way. A limit clears only on a trusted sample that reports none.
  if (cli.limited === true) {
    const reason = cli.limitedReason?.trim();
    alarms.push({
      key: `${source}/limited`, source, kind: 'limited', severity: 'critical', window: null, cycleEndsAt: null, order: 0,
      label: reason ? `Limited: ${reason}` : 'Limited by the provider',
      sentence: `${name} is limited by the provider${reason ? `: ${reason.replace(/[.]$/, '')}` : ''}.`,
    });
  } else if (cli.limited === false && trusted) {
    clears.push('limited');
  }

  if (trusted) {
    clears.push('quota');
    for (const kind of ['weekly', 'session'] as const) {
      const w = findWindow(cli.windows, kind);
      if (w?.usedPct == null || !Number.isFinite(w.usedPct)) continue;
      const key = `${quotaSource}/quota/${w.id}`;
      clearKeys.push(key);
      if (w.usedPct <= QUOTA_WARNING_ABOVE_PCT) continue;
      const pct = formatUsedPct(w.usedPct)!;
      // A reset instant already in the past is not a usable cycle end; treating
      // it as one would re-announce the same alarm on every refresh.
      const reset = epoch(w.resetAtUtc);
      alarms.push({
        key, source, kind: 'quota', severity: 'warning', window: w.id,
        cycleEndsAt: reset != null && reset > now ? reset : null, order: kind === 'weekly' ? 1 : 2,
        label: `${w.label} ${pct} used`,
        sentence: `${name} ${windowSpokenName(w, kind)} quota ${percentSpoken(pct)} used, above ${QUOTA_WARNING_ABOVE_PCT} percent.`,
      });
    }
  }
  return { source, alarms, clears, clearKeys };
}

/**
 * Budget evaluation. A known total that strictly exceeds its budget warns,
 * including a partial total (it is a lower bound) and a stale total from the
 * current period (ledger totals only grow). Only complete, fresh coverage
 * clears a budget alarm, decided per period: a trusted daily total clears a
 * daily alarm even when the weekly total is missing, and vice versa.
 */
export function observeCost(cost: UsageCostProjection, now: number): UsageSourceObservation {
  const source = 'cost';
  const status = cost.coverage?.status;
  const alarms: UsageAlarm[] = [];
  if (status !== 'unavailable' && status !== 'suspicious') {
    const periods: [UsageBudgetPeriod, number | null, number | null | undefined, string | undefined, string | undefined][] = [
      ['daily', cost.todayUsd, cost.dailyBudgetUsd, cost.calendar?.dayStartUtc, cost.calendar?.dayEndUtc],
      ['weekly', cost.budgetWeekSpentUsd ?? cost.weekUsd, cost.weeklyBudgetUsd, cost.budgetWeekStartUtc ?? cost.calendar?.weekStartUtc, cost.budgetWeekEndUtc ?? cost.calendar?.weekEndUtc],
    ];
    for (const [period, amount, budget, startIso, endIso] of periods) {
      const start = epoch(startIso);
      const end = epoch(endIso);
      if (amount == null || budget == null || !Number.isFinite(amount) || !Number.isFinite(budget)) continue;
      if (start == null || end == null || now < start || now >= end) continue;
      if (amount <= budget) continue;
      const spent = formatUsdExact(amount)!;
      const limit = formatUsdExact(budget)!;
      const scope = period === 'daily' ? "Today's" : "This week's";
      alarms.push({
        key: `${source}/budget/${period}`, source, kind: 'budget', severity: 'warning', window: period, cycleEndsAt: end,
        order: period === 'daily' ? 1 : 2,
        label: `${period === 'daily' ? 'Daily' : 'Weekly'} budget ${limit} exceeded: ${spent}`,
        sentence: `${scope} cost ${spent} USD exceeds the ${period} budget of ${limit} USD.`,
      });
    }
  }
  const clearKeys = trustedBudgetPeriods(cost, now).map(period => `${source}/budget/${period}`);
  return { source, alarms, clears: clearKeys.length ? ['budget'] : [], clearKeys };
}

/** Every source in one snapshot. */
export function observeSnapshot(snapshot: UsageCockpitResponse, now: number): UsageSourceObservation[] {
  // A partial projection (an older or failing server) carries no CLI list; it observes nothing.
  return [
    ...(snapshot.clis ?? []).map(cli => observeCli(cli, now)),
    ...(snapshot.cost ? [observeCost(snapshot.cost, now)] : []),
  ];
}

// --------------------------------------------------------------- reducer

export interface UsageAlarmState {
  /** Workspace the latched alarms belong to; a switch starts over. */
  workspaceId: string | null;
  /** Latched alarms by key. */
  active: Readonly<Record<string, UsageAlarm>>;
  /**
   * Announced keys with the cycle end they were announced for. A key is not
   * announced again until a new cycle is confirmed after that end (or, for a
   * limit or an unknown cycle end, until a trusted recovery).
   */
  announced: Readonly<Record<string, number | null>>;
}

export const EMPTY_USAGE_ALARM_STATE: UsageAlarmState = { workspaceId: null, active: {}, announced: {} };

export interface UsageAlarmStep {
  state: UsageAlarmState;
  /** Polite announcements for this step, in source order. Empty on a quiet refresh. */
  announcements: string[];
}

/**
 * Fold one set of observations into the latched state.
 *
 * - Passing a reset time alone cannot clear an alarm. A trusted recovery or
 *   a confirmed reading in the next window resolves the old cycle.
 * - A trusted sample without the alarm clears it. A cleared limit announces
 *   its recovery once; quota and budget recoveries stay quiet.
 * - An untrusted sample keeps every latched alarm of its source.
 */
export function reduceUsageAlarms(
  previous: UsageAlarmState,
  workspaceId: string | null,
  observations: readonly UsageSourceObservation[],
  now: number,
): UsageAlarmStep {
  const base = previous.workspaceId === workspaceId ? previous : { ...EMPTY_USAGE_ALARM_STATE, workspaceId };
  const active: Record<string, UsageAlarm> = {};
  const announced: Record<string, number | null> = {};
  Object.assign(active, base.active);
  Object.assign(announced, base.announced);
  const announcements: string[] = [];

  for (const observation of observations) {
    const raised = new Set(observation.alarms.map(a => a.key));
    for (const [key, alarm] of Object.entries(active)) {
      if (alarm.source !== observation.source || raised.has(key) || !observation.clears.includes(alarm.kind)) continue;
      if (alarm.kind !== 'limited' && !observation.clearKeys?.includes(key)) continue;
      delete active[key];
      if (alarm.kind === 'limited') {
        announcements.push(`${cliDisplayName(alarm.source.replace(/^cli:/, ''))} is no longer limited.`);
      }
      if (alarm.kind === 'limited' || announced[key] == null
        || (alarm.cycleEndsAt != null && now >= alarm.cycleEndsAt)) delete announced[key];
    }
    for (const alarm of observation.alarms) {
      const priorCycleEnd = announced[alarm.key];
      const nextConfirmedCycle = priorCycleEnd != null && now >= priorCycleEnd
        && alarm.cycleEndsAt != null && alarm.cycleEndsAt !== priorCycleEnd;
      if (!(alarm.key in announced) || nextConfirmedCycle) {
        announcements.push(alarm.sentence);
        announced[alarm.key] = alarm.cycleEndsAt;
      }
      active[alarm.key] = alarm;
    }
  }
  return { state: { workspaceId, active, announced }, announcements };
}

// ------------------------------------------------------------- selectors

const byReadingOrder = (a: UsageAlarm, b: UsageAlarm) =>
  a.source.localeCompare(b.source) || a.order - b.order || a.key.localeCompare(b.key);

/** Latched alarms of one source in reading order: limit, weekly, session. */
export function alarmsForSource(state: UsageAlarmState, source: string): UsageAlarm[] {
  return Object.values(state.active)
    .filter(alarm => alarm.source === source)
    .sort(byReadingOrder);
}

/**
 * CLI alarms whose chip is not visible (phone, or secondary CLIs moved into
 * Details), by provider then reading order. The primary trigger shows them
 * as one nonnumeric mark.
 */
export function hiddenProviderAlarms(state: UsageAlarmState, visibleCliIds: readonly string[]): UsageAlarm[] {
  const visible = new Set(visibleCliIds.map(id => `cli:${id}`));
  return Object.values(state.active)
    .filter(alarm => alarm.source.startsWith('cli:') && !visible.has(alarm.source))
    .sort(byReadingOrder);
}
