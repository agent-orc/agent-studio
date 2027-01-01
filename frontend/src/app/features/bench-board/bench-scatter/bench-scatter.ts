import { afterRenderEffect, ChangeDetectionStrategy, Component, computed, ElementRef, input, output, signal, viewChildren } from '@angular/core';
import { benchTotals, formatTokens, shortRunId, type BenchRun } from '../models/bench-run';

interface BenchScatterPoint {
  readonly id: string;
  readonly variant: string;
  readonly shortId: string;
  readonly tokens: number;
  readonly passed: number;
  /** Position in the plot, 0 to 100 from the left and from the bottom. */
  readonly x: number;
  readonly y: number;
}

/** A round axis maximum: 1, 2 or 5 times a power of ten at or above the value. */
export function niceMax(value: number): number {
  if (value <= 0) return 1;
  const power = 10 ** Math.floor(Math.log10(value));
  return [1, 2, 5, 10].map(step => step * power).find(step => step >= value)!;
}

/** Share of the axis maximum in percent, to one decimal. */
function percent(value: number, max: number): number {
  return Math.round((value / max) * 1000) / 10;
}

/**
 * Cost against quality (AGT-5182): one dot per run, tokens to the right and
 * passed checks upwards. Hover or focus names the variant and run id; a click
 * picks the run for the side by side comparison.
 */
@Component({
  selector: 'app-bench-scatter',
  templateUrl: './bench-scatter.html',
  styleUrl: './bench-scatter.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BenchScatterComponent {
  readonly runs = input.required<readonly BenchRun[]>();
  readonly selected = input<readonly string[]>([]);
  readonly pick = output<string>();

  protected readonly hovered = signal<string | null>(null);
  private readonly prefixes = viewChildren<ElementRef<HTMLElement>>('prefix');
  private readonly totals = computed(() => this.runs().map(run => ({ run, totals: benchTotals(run) })));
  protected readonly xMax = computed(() => niceMax(Math.max(0, ...this.totals().map(entry => entry.totals.tokens))));
  protected readonly yMax = computed(() => Math.max(1, ...this.totals().map(entry => entry.totals.checks)));
  protected readonly points = computed(() => {
    const points = this.totals().map(({ run, totals }) => {
      const x = percent(totals.tokens, this.xMax());
      const labelLeft = x > 80;
      const characters = Array.from(run.variant.id);
      return {
        id: run.id,
        variant: run.variant.id,
        prefix: characters.length > 8 ? characters.slice(0, 8).join('') + '…' : run.variant.id,
        shortId: shortRunId(run.id),
        tokens: totals.tokens,
        passed: totals.passedChecks,
        x,
        y: percent(totals.passedChecks, this.yMax()),
        labelLeft,
        room: labelLeft ? x : 100 - x,
      };
    });
    // Share space between facing labels without changing the order of the buttons.
    const ordered = [...points].sort((a, b) => a.y - b.y || a.x - b.x);
    for (const [index, point] of ordered.entries()) {
      const neighbor = ordered[index + (point.labelLeft ? -1 : 1)];
      if (neighbor?.y !== point.y) continue;
      const facing = neighbor.labelLeft !== point.labelLeft;
      point.room = Math.abs(point.x - neighbor.x) / (facing ? 2 : 1);
    }
    return points;
  });
  protected readonly xTicks = computed(() => [0, 0.25, 0.5, 0.75, 1].map(step => ({ at: step * 100, label: formatTokens(step * this.xMax()) })));
  protected readonly yTicks = computed(() => {
    const max = this.yMax();
    const steps = [...new Set([0, Math.round(max / 2), max])];
    return steps.map(value => ({ at: percent(value, max), label: `${value}` }));
  });
  protected readonly hoveredPoint = computed(() => this.points().find(point => point.id === this.hovered()) ?? null);
  protected readonly tokens = formatTokens;

  constructor() {
    afterRenderEffect(onCleanup => {
      if (typeof ResizeObserver === 'undefined') return;
      // Check both the available room and the minimum readable text as fonts and plot size change.
      const prefixes = this.prefixes();
      const observer = new ResizeObserver(() => {
        for (const { nativeElement: prefix } of prefixes) {
          const label = prefix.parentElement!;
          const clipped = label.scrollWidth > label.clientWidth;
          const tooShort = prefix.getBoundingClientRect().width > label.getBoundingClientRect().width;
          label.style.visibility = clipped && tooShort ? 'hidden' : 'visible';
        }
      });
      for (const { nativeElement } of prefixes) {
        observer.observe(nativeElement);
        observer.observe(nativeElement.parentElement!);
      }
      onCleanup(() => observer.disconnect());
    });
  }

  protected label(point: BenchScatterPoint): string {
    return `${point.variant}, run ${point.shortId}: ${formatTokens(point.tokens)} tokens, ${point.passed} checks passed`;
  }

  protected leave(id: string): void {
    if (this.hovered() === id) this.hovered.set(null);
  }
}
