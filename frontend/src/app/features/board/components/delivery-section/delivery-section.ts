import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, output, signal } from '@angular/core';
import { BOARD_PAGE_SIZE, type GroupedJobsResponse, type TaskInfo } from '../../../../models/task.model';
import { forkJoin } from 'rxjs';
import { TaskService } from '../../../../services/task.service';
import {
  DELIVERY_COPY,
  deliveryHealthLabel,
  deliveryRunLabel,
} from '../../../../models/delivery-presentation';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { deliveryStatusTone } from './delivery-status-tone';
import { DeliveryColumnsService } from '../../../deployments/services/delivery-columns.service';
import { LaneCollapseService } from '../../state/lane-collapse.service';
import { TaskCardComponent } from '../task-card/task-card.component';
import { buildDeliveryGroup, deliveryRef, type BoardDeliveryColumn } from '../board-lane-layout.util';

const FURTHEST_ONLY_KEY = 'deliveryFurthestOnly';
const GROUP_COLLAPSE_KEY = 'delivery-group';

/**
 * The board's Delivery group after "Done & Decide" (AGT-3276 D5 L-B): one
 * column per environment from the `deploy/lanes` read model. Each column
 * header carries the release version, last run state and time, health and a
 * pending-approval pill; the body lists landed cards, then a "Waiting"
 * divider and the waiting cards. Tiles are the standard task card.
 *
 * The host is the board's lane-group container, so the shell owns focus and
 * sizing; columns collapse through {@link LaneCollapseService} like lanes.
 */
@Component({
  selector: 'app-delivery-section',
  standalone: true,
  imports: [AppTooltipDirective, DatePipe, DisclosureMarkerComponent, StatusIndicatorComponent, TaskCardComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './delivery-section.html',
  styleUrl: './delivery-section.scss',
  host: {
    '[style.display]': "visible() ? null : 'none'",
    '[class.delivery--empty]': '!visible()',
    '[class.delivery--collapsed]': 'groupCollapsed()',
    '[style.flex-grow]': 'expandedColumns()',
  },
})
export class DeliverySectionComponent {
  private readonly jobs = inject(TaskService);
  private readonly source = inject(DeliveryColumnsService);
  private readonly collapse = inject(LaneCollapseService);

  /** Projects the board shows; one project per board tab, every project on the workspace board. */
  readonly projects = input<readonly string[]>([]);
  /** The filtered board feed; the section renders only cards it carries. */
  readonly tasks = input<readonly TaskInfo[]>([]);
  readonly references = input<NonNullable<GroupedJobsResponse['laneReferences']>>({});
  private readonly pages = signal<Record<string, number>>({});
  private readonly hydrated = signal<ReadonlyMap<string, TaskInfo>>(new Map());
  readonly loadingCards = signal(false);
  readonly loadCardsFailed = signal(false);
  private readonly retryCards = signal(0);
  readonly mobileColumnId = input<string | null>(null);
  readonly mutationsBlocked = input(false);
  readonly jobClick = output<TaskInfo>();

  readonly copy = DELIVERY_COPY;
  readonly runLabel = deliveryRunLabel;
  readonly healthLabel = deliveryHealthLabel;
  readonly statusTone = deliveryStatusTone;
  readonly error = this.source.error;
  readonly furthestOnly = signal(readStoredFlag());
  readonly group = computed(() => buildDeliveryGroup(this.source.responses(), this.tasks(), this.furthestOnly(), {
    references: Object.values(this.references()).flat(),
    hydrated: this.hydrated(),
    pages: this.pages(),
  }));
  /** Count matches the header, including the active furthest-only display option. */
  readonly visible = computed(() => {
    const group = this.group();
    return group.count > 0 || group.columns.some((column) =>
      column.approvalPending || column.headers.some((head) => head.run?.state === 'failed'));
  });
  readonly railHint = computed(() => this.group().columns.map(column => [
    column.title,
    column.approvalPending && 'Approval pending',
    this.failedRun(column) && 'Run failed',
  ].filter(Boolean).join(' · ')).join('\n'));
  readonly groupCollapsed = computed(() => this.collapse.isLaneCollapsed(GROUP_COLLAPSE_KEY));
  readonly multiProject = computed(() => this.projects().length > 1);
  /** Grows the group like the lane groups: in proportion to its expanded columns. */
  readonly expandedColumns = computed(() => this.group().columns.filter((column) => !this.collapsed(column)).length);

  showMore(column: BoardDeliveryColumn): void {
    this.pages.update(pages => ({ ...pages, [column.id]: (pages[column.id] ?? 0) + 1 }));
  }

  retryCardLoad(): void {
    this.retryCards.update(value => value + 1);
  }

  toggleGroup(): void {
    this.collapse.toggleLaneCollapse(GROUP_COLLAPSE_KEY);
  }

  failedRun(column: BoardDeliveryColumn): boolean {
    return column.headers.some((head) => head.run?.state === 'failed');
  }

  constructor() {
    effect(() => this.source.watch(this.projects()));
    // A changed board publication may have moved or refreshed any of these cards.
    effect(() => {
      this.references();
      this.hydrated.set(new Map());
    });
    effect(onCleanup => {
      this.retryCards();
      const columns = this.groupCollapsed() ? [] : this.group().columns.filter(column => !this.collapsed(column));
      const missing = new Map(columns.flatMap(column => column.missing)
        .map(reference => [deliveryRef(reference.projectName, reference.key), reference]));
      this.loadCardsFailed.set(false);
      this.loadingCards.set(missing.size > 0);
      if (missing.size === 0) return;

      const references = [...missing.values()];
      const requests = [];
      for (let offset = 0; offset < references.length; offset += BOARD_PAGE_SIZE) {
        requests.push(this.jobs.getBoardCards(references.slice(offset, offset + BOARD_PAGE_SIZE)));
      }
      const subscription = forkJoin(requests).subscribe({
        next: pages => {
          const cards = pages.flat();
          const resolved = new Map(cards.map(task => [deliveryRef(task.projectName, task.key || task.displayKey || task.id), task]));
          // Missing references can vanish between the board snapshot and this read.
          // Wait for a new snapshot or an explicit retry instead of chasing them.
          if (resolved.size < missing.size) {
            this.loadingCards.set(false);
            this.loadCardsFailed.set(true);
            return;
          }
          this.hydrated.update(previous => new Map([...previous, ...resolved]));
        },
        error: () => {
          this.loadingCards.set(false);
          this.loadCardsFailed.set(true);
        },
      });
      onCleanup(() => subscription.unsubscribe());
    });
    inject(DestroyRef).onDestroy(() => this.source.watch([]));
  }

  toggleFurthestOnly(): void {
    const next = !this.furthestOnly();
    this.furthestOnly.set(next);
    try {
      localStorage.setItem(FURTHEST_ONLY_KEY, String(next));
    } catch (error) {
      console.warn('Delivery display option not persisted', error);
    }
  }

  collapsed(column: BoardDeliveryColumn): boolean {
    return this.collapse.isLaneCollapsed(collapseKey(column));
  }

  toggle(column: BoardDeliveryColumn): void {
    this.collapse.toggleLaneCollapse(collapseKey(column));
  }
}

function collapseKey(column: BoardDeliveryColumn): string {
  return `delivery:${column.id}`;
}

function readStoredFlag(): boolean {
  try {
    return localStorage.getItem(FURTHEST_ONLY_KEY) === 'true';
  } catch {
    return false;
  }
}
