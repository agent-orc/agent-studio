import { ChangeDetectionStrategy, Component, input } from '@angular/core';

import type { StudioNavItemId } from '../../studio-nav.model';

/** Line glyphs of the Increment 3 sidebar (docs/design/prototype-inc3/index.html). */
@Component({
  selector: 'app-studio-nav-icon',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './studio-nav-icon.html',
  styleUrl: './studio-nav-icon.scss',
  host: { 'aria-hidden': 'true' },
})
export class StudioNavIconComponent {
  readonly name = input.required<StudioNavItemId | 'brand' | 'rail' | 'handbook'>();
}
