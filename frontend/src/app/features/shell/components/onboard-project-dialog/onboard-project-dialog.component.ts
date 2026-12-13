import { ChangeDetectionStrategy, Component, computed, effect, inject, signal, untracked, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { HttpErrorResponse } from '@angular/common/http';
import { HttpClient } from '@angular/common/http';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { ProjectBasicsFormComponent } from '../../../../components/project-basics-form';
import type { CliType, RegistryWorkspaceListItem } from '../../../../models/task.model';
import {
  PROJECT_COLOR_SWATCHES,
  projectBasicsAreValid,
  validateProjectBasics,
  type ProjectBasicsValue,
} from '../../../../models/project-basics.model';
import { TaskService } from '../../../../services/task.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import { CliCatalogStore } from '../../../cli';
import { WorkspaceManagerService } from '../../../../core/workspace/workspace-manager.service';
import { RemoteHostsService, codingLocationUnavailableReason, type RemoteHost } from '../../../remote-hosts';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { ServerCheckoutStore } from '../../../server-checkout';

@Component({
  selector: 'app-onboard-project-dialog',
  standalone: true,
  imports: [FormsModule, DialogComponent, ProjectBasicsFormComponent, PendingButtonDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './onboard-project-dialog.component.html',
  styleUrl: './onboard-project-dialog.component.scss',
})
export class OnboardProjectDialogComponent {
  readonly manager = inject(WorkspaceManagerService);
  private readonly tabs = inject(StudioTabStateService);
  private readonly tasks = inject(TaskService);
  private readonly http = inject(HttpClient);
  private readonly notifications = inject(NotificationService);
  private readonly catalog = inject(CliCatalogStore);
  readonly hostRegistry = inject(RemoteHostsService);
  private readonly serverCheckout = inject(ServerCheckoutStore);

  readonly standaloneRegistry = this.tasks.standaloneRegistry;
  readonly integrationRef = signal('main');
  private registrationId = '';
  readonly workspaceId = signal('');
  readonly displayName = signal('');
  readonly shortCode = signal('');
  readonly cliDefault = signal<CliType>('claude');
  readonly modelDefault = signal('');
  readonly color = signal<string>(PROJECT_COLOR_SWATCHES[0]);
  readonly repositoryPath = signal('');
  readonly rootPath = signal('');
  readonly repositoryUrl = signal('');
  readonly executionRunner = signal('');
  readonly localCodingAdmitted = signal(false);
  readonly executionCapabilityLoaded = signal(false);
  readonly availableRunners = computed(() => this.hostRegistry.hosts().filter(
    host => this.codingRunner(host) && host.status !== 'retired' && !this.runnerUnavailable(host)));

  codingRunner(host: RemoteHost): boolean {
    return host.role === 'remote' && host.serviceRole === 'coding';
  }
  readonly codingNeedsRunner = computed(() => !this.localCodingAdmitted()
    && (this.repositoryMode() === 'create' || !!this.repositoryPath().trim() || !!this.rootPath().trim()));
  readonly repositoryMode = signal<'existing' | 'create'>('existing');
  readonly repositoryOwner = signal('');
  readonly repositoryName = signal('');
  readonly repositoryVisibility = signal<'public' | 'private'>('private');
  readonly repositoryTemplate = signal<'static-web' | 'container-service'>('static-web');
  readonly submitting = signal(false);
  readonly errorMsg = signal<string | null>(null);
  readonly registryWorkspaces = signal<readonly RegistryWorkspaceListItem[]>([]);
  /** AGT-3809: a local URL project gets its server checkout in the create flow. */
  readonly createCheckout = signal(true);
  readonly offerCheckout = computed(() => !this.standaloneRegistry() && this.serverCheckout.enabled() && this.repositoryMode() === 'existing'
    && !!this.repositoryUrl().trim() && !this.repositoryPath().trim());

  private readonly form = viewChild(ProjectBasicsFormComponent);

  readonly currentWorkspaceName = computed(() => {
    const workspace = this.registryWorkspaces().find((item) => item.id === this.workspaceId());
    return (workspace?.displayName ?? this.workspaceId()) || 'Workspace';
  });

  readonly allProjects = computed(() => this.registryWorkspaces().flatMap((workspace) => workspace.projects));
  readonly models = computed(() => this.catalog.modelsFor(this.cliDefault()));
  readonly formValue = computed<ProjectBasicsValue>(() => ({
    workspaceId: this.workspaceId(),
    displayName: this.displayName(),
    shortCode: this.shortCode(),
    color: this.color(),
    repositoryPath: this.repositoryPath(),
    rootPath: this.rootPath(),
    repositoryUrl: this.repositoryUrl(),
    agentOverrideEnabled: true,
    cliDefault: this.cliDefault(),
    modelDefault: this.modelDefault(),
  }));
  readonly validation = computed(() => validateProjectBasics(this.formValue(), {
    registration: this.standaloneRegistry(),
    workspaces: this.registryWorkspaces(),
    projects: this.allProjects(),
  }));
  readonly canSubmit = computed(() =>
    !this.submitting()
    && this.executionCapabilityLoaded()
    && (!this.standaloneRegistry() || !!this.integrationRef().trim())
    && (this.executionRunner() === 'local'
      ? this.localCodingAdmitted()
      : this.availableRunners().some(host => host.id === this.executionRunner()))
    && (this.repositoryMode() === 'existing'
      || (/^[A-Za-z0-9][A-Za-z0-9-]*$/.test(this.repositoryOwner().trim())
        && /^[A-Za-z0-9_.-]{1,100}$/.test(this.repositoryName().trim())))
    && projectBasicsAreValid(this.validation()),
  );

  constructor() {
    effect(() => {
      if (!this.manager.onboardProjectOpen()) return;
      const workspaceId = this.manager.onboardWorkspaceId() ?? '';
      // Opening reads and writes other signals (the host registry reloads its
      // own host list). Tracking them re-ran this effect on every host load and
      // never rendered the dialog.
      untracked(() => this.initialize(workspaceId));
    });
    effect(() => {
      if (this.manager.onboardProjectOpen() && this.executionCapabilityLoaded()
          && !this.localCodingAdmitted() && !this.executionRunner()) {
        const first = this.availableRunners()[0];
        if (first) this.executionRunner.set(first.id);
      }
    });
    effect(() => {
      const cli = this.cliDefault();
      this.catalog.ensure(cli).subscribe({ error: () => void 0 });
      const first = this.catalog.modelsFor(cli)[0]?.id ?? '';
      if (!this.modelDefault()) this.modelDefault.set(first);
    });
  }

  private initialize(workspaceId: string): void {
    this.reset(workspaceId);
    this.tasks.getRegistryWorkspaces({ includeArchived: true }).subscribe({
      next: (list) => {
        this.registryWorkspaces.set(list ?? []);
        if (!this.workspaceId() && list?.length) this.workspaceId.set(list[0].id);
      },
      error: () => this.errorMsg.set('Workspaces could not be loaded. Try opening this dialog again.'),
    });
    this.catalog.ensure('claude').subscribe({ error: () => void 0 });
    this.hostRegistry.ensureLoaded();
    if (this.standaloneRegistry()) {
      this.executionCapabilityLoaded.set(true);
    } else {
      this.http.get<{ localCodingAdmitted: boolean }>('/api/projects/execution-capability').subscribe({
        next: capability => {
          this.localCodingAdmitted.set(capability.localCodingAdmitted);
          this.executionCapabilityLoaded.set(true);
          if (capability.localCodingAdmitted && !this.executionRunner()) this.executionRunner.set('local');
        },
        error: () => {
          this.errorMsg.set('Execution capability could not be loaded. Try opening this dialog again.');
          this.executionCapabilityLoaded.set(false);
        },
      });
    }
    queueMicrotask(() => this.form()?.focusDisplayName());
  }

  createWorkspace(): void {
    this.manager.closeProjectOnboard();
    this.manager.openCreate();
  }

  onCancel(): void {
    if (!this.submitting()) this.manager.closeProjectOnboard();
  }

  runnerUnavailable(host: RemoteHost): boolean {
    return !!this.runnerUnavailableReason(host);
  }

  runnerUnavailableReason(host: RemoteHost): string {
    return codingLocationUnavailableReason(host, this.localCodingAdmitted());
  }

  runnerLabel(host: RemoteHost): string {
    const reason = this.runnerUnavailableReason(host);
    return reason ? `${host.name} (${reason})` : host.name;
  }

  setRepositoryMode(mode: 'existing' | 'create'): void {
    this.repositoryMode.set(mode);
    if (mode === 'create') {
      this.repositoryPath.set('');
      this.rootPath.set('');
      this.repositoryUrl.set('');
    }
  }

  onSubmit(): void {
    if (!this.canSubmit()) return;
    const value = this.formValue();
    const checkout = this.offerCheckout() && this.createCheckout();
    this.submitting.set(true);
    this.errorMsg.set(null);
    this.tasks.createRegistryProject({
      workspaceId: value.workspaceId.trim(),
      displayName: value.displayName.trim(),
      shortCode: value.shortCode.trim().toUpperCase(),
      cliDefault: value.cliDefault,
      modelDefault: value.modelDefault.trim() || null,
      color: value.color,
      repositoryPath: value.repositoryPath.trim() || undefined,
      rootPath: value.rootPath.trim() || undefined,
      repositoryUrl: value.repositoryUrl.trim() || undefined,
      createRepository: this.repositoryMode() === 'create' ? {
        owner: this.repositoryOwner().trim(),
        name: this.repositoryName().trim(),
        visibility: this.repositoryVisibility(),
        template: this.repositoryTemplate(),
      } : undefined,
      executionRunner: this.executionRunner() === 'local' ? undefined : this.executionRunner(),
    }, this.standaloneRegistry() ? { projectId: this.registrationId, integrationRef: this.integrationRef().trim() } : undefined).subscribe({
      next: (project) => {
        this.submitting.set(false);
        this.notifications.success(this.standaloneRegistry()
          ? `Project "${project.displayName}" created (${project.id}).`
          : `Project "${project.displayName}" created.`);
        if (checkout && !project.repositoryPath) {
          this.serverCheckout.startForNewProject(project.id);
        }
        this.manager.refreshAfterProjectCreate();
        this.tabs.open({ kind: 'hub', projectName: project.displayName, section: 'settings' });
      },
      error: (error) => {
        this.submitting.set(false);
        const message = formatError(error);
        this.errorMsg.set(message);
        this.notifications.error(`Could not create project: ${message}`);
      },
    });
  }

  private reset(workspaceId: string): void {
    this.registrationId = this.standaloneRegistry() ? 'prj_' + crypto.randomUUID() : '';
    this.integrationRef.set('main');
    this.workspaceId.set(workspaceId);
    this.displayName.set('');
    this.shortCode.set('');
    this.cliDefault.set('claude');
    this.modelDefault.set('');
    this.color.set(PROJECT_COLOR_SWATCHES[0]);
    this.repositoryPath.set('');
    this.rootPath.set('');
    this.repositoryUrl.set('');
    this.executionRunner.set('');
    this.localCodingAdmitted.set(false);
    this.executionCapabilityLoaded.set(false);
    this.repositoryMode.set('existing');
    this.repositoryOwner.set('');
    this.repositoryName.set('');
    this.repositoryVisibility.set('private');
    this.repositoryTemplate.set('static-web');
    this.errorMsg.set(null);
    this.createCheckout.set(true);
  }
}

function formatError(error: unknown): string {
  if (error instanceof HttpErrorResponse) {
    const body = error.error as { message?: string; error?: string } | null;
    if (body?.message) return body.message;
    if (body?.error) return body.error;
    if (error.status === 0) return 'Backend unreachable.';
    return `Create failed (HTTP ${error.status}).`;
  }
  return 'Create failed.';
}
