import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, afterNextRender, computed, inject, input, linkedSignal, signal, viewChild } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { heightOfFirstRows, textExtents } from './text-rows';

/** Shows its content in full, or the first lines and a button that opens the rest in place. It never scrolls. */
@Component({
  selector: 'app-first-lines',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DisclosureMarkerComponent],
  templateUrl: './first-lines.component.html',
  styleUrl: './first-lines.component.scss',
})
export class FirstLinesComponent {
  /** What the content belongs to. Another subject starts with the first lines again. */
  readonly subject = input.required<string>();
  /** Shows everything without a button, for a place that has room or scrolls by itself. */
  readonly whole = input(false);
  readonly lines = input(12);

  readonly all = linkedSignal({ source: this.subject, computation: () => false });
  readonly previewHeight = signal<number | null>(null);
  readonly cut = computed(() => this.whole() || this.all() ? null : this.previewHeight());

  private readonly text = viewChild.required<ElementRef<HTMLElement>>('text');

  constructor() {
    const destroyRef = inject(DestroyRef);
    afterNextRender(() => {
      if (typeof ResizeObserver === 'undefined') return;
      const observer = new ResizeObserver(() => this.measure());
      observer.observe(this.text().nativeElement);
      destroyRef.onDestroy(() => observer.disconnect());
    });
  }

  /** A control below the cut that gets the keyboard focus must be seen. */
  reveal(event: FocusEvent): void {
    const cut = this.cut();
    if (cut === null) return;
    const bottom = (event.target as HTMLElement).getBoundingClientRect().bottom - this.text().nativeElement.getBoundingClientRect().top;
    if (bottom > cut) this.all.set(true);
  }

  private measure(): void {
    const text = this.text().nativeElement;
    // A closed disclosure around this component has no size. The last measure stays until it opens.
    if (text.offsetHeight > 0) this.previewHeight.set(heightOfFirstRows(textExtents(text), this.lines()));
  }
}
