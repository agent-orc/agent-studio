import type { ClaudeRateLimitSnapshot, ClaudeSessionInfo } from '../../claude';
import type { TaskInfo } from '../../../models/task.model';
import {
  formatDate as fmtDate,
  formatDateTime as fmtDateTime,
  formatMultiplier as fmtMultiplier,
  formatRateWindow as fmtRateWindow,
  formatResetIn as fmtResetIn,
  formatTime as fmtTime,
  formatTokens as fmtTokens,
  stateLabel as fmtStateLabel,
} from '../../../services/format.util';

export function formatTokens(n: number): string {
  return fmtTokens(n);
}

export function formatMultiplier(mult: number | null): string {
  return fmtMultiplier(mult);
}

export function claudeSessionTooltip(session: ClaudeSessionInfo | null): string {
  if (!session) return '';
  return [
    `Model: ${session.model ?? '?'}`,
    `Input: ${session.inputTokens.toLocaleString('en-US')} tokens`,
    `Output: ${session.outputTokens.toLocaleString('en-US')} tokens`,
    `Cache read: ${session.cacheReadTokens.toLocaleString('en-US')} tokens`,
    `Cache creation: ${session.cacheCreationTokens.toLocaleString('en-US')} tokens`,
    `Turns recorded: ${session.turnCount}`,
    session.lastTurnAt ? `Last turn: ${session.lastTurnAt}` : '',
  ]
    .filter(Boolean)
    .join('\n');
}

export function formatRateWindow(window: string | null): string {
  return fmtRateWindow(window);
}

export function formatResetIn(epochSeconds: number, now: number): string {
  return fmtResetIn(epochSeconds, now);
}

export function rateLimitTooltip(rateLimit: ClaudeRateLimitSnapshot | null): string {
  if (!rateLimit) return '';
  const reset = rateLimit.resetsAt ? new Date(rateLimit.resetsAt * 1000).toLocaleString('en-US') : 'unknown';
  return [
    `Window: ${formatRateWindow(rateLimit.window)}`,
    `Status: ${rateLimit.status ?? '?'}`,
    `Resets at: ${reset}`,
    `Overage: ${rateLimit.overageStatus ?? '-'}`,
    rateLimit.isUsingOverage ? 'Currently using overage budget' : '',
    `Captured: ${new Date(rateLimit.capturedAt).toLocaleTimeString('en-US')}`,
  ]
    .filter(Boolean)
    .join('\n');
}

export function stateLabel(state: string): string {
  return fmtStateLabel(state);
}

export function formatTime(dateStr: string): string {
  return fmtTime(dateStr);
}

export function formatDate(dateStr: string): string {
  return fmtDate(dateStr);
}

export function formatDateTime(dateStr: string): string {
  return fmtDateTime(dateStr);
}

export function isCliErrorMessage(message: string | null | undefined): boolean {
  return !!message && /cli|authenticat/i.test(message);
}

/**
 * Commit count for the Changes pane tab and the Proof & code tile (AGT-5021).
 * Reads `TaskInfo.commits` (preferred) and falls back to the legacy
 * singular `TaskInfo.commit` for unmigrated jobs.
 */
export function gitCommitCount(info: TaskInfo): number {
  return info.commits?.length || (info.commit ? 1 : 0);
}

