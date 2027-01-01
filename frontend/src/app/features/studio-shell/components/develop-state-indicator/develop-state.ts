import { DestroyRef, effect, inject, signal, untracked, type Signal } from '@angular/core';
import { HttpClient } from '@angular/common/http';

import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { TestQuarantine } from '../../../../models/test-quarantine.model';

/** The fields of `GET /api/develop-states` the header reads. */
export interface DevelopStateRow {
  project: string;
  developState: 'green' | 'running' | 'red' | 'inconclusive' | null;
  lastGreenSha: string | null;
  quarantinedCount?: number;
  lineStop?: string | null;
  /** The latest red full run while `lineStop` is set; at most three failed commands. */
  lastRed?: {
    runId: string;
    tipSha: string;
    finishedAtUtc: string | null;
    failedCommands: string[];
    failedCommandCount: number;
  } | null;
  quarantines?: TestQuarantine[];
  /** The next full run while it waits for admission. */
  pendingWindow?: { openedAtUtc: string | null; admissionReason: string | null } | null;
}

const POLL_MS = 30_000;

/** Label of a line stop. The text of `lineStop` is an internal record and stays in the detail. */
export const LINE_STOP_LABEL = 'Last full run failed';

function quarantined(row: DevelopStateRow | null): number {
  return row?.quarantinedCount ?? row?.quarantines?.length ?? 0;
}

/** Whether the row carries a state the header shows at all. */
export function developStateKnown(row: DevelopStateRow | null): row is DevelopStateRow {
  return !!row && (!!row.developState || !!row.lineStop);
}

export function developLabel(row: DevelopStateRow | null): string {
  if (row?.lineStop) return LINE_STOP_LABEL;
  if (row?.developState === 'running') return 'Develop running';
  const count = quarantined(row);
  return (row?.developState === 'green' ? 'Develop green' : 'Develop not verified') + (count ? ` · ${count} quarantined` : '');
}

/** A `red` value without a line stop means failures are being sorted; only `lineStop` is acute. */
export function developTone(row: DevelopStateRow | null): StatusTone {
  if (row?.lineStop) return 'danger';
  switch (row?.developState) {
    case 'running': return 'running';
    case 'green': return quarantined(row) > 0 ? 'warning' : 'success';
    case 'red': return 'warning';
    default: return 'neutral';
  }
}

/** The first failed command of the last red run and how many more failed, or null without one. */
export function developFailedCommands(row: DevelopStateRow | null): string | null {
  const red = row?.lineStop ? row.lastRed : null;
  const first = red?.failedCommands[0];
  if (!red || !first) return null;
  const more = red.failedCommandCount - 1;
  return more > 0 ? `${first} and ${more} more` : first;
}

/** Why the next full run waits, or null while develop is green or nothing waits. */
export function developWaitReason(row: DevelopStateRow | null): string | null {
  return row?.developState === 'green' ? null : row?.pendingWindow?.admissionReason || null;
}

export function developDetail(row: DevelopStateRow | null): string {
  return (row?.lineStop ? row.lineStop + '\n' : '')
    + `${row?.project} last green develop SHA: ${row?.lastGreenSha || 'not recorded'}`
    + (row?.quarantines ?? []).map(entry => `\n${entry.test} · ${entry.kind} · ends ${entry.expiresAtUtc}`).join('');
}

/**
 * Reads the develop state of `project` every 30 seconds. Without a project it
 * picks the most acute row: a line stop, then a running check, then
 * a develop that is not verified, then green.
 * Must run in an injection context; polling stops with the owner.
 */
export function readDevelopState(project: Signal<string | null>): Signal<DevelopStateRow | null> {
  const http = inject(HttpClient);
  const row = signal<DevelopStateRow | null>(null);
  let version = 0;
  const refresh = () => {
    const current = ++version;
    const name = project();
    http.get<DevelopStateRow[]>('/api/develop-states').subscribe({
      next: response => {
        if (current !== version) return;
        const rows = Array.isArray(response) ? response : [];
        const match = name ? rows.find(item => item.project === name)
          : rows.find(item => item.lineStop)
            || rows.find(item => item.developState === 'running')
            || rows.find(item => item.developState === 'red' || item.developState === 'inconclusive')
            || rows.find(item => item.developState === 'green') || rows[0];
        row.set(match ?? null);
      },
      error: () => { if (current === version) row.set(null); },
    });
  };
  const poll = setInterval(() => untracked(refresh), POLL_MS);
  inject(DestroyRef).onDestroy(() => { clearInterval(poll); version++; });
  effect(() => { project(); untracked(refresh); });
  return row.asReadonly();
}
