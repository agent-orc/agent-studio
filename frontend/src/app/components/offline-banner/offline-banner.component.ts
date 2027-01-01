import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ServerRestartService } from '../../services/server-restart.service';
import { ConnectionStatusService } from '../../services/connection-status.service';

/** Displays the connection warning in the shell's layout while the hub is offline. */
@Component({
  selector: 'app-offline-banner',
  standalone: true,
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './offline-banner.component.html',
  styleUrl: './offline-banner.component.scss',
})
export class OfflineBannerComponent {
  readonly conn = inject(ConnectionStatusService);
  readonly restart = inject(ServerRestartService);
}
