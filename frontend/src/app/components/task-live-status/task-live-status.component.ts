import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, Injector, computed, effect, inject, input, signal } from '@angular/core';
import { HostAliasService } from '../identity-chip/host-alias.service';
import type { TaskInfo, TaskLiveStatus } from '../../models/task.model';
import { TaskState } from '../../models/task.model';
import { NowTickService } from '../../services/now-tick.service';
import { deriveActiveTaskRun, isCapacityWait, isTaskRunActive, resolveRunActivityKind, resultUploadHeadline } from '../../services/run-activity.util';
import { PickupHoldComponent } from '../pickup-hold/pickup-hold.component';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { runnerWaitCode, runnerWaitHeadline } from '../../models/ready-wait-reason';
import { TaskReferenceNavigationService } from '../../services/task-reference-navigation.service';
import { TaskService } from '../../services/task.service';
import { ErrorDialogService } from '../../services/error-dialog.service';
import { openReviewLossHost, reviewLossHeadline, type ReviewLossHeadline } from './review-loss-headline';
import { reviewUnclaimableHeadline } from './review-unclaimable-headline';
import { BatchGateService } from '../../services/batch-gate.service';
import { batchMemberFor } from '../../models/batch-gate.model';
import { batchAction, humanReviewAction, nextForHold, nextForTask, postProcessingWait,
  type CauseHold } from './task-live-next';
import { perTaskGateFor, perTaskGateView } from './task-live-per-task-gate';
import {
  activityDetail, capacityWaitHeadline, cliLabel, clock, dependencyWaitHeadline, elapsed, holdHeadline, idleHeadline, latestActivityAt, stepPrefix, timestamp,
} from './task-live-status.util';

export type TaskLiveStatusVariant = 'card' | 'detail';
type LiveTone = 'active' | 'waiting' | 'idle' | 'stalled';
const LIVE_TONE_INDICATOR: Readonly<Record<LiveTone, StatusTone>> = { active: 'running', waiting: 'info', idle: 'neutral', stalled: 'warning' };
export function liveIndicatorTone(tone: string | null | undefined): StatusTone { return LIVE_TONE_INDICATOR[tone as LiveTone] ?? 'neutral'; }

/** Host presented in the active-step detail or remote-run headline, if either exists. */
export function taskLiveStatusHost(task: TaskInfo, aliases: Pick<HostAliasService, 'display'>): string | null {
  if (!task.liveStatus || task.state === TaskState.Escalated) return null;
  let id: string | null | undefined;
  let name: string | null | undefined;
  if (task.liveStatus.activeStep) {
    id = task.executionLocation?.runnerId ?? task.runner?.runnerId;
    name = task.executionLocation?.hostDisplayName || task.runner?.runnerName || task.runner?.hostname;
  } else {
    const run = deriveActiveTaskRun(task);
    if (run?.kind !== 'remote') return null;
    id = run.runnerId;
    name = run.hostDisplayName;
    if (!id && !name) return 'remote host';
  }
  return id || name ? aliases.display(id || name, name).label : null;
}

interface LiveStatusView {
  tone: LiveTone;
  headline: string;
  detail: string | null;
  next: string[];
  perTaskGate?: boolean;
  /** Null when the card has no live status yet, so no attempt is claimed. */
  attempt: number | null;
  /** AGT-3579: runner reason code when the runner is not picking this card. */
  waitReason?: string;
  loss?: ReviewLossHeadline;
  /** AGT-3840: the key the review executor lacks, with its host as a link. */
  unclaimable?: ReviewLossHeadline;
  /** AGT-3617: the cause card this card is held behind, linked from the headline. */
  hold?: CauseHold;
}

const STALE_AFTER_MS = 10 * 60 * 1000;

@Component({
  selector: 'app-task-live-status',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, PickupHoldComponent, StatusIndicatorComponent],
  templateUrl: './task-live-status.component.html',
  styleUrl: './task-live-status.component.scss',
})
export class TaskLiveStatusComponent {
  readonly task = input.required<TaskInfo>();
  readonly variant = input<TaskLiveStatusVariant>('card');
  readonly dense = input(false);
  readonly liveIndicatorTone = liveIndicatorTone;
  private readonly now = inject(NowTickService).now;
  private readonly aliases = inject(HostAliasService);

