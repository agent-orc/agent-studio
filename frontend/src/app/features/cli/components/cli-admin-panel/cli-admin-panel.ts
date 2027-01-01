import { EvidenceTargetDirective } from '../../../../directives/evidence-target.directive';
import { EvidenceRouteFocusService } from '../../../../services/evidence-route-focus.service';
import { browserTimeZone, formatZonedWithUtc } from '../../../../services/usage-time.util';
import { UsageCockpitService } from '../../../usage-cockpit/services/usage-cockpit.service';
import { ChangeDetectionStrategy, Component, OnDestroy, OnInit, computed, inject, input, signal, viewChild } from '@angular/core';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { SegmentedControlComponent } from '@studio/ui';
import { DatePipe, NgTemplateOutlet } from '@angular/common';
import { FormsModule } from '@angular/forms';
import type { CliType } from '../../../../models/task.model';
import type { QuotaPace, QuotaReport, WindowPaceStatus } from '../../../../features/quota';
import { cliTypeIcon, cliTypeLabel } from '../../../../services/format.util';
import { QuotaApiService } from '../../../../features/quota';
import { ClaudeParallelLimitComponent, CodexGuideComponent, CodexRunsComponent, QuotaForecastPanelComponent } from '../../../../features/quota/lazy';
import { CliModelsPanelComponent } from '../cli-models-panel/cli-models-panel';
import { CliContractsPanelComponent } from '../cli-contracts-panel/cli-contracts-panel';
import { WatcherContingentStripComponent } from '../../../../features/watcher';
import { ModelSelectionViewComponent } from '../model-selection-view/model-selection-view.component';
import { WorkspaceBillingComponent } from '../workspace-billing/workspace-billing.component';
import type { IconName } from '../../../../models/icon-name';
import { IconComponent } from '../../../../components/icon/icon.component';

interface CapsResponse {
  defaultCapPct: number;
  caps: Record<string, Record<string, number>>;
}

interface CapRow {
  cliType: CliType;
  windowLabel: string;
  capPct: number;
  usedPct: number | null;
  resetAt: string | null;
  // Stored separately so the slider can show a transient drag value before
  // the debounced PUT lands and the canonical caps map updates.
  pendingCapPct: number;
  saving: boolean;
}

/**
 * The "CLI Management" hub for installed CLIs (AGT-2035, restructured AGT-2101).
 * Sections, top to bottom, answer "what is available and how is it wired":
 * the per-CLI model catalog and fallback routes (what CLIs exist, which models
 * per CLI, the primary/fallback route state); per-CLI per-window usage caps
 * (each quota window from the latest /api/cli/quota snapshot gets a slider the
 * user drags to set "do not start new work past N% of this window" - the runner
 * gates later admissions without interrupting in-flight runs); and the
 * per-CLI completion contract (how each backend signals turn completion).
 *
 * The model catalog and completion-contract sections are dedicated child components
 * ({@link CliModelsPanelComponent} / {@link CliContractsPanelComponent}) so
 * this host stays within its size budget.
 */
@Component({
  selector: 'app-cli-admin-panel',
  standalone: true,
  imports: [IconComponent, EvidenceTargetDirective, FormsModule, SegmentedControlComponent, DatePipe, NgTemplateOutlet, LoadingSurfaceComponent, PendingButtonDirective, CliModelsPanelComponent, CliContractsPanelComponent, WatcherContingentStripComponent, ClaudeParallelLimitComponent, CodexGuideComponent, CodexRunsComponent, QuotaForecastPanelComponent, ModelSelectionViewComponent, WorkspaceBillingComponent],
  templateUrl: './cli-admin-panel.html',
  styleUrl: './cli-admin-panel.scss',
  changeDetection: ChangeDetectionStrategy.OnPush
})
export class CliAdminPanelComponent implements OnInit, OnDestroy {
  readonly mode = input<'all' | 'models' | 'quota' | 'codex-guide'>('all');
  private readonly cockpit = inject(UsageCockpitService);
  protected readonly meteredCost = computed(() => this.cockpit.snapshot()?.cost ?? null);
  private readonly quotaApi = inject(QuotaApiService);

  private readonly codexRuns = viewChild(CodexRunsComponent);
  private readonly claudeLimit = viewChild(ClaudeParallelLimitComponent);

