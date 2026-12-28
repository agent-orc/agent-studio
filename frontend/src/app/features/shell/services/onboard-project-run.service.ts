import { HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { StudioTabStateService } from '../../../core/navigation/studio-tab-state.service';
import { WorkspaceManagerService } from '../../../core/workspace/workspace-manager.service';
import type { CreateRegistryProjectRequest, RegistryProjectSummary, WatchPathEntry } from '../../../models/task.model';
import type { TemplateEntry } from '../../../models/team-template.model';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../models/step-up.model';
import { refusedStepUp } from '../../../services/step-up-error';
import { TaskService } from '../../../services/task.service';
import { TeamTemplateApi } from '../../../services/team-template-api';
import { ServerCheckoutStore } from '../../server-checkout';
import type { OnboardStep, OnboardStepKey, OnboardStepState } from '../components/onboard-project-dialog/onboard-project.model';

type CreatedProject = Pick<RegistryProjectSummary, 'id' | 'displayName' | 'repositoryPath'>;

/** What the dialog asks for, taken once at "Create project". */
export interface OnboardPlan {
  request: CreateRegistryProjectRequest;
  /** Only a separate Task Server registers projects this way; its runners copy the code. */
  registration?: { projectId: string; integrationRef: string };
  /** A networked Studio copies the repository while it creates the project; a local one afterwards. */
  copiesWhileCreating: boolean;
  /** Absent for the local host. */
  runner?: OnboardRunner;
  team?: TemplateEntry;
}

/** The chosen runner as the host registry sees it now. */
export interface OnboardRunner {
  /** `problem` says why it takes no coding work. */
  read: () => { name: string; loading: boolean; problem: string | null };
  refresh: () => void;
}

/** What the card form needs to open on the new project. */
export interface FirstCardRequest { watchPaths: readonly WatchPathEntry[]; activeProjects: ReadonlySet<string> }

/** Why the dialog shows its form again. */
export interface OnboardRefusal { code: string | null; message: string }

interface TeamPlacement {
  placementId: string;
  state: 'running' | 'step-up' | 'failed' | 'done';
  error: string;
  /** The refused placement the Owner has to confirm; only in the state `step-up`. */
  stepUp: StepUpTarget | null;
}

/** AGT-5514: carries out "Create project" and names the state of each step; provided by the dialog. */
@Injectable()
export class OnboardProjectRunService {
  private readonly tasks = inject(TaskService);
  private readonly manager = inject(WorkspaceManagerService);
  private readonly tabs = inject(StudioTabStateService);
  private readonly serverCheckout = inject(ServerCheckoutStore);
  private readonly teams = inject(TeamTemplateApi);

  private readonly plan = signal<OnboardPlan | null>(null);
  private readonly created = signal<CreatedProject | null>(null);
  /** A copy the server refused while it created the project; nothing was kept. */
  private readonly refusedCopy = signal<{ cause: string | null; message: string } | null>(null);
  private readonly team = signal<TeamPlacement | null>(null);
  readonly submitting = signal(false);
  readonly openingCard = signal(false);
  readonly error = signal<string | null>(null);

  readonly project = this.created.asReadonly();
  /** The progress stands in the place of the form from "Create project" on. */
  readonly active = computed(() => this.submitting() || !!this.created() || !!this.refusedCopy());
  readonly teamStepUp = computed(() => this.team()?.stepUp ?? null);
  readonly steps = computed<OnboardStep[]>(() => {
    const plan = this.plan();
    if (!plan) return [];
    const team = this.team();
    return [
      this.projectStep(),
      ...this.repositorySteps(plan),
      this.runnerStep(plan),
      ...(plan.team ? [step('team', 'Starter team placed', !team || team.state === 'step-up' ? 'waiting' : team.state,
        team?.error || (team?.state === 'step-up' ? `Verify to place ${plan.team.name}.` : plan.team.name), 'Try again')] : []),
    ];
  });
  readonly done = computed(() => !!this.created() && this.steps().every(item => item.state === 'done'));

  reset(): void {
    for (const value of [this.plan, this.created, this.refusedCopy, this.team, this.error]) value.set(null);
    this.submitting.set(false);
    this.openingCard.set(false);
  }

  start(plan: OnboardPlan, refused: (refusal: OnboardRefusal) => void): void {
    this.reset();
    this.plan.set(plan);
    this.submitting.set(true);
    this.tasks.createRegistryProject(plan.request, plan.registration).subscribe({
      next: project => {
        this.submitting.set(false);
        this.created.set(project);
        if (this.copiesLater(plan, project)) this.serverCheckout.startForNewProject(project.id);
        else this.manager.notifyRegistryChanged();
        if (plan.team) this.placeTeam();
      },
      error: (error: unknown) => {
        this.submitting.set(false);
        const message = errorMessage(error);
        const { code, cause } = (error instanceof HttpErrorResponse && error.error || {}) as { code?: string; cause?: string };
        if (code === 'server-checkout-required') this.refusedCopy.set({ cause: cause ?? null, message });
        else refused({ code: code ?? null, message });
      },
    });
  }

  /** The one action of a failed step. Returns true when only the form can solve it. */
  act(key: OnboardStepKey, refused: (refusal: OnboardRefusal) => void): boolean {
    const project = this.created();
    const plan = this.plan();
    if (key === 'runner') plan?.runner?.refresh();
    else if (key === 'team') this.placeTeam();
    else if (project) this.serverCheckout.start(project.id);
    else if (plan && this.refusedCopy()?.cause === 'github-unreachable') this.start(plan, refused);
    else {
      this.refusedCopy.set(null);
      return true;
    }
    return false;
  }

  placeTeam(): void {
    const project = this.created();
    const plan = this.plan();
    if (!project || !plan?.team) return;
    const team = plan.team;
    // One placement id for every try, so a repeated request places the team once.
    const placementId = this.team()?.placementId ?? crypto.randomUUID();
    const settle = (state: TeamPlacement['state'], error = '', stepUp: StepUpTarget | null = null) =>
      this.team.set({ placementId, state, error, stepUp });
    settle('running');
    this.teams.place(plan.request.workspaceId, team.template, project.id, placementId).subscribe({
      next: () => settle('done'),
      error: (failure: HttpErrorResponse) => {
        const stepUp = refusedStepUp(failure, STEP_UP_ACTIONS.teamMemberChange, `You confirm: place the team ${team.name} in ${project.displayName}.`);
        if (stepUp) return settle('step-up', '', stepUp);
        const issue = failure.error?.issues?.find((item: { severity: string }) => item.severity === 'error');
        settle('failed', issue?.message ?? failure.error?.message ?? failure.error?.detail ?? 'The team could not be placed.');
      },
    });
  }

  createFirstCard(open: (request: FirstCardRequest) => void): void {
    const project = this.created();
    if (!project || this.openingCard()) return;
    this.openingCard.set(true);
    this.error.set(null);
    this.tasks.getProjectPaths().subscribe({
      next: watchPaths => {
        this.tabs.open({ kind: 'board', projectName: project.displayName });
        open({ watchPaths, activeProjects: new Set([project.displayName]) });
        this.manager.refreshAfterProjectCreate();
      },
      error: () => {
        this.openingCard.set(false);
        this.error.set('The card form could not be opened. Try again.');
      },
    });
  }

  openSettings(): void {
    const project = this.created();
    if (!project) return;
    this.manager.refreshAfterProjectCreate();
    this.tabs.open({ kind: 'hub', projectName: project.displayName, section: 'settings' });
  }

  private projectStep(): OnboardStep {
    const project = this.created();
    if (project) return step('project', 'Project created', 'done', `${project.displayName} (${project.id})`);
    return this.refusedCopy()
      ? step('project', 'Project created', 'waiting', 'Studio creates the project once the repository is copied.')
      : step('project', 'Project created', 'running');
  }

  /** No step without a repository, and none where the runners copy the code themselves. */
  private repositorySteps(plan: OnboardPlan): OnboardStep[] {
    const { repositoryUrl, repositoryPath, createRepository } = plan.request;
    if (plan.registration || !(repositoryUrl || repositoryPath || createRepository)) return [];
    const label = repositoryPath ? 'Folder connected' : 'Repository copied';
    const source = repositoryPath ?? repositoryUrl ?? `${createRepository!.owner}/${createRepository!.name}`;
    const refused = this.refusedCopy();
    if (refused) return [step('repository', label, 'failed', refused.message,
      refused.cause === 'github-unreachable' ? 'Try again' : 'Change repository')];
    const project = this.created();
    if (!project) return [step('repository', label, plan.copiesWhileCreating ? 'running' : 'waiting', source)];
    if (project.repositoryPath) return [step('repository', label, 'done', source)];
    if (!this.copiesLater(plan, project)) return [];
    const status = this.serverCheckout.statusFor(project.id);
    if (status?.state === 'failed') return [step('repository', label, 'failed', status.error ?? 'The repository could not be copied.', 'Try again')];
    return [step('repository', label, status?.state === 'ready' || status?.state === 'present' ? 'done' : 'running', source)];
  }

  private runnerStep(plan: OnboardPlan): OnboardStep {
    const label = 'Runner ready';
    if (!this.created()) return step('runner', label, 'waiting');
    if (!plan.runner) return step('runner', label, 'done', 'Local host');
    const { name, loading, problem } = plan.runner.read();
    if (loading) return step('runner', label, 'running', name);
    return problem ? step('runner', label, 'failed', problem, 'Check again') : step('runner', label, 'done', name);
  }

  private copiesLater(plan: OnboardPlan, project: CreatedProject): boolean {
    return !plan.registration && !!plan.request.repositoryUrl && !project.repositoryPath && this.serverCheckout.enabled();
  }
}

function step(key: OnboardStepKey, label: string, state: OnboardStepState, detail = '', action: string | null = null): OnboardStep {
  return { key, label, state, detail, action };
}

function errorMessage(error: unknown): string {
  if (!(error instanceof HttpErrorResponse)) return 'The project could not be created.';
  const body = error.error as { message?: string; error?: string } | null;
  return body?.message ?? body?.error
    ?? (error.status === 0 ? 'Backend unreachable.' : `The project could not be created (HTTP ${error.status}).`);
}