  /** AGT-4034: a host name for people; a raw runner_<hex> id never reaches the text. */
  private hostLabel(id: string | null | undefined, name: string | null | undefined): string | null {
    if (!id && !name) return null;
    return this.aliases.display(id || name, name).label;
  }
  private readonly injector = inject(Injector);
  private readonly tasks = inject(TaskService);
  private readonly errors = inject(ErrorDialogService);
  private readonly batchGate = inject(BatchGateService);
  readonly switchingToAuto = signal(false);
  private readonly batchMember = computed(() => {
    const task = this.task();
    if (task.state !== TaskState.AutoReview) return null;
    return batchMemberFor(this.batchGate.state(task.projectName)(),
      task.taskKey, task.key, task.displayKey, task.id);
  });
  readonly hasRecordedAttempt = computed(() => (({ liveStatus, execution, runActivity, runner }) =>
    !!(liveStatus?.activeStep || execution || runActivity || runner))(this.task()));

  constructor() {
    effect(onCleanup => {
      const task = this.task();
      if (task.state === TaskState.AutoReview) onCleanup(this.batchGate.watch(task.projectName));
    });
  }

  switchToAuto(event: MouseEvent): void {
    event.stopPropagation();
    if (this.switchingToAuto()) return;
    const project = this.task().projectName;
    this.switchingToAuto.set(true);
    this.tasks.setRunnerMode(project, 'auto-continuous').subscribe({
      next: () => {
        this.switchingToAuto.set(false);
        this.tasks.refresh(true);
      },
      error: error => {
        this.switchingToAuto.set(false);
        this.errors.show(error, {
          title: 'Failed to enable auto-pickup',
          fallbackMessage: 'Failed to enable auto-pickup',
          source: `Project ${project}`,
        });
      },
    });
  }

