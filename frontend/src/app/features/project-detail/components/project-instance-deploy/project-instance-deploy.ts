import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { formatAge, type DeployPanel } from '../../state/deploy-area.model';
import {
  instanceRunLabel,
  instanceRunTone,
  instanceStepTone,
  shortCommit,
  utcMinute,
  type InstanceDeployView,
} from '../../state/instance-deploy.model';

/**
 * The running Studio instance as the Production environment of its source
 * project (AGT-3879): the live release, its cards, the cards integrated after
 * the live commit, and the latest deploy run. Renders nothing for any other
 * project, where the instance route answers 404.
 */
@Component({
  selector: 'app-project-instance-deploy',
  standalone: true,
  imports: [StatusIndicatorComponent],
  templateUrl: './project-instance-deploy.html',
  styleUrl: './project-instance-deploy.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ProjectInstanceDeployComponent {
  readonly panel = input.required<DeployPanel<InstanceDeployView>>();
  readonly now = input.required<number>();
  readonly openCard = output<string>();
  readonly prepareHold = output<void>();
  readonly holdBusy = input(false);
  readonly holdError = input<string | null>(null);

  readonly view = computed(() => {
    const panel = this.panel();
    return panel.status === 'ready' ? panel.value : null;
  });
  readonly promotionStatus = computed(() => {
    const promotion = this.view()?.promotion;
    if (promotion?.held) return { tone: 'warning' as const, label: 'Owner hold' };
    if (promotion?.rolloutOutcome === 'succeeded') return { tone: 'success' as const, label: 'Promoted' };
    if (promotion?.rolloutOutcome === 'rolled-back') return { tone: 'warning' as const, label: 'Rolled back' };
    if (promotion?.rolloutOutcome === 'partial' || promotion?.rolloutOutcome === 'failed') {
      return { tone: 'danger' as const, label: 'Recovery required' };
    }
    if (promotion?.rolloutOutcome === 'running') return { tone: 'running' as const, label: 'Promotion running' };
    if (promotion?.rolloutOutcome === 'unknown-outcome') return { tone: 'warning' as const, label: 'Deployment outcome unknown' };
    if (promotion?.rolloutOutcome === 'stopped-before-switch') return { tone: 'warning' as const, label: 'Stopped before switch' };
    if (promotion?.expired) return { tone: 'neutral' as const, label: 'Plan expired' };
    if (promotion?.choice === 'hold') return { tone: 'warning' as const, label: 'Held' };
    if (promotion?.choice === 'promote') return { tone: 'success' as const, label: 'Approved' };
    return { tone: 'neutral' as const, label: promotion?.decisionId ? 'Awaiting decision' : 'Awaiting qualified plan' };
  });
  readonly run = computed(() => this.view()?.latestRun ?? null);
  readonly runTone = computed(() => instanceRunTone(this.run()?.state ?? ''));
  readonly runLabel = computed(() => {
    const run = this.run();
    return run ? instanceRunLabel(run, this.view()?.stalledAfterMinutes ?? 30) : 'No deploy reported yet';
  });
  /** Component versions of the live release: server image, engine, runner package, gate worker, review host. */
  readonly components = computed(() => Object.entries(this.view()?.live?.components ?? {}));
  readonly factsPending = computed(() => !this.view()?.factsComputedAtUtc);

  readonly shortCommit = shortCommit;
  readonly utcMinute = utcMinute;
  readonly stepTone = instanceStepTone;

  /** "5 h ago", or "just now". */
  age(iso: string | null): string | null {
    const age = formatAge(iso, this.now());
    return age && age !== 'just now' ? `${age} ago` : age;
  }
}
