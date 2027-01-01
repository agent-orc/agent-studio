import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { withRouteSegment } from '../../../../../core/navigation/url-hash.util';
import { ready, type RoundSeat } from '../../models/round-seat';

/** The one figure of a role with the entries behind it, for as long as Studio gives no key figures and charts. */
@Component({
  selector: 'app-round-live-figure',
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-live-figure.html',
  styleUrl: './round-live-figure.scss',
})
export class RoundLiveFigureComponent {
  readonly seat = input.required<RoundSeat>();

  protected readonly figure = computed(() => ready(this.seat().figure));

  protected studioHref(route: string): string {
    return withRouteSegment(window.location.hash, route);
  }
}
