import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { portraitOf } from '../../../../../domain/morning-round/round-roles';
import { notStaffed, ready, type RoundStop } from '../../models/round-seat';

/** All six members in one row; the current one is marked, and a sign says who needs the Owner. */
@Component({
  selector: 'app-round-people',
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-people.html',
  styleUrl: './round-people.scss',
})
export class RoundPeopleComponent {
  readonly stops = input.required<readonly RoundStop[]>();

  protected readonly portraitOf = portraitOf;
  protected readonly notStaffed = notStaffed;
  protected readonly ready = ready;
}
