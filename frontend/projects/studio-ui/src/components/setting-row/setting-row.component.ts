import { ChangeDetectionStrategy, Component, ViewEncapsulation, input } from '@angular/core';

/**
 * AGT-5459: one row in the card of a `<sui-setting-group>`. The label and one
 * muted sentence stand left, the projected control right; below 768 px the
 * control follows the sentence over the full width. `block` keeps the content
 * below the label at every width, for tables, code and lists. Text that needs
 * markup or a live region goes into an element marked `settingHint`.
 */
@Component({
  selector: 'sui-setting-row',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  // The control is projected, so its size is set through the class of the row.
  encapsulation: ViewEncapsulation.None,
  host: { class: 'setting-row', '[class.setting-row--block]': 'block()' },
  templateUrl: './setting-row.component.html',
  styleUrl: './setting-row.component.scss',
})
export class SettingRowComponent {
  readonly label = input('');
  readonly hint = input('');
  /** Id of the projected control; the label then names it. */
  readonly controlId = input('');
  /** Where an inherited value comes from. */
  readonly source = input('');
  readonly block = input(false);
}
