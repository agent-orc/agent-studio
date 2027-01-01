import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal, viewChildren, type ElementRef } from '@angular/core';
import { FirstLoadComponent } from '../../../../components/first-load/first-load';
import { TeamStandstillComponent } from '../../../../components/team-standstill/team-standstill';
import { TaskState } from '../../../../models/task.model';
import { TechnicalDetailsComponent } from '../../../../components/technical-details/technical-details';
import { ProjectLookupService } from '../../../../services/project-lookup.service';
import { TaskReferenceNavigationService } from '../../../../services/task-reference-navigation.service';
import { attentionAge } from '../../models/operator-attention.model';
import { OperatorAttentionService } from '../../services/operator-attention.service';
import type { FirstLoadRead } from '../../../../utils/first-load';
import type { DecisionQueueRow } from '../decision-queue';
import { DecisionOwnerReasonComponent } from '../decision-owner-reason/decision-owner-reason';
import type { decisionWaitingGroups, WaitingRow } from '../decision-waiting';

@Component({
  selector: 'app-decision-waiting-list',
  imports: [AppTooltipDirective, DecisionOwnerReasonComponent, FirstLoadComponent, TeamStandstillComponent, TechnicalDetailsComponent],
  templateUrl: './decision-waiting-list.html',
  styleUrl: './decision-waiting-list.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionWaitingListComponent {
  readonly panels = input.required<ReturnType<typeof decisionWaitingGroups>>();
  /** Whether the panels come from an answer (AGT-5403). */
  readonly read = input.required<FirstLoadRead>();
  readonly selectedId = input<string | null>(null);
  readonly inspectRequested = output<string>();
  readonly selectionRequested = output<string>();
  readonly roundRequested = output<WaitingRow>();
  /** AGT-5490: the Owner asks to accept these cards; the desk opens the confirmation. */
  readonly acceptRequested = output<readonly WaitingRow[]>();
  protected readonly humanReview = TaskState.HumanReview;
  readonly decisions = input.required<readonly DecisionQueueRow[]>();
  private readonly buttons = viewChildren<ElementRef<HTMLButtonElement>>('decisionRow');
  protected readonly attention = inject(OperatorAttentionService);
  private readonly references = inject(TaskReferenceNavigationService);
  private readonly projects = inject(ProjectLookupService);

  private readonly picks = signal<ReadonlySet<string>>(new Set());
  protected readonly selectableRows = computed(() => this.panels().flatMap(panel => panel.groups)
    .flatMap(group => group.owner ? group.rows : []).filter(row => row.decision?.item.ownerAcceptance?.selectable));
  /** Only what the group still shows counts: an accepted card leaves the selection with its row. */
  protected readonly picked = computed(() => this.selectableRows().filter(row => this.picks().has(row.id)));

  protected pick(rows: readonly WaitingRow[], selected: boolean): void {
    const ids = new Set(rows.map(row => row.id));
    const others = this.picked().map(row => row.id).filter(id => !ids.has(id));
    this.picks.set(new Set(selected ? [...others, ...ids] : others));
  }

  protected age(at: string): string {
    return attentionAge(at, Date.now());
  }

  protected openCard(row: WaitingRow): void {
    if (!row.key) return;
    const release = row.decision?.item.pendingRelease;
    if (release) {
      this.references.openCreatedTask(release.watchPath, release.jobId);
      return;
    }
    if (row.task?.watchPath) {
      this.references.openCreatedTask(row.task.watchPath, row.task.id);
      return;
    }
    const project = this.projects.allProjects().find(entry => entry.id === row.project || entry.displayName === row.project);
    if (project) {
      this.references.openCreatedTask(project.storageLocation, row.key);
      return;
    }
    this.references.openReferenceOrNotify(row.key);
  }

  protected onQueueKey(event: KeyboardEvent): void {
    const buttons = this.buttons();
    const index = buttons.findIndex(button => button.nativeElement === event.currentTarget);
    const offsets: Record<string, number> = {
      ArrowDown: (index + 1) % buttons.length,
      ArrowUp: (index + buttons.length - 1) % buttons.length,
      Home: 0,
      End: buttons.length - 1,
    };
    const position = offsets[event.key];
    const next = this.decisions()[position];
    if (!next) return;
    event.preventDefault();
    this.selectionRequested.emit(next.item.id);
    buttons[position]?.nativeElement.focus();
  }
}