  readonly openHost = openReviewLossHost;
  readonly capacityWait = computed(() => isCapacityWait(this.task()));
  readonly wrapWait = computed(() => this.capacityWait() || this.task().liveStatus?.queue?.state === 'integration');
  readonly view = computed<LiveStatusView | null>(() => {
    const task = this.task();
    const status = task.liveStatus;
    if (task.state === TaskState.Escalated) return {
      tone: 'stalled', headline: 'Operator decision needed', detail: null,
      next: ['Operator decision'], attempt: status?.attempt ?? null,
    };
    const causeHeld = causeHold(task);
    const perTask = perTaskGateFor(this.batchGate.state(task.projectName)(), task);
    if (perTask && task.state === TaskState.AutoReview) return { ...perTaskGateView(perTask), attempt: status?.attempt ?? null };
    if (!status) {
      if (causeHeld) return holdView(task, causeHeld, null, nextForHold(causeHeld), this.now());
      return task.state === TaskState.HumanReview || task.state === TaskState.Escalated
        ? humanReviewView(task)
        : null;
    }

    const batchWorkflow = batchAction(this.batchMember());
    const next = nextForTask(task, status, causeHeld, batchWorkflow);
    if (isCapacityWait(task)) return capacityWaitView(status, next);
    // The agent has ended; the run still holds its slot until its files are sent.
    const upload = resultUploadHeadline(task);
    const active = status.activeStep;
    if (active && !upload) {
      const startedAt = timestamp(active.startedAt);
      const duration = startedAt === null ? null : elapsed(this.now() - startedAt);
      const startClock = startedAt === null
        ? null
        : new Date(startedAt).toLocaleTimeString('en-US', { hour: '2-digit', minute: '2-digit' });
      const host = taskLiveStatusHost(task, this.aliases);
      const runtime = [
        startClock ? `started ${startClock}` : null,
        duration ? `running ${duration}` : null,
        host ? `on ${host}` : null,
        active.model || null,
        active.cliType ? `via ${cliLabel(active.cliType)}` : null,
      ].filter((part): part is string => !!part);
      return {
        tone: 'active',
        headline: `${stepPrefix(active.kind)}${active.displayName}`,
        detail: runtime.length > 0 ? runtime.join(' · ') : null,
        next,
        attempt: status.attempt,
      };
    }

    const activeRun = deriveActiveTaskRun(task);
    if (activeRun?.kind === 'remote') {
      const startedAt = timestamp(activeRun.startedAt);
      const duration = startedAt === null ? null : elapsed(this.now() - startedAt);
      const host = taskLiveStatusHost(task, this.aliases);
      return {
        tone: 'active',
        headline: upload ?? `Running remote on ${host}`,
        detail: [upload && host ? `on ${host}` : null, duration ? `Active for ${duration}` : null]
          .filter(part => part).join(' · ') || null,
        next,
        attempt: status.attempt,
      };
    }

    // AGT-3617: a card held behind an open cause breaker is skipped by the
    // review claim, so the review queue position it still carries says
    // nothing. The hold, and the card that owns it, is the CURRENT state.
    if (causeHeld) return holdView(task, causeHeld, status.attempt, next, this.now());

    const dependencyWait = dependencyWaitHeadline(task);
    if (dependencyWait) {
      return {
        tone: task.pickupHold?.unsatisfiable ? 'stalled' : 'waiting',
        headline: dependencyWait,
        detail: activityDetail(task, status.latestEventAt, this.now()),
        next,
        attempt: status.attempt,
      };
    }

    // AGT-2818: every other pickup hold (a refused dispatch,
    // a crash cooldown, a pickup-policy refusal) used to fall through to the
    // idle branch and render as "Between steps" while the card was in fact
    // being skipped on every tick. The hold block below carries the specifics.
    const hold = task.pickupHold;
    if (hold) {
      return {
        tone: hold.unsatisfiable ? 'stalled' : 'waiting',
        headline: holdHeadline(hold.mechanism, hold.reason),
        detail: activityDetail(task, status.latestEventAt, this.now()),
        next,
        attempt: status.attempt,
      };
    }

    // AGT-3094: a review executor that holds the lease is working on the card,
    // and a review nothing will pick up again needs an operator. Neither is a
    // wait for a slot.
    if (status.queue?.state === 'reviewing') {
      const since = timestamp(status.queue.since);
      const executor = status.queue.executorId || 'review executor';
      return {
        tone: 'active',
        headline: since === null
          ? `Reviewing on ${executor}`
          : `Reviewing on ${executor} since ${clock(since)}`,
        detail: activityDetail(task, status.latestEventAt, this.now()),
        next,
        attempt: status.attempt,
      };
    }
    // AGT-3840: a refused claim names the missing key and its host ahead of
    // host load; the probe detail is the detail line.
    const unclaimable = reviewUnclaimableHeadline(status.queue);
    if (unclaimable) {
      return {
        tone: 'stalled',
        headline: unclaimable.text,
        unclaimable,
        detail: status.queue?.unclaimable?.detail || activityDetail(task, status.latestEventAt, this.now()),
        next,
        attempt: status.attempt,
      };
    }
    // AGT-3690: a lost review names the cause, the host (a link) and the retry.
    const loss = reviewLossHeadline(status.queue, clock, this.now());
    const lossTone = status.queue?.state === 'retry-scheduled' && !loss?.overdue ? 'waiting' : 'stalled';
    if (loss) return { tone: lossTone, headline: loss.text, loss, detail: activityDetail(task, status.latestEventAt, this.now()), next, attempt: status.attempt };
    if (status.queue?.state === 'stalled') {
      // The headline carries the call to action; the reason names the outcome.
      return {
        tone: 'stalled',
        headline: 'Review stalled · operator decision needed',
        detail: status.queue.reason || activityDetail(task, status.latestEventAt, this.now()),
        next,
        attempt: status.attempt,
      };
    }

    const wait = postProcessingWait(task, status.queue, batchWorkflow);
    if (wait?.kind === 'batch') {
      return {
        tone: 'waiting',
        headline: `Waiting for ${wait.action.toLowerCase()}`,
        detail: activityDetail(task, status.latestEventAt, this.now()),
        next: [wait.action],
        attempt: status.attempt,
      };
    }

    // AGT-3579: the runner recorded why it is not picking this card (mode,
    // slots, quota defer, load throttle, provider limit). The sentence is the
    // runner's own; the headline names the reason the lane header counts.
    const runnerReason = runnerWaitCode(status.queue);
    if (status.queue && runnerReason) {
      const remoteManual = runnerReason === 'manual-mode'
        && task.state === TaskState.Ready
        && !!task.executionLocation?.configuredRunnerId;
      const runnerName = this.hostLabel(task.executionLocation?.configuredRunnerId, task.executionLocation?.hostDisplayName)
        || 'the assigned runner';
      return {
        tone: 'waiting',
        headline: remoteManual
          ? `Pickup is Manual: switch to Auto to let ${runnerName} claim it`
          : runnerWaitHeadline(runnerReason, status.queue.position),
        detail: remoteManual ? null : status.queue.reason || activityDetail(task, status.latestEventAt, this.now()),
        next,
        attempt: status.attempt,
        waitReason: runnerReason,
      };
    }

    const queue = status.queue;
    if (queue) {
      const integration = queue.state === 'integration';
      const queuedHeadline = queue.kind === 'runner' ? 'Queued for runner'
        : integration ? 'Waiting for delivery integration' : 'Waiting for review slot';
      const workflowWait = wait?.kind === 'workflow' && !integration ? wait.action : null;
      const showPosition = queue.position != null && !(integration && queue.reason);
      const headline = workflowWait ? `Waiting for ${workflowWait.toLowerCase()}` : (showPosition
        ? `${queuedHeadline} · position ${queue.position}`
        : queue.reason
          ? `${queuedHeadline} · ${queue.reason}`
          : queuedHeadline);
      return {
        tone: 'waiting',
        headline,
        detail: activityDetail(task, status.latestEventAt, this.now()),
        next,
        attempt: status.attempt,
      };
    }

    // AGT-2703: the backoff verdict is the card's own, derived from the
    // deadline in the payload against this component's clock signal, so the
    // strip leaves the backoff state on its own tick instead of on a poll.
    const activity = task.runActivity;
    const activityKind = resolveRunActivityKind(activity, this.now());
    if (activity && activityKind === 'failed-backoff') {
      const retryAt = timestamp(activity.backoffUntil);
      return {
        tone: 'waiting',
        headline: retryAt === null
          ? 'Retry backoff · waiting for runner'
          : `Retry scheduled ${new Date(retryAt).toLocaleTimeString('en-US', { hour: '2-digit', minute: '2-digit' })}`,
        detail: activity.lastError || activityDetail(task, status.latestEventAt, this.now()),
        next,
        attempt: status.attempt,
      };
    }

    const latestAt = latestActivityAt(task, status.latestEventAt);
    const idleMs = latestAt === null ? null : this.now() - latestAt;
    const activeLane = task.state === TaskState.Progress
      || task.state === TaskState.AutoReview;
    const stalled = activeLane && idleMs !== null && idleMs >= STALE_AFTER_MS;
    // AGT-2378: `runActivity` is classified from the LOCAL slot registry plus the
    // local CLI execution record. A remote run owns the task through a fenced
    // lease and attempt records, not a local process, so it lands on
    // `no-active-run` / `failed-idle` while it is demonstrably running — and this
    // strip then claims "No active run" right next to a live "Run aktiv" pill.
    // Any positive ownership evidence therefore outranks the negative
    // classification. The activity-based "possible hang" hint is deliberately
    // left alone: it is about silence, not about ownership.
    const runActive = isTaskRunActive(task);
    const noActiveRun = activeLane && !runActive
      && (activityKind === 'failed-idle' || activityKind === 'no-active-run');

    return {
      tone: stalled || noActiveRun ? 'stalled' : runActive ? 'active' : 'idle',
      headline: stalled
        ? `No activity for ${elapsed(idleMs!)} · possible hang`
        : noActiveRun
          ? 'No active run'
          : idleHeadline(task.state),
      detail: activityDetail(task, status.latestEventAt, this.now()) ?? 'No recorded activity time',
      next,
      attempt: status.attempt,
    };
  });

