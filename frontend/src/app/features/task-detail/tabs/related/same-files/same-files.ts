import { ChangeDetectionStrategy, Component, computed, input, linkedSignal } from '@angular/core';
import type { CardConnections } from '../../../../../models/card-connections.model';
import { MISSING, cardHref } from '../../delivery/delivery-view.model';
import { noFilesReason } from '../related-view.model';

const ROWS = 6;

/** "Cards that changed the same files": every card with the number of files it shares with this one. */
@Component({
  selector: 'app-same-files',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './same-files.html',
  styleUrl: './same-files.scss',
})
export class SameFilesComponent {
  readonly data = input.required<CardConnections>();
  /** The shown card. A refresh of the same card keeps the open list. */
  readonly cardId = input.required<string>();

  protected readonly all = linkedSignal<string, boolean>({ source: this.cardId, computation: () => false });
  protected readonly cards = computed(() => this.data().sameFiles.cards);
  protected readonly rows = computed(() => this.all() ? this.cards() : this.cards().slice(0, ROWS));
  protected readonly column = computed(() => this.data().sameFiles.rule === 'stops' ? 'Files in the same merge stop' : 'Files changed in the same time');
  protected readonly busy = computed(() => this.data().sameFiles.busyFiles);
  protected readonly reason = computed(() => noFilesReason(this.data()));
  private readonly most = computed(() => Math.max(1, ...this.cards().map(card => card.files ?? 0)));
  protected readonly limit = ROWS;
  protected readonly missing = MISSING;
  protected readonly cardHref = cardHref;

  protected width(files: number): number { return 100 * files / this.most(); }
}
