import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import type { CardConnection, CardConnections } from '../../../../../models/card-connections.model';
import { laneName, laneTone } from '../../../../../models/lane-presentation';
import { cardHref } from '../../delivery/delivery-view.model';
import { RELATION_WORDS, connectionMap, hiddenNote, repairLabel } from '../related-view.model';

/** "Connections": what the card needed, what builds on it, who brought it and who changed the same files. */
@Component({
  selector: 'app-connection-map',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [NgTemplateOutlet, AppTooltipDirective],
  templateUrl: './connection-map.html',
  styleUrl: './connection-map.scss',
})
export class ConnectionMapComponent {
  readonly data = input.required<CardConnections>();
  readonly card = input.required<CardConnection>();
  /** A box "3 more" was used: show the list of every relation. */
  readonly openList = output<void>();

  protected readonly map = computed(() => connectionMap(this.data()));
  protected readonly note = computed(() => hiddenNote(this.data().hidden));
  protected readonly cardHref = cardHref;
  protected readonly laneName = laneName;
  protected readonly laneTone = laneTone;

  protected relation(card: CardConnection): string | null { return card.relation ? RELATION_WORDS[card.relation] : null; }
  protected repair(card: CardConnection): string { return repairLabel(card, this.data().integrationBranch); }
}
