import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import type { SetupPart } from '../../models/setup-part';

/** In place of a card's content: the part loads, did not load, or this server does not have it. */
@Component({
  selector: 'app-setup-part-note',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './setup-part-note.html',
  styleUrl: './setup-part-note.scss',
})
export class SetupPartNoteComponent {
  readonly state = input.required<SetupPart<unknown>['state']>();
  readonly retry = output<void>();
}
