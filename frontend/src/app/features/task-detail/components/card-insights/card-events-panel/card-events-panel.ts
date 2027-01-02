import { ChangeDetectionStrategy, Component, computed, inject, input, linkedSignal, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import type { TaskTimelineEvent } from '../../../../../domain/tasks/task-timeline-event';
import type { CliOutputLine } from '../../../../../models/task.model';
import { AuthService } from '../../../../../services/auth.service';
import { byDay, cardEvents, eventsAt, type EventLevel } from '../card-events.util';

/** Rows drawn at once; a long log would otherwise slow the page down. */
const PAGE = 200;

/** What happened to the card: one sentence per event, by day, newest first. */
@Component({
  selector: 'app-card-events-panel',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DisclosureMarkerComponent, SegmentedControlComponent],
  templateUrl: './card-events-panel.html',
  styleUrl: './card-events-panel.scss',
})
export class CardEventsPanelComponent {
  private readonly auth = inject(AuthService);

  readonly timeline = input<readonly TaskTimelineEvent[]>([]);
  readonly log = input<readonly CliOutputLine[]>([]);
  readonly loadState = input<'idle' | 'ready' | 'error'>('ready');

  readonly level = signal<EventLevel>('important');
  readonly opened = signal<ReadonlySet<string>>(new Set());
  private readonly limit = linkedSignal<EventLevel, number>({ source: this.level, computation: () => PAGE });

  private readonly events = computed(() => cardEvents(this.timeline(), this.log(), this.auth.status()?.user ?? null));
  private readonly shown = computed(() => eventsAt(this.events(), this.level()));
  readonly days = computed(() => byDay(this.shown().slice(0, this.limit())));
  readonly hidden = computed(() => Math.max(0, this.shown().length - this.limit()));
  readonly options = computed<SegmentedOption<EventLevel>[]>(() => ([
    ['important', 'Important'], ['steps', 'Steps'], ['everything', 'Everything'],
  ] as const).map(([value, label]) => ({
    value, label: `${label} ${eventsAt(this.events(), value).length}`, testid: `card-events-${value}`,
  })));

  toggle(id: string): void {
    this.opened.update(opened => {
      const next = new Set(opened);
      if (!next.delete(id)) next.add(id);
      return next;
    });
  }

  showMore(): void { this.limit.update(limit => limit + PAGE); }
}
