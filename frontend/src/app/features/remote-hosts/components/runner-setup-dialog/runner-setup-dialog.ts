import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, OnDestroy, OnInit, computed, inject, input, output, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { firstValueFrom, Subscription } from 'rxjs';
import {
  VisibleCliTaskCardComponent,
  type VisibleCliTaskCreated,
  type VisibleCliTaskWorkspace,
} from '../../../visible-cli-task';
import { AuthSessionState } from '../../../../services/auth.service';
import { TaskService } from '../../../../services/task.service';
import { STEP_UP_ACTIONS, sendConfirmed, type StepUpTarget } from '../../../../models/step-up.model';
import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import type { RemoteHost } from '../../models/remote-host.model';
import {
  buildRunnerSetupRequest,
  codingAttachmentTarget,
  isNetworkedSetup,
  runnerSetupIssues,
  runnerSetupOrigin,
  type RunnerSetupConfig,
  type RunnerSetupConnectionMode,
} from '../../models/runner-setup.model';
import { ProviderAuthStatusService } from '../../services/provider-auth-status.service';

type ProviderAuthEnvironmentVariable = 'CLAUDE_CODE_OAUTH_TOKEN' | 'ANTHROPIC_API_KEY';
interface StagedCodingRoleHandoff {
  runnerId: string;
  expiresAt: string;
}

type ProvisioningPhase = 'idle' | 'provisioning' | 'waiting' | 'ok' | 'unavailable' | 'error';

