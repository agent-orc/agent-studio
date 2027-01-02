import { taskPhoneLayout } from '../../state/phone-layout';
import type { LanePagerEntry } from '../../state/lane-pager.service';
import { TaskReadingService } from '../../../../core/navigation/task-reading.service';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, ViewChild, computed, effect, inject, input, linkedSignal, output, signal } from '@angular/core';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { MenuComponent, type MenuItem, type MenuItemClickEvent } from '@studio/ui/components/menu/index';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { ModalStackService } from '@studio/ui/services/modal-stack.service';
import { NotificationService } from '@studio/ui/services/notification.service';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { cardShortVersion } from '../../../../models/card-short-version';
import { TaskState, type TaskInfo } from '../../../../models/task.model';
import { WEB_AND_CHANGES_SENTENCE, cardMayReadWebAndChangeFiles } from '../../../../domain/tasks/web-access';
import { laneTone as laneToneFor } from '../../../../models/lane-presentation';
import {
  cliTypeLabel, formatDateTime, formatRelativeTime, formatTokens, stateLabel, taskModeIcon, taskModeLabel,
} from '../../../../services/format.util';
import { NowTickService } from '../../../../services/now-tick.service';
import { TaskService } from '../../../../services/task.service';
import { projectIdentity } from '../../../../services/project-identity.util';
import { isCapacityWait } from '../../../../services/run-activity.util';
import { buildThinkingLevelIndicator } from '../../../../services/thinking-level.util';
import { CopyableTaskKeyComponent } from '../../../../components/copyable-task-key/copyable-task-key.component';
import { DecisionFocusDirective } from '../../../../components/decision-focus/decision-focus.directive';
import { ExecutionLocationBadgeComponent } from '../../../../components/execution-location-badge/execution-location-badge.component';
import { ModelLevelIndicatorComponent } from '../../../../components/model-level-indicator/model-level-indicator.component';
import { ModelMigrationBadgeComponent } from '../../../../components/model-migration-badge/model-migration-badge.component';
import { RemoteDispatchRejectionComponent } from '../../../../components/remote-dispatch-rejection/remote-dispatch-rejection.component';
import { ProjectHygieneBadgeComponent } from '../hygiene-strip/project-hygiene-badge/project-hygiene-badge.component';
import { AcceptanceRefusalComponent } from '../acceptance-refusal/acceptance-refusal.component';
import { TaskGoalLinkComponent } from '../task-goal-link/task-goal-link.component';
import { TASK_DETAIL_PRIMARY_SHORTCUT } from '../../task-detail-keyboard.util';
import { runActivityTone, type TaskToolbar } from '../../state/task-toolbar.model';
import { HoverInspectorDirective, cardUsageTarget } from '../../../hover-inspector';
import { IconComponent } from '../../../../components/icon/icon.component';

/** The header's Run or Stop control beside the lane's primary action. */
export interface TaskRunControl {
  kind: 'run' | 'stop';
  busy: boolean;
  disabledReason: string | null;
}

/** Card navigation and actions, followed by the editable title. */
@Component({
  selector: 'app-task-header',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    IconComponent,
    TooltipDirective, MenuComponent, PendingButtonDirective, StatusIndicatorComponent, CopyableTaskKeyComponent,
    DecisionFocusDirective, ExecutionLocationBadgeComponent, ModelLevelIndicatorComponent, ModelMigrationBadgeComponent,
    RemoteDispatchRejectionComponent, ProjectHygieneBadgeComponent, AcceptanceRefusalComponent, HoverInspectorDirective,
    TaskGoalLinkComponent,
  ],
  templateUrl: './task-header.component.html',
  styleUrl: './task-header.component.scss',
})
export class TaskHeaderComponent {
  readonly info = input.required<TaskInfo>();
  readonly shortVersion = computed(() => cardShortVersion(this.info()));
  /** Pager, lane choice and triage cluster; null renders the identity rows only. */
  readonly toolbar = input<TaskToolbar | null>(null);
  readonly mutationsBlocked = input(false);
  readonly defaultThinkingLevel = input<string | null>(null);
  readonly runDuration = input<string | null>(null);
  readonly pipelineAttempt = input<number | null>(null);
  readonly runControl = input<TaskRunControl | null>(null);

