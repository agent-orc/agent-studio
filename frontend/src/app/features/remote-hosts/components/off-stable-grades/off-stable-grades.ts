import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { DatePipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import { SectionHeaderComponent } from '@studio/ui/components/section-header/section-header.component';
import { laneName } from '../../../../models/lane-presentation';
import { TaskState } from '../../../../models/task.model';
import { TaskReferenceNavigationService } from '../../../../services/task-reference-navigation.service';

/** Mirrors backend `OffStableGradedCard`. */
export interface OffStableGradedCard {
  taskKey: string;
  id: string;
  projectName: string;
  title: string;
  lane: string;
  attemptId: string;
  gradedAt: string | null;
  workerReleaseId: string | null;
  /** The grade report's `workerReleaseStable` sentence (AGT-3689). */
  notice: string;
}

/** Rows shown at first and added by each press of the button. */
const PAGE_SIZE = 20;

/**
 * AGT-3845: the cards whose latest Remote Review grade came from a review role
 * that did not run the Stable build, with a link to each card. Each card's
 * detail offers a fresh review on the current build. Absent when there is none.
 * AGT-5680: folded by default. Accepted and archived cards need no action, so
 * they are counted and never listed.
 */
@Component({
  selector: 'app-off-stable-grades',
  standalone: true,
  imports: [AppTooltipDirective, DatePipe, SectionHeaderComponent],
  templateUrl: './off-stable-grades.html',
  styleUrl: './off-stable-grades.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class OffStableGradesComponent {
  private readonly http = inject(HttpClient);
  private readonly navigation = inject(TaskReferenceNavigationService);
  readonly reloadToken = input(0);
  readonly cards = signal<readonly OffStableGradedCard[]>([]);
  readonly expanded = signal(false);
  private readonly limit = signal(PAGE_SIZE);
  /** Cards that can still get a fresh review, in the server's order: newest grade first. */
  private readonly openCards = computed(() => this.cards()
    .filter(card => card.lane !== TaskState.Completed && card.lane !== TaskState.Archive));
  readonly shownCards = computed(() => this.openCards().slice(0, this.limit()));
  readonly settledCount = computed(() => this.cards().length - this.openCards().length);
  /** How many rows the next press adds; 0 hides the button. */
  readonly nextCount = computed(() => Math.min(PAGE_SIZE, this.openCards().length - this.shownCards().length));
  readonly laneName = laneName;

  private readonly load = effect(onCleanup => {
    this.reloadToken();
    const request = this.http.get<OffStableGradedCard[]>('/api/v1/management/host-releases/off-stable-grades').subscribe({
      next: cards => {
        this.limit.set(PAGE_SIZE);
        this.cards.set(cards ?? []);
      },
      // A failed read leaves the list out rather than claiming there is none.
      error: () => this.cards.set([]),
    });
    onCleanup(() => request.unsubscribe());
  });

  setCollapsed(collapsed: boolean): void {
    this.expanded.set(!collapsed);
    if (collapsed) this.limit.set(PAGE_SIZE);
  }

  showMore(): void { this.limit.update(limit => limit + PAGE_SIZE); }

  openCard(event: MouseEvent, taskKey: string): void {
    event.preventDefault();
    this.navigation.openReferenceOrNotify(taskKey);
  }
}
