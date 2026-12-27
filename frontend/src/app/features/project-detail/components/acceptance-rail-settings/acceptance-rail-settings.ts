import { HttpClient } from '@angular/common/http';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { ChangeDetectionStrategy, Component, DestroyRef, effect, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';

interface AcceptanceRailSettings {
  enabled: boolean;
  dailyCap: number;
  canEdit: boolean;
}

@Component({
  selector: 'app-acceptance-rail-settings',
  standalone: true,
  imports: [SettingGroupComponent, SettingRowComponent, PendingButtonDirective],
  templateUrl: './acceptance-rail-settings.html',
  styleUrl: './acceptance-rail-settings.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AcceptanceRailSettingsComponent {
  private readonly http = inject(HttpClient);
  private readonly destroy = inject(DestroyRef);
  readonly projectName = input.required<string>();
  readonly settings = signal<(AcceptanceRailSettings & { project: string }) | null>(null);
  readonly draftEnabled = signal(false);
  readonly draftDailyCap = signal('');
  readonly saving = signal(false);
  readonly message = signal('');
  readonly error = signal('');

  constructor() {
    effect(onCleanup => {
      const project = this.projectName();
      this.settings.set(null);
      this.draftEnabled.set(false);
      this.draftDailyCap.set('');
      this.saving.set(false);
      this.message.set('');
      this.error.set('');
      const read = this.http.get<AcceptanceRailSettings>(this.url(project)).subscribe({
        next: value => this.applySettings(project, value),
        error: () => this.error.set('Acceptance rail settings could not be loaded.'),
      });
      onCleanup(() => read.unsubscribe());
    });
  }

  save(): void {
    const current = this.settings();
    const project = this.projectName();
    if (!current?.canEdit || current.project !== project || this.saving()) return;
    const enabled = this.draftEnabled();
    const dailyCap = Number(this.draftDailyCap());
    if (!Number.isSafeInteger(dailyCap) || dailyCap < 1 || dailyCap > 2147483647) {
      this.error.set('Enter a positive whole number for the daily cap.');
      return;
    }
    this.saving.set(true);
    this.error.set('');
    this.message.set('');
    this.http.put<AcceptanceRailSettings>(this.url(project), { enabled, dailyCap })
      .pipe(takeUntilDestroyed(this.destroy)).subscribe({
        next: value => {
          if (this.projectName() !== project || this.settings() !== current) return;
          this.applySettings(project, value);
          this.saving.set(false);
          this.message.set('Acceptance rail settings saved.');
        },
        error: () => {
          if (this.projectName() !== project || this.settings() !== current) return;
          this.saving.set(false);
          this.error.set('Acceptance rail settings could not be saved.');
        },
      });
  }

  private applySettings(project: string, value: AcceptanceRailSettings): void {
    this.settings.set({ ...value, project });
    this.draftEnabled.set(value.enabled);
    this.draftDailyCap.set(String(value.dailyCap));
  }

  private url(project: string): string {
    return `/api/projects/${encodeURIComponent(project)}/acceptance-rail`;
  }
}