  readonly compact = taskPhoneLayout();
  readonly reading = inject(TaskReadingService);
  readonly peers = input<readonly LanePagerEntry[]>([]);
  readonly chatOpen = input(false);
  readonly chatToggle = output<void>();
  readonly showOverview = output<void>();
  readonly changeModel = output<void>();
  readonly openLog = output<void>();
  readonly openEditor = output<void>();
  readonly jump = output<number>();
  readonly moreInfo = linkedSignal({
    source: () => this.info().taskKey,
    computation: () => false,
  });
  readonly state = computed(() => {
    const info = this.info();
    if (info.parkedBlocker) return 'Parked';
    if (info.state === TaskState.Escalated) return stateLabel(info.state);
    if (info.blockedBy?.length) return 'Blocked';
    if (info.needsInput) return 'Needs input';
    if (info.state === TaskState.HumanReview) return 'You decide: accept or send back';
    return stateLabel(info.state);
  });
  readonly stateTone = computed(() => {
    const info = this.info();
    if (info.parkedBlocker || info.blockedBy?.length || info.needsInput || info.state === TaskState.Escalated) return 'warning' as const;
    if (info.state === TaskState.Completed) return 'success' as const;
    return 'info' as const;
  });
  readonly moreItems = computed<MenuItem[]>(() => [
    { kind: 'row', id: 'copy-link', label: 'Copy link' },
    { kind: 'row', id: 'open-editor', label: 'Open in VS Code' },
    { kind: 'row', id: 'change-model', label: 'Change model',
      disabled: this.mutationsBlocked() || this.info().state === TaskState.Completed || this.info().state === TaskState.Archive },
    { kind: 'row', id: 'full-log', label: 'Full CLI log' },
    { kind: 'row', id: 'details', label: this.moreInfo() ? 'Hide card details' : 'Show card details' },
    ...(this.toolbar()?.triage.menuItems ?? []).map(item =>
      item.kind === 'row' && this.mutationsBlocked() ? { ...item, disabled: true } : item),
  ]);
  readonly back = output<void>();
  readonly previousTask = output<void>();
  readonly nextTask = output<void>();
  readonly laneChange = output<Event>();
  readonly triagePrimary = output<void>();
  readonly triageMenuItem = output<MenuItemClickEvent>();
  readonly run = output<void>();
  readonly stop = output<void>();
  /** After a successful rename, so the detail re-fetches the task. */
  readonly titleSaved = output<void>();

  readonly primaryShortcut = TASK_DETAIL_PRIMARY_SHORTCUT;
  readonly runActivityTone = runActivityTone;
  private readonly now = inject(NowTickService).now;

  readonly overflowOpen = signal(false);
  readonly overflowAnchor = signal<HTMLElement | null>(null);

  readonly identity = computed(() => projectIdentity(this.info().projectName));
  readonly executionLocation = computed(() => {
    const execution = this.info().executionLocation;
    return !execution || execution.state === 'no-active-execution' ? null : execution;
  });

  readonly capacityWait = computed(() => isCapacityWait(this.info()));

  /** Planning, research and concept cards carry a mode badge; coding cards stay quiet. */
  readonly modeBadge = computed(() => {
    const mode = this.info().mode;
    if (mode !== 'planning' && mode !== 'research' && mode !== 'concept') return null;
    return { mode, icon: taskModeIcon(mode), label: taskModeLabel(mode) };
  });

  /** AGT-5655: web access together with file changes is an exception, so the page says it. */
  readonly webAccessNotice = computed(() =>
    cardMayReadWebAndChangeFiles(this.info()) ? WEB_AND_CHANGES_SENTENCE : null);

  readonly model = computed(() => this.info().execution?.model ?? this.info().model ?? null);
  readonly thinkingLevel = computed(() => buildThinkingLevelIndicator(
    this.info().execution, this.info().thinkingLevel, this.defaultThinkingLevel(), this.model(),
  ));
  readonly modelTooltip = computed(() => [
    `Model ID: ${this.model() ?? 'Not set'}`,
    `Thinking level: ${this.thinkingLevel()?.effective ?? 'CLI default'}`,
    `CLI: ${this.info().cliType ? cliTypeLabel(this.info().cliType!) : 'Not set'}`,
  ].join('\n'));

  /** Tokens and estimated cost of every recorded call, when the card has any. */
  readonly usage = computed(() => {
    const summary = this.info().tokenSummary;
    if (!summary || summary.totalTokens <= 0) return null;
    const cost = summary.estimatedApiCostUsd;
    return {
      tokens: `${formatTokens(summary.totalTokens)} tok`,
      cost: cost == null ? null : `$${cost.toFixed(2)}${summary.allModelsPriced === false ? '+' : ''}`,
      label: `Token usage: ${formatTokens(summary.totalTokens)} tokens`
        + (cost == null ? '' : `, ${summary.allModelsPriced === false ? 'at least ' : ''}$${cost.toFixed(2)}`),
    };
  });

