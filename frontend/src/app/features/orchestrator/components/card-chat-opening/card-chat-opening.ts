import { ChangeDetectionStrategy, Component, input, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { MemberPictureComponent } from '../../../../components/member-picture/member-picture';
import { statementText } from '../../../../components/member-picture/statement-text';
import type { CardStatement } from '../../../../models/card-team.model';

/** AGT-5870: what the team says about the card, at the top of a conversation where nobody wrote yet. */
@Component({
  selector: 'app-card-chat-opening',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DisclosureMarkerComponent, MemberPictureComponent, StatusIndicatorComponent],
  templateUrl: './card-chat-opening.html',
  styleUrl: './card-chat-opening.scss',
})
export class CardChatOpeningComponent {
  readonly statements = input.required<readonly CardStatement[]>();

  protected readonly state = statementText;
  private readonly opened = signal<ReadonlySet<string>>(new Set());

  protected isOpen(memberId: string): boolean {
    return this.opened().has(memberId);
  }

  protected toggle(memberId: string): void {
    this.opened.update(current => {
      const next = new Set(current);
      if (!next.delete(memberId)) next.add(memberId);
      return next;
    });
  }
}
