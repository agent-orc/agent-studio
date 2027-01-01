import { CurrencyPipe, DatePipe } from '@angular/common';
import { HttpClient, type HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { GEMINI_KEY_NAME } from '../../../../models/gemini-key.model';

interface MorningRoundSpeechSetting {
  enabled: boolean;
  canEdit: boolean;
}

/** The budget of the whole workspace; the amount used is a calculation, not a bill. */
interface SpeechBudget {
  keyStored: boolean;
  /** `yyyy-MM` */
  month: string;
  monthlyLimitUsd: number;
  usedUsd: number;
}

const BUDGET_URL = '/api/workspace/speech';

/** AGT-5606: whether the round of a project is spoken, and the monthly limit all projects share. Only the Owner changes either. */
@Component({
  selector: 'app-morning-round-speech-settings',
  imports: [CurrencyPipe, DatePipe, SettingGroupComponent, SettingRowComponent, PendingButtonDirective],
  templateUrl: './morning-round-speech-settings.html',
  styleUrl: './morning-round-speech-settings.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class MorningRoundSpeechSettingsComponent {
  private readonly http = inject(HttpClient);
  private readonly destroy = inject(DestroyRef);
  readonly projectName = input.required<string>();
  protected readonly keyName = GEMINI_KEY_NAME;
  readonly setting = signal<MorningRoundSpeechSetting | null>(null);
  readonly draft = signal(false);
  readonly saving = signal(false);
  readonly message = signal('');
  readonly error = signal('');
  readonly budget = signal<SpeechBudget | null>(null);
  readonly limitDraft = signal('');
  readonly limitSaving = signal(false);
  readonly limitMessage = signal('');
  readonly limitError = signal('');
  readonly limitChanged = computed(() => this.limitDraft().trim() !== '' && Number(this.limitDraft()) !== this.budget()?.monthlyLimitUsd);

  constructor() {
    effect(onCleanup => {
      const project = this.projectName();
      this.setting.set(null);
      this.budget.set(null);
      this.saving.set(false);
      for (const text of [this.message, this.error, this.limitMessage, this.limitError]) text.set('');
      const read = this.http.get<MorningRoundSpeechSetting>(this.url(project)).subscribe({
        next: value => {
          this.apply(value);
          // The route of the budget answers the Owner only.
          if (value.canEdit) this.readBudget();
        },
        error: () => this.error.set('The setting for the morning round could not be loaded.'),
      });
      onCleanup(() => read.unsubscribe());
    });
  }

  change(enabled: boolean): void {
    this.draft.set(enabled);
    this.message.set('');
    this.error.set('');
  }

  save(): void {
    const current = this.setting();
    if (!current?.canEdit || this.saving()) return;
    this.saving.set(true);
    this.change(this.draft());
    this.http.put<MorningRoundSpeechSetting>(this.url(this.projectName()), { enabled: this.draft() })
      .pipe(takeUntilDestroyed(this.destroy)).subscribe({
        next: value => {
          if (this.setting() !== current) return;
          this.apply(value);
          this.saving.set(false);
          this.message.set('Setting saved.');
        },
        error: () => {
          if (this.setting() !== current) return;
          this.saving.set(false);
          this.error.set('The setting could not be saved. Try again.');
        },
      });
  }

  changeLimit(value: string): void {
    this.limitDraft.set(value);
    this.limitMessage.set('');
    this.limitError.set('');
  }

  saveLimit(): void {
    if (!this.limitChanged() || this.limitSaving()) return;
    this.limitSaving.set(true);
    this.changeLimit(this.limitDraft());
    this.http.put<SpeechBudget>(`${BUDGET_URL}/limit`, { monthlyLimitUsd: Number(this.limitDraft()) })
      .pipe(takeUntilDestroyed(this.destroy)).subscribe({
        next: value => {
          this.limitSaving.set(false);
          this.applyBudget(value);
          this.limitMessage.set('Limit saved.');
        },
        error: (failure: HttpErrorResponse) => {
          this.limitSaving.set(false);
          this.limitError.set(failure.status === 400
            ? 'The limit is an amount from 0 to 1,000 US dollars.' : 'The limit could not be saved. Try again.');
        },
      });
  }

  private readBudget(): void {
    this.http.get<SpeechBudget>(BUDGET_URL).pipe(takeUntilDestroyed(this.destroy)).subscribe({
      next: value => this.applyBudget(value),
      error: () => this.limitError.set('The monthly limit could not be loaded.'),
    });
  }

  private apply(value: MorningRoundSpeechSetting): void {
    this.setting.set(value);
    this.draft.set(value.enabled);
  }

  private applyBudget(value: SpeechBudget): void {
    this.budget.set(value);
    this.limitDraft.set(String(value.monthlyLimitUsd));
  }

  private url(project: string): string {
    return `/api/projects/${encodeURIComponent(project)}/morning-round/speech/setting`;
  }
}