  readonly loading = signal(false);
  readonly errorMsg = signal<string | null>(null);
  readonly defaultCapPct = signal(95);
  readonly caps = signal<Record<string, Record<string, number>>>({});
  readonly report = signal<QuotaReport | null>(null);
  readonly paceOptions = [
    { value: 'steady', label: 'Steady until reset' },
    { value: 'useBy', label: 'Use by…' },
    { value: 'unpaced', label: 'Unpaced' },
  ] as const;
  readonly paces = signal<Record<string, WindowPaceStatus>>({});
  readonly deadlines = signal<Partial<Record<string, string>>>({});
  readonly paceSaving = signal<Record<string, boolean>>({});
  private paceRevision = 0;

  readonly waitEnabled = signal(false);
  readonly waitThresholdMinutes = signal(30);
  readonly waitSaving = signal(false);

  readonly rows = computed<CapRow[]>(() => {
    const r = this.report();
    if (!r) return [];
    const caps = this.caps();
    const def = this.defaultCapPct();
    const out: CapRow[] = [];
    for (const snap of r.snapshots) {
      for (const w of snap.windows) {
        if (!w.label) continue;
        const cap = caps[snap.cliType]?.[w.label] ?? def;
        out.push({
          cliType: snap.cliType as CliType,
          windowLabel: w.label,
          capPct: cap,
          usedPct: w.usedPct,
          resetAt: w.resetAt,
          pendingCapPct: cap,
          saving: false
        });
      }
    }
    return out;
  });

  // Local mutable mirror of the rows so slider drags do not have to fight a
  // recomputation. `rows()` seeds `localRows` on every backend update; the
  // template binds to `localRows` so the slider thumb tracks the user's drag
  // even mid-PUT.
  readonly evidenceRoute = inject(EvidenceRouteFocusService);
  readonly localRows = signal<CapRow[]>([]);

  readonly cliGroups = computed(() => {
    const map = new Map<CliType, { cliType: CliType; plan: string | null; rows: CapRow[] }>();
    const r = this.report();
    const planByCli = new Map<string, string | null>();
    if (r) for (const s of r.snapshots) planByCli.set(s.cliType, s.plan ?? null);

    for (const row of this.localRows()) {
      let g = map.get(row.cliType);
      if (!g) {
        g = { cliType: row.cliType, plan: planByCli.get(row.cliType) ?? null, rows: [] };
        map.set(row.cliType, g);
      }
      g.rows.push(row);
    }
    return Array.from(map.values());
  });

  protected readonly billingWindows = computed(() => this.cliGroups().flatMap(cli => cli.rows.map(row => ({
    id: this.paceKey(row),
    label: `${this.label(row.cliType)} · ${row.windowLabel}`,
    ariaLabel: `${this.label(row.cliType)} ${row.windowLabel} used`,
    usage: this.formatPct(row.usedPct),
    percentage: row.usedPct === null ? null : this.barWidth(row.usedPct),
    overCap: row.usedPct !== null && row.usedPct >= row.capPct,
    reset: this.formatReset(row.resetAt),
  }))));

  private autoHandle: ReturnType<typeof setInterval> | null = null;
  private debounceHandles = new Map<string, ReturnType<typeof setTimeout>>();

  ngOnInit(): void {
    if (this.mode() === 'codex-guide') return;
    this.reload();
    // Refresh quota every 60s so the visible "used %" stays current. Caps
    // themselves rarely change so we only re-fetch caps on explicit reload.
    this.autoHandle = setInterval(() => this.refreshQuotaOnly(), 60000);
  }

  ngOnDestroy(): void {
    if (this.autoHandle) clearInterval(this.autoHandle);
    for (const handle of this.debounceHandles.values()) clearTimeout(handle);
  }

