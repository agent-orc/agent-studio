import { ChangeDetectionStrategy, Component, computed, effect, inject, untracked } from '@angular/core';
import { MobileRouteService } from '../../services/mobile-route.service';
import { ReadDocumentComponent } from './components/read-document/read-document';
import { ReadListComponent } from './components/read-list/read-list';

/** The Read page of the phone view (AGT-5396): the list, and one document at `#/m/read/<project>/<document>`. */
@Component({
  selector: 'app-mobile-read-page',
  imports: [ReadListComponent, ReadDocumentComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './read.html',
  styleUrl: './read.scss',
})
export class MobileReadPageComponent {
  private readonly route = inject(MobileRouteService);
  protected readonly documentPath = computed(() => {
    const path = this.route.subPath();
    return path.length >= 2 ? path : null;
  });

  constructor() {
    // A project alone has no page of its own.
    effect(() => {
      if (this.route.page() === 'read' && this.route.subPath().length === 1) untracked(() => this.route.replace('read', []));
    });
  }
}
