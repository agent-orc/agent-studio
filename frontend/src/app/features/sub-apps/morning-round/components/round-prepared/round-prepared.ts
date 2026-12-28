import { ChangeDetectionStrategy, Component, input, linkedSignal, output } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import type { RoundPageText, SourceContext } from '../../models/round-page';
import { RoundTextMarksComponent } from '../round-text-marks/round-text-marks';

/** The questions a member answered in advance. A tap only shows the stored answer. */
@Component({
  selector: 'app-round-prepared',
  imports: [DisclosureMarkerComponent, RoundTextMarksComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-prepared.html',
  styleUrl: './round-prepared.scss',
})
export class RoundPreparedComponent {
  readonly name = input.required<string>();
  /** The text the questions belong to; a new one closes the answers. */
  readonly text = input.required<RoundPageText>();
  readonly context = input.required<SourceContext>();
  /** The place of a question in the text when its answer opens. */
  readonly opened = output<number>();

  protected readonly open = linkedSignal<string, ReadonlySet<number>>({
    source: () => `${this.context().memberId} ${this.text().writtenAtUtc}`, computation: () => new Set<number>(),
  });

  protected toggle(index: number): void {
    if (!this.open().has(index)) this.opened.emit(index);
    this.open.update(open => {
      const next = new Set(open);
      if (!next.delete(index)) next.add(index);
      return next;
    });
  }
}
