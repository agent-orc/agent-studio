import { HttpClient } from '@angular/common/http';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { NotificationComponent } from '@studio/ui/components/notification/notification.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, computed, effect, inject, input, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { serverMessage } from '../../services/project-deploy-data.service';
import type { DeployClass } from '../../state/deploy-area.model';

type QuickScope = 'interface' | 'interface-and-server';
type QuickChanges = 'off' | 'beta' | 'beta-and-master';
type BetaReleaseBy = 'owner' | 'release-manager';

interface DeploySettings {
  deployClass: DeployClass;
  holdAutomatic: boolean;
  quickChanges: QuickChanges;
  quickScope?: QuickScope;
  isStudio?: boolean;
  quickChangesNote: string | null;
  /** Why Studio holds the project itself; an older server does not send it. */
  holdReason?: string | null;
  betaReleaseBy: BetaReleaseBy;
  /** In percent; an older server has neither value. */
  quickChangeGoal?: number;
  quickChangeHoldLine?: number;
  canEdit: boolean;
}

@Component({
  selector: 'app-deploy-class-settings',
  standalone: true,
  imports: [NotificationComponent, SettingGroupComponent, SettingRowComponent],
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
  /** What the person picked but has not saved; null shows the stored value. */
  protected readonly pickedClass = signal<DeployClass | null>(null);
  protected readonly pickedReleaseBy = signal<BetaReleaseBy | null>(null);
  protected readonly ownerOnly = computed(() => (this.pickedClass() ?? this.settings()?.deployClass) === 'K3');
  protected readonly releaseBy = computed<BetaReleaseBy>(() => this.ownerOnly() ? 'owner'
    : this.pickedReleaseBy() ?? this.settings()?.betaReleaseBy ?? 'owner');
  protected readonly scope = signal<QuickScope>('interface');
  /** Absent while the server has no such settings. */
  private readonly goalField = viewChild<ElementRef<HTMLInputElement>>('goal');
  private readonly holdLineField = viewChild<ElementRef<HTMLInputElement>>('holdLine');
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
        next: value => this.show(value),
        error: () => this.error.set('Deploy settings could not be loaded.'),
      });
      onCleanup(() => read.unsubscribe());
    });
  }

  save(deployClass: DeployClass, holdAutomatic: boolean, quickChanges: QuickChanges): void {
    const current = this.settings();
    if (!current?.canEdit || this.saving()) return;
    const goal = this.goalField()?.nativeElement;
    const holdLine = this.holdLineField()?.nativeElement;
    const limits = goal && holdLine ? { quickChangeGoal: goal.valueAsNumber, quickChangeHoldLine: holdLine.valueAsNumber } : {};
    if (Object.values(limits).some(value => !Number.isInteger(value))) {
      this.message.set('');
      this.error.set('Enter the goal and the hold line as whole numbers from 50 to 99.');
      return;
    }
    const project = this.projectName();
    this.saving.set(true);
    this.error.set('');
    this.message.set('');
    this.http.put<Omit<DeploySettings, 'canEdit'>>(this.url(project), {
      deployClass, holdAutomatic, quickChanges, betaReleaseBy: this.releaseBy(), ...limits,
      ...(current.isStudio ? { quickScope: this.scope() } : {}),
    })
      .pipe(takeUntilDestroyed(this.destroy)).subscribe({
        next: value => {
          if (this.projectName() !== project) return;
          this.show({ ...value, canEdit: true });
          this.saving.set(false);
          this.message.set('Deploy settings saved.');
        },
        error: (error: unknown) => {
          if (this.projectName() !== project) return;
          this.saving.set(false);
          this.error.set(serverMessage(error) ?? 'Deploy settings could not be saved.');
        },
      });
  }

  private show(settings: DeploySettings): void {
    this.settings.set(settings);
    this.scope.set(settings.quickScope ?? 'interface');
    this.pickedClass.set(null);
    this.pickedReleaseBy.set(null);
  }

  private url(project: string): string {
    return `/api/projects/${encodeURIComponent(project)}/deploy/settings`;
  }
}