  reload() {
    if (this.mode() === 'models') this.cockpit.refresh();
    this.loading.set(true);
    this.errorMsg.set(null);
    this.claudeLimit()?.refresh();
    this.codexRuns()?.refresh();
    this.refreshPaces();
    let pending = 3;
    const finish = () => {
      pending--;
      if (pending === 0) {
        this.loading.set(false);
        // Mirror computed rows into localRows so the slider has its own
        // mutable copy that survives drag without re-derivation.
        this.localRows.set(this.rows().map(r => ({ ...r })));
      }
    };
    this.quotaApi.getQuotaCaps().subscribe({
      next: (resp: CapsResponse) => {
        this.defaultCapPct.set(resp.defaultCapPct);
        this.caps.set(resp.caps ?? {});
        finish();
      },
      error: err => {
        this.errorMsg.set(this.errorMessage(err, 'Failed to load caps'));
        finish();
      }
    });
    this.quotaApi.getQuotaReport().subscribe({
      next: r => { this.report.set(r); finish(); },
      error: err => {
        this.errorMsg.set(this.errorMessage(err, 'Failed to load quota'));
        finish();
      }
    });
    this.quotaApi.getQuotaWaitPolicy().subscribe({
      next: policy => {
        this.waitEnabled.set(policy.enabled);
        this.waitThresholdMinutes.set(policy.thresholdMinutes);
        finish();
      },
      error: err => {
        this.errorMsg.set(this.errorMessage(err, 'Failed to load quota wait policy'));
        finish();
      }
    });
  }

  saveWaitPolicy(enabled = this.waitEnabled(), threshold = this.waitThresholdMinutes()) {
    const minutes = Math.max(1, Math.min(240, Math.round(Number(threshold) || 30)));
    this.waitEnabled.set(enabled);
    this.waitThresholdMinutes.set(minutes);
    this.waitSaving.set(true);
    this.quotaApi.setQuotaWaitPolicy(enabled, minutes).subscribe({
      next: policy => {
        this.waitEnabled.set(policy.enabled);
        this.waitThresholdMinutes.set(policy.thresholdMinutes);
        this.waitSaving.set(false);
      },
      error: err => {
        this.errorMsg.set(this.errorMessage(err, 'Failed to save quota wait policy'));
        this.waitSaving.set(false);
      }
    });
  }

  private refreshPaces() {
    const revision = ++this.paceRevision;
    this.quotaApi.getQuotaPaces().subscribe({
      next: rows => {
        if (revision === this.paceRevision) {
          this.paces.set(Object.fromEntries(rows.map(row => [this.paceKey(row), row])));
        }
      },
      error: err => this.errorMsg.set(this.errorMessage(err, 'Failed to load quota pacing')),
    });
  }

  paceKey(row: { cliType: string; windowLabel: string }): string {
    return row.cliType + '|' + row.windowLabel.toLowerCase();
  }

  choosePace(row: WindowPaceStatus, mode: QuotaPace['mode']) {
    if (mode === 'useBy') {
      this.editDeadline(row, row.pace.useBy?.slice(0, 16) ?? '');
    } else {
      this.savePace(row, { mode });
    }
  }

  editDeadline(row: WindowPaceStatus, value: string) {
    this.deadlines.update(drafts => ({ ...drafts, [this.paceKey(row)]: value }));
  }

  saveDeadline(row: WindowPaceStatus, value: string) {
    if (value) this.savePace(row, { mode: 'useBy', useBy: new Date(value + 'Z').toISOString() });
  }

  private savePace(row: WindowPaceStatus, pace: QuotaPace) {
    const key = this.paceKey(row);
    this.paceSaving.update(state => ({ ...state, [key]: true }));
    this.quotaApi.setQuotaPace(row.cliType, row.windowLabel, pace).subscribe({
      next: updated => {
        this.paceRevision++;
        this.paces.update(state => ({ ...state, [key]: updated }));
        this.deadlines.update(drafts => {
          const remaining = { ...drafts };
          delete remaining[key];
          return remaining;
        });
        this.paceSaving.update(state => ({ ...state, [key]: false }));
        this.errorMsg.set(null);
      },
      error: err => {
        this.errorMsg.set(this.errorMessage(err, 'Failed to save quota pacing'));
        this.paceSaving.update(state => ({ ...state, [key]: false }));
      },
    });
  }

