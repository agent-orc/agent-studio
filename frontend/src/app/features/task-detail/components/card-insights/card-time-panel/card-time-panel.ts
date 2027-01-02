import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { TooltipDirective } from 'coding-agent-chat/shared';
import type { CardPhaseTimes } from '../../../../../domain/tasks/card-phase-times.model';
import { timeView } from '../card-time.util';

/** Where the time of the card went: four kinds of time on one axis, each with its sum. */
@Component({
  selector: 'app-card-time-panel',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [TooltipDirective],
  templateUrl: './card-time-panel.html',
  styleUrl: './card-time-panel.scss',
})
export class CardTimePanelComponent {
  readonly times = input<CardPhaseTimes | null>(null);
  readonly loadState = input<'idle' | 'ready' | 'error'>('ready');

  readonly view = computed(() => {
    const times = this.times();
    return times ? timeView(times) : null;
  });
}