@Component({
  selector: 'app-runner-setup-dialog',
  standalone: true,
  imports: [DatePipe, FormsModule, VisibleCliTaskCardComponent, StatusIndicatorComponent, OwnerStepUpComponent],
  templateUrl: './runner-setup-dialog.html',
  styleUrl: './runner-setup-dialog.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunnerSetupDialogComponent implements OnInit, OnDestroy {
  readonly host = input.required<RemoteHost>();
  readonly networkedOnly = input(false);
  readonly workspaces = input<readonly VisibleCliTaskWorkspace[]>([]);
  readonly cancelled = output<void>();
  readonly taskCreated = output<VisibleCliTaskCreated>();

  readonly sshTarget = signal('');
  readonly taskServerUrl = signal('http://localhost:5031');
  readonly connectionMode = signal<RunnerSetupConnectionMode | ''>('');
  readonly clientId = signal('');
  readonly gitRemote = signal('');
  readonly gitPushRemote = signal('');
  readonly machineFingerprint = signal('');
  readonly attachmentTarget = computed(() => codingAttachmentTarget(this.host()));
  readonly networked = computed(() => isNetworkedSetup(this.connectionMode()));
  readonly canAuthorize = computed(() => this.auth.status()?.user?.role === 'owner'
    && this.issues().length === 0 && /^[a-f0-9]{64}$/.test(this.machineFingerprint().trim().toLowerCase()));
  readonly verifying = signal(false);
  readonly staging = signal(false);
  readonly handoffBusy = computed(() => this.verifying() || this.staging());
  readonly staged = signal<StagedCodingRoleHandoff | null>(null);
  readonly resuming = signal(false);
  readonly handoffError = signal('');
  private readonly auth = inject(AuthSessionState);
  private readonly tasks = inject(TaskService);
  private readonly registeredProjects = signal<readonly VisibleCliTaskWorkspace[]>([]);
  readonly setupWorkspaces = computed(() => this.auth.status()?.standaloneTaskServer
    ? this.registeredProjects() : this.workspaces());
  private readonly http = inject(HttpClient);
  private readonly destroyRef = inject(DestroyRef);
  readonly providerAuthEnvironmentVariable = signal<ProviderAuthEnvironmentVariable>('CLAUDE_CODE_OAUTH_TOKEN');
  readonly providerAuthSecret = signal('');
  readonly providerAuthPhase = signal<ProvisioningPhase>('idle');
  readonly providerAuthIndicatorTone = computed<StatusTone>(() => {
    if (this.providerAuthVerified()) return 'success';
    switch (this.providerAuthPhase()) {
      case 'provisioning':
      case 'waiting': return 'running';
      case 'error':
      case 'unavailable': return 'danger';
      default: return 'neutral';
    }
  });
  readonly providerAuthDetail = signal('No credential has been sent from this dialog.');
  readonly providerAuthBootstrapReady = signal(false);
  private readonly providerAuth = inject(ProviderAuthStatusService);
  private verificationSubscription: Subscription | null = null;

  readonly config = computed<RunnerSetupConfig>(() => ({
    sshTarget: this.sshTarget(),
    taskServerUrl: this.taskServerUrl(),
    connectionMode: this.connectionMode(),
    clientId: this.clientId(),
    gitRemote: this.gitRemote(),
    gitPushRemote: this.gitPushRemote(),
    attachment: this.attachmentTarget() ?? undefined,
  }));
  readonly issues = computed(() => runnerSetupIssues(this.config()));
  readonly currentProviderAuth = computed(() => {
    const host = this.host();
    const aliases = new Set([
      host.id,
      host.clientId,
      host.capacityHostId ?? '',
      host.name,
    ].filter(Boolean).map(alias => alias.toLowerCase()));
    return this.providerAuth.statuses().find(status =>
      status.provider === 'claude'
      && status.aliases.some(alias => aliases.has(alias.toLowerCase()))) ?? null;
  });
  readonly providerAuthVerified = computed(() => this.currentProviderAuth()?.state === 'ok');
  readonly providerAuthGateSatisfied = computed(() =>
    this.providerAuthVerified() || this.providerAuthBootstrapReady());
  readonly ready = computed(() => this.issues().length === 0 && (this.networked()
    ? !!this.staged() || this.resuming()
    : this.providerAuthGateSatisfied()));
  readonly request = computed(() => buildRunnerSetupRequest(this.host(), this.config()));
  readonly loopbackBlocked = computed(() => this.issues().some(issue => issue.startsWith('A remote host cannot reach')));

  ngOnInit(): void {
    const host = this.host();
    this.sshTarget.set(host.address?.replace(/^ssh:\/\//i, '') ?? '');
    if (this.networkedOnly()) {
      this.connectionMode.set('central');
      this.taskServerUrl.set(window.location.protocol === 'https:' ? window.location.origin : '');
    }
    this.clientId.set(host.clientId || host.id);
    if (this.auth.status()?.standaloneTaskServer) {
      this.tasks.getRegistryProjects().pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
        next: projects => this.registeredProjects.set(projects.map(project => ({
          name: project.displayName, path: project.id, projectId: project.id,
        }))),
        error: () => this.registeredProjects.set([]),
      });
    }
    if (this.providerAuthVerified()) {
      this.providerAuthPhase.set('ok');
      this.providerAuthDetail.set(this.currentProviderAuth()?.detail ?? 'The latest runner probe reports OK.');
    }
  }

  ngOnDestroy(): void {
    this.verificationSubscription?.unsubscribe();
  }

  setConnectionMode(value: string): void {
    if (value === 'central' || value === 'lan' || value === 'tunnel' || value === '') {
      this.resetHandoff();
      this.connectionMode.set(value);
      if (value === 'tunnel' && /^http:\/\/(localhost|127\.0\.0\.1):5031\/?$/i.test(this.taskServerUrl().trim())) {
        this.taskServerUrl.set('http://127.0.0.1:15031');
      }
    }
  }

  resetHandoff(): void {
    this.staged.set(null);
    this.resuming.set(false);
    this.handoffError.set('');
  }

  /** The handoff the Owner confirms, once its target is complete. */
  readonly handoff = computed<StepUpTarget | null>(() => {
    const target = this.attachmentTarget();
    const serverUrl = runnerSetupOrigin(this.taskServerUrl());
    return this.networked() && this.canAuthorize() && target && serverUrl ? {
      action: STEP_UP_ACTIONS.hostEnrollmentApprove, method: 'POST', url: '/api/v1/management/coding-role-handoffs',
      body: {
        sshTarget: this.sshTarget().trim(),
        serverUrl,
        runnerName: target.hostId,
        attachment: { observedRunnerId: target.observedRunnerId,
          machineFingerprint: this.machineFingerprint().trim().toLowerCase() },
      },
      sentence: `You confirm: attach the coding role to ${target.hostId}.`,
    } : null;
  });

  async stageHandoff(): Promise<void> {
    const target = this.attachmentTarget();
    const handoff = this.handoff();
    if (!target || !handoff || this.staging()) return;
    this.staging.set(true);
    this.resetHandoff();
    try {
      const result = await firstValueFrom(sendConfirmed<StagedCodingRoleHandoff>(this.http, handoff).pipe(takeUntilDestroyed(this.destroyRef)));
      if (result.runnerId !== `${target.hostId}-coding` || !Number.isFinite(Date.parse(result.expiresAt))) {
        this.handoffError.set('Studio could not confirm the expected coding handoff. Check the target before resuming.');
        return;
      }
      this.staged.set(result);
    } catch (failure) {
      if (this.destroyRef.destroyed) return;
      this.handoffError.set(failure instanceof HttpErrorResponse && typeof failure.error?.message === 'string'
        ? failure.error.message : 'Studio could not confirm the handoff. Check the SSH target and resume staged setup if the join file arrived.');
    } finally {
      if (!this.destroyRef.destroyed) this.staging.set(false);
    }
  }

  setProviderAuthEnvironmentVariable(value: string): void {
    if (value !== 'CLAUDE_CODE_OAUTH_TOKEN' && value !== 'ANTHROPIC_API_KEY') return;
    this.providerAuthEnvironmentVariable.set(value);
    this.providerAuthSecret.set('');
    this.providerAuthBootstrapReady.set(false);
    this.providerAuthPhase.set('idle');
    this.providerAuthDetail.set('No credential has been sent from this dialog.');
  }

  provisionProviderAuth(): void {
    const secret = this.providerAuthSecret();
    const sshTarget = this.sshTarget().trim();
    if (this.networked() || this.providerAuthPhase() === 'provisioning' || !sshTarget || secret.length < 16) return;
    const baseline = this.currentProviderAuth()?.advertisedAt ?? null;
    const host = this.host();
    this.verificationSubscription?.unsubscribe();
    this.providerAuthPhase.set('provisioning');
    this.providerAuthDetail.set('Sending the credential through SSH stdin and installing the protected EnvironmentFile…');
    this.providerAuth.provision({
      sshTarget,
      runnerId: host.id,
      environmentVariable: this.providerAuthEnvironmentVariable(),
      secret,
      ...(this.currentProviderAuth() ? { idempotencyKey: `signin-${crypto.randomUUID()}` } : {}),
    }).subscribe({
      next: response => {
        this.providerAuthSecret.set('');
        this.providerAuthBootstrapReady.set(!response.processEnvironmentVerified);
        this.providerAuthPhase.set('waiting');
        this.providerAuthDetail.set(response.detail);
        const awaitRenewal = () => {
          if (!response.operationId) return;
          this.providerAuthDetail.set('Waiting for real requests from both runner units.');
          this.verificationSubscription = this.providerAuth.waitForRenewalCompletion(response.operationId, 75_000, sshTarget).subscribe({
            next: step => {
              this.providerAuthPhase.set(step === 'complete' ? 'ok' : 'unavailable');
              this.providerAuthDetail.set(step === 'complete'
                ? 'Both runner units verified the new provider generation with a real request.'
                : 'The host renewal needs recovery before another credential can be issued.');
            },
            error: () => this.providerAuthDetail.set(
              'The new generation is installed. Waiting for both runner units to complete a real request.'),
          });
        };
        if (!response.processEnvironmentVerified) {
          awaitRenewal();
          return;
        }
        this.verificationSubscription = this.providerAuth.waitForFreshProbe(
          'claude',
          [host.id, host.clientId, host.capacityHostId ?? '', host.name],
          baseline,
        ).subscribe({
          next: status => {
            if (status.state !== 'ok' || !response.operationId) {
              this.providerAuthPhase.set(status.state === 'ok' ? 'ok' : 'unavailable');
              this.providerAuthDetail.set(status.detail);
              return;
            }
            awaitRenewal();
          },
          error: () => {
            this.providerAuthPhase.set('waiting');
            this.providerAuthDetail.set(
              'The EnvironmentFile reached the daemon, but no newer provider probe arrived yet. The setup task can continue and will show the startup probe result.',
            );
          },
        });
      },
      error: error => {
        this.providerAuthSecret.set('');
        this.providerAuthBootstrapReady.set(false);
        this.providerAuthPhase.set('error');
        this.providerAuthDetail.set(
          error?.error?.message ?? 'Provider authentication could not be provisioned. No credential was retained by Studio.',
        );
      },
    });
  }

  closeFromBackdrop(event: MouseEvent): void {
    if (event.target === event.currentTarget) this.cancelled.emit();
  }
}
