import { Directive, ElementRef, computed, inject, input, signal } from '@angular/core';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';

const STEPS: Readonly<Record<string, number>> = { ArrowRight: 1, ArrowDown: 1, ArrowLeft: -1, ArrowUp: -1, Home: -Infinity, End: Infinity };

/** The values of one chart as a single tab stop; the arrow keys, Home and End go from value to value. */
@Directive({
  selector: '[appChartPoints]',
  host: { '(keydown)': 'move($event)' },
})
export class ChartPointsDirective {
  /** How many values can take the focus. */
  readonly appChartPoints = input.required<number>();

  private readonly host = inject<ElementRef<Element>>(ElementRef).nativeElement;
  private readonly chosen = signal(0);
  readonly current = computed(() => Math.max(0, Math.min(this.chosen(), this.appChartPoints() - 1)));

  choose(index: number): void {
    this.chosen.set(index);
  }

  protected move(event: Event): void {
    if (!(event instanceof KeyboardEvent) || event.altKey || event.ctrlKey || event.metaKey) return;
    const step = STEPS[event.key];
    if (step === undefined) return;
    event.preventDefault();
    event.stopPropagation();
    const next = Math.max(0, Math.min(this.current() + step, this.appChartPoints() - 1));
    this.host.querySelectorAll<HTMLElement | SVGElement>('[data-chart-point]')[next]?.focus();
  }
}

/** One value of a chart: shows its text on hover, touch and focus and gives it to screen readers. */
@Directive({
  selector: '[appChartPoint]',
  hostDirectives: [{ directive: AppTooltipDirective, inputs: ['appTooltip: appChartPoint', 'appTooltipDelay'] }],
  host: {
    role: 'img',
    'data-chart-point': '',
    '[attr.tabindex]': 'points.current() === appChartPointIndex() ? 0 : -1',
    '[attr.aria-label]': 'spoken()',
    '(focus)': 'points.choose(appChartPointIndex())',
  },
})
export class ChartPointDirective {
  readonly appChartPointIndex = input(0);

  protected readonly points = inject(ChartPointsDirective);
  private readonly tooltip = inject(AppTooltipDirective);
  protected readonly spoken = computed(() => this.tooltip.appTooltip()?.replaceAll('\n', ', ') ?? null);
}
