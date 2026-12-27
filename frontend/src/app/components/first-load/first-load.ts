import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import type { FirstLoadRead } from '../../utils/first-load';

/**
 * Shows its content only from a server answer (AGT-5403):
 * - before the first answer a skeleton: the size of a tile's number (`value`),
 *   of one text line (`line`), or the shared list surface (`list`);
 * - after a failure without an earlier answer "Not available" and "Try again";
 * - after a failure with one, the content with the time it was read.
 *
 * A `line` only repeats figures of the page and leaves the retry to them.
 */
@Component({
  selector: 'app-first-load',
  imports: [LoadingSurfaceComponent, NgTemplateOutlet],
  templateUrl: './first-load.html',
  styleUrl: './first-load.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class FirstLoadComponent {
  readonly read = input.required<FirstLoadRead>();
  readonly kind = input<'value' | 'line' | 'list'>('value');
  /** What loads or failed, for assistive technology and a long wait: "Recent changes". */
  readonly label = input.required<string>();

  protected readonly known = computed(() => this.read().loadedAt() !== null);
  protected readonly failed = computed(() => this.read().state() === 'failed');
  protected readonly asOf = computed(() => {
    const at = this.read().loadedAt();
    return at === null ? null : new Date(at).toISOString();
  });

  protected retry(event: Event): void {
    // A tile can be a link; the retry is not its navigation.
    event.preventDefault();
    event.stopPropagation();
    this.read().retry();
  }
}
