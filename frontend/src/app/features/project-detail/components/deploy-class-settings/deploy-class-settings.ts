import { HttpClient } from '@angular/common/http';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { ChangeDetectionStrategy, Component, DestroyRef, effect, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import type { DeployClass } from '../../state/deploy-area.model';

type QuickChanges = 'off' | 'beta' | 'beta-and-master';

interface DeploySettings {
  deployClass: DeployClass;
  holdAutomatic: boolean;
  quickChanges: QuickChanges;
  quickChangesNote: string | null;
  canEdit: boolean;
}

@Component({
  selector: 'app-deploy-class-settings',
  standalone: true,
  imports: [SettingGroupComponent, SettingRowComponent],
  templateUrl: './deploy-class-settings.html',
  styleUrl: './deploy-class-settings.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DeployClassSettingsComponent {
  private readonly http = inject(HttpClient);
  private readonly destroy = inject(DestroyRef);
  readonly projectName = input.required<string>();
  readonly settings = signal<DeploySettings | null>(null);
  readonly saving = signal(false);
  readonly message = signal('');
  readonly error = signal('');

  constructor() {
    effect(onCleanup => {
      const project = this.projectName();
      this.settings.set(null);
      this.saving.set(false);
      this.message.set('');
      this.error.set('');
      const read = this.http.get<DeploySettings>(this.url(project)).subscribe({
        next: value => this.settings.set(value),
        error: () => this.error.set('Deploy settings could not be loaded.'),
      });
      onCleanup(() => read.unsubscribe());
    });
  }

  save(deployClass: DeployClass, holdAutomatic: boolean, quickChanges: QuickChanges): void {
    const current = this.settings();
    if (!current?.canEdit || this.saving()) return;
    const project = this.projectName();
    this.saving.set(true);
    this.error.set('');
    this.message.set('');
    this.http.put<Omit<DeploySettings, 'canEdit'>>(this.url(project), { deployClass, holdAutomatic, quickChanges })
      .pipe(takeUntilDestroyed(this.destroy)).subscribe({
        next: value => {
          if (this.projectName() !== project) return;
          this.settings.set({ ...value, canEdit: true });
          this.saving.set(false);
          this.message.set('Deploy settings saved.');
        },
        error: () => {
          if (this.projectName() !== project) return;
          this.saving.set(false);
          this.error.set('Deploy settings could not be saved.');
        },
      });
  }

  private url(project: string): string {
    return `/api/projects/${encodeURIComponent(project)}/deploy/settings`;
  }
}
