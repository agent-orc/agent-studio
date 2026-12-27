import { NgTemplateOutlet } from '@angular/common';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, effect, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { Subscription } from 'rxjs';
import type { BatchGateAdvisorEffective, BatchGateConfiguration, BatchGateSettings } from '../../../models/batch-gate.model';
import { BatchGateService } from '../../../services/batch-gate.service';
import { BatchPhaseMetricsComponent } from '../batch-phase-metrics/batch-phase-metrics';

@Component({
  selector: 'app-batch-settings',
  standalone: true,
  imports: [SettingGroupComponent, SettingRowComponent, FormsModule, NgTemplateOutlet, PendingButtonDirective, StatusIndicatorComponent, BatchPhaseMetricsComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './batch-settings.html',
  styleUrl: './batch-settings.scss',
})
export class BatchSettingsComponent {
  readonly project = input.required<string>();
  private readonly gate = inject(BatchGateService);
  private readonly destroyRef = inject(DestroyRef);
  private loadRequest?: Subscription;
  private saveRequest?: Subscription;
  readonly state = computed(() => this.gate.state(this.project())());
  readonly confirmed = signal<BatchGateSettings | null>(null);
  readonly confirmedTags = computed(() => this.confirmed()?.urgentTags.join(', ') ?? '');
  readonly settings = signal<BatchGateSettings | null>(null);
  readonly view = computed(() => {
    const draft = this.settings();
    const confirmed = this.confirmed();
    return draft && confirmed ? { draft, confirmed } : null;
  });
  readonly advisorEffective = signal<BatchGateAdvisorEffective | null>(null);
  readonly tagsDraft = signal('');
  readonly maximum = signal(8);
  readonly loading = signal(true);
  readonly saving = signal(false);
  readonly error = signal<string | null>(null);
  readonly fieldError = signal<string | null>(null);
  private readonly saveAcknowledged = signal(false);
  readonly hasUnsavedChanges = computed(() => {
    const view = this.view();
    if (!view) return false;
    const { draft, confirmed } = view;
    return (
      this.tagsDraft() !== this.confirmedTags() ||
      changedFields(draft, confirmed).some(field => field !== 'advisor') ||
      changedFields(draft.advisor, confirmed.advisor).length > 0
    );
  });
  readonly saved = computed(() => this.saveAcknowledged() && !this.hasUnsavedChanges());
  /** Set when enabling switched a documentation scope to code, so the form says so. */
  readonly scopeDefaulted = signal(false);

  constructor() {
    effect(() => this.load(this.project()));
    effect(onCleanup => onCleanup(this.gate.watch(this.project())));
  }
  load(project: string): void {
    this.loadRequest?.unsubscribe();
    this.saveRequest?.unsubscribe();
    this.settings.set(null);
    this.confirmed.set(null);
    this.saving.set(false);
    this.saveAcknowledged.set(false);
    this.loading.set(true);
    this.error.set(null);
    this.fieldError.set(null);
    if (!project) return;
    this.loadRequest = this.gate.getSettings(project).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: data => {
        this.applyConfirmed(data);
        this.settings.set(data.settings);
        this.tagsDraft.set(this.confirmedTags());
        this.scopeDefaulted.set(false);
        this.loading.set(false);
      },
      error: () => { this.error.set('Could not load batch settings.'); this.loading.set(false); },
    });
  }
  update<K extends keyof Omit<BatchGateSettings, 'advisor' | 'urgentTags'>>(key: K, value: BatchGateSettings[K]): void {
    this.settings.update(current => current ? { ...current, [key]: value } : current);
    this.markEdited();
  }
  /**
   * Enabling the gate on the documentation scope would leave code cards on the
   * per-task gate, so enabling defaults the scope to code and says so (AGT-3592).
   */
  setEnabled(enabled: boolean): void {
    const switchScope = enabled && this.settings()?.enabled === false && this.settings()?.scope === 'documentation';
    this.update('enabled', enabled);
    if (switchScope) this.update('scope', 'code');
    this.scopeDefaulted.set(switchScope);
  }
  setScope(scope: BatchGateSettings['scope']): void {
    this.update('scope', scope);
    this.scopeDefaulted.set(false);
  }
  advisor(key: keyof BatchGateSettings['advisor'], value: string | number): void {
    this.settings.update(current => current ? { ...current, advisor: { ...current.advisor, [key]: value } } : current);
    this.markEdited();
  }
  updateTags(value: string): void {
    this.tagsDraft.set(value);
    this.markEdited();
  }
  private markEdited(): void {
    this.fieldError.set(null);
    this.saveAcknowledged.set(false);
  }
  private applyConfirmed(data: BatchGateConfiguration): void {
    this.confirmed.set(data.settings);
    this.maximum.set(data.limits.hardMaximumSize);
    this.advisorEffective.set(data.advisorEffective ?? null);
  }
  parseTags(value: string): string[] { return value.split(',').map(tag => tag.trim()).filter(Boolean); }
  save(): void {
    const submitted = this.settings();
    if (!submitted || this.saving()) return;
    const submittedTags = this.tagsDraft();
    this.saving.set(true);
    this.saveAcknowledged.set(false);
    this.error.set(null);
    this.fieldError.set(null);
    const model = submitted.advisor.model?.trim();
    const request: BatchGateSettings = {
      ...submitted,
      urgentTags: this.parseTags(submittedTags),
      advisor: { ...submitted.advisor, model },
    };
    if (!model) delete request.advisor.model;
    this.saveRequest = this.gate.putSettings(this.project(), request).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: data => {
        const draft = this.settings() ?? submitted;
        this.applyConfirmed(data);
        // Compare raw drafts so normalization in the request cannot look like a later edit.
        this.settings.set({
          ...keepNewerFields(data.settings, submitted, draft),
          advisor: keepNewerFields(data.settings.advisor, submitted.advisor, draft.advisor),
        });
        if (this.tagsDraft() === submittedTags) this.tagsDraft.set(this.confirmedTags());
        this.saveAcknowledged.set(true);
        this.saving.set(false);
      },
      error: err => {
        this.error.set(err?.error?.error ?? 'Could not save batch settings.');
        this.fieldError.set(err?.error?.field ?? null);
        this.saving.set(false);
      },
    });
  }
  invalid(field: string): boolean { return this.fieldError() === field || this.fieldError() === `advisor.${field}`; }
}

function changedFields<T extends object>(draft: T, baseline: T): (keyof T)[] {
  return (Object.keys(draft) as (keyof T)[]).filter(field => !Object.is(draft[field], baseline[field]));
}

function keepNewerFields<T extends object>(confirmed: T, submitted: T, draft: T): T {
  const merged = { ...confirmed };
  for (const field of changedFields(draft, submitted)) {
    merged[field] = draft[field];
  }
  return merged;
}
