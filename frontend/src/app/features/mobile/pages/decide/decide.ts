import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { MobilePageComponent } from '../../kit/mobile-page/mobile-page';
import { MobileRouteService } from '../../services/mobile-route.service';

/** The Decide page of the phone view. Placeholder until its card fills it. */
@Component({
  selector: 'app-mobile-decide-page',
  imports: [MobilePageComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide.html',
  styleUrl: './decide.scss',
})
export class MobileDecidePageComponent {
  private readonly route = inject(MobileRouteService);
  /** A sub-path such as `#/m/decide/<item>` shows the back button. */
  protected readonly subPage = computed(() => this.route.subPath().length > 0);

  protected up(): void {
    this.route.up();
  }
}
