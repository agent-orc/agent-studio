import type { UsageCli, UsageCostProjection } from './models/usage-cockpit.model';
import { formatUsdCompact, NOT_AVAILABLE, type UsageChipState } from './usage-chip.util';
import { usageCliKey } from './usage-detail.util';

const STALE_SUBSCRIPTION_AGE_MS = 7 * 24 * 60 * 60 * 1000;

/** An account whose reading is older than seven days and whose known resets have all passed. */
export function expiredSubscription(cli: UsageCli, now: number): boolean {
  if (!(now - Date.parse(cli.fetchedAt ?? '') > STALE_SUBSCRIPTION_AGE_MS)) return false;
  const resets = cli.windows.map(window => Date.parse(window.resetAtUtc ?? '')).filter(Number.isFinite);
  return resets.length > 0 && resets.every(reset => reset < now);
}

/** Keeps the provider order and puts one provider's accounts together, in the order of their numbers. */
export function orderByAccount(clis: readonly UsageCli[]): UsageCli[] {
  const providers = [...new Set(clis.map(cli => cli.cliId.toLowerCase()))];
  return providers.flatMap(provider => clis.filter(cli => cli.cliId.toLowerCase() === provider)
    .sort((a, b) => usageCliKey(a) < usageCliKey(b) ? -1 : 1));
}

/** The plain amount. Missing prices are the note icon's job, not an asterisk's. */
export function costAmount(todayUsd: number | null, state: UsageChipState): string {
  return state === 'unknown' ? NOT_AVAILABLE : formatUsdCompact(todayUsd) ?? NOT_AVAILABLE;
}

const WORDS = ['No', 'One', 'Two', 'Three', 'Four', 'Five', 'Six', 'Seven', 'Eight', 'Nine', 'Ten'];

function counted(count: number, one: string, many: string): string {
  return `${WORDS[count] ?? count} ${count === 1 ? one : many}`;
}

/**
 * The one sentence behind the footer's note icon. It covers an incomplete or
 * old cost total and accounts that only have old quota readings; `null` means
 * there is nothing to say and the footer shows no icon.
 */
export function usageFooterNote(
  cost: UsageCostProjection | null,
  costState: UsageChipState,
  staleAccounts: number,
): string | null {
  const costs = cost ? costClause(cost, costState) : null;
  const quota = staleAccounts > 0
    ? counted(staleAccounts, 'account has only an old quota reading', 'accounts have only old quota readings')
    : null;
  if (costs && quota) return `${costs}, and ${quota.charAt(0).toLowerCase()}${quota.slice(1)}.`;
  const only = costs ?? quota;
  return only ? `${only}.` : null;
}

function costClause(cost: UsageCostProjection, state: UsageChipState): string | null {
  const missingPrices = cost.unpricedTodayRuns ?? 0;
  if (state === 'normal' && missingPrices === 0) return null;
  if (state === 'unknown') return "Today's costs are not available";
  if (state === 'stale') return "Today's costs are from an old reading";
  if (state === 'suspicious') return "Today's costs are not confirmed yet";
  const projects = cost.projects
    .filter(project => project.projectId !== null && project.coverage.status !== 'complete').length;
  if (projects > 0) return counted(projects, 'project has no current costs', 'projects have no current costs');
  if (missingPrices > 0) return counted(missingPrices, 'run of today has no price', 'runs of today have no price');
  return "Some of today's costs are missing";
}
