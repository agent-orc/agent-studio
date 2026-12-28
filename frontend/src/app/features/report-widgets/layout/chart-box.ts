import { DestroyRef, ElementRef, afterNextRender, inject, signal, type Signal } from '@angular/core';
import type { ChartSize } from '../models/round-widget';

interface ChartBox { readonly width: number; readonly wideScreen: boolean }

/** From this screen width a chart with a few columns names all of them. */
const WIDE_SCREEN = 760;
/** Used until the first measurement. */
const WIDTHS: Readonly<Record<ChartSize, number>> = { small: 260, large: 440 };

/** The measured width of the calling component, so texts keep their size at every width. */
export function injectChartBox(): { readonly box: Signal<ChartBox | null>; widthFor(size: ChartSize): number } {
  const host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
  const box = signal<ChartBox | null>(null, { equal: (one, other) => one?.width === other?.width && one?.wideScreen === other?.wideScreen });
  const measure = () => {
    const width = Math.floor(host.getBoundingClientRect().width);
    box.set(width > 0 ? { width, wideScreen: window.innerWidth >= WIDE_SCREEN } : null);
  };
  const destroyed = inject(DestroyRef);
  afterNextRender(() => {
    measure();
    window.addEventListener('resize', measure);
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(measure);
    observer?.observe(host);
    destroyed.onDestroy(() => {
      window.removeEventListener('resize', measure);
      observer?.disconnect();
    });
  });
  return { box, widthFor: size => box()?.width ?? WIDTHS[size] };
}
