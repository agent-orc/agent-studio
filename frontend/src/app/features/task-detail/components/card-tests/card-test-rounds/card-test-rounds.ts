import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { HostAliasService } from '../../../../../components/identity-chip/host-alias.service';
import { taskPanePath } from '../../../../../core/navigation/task-detail-pane';
import type { CardCheck, CardDevelopCheck, CardTestRound } from '../../../../../models/card-tests.model';
import { MISSING, checksText, durationText, repeatText, resultText } from '../card-tests-text';

interface CheckRow { id: string; label: string; check: CardCheck }

/** The checks of each review round and the check after the merge. */
@Component({
  selector: 'app-card-test-rounds',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, DatePipe, DisclosureMarkerComponent, StatusIndicatorComponent],
  templateUrl: './card-test-rounds.html',
  styleUrl: './card-test-rounds.scss',
})
export class CardTestRoundsComponent {
  private readonly hosts = inject(HostAliasService);
  readonly rounds = input.required<readonly CardTestRound[]>();
  readonly develop = input.required<CardDevelopCheck>();

  protected readonly missing = MISSING;
  protected readonly checks = checksText;
  protected readonly duration = durationText;
  protected readonly result = resultText;
  protected readonly repeat = repeatText;
  protected readonly failuresOpen = signal(false);

  protected readonly rows = computed<readonly CheckRow[]>(() => [
    ...this.rounds().map(round => ({ id: round.attemptId, label: `Round ${round.number}`, check: round })),
    ...(this.develop().state === 'checked' ? [{ id: 'develop', label: this.develop().branch, check: this.develop() }] : []),
  ]);
  protected readonly waiting = computed(() => this.develop().state === 'waiting');
  protected readonly failures = computed(() => this.rows().filter(row => row.check.failedChecks.length > 0));
  protected readonly failureCount = computed(() =>
    this.failures().reduce((sum, row) => sum + row.check.failedChecks.length, 0));
  protected readonly repairHref = computed(() => {
    const card = this.develop().repairCard;
    return card ? `#${taskPanePath(card, 'tests')}` : null;
  });

  protected machine(id: string | null): { label: string; tooltip: string | null } {
    if (!id) return { label: MISSING, tooltip: null };
    const host = this.hosts.display(id);
    return { label: host.label, tooltip: host.tooltip };
  }
}