  /** AGT-5028: the usage chip opens the card's token and cost breakdown on hover or focus. */
  readonly usageInspector = computed(() => this.usage() ? cardUsageTarget(this.info()) : null);

  readonly reviewRound = computed(() => {
    const budget = this.info().reviewProjection?.roundBudget;
    return budget && budget.delivered > 0 ? budget : null;
  });

  readonly created = computed(() => {
    const createdAt = this.info().createdAt;
    const relative = formatRelativeTime(createdAt, this.now());
    return relative ? { label: `created ${relative}`, tooltip: formatDateTime(createdAt) } : null;
  });

  laneTone(state: string): string {
    return laneToneFor(state);
  }

  /** A lane the dropdown already lists; anything else gets an extra option. */
  isStandardLane(state: string): boolean {
    return this.toolbar()?.laneOptions.some(option => option.state === state) ?? false;
  }

  stateLabel(state: string): string {
    return stateLabel(state);
  }

  onToggleOverflow(event: MouseEvent): void {
    event.stopPropagation();
    this.overflowAnchor.set(event.currentTarget as HTMLElement);
    this.overflowOpen.update(open => !open);
  }

  closeOverflow(): void {
    this.overflowOpen.set(false);
  }

  onOverflowItemClick(event: MenuItemClickEvent): void {
    this.overflowOpen.set(false);
    switch (event.id) {
      case 'copy-link': void this.copyLink(); break;
      case 'open-editor': this.openEditor.emit(); break;
      case 'change-model': this.changeModel.emit(); break;
      case 'full-log': this.openLog.emit(); break;
      case 'details': this.moreInfo.update(shown => !shown); break;
      default:
        if (!this.mutationsBlocked()) this.triageMenuItem.emit(event);
    }
  }

  private async copyLink(): Promise<void> {
    try {
      await navigator.clipboard.writeText(location.href);
      this.notifications.success('Link copied');
    } catch {
      this.notifications.error('Could not copy the link');
    }
  }

  onRunControl(control: TaskRunControl): void {
    if (control.busy || control.disabledReason) return;
    if (control.kind === 'run') this.run.emit();
    else this.stop.emit();
  }

  // --- title rename ------------------------------------------------------
  private readonly tasks = inject(TaskService);
  private readonly notifications = inject(NotificationService);
  private readonly modalStack = inject(ModalStackService);
  private releaseEscape: (() => void) | null = null;

  readonly editingTitle = signal(false);
  readonly titleDraft = signal('');
  /**
   * The saved title paints at once and drops when the task carries it. It
   * belongs to the task it was saved for: paging to the next task in the same
   * header never shows it.
   */
  private readonly optimisticTitle = signal<{ taskId: string; title: string } | null>(null);
  readonly title = computed(() => {
    const info = this.info();
    const saved = this.optimisticTitle();
    return saved?.taskId === info.id ? saved.title : (info.title || info.id);
  });

  private readonly clearOptimisticTitle = effect(() => {
    const saved = this.optimisticTitle();
    const info = this.info();
    if (saved && (saved.taskId !== info.id || (info.title || info.id) === saved.title)) this.optimisticTitle.set(null);
  });

  @ViewChild('titleInput') private titleInput?: ElementRef<HTMLInputElement>;
  private readonly focusOnEdit = effect(() => {
    if (this.editingTitle()) queueMicrotask(() => this.titleInput?.nativeElement.select());
  });

  constructor() {
    inject(DestroyRef).onDestroy(() => this.endTitleEdit());
  }

  startTitleEdit(): void {
    if (this.editingTitle()) return;
    this.titleDraft.set(this.title());
    this.editingTitle.set(true);
    // Escape cancels the rename instead of closing the task.
    this.releaseEscape = this.modalStack.push('task-header-title-edit', () => {
      this.endTitleEdit();
      return true;
    });
  }

  endTitleEdit(): void {
    this.editingTitle.set(false);
    this.releaseEscape?.();
    this.releaseEscape = null;
  }

  saveTitle(): void {
    if (!this.editingTitle()) return;
    const next = this.titleDraft().trim();
    this.endTitleEdit();
    if (!next || next === this.title()) return;
    const info = this.info();
    this.optimisticTitle.set({ taskId: info.id, title: next });
    this.tasks.setJobTitle(info.id, next, info.watchPath).subscribe({
      next: () => this.titleSaved.emit(),
      error: () => {
        if (this.optimisticTitle()?.taskId === info.id) this.optimisticTitle.set(null);
        this.notifications.warning('The new title could not be saved. The previous title was restored.', 'Title save failed');
      },
    });
  }
}