  private refreshQuotaOnly() {
    this.claudeLimit()?.refresh();
    this.codexRuns()?.refresh();
    this.refreshPaces();
    this.quotaApi.getQuotaReport().subscribe({
      next: r => {
        this.report.set(r);
        // Update used% on existing local rows without disturbing pendingCapPct.
        const computed = this.rows();
        const existing = new Map(this.localRows().map(r => [r.cliType + '|' + r.windowLabel, r]));
        const merged = computed.map(c => {
          const prev = existing.get(c.cliType + '|' + c.windowLabel);
          return prev
            ? { ...c, pendingCapPct: prev.pendingCapPct, saving: prev.saving }
            : c;
        });
        this.localRows.set(merged);
      },
      error: () => { /* silent on background tick */ }
    });
  }

  onSliderChange(row: CapRow, val: number) {
    const clamped = Math.max(50, Math.min(100, Math.round(Number(val) || 0)));
    this.localRows.update(rows =>
      rows.map(r =>
        r.cliType === row.cliType && r.windowLabel === row.windowLabel
          ? { ...r, pendingCapPct: clamped }
          : r
      )
    );
    // Also debounce-save while the user drags so slow drags persist before
    // commit; the change-event saves on release for fast clicks.
    this.scheduleSave(row.cliType, row.windowLabel, clamped);
  }

  onSliderCommit(row: CapRow) {
    const current = this.localRows().find(r =>
      r.cliType === row.cliType && r.windowLabel === row.windowLabel)?.pendingCapPct;
    if (current === undefined) return;
    this.scheduleSave(row.cliType, row.windowLabel, current, /*immediate*/ true);
  }

  private scheduleSave(cliType: CliType, windowLabel: string, capPct: number, immediate = false) {
    const key = cliType + '|' + windowLabel;
    const existing = this.debounceHandles.get(key);
    if (existing) clearTimeout(existing);
    const fire = () => {
      this.debounceHandles.delete(key);
      this.saveNow(cliType, windowLabel, capPct);
    };
    if (immediate) fire();
    else this.debounceHandles.set(key, setTimeout(fire, 350));
  }

  private saveNow(cliType: CliType, windowLabel: string, capPct: number) {
    this.localRows.update(rows =>
      rows.map(r =>
        r.cliType === cliType && r.windowLabel === windowLabel
          ? { ...r, saving: true }
          : r
      )
    );
    this.quotaApi.setQuotaCap(cliType, windowLabel, capPct).subscribe({
      next: (resp: CapsResponse) => {
        this.defaultCapPct.set(resp.defaultCapPct);
        this.caps.set(resp.caps ?? {});
        this.refreshPaces();
        this.localRows.update(rows =>
          rows.map(r =>
            r.cliType === cliType && r.windowLabel === windowLabel
              ? { ...r, saving: false, capPct }
              : r
          )
        );
      },
      error: err => {
        this.errorMsg.set(this.errorMessage(err, 'Failed to save cap'));
        this.localRows.update(rows =>
          rows.map(r =>
            r.cliType === cliType && r.windowLabel === windowLabel
              ? { ...r, saving: false, pendingCapPct: r.capPct }
              : r
          )
        );
      }
    });
  }

  formatPct(pct: number | null): string {
    if (pct === null || isNaN(pct)) return 'Unknown';
    return `${pct.toFixed(pct >= 10 ? 0 : 1)}%`;
  }

  formatReset(resetAt: string | null): string {
    if (!resetAt) return 'reset unknown';
    return `resets ${formatZonedWithUtc(resetAt, this.cockpit.snapshot()?.timeZone ?? browserTimeZone()) ?? resetAt}`;
  }

  barWidth(pct: number | null): number {
    if (pct === null || isNaN(pct)) return 0;
    return Math.max(0, Math.min(100, pct));
  }

  icon(t: CliType): IconName { return cliTypeIcon(t); }
  label(t: CliType): string { return cliTypeLabel(t); }

  slugify(label: string): string {
    return label.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/(^-|-$)/g, '');
  }

  private errorMessage(err: unknown, fallback: string): string {
    if (typeof err !== 'object' || err === null) return fallback;
    const candidate = err as { error?: unknown; message?: unknown };
    if (typeof candidate.error === 'object' && candidate.error !== null && 'error' in candidate.error) {
      const message = (candidate.error as { error?: unknown }).error;
      if (typeof message === 'string' && message.trim()) return message;
    }
    if (typeof candidate.error === 'string' && candidate.error.trim()) return candidate.error;
    if (typeof candidate.message === 'string' && candidate.message.trim()) return candidate.message;
    return fallback;
  }
}
