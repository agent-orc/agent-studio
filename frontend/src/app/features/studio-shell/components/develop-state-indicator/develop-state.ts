import { DestroyRef, effect, inject, signal, untracked, type Signal } from '@angular/core';
import { HttpClient } from '@angular/common/http';

import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { TestQuarantine } from '../../../../models/test-quarantine.model';

/** The fields of `GET /api/develop-states` the header reads. */
export interface DevelopStateRow {
  project: string;
  developState: 'green' | 'running' | 'red' | null;
  lastGreenSha: string | null;
  quarantinedCount?: number;
  lineStop?: string | null;
  quarantines?: TestQuarantine[];
}

const POLL_MS = 30_000;

function quarantined(row: DevelopStateRow | null): number {
  return row?.quarantinedCount ?? row?.quarantines?.length ?? 0;
}

/** Whether the row carries a state the header shows at all. */
export function developStateKnown(row: DevelopStateRow | null): row is DevelopStateRow {
  return !!row && (!!row.developState || !!row.lineStop);
}

export function developLabel(row: DevelopStateRow | null): string {
  if (row?.lineStop) return 'Develop stopped · ' + row.lineStop;
  if (row?.developState === 'running') return 'Develop running';
  const count = quarantined(row);
  return 'Develop green' + (count ? ` · ${count} quarantined` : '');
}

/** A legacy `red` value is not a line-stop decision; only `lineStop` is acute. */
export function developTone(row: DevelopStateRow | null): StatusTone {
  return row?.lineStop ? 'danger'
    : row?.developState === 'running' ? 'running'
    : quarantined(row) > 0 ? 'warning' : 'success';
}

export function developDetail(row: DevelopStateRow | null): string {
  return `${row?.project} last green develop SHA: ${row?.lastGreenSha || 'not recorded'}`
    + (row?.quarantines ?? []).map(entry => `\n${entry.test} · ${entry.kind} · ends ${entry.expiresAtUtc}`).join('');
}

/**
 * Reads the develop state of `project` every 30 seconds. Without a project it
 * picks the most acute row: a line stop, then a running check, then green.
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
