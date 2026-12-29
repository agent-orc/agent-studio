import { HttpClient, type HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';

interface DailyUpdateSetting {
  readonly enabled: boolean;
  readonly canEdit: boolean;
}

/** One time for the whole workspace, `HH:mm` in its time zone. */
interface DailyUpdateTime {
  readonly time: string;
  readonly timeZone: string;
}

const TIME_URL = '/api/operator/daily-update/settings';

/** AGT-5594: whether the daily update of a project is spoken, and when the update is written. Only the Owner changes either. */
@Component({
  selector: 'app-daily-update-settings',
  imports: [PendingButtonDirective, SettingGroupComponent, SettingRowComponent],
  templateUrl: './daily-update-settings.html',
  styleUrl: './daily-update-settings.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DailyUpdateSettingsComponent {
  private readonly http = inject(HttpClient);
  private readonly destroy = inject(DestroyRef);
  readonly projectName = input.required<string>();
  protected readonly setting = signal<DailyUpdateSetting | null>(null);
  protected readonly draft = signal(false);
  protected readonly saving = signal(false);
  protected readonly message = signal('');
  protected readonly error = signal('');
  protected readonly schedule = signal<DailyUpdateTime | null>(null);
  protected readonly timeDraft = signal('');
  protected readonly timeSaving = signal(false);
  protected readonly timeMessage = signal('');
  protected readonly timeError = signal('');
  protected readonly timeChanged = computed(() => this.timeDraft() !== '' && this.timeDraft() !== this.schedule()?.time);

  constructor() {
    effect(onCleanup => {
      const project = this.projectName();
      this.setting.set(null);
      this.saving.set(false);
      this.message.set('');
      this.error.set('');
      const read = this.http.get<DailyUpdateSetting>(this.url(project)).subscribe({
        next: value => this.apply(value),
        error: () => this.error.set('The setting for the daily update could not be loaded.'),
      });
      onCleanup(() => read.unsubscribe());
    });
    this.http.get<DailyUpdateTime>(TIME_URL).pipe(takeUntilDestroyed()).subscribe({
      next: value => this.applyTime(value),
      error: () => this.timeError.set('The time of the daily update could not be loaded.'),
    });
  }

  protected change(enabled: boolean): void {
    this.draft.set(enabled);
    this.message.set('');
    this.error.set('');
  }

  protected save(): void {
    const current = this.setting();
    if (!current?.canEdit || this.saving()) return;
    this.saving.set(true);
    this.change(this.draft());
    this.http.put<DailyUpdateSetting>(this.url(this.projectName()), { enabled: this.draft() })
      .pipe(takeUntilDestroyed(this.destroy)).subscribe({
        next: value => {
          // Another project is shown meanwhile.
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

  protected changeTime(value: string): void {
    this.timeDraft.set(value);
    this.timeMessage.set('');
    this.timeError.set('');
  }

  protected saveTime(): void {
    if (!this.timeChanged() || this.timeSaving()) return;
    this.timeSaving.set(true);
    this.changeTime(this.timeDraft());
    this.http.put<DailyUpdateTime>(TIME_URL, { time: this.timeDraft() }).pipe(takeUntilDestroyed(this.destroy)).subscribe({
      next: value => {
        this.timeSaving.set(false);
        this.applyTime(value);
        this.timeMessage.set('Time saved.');
      },
      error: (failure: HttpErrorResponse) => {
        this.timeSaving.set(false);
        this.timeError.set(failure.status === 400 ? 'Enter a time such as 06:45.' : 'The time could not be saved. Try again.');
      },
    });
  }

  private apply(value: DailyUpdateSetting): void {
    this.setting.set(value);
    this.draft.set(value.enabled);
  }

  private applyTime(value: DailyUpdateTime): void {
    this.schedule.set(value);
    this.timeDraft.set(value.time);
  }

  private url(project: string): string {
    return `/api/projects/${encodeURIComponent(project)}/daily-update/setting`;
  }
}
