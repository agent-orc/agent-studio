import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { MobileConnectionService } from '../../services/mobile-connection.service';

/** One quiet line at the top: "Offline. State from 14:20." It lies in the free space above the title, so nothing moves. */
@Component({
  selector: 'app-mobile-state-line',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-state-line.html',
  styleUrl: './mobile-state-line.scss',
})
export class MobileStateLineComponent {
  protected readonly line = inject(MobileConnectionService).line;
}
