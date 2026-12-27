import { ChangeDetectionStrategy, Component, inject, input, output } from '@angular/core';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { OFFLINE_REASON } from '../../models/state-line';

/** An answer the server did not confirm: "Not sent" with "Try again" (AGT-5399). Project the title of its question. */
@Component({
  selector: 'app-mobile-not-sent',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-not-sent.html',
})
export class MobileNotSentComponent {
  readonly message = input.required<string>();
  /** False when the question has to be opened again first. */
  readonly repeatable = input(true);
  readonly busy = input(false);
  /** Id of an element of the page that already says why nothing can be sent. */
  readonly reasonId = input<string | null>(null);
  readonly retry = output<void>();
  protected readonly offline = inject(MobileConnectionService).offline;
  protected readonly reason = OFFLINE_REASON;
}
