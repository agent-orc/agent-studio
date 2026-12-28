import { ChangeDetectionStrategy, Component, input, model } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';

/** AGT-5514: fields that all have a working default, behind one line that shows their current values. */
@Component({
  selector: 'app-more-options',
  standalone: true,
  imports: [DisclosureMarkerComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './more-options.component.html',
  styleUrl: './more-options.component.scss',
})
export class MoreOptionsComponent {
  /** The current values, for example "main, runner hosting-01-coding, Claude". */
  readonly summary = input.required<string>();
  readonly testid = input('more-options');
  readonly open = model(false);
}
