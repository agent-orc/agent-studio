import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, inject, input, model, output, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { sentenceCase } from '../../../domain/goals/goal-labels';
import { decisionRecordUrl, type DecisionRecord } from '../decision-record';

@Component({
  selector: 'app-decision-override-form',
  imports: [PendingButtonDirective],
  templateUrl: './decision-override-form.component.html',
  styleUrl: './decision-override-form.component.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionOverrideFormComponent {
  private readonly http = inject(HttpClient);
  private readonly destroyRef = inject(DestroyRef);
  readonly record = input.required<DecisionRecord>();
  readonly allowed = input.required<boolean>();
  readonly reload = output<void>();
  readonly updated = output<DecisionRecord>();
  protected readonly ruleId = signal('');
  protected readonly replacement = signal('');
  protected readonly reason = signal('');
  readonly saving = model(false);
  protected readonly saveError = signal('');
  protected readonly saved = signal(false);
  protected readonly teamChange = computed(() => this.record().timeline[0]?.teamChange);
  protected readonly design = computed(() => this.record().timeline[0]?.designGrounds);
  protected readonly alternatives = computed(() => {
    const record = this.record();
    const options = record.options.filter(option => option.id !== record.choice);
    return this.design() ? options.map(option => ({ ...option, label: sentenceCase(option.label) })) : options;
  });
  protected readonly openDesign = computed(() => this.design() && this.record().status === 'open');
  protected readonly actionLabel = computed(() => {
    if (this.teamChange()) return 'Undo change';
    return this.openDesign() ? 'Save decision' : 'Save override';
  });
  protected readonly incomplete = computed(() => this.saving() || !this.reason().trim()
    || (this.design() && this.replacement() === 'waive' && !this.ruleId())
    || (!this.teamChange() && (!this.replacement().trim() || this.replacement().trim() === this.record().choice)));

  protected saveOverride(): void {
    const record = this.record();
    const choice = this.teamChange() ? 'undo' : this.replacement().trim();
    const reason = this.reason().trim();
    if (!this.allowed() || this.incomplete()) return;
    this.saving.set(true);
    this.saved.set(false);
    this.saveError.set('');
    this.http.post<DecisionRecord>(decisionRecordUrl(record.id) + '/override', {
      expectedSteps: record.timeline.length, choice, reason,
      ...(this.design() && choice === 'waive' ? { ruleId: this.ruleId() } : {}),
    }).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: updated => {
        if (this.record()?.id === record.id) {
          this.updated.emit(updated);
          this.ruleId.set('');
          this.replacement.set('');
          this.reason.set('');
          this.saved.set(true);
        }
        this.saving.set(false);
      },
      error: (error: HttpErrorResponse) => {
        this.saving.set(false);
        if (this.record()?.id === record.id) this.saveError.set(error.error?.message ?? 'The decision could not be saved.');
      },
    });
  }
}
