import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { MobileRouteService } from '../../services/mobile-route.service';
import { DecideListComponent } from './decide-list/decide-list';
import { DecideQuestionComponent } from './decide-question/decide-question';

/** The Decide page: the list of everything that waits (`#/m/decide`), and one question (`#/m/decide/<occurrence>`). */
@Component({
  selector: 'app-mobile-decide-page',
  imports: [DecideListComponent, DecideQuestionComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide.html',
  styleUrl: './decide.scss',
})
export class MobileDecidePageComponent {
  private readonly route = inject(MobileRouteService);
  protected readonly occurrenceId = computed(() => this.route.subPath()[0] ?? null);
}
