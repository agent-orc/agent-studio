import { ChangeDetectionStrategy, Component, Injector, afterNextRender, computed, effect, inject, output, signal, untracked, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { HttpClient } from '@angular/common/http';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { ProjectBasicsFormComponent } from '../../../../components/project-basics-form';
import { MoreOptionsComponent } from '../../../../components/more-options';
import type { SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { CLI_TYPES, type CliType, type RegistryWorkspaceListItem } from '../../../../models/task.model';
import {
  PROJECT_COLOR_SWATCHES,
  validateProjectBasics,
} from '../../../../models/project-basics.model';
import { TaskService } from '../../../../services/task.service';
import { CliCatalogStore } from '../../../cli';
import { WorkspaceManagerService } from '../../../../core/workspace/workspace-manager.service';
import { RemoteHostsService, codingLocationUnavailableReason, type RemoteHost } from '../../../remote-hosts';
import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { AuthSessionState } from '../../../../services/auth.service';
import { TeamTemplateApi } from '../../../../services/team-template-api';
import { templateLabel, versionKey, type TemplateEntry } from '../../../../models/team-template.model';
import { ClientDefaultsService } from '../../../../services/client-defaults.service';
import { cliTypeLabel } from '../../../../services/format.util';
import { OnboardRepositoryInputComponent, type RepositoryTemplate } from '../onboard-repository-input/onboard-repository-input.component';
import { OnboardProjectRunService, type FirstCardRequest, type OnboardRefusal, type OnboardRunner } from '../../services/onboard-project-run.service';
import { OnboardProjectProgressComponent } from '../onboard-project-progress/onboard-project-progress.component';
import {
  defaultExecutionLocation,
  findRepository,
  isBranchName,
  repositoryOptions,
  type OnboardStepKey,
  type ReachableRepositories,
  type RepositoryChoice,
} from './onboard-project.model';

const FIELD = 'onboard-project-';

@Component({
  selector: 'app-onboard-project-dialog',
  standalone: true,
  imports: [FormsModule, DialogComponent, MoreOptionsComponent, ProjectBasicsFormComponent, PendingButtonDirective,
    OwnerStepUpComponent, OnboardRepositoryInputComponent, OnboardProjectProgressComponent],
  providers: [OnboardProjectRunService],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './onboard-project-dialog.component.html',
  styleUrl: './onboard-project-dialog.component.scss',
})
export class OnboardProjectDialogComponent {
  readonly manager = inject(WorkspaceManagerService);
  readonly run = inject(OnboardProjectRunService);
  private readonly tasks = inject(TaskService);
  private readonly http = inject(HttpClient);
  private readonly catalog = inject(CliCatalogStore);
  readonly hostRegistry = inject(RemoteHostsService);
  private readonly auth = inject(AuthSessionState);
  private readonly teamCatalog = inject(TeamTemplateApi);
  private readonly clientDefaults = inject(ClientDefaultsService);
  private readonly injector = inject(Injector);
  /** The app root opens the card form for it. */
  readonly firstCard = output<FirstCardRequest>();

  readonly standaloneRegistry = this.tasks.standaloneRegistry;
  private registrationId = '';
  readonly workspaceId = signal('');
  readonly displayName = signal('');
  readonly shortCode = signal('');
  readonly cliDefault = signal<CliType>('claude');
  readonly modelDefault = signal('');
  private agentChosen = false;
  readonly color = signal<string>(PROJECT_COLOR_SWATCHES[0]);
  readonly subfolder = signal('');
  readonly branch = signal('');

  readonly repositoryChoice = signal<RepositoryChoice>('url');
  readonly repositoryUrl = signal('');
  readonly repositoryFolder = signal('');
  readonly repositoryOwner = signal('');
  readonly repositoryName = signal('');
  readonly repositoryVisibility = signal<'public' | 'private'>('private');
  readonly repositoryTemplate = signal<RepositoryTemplate>('static-web');
  readonly reachable = signal<ReachableRepositories | null>(null);
  /** The server lets only the Owner of a networked Studio connect a repository. */
  readonly canConnectRepository = computed(() =>
    this.auth.status()?.profile !== 'networked' || this.auth.status()?.user?.role === 'owner');
  readonly repositoryChoices = computed<SegmentedOption<RepositoryChoice>[]>(() => this.standaloneRegistry() ? [] : [
    { value: 'url', label: 'Existing', testid: 'onboard-project-repository-choice-url' },
    { value: 'create', label: 'Create new', testid: 'onboard-project-repository-choice-create' },
    ...(this.auth.status()?.profile === 'local'
      ? [{ value: 'folder' as const, label: 'Use a folder on this computer', testid: 'onboard-project-repository-choice-folder' }] : []),
  ]);
  readonly repositories = computed(() => {
    const reachable = this.reachable();
    return reachable?.connected ? repositoryOptions(reachable, this.allProjects()) : null;
  });
  readonly selectedRepository = computed(() => findRepository(this.repositories() ?? [], this.repositoryUrl()));
  /** The URL that is sent: a typed name of the list stands for its repository. */
  readonly effectiveUrl = computed(() => this.repositoryChoice() === 'create' ? ''
    : this.selectedRepository()?.cloneUrl ?? this.repositoryUrl().trim());
  readonly hasRepository = computed(() => this.repositoryChoice() !== 'url' || !!this.effectiveUrl());

  private readonly projectSettings = signal<Record<string, { executionLocation?: string | null }>>({});
  private readonly runnerChoice = signal('');
  readonly localCodingAdmitted = signal(false);
  readonly executionCapabilityLoaded = signal(false);
  readonly codingRunners = computed(() => this.hostRegistry.hosts().filter(host =>
    host.role === 'remote' && host.serviceRole === 'coding' && host.status !== 'retired'));
  readonly availableRunners = computed(() => this.codingRunners().filter(host => !this.runnerUnavailableReason(host)));
  /** Chosen here, else what the workspace or the installation uses. */
  readonly executionRunner = computed(() => this.runnerChoice() || defaultExecutionLocation({
    available: [...(this.localCodingAdmitted() ? ['local'] : []), ...this.availableRunners().map(host => host.id)],
    workspaceProjects: (this.registryWorkspaces().find(item => item.id === this.workspaceId())?.projects ?? []).map(project => project.displayName),
    settings: this.projectSettings(),
  }));

  readonly moreOpen = signal(false);
  readonly showValidation = signal(false);
  private readonly repositoryTouched = signal(false);
  readonly errorMsg = signal<string | null>(null);
  readonly registryWorkspaces = signal<readonly RegistryWorkspaceListItem[]>([]);
  protected readonly canPlaceTeam = computed(() => !this.standaloneRegistry() && this.auth.status()?.user?.role === 'owner');
  protected readonly teamTemplates = signal<TemplateEntry[]>([]);
  protected readonly templateKey = signal('');
  protected readonly templateLoad = signal<'loading' | 'failed' | null>(null);
  private readonly templateReload = signal(0);
  protected readonly selectedTemplate = computed(() => this.teamTemplates().find(entry => versionKey(entry) === this.templateKey()));
  protected readonly templateLabel = templateLabel;
  protected readonly versionKey = versionKey;
  private readonly form = viewChild(ProjectBasicsFormComponent);

  readonly allProjects = computed(() => this.registryWorkspaces().flatMap((workspace) => workspace.projects));
  readonly models = computed(() => this.catalog.modelsFor(this.cliDefault()));
  readonly validation = computed(() => validateProjectBasics({
    workspaceId: this.workspaceId(),
    displayName: this.displayName(),
    shortCode: this.shortCode(),
    color: this.color(),
    repositoryPath: this.repositoryChoice() === 'folder' ? this.repositoryFolder() : '',
    subfolder: this.subfolder(),
    repositoryUrl: this.effectiveUrl(),
    agentOverrideEnabled: true,
    cliDefault: this.cliDefault(),
    modelDefault: this.modelDefault(),
  }, {
    registration: this.standaloneRegistry(),
    workspaces: this.registryWorkspaces(),
    projects: this.allProjects(),
  }));
  /** The first problem of the repository input, with the field that solves it. */
  readonly repositoryIssue = computed<{ field: string; message: string } | null>(() => {
    if (!this.canConnectRepository()) return null;
    const errors = this.validation();
    switch (this.repositoryChoice()) {
      case 'create':
        if (!/^[A-Za-z0-9][A-Za-z0-9-]*$/.test(this.repositoryOwner().trim()))
          return { field: 'repository-owner', message: 'Enter the GitHub user or organization that gets the new repository.' };
        if (!/^[A-Za-z0-9_.-]{1,100}$/.test(this.repositoryName().trim()))
          return { field: 'repository-name', message: 'Enter a repository name of letters, numbers, dots, dashes or underscores.' };
        return null;
      case 'folder':
        if (!this.repositoryFolder().trim() || errors.repositoryPath)
          return { field: 'repository-folder', message: errors.repositoryPath ?? 'Enter the folder of your checkout.' };
        if (errors.repositoryUrl) return { field: 'repository-folder-url', message: errors.repositoryUrl };
        return !this.effectiveUrl() && this.executionRunner() && this.executionRunner() !== 'local'
          ? { field: 'repository-folder-url', message: 'The chosen runner works on another computer and needs the repository URL.' } : null;
      default:
        return errors.repositoryUrl ? { field: 'repository-url', message: this.repositories()
          ? 'Choose a repository from the list or enter its http or https URL.' : errors.repositoryUrl } : null;
    }
  });
  readonly repositoryError = computed(() => this.showValidation() || this.repositoryTouched() ? this.repositoryIssue()?.message ?? null : null);
  readonly repositoryHint = computed(() => this.standaloneRegistry() ? 'The Git origin without credentials.'
    : this.repositoryChoice() === 'url' ? 'Studio copies the code and chooses the folder. Leave it empty for a board without code.'
      : this.repositoryChoice() === 'create' ? 'Studio creates it on GitHub and copies it.' : 'Studio works in this folder and does not make its own copy.');
  readonly branchError = computed(() => !this.branch().trim() || isBranchName(this.branch().trim()) ? null : 'Enter a valid Git branch name.');
  readonly runnerError = computed(() => {
    const runner = this.executionRunner();
    if (runner === 'local' ? this.localCodingAdmitted() : this.availableRunners().some(host => host.id === runner)) return null;
    return runner ? 'This runner does not take coding work now. Choose another one.'
      : 'No coding runner is ready. Start a runner host, then choose it here.';
  });
  readonly defaultBranch = computed(() => this.selectedRepository()?.defaultBranch ?? (this.standaloneRegistry() ? 'main' : null));
  readonly moreSummary = computed(() => [
    ...(this.repositoryChoice() !== 'create' && this.hasRepository() ? [this.branch().trim() || this.defaultBranch() || 'default branch'] : []),
    this.runnerName(),
    ...(this.standaloneRegistry() ? [] : [cliTypeLabel(this.cliDefault())]),
    ...(this.subfolder().trim() && this.repositoryChoice() !== 'create' ? [`subfolder ${this.subfolder().trim()}`] : []),
    ...(this.selectedTemplate() ? [`team ${this.selectedTemplate()!.name}`] : []),
  ].join(', '));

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
      const cli = this.cliDefault();
      this.catalog.ensure(cli).subscribe({ error: () => void 0 });
      // A model that no runner accepts would hold the first card. Without a usable one the CLI decides.
      const usable = this.catalog.modelsFor(cli).filter(model => model.available !== false && !model.deprecated);
      const model = usable.find(item => item.isDefault) ?? usable[0];
      if (!this.modelDefault() && model) this.modelDefault.set(model.id);
    });
    effect(onCleanup => {
      const workspace = this.workspaceId();
      if (!this.manager.onboardProjectOpen() || !this.canPlaceTeam() || !workspace) return;
      this.templateReload();
      this.templateKey.set('');
      this.teamTemplates.set([]);
      this.templateLoad.set('loading');
      const request = this.teamCatalog.list(workspace).subscribe({
        next: result => {
          this.teamTemplates.set(result.templates);
          this.templateLoad.set(null);
        },
        error: () => this.templateLoad.set('failed'),
      });
      onCleanup(() => request.unsubscribe());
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
    this.hostRegistry.ensureLoaded();
    this.tasks.getAllProjectSettings().subscribe({
      next: settings => this.projectSettings.set(settings ?? {}),
      // Without it the default is the local host or the first free runner.
      error: () => void 0,
    });
    if (this.canConnectRepository())
      this.http.get<ReachableRepositories>('/api/v1/management/github-app/repositories').subscribe({
        next: reachable => this.reachable.set(reachable),
        // The plain URL field stays.
        error: () => void 0,
      });
    if (this.standaloneRegistry()) {
      this.executionCapabilityLoaded.set(true);
    } else {
      this.clientDefaults.getDefaults().subscribe({
        next: defaults => {
          const cli = defaults?.defaultCliType as CliType;
          if (this.agentChosen || !CLI_TYPES.includes(cli)) return;
          this.modelDefault.set(defaults.defaultModel ?? '');
          this.cliDefault.set(cli);
        },
        error: () => void 0,
      });
      this.http.get<{ localCodingAdmitted: boolean }>('/api/projects/execution-capability').subscribe({
        next: capability => {
          this.localCodingAdmitted.set(capability.localCodingAdmitted);
          this.executionCapabilityLoaded.set(true);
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

  chooseAgent(): void {
    this.agentChosen = true;
  }

  chooseRunner(runner: string): void {
    this.runnerChoice.set(runner);
  }

  leaveRepository(): void {
    if (this.effectiveUrl() || this.repositoryFolder().trim()) this.repositoryTouched.set(true);
  }

  chooseRepository(choice: RepositoryChoice): void {
    this.repositoryChoice.set(choice);
    this.repositoryTouched.set(false);
  }

  onCancel(): void {
    if (this.run.submitting() || this.run.openingCard()) return;
    if (this.run.project()) this.run.openSettings();
    else this.manager.closeProjectOnboard();
  }

  runnerUnavailableReason(host: RemoteHost): string {
    return codingLocationUnavailableReason(host, this.localCodingAdmitted());
  }

  runnerLabel(host: RemoteHost): string {
    const reason = this.runnerUnavailableReason(host);
    return reason ? `${host.name} (${reason})` : host.name;
  }

  private runnerName(): string {
    const runner = this.executionRunner();
    if (runner === 'local') return 'local host';
    return runner ? `runner ${this.codingRunners().find(host => host.id === runner)?.name ?? runner}` : 'no runner';
  }

  /** The first field that keeps the project from being created; one behind "More options" opens the section. */
  private firstProblem(): { field: string; more: boolean } | null {
    const errors = this.validation();
    const main = errors.displayName ? 'display-name' : errors.shortCode ? 'short-code' : errors.workspaceId ? 'workspace'
      : this.repositoryIssue()?.field;
    if (main) return { field: main, more: false };
    const option = this.branchError() && this.repositoryChoice() !== 'create' ? 'integration-branch' : this.runnerError() ? 'runner'
      : errors.subfolder && this.repositoryChoice() !== 'create' && !this.standaloneRegistry() ? 'subfolder' : null;
    return option ? { field: option, more: true } : null;
  }

  private focusField(problem: { field: string; more: boolean }): void {
    if (problem.more) this.moreOpen.set(true);
    afterNextRender(() => document.getElementById(FIELD + problem.field)?.focus(), { injector: this.injector });
  }

  onSubmit(): void {
    if (this.run.active() || !this.executionCapabilityLoaded()) return;
    this.showValidation.set(true);
    const problem = this.firstProblem();
    if (problem) {
      this.focusField(problem);
      return;
    }
    const choice = this.canConnectRepository() ? this.repositoryChoice() : 'url';
    const inRepository = choice !== 'create' && !!(this.effectiveUrl() || choice === 'folder');
    this.errorMsg.set(null);
    this.run.start({
      request: {
        workspaceId: this.workspaceId().trim(),
        displayName: this.displayName().trim(),
        shortCode: this.shortCode().trim().toUpperCase(),
        cliDefault: this.cliDefault(),
        modelDefault: this.modelDefault().trim() || null,
        color: this.color(),
        repositoryPath: choice === 'folder' ? this.repositoryFolder().trim() : undefined,
        repositorySubfolder: inRepository ? this.subfolder().trim() || undefined : undefined,
        repositoryUrl: this.effectiveUrl() || undefined,
        integrationBranch: inRepository ? this.branch().trim() || undefined : undefined,
        createRepository: choice === 'create' ? {
          owner: this.repositoryOwner().trim(),
          name: this.repositoryName().trim(),
          visibility: this.repositoryVisibility(),
          template: this.repositoryTemplate(),
        } : undefined,
        executionRunner: this.executionRunner() === 'local' ? undefined : this.executionRunner(),
      },
      registration: this.standaloneRegistry()
        ? { projectId: this.registrationId, integrationRef: this.branch().trim() || this.defaultBranch()! } : undefined,
      copiesWhileCreating: this.auth.status()?.profile === 'networked',
      runner: this.executionRunner() === 'local' ? undefined : this.runnerCheck(this.executionRunner()),
      team: this.canPlaceTeam() ? this.selectedTemplate() : undefined,
    }, this.refused);
  }

  /** The state of the chosen runner, read again whenever the host registry changes. */
  private runnerCheck(id: string): OnboardRunner {
    return {
      read: () => {
        const host = this.hostRegistry.hosts().find(item => item.id === id);
        if (!host) return { name: id, loading: false, problem: `${id} is not connected.` };
        const reason = this.runnerUnavailableReason(host);
        return { name: host.name, loading: host.liveDataState === 'loading',
          problem: reason ? `${host.name} does not take coding work: ${reason}.` : null };
      },
      refresh: () => this.hostRegistry.refresh(),
    };
  }

  /** The server refused a value of the form: the form comes back with every entry kept. */
  private readonly refused = ({ code, message }: OnboardRefusal): void => {
    this.errorMsg.set(message);
    if (code === 'integration-branch-invalid') this.focusField({ field: 'integration-branch', more: true });
    if (code === 'repository-subfolder-missing') this.focusField({ field: 'subfolder', more: true });
  };

  runStepAction(key: OnboardStepKey): void {
    if (this.run.act(key, this.refused))
      this.focusField({ field: this.repositoryChoice() === 'create' ? 'repository-owner' : 'repository-url', more: false });
  }

  openFirstCard(): void {
    this.run.createFirstCard(request => this.firstCard.emit(request));
  }

  protected reloadTemplates(): void {
    this.templateReload.update(count => count + 1);
  }

  private reset(workspaceId: string): void {
    this.registrationId = this.standaloneRegistry() ? 'prj_' + crypto.randomUUID() : '';
    this.workspaceId.set(workspaceId);
    this.agentChosen = false;
    this.cliDefault.set('claude');
    this.color.set(PROJECT_COLOR_SWATCHES[0]);
    this.repositoryChoice.set('url');
    this.repositoryVisibility.set('private');
    this.repositoryTemplate.set('static-web');
    for (const text of [this.displayName, this.shortCode, this.modelDefault, this.subfolder, this.branch, this.repositoryUrl,
      this.repositoryFolder, this.repositoryOwner, this.repositoryName, this.runnerChoice, this.templateKey]) text.set('');
    for (const flag of [this.localCodingAdmitted, this.executionCapabilityLoaded, this.moreOpen, this.showValidation,
      this.repositoryTouched]) flag.set(false);
    for (const value of [this.reachable, this.errorMsg, this.templateLoad]) value.set(null);
    this.teamTemplates.set([]);
    this.run.reset();
  }
}
