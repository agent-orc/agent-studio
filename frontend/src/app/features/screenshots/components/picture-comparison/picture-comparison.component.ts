import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import type { PairedPicture, PicturePair } from '../../models/picture-pairs.model';

export type ComparisonMode = 'slider' | 'side-by-side' | 'one-by-one';
type Stage = 'before' | 'after';

const KEY_STEP = 2;
const PAGE_STEP = 10;

/**
 * Compares two pictures of the same view (AGT-5597): with a slider, side by
 * side, or one after the other. The numbered marks lie on both pictures and
 * their texts stand below in the same order. The host decides whether there
 * is something to compare; without a pair nothing is rendered.
 */
@Component({
  selector: 'app-picture-comparison',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [NgTemplateOutlet, SegmentedControlComponent],
  templateUrl: './picture-comparison.component.html',
  styleUrl: './picture-comparison.component.scss',
})
export class PictureComparisonComponent {
  readonly pairs = input.required<readonly PicturePair[]>();
  /** Acceptance conditions a picture proves, by its path. */
  readonly proves = input<ReadonlyMap<string, readonly string[]>>(new Map());

  readonly modes: readonly SegmentedOption<ComparisonMode>[] = [
    { value: 'slider', label: 'Slider', testid: 'picture-mode-slider' },
    { value: 'side-by-side', label: 'Side by side', testid: 'picture-mode-side-by-side' },
    { value: 'one-by-one', label: 'One after the other', testid: 'picture-mode-one-by-one' },
  ];
  readonly stages: readonly SegmentedOption<Stage>[] = [
    { value: 'before', label: 'Before', testid: 'picture-stage-before' },
    { value: 'after', label: 'After', testid: 'picture-stage-after' },
  ];

  readonly mode = signal<ComparisonMode>('slider');
  readonly stage = signal<Stage>('before');
  /** Share of the picture that shows the state before, in percent from the left. */
  readonly position = signal(50);

  private readonly selectedKey = signal<string | null>(null);
  readonly pair = computed<PicturePair | null>(() =>
    this.pairs().find(pair => pairKey(pair) === this.selectedKey()) ?? this.pairs()[0] ?? null);

  private readonly failedUrls = signal<ReadonlySet<string>>(new Set());

  readonly keyOf = pairKey;

  label(pair: PicturePair): string {
    return [pair.view, `${pair.width} px`, pair.theme].filter(Boolean).join(' · ');
  }

  select(event: Event): void {
    this.selectedKey.set((event.target as HTMLSelectElement).value);
  }

  failed(picture: PairedPicture): boolean {
    return this.failedUrls().has(picture.url);
  }

  markFailed(picture: PairedPicture): void {
    this.failedUrls.update(urls => new Set(urls).add(picture.url));
  }

  /** Keeps a number outside its rectangle, so it hides nothing that changed, but inside the picture. */
  numberOffset(percent: number): string {
    return `max(0px, calc(${percent}% - 20px))`;
  }

  onPointerDown(event: PointerEvent): void {
    if (event.button !== 0) return;
    const surface = event.currentTarget as HTMLElement;
    surface.setPointerCapture(event.pointerId);
    this.moveTo(surface, event.clientX);
  }

  onPointerMove(event: PointerEvent): void {
    const surface = event.currentTarget as HTMLElement;
    if (surface.hasPointerCapture(event.pointerId)) this.moveTo(surface, event.clientX);
  }

  /** The arrow keys must not reach the task pager, which listens on the document. */
  onSliderKey(event: KeyboardEvent): void {
    if (event.altKey || event.ctrlKey || event.metaKey) return;
    const next = nextPosition(event.key, this.position());
    if (next === null) return;
    event.preventDefault();
    event.stopPropagation();
    this.position.set(clamp(next));
  }

  private moveTo(surface: HTMLElement, clientX: number): void {
    const box = surface.getBoundingClientRect();
    if (box.width > 0) this.position.set(clamp(Math.round(((clientX - box.left) / box.width) * 100)));
  }
}

function pairKey(pair: PicturePair): string {
  return `${pair.view}|${pair.width}|${pair.theme ?? ''}`;
}

function clamp(percent: number): number {
  return Math.min(100, Math.max(0, percent));
}

function nextPosition(key: string, current: number): number | null {
  switch (key) {
    case 'ArrowRight':
    case 'ArrowUp': return current + KEY_STEP;
    case 'ArrowLeft':
    case 'ArrowDown': return current - KEY_STEP;
    case 'PageUp': return current + PAGE_STEP;
    case 'PageDown': return current - PAGE_STEP;
    case 'Home': return 0;
    case 'End': return 100;
    default: return null;
  }
}
