import { ChangeDetectionStrategy, Component } from '@angular/core';
import { EmptyStateComponent } from '@studio/ui/components/empty-state/empty-state.component';

/** The morning round (`#/apps/morning-round`). It has no content until AGT-5496 adds the team members. */
@Component({
  selector: 'app-morning-round',
  imports: [EmptyStateComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './morning-round.html',
  styleUrl: './morning-round.scss',
})
export class MorningRoundComponent {}
