import { ChangeDetectionStrategy, Component, computed, input, model, viewChild } from '@angular/core';
import { MobileSheetComponent } from '../../../../../../components/mobile-sheet/mobile-sheet';
import type { NowRunningCard } from '../../models/now.model';
import { stepViews } from '../../models/now-text';

/** One running card: its short version, its steps with their times, and the way to the full Studio. */
@Component({
  selector: 'app-mobile-now-sheet',
  imports: [MobileSheetComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './now-sheet.html',
  styleUrl: './now-sheet.scss',
})
export class MobileNowSheetComponent {
  readonly open = model(false);
  readonly card = input.required<NowRunningCard>();
  readonly clock = input.required<number>();
  readonly timeZone = input.required<string>();

  private readonly sheet = viewChild.required(MobileSheetComponent);

  protected readonly steps = computed(() => stepViews(this.card(), new Date(this.clock()), this.timeZone()));
  protected readonly address = computed(() => `#/tasks/${encodeURIComponent(this.card().key)}`);

  /** The full Studio takes the place of the history entry the sheet added, so Back returns to this page. */
  protected openFullStudio(event: MouseEvent): void {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    const address = this.address();
    if (this.sheet().release()) window.location.replace(address);
    else window.location.assign(address);
  }
}
