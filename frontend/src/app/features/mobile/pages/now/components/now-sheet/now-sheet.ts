import { ChangeDetectionStrategy, Component, computed, inject, input, model, viewChild } from '@angular/core';
import { MobileSheetComponent } from '../../../../../../components/mobile-sheet/mobile-sheet';
import { MobileStepsComponent } from '../../../../kit/mobile-steps/mobile-steps';
import { CARD_STEPS, stepViews } from '../../../../models/card-steps';
import { mobileRoutePath } from '../../../../models/mobile-route';
import { MobileRouteService } from '../../../../services/mobile-route.service';
import type { NowRunningCard } from '../../models/now.model';

/** One running card: its short version, its steps with their times, and the ways to its page and to the full Studio. */
@Component({
  selector: 'app-mobile-now-sheet',
  imports: [MobileSheetComponent, MobileStepsComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './now-sheet.html',
  styleUrl: './now-sheet.scss',
})
export class MobileNowSheetComponent {
  readonly open = model(false);
  readonly card = input.required<NowRunningCard>();
  readonly clock = input.required<number>();
  readonly timeZone = input.required<string>();

  private readonly route = inject(MobileRouteService);
  private readonly sheet = viewChild.required(MobileSheetComponent);

  protected readonly steps = computed(() => stepViews(
    CARD_STEPS.slice(0, 3), { steps: this.card().steps, running: true, over: false }, new Date(this.clock()), this.timeZone()));
  protected readonly cardPage = computed(() => '#' + mobileRoutePath({ page: 'card', subPath: [this.card().key] }));
  protected readonly address = computed(() => `#/tasks/${encodeURIComponent(this.card().key)}`);

  /** The card page takes the place of the entry the sheet added, as the full Studio does. */
  protected openCardPage(event: MouseEvent): void {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    this.route.open('card', [this.card().key], this.sheet().release());
  }

  /** The full Studio takes the place of the history entry the sheet added, so Back returns to this page. */
  protected openFullStudio(event: MouseEvent): void {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    this.route.openStudio(this.address(), this.sheet().release());
  }
}
