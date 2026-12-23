import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import type { Observable } from 'rxjs';
import { HttpErrorResponse } from '@angular/common/http';
import { AuthSessionState } from '../../../../services/auth.service';
import { AUTONOMY_STOPS } from '../../../../models/autonomy-stops';
import { WorkspaceOrchestratorSettingsService, type WorkspaceOrchestratorSettings } from '../../../../services/workspace-orchestrator-settings.service';
import { TaskService } from '../../../../services/task.service';
import type { RegistryWorkspaceListItem } from '../../../../models/task.model';

@Component({
  selector: 'app-workspace-orchestrator-defaults',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './workspace-orchestrator-defaults.component.html',
  styleUrl: './workspace-orchestrator-defaults.component.scss',
})
export class WorkspaceOrchestratorDefaultsComponent {
  readonly workspaces = input.required<readonly RegistryWorkspaceListItem[]>();
  private readonly api = inject(WorkspaceOrchestratorSettingsService);
  private readonly tasks = inject(TaskService);
  private readonly auth = inject(AuthSessionState);
  readonly selected = signal('');
  readonly workspaceId = computed(() => this.selected() || this.workspaces().find(ws => ws.isDefault)?.id || this.workspaces()[0]?.id || '');
  readonly settings = signal<WorkspaceOrchestratorSettings | null>(null);
  readonly saving = signal(false);
  readonly message = signal('');
  readonly stops = AUTONOMY_STOPS;
  readonly permissionRefused = signal(false);
  readonly locked = computed(() => {
    const status = this.auth.status();
    return this.permissionRefused() || status?.profile === 'public-demo-readonly' ||
      (status?.profile === 'networked' && (status.user?.role === 'viewer' || status.user?.role === 'contributor'));
  });
  private readonly catalogModels = signal<readonly { id: string; label: string }[]>([]);
  readonly models = computed(() => {
    const models = this.catalogModels();
    const current = this.settings()?.orchestratorModel;
    return current && !models.some(model => model.id === current)
      ? [{ id: current, label: current }, ...models]
      : models;
  });

  constructor() {
    this.tasks.getCliModelCatalog('claude').subscribe({
      next: catalog => this.catalogModels.set(catalog.models.filter(model => model.available !== false)),
      error: () => void 0,
    });
    effect(onCleanup => {
      const id = this.workspaceId();
      this.settings.set(null);
      this.permissionRefused.set(false);
      this.message.set('');
      if (!id) return;
      const request = this.api.get(id).subscribe({
        next: value => this.settings.set(value),
        error: () => this.message.set('Could not load workspace defaults.'),
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  saveModel(control: HTMLSelectElement): void {
    this.save(this.api.setModel(this.workspaceId(), control.value || null), control, this.settings()?.orchestratorModel ?? '');
  }

  saveAutonomy(control: HTMLSelectElement): void {
    const level = Number(control.value);
    this.save(this.api.setAutonomy(this.workspaceId(), level < 0 ? null : level), control, String(this.settings()?.autonomyLevel ?? -1));
  }

  private save(request: Observable<Partial<WorkspaceOrchestratorSettings>>, control: HTMLSelectElement, previous: string): void {
    if (this.saving() || this.locked()) return;
    this.saving.set(true);
    this.message.set('');
    request.subscribe({
      next: value => {
        this.settings.update(current => current ? { ...current, ...value } : null);
        this.message.set('Workspace default saved.');
        this.saving.set(false);
      },
      error: (error: HttpErrorResponse) => {
        control.value = previous;
        if (error.status === 403) this.permissionRefused.set(true);
        this.message.set('Could not save workspace default.');
        this.saving.set(false);
      },
    });
  }
}
