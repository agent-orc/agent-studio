import { CliType, TaskMode } from '../models/task.model';
import { laneName } from '../models/lane-presentation';
import type { IconName } from '../models/icon-name';

/**
 * Pure formatting helpers used by both the board and detail views.
 *
 * Kept dependency-free so they can be imported from any component or
 * service without DI; they MUST stay side-effect free (no signals, no
 * `Date.now()` calls — pass `now` explicitly when relative times are
 * needed; that's what avoids NG0100 in change-detection passes).
 */

export function formatTokens(n: number): string {
  if (!n) return '0';
  if (n < 1000) return String(n);
  if (n < 1_000_000) return (n / 1000).toFixed(1) + 'k';
  return (n / 1_000_000).toFixed(2) + 'M';
}

export function formatRateWindow(window: string | null): string {
  if (!window) return '?';
  return window.replace(/_/g, '-');
}

/**
 * `now` is passed in (rather than read via Date.now()) so the result is
 * stable across the same change-detection cycle. Callers should source
 * `now` from a tick-signal (`NowTickService`).
 */
export function formatResetIn(epochSeconds: number, now: number): string {
  if (!epochSeconds) return '?';
  const ms = epochSeconds * 1000 - now;
  if (ms <= 0) return 'now';
  const min = Math.floor(ms / 60_000);
  if (min < 2) return `${Math.floor(ms / 1000)}s`;
  if (min < 120) return `in ${min} min`;
  const hrs = ms / 3_600_000;
  if (hrs < 48) return `in ${hrs.toFixed(1)} h`;
  return `in ${Math.floor(hrs / 24)} d`;
}

/**
 * Lane display name. AGT-2715: this used to special-case two lanes and strip
 * the numeric prefix off everything else, which is how surfaces built on it
 * ended up rendering raw slugs like "human-review" next to a proper "Review"
 * elsewhere. It now delegates to the lane presentation catalogue, which keeps
 * the same readable-slug fallback for lane keys the frontend does not know.
 */
export function stateLabel(state: string): string {
  return laneName(state);
}

export function formatTime(dateStr: string): string {
  return new Date(dateStr).toLocaleTimeString('en-US', { hour: '2-digit', minute: '2-digit' });
}

export function formatDate(dateStr: string): string {
  return new Date(dateStr).toLocaleDateString('en-US');
}

export function formatCompactDateTime(dateStr: string): string {
  const date = new Date(dateStr);
  const day = date.toLocaleDateString('en-US', { month: '2-digit', day: '2-digit' });
  const time = date.toLocaleTimeString('en-US', { hour: '2-digit', minute: '2-digit' });
  return `${day} ${time}`;
}

export function formatDateTime(dateStr: string): string {
  return new Date(dateStr).toLocaleString('en-US', {
    year: 'numeric',
    month: '2-digit',
    day: '2-digit',
    hour: '2-digit',
    minute: '2-digit'
  });
}

/** Local time of a card's history and cost, for example `28 Dec, 04:33`; `–` when there is none. */
export function formatDayTime(dateStr: string | null | undefined): string {
  const date = new Date(dateStr ?? '');
  if (Number.isNaN(date.getTime())) return '–';
  const day = date.toLocaleDateString('en-GB', { day: 'numeric', month: 'short' });
  return `${day}, ${date.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' })}`;
}

export function formatDateTimeUtc(dateStr: string | null | undefined): string {
  if (!dateStr) return '';
  const date = new Date(dateStr);
  if (Number.isNaN(date.getTime())) return dateStr;
  return date.toISOString().replace('T', ' ').slice(0, 16) + 'Z';
}

export function formatRelativeTime(dateStr: string | null | undefined, now: number): string {
  if (!dateStr) return '';
  const date = new Date(dateStr);
  if (Number.isNaN(date.getTime())) return dateStr;
  const diffMs = now - date.getTime();
  if (diffMs < 0) return 'just now';
  const minutes = Math.round(diffMs / 60_000);
  if (minutes < 1) return 'just now';
  if (minutes < 60) return `${minutes}m ago`;
  const hours = Math.round(minutes / 60);
  if (hours < 24) return `${hours}h ago`;
  const days = Math.round(hours / 24);
  if (days < 30) return `${days}d ago`;
  const months = Math.round(days / 30);
  if (months < 12) return `${months}mo ago`;
  return `${Math.round(months / 12)}y ago`;
}

export function formatMultiplier(mult: number | null): string {
  if (mult === null) return '';
  return mult === 0 ? '0×' : `${mult}×`;
}

export function cliTypeLabel(t: CliType): string {
  switch (t) {
    case 'claude':  return 'Claude Code';
    case 'codex':   return 'Codex';
    case 'gemini':  return 'Gemini';
  }
}

// Distinct icon per CLI so the cost overview and the CLI pickers can be told
// apart at a glance: the Anthropic burst (Claude), code brackets (Codex) and
// the Gemini sparkle. The name comes from `cliTypeLabel`.
export function cliTypeIcon(t: CliType): IconName {
  switch (t) {
    case 'claude':  return 'asterisk';
    case 'codex':   return 'code';
    case 'gemini':  return 'sparkles';
  }
}

// One icon per mode for board cards and the task detail. The name comes from `taskModeLabel`.
export function taskModeIcon(mode: TaskMode): IconName {
  switch (mode) {
    case 'planning': return 'clipboard-list';
    case 'research': return 'search';
    case 'concept':  return 'file-text';
    case 'coding':   return 'code';
  }
}

export function taskModeLabel(mode: TaskMode): string {
  switch (mode) {
    case 'planning': return 'Planning';
    case 'research': return 'Research';
    case 'concept':  return 'Concept';
    case 'coding':   return 'Coding';
  }
}

/** A moment in the reader's time zone, for example `28 Dec, 04:33`; "–" when there is none. */
export function formatDayTime(iso: string | null | undefined): string {
  const at = new Date(iso ?? '');
  return Number.isNaN(at.getTime()) ? '–'
    : at.toLocaleString('en-GB', { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' });
}

export function shortModelName(model: string | null | undefined): string {
  if (!model) return 'No model';
  const m = model.trim();
  if (!m) return 'No model';
  const claudeMatch = /^claude-(opus|sonnet|haiku)-(\d+)-(\d+)$/i.exec(m);
  if (claudeMatch) {
    const [, family, major, minor] = claudeMatch;
    return `${family.toLowerCase()} ${major}.${minor}`;
  }
  const slashIdx = m.indexOf('/');
  if (slashIdx >= 0 && slashIdx < m.length - 1) {
    return m.slice(slashIdx + 1);
  }
  return m;
}
