import { ChangeDetectionStrategy, Component, ViewEncapsulation, input } from '@angular/core';

let nextId = 0;

/**
 * AGT-5459: one group of the project settings, a heading and one card below it.
 * The card holds `<sui-setting-row>` elements with a thin line between them.
 * An element marked `settingGroupAside` sits at the end of the heading line.
 */
@Component({
  selector: 'sui-setting-group',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  // Rows and projected controls belong to the templates of other components.
  encapsulation: ViewEncapsulation.None,
  host: { class: 'setting-group' },
  templateUrl: './setting-group.component.html',
  styleUrl: './setting-group.component.scss',
})
export class SettingGroupComponent {
  readonly heading = input.required<string>();
  /** One sentence for the whole group; a single setting explains itself in its row. */
  readonly description = input('');
  readonly headingId = `setting-group-${nextId++}`;
}
