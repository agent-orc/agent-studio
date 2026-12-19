import { DatePipe, DecimalPipe, PercentPipe, TitleCasePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, afterNextRender, computed, effect, inject, input, output, signal } from '@angular/core';
import { ModalStackService } from '@studio/ui/services/modal-stack.service';
import { SidesheetComponent } from '@studio/ui/components/sidesheet/sidesheet.component';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import {
  RUN_STATE_LABEL,
  STEP_STATE_LABEL,
  formatDuration,
  groupStepLog,
  stepKindLabel,
  runActions,
  triggerLabel,
  type DeployPanel,
  type DeployRun,
  type DeployRunAction,
  type DeploymentLogLine,
  type EnvironmentSecretReadiness,
} from '../../state/deploy-area.model';
import { DeploySecretGapsComponent } from '../deploy-secret-gaps/deploy-secret-gaps';
import { runStateTone } from '../../state/deploy-status-tone';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { RollbackOfferComponent } from '../rollback-offer/rollback-offer';
import type { RollbackOffer } from '../../state/rollback-offer.model';
import { PrincipalNamePipe, principalName } from '../../../../pipes/principal-name.pipe';
import { ClientService } from '../../../../services/client.service';

export interface DeployRunActionState {
  busy: DeployRunAction | null;
  error: string | null;
}

const ACTION_LABEL: Record<DeployRunAction, string> = {
  approve: 'Approve', reject: 'Reject', cancel: 'Abort run', retry: 'Retry step', skip: 'Skip step', abort: 'Abort run',
};

/** Detail drawer of one AGT-3201 deploy run: facts, approval, steps with their log. Escape closes it. */
@Component({
  selector: 'app-deploy-run-drawer',
  standalone: true,
  imports: [PrincipalNamePipe, DatePipe, DecimalPipe, PercentPipe, TitleCasePipe, SidesheetComponent, StatusIndicatorComponent,
    DisclosureMarkerComponent, RollbackOfferComponent, DeploySecretGapsComponent],
  templateUrl: './deploy-run-drawer.html',
  styleUrl: './deploy-run-drawer.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DeployRunDrawerComponent {
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly clients = inject(ClientService);
  private lastRunId: string | null = null;
  readonly run = input.required<DeployRun>();
  readonly log = input.required<DeployPanel<DeploymentLogLine[]>>();
  readonly action = input<DeployRunActionState>({ busy: null, error: null });
  /** F14: secrets this run's release misses in its environment; null while unknown. */
  readonly secrets = input<EnvironmentSecretReadiness | null>(null);
  readonly openSecrets = output<string>();
  readonly act = output<DeployRunAction>();
  readonly skip = output<string>();
  readonly skipReason = signal('');
  readonly closeRequest = output<void>();
  /** F13: the rollback of the run's environment, offered while the run's release is current there. */
  readonly rollbackOffer = input<RollbackOffer | null>(null);
  readonly rollbackBusy = input(false);
  readonly now = input<number>(Date.now());
  readonly rollback = output<string>();

  readonly title = computed(() => `${triggerLabel(this.run().trigger)} to ${this.run().environmentName}`);
  readonly subtitle = computed(() => this.run().releaseVersion ? `Release ${this.run().releaseVersion}` : this.run().releaseId);
  readonly duration = computed(() => formatDuration(this.run().startedAt, this.run().finishedAt));
  readonly approval = computed<{ tone: StatusTone; label: string }>(() => {
    const run = this.run();
    if (run.approvedBy) return { tone: 'success', label: `Approved by ${principalName(this.clients, run.approvedBy)}` };
    if (run.automaticApproval) return { tone: 'success', label: 'Automatic' };
    if (run.state === 'awaiting-approval') return { tone: 'warning',
      label: run.approvalRequest ? 'Waiting for the Owner' : 'Waiting for an Owner or Maintainer' };
    return { tone: 'neutral', label: run.steps.some(step => step.name === 'approval') ? 'Not approved' : 'Not required' };
  });
  readonly actions = computed(() => runActions(this.run().state).map(kind => ({ kind, label: ACTION_LABEL[kind] })));
  readonly logError = computed(() => {
    const log = this.log();
    return log.status === 'error' ? log.message : null;
  });
  readonly steps = computed(() => {
    const log = this.log();
    return groupStepLog(this.run().steps, log.status === 'ready' ? log.value : []);
  });

  protected readonly releaseChecks = computed(() => (this.run().releaseChecks ?? []).map(check => {
    const findings = new Map<string, { id: string; severity: string; name: string; count: number }>();
    for (const finding of check.securityScan?.findings ?? []) {
      const id = JSON.stringify([finding.severity, finding.name]);
      const existing = findings.get(id);
      if (existing) existing.count++;
      else findings.set(id, { ...finding, id, count: 1 });
    }
    return {
      ...check,
      id: `${check.kind}:${check.hostname}`,
      imageName: check.image.split('@')[0],
      findings: [...findings.values()],
    };
  }));
  protected readonly expandedImages = signal<ReadonlySet<string>>(new Set());

  protected toggleImage(id: string): void {
    this.expandedImages.update(current => {
      const expanded = new Set(current);
      if (expanded.has(id)) expanded.delete(id);
      else expanded.add(id);
      return expanded;
    });
  }

  protected readonly stateLabel = RUN_STATE_LABEL;
  protected readonly runTone = runStateTone;
  protected readonly stepLabel = STEP_STATE_LABEL;
  protected readonly stepKindLabel = stepKindLabel;

  constructor() {
    effect(() => {
      const id = this.run().id;
      if (id !== this.lastRunId) {
        this.lastRunId = id;
        this.skipReason.set('');
        this.expandedImages.set(new Set());
      }
    });
    // Escape goes through the shared modal stack, so the drawer closes before any surface below it.
    inject(ModalStackService).pushUntilDestroyed('deploy-run-drawer', () => this.closeRequest.emit(), inject(DestroyRef));
    // Move focus into the drawer so keyboard users land on its controls.
    afterNextRender(() => this.host.nativeElement.querySelector<HTMLElement>('[data-testid="sidesheet-close"]')?.focus());
  }
}
