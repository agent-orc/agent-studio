import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { DialogComponent, SegmentedControlComponent } from '@studio/ui';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { ConceptHelpComponent } from '../../../../components/concept-help/concept-help.component';
import { serverErrorMessage } from '../../../../utils/server-error-message';
import { capacity, CodexChoice, CodexSettings, limitOptions, storedChoice, totals } from '../../models/codex-runs';
import { CodexCapacity } from '../../services/codex-capacity';
import { QuotaApiService } from '../../services/quota-api.service';
import { CodexWalkthroughComponent } from '../codex-walkthrough/codex-walkthrough';

@Component({
  selector: 'app-codex-runs',
  providers: [CodexCapacity],
  imports: [ConceptHelpComponent, DialogComponent, SegmentedControlComponent, FormsModule,
    LoadingSurfaceComponent, PendingButtonDirective, CodexWalkthroughComponent],
  templateUrl: './codex-runs.html',
  styleUrl: './codex-runs.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class CodexRunsComponent {
  private readonly api = inject(QuotaApiService);
  private readonly capacity = inject(CodexCapacity);
  private revision = 0;
  // Polls refresh host data, but only a conflict reload can advance an open draft.
  private readonly draftVersion = signal<number | null>(null);
  private conflictReloadPending = false;
  readonly edited = computed(() => this.draftVersion() !== null);
  readonly settings = signal<CodexSettings | null>(null);
  readonly choice = signal<CodexChoice>({ limit: null, hosts: {} });
  readonly saving = signal(false);
  readonly saved = signal(false);
  readonly reloadFailed = signal(false);
  readonly reloading = signal(false);
  readonly conflict = signal(false);
  readonly error = signal('');
  readonly walkthrough = signal(false);
  readonly disabled = computed(() => !this.settings()?.canChange || this.saving() || this.reloading() || this.reloadFailed());
  readonly options = computed(() => {
    const current = this.settings();
    return current ? limitOptions(current) : [];
  });
  readonly custom = computed(() => this.choice().limit !== null || Object.keys(this.choice().hosts).length > 0);
  readonly modes = computed(() => [
    { value: 'recommended', label: `Recommended (${this.settings()?.recommended})` },
    { value: 'custom', label: 'Custom' },
  ]);
  readonly rows = computed(() => {
    const current = this.settings();
    if (!current) return [];
    const choice = this.choice();
    return current.hosts.map(host => {
      const override = Object.hasOwn(choice.hosts, host.hostname) ? choice.hosts[host.hostname] : null;
      const hostDefault = host.source === 'host-variable' ? host.limitInForce : null;
      const limit = override ?? choice.limit ?? hostDefault ?? current.recommended;
      const notes: string[] = [];
      if (host.state === 'offline') notes.push('Host is offline');
      else if (host.needsUpdate || (host.validSignIns && (host.limitInForce == null || host.placesInUse == null))) {
        notes.push('Update the runner to use this setting');
      } else if (host.state === 'pending') notes.push('Applies at the next contact');
      if (hostDefault != null && override == null && choice.limit == null) notes.push('Set on the host');
      return { host, override, notes, ...capacity(host.validSignIns, limit, host.hostSlotsInForce) };
    });
  });
  readonly total = computed(() => totals(this.rows()));

  constructor() { this.refresh(); }

  refresh() {
    if (this.saving() || this.reloading()) return;
    const revision = ++this.revision;
    this.reloading.set(this.conflict());
    this.capacity.read().subscribe({
      next: current => {
        if (revision !== this.revision) return;
        this.reloading.set(false);
        this.reloadFailed.set(false);
        const previous = this.settings();
        if (this.conflictReloadPending) {
          this.draftVersion.set(current.version);
          this.conflictReloadPending = false;
        }
        if (this.edited() && previous?.version !== current.version) this.conflict.set(true);
        this.settings.set(current);
        if (this.edited() && this.conflict()) {
          // A replacement map must not keep an override for a host that vanished.
          const names = new Set(current.hosts.map(host => host.hostname));
          this.choice.update(choice => ({
            limit: choice.limit,
            hosts: Object.fromEntries(Object.entries(choice.hosts).filter(([name]) => names.has(name))),
          }));
        }
        if (!this.edited()) {
          this.choice.set(storedChoice(current));
          if (previous?.version !== current.version) this.saved.set(false);
        }
        if (this.conflict() || !this.edited()) this.error.set('');
      },
      error: err => {
        if (revision !== this.revision) return;
        this.reloading.set(false);
        this.reloadFailed.set(this.conflict());
        this.error.set(serverErrorMessage(err, 'Could not load Codex runs per sign-in.'));
      },
    });
  }

  edit(choice: CodexChoice) {
    if (!this.edited()) this.draftVersion.set(this.settings()!.version);
    this.saved.set(false);
    this.error.set('');
    this.choice.set(choice);
  }

  setMode(mode: string) {
    this.edit({ limit: mode === 'custom' ? this.settings()!.recommended : null, hosts: {} });
  }

  setHost(hostname: string, value: number | null) {
    const hosts = new Map(Object.entries(this.choice().hosts));
    if (value === null) hosts.delete(hostname);
    else hosts.set(hostname, value);
    this.edit({ ...this.choice(), hosts: Object.fromEntries(hosts) });
  }

  save() {
    const version = this.draftVersion();
    if (version === null || this.disabled()) return;
    this.saving.set(true);
    this.revision++;
    this.error.set('');
    this.api.setCodexRuns(this.choice(), version).subscribe({
      next: result => {
        this.draftVersion.set(null);
        this.saving.set(false);
        this.saved.set(true);
        this.conflict.set(false);
        this.settings.set(result);
        this.choice.set(storedChoice(result));
        this.capacity.withSlots(result).subscribe(updated => {
          if (this.settings() === result) this.settings.set(updated);
        });
      },
      error: err => {
        this.saving.set(false);
        if (err.status === 409) {
          this.conflict.set(true);
          this.conflictReloadPending = true;
          this.refresh();
        } else {
          this.error.set(serverErrorMessage(err, 'Could not save Codex runs per sign-in.'));
        }
      },
    });
  }
}
