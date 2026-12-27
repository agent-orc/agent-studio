import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { MobilePageComponent } from '../../kit/mobile-page/mobile-page';
import { MobileRouteService } from '../../services/mobile-route.service';

/** The Team page of the phone view. Placeholder until its card fills it. */
@Component({
  selector: 'app-mobile-team-page',
  imports: [MobilePageComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './team.html',
  styleUrl: './team.scss',
})
export class MobileTeamPageComponent {
  private readonly route = inject(MobileRouteService);
  /** A sub-path such as `#/m/team/<item>` shows the back button. */
  protected readonly subPage = computed(() => this.route.subPath().length > 0);

  protected up(): void {
    this.route.up();
  }
}
