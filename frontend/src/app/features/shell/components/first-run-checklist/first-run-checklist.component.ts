import { HttpClient, type HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, OnDestroy, OnInit, computed, effect, inject, output, signal } from '@angular/core';
import { catchError, forkJoin, map, of, switchMap } from 'rxjs';
import { copyTextToClipboard } from '../../../../services/clipboard.util';
import { AuthService, type AuthStatus } from '../../../../services/auth.service';
import { TaskService } from '../../../../services/task.service';
import type { TaskDetail } from '../../../../models/task.model';
import { WorkspaceManagerService } from '../../../../core/workspace/workspace-manager.service';
import { WorkspaceOverlaysService } from '../../../../core/workspace/workspace-overlays.service';
import { RemoteHostsService } from '../../../remote-hosts/services/remote-hosts.service';
import { ClaudeSignInDialogService, CodexSignInDialogService, DeviceLoginCodeEntryComponent, ProviderAuthStatusService } from '../../../remote-hosts';
import { claudeSignInTarget, providerAuthTone, signInTarget, type ProviderAuthBadge } from '../../../remote-hosts/models/provider-auth.model';
import { normalizeProjectRegistryEntries } from '../../../remote-hosts/models/deployment-checkpoints';
import type { InstallationIdentity, ProjectRegistryEntry, ProjectRegistryRead, RepositoryStatus } from '../../../remote-hosts/models/deployment-checkpoints';
import { credentialFreeRepositoryUrl, deviceLoginTone, downloadTextFile, gitSetupTone, pickProject, providerBadgeWaitReason, savedProof, type DeviceLogin, type GitSetup, type HostJoinToken, type Probe, type ProofCard } from './first-run-checklist.models';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { firstRunReadiness, scheduleCapabilityExpiry } from './first-run-readiness';
import { readInstallationIdentity } from './first-run-installation';
import { ServerCheckoutNoticeComponent, ServerCheckoutStore } from '../../../server-checkout';
import { LocalOwnerSignInComponent } from '../../../../components/local-owner-sign-in/local-owner-sign-in';
import { requestHostJoin } from './first-run-host-join';
import { createNetworkProof } from './first-run-network-proof';
/** Installation facts are re-read from the authority and runner probes on every refresh. */
@Component({
  selector: 'app-first-run-checklist',
  imports: [AppTooltipDirective, StatusIndicatorComponent, DeviceLoginCodeEntryComponent, ServerCheckoutNoticeComponent, LocalOwnerSignInComponent],
  templateUrl: './first-run-checklist.component.html',
  styleUrl: './first-run-checklist.component.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class FirstRunChecklistComponent implements OnInit, OnDestroy {
  private readonly http = inject(HttpClient);
  readonly auth = inject(AuthService);
  private readonly tasks = inject(TaskService);
  private readonly workspaces = inject(WorkspaceManagerService);
  private readonly overlays = inject(WorkspaceOverlaysService);
  private readonly hosts = inject(RemoteHostsService);
  private readonly providers = inject(ProviderAuthStatusService);
  private readonly codexSignIn = inject(CodexSignInDialogService);
  private readonly claudeSignIn = inject(ClaudeSignInDialogService);
  private readonly serverCheckout = inject(ServerCheckoutStore);
  private poll: ReturnType<typeof setInterval> | null = null;
  private loginPoll: ReturnType<typeof setInterval> | null = null;
  private gitPoll: ReturnType<typeof setInterval> | null = null;
  private reloadQueued = false;
  readonly openProjectSettings = output<string>();
  readonly tones = { provider: providerAuthTone, git: gitSetupTone, deviceLogin: deviceLoginTone };
  readonly loading = signal(false);
  readonly nowMs = signal(Date.now());
  readonly identity = signal<Probe<InstallationIdentity>>({ value: null, error: false });
  readonly monolithOwnerStatus = signal<Probe<AuthStatus>>({ value: null, error: false });
  readonly monolithWithoutTaskServer = computed(() => this.monolithOwnerStatus().value?.profile === 'networked');
  readonly taskServerUnavailable = computed(() => !this.localProfile() && this.identity().error);
  readonly projects = signal<Probe<readonly ProjectRegistryEntry[]>>({ value: null, error: false });
  readonly repository = signal<Probe<RepositoryStatus>>({ value: null, error: false });
  private readonly localProof = signal<ProofCard | null>(savedProof());
  private readonly networkScope = computed(() => {
    const installationId = this.identity().value?.installationId;
    const project = this.projectRepository();
    const runnerId = project?.codingPlacement?.pinnedRunnerId;
    if (this.localProfile() || !installationId || !project || !runnerId) return null;
    const { projectId, repositoryUrl, integrationRef } = project.registration;
    return { installationId, projectId, runnerId, repositoryUrl, integrationRef,
      requireDifferentHostFailureDomain: project.requireDifferentHostFailureDomain === true };
  });
  readonly proofError = signal<string | null>(null);
  private readonly networkProof = createNetworkProof(this.networkScope, this.proofError);
  readonly proofRunnerName = computed(() => {
    const id = this.networkScope()?.runnerId ?? null;
    return this.hosts.hosts().find(host => host.id === id || host.clientId === id)?.name || id;
  });
  readonly proof = computed(() => this.localProfile() ? this.localProof() : this.networkProof.card());
  readonly proofDetail = signal<TaskDetail | null>(null);
  readonly networkReceipt = this.networkProof.receipt;
  private readonly creatingLocalProof = signal(false);
  readonly creatingProof = computed(() => this.creatingLocalProof() || this.networkProof.creating());
  readonly demoRepositoryConfirmed = signal(false);
  readonly repositoryUrl = signal('');
  readonly integrationRef = signal('main');
  readonly registering = signal(false);
  readonly registrationError = signal<string | null>(null);
  readonly deviceLogin = signal<DeviceLogin | null>(null);
  readonly deviceLoginError = signal<string | null>(null);
  readonly codeCopyLabel = signal('Copy code');
  readonly joinServerUrl = signal('');
  readonly joinRunnerName = signal('first-run-host');
  readonly joinRole = signal<'coding' | 'review'>('coding');
  readonly joinToken = signal<HostJoinToken | null>(null);
  readonly joinCopyLabel = signal('Copy command');
  readonly joinError = signal<string | null>(null);
  readonly joining = signal(false);
  readonly joinFactorCode = signal('');
  readonly joinFactorValid = computed(() => /^\d{6}$/.test(this.joinFactorCode()));
  readonly joinValid = computed(() => /^https:\/\/[^\s/@?#]+\/?$/.test(this.joinServerUrl().trim())
    && /^[A-Za-z0-9][A-Za-z0-9_-]{0,79}$/.test(this.joinRunnerName().trim()));
  readonly joinCommand = computed(() => `chmod 600 ./join.token && sudo ./agent-studio-setup --mode agent-host --join-token-file ./join.token --runner-name ${this.joinRunnerName().trim()} --role ${this.joinRole()}`);
  readonly registrationValid = computed(() => !!this.selectedProject()?.shortCode
    && credentialFreeRepositoryUrl(this.repositoryUrl())
    && (!this.localProfile() || this.repositoryUrl().trim().startsWith('https://'))
    && !!this.integrationRef().trim());
  readonly gitMethod = signal<'token' | 'deploy-key'>('deploy-key');
  readonly gitToken = signal('');
  readonly gitRunnerId = signal('');
  readonly gitSetup = signal<GitSetup | null>(null);
  readonly gitSetupError = signal<string | null>(null);
  readonly gitStarting = signal(false);
  readonly keyCopyLabel = signal('Copy public key');
  readonly gitSetupValid = computed(() => (this.localProfile() || this.readiness().codingHosts.some(host => (host.clientId || host.id) === this.gitRunnerId()))
    && !!this.repository().value?.registration?.repositoryUrl
    && (this.gitMethod() === 'deploy-key' || this.gitToken().length >= 20));
  readonly activeProjects = computed(() => this.projects().value?.filter(project => !project.archived) ?? []);
  /** AGT-3809: repository access is verified per project, not only for the first one. */
  readonly selectedProjectId = signal<string | null>(null);
  readonly selectedProject = computed(() => pickProject(this.activeProjects(), this.selectedProjectId()));
  readonly localProfile = computed(() => this.auth.status()?.profile === 'local');
  readonly ownerReady = computed(() => this.localProfile() || ((this.monolithWithoutTaskServer()
      ? this.monolithOwnerStatus().value?.bootstrapRequired === false : this.identity().value?.ownerBootstrapped === true)
    && (this.monolithWithoutTaskServer() ? this.monolithOwnerStatus().value : this.auth.status())?.authenticated === true
    && (this.monolithWithoutTaskServer() ? this.monolithOwnerStatus().value : this.auth.status())?.user?.role === 'owner'));
  readonly activeHosts = computed(() => this.hosts.hosts().filter(host =>
    (host.status === 'online' || host.status === 'degraded') && !!host.lastHeartbeatAt
    && this.nowMs() - Date.parse(host.lastHeartbeatAt) < 90_000));
  readonly providerBadges = computed(() => this.providers.statuses());
  readonly projectRepository = computed(() => {
    const status = this.repository().value;
    return status?.registration?.projectId === this.selectedProject()?.id ? status : null;
  });
  readonly readiness = computed(() => firstRunReadiness(this.projectRepository(), this.activeHosts(),
    this.providerBadges(), this.localProfile(), this.nowMs()));
  readonly providersReady = computed(() => !this.readiness().providerReasons.length);
  readonly selectedProvider = computed(() => this.readiness().provider ?? null);
  readonly repositoryReady = computed(() => !!this.projectRepository()
    && (!this.localProfile() || !!this.selectedProject()?.repositoryPath));
  readonly gitReady = computed(() => !!this.projectRepository() && !this.readiness().gitReasons.length);
  readonly canStartProof = computed(() => this.ownerReady() && !!this.identity().value
    && this.providersReady() && this.repositoryReady() && this.gitReady() && this.readiness().hostsReady
    && this.demoRepositoryConfirmed() && !this.proof() && !this.creatingProof() && !this.loading()
    && (this.localProfile() ? !!this.selectedProject()?.storageLocation : !!this.networkScope()));
  readonly proofRan = computed(() => this.localProfile()
    ? this.proofReviewed() || (!!this.proofDetail()?.info
      && this.proofDetail()!.info.state !== '2-ready' && this.proofDetail()!.info.state !== '1-preparation')
    : !!this.networkReceipt());
  readonly proofReviewed = computed(() => this.localProfile()
    ? this.proofDetail()?.info.reviewProjection?.latestOutcome?.toLowerCase() === 'pass'
      || ['6-completed', '7-archive'].includes(this.proofDetail()?.info.state ?? '')
    : !!this.networkReceipt()?.reviewAttemptId);
  readonly proofIntegrated = computed(() => this.localProfile()
    ? this.proofDetail()?.info.integration?.status === 'integrated'
      || (this.proofDetail()?.info.integration?.verification?.state === 'integrated-verified'
        && !!this.proofDetail()?.info.integration?.verification?.sha)
    : !!this.networkReceipt()?.integratedSha);

  constructor() {
    effect(onCleanup => {
      const cancel = scheduleCapabilityExpiry(this.readiness().codingHosts, this.nowMs(), () => this.nowMs.set(Date.now()));
      if (cancel) onCleanup(cancel);
    });
  }

  ngOnInit(): void {
    this.reload();
    if (localStorage.getItem('studio-first-run-git-setup-id')) this.refreshGitSetup();
    this.poll = setInterval(() => this.reload(), 30_000);
  }
  ngOnDestroy(): void {
    if (this.poll) clearInterval(this.poll);
    if (this.loginPoll) clearInterval(this.loginPoll);
    if (this.gitPoll) clearInterval(this.gitPoll);
    this.providers.cancelActiveDeviceLogin(this.deviceLogin());
  }

  reload(): void {
    if (this.loading()) { this.reloadQueued = true; return; }
    this.nowMs.set(Date.now());
    this.loading.set(true);
    this.monolithOwnerStatus.set({ value: null, error: false });
    this.hosts.reload();
    this.providers.refresh();
    const identity = readInstallationIdentity(this.http, this.auth.status(),
      probe => this.monolithOwnerStatus.set(probe));
    const projects = this.http.get<ProjectRegistryRead[]>(this.localProfile() ? '/api/projects' : '/api/v1/projects').pipe(
      map(value => ({ value: normalizeProjectRegistryEntries(value), error: false } as Probe<readonly ProjectRegistryEntry[]>)),
      catchError(() => of({ value: null, error: true } as Probe<readonly ProjectRegistryEntry[]>)));
    forkJoin({ identity, projects }).pipe(switchMap(result => {
      this.identity.set(result.identity);
      this.projects.set(result.projects);
      const project = pickProject(result.projects.value?.filter(item => !item.archived) ?? [], this.selectedProjectId());
      if (!project) return of({ value: null, error: false } as Probe<RepositoryStatus>);
      const repositoryUrl = this.localProfile()
        ? `/api/first-run/projects/${encodeURIComponent(project.id)}/repository`
        : `/api/v1/projects/${encodeURIComponent(project.id)}/repository`;
      return this.http.get<RepositoryStatus>(repositoryUrl).pipe(
        map(value => ({ value, error: false } as Probe<RepositoryStatus>)),
        catchError(() => of({ value: null, error: true } as Probe<RepositoryStatus>)));
    })).subscribe({
      next: repository => {
        // A checkout the access setup cloned must clear the project's server checkout notice too.
        if (this.localProfile() && this.selectedProject()) this.serverCheckout.load(this.selectedProject()!.id);
        this.repository.set(repository); this.finishReload(); this.refreshProof();
      },
      error: () => this.finishReload(),
    });
  }
  private finishReload(): void {
    this.loading.set(false);
    if (this.reloadQueued) { this.reloadQueued = false; this.reload(); }
  }
  selectProject(id: string): void {
    if (id === this.selectedProject()?.id) return;
    this.selectedProjectId.set(id);
    this.demoRepositoryConfirmed.set(false);
    this.proofError.set(null);
    // A pending access setup belongs to the project it was started for.
    if (this.gitPoll) { clearInterval(this.gitPoll); this.gitPoll = null; }
    localStorage.removeItem('studio-first-run-git-setup-id');
    this.gitSetup.set(null); this.gitSetupError.set(null); this.repository.set({ value: null, error: false });
    this.reload();
  }
  openProject(): void {
    const project = this.selectedProject();
    if (project) this.openProjectSettings.emit(project.displayName);
    else this.workspaces.openProjectOnboard('');
  }
  openHosts(): void { this.overlays.select('remote-hosts'); }
  openRunnerEnrollment(): void { this.overlays.select('access'); }
  startGitSetup(): void {
    if (!this.gitSetupValid() || this.gitStarting()) return;
    this.gitStarting.set(true);
    this.gitSetupError.set(null);
    const local = this.localProfile();
    const url = local ? '/api/first-run/git-setups' : '/api/v1/management/runner-git-setups';
    const body = local ? {
      projectId: this.selectedProject()!.id, method: this.gitMethod(),
      token: this.gitMethod() === 'token' ? this.gitToken() : null,
    } : {
      runnerId: this.gitRunnerId(), repositoryUrl: this.repository().value!.registration!.repositoryUrl,
      method: this.gitMethod(), token: this.gitMethod() === 'token' ? this.gitToken() : null,
    };
    this.http.post<GitSetup>(url, body).subscribe({
      next: setup => {
        this.gitToken.set('');
        this.gitSetup.set(setup);
        localStorage.setItem('studio-first-run-git-setup-id', setup.id);
        this.gitStarting.set(false);
        if (this.gitPoll) clearInterval(this.gitPoll);
        this.gitPoll = setInterval(() => this.refreshGitSetup(), 2_000);
      },
      error: () => {
        this.gitToken.set('');
        this.gitStarting.set(false);
        this.gitSetupError.set('GitHub access setup could not start on this runner.');
      },
    });
  }
  refreshGitSetup(): void {
    const id = this.gitSetup()?.id ?? localStorage.getItem('studio-first-run-git-setup-id');
    if (!id) return;
    const root = this.localProfile() ? '/api/first-run/git-setups'
      : '/api/v1/management/runner-git-setups';
    this.http.get<GitSetup>(`${root}/${encodeURIComponent(id)}`)
      .subscribe({
        next: setup => {
          this.gitSetup.set(setup);
          if (setup.state === 'verified') {
            localStorage.removeItem('studio-first-run-git-setup-id');
            this.reload();
          }
          if (['verified', 'failed', 'expired'].includes(setup.state) && this.gitPoll) {
            clearInterval(this.gitPoll);
            this.gitPoll = null;
          }
        },
        error: () => {
          localStorage.removeItem('studio-first-run-git-setup-id');
          this.gitSetupError.set('GitHub access status is unavailable. Start setup again if the Task Server restarted.');
        },
      });
  }

  verifyGitSetup(): void {
    const id = this.gitSetup()?.id;
    if (!id) return;
    const root = this.localProfile() ? '/api/first-run/git-setups'
      : '/api/v1/management/runner-git-setups';
    this.http.post(`${root}/${encodeURIComponent(id)}/verify`, {})
      .subscribe({
        next: () => this.refreshGitSetup(),
        error: (response: HttpErrorResponse) => this.gitSetupError.set(
          response.error?.error ?? 'Read and write verification could not start.'),
      });
  }
  async copyDeployKey(): Promise<void> {
    const key = this.gitSetup()?.publicKey;
    if (key) this.keyCopyLabel.set(await copyTextToClipboard(key) ? 'Copied' : 'Copy failed');
  }

  async generateJoinToken(usePasskey = false): Promise<void> {
    const request = { serverUrl: this.joinServerUrl().trim(), runnerName: this.joinRunnerName().trim(), role: this.joinRole() };
    if (!this.joinValid() || this.joining() || (request.role === 'coding' && !usePasskey && !this.joinFactorValid())) return;
    this.joining.set(true);
    this.joinToken.set(null);
    this.joinError.set(null);
    const result = await requestHostJoin(this.http, this.auth, request, usePasskey ? null : this.joinFactorCode());
    this.joinFactorCode.set('');
    this.joinToken.set(result.token);
    this.joinError.set(result.error);
    this.joining.set(false);
  }
  downloadJoinToken(): void {
    const token = this.joinToken()?.joinToken;
    if (token) downloadTextFile('join.token', token + '\n');
  }

  async copyJoinCommand(): Promise<void> {
    this.joinCopyLabel.set(await copyTextToClipboard(this.joinCommand()) ? 'Copied' : 'Copy failed');
  }

  registerRepository(): void {
    const project = this.selectedProject();
    if (!project || this.registering()) return;
    this.registering.set(true);
    this.registrationError.set(null);
    const url = this.localProfile()
      ? `/api/projects/${encodeURIComponent(project.id)}` : '/api/v1/projects/registrations';
    const body = this.localProfile() ? { repositoryUrl: this.repositoryUrl().trim() } : {
      projectId: project.id,
      workspaceId: project.workspaceId,
      name: project.displayName,
      taskKeyPrefix: project.shortCode,
      repositoryUrl: this.repositoryUrl().trim(),
      integrationRef: this.integrationRef().trim(),
      deliveryPolicy: 'reviewed-publication',
    };
    this.http.request(this.localProfile() ? 'PUT' : 'POST', url, { body }).subscribe({
      next: () => { this.registering.set(false); this.repositoryUrl.set(''); this.reload(); },
      error: () => {
        this.registering.set(false);
        this.registrationError.set('Repository registration failed. Check the URL, branch, and owner access.');
      },
    });
  }

  signIn(badge: ProviderAuthBadge): void {
    if (badge.provider !== 'codex' && badge.provider !== 'claude') return;
    if (!this.localProfile()) {
      this.deviceLoginError.set(null);
      this.providers.startDeviceLogin(signInTarget(badge).hostId, badge.provider, badge.runnerId).subscribe({
        next: session => {
          this.deviceLogin.set({ ...session, detail: null, hostName: badge.hostName, providerLabel: badge.providerLabel });
          this.codeCopyLabel.set('Copy code');
          if (this.loginPoll) clearInterval(this.loginPoll);
          this.loginPoll = setInterval(() => this.refreshDeviceLogin(), 1_000);
        },
        error: () => this.deviceLoginError.set('Device sign-in could not start on this host.'),
      });
      return;
    }
    if (badge.provider === 'codex') this.codexSignIn.open(signInTarget(badge));
    else this.claudeSignIn.open(claudeSignInTarget(badge));
  }

  refreshDeviceLogin(): void {
    const login = this.deviceLogin();
    if (!login) return;
    this.providers.deviceLoginStatus(login.handle, login.sessionKey)
      .subscribe({
        next: update => {
          this.deviceLogin.set({ ...login, ...update, sessionKey: login.sessionKey });
          if (update.state === 'completed') { this.providers.refresh(); this.reload(); }
          if (['completed', 'failed'].includes(update.state) && this.loginPoll) {
            clearInterval(this.loginPoll);
            this.loginPoll = null;
          }
        },
        error: () => this.deviceLoginError.set('Device sign-in status is unavailable. Refresh to retry.'),
      });
  }

  async copyDeviceCode(): Promise<void> {
    const code = this.deviceLogin()?.userCode;
    if (code) this.codeCopyLabel.set(await copyTextToClipboard(code) ? 'Copied' : 'Copy failed');
  }

  badgeHostOnline(badge: ProviderAuthBadge): boolean {
    return this.activeHosts().some(host => badge.runnerId === host.id || badge.runnerId === host.clientId);
  }
  badgeWaitReason(badge: ProviderAuthBadge): string | null {
    return providerBadgeWaitReason(badge, this.badgeHostOnline(badge), this.nowMs());
  }
  startProof(): void {
    this.nowMs.set(Date.now());
    if (!this.canStartProof()) return;
    const project = this.selectedProject()!;
    const provider = this.selectedProvider()!;
    const scope = this.networkScope();
    this.proofError.set(null);
    const prompt = 'Read the README and top-level folders. Add docs/project-overview.md with a short overview of the project and how to run it. Keep it under 80 lines. End your reply with [[TASK_DONE]].';
    const title = 'First-run proof: add a project overview';
    if (scope) {
      const body = 'Read the README and top-level folders. Add docs/project-overview.md with a short overview of the project and how to run it. '
        + `Add a short verification entry for coding runner ${scope.runnerId}, preserving any existing overview and entries for other runners. `
        + 'End your reply with [[TASK_DONE]].';
      this.networkProof.refresh({ title, body, cliType: provider.provider });
      return;
    }
    const watchPath = project.storageLocation!;
    const installationId = this.identity().value!.installationId;
    this.creatingLocalProof.set(true);
    this.tasks.createJob({
      title,
      watchPath,
      agent: provider.provider,
      cliType: provider.provider as 'codex' | 'claude',
      targetState: '2-ready',
      taskType: 'chore',
      requiresIntegration: true,
      promptMarkdown: prompt,
    }).subscribe({
      next: ({ id }) => {
        const proof = { id, projectId: project.id, watchPath, installationId };
        this.localProof.set(proof);
        localStorage.setItem('studio-first-run-proof', JSON.stringify(proof));
        this.creatingLocalProof.set(false);
        this.http.post(`/api/runner/${encodeURIComponent(project.displayName)}/start`, {}).subscribe({
          error: () => this.proofError.set('The sample card was created, but its local runner could not start.'),
        });
        this.refreshProof();
      },
      error: () => {
        this.proofError.set('The sample card could not be created. Check project routing and try again.');
        this.creatingLocalProof.set(false);
      },
    });
  }

  refreshProof(): void {
    if (!this.localProfile()) {
      this.networkProof.refresh();
      return;
    }
    const proof = this.localProof();
    if (!proof?.watchPath) return;
    this.tasks.getDetail(proof.id, proof.watchPath, proof.projectId).subscribe({
      next: detail => { this.proofDetail.set(detail); this.proofError.set(null); },
      error: () => this.proofError.set('The proof card could not be read. Retry after the Task Server reconnects.'),
    });
  }
}
