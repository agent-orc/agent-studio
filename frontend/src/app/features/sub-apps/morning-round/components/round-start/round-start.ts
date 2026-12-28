import { ChangeDetectionStrategy, Component, computed, inject, input, output } from '@angular/core';
import { NowTickService } from '../../../../../services/now-tick.service';
import { GeminiKeyLinkComponent } from '../../../../secrets';
import type { RoundProject } from '../../models/round-project';
import { portraitOf } from '../../../../../domain/morning-round/round-roles';
import { notStaffed, ready, seatLabel, type RoundSeat, type RoundStop } from '../../models/round-seat';
import { dayText } from '../../models/round-text';

/** The first page: the figure stands above the person who answers for it. */
@Component({
  selector: 'app-round-start',
  imports: [GeminiKeyLinkComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-start.html',
  styleUrl: './round-start.scss',
})
export class RoundStartComponent {
  private readonly now = inject(NowTickService).now;

  readonly stops = input.required<readonly RoundStop[]>();
  readonly project = input.required<RoundProject>();
  /** A part did not load. */
  readonly incomplete = input(false);
  readonly retry = output<void>();

  protected readonly today = computed(() => dayText(new Date(this.now()), new Date(this.now())));
  protected readonly portraitOf = portraitOf;
  protected readonly notStaffed = notStaffed;
  protected readonly ready = ready;

  protected figureLabel(seat: RoundSeat): string {
    const figure = ready(seat.figure);
    const value = figure ? [`${figure.value} ${figure.unit}`.trim(), figure.note].filter(Boolean).join(', ')
      : seat.figure.state === 'failed' ? 'Not available' : 'Loading';
    return `${seat.role.figureLabel}: ${value}. ${seatLabel(seat)}`;
  }
}
