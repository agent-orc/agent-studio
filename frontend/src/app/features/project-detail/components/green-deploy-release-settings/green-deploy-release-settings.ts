import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, effect, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { stepUpErrorCode, stepUpMessage } from '../../../../services/step-up-error';

interface GreenDeployReleaseSetting {
  enabled: boolean;
  canEdit: boolean;
}

/** AGT-5469: only the Owner changes the setting, and each change consumes one verified second factor. */
@Component({
  selector: 'app-green-deploy-release-settings',
  imports: [SettingGroupComponent, SettingRowComponent, OwnerStepUpComponent, PendingButtonDirective],
  templateUrl: './green-deploy-release-settings.html',
  styleUrl: './green-deploy-release-settings.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GreenDeployReleaseSettingsComponent {
  private readonly http = inject(HttpClient);
  private readonly destroy = inject(DestroyRef);
  readonly projectName = input.required<string>();
  readonly setting = signal<GreenDeployReleaseSetting | null>(null);
  readonly draft = signal(false);
  readonly saving = signal(false);
  readonly verification = signal(false);
  readonly message = signal('');
  readonly error = signal('');

  constructor() {
    effect(onCleanup => {
      const project = this.projectName();
      this.setting.set(null);
      this.saving.set(false);
      this.verification.set(false);
      this.message.set('');
      this.error.set('');
      const read = this.http.get<GreenDeployReleaseSetting>(this.url(project)).subscribe({
        next: value => this.apply(value),
        error: () => this.error.set('The release setting could not be loaded.'),
      });
      onCleanup(() => read.unsubscribe());
    });
  }

  change(enabled: boolean): void {
    this.draft.set(enabled);
    this.message.set('');
    this.error.set('');
    // Back at the saved value there is nothing left to verify.
    if (enabled === this.setting()?.enabled) this.verification.set(false);
  }

  save(): void {
    const current = this.setting();
    const project = this.projectName();
    if (!current?.canEdit || this.saving()) return;
    this.saving.set(true);
    this.error.set('');
    this.message.set('');
    this.http.put<GreenDeployReleaseSetting>(this.url(project), { enabled: this.draft() })
      .pipe(takeUntilDestroyed(this.destroy)).subscribe({
        next: value => {
          if (this.setting() !== current) return;
          this.apply(value);
          this.saving.set(false);
          this.verification.set(false);
          this.message.set('Release setting saved.');
        },
        error: (failure: unknown) => {
          if (this.setting() !== current) return;
          this.saving.set(false);
          // The first save asks for the factor; the prompt itself says what to do next.
          if (stepUpErrorCode(failure) === 'step-up-required' && !this.verification()) this.verification.set(true);
          else this.error.set(stepUpMessage(failure, 'The release setting could not be saved.'));
        },
      });
  }

  private apply(value: GreenDeployReleaseSetting): void {
    this.setting.set(value);
    this.draft.set(value.enabled);
  }

  private url(project: string): string {
    return `/api/projects/${encodeURIComponent(project)}/green-deploy-release`;
  }
}
