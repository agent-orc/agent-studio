import { ChangeDetectionStrategy, Component, ElementRef, afterRenderEffect, computed, input, signal, viewChild } from '@angular/core';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import type { CardDelivery } from '../../../../../models/card-delivery.model';
import { cardHref } from '../delivery-view.model';
import { deliveryEvents, layoutDeliveryChart } from './delivery-chart.model';

/** Width of the sticky column with the row names. */
const NAMES = 92;
/** Under this panel width the plot keeps its size and scrolls. */
const SCROLL_BELOW = 600;
const AXIS = 26;
const ROW = 36;

/** "How it got there": attempts, reviews, stops, the merge and the deploys over time. */
@Component({
  selector: 'app-delivery-chart',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StudioIconComponent, AppTooltipDirective],
  templateUrl: './delivery-chart.html',
  styleUrl: './delivery-chart.scss',
})
export class DeliveryChartComponent {
  readonly delivery = input.required<CardDelivery>();
  /** When the delivery was read: the end of a bar that still runs. */
  readonly now = input.required<number>();

  private readonly scroll = viewChild<ElementRef<HTMLElement>>('scroll');
  private readonly width = signal(0);

  protected readonly chart = computed(() =>
    layoutDeliveryChart(this.delivery(), this.now(), Math.max(SCROLL_BELOW, this.width()) - NAMES));
  protected readonly events = computed(() => deliveryEvents(this.delivery(), this.now()));
  protected readonly names = NAMES;
  protected readonly cardHref = cardHref;
  /** Where the line of develop lies: below the axis and every card row. */
  protected readonly develop = computed(() => AXIS + ROW * (this.chart()?.rows.length ?? 0) + 18);

  constructor() {
    afterRenderEffect(onCleanup => {
      const host = this.scroll()?.nativeElement;
      if (!host) return;
      const observer = new ResizeObserver(() => this.width.set(host.clientWidth));
      observer.observe(host);
      onCleanup(() => observer.disconnect());
    });
  }

  protected rowTop(index: number): number { return AXIS + ROW * index; }
  /** A line to develop starts at the lower edge of the bars of its row. */
  protected lineTop(from: number): number { return this.rowTop(from) + 28; }
}
