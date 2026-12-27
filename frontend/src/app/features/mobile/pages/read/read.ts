import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { MobilePageComponent } from '../../kit/mobile-page/mobile-page';
import { MobileRouteService } from '../../services/mobile-route.service';

/** The Read page of the phone view. Placeholder until its card fills it. */
@Component({
  selector: 'app-mobile-read-page',
  imports: [MobilePageComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './read.html',
  styleUrl: './read.scss',
})
export class MobileReadPageComponent {
  private readonly route = inject(MobileRouteService);
  /** A sub-path such as `#/m/read/<item>` shows the back button. */
  protected readonly subPage = computed(() => this.route.subPath().length > 0);

  protected up(): void {
    this.route.up();
  }
}
