import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, effect, inject, model, signal, untracked } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { MobileSheetComponent } from '../../../../components/mobile-sheet/mobile-sheet';
import { MobileStateComponent } from '../../kit/mobile-state/mobile-state';
import type { MessageMode, QuietTime } from '../../models/message-device';
import { OFFLINE_REASON } from '../../models/state-line';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { MobileMessagesService } from '../../services/mobile-messages.service';
import { HomeScreenStepsComponent } from '../home-screen-steps/home-screen-steps';

const MODES: readonly SegmentedOption<MessageMode>[] = [
  { value: 'question', label: 'Show the question', testid: 'messages-mode-question' },
  { value: 'number', label: 'Only the number', testid: 'messages-mode-number' },
];

/** The sheet "Messages": switch push messages on for this phone, choose what they show and when they stay quiet. */
@Component({
  selector: 'app-mobile-messages',
  imports: [HomeScreenStepsComponent, MobileSheetComponent, MobileStateComponent, NgTemplateOutlet, PendingButtonDirective, SegmentedControlComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-messages.html',
  styleUrl: './mobile-messages.scss',
})
export class MobileMessagesComponent {
  readonly open = model(false);

  protected readonly messages = inject(MobileMessagesService);
  protected readonly offline = inject(MobileConnectionService).offline;
  protected readonly offlineReason = OFFLINE_REASON;
  protected readonly modes = MODES;
  protected readonly sameTimes = signal(false);
  protected readonly locked = computed(() => this.offline() || this.messages.busy());

  constructor() {
    effect(() => {
      if (!this.open()) return;
      untracked(() => {
        this.sameTimes.set(false);
        this.messages.reopen();
      });
    });
  }

  protected setMode(mode: MessageMode): void {
    if (mode !== this.messages.device()?.mode) void this.messages.change({ mode });
  }

  protected setQuietTime(patch: Partial<QuietTime>): void {
    const current = this.messages.device()?.quietTime;
    // A cleared time field is an input that is not finished.
    if (!current || patch.from === '' || patch.to === '') return;
    const quietTime = { ...current, ...patch };
    this.sameTimes.set(quietTime.from === quietTime.to);
    if (!this.sameTimes()) void this.messages.change({ quietTime });
  }
}
