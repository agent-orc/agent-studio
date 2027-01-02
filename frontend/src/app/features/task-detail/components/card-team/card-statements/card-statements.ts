import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { MemberPictureComponent } from '../../../../../components/member-picture/member-picture';
import type { CardStatement } from '../../../../../models/card-team.model';
import { statementText, statementsNote } from '../card-team-text';

/** What each member of the team says about the card, with the record it is built from (AGT-5870). */
@Component({
  selector: 'app-card-statements',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, MemberPictureComponent, StatusIndicatorComponent],
  templateUrl: './card-statements.html',
  styleUrl: './card-statements.scss',
})
export class CardStatementsComponent {
  readonly statements = input.required<readonly CardStatement[]>();
  /** The person wants to ask this member about the card. */
  readonly ask = output<string>();

  protected readonly state = statementText;
  protected readonly note = computed(() => statementsNote(this.statements()));
}
