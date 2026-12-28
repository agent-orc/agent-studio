import { ChangeDetectionStrategy, Component, DestroyRef, HostListener, computed, effect, inject, input, output, signal, untracked, viewChild } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { catchError, forkJoin, map, of, switchMap } from 'rxjs';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { ProjectBasicsFormComponent } from '../../../../components/project-basics-form';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import {
  PROJECT_COLOR_SWATCHES,
  projectBasicsAreValid,
  projectRepositoryUrl,
  validateProjectBasics,
  type ProjectBasicsValue,
} from '../../../../models/project-basics.model';
import { CLI_TYPES, type CliType, type RegistryProjectSummary, type RegistryWorkspaceListItem } from '../../../../models/task.model';
import { CliCatalogStore } from '../../../cli';
import { NotificationService } from '@studio/ui/services/notification.service';
import { ProjectLookupService } from '../../../../services/project-lookup.service';
import { TaskService } from '../../../../services/task.service';
// Service-only direct import avoids the Project Hub <-> shell component cycle.
import { WorkspaceManagerService } from '../../../../core/workspace/workspace-manager.service';
import { ProjectOverlaysService } from '../../state/project-overlays.service';
import { ProjectRepositoryCardComponent, type RepositorySaveFailure } from '../project-repository-card/project-repository-card';
import { ServerCheckoutStore, serverCheckoutMissing } from '../../../server-checkout';
import { copyTextToClipboard } from '../../../../services/clipboard.util';

interface CheckoutStatus {
  status: string;
  branch: string;
  behind: number;
  dirtyFiles: string[];
  lockFile: string | null;
  reason: string | null;
}

const CHECKOUT_TONES: Record<string, StatusTone> = {
  behind: 'warning',
  diverged: 'warning',
  'missing-branch': 'danger',
  error: 'danger',
  'up-to-date': 'success',
  'fast-forwarded': 'success',
};

/** Tone of the observed checkout sync state; an unknown state is neutral. */
export function checkoutStatusTone(status: string): StatusTone {
  return CHECKOUT_TONES[status] ?? 'neutral';
}

