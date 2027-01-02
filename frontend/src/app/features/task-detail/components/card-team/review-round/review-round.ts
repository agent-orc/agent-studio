import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, input, output } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { HostAliasService } from '../../../../../components/identity-chip/host-alias.service';
import type { CardReviewRound, CardTeamView } from '../../../../../models/card-team.model';
import type { TaskInfo } from '../../../../../models/task.model';
import { MISSING, aspectLabel, objects, roundText } from '../card-team-text';
import { ConditionObjectionComponent } from '../condition-objection/condition-objection';

/** One review round in words: result, time, machine and what each aspect found (AGT-5870). */
@Component({
  selector: 'app-review-round',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, ConditionObjectionComponent, DatePipe, StatusIndicatorComponent],
  templateUrl: './review-round.html',
  styleUrl: './review-round.scss',
})
export class ReviewRoundComponent {
  private readonly hosts = inject(HostAliasService);
  readonly info = input.required<TaskInfo>();
  readonly team = input.required<CardTeamView>();
  readonly round = input.required<CardReviewRound>();
  readonly checked = output<void>();

  protected readonly missing = MISSING;
  protected readonly label = aspectLabel;
  protected readonly state = roundText;
  protected readonly machine = computed(() => {
    const id = this.round().machine;
    return id ? this.hosts.display(id) : { label: MISSING, tooltip: null };
  });
  /** The conditions this round left open. An earlier round no longer has its answers. */
  protected readonly objections = computed(() => {
    const { conditions } = this.team();
    return conditions.attemptId === this.round().attemptId ? conditions.items.filter(objects) : [];
  });
}
