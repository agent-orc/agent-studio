import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { IconName } from '../../models/icon-name';
import { ICON_PATHS } from './icon-paths';

/**
 * A line icon from the fixed set in `icon-paths.ts`. It takes its size from the
 * font size and its colour from the text. Without `label` it is decorative.
 *
 *   <app-icon name="search" />
 *   <app-icon name="alert-triangle" label="Concern" />
 */
@Component({
  selector: 'app-icon',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './icon.component.html',
  styleUrl: './icon.component.scss',
  host: {
    '[attr.data-icon]': 'name()',
    '[attr.aria-hidden]': "label() ? null : 'true'",
    '[attr.role]': "label() ? 'img' : null",
    '[attr.aria-label]': 'label() || null',
  },
})
export class IconComponent {
  readonly name = input.required<IconName>();
  /** Accessible name; leave it out when text beside the icon says the same. */
  readonly label = input<string>();

  protected readonly paths = computed(() => ICON_PATHS[this.name()]);
}