@Component({
  selector: 'app-project-basics-card',
  standalone: true,
  imports: [ProjectBasicsFormComponent, SettingRowComponent, PendingButtonDirective, ProjectRepositoryCardComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './project-basics-card.component.html',
  styleUrl: './project-basics-card.component.scss',
})
export class ProjectBasicsCardComponent {
  readonly topic = input.required<'general' | 'repository' | 'agents'>();
  readonly projectName = input.required<string>();
  /** The first setup step the settings page still misses. */
  readonly nextStep = input<string | null>(null);
  /** The registered checkout folder is not on the server any more. */
  readonly checkoutFolderMissing = input(false);
  readonly saved = output<void>();
  readonly repository = viewChild(ProjectRepositoryCardComponent);
  readonly repositoryDirty = computed(() => !!this.repository()?.changes().length);

  private readonly tasks = inject(TaskService);
  private readonly http = inject(HttpClient);
  private readonly catalog = inject(CliCatalogStore);
  private readonly notifications = inject(NotificationService);
  private readonly lookup = inject(ProjectLookupService);
  private readonly manager = inject(WorkspaceManagerService);
  private readonly overlays = inject(ProjectOverlaysService);
  private readonly serverCheckout = inject(ServerCheckoutStore);
  private readonly destroyRef = inject(DestroyRef);
  private checkoutRequestVersion = 0;

  @HostListener('window:beforeunload', ['$event'])
  warnBeforeUnload(event: BeforeUnloadEvent): void {
    if (this.saving()) event.preventDefault();
  }

  readonly workspaces = signal<readonly RegistryWorkspaceListItem[]>([]);
  readonly project = signal<RegistryProjectSummary | null>(null);
  readonly loading = signal(true);
  /** True until the last write of a save has finished. */
  readonly saving = signal(false);
  readonly loadError = signal<string | null>(null);
  readonly saveError = signal<string | null>(null);
  readonly savedMessage = signal<string | null>(null);
  readonly checkout = signal<CheckoutStatus | null>(null);
  readonly syncingCheckout = signal(false);
  readonly switchingCheckout = signal(false);
  readonly checkoutTone = checkoutStatusTone;
  /** A checkout state the user should see; a current checkout needs no row. */
  readonly checkoutNotice = computed(() => {
    const checkout = this.checkout();
    return checkout && !['up-to-date', 'fast-forwarded', 'switched'].includes(checkout.status) ? checkout : null;
  });

  readonly workspaceId = signal('');
  readonly displayName = signal('');
  readonly shortCode = signal('');
  readonly color = signal<string>(PROJECT_COLOR_SWATCHES[0]);
  readonly subfolder = signal('');
  readonly repositoryUrl = signal('');
  readonly remoteExecutionLocation = signal<string | null>(null);
  readonly agentOverrideEnabled = signal(false);
  readonly cliDefault = signal<CliType>('claude');
  readonly modelDefault = signal('');

  readonly allProjects = computed(() => this.workspaces().flatMap((workspace) => workspace.projects));
  readonly models = computed(() => this.catalog.modelsFor(this.cliDefault()));
  readonly value = computed<ProjectBasicsValue>(() => ({
    workspaceId: this.workspaceId(),
    displayName: this.displayName(),
    shortCode: this.shortCode(),
    color: this.color(),
    repositoryPath: '',
    subfolder: this.subfolder(),
    repositoryUrl: this.repositoryUrl(),
    agentOverrideEnabled: this.agentOverrideEnabled(),
    cliDefault: this.cliDefault(),
    modelDefault: this.modelDefault(),
  }));
  readonly validation = computed(() => validateProjectBasics(this.value(), {
    workspaces: this.workspaces(),
    projects: this.allProjects(),
    currentProjectId: this.project()?.id,
  }));
  readonly validationValid = computed(() => projectBasicsAreValid(this.validation()));
  readonly changedFields = computed(() => {
    const project = this.project();
    if (!project) return [];
    const value = this.value();
    return [
      ...(value.workspaceId.trim() !== project.workspaceId ? ['Workspace'] : []),
      ...(value.displayName.trim() !== project.displayName ? ['Display name'] : []),
      ...(value.shortCode.trim().toUpperCase() !== project.shortCode ? ['Short code'] : []),
      ...(value.color !== (project.color ?? PROJECT_COLOR_SWATCHES[0]) ? ['Project color'] : []),
      ...(value.subfolder.trim() !== (project.repositorySubfolder ?? '') ? ['Subfolder in the repository'] : []),
      ...(value.repositoryUrl.trim() !== projectRepositoryUrl(project) ? ['Repository URL'] : []),
      ...(value.agentOverrideEnabled !== !!project.cliDefault ||
        (value.agentOverrideEnabled && (value.cliDefault !== project.cliDefault ||
          value.modelDefault.trim() !== (project.modelDefault ?? ''))) ? ['Default coding agent'] : []),
    ];
  });
  readonly dirty = computed(() => this.changedFields().length > 0);
  readonly pageChanges = computed(() => [
    ...this.changedFields(),
    ...(this.repository()?.changes() ?? []),
  ]);
  readonly canSave = computed(() =>
    !this.loading() && !this.saving() && (this.dirty() ? this.validationValid() : this.repositoryDirty()),
  );
  readonly remoteRepositoryWarning = computed(() =>
    !!this.remoteExecutionLocation()
    && this.remoteExecutionLocation()!.toLowerCase() !== 'local'
    && !this.repositoryUrl().trim(),
  );

  /** Where the code lies, read-only: Studio chooses the folder (AGT-5514). */
  readonly checkoutState = computed<{ tone: StatusTone; label: string; hint: string; path: string | null } | null>(() => {
    const project = this.project();
    if (!project) return null;
    const view = this.serverCheckout.viewFor(project);
    const path = project.repositoryPath?.trim() || view?.path || null;
    if (path && this.checkoutFolderMissing()) return { tone: 'danger', label: 'Folder not found', path,
      hint: 'The folder of this checkout is no longer on the server. Restore it there; Studio does not replace a registered folder.' };
    if (path) return { tone: 'success', label: 'On the server', path, hint: 'Studio keeps the code of this project in this folder.' };
    if (view?.state === 'running') return { tone: view.tone, label: view.headline, hint: view.detail, path };
    if (serverCheckoutMissing(project)) return { tone: view?.tone ?? 'warning', label: view?.headline ?? 'No server checkout', path,
      hint: view ? 'Create it at the top of this page. Studio chooses the folder.' : 'The Owner creates it here. Studio chooses the folder.' };
    return { tone: 'neutral', label: 'No repository yet', path,
      hint: 'Add the repository URL. Studio then copies the code and chooses the folder.' };
  });
  /** A working directory set through the API that the subfolder field cannot show. */
  readonly outsideDirectory = computed(() => {
    const project = this.project();
    const root = project?.rootPath?.trim();
    return root && root !== project?.repositoryPath?.trim() && !project?.repositorySubfolder ? root : null;
  });
  /** The registry entry is newer than the page's setup list right after a save, so it is asked first. */
  readonly missingStep = computed(() => {
    const project = this.project();
    if (!project) return null;
    if (!projectRepositoryUrl(project).trim()) return 'Repository URL';
    if (serverCheckoutMissing(project)) return 'Server checkout';
    const next = this.nextStep();
    return next === 'Repository URL' || next === 'Server checkout' ? null : next;
  });
  readonly pathCopied = signal(false);

  constructor() {
    effect(() => this.load(this.projectName()));
    // AGT-3809: a created server checkout fills the read-only path.
    effect(() => {
      const project = this.project();
      const status = project ? this.serverCheckout.statusFor(project.id) : null;
      if (project && status?.state === 'ready' && status.repositoryPath
          && status.repositoryPath !== project.repositoryPath
          && !this.dirty() && !this.repositoryDirty() && !this.saving())
        untracked(() => this.load(project.displayName));
    });
    effect(() => {
      const cli = this.cliDefault();
      this.catalog.ensure(cli).subscribe({ error: () => void 0 });
    });
  }

  async copyPath(path: string): Promise<void> {
    this.pathCopied.set(await copyTextToClipboard(path));
  }

  syncCheckout(): void {
    const name = this.project()?.displayName;
    if (!name || this.syncingCheckout()) return;
    this.syncingCheckout.set(true);
    const version = ++this.checkoutRequestVersion;
    this.http.post<CheckoutStatus>(`/api/projects/${encodeURIComponent(name)}/checkout/sync`, {}).subscribe({
      next: (status) => {
        if (version === this.checkoutRequestVersion) this.checkout.set(status);
        this.syncingCheckout.set(false);
      },
      error: () => {
        if (version === this.checkoutRequestVersion)
          this.checkout.set({ status: 'error', branch: this.checkout()?.branch ?? '', behind: 0,
            dirtyFiles: [], lockFile: null, reason: 'Could not sync the checkout.' });
        this.syncingCheckout.set(false);
      },
    });
  }

  switchCheckout(): void {
    const name = this.project()?.displayName;
    if (!name || this.switchingCheckout()) return;
    this.switchingCheckout.set(true);
    const version = ++this.checkoutRequestVersion;
    this.http.post<CheckoutStatus>(`/api/projects/${encodeURIComponent(name)}/checkout/switch`, {}).subscribe({
      next: status => {
        if (version === this.checkoutRequestVersion) this.checkout.set(status);
        this.switchingCheckout.set(false);
      },
      error: () => {
        if (version === this.checkoutRequestVersion)
          this.checkout.set({ status: 'error', branch: this.checkout()?.branch ?? '', behind: 0,
            dirtyFiles: [], lockFile: null, reason: 'Could not switch the checkout.' });
        this.switchingCheckout.set(false);
      },
    });
  }

  private loadCheckout(project: RegistryProjectSummary): void {
    this.checkout.set(null);
    const version = ++this.checkoutRequestVersion;
    if (serverCheckoutMissing(project) || (!project.repositoryPath?.trim() && !project.rootPath?.trim())) return;
    this.http.get<CheckoutStatus>(`/api/projects/${encodeURIComponent(project.displayName)}/checkout/status`).subscribe({
      next: (status) => {
        if (version === this.checkoutRequestVersion) this.checkout.set(status);
      },
      error: () => void 0,
    });
  }

  save(): void {
    const project = this.project();
    if (!project || !this.canSave()) return;
    // The repository values are written after the registry entry. Hold on to the
    // card: a topic change while the first write runs must not drop the second.
    const repository = this.repository();
    const saveRepository = () => repository?.saveChanges() ?? of(null);
    this.saving.set(true);
    this.saveError.set(null);
    this.savedMessage.set(null);
    if (!this.dirty()) {
      saveRepository().subscribe((failure) => {
        this.emitSaved();
        this.finishSave('Repository settings saved.', this.missingStep()
          ? 'Repository settings saved.' : 'Repository settings saved. Recheck readiness to confirm.', failure, repository);
      });
      return;
    }
    const value = this.value();
    const subfolder = value.subfolder.trim();
    const renamed = value.displayName.trim() !== project.displayName;
    // The checkout path is never sent, and the subfolder only when it changed: a project keeps the folders it has.
    const subfolderChanged = subfolder !== (project.repositorySubfolder ?? '');
    this.tasks.updateRegistryProject(project.id, {
      workspaceId: value.workspaceId.trim(),
      displayName: value.displayName.trim(),
      shortCode: value.shortCode.trim().toUpperCase(),
      color: value.color,
      ...(subfolderChanged ? subfolder ? { repositorySubfolder: subfolder } : { clearRepositorySubfolder: true } : {}),
      repositoryUrl: value.repositoryUrl.trim() || undefined,
      clearRepositoryUrl: !value.repositoryUrl.trim(),
      cliDefault: value.agentOverrideEnabled ? value.cliDefault : undefined,
      clearCliDefault: !value.agentOverrideEnabled,
      modelDefault: value.agentOverrideEnabled && value.modelDefault.trim() ? value.modelDefault.trim() : undefined,
      clearModelDefault: !value.agentOverrideEnabled || !value.modelDefault.trim(),
    }).pipe(
      switchMap((updated) => {
        this.applyUpdate(project, updated);
        return saveRepository().pipe(map((failure) => ({ updated, failure })));
      }),
    ).subscribe({
      next: ({ updated, failure }) => {
        const runningCards = updated.configurationAppliesAfterJobIds ?? [];
        this.finishSave('Project basics saved.', runningCards.length
          ? `Saved. Changes apply after ${runningCards.join(', ')} ${runningCards.length === 1 ? 'finishes' : 'finish'} running.`
          : renamed || subfolderChanged
            ? 'Saved. Changes are active for the next pickup.'
            : 'Project basics saved.', failure, repository);
      },
      error: (error) => {
        this.saving.set(false);
        this.reportSaveError(formatUpdateError(error));
      },
    });
  }

  private applyUpdate(previous: RegistryProjectSummary, updated: RegistryProjectSummary): void {
    this.seed(updated);
    this.serverCheckout.load(updated.id);
    if (updated.displayName !== previous.displayName) {
      this.manager.notifyProjectRenamed(previous.displayName, updated.displayName);
      this.overlays.renameOpenProjectShell(updated.displayName);
    } else {
      this.manager.notifyRegistryChanged();
      this.emitSaved();
    }
    this.refreshRegistry();
  }

  /** A save can end after the person left the topic; the page it would refresh is gone then. */
  private emitSaved(): void {
    if (!this.destroyRef.destroyed) this.saved.emit();
  }

  /** Runs after the last write, so a success message never precedes a refused field. */
  private finishSave(toast: string, message: string, failure: RepositorySaveFailure | null,
    repository: ProjectRepositoryCardComponent | undefined): void {
    this.saving.set(false);
    if (!failure) {
      this.savedMessage.set(message);
      const next = this.missingStep();
      this.notifications.success(next ? `${toast} Next step: ${next}.` : toast);
      return;
    }
    const later = repository?.changes().filter((field) => field !== failure.field) ?? [];
    this.reportSaveError([
      `${failure.field} was not saved: ${failure.detail}`,
      ...(later.length ? [`Also not saved: ${later.join(', ')}.`] : []),
    ].join(' '));
  }

  /** The message stands beside the save button; after a topic change only a toast can show it. */
  private reportSaveError(message: string): void {
    this.saveError.set(message);
    if (this.destroyRef.destroyed) this.notifications.error(message);
  }

  private load(projectName: string): void {
    this.loading.set(true);
    this.loadError.set(null);
    forkJoin({
      workspaces: this.tasks.getRegistryWorkspaces({ includeArchived: true }),
      settings: this.tasks.getAllProjectSettings().pipe(catchError(() => of({}))),
    }).subscribe({
      next: ({ workspaces, settings }) => {
        this.workspaces.set(workspaces ?? []);
        this.lookup.setWorkspaces(workspaces ?? []);
        const display = this.lookup.getProjectDisplay(projectName);
        const project = (workspaces ?? []).flatMap((workspace) => workspace.projects).find((item) =>
          item.id === display.id || item.displayName.toLowerCase() === projectName.toLowerCase(),
        );
        if (!project) {
          this.loading.set(false);
          this.loadError.set('Project basics could not be resolved from the registry.');
          return;
        }
        const projectSettings = Object.entries(settings).find(([name]) =>
          name.toLowerCase() === project.displayName.toLowerCase(),
        )?.[1];
        this.remoteExecutionLocation.set(projectSettings?.executionLocation ?? null);
        this.seed(project);
        this.loadCheckout(project);
        this.loading.set(false);
      },
      error: () => {
        this.loading.set(false);
        this.loadError.set('Project basics could not be loaded.');
      },
    });
  }

  private refreshRegistry(): void {
    this.tasks.getRegistryWorkspaces({ includeArchived: true }).subscribe({
      next: (workspaces) => {
        this.workspaces.set(workspaces ?? []);
        this.lookup.setWorkspaces(workspaces ?? []);
      },
      error: () => void 0,
    });
  }

  discard(): void {
    this.repository()?.discard();
    const project = this.project();
    if (project) this.seed(project);
    this.saveError.set(null);
    this.savedMessage.set(null);
  }

  private seed(project: RegistryProjectSummary): void {
    this.project.set(project);
    this.workspaceId.set(project.workspaceId);
    this.displayName.set(project.displayName);
    this.shortCode.set(project.shortCode);
    this.color.set(project.color ?? PROJECT_COLOR_SWATCHES[0]);
    this.subfolder.set(project.repositorySubfolder ?? '');
    this.repositoryUrl.set(projectRepositoryUrl(project));
    const cli = project.cliDefault && (CLI_TYPES as readonly string[]).includes(project.cliDefault)
      ? project.cliDefault as CliType
      : 'claude';
    this.agentOverrideEnabled.set(!!project.cliDefault);
    this.cliDefault.set(cli);
    this.modelDefault.set(project.modelDefault ?? '');
  }
}

function formatUpdateError(error: unknown): string {
  if (error instanceof HttpErrorResponse) {
    const body = error.error as { error?: string } | null;
    if (body?.error) return body.error;
    if (error.status === 0) return 'Backend unreachable. No changes were saved.';
    return `Save failed (HTTP ${error.status}).`;
  }
  return 'Project basics could not be saved.';
}
