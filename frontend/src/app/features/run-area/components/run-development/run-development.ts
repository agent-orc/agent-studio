import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { map, timer } from 'rxjs';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ModelLevelIndicatorComponent } from '../../../../components/model-level-indicator/model-level-indicator.component';
import { TaskState, type TaskInfo } from '../../../../models/task.model';
import { laneName, laneTone } from '../../../../models/lane-presentation';
import { laneAge, openTasksIn } from '../../../../models/work-lanes';
import { cliTypeLabel } from '../../../../services/format.util';
import { TaskService } from '../../../../services/task.service';
import { taskReference } from '../../../work-area';
import {
  completedOnDay, completedSince, deployNumber, formatUtc, liveDeploy, readyOldestFirst, recentlyCompleted, shortSha, studioInstallation,
} from '../../models/run-figures';
import { readValue, runRead } from '../../models/run-read';
import type { RunMatrix } from '../../models/run-sources';
import { recentDeployRecords } from '../../models/run-deploy-records';

/** The fields of `GET /api/develop-states` the page reads. */
interface DevelopStateRow {
  readonly project: string;
  readonly developState: 'green' | 'running' | 'red' | null;
  readonly lastGreenSha: string | null;
  readonly quarantinedCount?: number;
  readonly lineStop?: string | null;
}

const DEVELOP_TONE: Record<string, StatusTone> = { green: 'success', running: 'running', red: 'danger' };
const DEVELOP_LABEL: Record<string, string> = { green: 'Green', running: 'Verifying', red: 'Red' };

/**
 * Increment 3 Development page (AGT-5023), Overview and Completed tabs: what
 * runs on the board now, what waits in Ready, what production runs and the
 * develop state of every project. Cards come from the board feed
 * (`TaskService`), production from `GET /api/deploy/matrix`, develop from
 * `GET /api/develop-states`.
 */
@Component({
  selector: 'app-run-development',
  imports: [ModelLevelIndicatorComponent, StatusIndicatorComponent],
  templateUrl: './run-development.html',
  styleUrl: './run-development.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunDevelopmentComponent {
  readonly view = input.required<'overview' | 'completed'>();

  private readonly tasks = inject(TaskService);
  private readonly clock = toSignal(timer(0, 60_000).pipe(map(() => Date.now())), { initialValue: Date.now() });

  private readonly http = inject(HttpClient);
  protected readonly matrix = runRead(this.http.get<RunMatrix>('/api/deploy/matrix'));
  protected readonly developStates = runRead(this.http.get<DevelopStateRow[]>('/api/develop-states'));
  protected readonly developRows = computed(() => readValue(this.developStates()) ?? []);
  protected readonly production = computed(() => studioInstallation(readValue(this.matrix())));
  protected readonly deployRecords = runRead(recentDeployRecords(this.http));
  protected readonly currentDeploy = computed(() =>
    liveDeploy(this.production()?.installation, readValue(this.deployRecords())?.items ?? []));
  protected readonly productionNumber = computed(() => deployNumber(this.currentDeploy()));
  protected readonly verificationStep = computed(() => this.currentDeploy()?.steps?.find(
    step => /^(?:full[ _-]+)?verification$/i.test(step.name) || step.name.toLowerCase() === 'gate_verify'));
  protected readonly decisionStep = computed(() => this.currentDeploy()?.steps?.find(
    step => step.name.toLowerCase() === 'decision'));

  protected readonly inProgress = computed(() => this.tasks.grouped().progress ?? []);
  protected readonly autoReview = computed(() => this.tasks.grouped().autoReview ?? []);
  protected readonly running = computed(() => openTasksIn(this.tasks.grouped(), [TaskState.Progress, TaskState.AutoReview]));
  protected readonly ready = computed(() => readyOldestFirst(this.tasks.grouped()));
  protected readonly nextReady = computed(() => this.ready().slice(0, 8));
  protected readonly completed = computed(() => this.tasks.grouped().completed ?? []);
  protected readonly completedToday = computed(() => completedOnDay(this.tasks.grouped(), this.clock()));
  protected readonly recent = computed(() => recentlyCompleted(this.tasks.grouped()));
  protected readonly sinceProduction = computed(() =>
    completedSince(this.completed(), this.production()?.installation.sinceUtc ?? null));

  protected readonly cliLabel = cliTypeLabel;
  protected readonly laneName = laneName;
  protected readonly laneTone = laneTone;
  protected readonly reference = taskReference;
  protected readonly utc = formatUtc;
  protected readonly sha = shortSha;

  protected age(task: TaskInfo): string {
    return laneAge(task, this.clock());
  }

  protected developTone(state: string | null | undefined): StatusTone {
    return (state && DEVELOP_TONE[state]) || 'neutral';
  }

  protected developLabel(state: string | null | undefined): string {
    return (state && DEVELOP_LABEL[state]) || 'Not verified';
  }

  protected stepTone(outcome: string | null): StatusTone {
    if (outcome === 'succeeded') return 'success';
    if (outcome === 'failed') return 'danger';
    if (outcome === 'running') return 'running';
    return 'neutral';
  }

  protected stepLabel(outcome: string | null): string {
    return outcome ? outcome[0].toUpperCase() + outcome.slice(1) : 'Recorded';
  }
}