  /** Opens the cause card; on a board card the click must not open this card too. */
  openCause(event: Event, causeKey: string): void {
    event.preventDefault();
    event.stopPropagation();
    this.injector.get(TaskReferenceNavigationService).openReferenceOrNotify(causeKey);
  }
}

/** The cause-breaker hold of a Post Processing card, from its durable wait marker. */
function causeHold(task: TaskInfo): CauseHold | null {
  const wait = task.causeWait;
  if (task.state !== TaskState.AutoReview || !wait?.causeKey) return null;
  return {
    causeKey: wait.causeKey,
    summary: wait.summary?.trim() || 'review keeps failing for the same cause',
  };
}

/** AGT-5481: the claimed run has no sign-in yet; its reason and start time replace the running state. */
function capacityWaitView(status: TaskLiveStatus, next: string[]): LiveStatusView {
  return {
    tone: 'waiting',
    headline: capacityWaitHeadline(status.queue?.since),
    detail: status.queue?.reason ?? null,
    next,
    attempt: status.attempt,
    waitReason: runnerWaitCode(status.queue) ?? undefined,
  };
}

function holdView(task: TaskInfo, hold: CauseHold, attempt: number | null, next: string[], now: number): LiveStatusView {
  const since = timestamp(task.causeWait?.since);
  return {
    tone: 'waiting',
    headline: `Held behind ${hold.causeKey}: ${hold.summary}`,
    detail: `Review skips this card until ${hold.causeKey} is resolved or a re-check passes`
      + (since === null ? '' : ` · held for ${elapsed(Math.max(0, now - since))}`),
    next,
    attempt,
    hold,
  };
}

function humanReviewView(task: TaskInfo): LiveStatusView {
  const action = humanReviewAction(task);
  return {
    tone: 'waiting',
    headline: action === 'Delivery integration' ? 'Waiting for delivery integration' : 'Waiting for owner review',
    detail: null,
    next: [action],
    attempt: null,
  };
}
